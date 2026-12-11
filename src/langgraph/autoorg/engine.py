"""
Full Plane 1 Python/LangGraph Engine (`AutoOrgLangGraphEngine`).
Consumes the exact same .NET-built `*.orgir.json` OrgBundle and `bindings/aorg.<env>.toml`
as Microsoft Agent Framework (.NET), orchestrating:
  - Pure Sans-I/O `PythonOrgStepKernel` (two-phase Outbox + idempotency keys + dedup + `stash_until`)
  - Native LangGraph `StateGraph` per agent + outer LangGraph `interrupt()` human approval gates
  - Concrete `ScopedMemoryBroker` (`json_kv`, `artifact_dir`, `foundry_embeddings`, `jsonl_hash_log`, `private_memory`)
  - Persistent `thread_by(...)` conversation threads
"""
from __future__ import annotations

import json
import os
from pathlib import Path
from typing import Any, Callable, TypedDict
from langgraph.checkpoint.memory import MemorySaver
from langgraph.graph import END, START, StateGraph
from langgraph.types import Command, interrupt

from .bindings import load_bindings, validate_tunables
from .foundry_drivers import (
    FoundryJudgeDriver,
    InMemoryThreadStore,
    JsonDirThreadStore,
    LangGraphFoundryAgentRunner,
    ThreadStore,
    create_foundry_openai_client,
)
from .kernel import ActorInstanceState, OrgEnvelope, PythonOrgStepKernel
from .memory_backends import ScopedMemoryBroker


class _OuterOrgState(TypedDict):
    correlation_id: str
    queue: list[dict[str, Any]]
    pending_approval: dict[str, Any] | None


