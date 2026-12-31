"""What one delivery carries, and the work the outer graph queues for it.

LangGraph checkpoints that queue, so every value here converts to plain data and back. Two things never do: a delivery's
`Cascade`, and the lease in an `Attempt`. A resumed graph gets a new cascade and must take its leases again."""
from __future__ import annotations

from collections.abc import Callable
from dataclasses import dataclass, field, fields, replace
from typing import Any, NamedTuple

from autoorg_core.kernel import OrgEnvelope

from ..outbox_leases import _Lease


class CommittedBatch(NamedTuple):
    """An outbox batch and the actor instance that committed it."""
    actor_name: str
    key: str
    batch: dict[str, Any]


@dataclass(frozen=True)
class BatchRef:
    """A stored batch. Two references are equal when they name the same batch."""
    actor: str
    key: str
    batch_id: str
    correlation_id: str = field(compare=False)
    delivered_through: int = field(default=0, compare=False)

    @classmethod
    def of(cls, committed: CommittedBatch) -> BatchRef:
        batch = committed.batch
        return cls(committed.actor_name, committed.key, batch["batch_id"], batch["correlation_id"],
                   int(batch.get("delivered_through") or 0))

    @property
    def principal(self) -> str:
        return f"{self.actor}[{self.key}]"


@dataclass(frozen=True)
class SourceEffect:
    """The effect of a stored batch that a delivery carries out. Replays are numbered after the batch's effects."""
    batch: BatchRef
    index: int


@dataclass(frozen=True)
class DeliveryContext:
    """Immutable: a step that changes something passes a changed copy down."""

    hop_count: int = 0
    """Hops between the external message and this delivery, for `[delivery] max_hops`: an actor's emits, and messages from
    one agent to another."""

    hop_depth: int = 1
    """Turns between the external message and this delivery, for the cascade-depth metric and the verified mailbox bound."""

    inbox_root: str | None = None
    """The durable inbox entry this cascade belongs to. External outputs are attributed to it."""

    ingress_root: bool = False
    """The envelope is the root of a public ingress request, so `[ingress] max_waiters_per_key` applies."""

    internal: bool = False
    """This comes straight from a stored batch, which can retry it: a busy receiver defers it instead of making it wait.

    False below a stateless turn. `source` is then the effect that reached the stateless actor, so a retry would run that
    turn and its side effects again. Waiting can't deadlock: no turn waits for a delivery, so the receiver comes free. The
    exception is host code that submits a message from inside a turn, which must not lead back to that turn's actor."""

    retry: bool = False
    """The batch was deferred before, so it goes ahead of fresh work at the receiver."""

    source: SourceEffect | None = None
    """The stored effect that is delivered again if this delivery fails."""

    after_answer: bool = False
    """This follows from a role's answer to `source`, which may come after the retry window. Usually nothing was tried with an
    answer before, so the window doesn't apply."""

    commit_only: bool = False
    """The owner of a forwarded actor may answer at its commit. It then delivers the committed batch itself."""

    cascade: Cascade | None = field(default=None, repr=False, compare=False)
    """The running graph step. Never checkpointed."""

    @property
    def source_batch(self) -> BatchRef | None:
        return self.source.batch if self.source is not None else None

    def is_handoff_root(self, envelope: OrgEnvelope) -> bool:
        handoff = self.cascade.handoff if self.cascade is not None else None
        return handoff is not None and self.source is None and envelope.envelope_id == handoff.root_envelope_id

    def report_outcome(self, envelope: OrgEnvelope, outcome: str | None) -> None:
        """Records the outcome if the envelope is the root of a handoff."""
        if self.is_handoff_root(envelope):
            self.cascade.handoff.report(outcome)

    def for_stored_batch(self) -> DeliveryContext:
        """The context for delivering a batch this turn stored. The batch retries itself, so it has no source."""
        return DeliveryContext(hop_depth=self.hop_depth, inbox_root=self.inbox_root, cascade=self.cascade)

    def for_unstored_batch(self) -> DeliveryContext:
        """The context for delivering a stateless turn's batch. If that fails, this turn's own source is delivered again."""
        return replace(self, ingress_root=False, retry=False)

    def for_message(self, stored: SourceEffect | None, hop_count: int) -> DeliveryContext:
        """The context for a message a batch sends. `stored` is None when a stateless turn made the batch."""
        return replace(
            self, hop_count=hop_count, hop_depth=self.hop_depth + 1, internal=stored is not None,
            source=stored or self.source, commit_only=True)

    def for_agent_emits(self, hop_count: int) -> DeliveryContext:
        """The context for a message an agent emitted. The agent has finished, so receivers may be waited for.

        Only a stored batch would deliver these again, so without one a remote owner has to finish them before it answers."""
        return replace(
            self, hop_count=hop_count, hop_depth=self.hop_depth + 1, ingress_root=False, internal=False, retry=False,
            commit_only=self.source is not None)

    def for_role_answer(self) -> DeliveryContext:
        """The context for a role's answer or timeout. It comes from outside the organization, so it starts a new count of
        hops. Deferring it would ask the role again."""
        return DeliveryContext(inbox_root=self.inbox_root, source=self.source, after_answer=True, cascade=self.cascade)

    def to_state(self) -> dict[str, Any]:
        state = {f.name: getattr(self, f.name) for f in fields(self) if f.name != "cascade"}
        if self.source is not None:
            state["source"] = {"batch": _plain(self.source.batch), "index": self.source.index}
        return state

    @classmethod
    def from_state(cls, state: dict[str, Any], cascade: Cascade | None = None) -> DeliveryContext:
        source = state["source"]
        if source is not None:
            source = SourceEffect(BatchRef(**source["batch"]), source["index"])
        return cls(**{**state, "source": source, "cascade": cascade})


