"""The run_scenario wire operation. Only the outside world is scripted."""
from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
from copy import deepcopy
from dataclasses import replace
from itertools import count
from pathlib import Path
from threading import Event
from types import SimpleNamespace
from typing import Any, Callable

from .actor_store import serialize_actor_entry
from .bindings import load_bindings
from .schedulers import InMemoryReminderStore
from .value_types import to_json_value


class _Failure(Exception):
    def __init__(self, status: int, message: str):
        super().__init__(message)
        self.status_code = status


class _Driver:
    ready = True
    supports_judges = True

    def __init__(self, name: str, scenario: _Scenario):
        self.name = name
        self.scenario = scenario
        self.retry = SimpleNamespace(max_retries=3, all_transient=False, wait=self._wait)

    def validate(self, bindings: Any) -> None:
        pass

    def embedding_rank(self) -> None:
        return None

    def close(self) -> None:
        pass

    def _wait(self, seconds: float) -> None:
        self.scenario.retry_due = self.scenario.elapsed + int(seconds * 1000)
        self.scenario.observe("modelRetry", delayMs=int(seconds * 1000))
        self.scenario.pause("modelRetry")

    def evaluate_judge(self, judge: dict[str, Any], evidence: list[Any]) -> tuple:
        a = self.scenario.answer("judges", judge["name"], "judge", name=judge["name"], evidence=evidence)
        return a.get("result", {}), "scripted", 0, a.get("inputTokens", 0), a.get("outputTokens", 0)

    def run_turn(self, request: Any) -> Any:
        deployment = request.tier.deployment
        a = self.scenario.answer(
            "models", deployment, "model", deployment=deployment, correlationId=request.correlation_id,
            agent=request.agent_name, instructions=request.instructions, tools=[t["name"] for t in request.tools],
            messages=[{"role": m["role"], "text": m.get("content")} for m in request.messages],
        )
        calls = []
        text = a.get("text", "done")
        if call := a.get("call"):
            text = ""
            calls.append({"id": f"call-{len(request.messages)}", "name": call["name"], "arguments": call.get("args", {})})
        return SimpleNamespace(
            messages=[{"role": "assistant", "content": text, "tool_calls": calls}], tool_calls=calls, refusal=None,
            input_tokens=a.get("inputTokens", 0), output_tokens=a.get("outputTokens", 0), text=text,
        )


