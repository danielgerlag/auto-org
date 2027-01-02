"""Delivers stored outbox batches at least once: lease, cursor, acknowledgement, deferral, retry and dead letter."""
from __future__ import annotations

from collections.abc import Callable
from datetime import datetime
from functools import partial
import logging
from typing import Any

from autoorg_core.actor_store import ActorStateStore, UnknownEmitTargetError, decode_envelope
from autoorg_core.budget import ToolBudgetExceededError
from autoorg_core.cluster import ForwardedToolBudgetExceededError
from autoorg_core.internal_delivery import InternalDeliveryController
from autoorg_core.memory_backends import MemoryAccessDeniedError
from autoorg_core.outbox_retry import (
    BatchFailure, FailureKind, OutboxRetryPolicy, OutboxRetryWindowError, failed_effect, format_utc, is_agent_turn, is_late,
    kind_of, warns_after,
)
from autoorg_core.telemetry import delivery_metrics

from ..model_failures import is_transient_bedrock_error, record_error_escalation, summarize_error
from ..outbox_leases import OutboxDeliveryLeases, _Lease
from .actor_instances import ActorInstances
from .context import (
    AcknowledgeBatch, Attempt, BatchRef, Cascade, CommittedBatch, ContinueBatch, DeliverBatch, DeliverEnvelope,
    DeliveryContext, PendingApproval, SourceEffect, WorkItem,
)
from .outbox_dispatcher import OutboxDispatcher


class StoppedByOperator(Exception):
    """Names the reason when stopping a batch escalates for an agent."""


TOOL_BUDGET_ERRORS = (ToolBudgetExceededError, ForwardedToolBudgetExceededError)

_log = logging.getLogger(__name__)