class AutoOrgLangGraphEngine:
    def __init__(
        self,
        bundle: dict[str, Any],
        bindings_path: str | Path,
        tools: dict[str, Callable[[str, dict[str, Any], dict[str, Any]], Any]] | None = None,
        approval_handler: Callable[[dict[str, Any]], dict[str, Any]] | None = None,
        externs: dict[str, Callable[[dict[str, Any]], Any]] | None = None,
        on_external_output: Callable[[dict[str, Any]], None] | None = None,
    ):
        self.bundle = bundle
        self.ir = bundle["ir"]
        bpath = Path(bindings_path).resolve()
        self.bindings = load_bindings(bpath)
        self.tunable_overrides = validate_tunables(self.bindings, bundle)
        base_dir = bpath.parent

        endpoint = os.environ.get("FOUNDRY_ENDPOINT") or self.bindings.get("foundry", {}).get("endpoint", "")
        self.openai_client = create_foundry_openai_client(endpoint)

        def embed_factory(deployment: str):
            def _embed(text: str) -> list[float] | None:
                try:
                    r = self.openai_client.embeddings.create(model=deployment, input=text)
                    return list(r.data[0].embedding)
                except Exception:
                    return None
            return _embed

        self.memory = ScopedMemoryBroker(
            bundle,
            memory_bindings=self.bindings.get("memories", {}),
            base_dir=base_dir,
            embed_factory=embed_factory,
        )

        th_cfg = self.bindings.get("threads")
        if th_cfg and th_cfg.get("backend") == "json_dir":
            rel = th_cfg.get("path", "data/threads")
            tdir = Path(rel) if Path(rel).is_absolute() else (base_dir / rel).resolve()
            self.threads: ThreadStore = JsonDirThreadStore(tdir)
        else:
            self.threads = InMemoryThreadStore()

        self.kernel = PythonOrgStepKernel(bundle, self.tunable_overrides or None)
        self.tools = tools or {}
        self.externs = externs or {}
        self.on_external_output = on_external_output
        self.approval_handler = approval_handler
        self.flight_log: list[dict[str, Any]] = []
        self.external_outputs: list[dict[str, Any]] = []
        self.escalations: list[str] = []
        self.actor_states: dict[str, dict[str, ActorInstanceState]] = {a["name"]: {} for a in self.ir["actors"]}

        model_tiers = self.bindings.get("models", {}).get("tiers", {})
        decision_tiers = self.bindings.get("judges", {}).get("decision_tiers", {})
        self.judge_driver = FoundryJudgeDriver(self.openai_client, decision_tiers)
        self.agent_runner = LangGraphFoundryAgentRunner(
            bundle=bundle,
            client=self.openai_client,
            model_tiers=model_tiers,
            memory=self.memory,
            threads=self.threads,
            tools_registry=self.tools,
            tunable_overrides=self.tunable_overrides or None,
            record_flight=self._record_flight,
        )

        self._checkpointer = MemorySaver()
        self._outer_graph = self._build_outer_langgraph()

    @classmethod
    def from_files(
        cls,
        bundle_path: str | Path,
        bindings_path: str | Path,
        tools: dict[str, Callable[[str, dict[str, Any], dict[str, Any]], Any]] | None = None,
        approval_handler: Callable[[dict[str, Any]], dict[str, Any]] | None = None,
        externs: dict[str, Callable[[dict[str, Any]], Any]] | None = None,
        on_external_output: Callable[[dict[str, Any]], None] | None = None,
    ) -> AutoOrgLangGraphEngine:
        bundle = json.loads(Path(bundle_path).read_text(encoding="utf-8"))
        return cls(
            bundle,
            bindings_path,
            tools=tools,
            approval_handler=approval_handler,
            externs=externs,
            on_external_output=on_external_output,
        )

    def _record_flight(self, corr_id: str, principal: str, kind: str, detail: str) -> None:
        self.flight_log.append({
            "correlation_id": corr_id,
            "principal": principal,
            "event_kind": kind,
            "detail": detail,
        })

    def get_external_outputs(self, correlation_id: str | None = None) -> list[dict[str, Any]]:
        if correlation_id is None:
            return list(self.external_outputs)
        return [e for e in self.external_outputs if e["correlation_id"] == correlation_id]

    def get_actor_state(self, actor_name: str, key: str) -> dict[str, Any] | None:
        st = self.actor_states.get(actor_name, {}).get(key)
        return dict(st.fields) if st is not None else None

    def _build_outer_langgraph(self):
        def dispatch_node(state: dict[str, Any]) -> dict[str, Any]:
            corr_id = state["correlation_id"]
            queue = list(state["queue"])
            pending_approval = None

            while queue:
                raw = queue.pop(0)
                target = raw["target"]

                if target == "External":
                    out_ev = {
                        "correlation_id": corr_id,
                        "sender": raw["sender"],
                        "msg_type": raw["msg_type"],
                        "payload": raw["payload"],
                    }
                    self.external_outputs.append(out_ev)
                    self._record_flight(corr_id, raw["sender"], "EXTERNAL_OUT", f"{raw['msg_type']}({raw['payload']})")
                    if self.on_external_output is not None:
                        self.on_external_output(out_ev)
                    continue

                if target in self.kernel.agents:
                    ag = self.kernel.agents[target]
                    emitted, escalated = self.agent_runner.run_agent(corr_id, raw["sender"], ag, raw["msg_type"], raw["payload"])
                    if escalated and not emitted:
                        self.escalations.append(f"{ag['escalatesToRole']}:{corr_id}:AgentEscalated")
                    for em in emitted:
                        queue.append(em)
                    continue

                if target in self.kernel.actors:
                    actor = self.kernel.actors[target]
                    key_field = actor["keyBy"]["name"] if actor.get("keyBy") else None
                    ekey = str(raw["payload"].get(key_field, corr_id)) if key_field else corr_id
                    st = self.actor_states[target].get(ekey) or self.kernel.create_initial_state(target)

                    env = OrgEnvelope(
                        envelope_id=raw["envelope_id"],
                        correlation_id=corr_id,
                        sender=raw["sender"],
                        target=target,
                        msg_type=raw["msg_type"],
                        payload=raw["payload"],
                    )
                    sess = self.kernel.begin_turn(target, ekey, st, env)
                    step = sess.advance()
                    while step["outcome"] == "need_effect":
                        eff = step["effect"]
                        if eff["kind"] == "judge":
                            jdecl = self.kernel.judges[eff["judgeName"]]
                            jval, jsumm, jms = self.judge_driver.evaluate(jdecl, eff["evidence"])
                            self._record_flight(corr_id, f"Judge:{jdecl['name']}", "JUDGE_EVAL", f"{jsumm} [{jms}ms]")
                            val = jval
                        elif eff["kind"] == "tool":
                            ctx = {"correlation_id": corr_id, "caller_principal": target, "idempotency_key": None}
                            val = self.tools[eff["tool"]](eff["op"], ctx, eff["args"])
                            self._record_flight(corr_id, f"Tool:{eff['tool']}.{eff['op']}", "ACTOR_TOOL_CALL", f"caller={target} => {val}")
                        elif eff["kind"] == "extern":
                            val = self.externs[eff["externName"]](eff["args"])
                            self._record_flight(corr_id, f"Extern:{eff['externName']}", "ACTOR_EXTERN_CALL", f"caller={target} => {val}")
                        else:
                            raise ValueError(f"Unsupported pre-commit effect {eff}")
                        step = sess.resume(step["continuation_id"], val)

                    if step["outcome"] == "committed":
                        self.actor_states[target][ekey] = step["state"]
                        self._record_flight(corr_id, f"{target}[{ekey}]", "ACTOR_TURN", f"on {raw['msg_type']} from {raw['sender']}")
                        for ob in step["outbox"]:
                            if ob["kind"] == "irreversible_tool":
                                ctx = {"correlation_id": corr_id, "caller_principal": target, "idempotency_key": ob["idempotency_key"]}
                                res = self.tools[ob["tool"]](ob["op"], ctx, ob["args"])
                                self._record_flight(corr_id, f"Tool:{ob['tool']}.{ob['op']}", "OUTBOX_IRREVERSIBLE_CALL", f"idem={ob['idempotency_key']} => {res}")
                            elif ob["kind"] == "append_memory":
                                self.memory.append_direct(target, actor["memoryGroups"], ob["memory"], ob["entry"])
                                self._record_flight(corr_id, f"Memory:{ob['memory']}", "MEMORY_APPEND", ob["entry"])
                            elif ob["kind"] == "emit":
                                queue.append({
                                    "envelope_id": f"lg_act_{corr_id}_{len(self.flight_log)}_{len(queue)}",
                                    "sender": target,
                                    "target": ob["target"],
                                    "msg_type": ob["msg_type"],
                                    "payload": ob["payload"],
                                })
                            elif ob["kind"] == "escalate":
                                self.escalations.append(f"{ob['role']}:{ekey}:{ob['reason']}")
                                self._record_flight(corr_id, f"Escalate:{ob['role']}", "ESCALATED", ob["reason"])
                            elif ob["kind"] == "request_approval":
                                self._record_flight(corr_id, f"HumanGate:{ob['role']}", "APPROVAL_REQUESTED", f"actor={target}[{ekey}] hash={ob['bound_hash']}")
                                pending_approval = {
                                    "correlation_id": corr_id,
                                    "actor": target,
                                    "key": ekey,
                                    "key_field": key_field or "task_id",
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
                        if pending_approval is not None:
                            break
                    elif step["outcome"] == "stashed":
                        self.actor_states[target][ekey] = step["state"]
                    elif step["outcome"] == "guard_blocked":
                        self._record_flight(corr_id, f"{target}[{ekey}]", "ACTOR_GUARD_BLOCK", f"on {raw['msg_type']}")
                    elif step["outcome"] == "duplicate":
                        self._record_flight(corr_id, f"{target}[{ekey}]", "DUPLICATE_IGNORED", f"env={raw['envelope_id']}")

            return {"queue": queue, "pending_approval": pending_approval}

        def human_gate_node(state: dict[str, Any]) -> dict[str, Any]:
            req = state["pending_approval"]
            decision = interrupt(req)
            queue = list(state["queue"])
            if decision.get("approved"):
                self._record_flight(req["correlation_id"], f"Role:{req['role']}", "APPROVAL_GRANTED", f"by={decision.get('principal', 'human')} reason={decision.get('reason', '')}")
                queue.append({
                    "envelope_id": f"lg_apr_{req['role']}_{req['bound_hash']}",
                    "sender": req["role"],
                    "target": req["actor"],
                    "msg_type": "ApprovalGranted",
                    "payload": {
                        req["key_field"]: req["key"],
                        "role": req["role"],
                        "payload_hash": req["bound_hash"],
                    },
                })
            else:
                self._record_flight(req["correlation_id"], f"Role:{req['role']}", "APPROVAL_REJECTED", decision.get("reason", "rejected"))
            return {"queue": queue, "pending_approval": None}

        def route(state: dict[str, Any]) -> str:
            if state.get("pending_approval") is not None:
                return "human_gate"
            if state.get("queue"):
                return "dispatch"
            return "done"

        gb = StateGraph(_OuterOrgState)
        gb.add_node("dispatch", dispatch_node)
        gb.add_node("human_gate", human_gate_node)
        gb.add_edge(START, "dispatch")
        gb.add_conditional_edges("dispatch", route, {"human_gate": "human_gate", "dispatch": "dispatch", "done": END})
        gb.add_edge("human_gate", "dispatch")
        return gb.compile(checkpointer=self._checkpointer)

    def submit_external(
        self,
        correlation_id: str,
        external_sender: str,
        target: str,
        msg_type: str,
        payload: dict[str, Any],
    ) -> dict[str, Any]:
        self._record_flight(correlation_id, f"World:{external_sender}", "EXTERNAL_IN", f"{msg_type} -> {target}")
        cfg = {"configurable": {"thread_id": correlation_id}}
        result = self._outer_graph.invoke({
            "correlation_id": correlation_id,
            "queue": [{
                "envelope_id": f"ext_{correlation_id}",
                "sender": external_sender,
                "target": target,
                "msg_type": msg_type,
                "payload": payload,
            }],
            "pending_approval": None,
        }, config=cfg)

        # If paused on a native LangGraph interrupt() and an approval_handler is provided, resolve & resume!
        while "__interrupt__" in result and self.approval_handler is not None:
            req = result["__interrupt__"][0].value
            decision = self.approval_handler(req)
            result = self._outer_graph.invoke(Command(resume=decision), config=cfg)

        return result
