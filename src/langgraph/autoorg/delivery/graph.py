"""The outer LangGraph graph: drains a cascade's deliveries, and parks it at `interrupt()` while a role decides."""
from __future__ import annotations

from collections.abc import Callable
import threading
from typing import Any, TypedDict
import uuid

from langchain_core.runnables import RunnableConfig
from langgraph.errors import GraphBubbleUp
from langgraph.graph import END, START, StateGraph
from langgraph.types import Command, interrupt

from autoorg_core.actor_store import ActorStateStore
from autoorg_core.kernel import OrgEnvelope
from autoorg_core.telemetry import delivery_metrics

from ..outbox_leases import OutboxDeliveryLeases, _Lease
from .actor_instances import ActorInstances
from .approval_gates import ApprovalGates
from .batch_delivery import BatchDelivery
from .context import (
    AcknowledgeBatch, BatchRef, Cascade, CommittedBatch, ContinueBatch, DeliverBatch, DeliverEnvelope, DeliveryContext, Handoff,
    PendingApproval,
)
from .envelope_router import EnvelopeRouter
from .outbox_dispatcher import OutboxDispatcher

RoleTaskHandler = Callable[[dict[str, Any]], dict[str, Any]]


class _DeliveryState(TypedDict):
    """What LangGraph checkpoints between steps. `Cascade` reads and writes the two lists."""
    correlation_id: str
    queue: list[dict[str, Any]]
    pending_role_tasks: list[dict[str, Any]]
    receiver_commit_only: bool