class _Scenario:
    def __init__(self, request: dict[str, Any]):
        self.request = request
        self.elapsed = 0
        self.retry_due = 0
        self.positions: dict[tuple[str, str], int] = {}
        self.correlations: dict[str, None] = {}
        self.observations: list[dict[str, Any]] = []
        self.paused: dict[str, Event] = {}
        self.boundary = Event()
        self.closing = False
        self.invalid: str | None = None

    def observe(self, kind: str, **data: Any) -> None:
        self.observations.append({"kind": kind, **to_json_value(data)})

    def pause(self, name: str) -> None:
        if self.closing:
            raise RuntimeError("Scenario closed")
        if name in self.paused:
            self.invalid = f"Duplicate pause: {name}"
            raise ValueError(self.invalid)
        gate = self.paused[name] = Event()
        self.boundary.set()
        gate.wait()
        if self.closing:
            raise RuntimeError("Scenario closed")

    def answer(self, section: str, key: str, kind: str, /, **data: Any) -> dict[str, Any]:
        index = self.positions.get((section, key), 0)
        self.positions[section, key] = index + 1
        script = self.request.get(section, {}).get(key, [{}])
        answer = script[min(index, len(script) - 1)]
        self.observe(kind, index=index, answer=answer, **data)
        if "pause" in answer:
            self.pause(answer["pause"])
        failure = answer.get("failure")
        if failure is None:
            return answer
        if failure == "unknown":
            raise RuntimeError(failure)
        if failure not in ("temporary", "permanent"):
            self.invalid = "Unknown failure"
            raise ValueError(self.invalid)
        raise _Failure(503 if failure == "temporary" else 400, failure)

    def tool(self, name: str) -> Callable:
        def invoke(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> Any:
            a = self.answer("tools", f"{name}.{op}", "tool", tool=name, op=op, args=args,
                            correlationId=ctx["correlation_id"], callerPrincipal=ctx["caller_principal"],
                            callerKey=ctx.get("caller_key"), idempotencyKey=ctx.get("idempotency_key"))
            return a.get("result", "ok")
        return invoke

    def extern(self, name: str) -> Callable:
        return lambda args: self.answer("externs", name, "extern", name=name, args=args).get("result")

    def role(self, req: dict[str, Any]) -> dict[str, Any]:
        a = self.answer("roles", req["task"], "role", correlationId=req["correlation_id"], actor=req["actor"],
                        key=req["key"], role=req["role"], task=req["task"], boundHash=req["bound_hash"],
                        contextArgs=req["context_args"], taskId=req["task_id"])
        return {"response": a.get("response", {}), "principal": a.get("principal", "operator"),
                "timed_out": a.get("timedOut", False), "reason": a.get("reason", "expired")}

    def output(self, o: dict[str, Any]) -> None:
        self.observe("output", envelopeId=o["envelope_id"], rootEnvelopeId=o.get("root_envelope_id"),
                     correlationId=o["correlation_id"], sender=o["sender"], msgType=o["msg_type"], payload=o["payload"])

    def committed(self, env: Any, key: str, state: Any, batch: dict[str, Any] | None) -> None:
        self.observe("commit", correlationId=env.correlation_id, envelopeId=env.envelope_id, msgType=env.msg_type,
                     actorName=env.target, key=key, state=state.fields, batch=batch)

    def execute(self, step: dict[str, Any]) -> None:
        engine = self.engine
        op = step["op"]
        try:
            if op == "submit":
                e = step["envelope"]
                self.correlations[e["correlationId"]] = None
                engine.submit_external(e["correlationId"], e["sender"], e["target"], e["msgType"],
                                       e.get("payload", {}), envelope_id=e["envelopeId"])
            elif op == "advance":
                self.elapsed += step["ms"]
            elif op == "pollReminders":
                engine.poll_due_reminders()
            elif op == "retry":
                engine.recover_pending_outboxes()
            elif op == "hotSwap":
                engine.hot_swap_bundle(step["bundle"])
            elif op == "upgrade":
                engine.upgrade_bundle(step["bundle"], step.get("policy", "migrate_in_place"))
            elif op == "seed":
                engine.memory.seed_kv(step["store"], step["key"], step["value"])
            else:
                agent = next(a for a in engine.ir["agents"] if a["name"] == step["agent"])
                scope = (agent["name"], agent["memoryGroups"], step["store"])
                if op == "read":
                    self.observe("read", entries=engine.memory.read_canonical(*scope))
                elif op == "write":
                    engine.memory.write_canonical(*scope, step.get("key"), step["value"])
                else:
                    engine.memory.propose(*scope, step["value"])
        except Exception as exc:
            self.observe("error", type=type(exc).__name__, message=str(exc))
        finally:
            self.boundary.set()

    def snapshot(self, event_start: int) -> dict[str, Any]:
        e = self.engine
        budgets = (e.budgets.peek_snapshot(c) for c in self.correlations)
        return deepcopy({
            "elapsedMs": self.elapsed, "paused": list(self.paused), "observations": self.observations,
            "events": e.flight_log[event_start:], "lawSha256": e.bundle["lawSha256"], "escalations": e.escalations,
            "actors": [serialize_actor_entry(entry) for entry in e.actor_store.load_all()],
            "memory": {name: {
                "canonical": e.memory.peek_canonical(name),
                "staged": [{"proposedBy": author, "entry": value} for author, value in e.memory.peek_staged(name)],
            } for name in (m["name"] for m in e.ir.get("memories", []))},
            "privateMemory": [{"agent": a["name"], "store": m["name"],
                               "entries": e.memory.read_private(a["name"], a["name"], m["name"])}
                              for a in e.ir["agents"] for m in a.get("privateMemories") or []],
            "budgets": [{"correlationId": b.correlation_id, "totalTokens": b.total_tokens, "totalUsd": b.total_usd,
                         "reservedUsd": b.reserved_usd, "elapsedMs": b.elapsed_ms, "breached": b.breached,
                         "breachedBudgetName": b.breached_budget_name, "onExceededAction": b.on_exceeded_action,
                         "escalateRole": b.escalate_role, "breachReason": b.breach_reason} for b in budgets],
            "shadow": e.shadow_runner.records if e.shadow_runner else [],
        })

    def play(self, pool: ThreadPoolExecutor) -> dict[str, Any]:
        results = []
        try:
            for step in self.request["steps"]:
                event_start = len(self.engine.flight_log)
                self.observations.clear()
                self.boundary.clear()
                op = step["op"]
                if op == "resume":
                    if step["name"] == "modelRetry" and self.elapsed < self.retry_due:
                        raise ValueError("Retry not due")
                    self.paused.pop(step["name"]).set()
                else:
                    _validate_step(step)
                    pool.submit(self.execute, step)
                if not self.boundary.wait(15):
                    raise TimeoutError("Scenario did not reach a step boundary")
                if self.invalid:
                    raise ValueError(self.invalid)
                results.append(self.snapshot(event_start))
            if self.paused:
                raise ValueError("Unreleased scenario pause")
            return {"steps": results}
        finally:
            self.closing = True
            for gate in self.paused.values():
                gate.set()


def _validate_step(step: dict[str, Any]) -> None:
    op = step["op"]
    if op == "submit":
        e = step["envelope"]
        for field in ("envelopeId", "sender", "target", "correlationId", "msgType"):
            if not isinstance(e[field], str) or not e[field]:
                raise ValueError(f"Invalid {field}")
        if not isinstance(e.get("payload"), dict):
            raise ValueError("Invalid payload")
    elif op == "advance":
        if type(step["ms"]) is not int or step["ms"] < 0:
            raise ValueError("Invalid advance")
    elif op in ("upgrade", "hotSwap"):
        if not isinstance(step["bundle"], dict) or step.get("policy", "migrate_in_place") not in ("drain_in_flight", "migrate_in_place"):
            raise ValueError("Invalid upgrade")
    elif op in ("seed", "read", "write", "propose"):
        fields = ["store", "key" if op == "seed" else "agent"]
        if op == "write" and "key" in step:
            fields.append("key")
        if op != "read":
            fields.append("value")
        if not all(isinstance(step[f], str) for f in fields):
            raise ValueError("Invalid memory step")
    elif op not in ("retry", "pollReminders"):
        raise ValueError(f"Unknown step: {op}")


def run_scenario(p: dict[str, Any], engine_factory: Callable[..., Any]) -> dict[str, Any]:
    for section in ("tools", "models", "externs", "judges", "roles"):
        for key, script in p.get(section, {}).items():
            if not isinstance(script, list) or not script:
                raise ValueError(f"Expected nonempty script for {section}.{key}")
            for a in script:
                if (not isinstance(a, dict) or a.get("failure") not in (None, "unknown", "temporary", "permanent")
                        or ("pause" in a and (not isinstance(a["pause"], str) or a["pause"] in ("", "modelRetry")))
                        or ("call" in a and (not isinstance(a["call"], dict) or not isinstance(a["call"].get("name"), str)
                                             or not a["call"]["name"] or not isinstance(a["call"].get("args", {}), dict)))):
                    raise ValueError(f"Invalid answer for {section}.{key}")
                for field in ("inputTokens", "outputTokens"):
                    if field in a and (type(a[field]) is not int or not 0 <= a[field] <= 2_147_483_647):
                        raise ValueError(f"Invalid {field} for {section}.{key}")
    run = _Scenario(p)
    bindings = Path(p["bindingsPath"])
    cfg = load_bindings(bindings)
    providers = {t.provider for t in (*cfg.model_tiers.values(), *cfg.decision_tiers.values())}
    bundles = [p["bundle"], *(s["bundle"] for s in p["steps"] if "bundle" in s)]
    # Each suspended turn holds a worker until its resume step. Threads start lazily.
    workers = 1 + sum(s["op"] in ("submit", "retry") for s in p["steps"])
    schedules = count(1)
    reminders = InMemoryReminderStore(clock=lambda: run.elapsed / 1000, schedule_id=lambda: f"{next(schedules):08x}")
    with engine_factory(
        p["bundle"], bindings, reminder_store=reminders, clock=lambda: run.elapsed / 1000,
        tools={t["name"]: run.tool(t["name"]) for b in bundles for t in b["ir"]["tools"]},
        externs={t["name"]: run.extern(t["name"]) for b in bundles for t in b["ir"].get("externFns") or []},
        model_drivers=[_Driver(name, run) for name in providers], role_task_handler=run.role,
        on_external_output=run.output,
    ) as engine, ThreadPoolExecutor(max_workers=workers) as pool:
        run.engine = engine
        engine.on_actor_committed = run.committed
        engine.outbox_retry = replace(engine.outbox_retry, jitter=False)
        engine.internal_delivery.automatic_deferred_retries = False
        return run.play(pool)
