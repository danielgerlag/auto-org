"""
Domain-agnostic LangGraph Materializer Spike (`autoorg_langgraph`).
Loads a verified .NET-emitted `OrgBundle` JSON, validates cross-correlation actor safety,
wraps LangGraph `BaseStore` in a `CapabilityStoreProxy` (quarantining `propose`),
and materializes a genuine LangGraph `StateGraph` with native `interrupt()` human gates!
"""
from __future__ import annotations

from typing import Any, Callable, TypedDict
from langchain_core.runnables import RunnableConfig
from langgraph.checkpoint.memory import MemorySaver
from langgraph.graph import END, START, StateGraph
from langgraph.store.memory import InMemoryStore
from langgraph.types import interrupt

from autoorg_core.effects import decode_effect_ledger
from autoorg_core.kernel import ActorInstanceState, OrgContractViolationError, OrgEnvelope, PythonOrgStepKernel, actor_instance_key
from autoorg_core.value_types import coerce_payload

from .agent_runner import pin_agent_correlation_keys as _pin_agent_correlation_keys


class CapabilityStoreProxy:
    """Enforces .aorg memory_group ACLs over LangGraph's native BaseStore."""

    def __init__(self, store: InMemoryStore, bundle: dict[str, Any]):
        self._store = store
        self._groups = {g["name"]: g["grants"] for g in bundle["ir"]["memoryGroups"]}

    def _assert_perm(self, caller: str, group_names: list[str], store_name: str, mode: str) -> None:
        for gn in group_names:
            modes = self._groups.get(gn, {}).get(store_name, [])
            if mode in modes or (mode == "append" and "write" in modes):
                return
        raise PermissionError(f"Memory ACL deny: {caller} lacks '{mode}' on '{store_name}'")

    def read_canonical(self, caller: str, group_names: list[str], store_name: str) -> list[str]:
        self._assert_perm(caller, group_names, store_name, "read")
        items = self._store.search(("shared", store_name), limit=1000)
        return [it.value["entry"] for it in items]

    def propose(self, caller: str, group_names: list[str], store_name: str, entry: str) -> None:
        self._assert_perm(caller, group_names, store_name, "propose")
        import uuid
        key = f"prop_{uuid.uuid4().hex}"
        self._store.put(("staging", store_name), key, {"proposed_by": caller, "entry": entry})

    def append_direct(self, caller: str, group_names: list[str], store_name: str, entry: str) -> None:
        self._assert_perm(caller, group_names, store_name, "append")
        import uuid
        key = f"log_{uuid.uuid4().hex}"
        self._store.put(("shared", store_name), key, {"by": caller, "entry": entry})

    def curate_direct(self, caller: str, group_names: list[str], store_name: str, entry: str) -> int:
        self._assert_perm(caller, group_names, store_name, "curate")
        import uuid
        staged = list(self._store.search(("staging", store_name), limit=1000))
        if entry == "*":
            n = 0
            for it in staged:
                self._store.put(("shared", store_name), f"cur_{uuid.uuid4().hex}", {"by": it.value.get("proposed_by", caller), "entry": it.value["entry"]})
                self._store.delete(("staging", store_name), it.key)
                n += 1
            return n
        matched = next((it for it in staged if it.value.get("entry") == entry), None)
        author = matched.value.get("proposed_by", caller) if matched is not None else caller
        self._store.put(("shared", store_name), f"cur_{uuid.uuid4().hex}", {"by": author, "entry": entry})
        if matched is not None:
            self._store.delete(("staging", store_name), matched.key)
        return 1


class OrgGraphInput(TypedDict, total=False):
    correlation_id: str
    queue: list[dict[str, Any]]
    actor_states: dict[str, dict[str, Any]]
    processed_ids: dict[str, list[str]]
    stashed_envelopes: dict[str, list[dict[str, Any]]]
    external_outputs: list[dict[str, Any]]
    pending_approval: dict[str, Any] | None


class OrgGraphState(OrgGraphInput, total=False):
    effect_ledgers: dict[str, list[str]]
    pending_tools: list[dict[str, Any]]
    pending_queue: list[dict[str, Any]]


def assert_embedded_graph_safe(bundle: dict[str, Any]) -> None:
    """Statically refuses naive single-thread LangGraph embedding if the org has singleton actors."""
    singletons = [a["name"] for a in bundle["ir"]["actors"] if a.get("keyBy") is None]
    if singletons:
        raise ValueError(
            f"Cannot embed singleton actors {singletons} in single-thread LangGraph mode; use RayActorBackend or DaprActorBackend."
        )


