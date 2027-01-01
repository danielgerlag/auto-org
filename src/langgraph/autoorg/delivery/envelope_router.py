"""Sends one envelope to its receiver: an actor here or on its owner pod, an agent, or the outside world."""
from __future__ import annotations

from collections import OrderedDict
from collections.abc import Callable, Iterator
from contextlib import contextmanager, nullcontext
from dataclasses import replace
import threading
import time
from typing import Any

from autoorg_core.actor_store import UnknownEmitTargetError
from autoorg_core.ingress_admission import IngressAdmissionController
from autoorg_core.ingress_inbox import InboxOutcome
from autoorg_core.internal_delivery import DeliveryDeferredError, InternalDeliveryController
from autoorg_core.kernel import OrgEnvelope, STATELESS_KEY, actor_instance_key
from autoorg_core.telemetry import OrgTelemetry, delivery_metrics
from autoorg_core.value_types import coerce_payload

from ..agents.activation import AgentActivation, AgentBinding, AgentTurnResult
from ..correlation_files import CorrelationFiles
from .actor_instances import ActorInstances, BundleVersion
from .actor_turn_runner import ActorTurnRunner
from .batch_delivery import BatchDelivery
from .context import Cascade, DeliverBatch, DeliverEnvelope, DeliveryContext

ActorForwarder = Callable[[str, str, dict[str, Any]], bool]