@dataclass(frozen=True)
class DeliverEnvelope:
    """Route one envelope to its receiver."""
    envelope: OrgEnvelope
    context: DeliveryContext
    is_emit: bool = False

    @property
    def owner(self) -> BatchRef | None:
        return self.context.source_batch

    def to_state(self) -> dict[str, Any]:
        return {"kind": "envelope", "envelope": _plain(self.envelope), "context": self.context.to_state(), "is_emit": self.is_emit}

    @classmethod
    def from_state(cls, state: dict[str, Any], cascade: Cascade) -> DeliverEnvelope:
        return cls(OrgEnvelope(**state["envelope"]), DeliveryContext.from_state(state["context"], cascade), state["is_emit"])


@dataclass(frozen=True)
class DeliverBatch:
    """Lease a stored batch and deliver it from its stored cursor."""
    committed: CommittedBatch
    context: DeliveryContext

    @property
    def owner(self) -> BatchRef | None:
        """None: no one has leased the batch yet, so dropping another delivery's work must keep this."""
        return None

    def to_state(self) -> dict[str, Any]:
        return {"kind": "batch", "committed": list(self.committed), "context": self.context.to_state()}

    @classmethod
    def from_state(cls, state: dict[str, Any], cascade: Cascade) -> DeliverBatch:
        return cls(CommittedBatch(*state["committed"]), DeliveryContext.from_state(state["context"], cascade))


@dataclass(frozen=True)
class ContinueBatch:
    """Deliver the effects from `start` on, now that the emit before them has reached its receiver."""
    committed: CommittedBatch
    context: DeliveryContext
    start: int
    is_stored: bool

    @property
    def owner(self) -> BatchRef | None:
        return BatchRef.of(self.committed) if self.is_stored else self.context.source_batch

    def to_state(self) -> dict[str, Any]:
        return {"kind": "continue", "committed": list(self.committed), "context": self.context.to_state(),
                "start": self.start, "is_stored": self.is_stored}

    @classmethod
    def from_state(cls, state: dict[str, Any], cascade: Cascade) -> ContinueBatch:
        return cls(CommittedBatch(*state["committed"]), DeliveryContext.from_state(state["context"], cascade),
                   state["start"], state["is_stored"])


@dataclass(frozen=True)
class AcknowledgeBatch:
    """Remove a stored batch: every receiver has committed. What those receivers stored is delivered after this."""
    owner: BatchRef

    def to_state(self) -> dict[str, Any]:
        return {"kind": "acknowledge", "batch": _plain(self.owner)}

    @classmethod
    def from_state(cls, state: dict[str, Any], cascade: Cascade) -> AcknowledgeBatch:
        return cls(BatchRef(**state["batch"]))


WorkItem = DeliverEnvelope | DeliverBatch | ContinueBatch | AcknowledgeBatch

