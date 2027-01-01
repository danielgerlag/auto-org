"""Runs one actor turn: locks, state, pre-commit effects, records and commit."""
from __future__ import annotations

from collections.abc import Callable
from contextlib import AbstractContextManager, nullcontext
import time
from typing import Any

from autoorg_core.actor_store import ActorStateStore, materialize_batch
from autoorg_core.ingress_admission import IngressAdmissionController
from autoorg_core.ingress_inbox import InboxOutcome
from autoorg_core.internal_delivery import InternalDeliveryController
from autoorg_core.kernel import ActorInstanceState, OrgContractViolationError, OrgEnvelope, STATELESS_KEY
from autoorg_core.telemetry import JsonlReplayRecorder, OrgTelemetry
from autoorg_core.value_types import coerce_payload

from ..correlation_files import CorrelationFiles
from ..receiver_wait_meter import ReceiverWaitMeter
from .actor_instances import ActorInstances, BundleVersion
from .actor_turn_log import ActorTurnLog, violation_detail
from .context import CommittedBatch, DeliveryContext
from .pre_commit_effects import PreCommitEffects, elapsed_ms

_INBOX_OUTCOMES = {
    "committed": InboxOutcome.COMMITTED,
    "stashed": InboxOutcome.STASHED,
    "guard_blocked": InboxOutcome.GUARD_BLOCKED,
    "duplicate": InboxOutcome.DUPLICATE_IGNORED,
}


class ActorTurnRunner:
    """Returns the outbox batch the turn committed and never delivers it.

    `on_executed` is called with (correlation, actor, key, message type, outcome) once the actor is free again."""

    def __init__(
        self,
        *,
        instances: ActorInstances,
        store: ActorStateStore,
        effects: PreCommitEffects,
        flow: InternalDeliveryController,
        admission: IngressAdmissionController,
        waits: ReceiverWaitMeter,
        files: CorrelationFiles,
        telemetry: OrgTelemetry,
        log: ActorTurnLog,
        recorder: JsonlReplayRecorder | None = None,
        shadow: Any = None,
    ):
        self._instances = instances
        self._store = store
        self._effects = effects
        self._flow = flow
        self._admission = admission
        self._waits = waits
        self._files = files
        self._telemetry = telemetry
        self._log = log
        self._recorder = recorder
        self._shadow = shadow
        self.on_executed: Callable[[str, str, str, str, str], None] | None = None
        self.on_committed: Callable[[OrgEnvelope, str, ActorInstanceState, dict[str, Any] | None], None] | None = None

    def run(self, key: str, env: OrgEnvelope, context: DeliveryContext) -> CommittedBatch | None:
        """Runs the turn of `env.target[key]`. Its locks are released before this returns, so the caller delivers the
        returned batch without holding the actor. None when the turn has nothing to deliver.

        Raises `DeliveryDeferredError` before the turn starts when the context defers and the actor is busy."""
        actor_name = env.target
        with self._instances.turn_version(actor_name, key) as version:
            is_stateless = bool(version.actors[actor_name].get("isStateless"))
            with self._flow.acquire_target_permit_or_defer(actor_name, context.internal, context.retry) or nullcontext():
                if is_stateless:
                    key = STATELESS_KEY
                    step, batch = self._run_turn(version, key, env, context, None)
                else:
                    with _TurnLocks(self._store, self._flow, self._waits, actor_name, key) as locks:
                        locks.acquire(context, self._admission if context.ingress_root else None)
                        step, batch = self._run_turn(version, key, env, context, locks)

        outcome = step["outcome"]
        context.report_outcome(env, InboxOutcome.STATELESS_COMPLETED if is_stateless and outcome == "committed"
                               else _INBOX_OUTCOMES.get(outcome))
        if self.on_executed is not None:
            self.on_executed(env.correlation_id, actor_name, key, env.msg_type, outcome)
        if outcome == "committed":
            self._log.committed(env, key, step)
        return CommittedBatch(actor_name, key, batch) if batch is not None else None

    def _run_turn(
        self, version: BundleVersion, key: str, env: OrgEnvelope, context: DeliveryContext, locks: _TurnLocks | None,
    ) -> tuple[dict[str, Any], dict[str, Any] | None]:
        """`locks` is None for a stateless actor, which has no stored state to protect."""
        actor_name = env.target
        with self._start_span(version, key, env) as span:
            state = (version.kernel.create_initial_state(actor_name) if locks is None
                     else self._instances.load_committed(version, actor_name, key))
            before_turn = state.clone() if self._shadow is not None else None
            # Payloads arrive as JSON from ingress, stored batches and checkpoints, so restore their declared types.
            wire_payload = env.payload
            env = OrgEnvelope(env.envelope_id, env.correlation_id, env.sender, env.target, env.msg_type,
                              coerce_payload(version.kernel.messages, env.msg_type, env.payload), env.root_envelope_id)
            self._files.register_envelope(env.correlation_id, env.msg_type, env.payload, version.kernel.messages)

            started = time.monotonic()
            step, results, rebased_states = self._advance(version, key, env, state, locks)
            latency_ms = elapsed_ms(started)
            span.set_attribute("org.outcome", step["outcome"])

            if self._recorder is not None:
                self._recorder.record_actor_turn(
                    env.envelope_id, env.correlation_id, env.sender, actor_name, env.msg_type, wire_payload, results)
            if before_turn is not None:
                self._evaluate_shadow(version, key, env, before_turn, results, rebased_states, step)
            batch = self._commit(version, key, env, context, step, is_stateless=locks is None)
            if locks is not None and step["outcome"] in ("committed", "stashed") and self.on_committed is not None:
                self.on_committed(env, key, step["state"], batch)
            self._log.finished(env, f"{actor_name}[{'stateless' if locks is None else key}]", step, latency_ms)
            if step["outcome"] == "contract_violation":
                raise OrgContractViolationError(f"Org contract violation on {actor_name}[{key}]: {violation_detail(step)}")
            return step, batch

    def _advance(
        self, version: BundleVersion, key: str, env: OrgEnvelope, state: ActorInstanceState, locks: _TurnLocks | None,
    ) -> tuple[dict[str, Any], list[Any], list[ActorInstanceState]]:
        """Runs the kernel to the end of the turn, resolving each effect it waits for. Returns the last step, the effects'
        results and, for the shadow, the state a reentrant turn continued from after each one."""
        caller_key = key if version.actors[env.target].get("keyBy") else None
        session = version.kernel.begin_turn(env.target, key, state, env)
        step = session.advance()
        results: list[Any] = []
        rebased_states: list[ActorInstanceState] = []
        while step["outcome"] == "need_effect":
            # A reentrant turn gives up the actor while it waits outside, so other messages can interleave.
            yields = locks is not None and session.is_reentrant
            if yields:
                locks.release()
            result = self._effects.execute(version, env.correlation_id, env.target, caller_key, step["effect"])
            if yields:
                locks.reacquire()
                # Rebase onto what interleaved turns committed, so their field writes, processed ids and stashes survive.
                latest = self._instances.load_committed(version, env.target, key)
                if self._shadow is not None:
                    rebased_states.append(latest.clone())
                session.rebase_state(latest)
            results.append(result)
            step = session.resume(step["continuation_id"], result)
        return step, results, rebased_states

    def _commit(
        self, version: BundleVersion, key: str, env: OrgEnvelope, context: DeliveryContext, step: dict[str, Any],
        *, is_stateless: bool,
    ) -> dict[str, Any] | None:
        actor_name = env.target
        if step["outcome"] == "stashed":
            self._store.save_state(actor_name, key, step["state"])
            self._instances.publish(actor_name, key, step["state"])
        if step["outcome"] != "committed":
            return None
        actor = version.actors[actor_name]
        batch = materialize_batch(
            version.bundle["orgName"], actor_name, key, env, step["state"], list(step["outbox"]), list(step.get("unstashed", [])),
            version.bundle["lawSha256"], list(actor["memoryGroups"]), actor["keyBy"]["name"] if actor.get("keyBy") else None,
            hop_count=context.hop_count)
        if not is_stateless:
            self._log.decisions_evaluated(env.correlation_id, step)
            # The state and its outbox are stored together, before any effect of the turn leaves the process.
            self._store.commit(actor_name, key, step["state"], batch)
            self._instances.publish(actor_name, key, step["state"])
        return batch

    def _evaluate_shadow(
        self, version: BundleVersion, key: str, env: OrgEnvelope, before_turn: ActorInstanceState, results: list[Any],
        rebased_states: list[ActorInstanceState], step: dict[str, Any],
    ) -> None:
        record = self._shadow.evaluate_turn(
            str(version.bundle.get("lawSha256", "")), env.target, key, before_turn, env, results, step, rebased_states)
        if record is not None and record["Diverged"]:
            self._log.shadow_diverged(env.correlation_id, env.target, key, record)

    def _start_span(self, version: BundleVersion, key: str, env: OrgEnvelope) -> AbstractContextManager[Any]:
        return self._telemetry.start_span("org.turn", {
            "org.name": version.ir.get("name"),
            "org.law_sha256": version.bundle.get("lawSha256"),
            "org.actor": env.target,
            "org.key": key,
            "org.correlation_id": env.correlation_id,
            "org.envelope_id": env.envelope_id,
            "org.msg_type": env.msg_type,
            "org.sender": env.sender,
        })