class BatchDelivery:
    """Takes a batch through its effects. Its messages go to the cascade's queue, because the graph may have to stop for an
    approval before they arrive.

    `retry` delivers a deferred batch again, given (actor, key, batch id, correlation, inbox root)."""

    def __init__(
        self,
        *,
        instances: ActorInstances,
        store: ActorStateStore,
        leases: OutboxDeliveryLeases,
        dispatcher: OutboxDispatcher,
        flow: InternalDeliveryController,
        retry_policy: Callable[[], OutboxRetryPolicy],
        now: Callable[[], datetime],
        retry: Callable[[str, str, str, str, str | None], None],
        record_flight: Callable[..., None],
        record_escalation: Callable[[str], None],
    ):
        self._instances = instances
        self._store = store
        self._leases = leases
        self._dispatcher = dispatcher
        self._flow = flow
        self._retry_policy = retry_policy
        self._now = now
        self._retry = retry
        self._record_flight = record_flight
        self._record_escalation = record_escalation

    def deliver(self, item: DeliverBatch, cascade: Cascade) -> bool:
        """Leases a stored batch and dispatches it. False when it was left to another deliverer or a later retry."""
        def lease_and_deliver() -> bool:
            lease = self._leases.acquire_durable(
                *item.committed, cascade.thread_id, defer_if_blocked=True, inbox_root_id=item.context.inbox_root)
            if lease is None:
                cascade.record_left_batch()
                return False
            self.deliver_leased(item.committed, item.context, cascade, lease)
            return True

        return lease_and_deliver() if item.context.retry else self._flow.run_in_internal_pool(lease_and_deliver)

    def deliver_leased(
        self, committed: CommittedBatch, context: DeliveryContext, cascade: Cascade, lease: _Lease,
    ) -> None:
        batch = BatchRef.of(committed)
        work = self._dispatch(committed, context, cascade, batch.delivered_through, batch, lease)
        cascade.queue += [*work, AcknowledgeBatch(batch)]

    def deliver_unstored(self, committed: CommittedBatch, context: DeliveryContext, cascade: Cascade) -> None:
        """Dispatches a stateless turn's batch. Nothing would deliver it later, so its messages go first."""
        cascade.queue[:0] = self._dispatch(committed, context.for_unstored_batch(), cascade, 0, None, None)

    def resume(self, item: ContinueBatch, cascade: Cascade) -> bool:
        """Dispatches what follows an emit that has arrived. False when the batch's lease was lost meanwhile."""
        stored = item.owner if item.is_stored else None
        source = SourceEffect(stored, item.start) if stored is not None else item.context.source
        if source is not None and not self.hold(source, cascade, item.context.after_answer):
            return False
        lease = cascade.attempt.lease if stored is not None else None
        cascade.queue[:0] = self._dispatch(item.committed, item.context, cascade, item.start, stored, lease)
        return True

    def hold(self, source: SourceEffect, cascade: Cascade, after_answer: bool) -> bool:
        """Makes `source` the effect to deliver again if the current item fails. False when its batch's lease was lost."""
        batch = source.batch
        lease = self._leases.delivery_lease(
            batch.actor, batch.key, batch.batch_id, batch.correlation_id, cascade.thread_id)
        if lease is None:
            cascade.record_left_batch()
            return False
        cascade.attempt = Attempt(source, lease)
        if not after_answer:
            self._check_window(lease, source.index)
        return True

    def check_window_above(self, context: DeliveryContext, cascade: Cascade) -> None:
        """Raises when the stored batch above a stateless actor's effects or an agent's turn is too old to repeat them."""
        if cascade.attempt is not None and not context.after_answer:
            self._check_window(cascade.attempt.lease, cascade.attempt.source.index)

    def acknowledge(self, item: AcknowledgeBatch, cascade: Cascade) -> None:
        batch = item.owner
        lease = self._leases.delivery_lease(
            batch.actor, batch.key, batch.batch_id, batch.correlation_id, cascade.thread_id, verify=True)
        if lease is None or not self._leases.acknowledge(batch.actor, batch.key, batch.batch_id, expected=lease):
            cascade.record_left_batch()
            self._record_flight(batch.correlation_id, batch.principal, "OUTBOX_DELIVERY_ABANDONED",
                                f"batch {batch.batch_id} is delivered by another deliverer")

    def _dispatch(
        self, committed: CommittedBatch, context: DeliveryContext, cascade: Cascade, start: int,
        stored: BatchRef | None, lease: _Lease | None,
    ) -> list[WorkItem]:
        """Dispatches effects up to the next emit. Returns the work that has to be done before the rest: that emit and the
        effects after it, or the batch's replays. `stored` and `lease` are None for a stateless turn's batch."""
        def position(index: int) -> SourceEffect | None:
            return SourceEffect(stored, index) if stored is not None else None

        def advance(index: int) -> None:
            if stored is not None:
                cascade.attempt = Attempt(SourceEffect(stored, index), lease)
                self._check_window(lease, index)
            elif self.may_repeat_tool_call({**committed.batch, "delivered_through": index}):
                self.check_window_above(context, cascade)

        advance(start)
        batch = committed.batch
        effect_count, replays = len(batch["effects"]), batch["replay_envelopes"]
        emit = self._dispatcher.dispatch(
            committed, start, on_delivered=advance,
            assign_role_task=lambda request: cascade.approvals.append(PendingApproval(request, context)))
        if emit is not None:
            work: list[WorkItem] = [DeliverEnvelope(emit.envelope, context.for_message(position(emit.index), emit.hop_count), is_emit=True)]
            if emit.index + 1 < effect_count or replays:
                work.append(ContinueBatch(committed, context, emit.index + 1, stored is not None))
            return work
        # Messages this turn unstashed follow its effects. They keep the turn's hop count.
        hop_count = int(batch.get("hop_count") or 0)
        return [
            DeliverEnvelope(decode_envelope(replays[index]), context.for_message(position(effect_count + index), hop_count))
            for index in range(max(0, start - effect_count), len(replays))
        ]

    def _check_window(self, lease: _Lease, index: int) -> None:
        """Runs before each effect up to the one that failed: repeating the earlier ones, or waiting for a role or a busy
        receiver, can outlast the window."""
        stored = lease.stored
        if index > failed_effect(stored) or not self._retry_policy().is_window_over(stored, self._now()):
            return
        batch = self._leases.pending_batch(lease)
        if batch is not None and self.may_repeat_tool_call({**batch, "delivered_through": index}):
            raise OutboxRetryWindowError(stored["first_failed_at_utc"], stored.get("last_error"))

    def defer(self, cascade: Cascade, inbox_root: str | None, reason: str) -> None:
        """Gives up the current batch because its receiver is busy, and schedules a retry from the stored cursor."""
        attempt = cascade.attempt
        assert attempt is not None
        batch = attempt.source.batch
        delivered = self._checkpoint(attempt, cascade.approvals)
        # Progress is computed before the unanswered approvals go: only the retry can ask again under a live lease.
        cascade.drop(batch)
        self._leases.release(batch.actor, batch.key, batch.batch_id, expected=attempt.lease)
        cascade.record_left_batch()
        if delivered is None:
            return
        self._flow.record_deferred()
        self._record_flight(batch.correlation_id, batch.principal, "OUTBOX_DEFERRED",
                            f"batch={batch.batch_id} delivered_through={delivered} reason={reason}")
        self._flow.schedule_deferred_retry(
            self._leases.local_id(batch.actor, batch.key, batch.batch_id),
            partial(self._retry, batch.actor, batch.key, batch.batch_id, batch.correlation_id, inbox_root))

    def _checkpoint(self, attempt: Attempt, approvals: list[PendingApproval]) -> int | None:
        """Stores how many effects are done, without gaps. Returns that number, or None when the lease was lost."""
        batch, end = attempt.source.batch, attempt.source.index
        if end <= batch.delivered_through:
            return batch.delivered_through
        unanswered = set()
        for approval in approvals:
            if approval.owner != batch:
                continue
            if approval.context.source is None:
                unanswered.add(approval.request["task_id"])
            else:
                # A stateless actor asked. Only delivering its message again repeats the question.
                end = min(end, approval.context.source.index)
        if unanswered:
            entry = self._store.load_one(batch.actor, batch.key)
            current = next((b for b in entry.pending_batches if b["batch_id"] == batch.batch_id), None) if entry else None
            if current is None:
                return None
            # Asking a role is not an answer, so never pass an unanswered question.
            end = next((index for index, effect in enumerate(current["effects"][:end])
                        if effect["effect_id"] in unanswered), end)
        if end <= batch.delivered_through:
            return batch.delivered_through
        stored = self._leases.checkpoint(batch.actor, batch.key, batch.batch_id, end, expected=attempt.lease)
        return end if stored else None

    def fail(self, cascade: Cascade, exc: Exception) -> None:
        """Stores progress, then records the failed attempt of the current batch, if there is one. Never hides `exc`."""
        attempt = cascade.attempt
        if attempt is None:
            return
        batch = attempt.source.batch
        _mark_recorded(exc)
        try:
            if self._checkpoint(attempt, cascade.approvals) is None:
                self._record_flight(batch.correlation_id, batch.principal, "OUTBOX_DELIVERY_ABANDONED",
                                    f"batch {batch.batch_id} lost ownership before checkpoint")
                return
        except Exception:
            # The stored cursor is still safe, and the failure below has its own lease check.
            _log.exception("Checkpoint of %s batch %s failed", batch.principal, batch.batch_id)
        try:
            self._record_failure(attempt.lease, exc, attempt.source.index)
        except Exception:
            _log.exception("Recording failure of %s batch %s failed", batch.principal, batch.batch_id)

    def fail_leased(self, lease: _Lease, exc: BaseException, approval: PendingApproval | None = None) -> None:
        """Records a failure outside the graph's steps, such as in the handler of `approval`, unless `fail` already did."""
        if isinstance(exc, Exception) and not _is_recorded(exc):
            self._record_failure(lease, exc, self._find_effect(lease, approval) if approval is not None else None)

    def _find_effect(self, lease: _Lease, approval: PendingApproval) -> int | None:
        """The index of the leased batch's effect that asked for this approval."""
        if approval.owner.batch_id != lease.batch_id:
            return None
        if approval.context.source is not None:
            return approval.context.source.index  # A stateless actor asked.
        batch = self._leases.pending_batch(lease)
        return next((index for index, effect in enumerate(batch["effects"] if batch is not None else [])
                     if effect["effect_id"] == approval.request["task_id"]), None)

    def _record_failure(self, lease: _Lease, exc: Exception, failed_index: int | None) -> None:
        kind = self._kind_of(lease, exc, failed_index)
        # Read after the checkpoint: stored progress starts a new count for the effect that failed now.
        batch = self._leases.pending_batch(lease)
        if batch is None:
            return
        now = self._now()
        index = failed_index or 0
        effect = batch["effects"][index] if index < len(batch["effects"]) else {}
        not_sent = isinstance(exc, OutboxRetryWindowError) or (
            effect.get("kind") == "invoke_tool"
            and getattr(exc, "_autoorg_unsent_key", None) == effect["idempotency_key"]
        )
        failed = self._leases.record_failure(lease.actor, lease.key, lease.batch_id, BatchFailure(
            str(exc) or type(exc).__name__, now, self._retry_policy().next_attempt(kind, batch, now),
            limited=kind is FailureKind.LIMITED, effect=index, not_sent=not_sent), expected=lease)
        if failed is None:
            return
        self._report(lease.actor, lease.key, failed, summarize_error(exc), kind is FailureKind.PERMANENT)
        if failed.get("dead"):
            # Nothing was tried after the window, so the agent that failed is the stored one.
            index = failed_effect(failed) if failed_index is None or isinstance(exc, OutboxRetryWindowError) else failed_index
            self._escalate_dead_agent_emit(failed, index, exc)

    def _kind_of(self, lease: _Lease, exc: Exception, failed_index: int | None) -> FailureKind:
        if (isinstance(exc, (UnknownEmitTargetError, *TOOL_BUDGET_ERRORS))
                or (isinstance(exc, MemoryAccessDeniedError) and self._is_memory_effect(lease, failed_index))):
            return FailureKind.PERMANENT
        kind = kind_of(exc)
        if kind is FailureKind.LIMITED and not is_agent_turn(exc) and is_transient_bedrock_error(exc):
            return FailureKind.TEMPORARY  # A judge's provider, whose errors the shared rules don't know.
        return kind

    def _report(self, actor: str, key: str, batch: dict[str, Any], error: str, permanent: bool) -> None:
        principal, attempts = f"{actor}[{key}]", batch["attempts"]
        correlation_id, about = batch["correlation_id"], f"batch={batch['batch_id']}"
        attributes = {"org.name": self._instances.current.org_name, "org.actor": actor}
        if batch.get("dead"):
            self._record_flight(correlation_id, principal, "OUTBOX_BATCH_DEAD",
                                f"{about} attempts={attempts} error={batch['last_error']}")
            _log.error("Outbox batch %s for %s dead-lettered after %s attempts: %s", batch["batch_id"], principal, attempts, error)
            delivery_metrics().batch_dead_lettered({**attributes, "org.permanent": permanent})
            return
        following = batch["next_attempt_at_utc"]
        self._record_flight(correlation_id, principal, "OUTBOX_BATCH_RETRY_FAILED",
                            f"{about} attempts={attempts} next={following} error={batch['last_error']}")
        if not warns_after(attempts):
            return
        if not is_late(attempts - 1):
            delivery_metrics().batch_late(attributes)
        status = (f"failing since {batch['first_failed_at_utc']}, attempts={attempts}, next={following}, "
                  f"gives up by {format_utc(self._retry_policy().window_end(batch, self._now()))}")
        self._record_flight(correlation_id, principal, "OUTBOX_BATCH_RETRYING", f"{about} {status} error={batch['last_error']}")
        _log.warning("Outbox batch %s for %s is not delivered yet: %s: %s", batch["batch_id"], principal, status, error)

    def may_repeat_tool_call(self, batch: dict[str, Any]) -> bool:
        """Whether delivering the rest of the batch can repeat an irreversible call. A stateless actor or an agent keeps nothing
        that shows whether its tools were called. A stateful actor commits its own batch. This looks at every effect that isn't
        stored as delivered: when a checkpoint fails, the call that was tried can be behind the stored cursor."""
        kernel = self._instances.current.kernel

        def may_repeat(effect: dict[str, Any]) -> bool:
            if effect["kind"] != "emit":
                return effect["kind"] == "invoke_tool"
            target = effect["envelope"]["target"]
            return target in kernel.agents or bool(kernel.actors.get(target, {}).get("isStateless"))

        return any(may_repeat(effect) for effect in batch["effects"][int(batch.get("delivered_through") or 0):])

    def record_stopped(self, actor: str, key: str, batch: dict[str, Any]) -> None:
        """Records that an operator stopped a batch, which is dead now."""
        self._report(actor, key, batch, batch["last_error"], permanent=False)
        self._escalate_dead_agent_emit(batch, failed_effect(batch), StoppedByOperator())

    def _is_memory_effect(self, lease: _Lease, index: int | None) -> bool:
        """Only a batch's own memory effect stays denied. A receiver that was denied runs again under the active bundle."""
        entry = self._store.load_one(lease.actor, lease.key) if index is not None else None
        batch = next((b for b in entry.pending_batches if b["batch_id"] == lease.batch_id), None) if entry else None
        effects = batch["effects"] if batch else []
        return index is not None and index < len(effects) and effects[index]["kind"] in ("append_memory", "curate_memory")

    def _escalate_dead_agent_emit(self, batch: dict[str, Any], failed_index: int, exc: Exception) -> None:
        """The agent's turn raised this failure instead of escalating it, so that the batch could retry. Now nothing will."""
        effect = batch["effects"][failed_index] if failed_index < len(batch["effects"]) else None
        if effect is None or effect["kind"] != "emit":
            return
        agent = self._instances.current.kernel.agents.get(effect["envelope"]["target"])
        reason = record_error_escalation(self._record_flight, batch["correlation_id"], agent, exc) if agent is not None else None
        if reason:
            self._record_escalation(f"{agent['escalatesToRole']}:{batch['correlation_id']}:{reason}")


def _mark_recorded(exc: Exception) -> None:
    """LangGraph raises a node's error to the caller, which has to know whether the attempt was counted already."""
    exc._aorg_batch_failure_recorded = True  # type: ignore[attr-defined]


def _is_recorded(exc: Exception) -> bool:
    return getattr(exc, "_aorg_batch_failure_recorded", False)