_READ_ITEM: dict[str, Callable[[dict[str, Any], Any], WorkItem]] = {
    "envelope": DeliverEnvelope.from_state,
    "batch": DeliverBatch.from_state,
    "continue": ContinueBatch.from_state,
    "acknowledge": AcknowledgeBatch.from_state,
}


@dataclass(frozen=True)
class PendingApproval:
    """A role task waiting for its answer. `request` is what the graph's `interrupt()` shows the host."""
    request: dict[str, Any]
    context: DeliveryContext

    @property
    def owner(self) -> BatchRef:
        """The batch that asks again if the answer is lost: the source batch when a stateless actor asked."""
        request = self.request
        return self.context.source_batch or BatchRef(
            request["actor"], request["key"], request["batch_id"], request["correlation_id"])

    def to_state(self) -> dict[str, Any]:
        return {"request": self.request, "context": self.context.to_state()}

    @classmethod
    def from_state(cls, state: dict[str, Any], cascade: Cascade | None = None) -> PendingApproval:
        return cls(state["request"], DeliveryContext.from_state(state["context"], cascade))


@dataclass
class Handoff:
    """One `submit_external_with_handoff` or `deliver_pending` call, and what happened to its root.

    It ends with the call: a cascade that is resumed after an approval has no one waiting for a report."""
    root_envelope_id: str | None = None

    await_forwarded_cascade: bool = False
    """Forwarded hops answer only once the owner's whole cascade has drained."""

    outcome: str | None = None
    executed_pod: str | None = None

    cascade_on_owner: bool = False
    """Another pod committed the root and delivers its cascade."""

    pending: list[CommittedBatch] = field(default_factory=list)
    """What the root committed, left for the caller to deliver."""

    left_batches: bool = False
    """A batch was deferred, or another deliverer holds or took its lease."""

    def report(self, outcome: str | None, executed_pod: str | None = None) -> None:
        """The first report wins."""
        self.outcome = self.outcome or outcome or None
        self.executed_pod = self.executed_pod or executed_pod or None


@dataclass(frozen=True)
class Attempt:
    """The stored effect being delivered, and the lease that allows it."""
    source: SourceEffect
    lease: _Lease


@dataclass
class Cascade:
    """One step of the outer graph. LangGraph checkpoints `queue` and `approvals`; the rest exists only while the step runs."""
    thread_id: str

    stops_at_commit: bool = False
    """The caller delivers what the first stateful turn commits, so the step ends there."""

    handoff: Handoff | None = None
    queue: list[WorkItem] = field(default_factory=list)
    approvals: list[PendingApproval] = field(default_factory=list)

    attempt: Attempt | None = None
    """What to deliver again if the current item fails."""

    max_depth: int = 0
    bound_exceeded: bool = False

    @classmethod
    def from_state(cls, state: dict[str, Any], thread_id: str, handoff: Handoff | None = None) -> Cascade:
        cascade = cls(thread_id, bool(state.get("receiver_commit_only")), handoff)
        cascade.queue = [_READ_ITEM[item["kind"]](item, cascade) for item in state.get("queue") or []]
        cascade.approvals = [PendingApproval.from_state(item, cascade) for item in state.get("pending_role_tasks") or []]
        return cascade

    def to_state(self) -> dict[str, Any]:
        return {"queue": [item.to_state() for item in self.queue],
                "pending_role_tasks": [approval.to_state() for approval in self.approvals]}

    def drop(self, batch: BatchRef) -> None:
        """Removes everything the batch queues again when it is redelivered."""
        self.queue[:] = [item for item in self.queue if item.owner != batch]
        self.approvals[:] = [approval for approval in self.approvals if approval.owner != batch]

    def has_open_question(self, item: WorkItem) -> bool:
        """Whether a role still has to answer something the item's batch asked before the item. Only the running cascade
        knows that the question was asked, so deferring the item now would ask it again."""
        source = item.context.source if isinstance(item, DeliverEnvelope) else None
        return source is not None and any(
            approval.owner == source.batch
            and (approval.context.source is None or approval.context.source.index < source.index)
            for approval in self.approvals)

    def record_left_batch(self) -> None:
        if self.handoff is not None:
            self.handoff.left_batches = True


def _plain(value: Any) -> dict[str, Any]:
    return {f.name: getattr(value, f.name) for f in fields(value)}