class _TurnLocks:
    """The two locks one turn holds: this process's key lock, then the store's, which also fences other processes.
    Leaving the `with` block releases whatever is held at that point."""

    def __init__(
        self, store: ActorStateStore, flow: InternalDeliveryController, waits: ReceiverWaitMeter, actor_name: str, key: str,
    ):
        self._store = store
        self._flow = flow
        self._waits = waits
        self._actor_name = actor_name
        self._key = key
        self._lock_name = f"{actor_name}:{key}"
        self._key_permit: Any = None
        self._store_lock: AbstractContextManager[None] | None = None

    def __enter__(self) -> _TurnLocks:
        return self

    def __exit__(self, *_: Any) -> None:
        self.release()

    def acquire(self, context: DeliveryContext, admission: IngressAdmissionController | None) -> None:
        """`admission` is set for the root of a public ingress request, which is shed when the key's queue is full."""
        queued = admission.enter_key_wait(self._lock_name, self._flow.get_key_lock(self._lock_name).is_busy) if admission else None
        with queued or nullcontext(), self._waits.measure("actor"):
            self._key_permit = self._flow.acquire_key_lock(self._lock_name, context.internal, context.retry)
            self._enter_store_lock()

    def reacquire(self) -> None:
        """Takes the locks back ahead of new messages. A turn that already ran effects is never deferred."""
        with self._waits.measure("actor"):
            self._key_permit = self._flow.get_key_lock(self._lock_name).acquire_unbounded(is_retry=True)
            self._enter_store_lock()

    def release(self) -> None:
        store_lock, self._store_lock = self._store_lock, None
        key_permit, self._key_permit = self._key_permit, None
        try:
            if store_lock is not None:
                store_lock.__exit__(None, None, None)
        finally:
            if key_permit is not None:
                key_permit.release()

    def _enter_store_lock(self) -> None:
        store_lock = self._store.acquire_distributed_lock(self._actor_name, self._key)
        store_lock.__enter__()
        self._store_lock = store_lock
