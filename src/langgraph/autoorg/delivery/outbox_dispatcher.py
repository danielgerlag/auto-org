"""Dispatches one outbox batch's effects in order, and settles the role tasks it assigned."""
from __future__ import annotations

from collections.abc import Callable
from copy import deepcopy
from dataclasses import dataclass, replace
import time
from typing import Any

from autoorg_core.actor_store import decode_envelope
from autoorg_core.internal_delivery import InternalDeliveryController
from autoorg_core.kernel import (
    OrgEnvelope, ROLE_TASK_TIMEOUT_SENDER, parse_duration_seconds, role_task_timeout_msg_type,
)
from autoorg_core.memory_backends import ScopedMemoryBroker
from autoorg_core.role_tasks import (
    build_role_task_schema, materialize_response_payload, materialize_timeout_payload, validate_role_task_response,
)
from autoorg_core.schedulers import ActorTimerScheduler, ReminderStore
from autoorg_core.telemetry import OrgTelemetry, delivery_metrics
from autoorg_core.value_types import coerce_fields, coerce_tool_args

from ..budget_gate import BudgetGate, ToolAdapter
from .actor_instances import ActorInstances
from .context import CommittedBatch
from .pre_commit_effects import elapsed_ms

# Effect kinds as the `aorg.delivery.effect_latency` metric names them in both runtimes.
_METRIC_KINDS = {"invoke_tool": "irreversible_tool"}


@dataclass(frozen=True)
class PendingEmit:
    """The emit at `index`. It has to reach its receiver before the batch's next effect runs."""
    index: int
    envelope: OrgEnvelope
    hop_count: int