class DeliveryGraph:
    """Every delivery runs on a graph thread. Its leases belong to that thread and are released when it ends; a parked
    thread keeps them.

    `role_task_handler` answers role tasks right away. Without one, each task parks its thread until `resume`."""

    def __init__(
        self,
        *,
        instances: ActorInstances,
        store: ActorStateStore,
        leases: OutboxDeliveryLeases,
        dispatcher: OutboxDispatcher,
        batches: BatchDelivery,
        router: EnvelopeRouter,
        record_flight: Callable[..., None],
        role_task_handler: RoleTaskHandler | None,
        checkpointer: Any,
    ):
        self._instances = instances
        self._store = store
        self._leases = leases
        self._dispatcher = dispatcher
        self._batches = batches
        self._router = router
        self._record_flight = record_flight
        self.role_task_handler = role_task_handler
        self._handoffs: dict[str, Handoff] = {}
        self._handoffs_lock = threading.Lock()
        self.gates = ApprovalGates(checkpointer)
        self._graph = self._build(checkpointer)
        self.gates.attach(self._graph)

    def _build(self, checkpointer: Any) -> Any:
        def route(state: _DeliveryState) -> str:
            if state.get("pending_role_tasks"):
                return "role_task"
            return "dispatch" if state.get("queue") else "done"

        steps = {"role_task": "role_task", "dispatch": "dispatch", "done": END}
        graph = StateGraph(_DeliveryState)
        graph.add_node("dispatch", self._dispatch)
        graph.add_node("role_task", self._await_role)
        graph.add_conditional_edges(START, route, steps)
        graph.add_conditional_edges("dispatch", route, steps)
        graph.add_edge("role_task", "dispatch")
        return graph.compile(checkpointer=checkpointer)

    # Entry points

    def submit(
        self, envelope: OrgEnvelope, context: DeliveryContext, thread_id: str | None, *, stops_at_commit: bool = False,
        handoff: Handoff | None = None,
    ) -> dict[str, Any]:
        if thread_id is None:
            with self.gates.select_thread(envelope.correlation_id, f"env:{envelope.envelope_id}") as selected:
                return self._start(envelope.correlation_id, selected, DeliverEnvelope(envelope, context), handoff, stops_at_commit)
        return self._start(envelope.correlation_id, thread_id, DeliverEnvelope(envelope, context), handoff, stops_at_commit)

    def deliver(
        self, committed: CommittedBatch, context: DeliveryContext, thread_id: str, handoff: Handoff | None = None,
    ) -> dict[str, Any]:
        """Delivers a stored batch and everything it causes."""
        return self._start(committed.batch["correlation_id"], thread_id, DeliverBatch(committed, context), handoff)

    def retry(self, actor_name: str, key: str, batch_id: str, correlation_id: str, inbox_root: str | None = None) -> None:
        """Delivers a deferred batch, unless it has been acknowledged since."""
        entry = self._store.load_one(actor_name, key)
        batch = next((b for b in entry.pending_batches if b["batch_id"] == batch_id), None) if entry is not None else None
        if batch is not None:
            # Concurrent retries of one correlation need their own threads, or one would release the other's leases.
            self.deliver(CommittedBatch(actor_name, key, batch), DeliveryContext(retry=True, inbox_root=inbox_root),
                         f"{correlation_id}#retry:{batch_id}:{uuid.uuid4().hex[:8]}")

    def recover(self, committed: CommittedBatch) -> bool:
        """Delivers a batch left by an earlier delivery, or answers the approval it is parked on. False when another
        deliverer has it."""
        actor_name, key, batch = committed
        corr_id, batch_id = batch["correlation_id"], batch["batch_id"]
        parked = self.gates.find_for_batch(corr_id, batch_id)
        approval = PendingApproval.from_state(parked[1].values["pending_role_tasks"][0]) if parked else None
        if approval is not None and approval.owner.batch_id != batch_id and self._is_stored(approval):
            # The thread waits for the answer to another batch's question. Only that batch may continue it, or two recoveries
            # could ask at the same time. Once it is gone, nobody will.
            if self._is_waiting(approval.owner):
                return False
            parked = approval = None
        # A new thread id, so that a late cleanup of this recovery can't release its successor.
        thread_id = parked[0] if parked else f"{corr_id}#batch:{batch_id}:{uuid.uuid4().hex}"
        with self.gates.running(thread_id):
            lease = self._leases.acquire_durable(actor_name, key, batch, thread_id)
            if lease is None:
                return False
            held = self._leases.thread_leases(thread_id) if parked else (lease,)
            try:
                if parked is not None:
                    self.gates.track(corr_id, thread_id, True)
                    if self.role_task_handler is None:
                        return True
                    if lease not in held:
                        return False
                    answer = self.role_task_handler(parked[1].interrupts[0].value)
                    if not self._leases.verify_acquisition(lease):
                        return False
                    graph_input: Any = self._resume_command(approval.request, answer)
                else:
                    graph_input = self._dispatch_recovered(committed, thread_id, lease)
            except BaseException as exc:
                self._abort(exc, held, lease, approval)
                raise
            self._run(corr_id, thread_id, graph_input, recovery_lease=lease)
            return True

    def _resume_command(self, request: dict[str, Any], answer: dict[str, Any]) -> Command:
        # LangGraph persists resume values before the interrupted node runs. Reject a bad answer
        # here so it cannot be replayed by the checkpointer on every subsequent attempt.
        self._dispatcher.validate_role_answer(request, answer)
        return Command(resume=answer)

    def resume(self, correlation_id: str, thread_id: str, request: dict[str, Any],
               answer: dict[str, Any]) -> dict[str, Any]:
        """Continues a parked thread with the answer to its approval."""
        return self._run(correlation_id, thread_id, self._resume_command(request, answer))

    def report_forwarded_outcome(self, envelope_id: str, outcome: str | None, executed_pod: str | None) -> None:
        if not envelope_id:
            return
        with self._handoffs_lock:
            handoffs = [handoff for handoff in self._handoffs.values() if handoff.root_envelope_id == envelope_id]
        for handoff in handoffs:
            handoff.report(outcome, executed_pod)

    # Running a thread

    def _start(
        self, correlation_id: str, thread_id: str, item: DeliverEnvelope | DeliverBatch, handoff: Handoff | None,
        stops_at_commit: bool = False,
    ) -> dict[str, Any]:
        graph_input = _graph_input(correlation_id, Cascade(thread_id, queue=[item]), stops_at_commit)
        if handoff is None:
            return self._run(correlation_id, thread_id, graph_input)
        with self._handoffs_lock:
            self._handoffs[thread_id] = handoff
        try:
            return self._run(correlation_id, thread_id, graph_input)
        finally:
            with self._handoffs_lock:
                self._handoffs.pop(thread_id, None)

    def _dispatch_recovered(self, committed: CommittedBatch, thread_id: str, lease: _Lease) -> dict[str, Any]:
        """Dispatches up to the batch's first emit under the lease recovery already holds. The graph does the rest."""
        cascade = Cascade(thread_id)
        try:
            self._batches.deliver_leased(committed, DeliveryContext(cascade=cascade), cascade, lease)
        except Exception as exc:
            self._batches.fail(cascade, exc)
            raise
        return _graph_input(committed.batch["correlation_id"], cascade)

    def _run(
        self, correlation_id: str, thread_id: str, graph_input: Any, *, recovery_lease: _Lease | None = None,
    ) -> dict[str, Any]:
        with self.gates.running(thread_id):
            return self._run_reserved(correlation_id, thread_id, graph_input, recovery_lease)

    def _run_reserved(
        self, correlation_id: str, thread_id: str, graph_input: Any, recovery_lease: _Lease | None,
    ) -> dict[str, Any]:
        config = self.gates.thread_config(thread_id, correlation_id)
        held = approval = lease = None
        try:
            result = self._graph.invoke(graph_input, config=config)
            while "__interrupt__" in result:
                self.gates.track(correlation_id, thread_id, True)
                if self.role_task_handler is None:
                    break
                approval = PendingApproval.from_state(result["pending_role_tasks"][0])
                lease = None
                if self._is_stored(approval):
                    batch = approval.owner
                    lease = self._leases.delivery_lease(batch.actor, batch.key, batch.batch_id, correlation_id, thread_id)
                    if lease is None:
                        break
                # While the handler runs, recovery can acknowledge this batch and park another one on this thread. Only
                # the leases held now may be released if the handler fails.
                held = self._leases.thread_leases(thread_id)
                if lease is not None and lease not in held:
                    break
                answer = self.role_task_handler(result["__interrupt__"][0].value)
                if lease is not None and not self._leases.verify_acquisition(lease):
                    break
                command = self._resume_command(approval.request, answer)
                held = approval = None  # The next graph step may acquire additional batches.
                result = self._graph.invoke(command, config=config)
        except BaseException as exc:
            # A failed handler belongs to the batch that asked. The graph's steps record their own failures.
            self._abort(exc, self._leases.thread_leases(thread_id) if held is None else held,
                        lease if approval is not None and lease is not None else recovery_lease, approval)
            raise
        is_parked = "__interrupt__" in result
        self.gates.track(correlation_id, thread_id, is_parked)
        if not is_parked:
            # Batches this thread leased but never acknowledged go back to the reaper immediately.
            self._leases.release_thread(thread_id)
        elif self.role_task_handler is None:
            request = result["pending_role_tasks"][0]["request"]
            self._record_flight(correlation_id, f"RoleTask:{request['role']}", "ROLE_TASK_PARKED",
                                f"actor={request['actor']}[{request['key']}] task={request['task']} hash={request['bound_hash']}")
        return result

    def _is_waiting(self, ref: BatchRef) -> bool:
        entry = self._store.load_one(ref.actor, ref.key)
        return any(b["batch_id"] == ref.batch_id and not b.get("dead") for b in entry.pending_batches) if entry is not None else False

    def _is_stored(self, approval: PendingApproval) -> bool:
        return not self._instances.current.actors[approval.owner.actor].get("isStateless")

    def _abort(
        self, exc: BaseException, held: tuple[_Lease, ...], failed: _Lease | None,
        approval: PendingApproval | None = None,
    ) -> None:
        try:
            if failed is not None:
                # The attempt has to be recorded under the live lease, before it is released.
                self._batches.fail_leased(failed, exc, approval)
        finally:
            self._leases.release_acquisitions(held)

    # Graph nodes

    def _dispatch(self, state: _DeliveryState, config: RunnableConfig) -> dict[str, Any]:
        thread_id = config["configurable"]["thread_id"]
        with self._handoffs_lock:
            handoff = self._handoffs.get(thread_id)
        cascade = Cascade.from_state(state, thread_id, handoff)
        try:
            self._drain(cascade)
        except GraphBubbleUp:
            raise
        except Exception as exc:
            self._batches.fail(cascade, exc)
            raise
        finally:
            if cascade.max_depth > 0:
                delivery_metrics().record_cascade_depth(cascade.max_depth, self._instances.current.org_name)
        return cascade.to_state()

    def _drain(self, cascade: Cascade) -> None:
        """Works through the queue until it is empty or has to wait for a role."""
        while cascade.queue:
            cascade.attempt = None
            item = cascade.queue[0]
            if (cascade.approvals and isinstance(item, AcknowledgeBatch)) or cascade.has_open_question(item):
                return
            cascade.queue.pop(0)
            if isinstance(item, AcknowledgeBatch):
                self._batches.acknowledge(item, cascade)
            elif isinstance(item, DeliverEnvelope):
                if item.context.source is None or self._batches.hold(
                        item.context.source, cascade, item.context.after_answer):
                    self._router.route(item, cascade)
            else:
                dispatched = (self._batches.resume(item, cascade) if isinstance(item, ContinueBatch)
                              else self._batches.deliver(item, cascade))
                if dispatched and cascade.approvals:
                    return

    def _await_role(self, state: _DeliveryState, config: RunnableConfig) -> dict[str, Any]:
        cascade = Cascade.from_state(state, config["configurable"]["thread_id"])
        approval = cascade.approvals.pop(0)
        request, batch = approval.request, approval.owner
        submission = interrupt(request)
        if not self._leases.owns(
                batch.actor, batch.key, batch.batch_id, request["correlation_id"], cascade.thread_id, verify=True):
            self._record_flight(request["correlation_id"], f"RoleTask:{request['role']}", "ROLE_TASK_ABANDONED",
                                f"batch {batch.batch_id} is delivered by another deliverer")
            cascade.drop(batch)
            return cascade.to_state()
        message = self._dispatcher.settle_role_task(request, submission)
        if message is not None:
            cascade.queue.insert(0, DeliverEnvelope(message, approval.context.for_role_answer()))
        return cascade.to_state()


def _graph_input(correlation_id: str, cascade: Cascade, stops_at_commit: bool = False) -> dict[str, Any]:
    return {"correlation_id": correlation_id, "receiver_commit_only": stops_at_commit, **cascade.to_state()}