class EnvelopeRouter:
    """What a receiver sends in turn goes to the cascade's queue.

    `forwarder` offers a stateful actor's message to its owner pod and returns whether that pod took it."""

    def __init__(
        self,
        *,
        instances: ActorInstances,
        actor_turns: ActorTurnRunner,
        agent_turns: Any,
        batches: BatchDelivery,
        flow: InternalDeliveryController,
        admission: IngressAdmissionController,
        files: CorrelationFiles,
        telemetry: OrgTelemetry,
        record_flight: Callable[..., None],
        deliver_output: Callable[[OrgEnvelope], None],
    ):
        self._instances = instances
        self._actor_turns = actor_turns
        self.agent_turns = agent_turns
        self._batches = batches
        self._flow = flow
        self._admission = admission
        self._files = files
        self._telemetry = telemetry
        self._record_flight = record_flight
        self._deliver_output = deliver_output
        self._agent_messages = _RecentKeys()
        self.forwarder: ActorForwarder | None = None

    def route(self, item: DeliverEnvelope, cascade: Cascade) -> None:
        context = item.context
        envelope = replace(item.envelope, root_envelope_id=item.envelope.root_envelope_id or context.inbox_root)
        version = self._instances.current
        agent = version.agents.get(envelope.target)
        self._record_depth(version, envelope, context, cascade)
        with self._start_span(version, envelope, context), _timed_emit(version) if item.is_emit else nullcontext():
            try:
                if envelope.target == "External":
                    self._deliver_output(replace(envelope, payload=coerce_payload(
                        version.kernel.messages, envelope.msg_type, envelope.payload)))
                elif agent is not None:
                    self._route_to_agent(agent, version, envelope, context, cascade)
                elif envelope.target in version.actors:
                    self._route_to_actor(version, envelope, context, cascade)
                else:
                    self._reject_unknown_target(version, envelope)
            except DeliveryDeferredError as exc:
                self._batches.defer(cascade, context.inbox_root, exc.reason)

    def _route_to_actor(self, version: BundleVersion, envelope: OrgEnvelope, context: DeliveryContext, cascade: Cascade) -> None:
        actor = version.actors[envelope.target]
        if actor.get("isStateless"):
            committed = self._actor_turns.run(STATELESS_KEY, envelope, context)
            if committed is not None:
                self._batches.deliver_unstored(committed, context, cascade)
            return

        key = actor_instance_key(actor, envelope.payload)
        # Stateless actors run on the pod that received the message, so only stateful ones are forwarded.
        if self._try_forward(key, envelope, context, cascade):
            return
        committed = self._actor_turns.run(key, envelope, context)
        if cascade.stops_at_commit:
            if committed is not None and context.is_handoff_root(envelope):
                cascade.handoff.pending.append(committed)
            cascade.queue.clear()
        elif committed is not None:
            cascade.queue.append(DeliverBatch(committed, context.for_stored_batch()))

    def _try_forward(self, key: str, envelope: OrgEnvelope, context: DeliveryContext, cascade: Cascade) -> bool:
        if self.forwarder is None:
            return False
        is_root = context.is_handoff_root(envelope)
        awaits = cascade.handoff is not None and cascade.handoff.await_forwarded_cascade
        taken = self.forwarder(envelope.target, key, {
            "envelope_id": envelope.envelope_id,
            "correlation_id": envelope.correlation_id,
            "sender": envelope.sender,
            "target": envelope.target,
            "msg_type": envelope.msg_type,
            "payload": envelope.payload,
            "root_envelope_id": envelope.root_envelope_id,
            "receiver_commit_only": context.commit_only and not awaits,
            "ingress_root": context.ingress_root,
            "await_cascade": awaits,
            # At receiver commit the owner also drains the root's cascade and completes its inbox entry.
            "inbox_root": is_root and not awaits,
            "inbox_root_envelope_id": envelope.root_envelope_id,
            "hop_count": context.hop_count,
        })
        if taken and is_root:
            cascade.handoff.report(InboxOutcome.COMMITTED)
            cascade.handoff.cascade_on_owner = not awaits
        return bool(taken)

    def _route_to_agent(
        self, agent: AgentBinding, version: BundleVersion, envelope: OrgEnvelope, context: DeliveryContext, cascade: Cascade,
    ) -> None:
        hops: dict[str, int | None] = {}
        result = self._run_agent(agent, version, envelope, context, cascade, hops)
        context.report_outcome(envelope, result.outcome)
        emitted = []
        for message in result.emitted:
            # A replay has no tool call. Reapply the limit to the original emits, including dropped ones.
            key = message["envelope_id"]
            hop_count = hops[key] if key in hops else self._find_hop(message, envelope.correlation_id, context)
            if hop_count is not None:
                emitted.append(DeliverEnvelope(OrgEnvelope(
                    message["envelope_id"], envelope.correlation_id, message["sender"], message["target"], message["msg_type"],
                    message["payload"], envelope.root_envelope_id), context.for_agent_emits(hop_count)))
        if context.source is None:
            cascade.queue += emitted
        else:
            # Only this queue holds these messages, so they go ahead of the source batch's later effects.
            cascade.queue[:0] = emitted

    def _find_hop(self, message: dict[str, Any], correlation_id: str, context: DeliveryContext) -> int | None:
        """The hop count of an agent's message, or None when it exceeds `[delivery] max_hops` and is dropped.

        Only a message to another agent adds a hop. In a cycle through an actor, the actor's emits are counted."""
        if message["target"] not in self._instances.current.agents:
            return context.hop_count
        hop = context.hop_count + 1
        if not self._flow.is_hop_limit_exceeded(hop):
            return hop
        self._record_flight(
            correlation_id, f"Agent:{message['sender']}", "DELIVERY_MAX_HOPS_EXCEEDED",
            f"dropped emit {message['msg_type']} -> {message['target']} at hop {hop} (max_hops={self._flow.binding.max_hops})")
        return None

    def _run_agent(
        self, agent: AgentBinding, version: BundleVersion, envelope: OrgEnvelope, context: DeliveryContext, cascade: Cascade,
        hops: dict[str, int | None],
    ) -> AgentTurnResult:
        """Runs the turn within the agent's concurrency limit, which its messages no longer count against."""
        with self._flow.acquire_target_permit_or_defer(envelope.target, context.internal, context.retry) or nullcontext():
            if envelope.envelope_id and not self._agent_messages.add(f"{envelope.target}\0{envelope.envelope_id}"):
                delivery_metrics().add_agent_rerun(version.org_name, envelope.target)
            def on_emit(message: dict[str, Any]) -> None:
                hops[message["envelope_id"]] = self._find_hop(message, envelope.correlation_id, context)

            activation = AgentActivation(
                agent, envelope.correlation_id, envelope.envelope_id, envelope.sender, envelope.msg_type,
                coerce_payload(agent.messages, envelope.msg_type, envelope.payload), on_emit)
            # Reserve a public request's place in the conversation's queue, so a full queue sheds it before any budget or
            # model work.
            conversation = self.agent_turns.find_conversation_lock(activation) if context.ingress_root else None
            with (self._admission.enter_key_wait(*conversation) if conversation else None) or nullcontext() as ingress_wait:
                self._files.register_envelope(
                    envelope.correlation_id, activation.msg_type, activation.payload, agent.messages)
                return self.agent_turns.run(
                    activation, retries_failed_turn=context.internal, ingress_wait=ingress_wait,
                    before_turn=lambda: self._batches.check_window_above(context, cascade))

    def _reject_unknown_target(self, version: BundleVersion, envelope: OrgEnvelope) -> None:
        self._record_flight(envelope.correlation_id, envelope.sender, "EMIT_TARGET_REMOVED",
                            f"{envelope.msg_type} -> {envelope.target} (target not found)")
        delivery_metrics().dropped_unknown_target({
            "org.name": version.org_name,
            "org.sender": envelope.sender,
            "org.target": envelope.target,
            "org.msg_type": envelope.msg_type,
        })
        raise UnknownEmitTargetError(envelope.target, envelope.sender, envelope.msg_type, envelope.correlation_id)

    def _record_depth(self, version: BundleVersion, envelope: OrgEnvelope, context: DeliveryContext, cascade: Cascade) -> None:
        depth = context.hop_depth
        cascade.max_depth = max(cascade.max_depth, depth)
        actor = version.actors.get(envelope.target)
        if actor is not None:
            version = self._instances.version_of(envelope.target, actor_instance_key(actor, envelope.payload))
        bound = version.verified_max_mailboxes
        if bound is not None and depth > bound and not cascade.bound_exceeded:
            cascade.bound_exceeded = True
            self._record_flight(envelope.correlation_id, envelope.target, "CASCADE_BOUND_EXCEEDED",
                                f"depth={depth} exceeds verified MaxMailboxes={bound}")

    def _start_span(self, version: BundleVersion, envelope: OrgEnvelope, context: DeliveryContext) -> Any:
        target = envelope.target
        return self._telemetry.start_span("org.delivery", {
            "org.name": version.org_name,
            "org.correlation_id": envelope.correlation_id,
            "org.envelope_id": envelope.envelope_id,
            "org.sender": envelope.sender,
            "org.target": target,
            "org.target.kind": ("actor" if target in version.actors else "agent" if target in version.agents
                                else "external" if target == "External" else "unknown"),
            "org.msg_type": envelope.msg_type,
            "org.cascade.depth": context.hop_depth,
        })


@contextmanager
def _timed_emit(version: BundleVersion) -> Iterator[None]:
    """An emit is an outbox effect too, but only its delivery takes time."""
    started = time.monotonic()
    try:
        yield
    finally:
        delivery_metrics().record_effect_latency(time.monotonic() - started, version.org_name, "emit_message")


class _RecentKeys:
    """Remembers the last few thousand agent messages of this process, to count reruns."""

    def __init__(self, capacity: int = 4096):
        self._capacity = capacity
        self._keys: OrderedDict[str, None] = OrderedDict()
        self._lock = threading.Lock()

    def add(self, key: str) -> bool:
        """False when the key was there already."""
        with self._lock:
            known = key in self._keys
            self._keys[key] = None
            self._keys.move_to_end(key)
            if len(self._keys) > self._capacity:
                self._keys.popitem(last=False)
            return not known