class OutboxDispatcher:
    """Doesn't store or route anything: the caller owns the batch's lease, cursor and retries, and sends its messages."""

    def __init__(
        self,
        *,
        instances: ActorInstances,
        tools: dict[str, ToolAdapter],
        memory: ScopedMemoryBroker,
        budget: BudgetGate,
        timers: ActorTimerScheduler,
        reminders: ReminderStore,
        wake_reminders: Callable[[], None],
        flow: InternalDeliveryController,
        telemetry: OrgTelemetry,
        record_flight: Callable[..., None],
        record_escalation: Callable[[str], None],
    ):
        self._instances = instances
        self._tools = tools
        self._memory = memory
        self._budget = budget
        self._timers = timers
        self._reminders = reminders
        self._wake_reminders = wake_reminders
        self._flow = flow
        self._telemetry = telemetry
        self._record_flight = record_flight
        self._record_escalation = record_escalation

    def dispatch(
        self, committed: CommittedBatch, start: int, *,
        on_delivered: Callable[[int], None], assign_role_task: Callable[[dict[str, Any]], None],
    ) -> PendingEmit | None:
        """Dispatches the batch's effects from index `start` up to its next emit, which is returned for delivery. None when
        no effect is left.

        `on_delivered` receives the index after each finished effect, so the caller knows where to resume when a later one
        raises. `assign_role_task` receives each request for a role; the effects after it don't wait for the answer."""
        effects = committed.batch["effects"]
        for index in range(start, len(effects)):
            effect = effects[index]
            if effect["kind"] == "emit":
                emit = self._find_emit(committed, index, effect)
                if emit is not None:
                    return emit
            else:
                started = time.monotonic()
                try:
                    self._dispatch_effect(committed, effect, assign_role_task)
                finally:
                    delivery_metrics().record_effect_latency(
                        time.monotonic() - started, self._instances.current.org_name,
                        _METRIC_KINDS.get(effect["kind"], effect["kind"]))
            on_delivered(index + 1)
        return None

    def _find_emit(self, committed: CommittedBatch, index: int, effect: dict[str, Any]) -> PendingEmit | None:
        """None when the emit exceeds `[delivery] max_hops` and is dropped."""
        batch, wire = committed.batch, effect["envelope"]
        hop = int(batch.get("hop_count") or 0) + 1
        if self._flow.is_hop_limit_exceeded(hop):
            self._record_flight(
                batch["correlation_id"], f"{committed.actor_name}[{committed.key}]", "DELIVERY_MAX_HOPS_EXCEEDED",
                f"dropped emit {wire['msg_type']} -> {wire['target']} at hop {hop} (max_hops={self._flow.binding.max_hops})")
            return None
        return PendingEmit(index, decode_envelope(wire), hop)

    def _dispatch_effect(
        self, committed: CommittedBatch, effect: dict[str, Any], assign_role_task: Callable[[dict[str, Any]], None],
    ) -> None:
        actor_name, key, batch = committed
        corr_id = batch["correlation_id"]
        principal = f"{actor_name}[{key}]"
        kind = effect["kind"]
        if kind == "invoke_tool":
            self._invoke_tool(committed, effect)
        elif kind == "append_memory":
            self._memory.append_direct(actor_name, batch["memory_groups"], effect["memory_name"], effect["entry"])
            self._record_flight(corr_id, f"Memory:{effect['memory_name']}", "MEMORY_APPEND", effect["entry"])
        elif kind == "curate_memory":
            promoted = self._memory.curate_direct(actor_name, batch["memory_groups"], effect["memory_name"], effect["entry"])
            self._record_flight(corr_id, f"Memory:{effect['memory_name']}", "MEMORY_CURATED",
                                f"promoted={promoted} entry={effect['entry']}")
        elif kind == "escalate":
            self._record_escalation(f"{effect['role_name']}:{key}:{effect['reason']}")
            self._record_flight(corr_id, f"Escalate:{effect['role_name']}", "ESCALATED", effect["reason"])
        elif kind == "schedule_timer":
            self._timers.schedule(actor_name, key, effect["timer_name"], corr_id, *_schedule(effect))
            self._record_flight(corr_id, principal, "TIMER_SCHEDULED", effect["timer_name"])
        elif kind == "cancel_timer":
            self._timers.cancel(actor_name, key, effect["timer_name"])
            self._record_flight(corr_id, principal, "TIMER_CANCELLED", effect["timer_name"])
        elif kind == "schedule_reminder":
            self._reminders.schedule(actor_name, key, effect["reminder_name"], corr_id, *_schedule(effect))
            self._wake_reminders()
            detail = f"{effect['reminder_name']} after {effect['after_duration']}"
            if effect.get("every_duration") is not None:
                detail += f" every {effect['every_duration']}"
            self._record_flight(corr_id, principal, "REMINDER_SCHEDULED", detail)
        elif kind == "cancel_reminder":
            self._reminders.cancel(actor_name, key, effect["reminder_name"])
            self._record_flight(corr_id, principal, "REMINDER_CANCELLED", effect["reminder_name"])
        elif kind == "assign_role_task":
            assign_role_task(self._request_role_task(committed, effect))
        else:
            raise ValueError(f"Unknown actor effect {kind!r}")

    def _invoke_tool(self, committed: CommittedBatch, effect: dict[str, Any]) -> None:
        actor_name, key, batch = committed
        version = self._instances.current
        corr_id, idempotency_key = batch["correlation_id"], effect["idempotency_key"]
        tool_name, op_name = effect["tool_name"], effect["op_name"]
        started = time.monotonic()
        with self._telemetry.start_span("org.outbox", {
            "org.name": version.ir.get("name"),
            "org.correlation_id": corr_id,
            "org.actor": actor_name,
            "org.outbox.kind": "irreversible_tool",
            "org.tool": f"{tool_name}.{op_name}",
            "org.idempotency_key": idempotency_key,
        }):
            sent = False

            def dispatch(op, ctx, arguments):
                nonlocal sent
                sent = True
                return adapter(op, ctx, arguments)

            try:
                adapter = self._tools[tool_name]
                args = coerce_tool_args(version.kernel.tools, tool_name, op_name, deepcopy(effect["args"]))
                result, cost = self._budget.invoke_tool(dispatch, tool_name, op_name, {
                    "correlation_id": corr_id,
                    "caller_principal": actor_name,
                    "idempotency_key": idempotency_key,
                    "caller_key": key if version.actors[actor_name].get("keyBy") else None,
                }, args)
            except Exception as exc:
                # Budget admission and argument preparation can fail before the adapter runs.
                exc._autoorg_unsent_key = None if sent else idempotency_key
                raise
            self._record_flight(corr_id, f"Tool:{tool_name}.{op_name}", "OUTBOX_IRREVERSIBLE_CALL",
                                f"idem={idempotency_key} => {result}", latency_ms=elapsed_ms(started), cost_usd=cost)

    def _request_role_task(self, committed: CommittedBatch, effect: dict[str, Any]) -> dict[str, Any]:
        actor_name, key, batch = committed
        version = self._instances.current
        role, task, bound_hash = effect["role_name"], effect["task_name"], effect["bound_hash"]
        declared = version.kernel.role_tasks.get(task)
        context = deepcopy(effect.get("context_args") or {})
        self._record_flight(batch["correlation_id"], f"RoleTask:{role}", "ROLE_TASK_REQUESTED",
                            f"actor={actor_name}[{key}] task={task} hash={bound_hash}")
        return {
            "task_id": effect["effect_id"],
            "batch_id": batch["batch_id"],
            "correlation_id": batch["correlation_id"],
            "actor": actor_name,
            "key": key,
            "role": role,
            "task": task,
            "bound_hash": bound_hash,
            "context_args": coerce_fields(context, (declared or {}).get("params") or []),
            "schema": build_role_task_schema(version.ir, declared) if declared is not None else None,
            "actor_state": deepcopy(batch["approval_fields"]),
            "law_sha256": batch["law_sha256"],
            "created_at_utc": batch["created_at_utc"],
            "response_envelope": deepcopy(effect["response_envelope"]),
        }

    def validate_role_answer(self, request: dict[str, Any], submission: dict[str, Any]) -> dict[str, Any]:
        task = request["task"]
        if not isinstance(submission, dict):
            raise ValueError(f"Invalid response for task '{task}': expected an object.")
        if submission.get("timed_out"):
            return {}
        version = self._instances.current
        declared = version.kernel.role_tasks.get(task)
        response = submission.get("response")
        if declared is None:
            return dict(response) if isinstance(response, dict) else {}
        valid, answer, error = validate_role_task_response(version.ir, declared, response)
        if not valid:
            raise ValueError(f"Invalid response for task '{task}': {error}")
        return answer

    def settle_role_task(self, request: dict[str, Any], submission: dict[str, Any]) -> OrgEnvelope | None:
        """Records a role's answer or timeout. Returns the message that tells the actor, or None when it doesn't handle
        the timeout. Raises `ValueError` for an answer that doesn't match the task."""
        corr_id, role, task = request["correlation_id"], request["role"], request["task"]
        timed_out = bool(submission.get("timed_out"))
        responder = str(submission.get("principal") or "operator")
        with self._telemetry.start_span("org.role_task", {
            "org.name": self._instances.current.ir.get("name"),
            "org.correlation_id": corr_id,
            "org.actor": request["actor"],
            "org.role": role,
            "org.task": task,
            "org.bound_hash": request["bound_hash"],
            "org.timed_out": timed_out,
            "org.principal": responder,
        }):
            pass
        if timed_out:
            return self._time_out_role_task(request, submission)

        version = self._instances.current
        answer = self.validate_role_answer(request, submission)
        self._record_flight(corr_id, f"Role:{role}", "ROLE_TASK_RESPONDED", f"task={task} by={responder}")
        payload = materialize_response_payload(
            version.actors.get(request["actor"]), request["key"], role, responder, request["bound_hash"], answer)
        return replace(_response_envelope(request), sender=role, msg_type=task, payload=payload)

    def _time_out_role_task(self, request: dict[str, Any], submission: dict[str, Any]) -> OrgEnvelope | None:
        role, task = request["role"], request["task"]
        self._record_flight(request["correlation_id"], f"Role:{role}", "ROLE_TASK_EXPIRED",
                            f"task={task} reason={submission.get('reason', 'expired')}")
        actor = self._instances.current.actors.get(request["actor"])
        msg_type = role_task_timeout_msg_type(task)
        if not actor or not any(h.get("handlerKind") == "role_task_timeout" and h.get("msgType") == msg_type
                                for h in actor.get("handlers") or []):
            return None
        return replace(
            _response_envelope(request), envelope_id=f"rtto_{request['task_id']}", sender=ROLE_TASK_TIMEOUT_SENDER,
            msg_type=msg_type, payload=materialize_timeout_payload(actor, request["key"], role, task, request["bound_hash"]))


def _response_envelope(request: dict[str, Any]) -> OrgEnvelope:
    """The envelope stored with the task. It fixes the answer's identity and carries the inbox root."""
    return decode_envelope(request["response_envelope"])


def _schedule(effect: dict[str, Any]) -> tuple[float, float | None]:
    every = effect.get("every_duration")
    return parse_duration_seconds(effect["after_duration"]), parse_duration_seconds(every) if every else None