def materialize_langgraph_org(
    bundle: dict[str, Any],
    *,
    judge_fn: Callable[[str, list[Any]], dict[str, Any]],
    agent_fn: Callable[[str, dict[str, Any], CapabilityStoreProxy], list[dict[str, Any]]],
    tool_fn: Callable[[str, str, dict[str, Any], str | None], Any],
    store: InMemoryStore | None = None,
    checkpointer: MemorySaver | None = None,
    pin_agent_correlation_keys: bool = True,
):
    assert_embedded_graph_safe(bundle)
    kernel = PythonOrgStepKernel(bundle)
    message_fields = {m["name"]: m["fields"] for m in bundle["ir"]["messages"]}
    backing_store = store or InMemoryStore()
    memory_proxy = CapabilityStoreProxy(backing_store, bundle)
    writers = {rule["actorName"] for rules in kernel.effects.rules.values() for rule in rules}

    def dispatch_node(state: OrgGraphState, config: RunnableConfig) -> dict[str, Any]:
        # A fresh invocation can replace the input queue, but not a committed turn's continuation.
        draining = bool(state.get("pending_queue"))
        queue = list(state["pending_queue"] if draining else state["queue"])
        actor_states = {k: dict(v) for k, v in state["actor_states"].items()}
        processed_ids = {k: list(v) for k, v in state["processed_ids"].items()}
        effect_ledgers = dict(state.get("effect_ledgers", {}))
        pending_tools = []
        stashed_map = {k: list(v) for k, v in state.get("stashed_envelopes", {}).items()}
        ext_out = list(state["external_outputs"])
        pending_approval = None

        while queue:
            raw_env = queue.pop(0)
            target = raw_env["target"]

            if target == "External":
                ext_out.append({**raw_env, "payload": coerce_payload(kernel.messages, raw_env["msg_type"], raw_env["payload"])})
                continue

            if target in kernel.agents:
                ag = kernel.agents[target]
                emitted = agent_fn(target, raw_env, memory_proxy)
                allowed_routes = {(r["msgType"], t) for r in ag["emits"] for t in r["targets"]}
                for out in emitted:
                    if (out["msg_type"], out["target"]) not in allowed_routes:
                        raise PermissionError(f"Agent '{target}' tried undeclared route {out}")
                    if pin_agent_correlation_keys:
                        pinned_payload = dict(out.get("payload") or {})
                        rejection = _pin_agent_correlation_keys(
                            message_fields[out["msg_type"]], raw_env.get("payload"), pinned_payload)
                        if rejection is not None:
                            raise PermissionError(f"Agent '{target}' emit {out['msg_type']} -> {out['target']}: {rejection}")
                        out = {**out, "payload": pinned_payload}
                    queue.append(out)
                continue

            if target in kernel.actors:
                actor = kernel.actors[target]
                key_field = actor["keyBy"]["name"] if actor.get("keyBy") else None
                ekey = actor_instance_key(actor, raw_env["payload"])
                state_key = f"{target}:{ekey}"
                if target in writers and ekey != config["configurable"]["thread_id"]:
                    raise OrgContractViolationError("EFFECT_VIOLATION: effect writer key must equal the embedded graph thread_id")
                if state_key in effect_ledgers and state_key not in actor_states:
                    raise OrgContractViolationError("EFFECT_VIOLATION: missing checkpoint state for effect writer")

                if state_key in actor_states:
                    restored_stash = [
                        OrgEnvelope(
                            envelope_id=u["envelope_id"],
                            correlation_id=state["correlation_id"],
                            sender=u["sender"],
                            target=u["target"],
                            msg_type=u["msg_type"],
                            payload=u["payload"],
                        )
                        for u in stashed_map.get(state_key, [])
                    ]
                    inst = ActorInstanceState(
                        fields=dict(actor_states[state_key]),
                        processed_envelope_ids=set(processed_ids.get(state_key, [])),
                        effect_ledger=decode_effect_ledger(effect_ledgers.get(state_key, [])),
                        stashed_envelopes=restored_stash,
                    )
                else:
                    inst = kernel.create_initial_state(target)
                    for u in stashed_map.get(state_key, []):
                        inst.stashed_envelopes.append(OrgEnvelope(
                            envelope_id=u["envelope_id"],
                            correlation_id=state["correlation_id"],
                            sender=u["sender"],
                            target=u["target"],
                            msg_type=u["msg_type"],
                            payload=u["payload"],
                        ))

                env = OrgEnvelope(
                    envelope_id=raw_env["envelope_id"],
                    correlation_id=state["correlation_id"],
                    sender=raw_env["sender"],
                    target=target,
                    msg_type=raw_env["msg_type"],
                    payload=raw_env["payload"],
                )
                sess = kernel.begin_turn(target, ekey, inst, env)
                step = sess.advance()
                while step["outcome"] == "need_effect":
                    eff = step["effect"]
                    if eff["kind"] == "judge":
                        val = judge_fn(eff["judgeName"], eff["evidence"])
                    elif eff["kind"] == "tool":
                        val = tool_fn(eff["tool"], eff["op"], eff["args"], None)
                    else:
                        raise ValueError(f"Unhandled effect {eff}")
                    step = sess.resume(step["continuation_id"], val)

                if step["outcome"] == "committed":
                    actor_states[state_key] = step["state"].fields
                    processed_ids[state_key] = list(step["state"].processed_envelope_ids)
                    if step["state"].effect_ledger:
                        effect_ledgers[state_key] = sorted(step["state"].effect_ledger)
                    else:
                        effect_ledgers.pop(state_key, None)
                    stashed_map[state_key] = [
                        {
                            "envelope_id": u.envelope_id,
                            "sender": u.sender,
                            "target": u.target,
                            "msg_type": u.msg_type,
                            "payload": u.payload,
                        }
                        for u in step["state"].stashed_envelopes
                    ]
                    for ob in step["outbox"]:
                        if ob["kind"] == "irreversible_tool":
                            if target in writers:
                                pending_tools.append(ob)
                            else:
                                tool_fn(ob["tool"], ob["op"], ob["args"], ob["idempotency_key"])
                        elif ob["kind"] == "append_memory":
                            memory_proxy.append_direct(target, actor["memoryGroups"], ob["memory"], ob["entry"])
                        elif ob["kind"] == "curate_memory":
                            memory_proxy.curate_direct(target, actor["memoryGroups"], ob["memory"], ob["entry"])
                        elif ob["kind"] == "emit":
                            queue.append({
                                "envelope_id": f"lg_{len(processed_ids[state_key])}_{len(queue)}",
                                "sender": target,
                                "target": ob["target"],
                                "msg_type": ob["msg_type"],
                                "payload": ob["payload"],
                            })
                        elif ob["kind"] == "request_approval":
                            pending_approval = {
                                "actor": target,
                                "key": ekey,
                                "key_field": key_field,
                                "role": ob["role"],
                                "bound_hash": ob["bound_hash"],
                            }
                    for unstashed in step.get("unstashed", []):
                        queue.append({
                            "envelope_id": unstashed.envelope_id,
                            "sender": unstashed.sender,
                            "target": unstashed.target,
                            "msg_type": unstashed.msg_type,
                            "payload": unstashed.payload,
                        })
                    if pending_approval is not None or pending_tools:
                        break
                elif step["outcome"] == "contract_violation" and step["code"] == "EFFECT_VIOLATION":
                    raise OrgContractViolationError(f"EFFECT_VIOLATION: {step['detail']}")
                elif step["outcome"] == "stashed":
                    stashed_map[state_key] = [
                        {
                            "envelope_id": u.envelope_id,
                            "sender": u.sender,
                            "target": u.target,
                            "msg_type": u.msg_type,
                            "payload": u.payload,
                        }
                        for u in step["state"].stashed_envelopes
                    ]

        if draining:
            remaining, queue = queue, state["queue"]
        elif pending_tools:
            remaining, queue = queue, []
        else:
            remaining = []
        return {
            "queue": queue,
            "pending_queue": remaining,
            "actor_states": actor_states,
            "processed_ids": processed_ids,
            "effect_ledgers": effect_ledgers,
            "pending_tools": pending_tools,
            "stashed_envelopes": stashed_map,
            "external_outputs": ext_out,
            "pending_approval": pending_approval,
        }

    def human_approval_gate_node(state: OrgGraphState) -> dict[str, Any]:
        req = state["pending_approval"]
        assert req is not None
        # Native LangGraph interrupt() pauses graph & persists checkpoint until resumed via Command(resume=...)!
        decision = interrupt(req)
        queue = list(state["queue"])
        if decision.get("approved"):
            queue.append({
                "envelope_id": f"apr_{req['role']}_{req['bound_hash']}",
                "sender": req["role"],
                "target": req["actor"],
                "msg_type": "ApprovalGranted",
                "payload": {
                    **({req["key_field"]: req["key"]} if req["key_field"] else {}),
                    "role": req["role"],
                    "payload_hash": req["bound_hash"],
                },
            })
        return {"queue": queue, "pending_approval": None}

    def deliver_tools(state: OrgGraphState) -> dict[str, Any]:
        # Persist intents and the ledger in the same graph step before calling adapters.
        for ob in state["pending_tools"]:
            tool_fn(ob["tool"], ob["op"], ob["args"], ob["idempotency_key"])
        return {"pending_tools": []}

    def route(state: OrgGraphState) -> str:
        if state.get("pending_tools"):
            return "deliver_tools"
        if state.get("pending_approval") is not None:
            return "human_gate"
        if state.get("pending_queue") or state.get("queue"):
            return "dispatch"
        return "done"

    builder = StateGraph(OrgGraphState, input_schema=OrgGraphInput)
    builder.add_node("dispatch", dispatch_node)
    builder.add_node("human_gate", human_approval_gate_node)
    builder.add_node("deliver_tools", deliver_tools)
    routes = {"human_gate": "human_gate", "dispatch": "dispatch", "done": END, "deliver_tools": "deliver_tools"}
    for source in (START, "dispatch", "deliver_tools"):
        builder.add_conditional_edges(source, route, routes)
    builder.add_edge("human_gate", "dispatch")

    compiled = builder.compile(checkpointer=checkpointer or MemorySaver(), store=backing_store)
    return compiled, memory_proxy, backing_store
