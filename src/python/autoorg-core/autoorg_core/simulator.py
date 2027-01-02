"""
Deterministic Monte Carlo World Simulator (`autoorg_core.simulator`):
Mirrors `.NET` `WorldSimulator`: replays N stochastic arrival episodes directly through
`PythonOrgStepKernel`, reporting p50/p95/p99 latency, SLA breach rates, human-escalation queue load,
decision counts, and mean correlation cost.
"""
from __future__ import annotations

from dataclasses import dataclass
import math
import random
import time
from typing import Any

from .kernel import OrgEnvelope, PythonOrgStepKernel, ROLE_TASK_TIMEOUT_SENDER, actor_instance_key, role_task_timeout_msg_type
from .role_tasks import build_default_response, materialize_response_payload, materialize_timeout_payload


@dataclass
class WorldSimulationReport:
    org_name: str
    world_name: str
    runs: int
    seed: int
    latency_p50_ms: float
    latency_p95_ms: float
    latency_p99_ms: float
    total_role_tasks_assigned: int
    sla_breaches: int
    sla_breach_rate: float
    escalations_by_role: dict[str, int]
    decision_counts: dict[str, int]
    mean_cost_usd: float
    budget_breaches: int
    elapsed_ms: int


def _parse_sla_minutes(sla: str | None) -> float:
    if not sla or len(sla) < 2:
        return 60.0
    try:
        n = float(sla[:-1])
    except ValueError:
        return 60.0
    unit = sla[-1]
    return {"s": n / 60.0, "m": n, "h": n * 60.0, "d": n * 1440.0}.get(unit, 60.0)


def simulate_world(
    bundle: dict[str, Any],
    world_name: str | None = None,
    runs: int | None = None,
    seed: int | None = None,
    tunables: dict[str, float] | None = None,
    tool_costs: dict[str, float] | None = None,
) -> WorldSimulationReport:
    t0 = time.monotonic()
    ir = bundle["ir"]
    worlds = ir.get("worldDecls") or []
    w = next((x for x in worlds if x["name"] == world_name), worlds[0] if worlds else None)
    if w is None:
        ext_emits = []
        for v in ir.get("verifications") or []:
            ext_emits.extend(v.get("externalEmits") or [])
        w = {
            "name": "DefaultWorld",
            "arrivals": 100,
            "seed": 42,
            "profiles": [
                {"externalName": e["externalName"], "msgType": e["msgType"], "targetActor": e["targetActor"], "fields": []}
                for e in ext_emits
            ],
            "judgeLatencyMeanMs": 120.0,
            "judgeLatencyStdMs": 30.0,
            "roleTaskRates": {},
            "roleTaskLatencyMeanMin": 15.0,
        }

    n_runs = runs if runs is not None else int(w.get("arrivals", 100))
    rng_seed = seed if seed is not None else int(w.get("seed", 42))
    rng = random.Random(rng_seed)

    kernel = PythonOrgStepKernel(bundle, tunables)
    roles = {r["name"]: r for r in (ir.get("roles") or [])}
    budgets = ir.get("budgetDecls") or []
    profiles = w.get("profiles") or []
    role_task_rates = w.get("roleTaskRates") or {}

    latencies: list[float] = []
    esc_by_role: dict[str, int] = {}
    dec_counts: dict[str, int] = {}
    total_role_tasks = 0
    sla_breaches = 0
    budget_breaches = 0
    total_cost = 0.0

    for i in range(n_runs):
        corr_id = f"SIM-{i + 1:05d}"
        corr_lat = 0.0
        corr_cost = 0.0
        states: dict[str, Any] = {}
        queue: list[OrgEnvelope] = []

        if profiles:
            prof = profiles[i % len(profiles)]
            mdecl = kernel.messages.get(prof["msgType"])
            if mdecl is not None:
                dists = {f["fieldName"]: f for f in (prof.get("fields") or [])}
                payload: dict[str, Any] = {}
                for f in mdecl["fields"]:
                    fn, ft = f["name"], f["typeName"]
                    if ft in ("Id", "Hash"):
                        payload[fn] = corr_id
                        continue
                    d = dists.get(fn)
                    if d is not None:
                        dk = d["kind"]
                        if dk == "choice" and d.get("choices"):
                            payload[fn] = rng.choice(d["choices"])
                        else:
                            val = (
                                rng.uniform(d["paramA"], d["paramB"]) if dk == "uniform"
                                else rng.gauss(d["paramA"], d["paramB"]) if dk == "normal"
                                else float(d["paramA"])
                            )
                            payload[fn] = int(round(val)) if ft == "Int" else round(val, 4) if ft == "Float" else (val >= 0.5) if ft == "Bool" else str(val)
                    else:
                        payload[fn] = rng.randint(50, 1000) if ft == "Int" else round(rng.random(), 3) if ft == "Float" else (rng.random() >= 0.5) if ft == "Bool" else f"sim-{corr_id}"
                queue.append(OrgEnvelope(f"sim-{i}-0", corr_id, prof["externalName"], prof["targetActor"], prof["msgType"], payload))

        steps = 0
        while queue and steps < 25:
            steps += 1
            env = queue.pop(0)
            if env.target not in kernel.actors:
                if env.target in kernel.agents:
                    corr_lat += max(50.0, rng.gauss(450.0, 120.0))
                    corr_cost += 0.015
                continue
            actor = kernel.actors[env.target]
            key_field = actor["keyBy"]["name"] if actor.get("keyBy") else None
            ekey = actor_instance_key(actor, env.payload)
            skey = f"{env.target}::{ekey}"
            st = states.get(skey) or kernel.create_initial_state(env.target)
            try:
                sess = kernel.begin_turn(env.target, ekey, st, env)
            except Exception:
                continue

            step = sess.advance()
            while step["outcome"] == "need_effect":
                eff = step["effect"]
                if eff["kind"] == "judge":
                    corr_lat += max(10.0, rng.gauss(float(w.get("judgeLatencyMeanMs", 120.0)), float(w.get("judgeLatencyStdMs", 30.0))))
                    corr_cost += 0.0005
                    jdecl = kernel.judges.get(eff["judgeName"])
                    jval: dict[str, Any] = {"status": "Ok"}
                    if jdecl:
                        for q in (jdecl.get("questions") or []):
                            qtype = q.get("$type") or q.get("kind") or ""
                            if qtype == "noul":
                                jval[q["name"]] = round(rng.random(), 3)
                            elif qtype == "choice":
                                opts = list((q.get("options") or {}).keys())
                                jval[q["name"]] = {
                                    "value": rng.choice(opts) if opts else "OptionA",
                                    "confidence": round(0.75 + rng.random() * 0.25, 3),
                                }
                            elif qtype == "score":
                                lvls = q.get("levels") or []
                                jval[q["name"]] = {
                                    "score": float(rng.randrange(len(lvls))) if lvls else 1.0,
                                    "confidence": round(0.75 + rng.random() * 0.25, 3),
                                }
                            else:
                                jval[q["name"]] = rng.random() > 0.5
                    step = sess.resume(step["continuation_id"], jval)
                else:
                    corr_lat += 25.0
                    step = sess.resume(step["continuation_id"], sess.sample_pending_result(0))

            corr_lat += 5.0
            if step["outcome"] == "committed":
                states[skey] = step["state"]
                for d in (step.get("decisions_evaluated") or []):
                    dk = f"{d['decision']}={d['result']}"
                    dec_counts[dk] = dec_counts.get(dk, 0) + 1
                for ob in step["outbox"]:
                    ok = ob["kind"]
                    if ok == "irreversible_tool":
                        corr_lat += 40.0
                        corr_cost += float((tool_costs or {}).get(ob["tool"], 0.002))
                    elif ok == "assign_role_task":
                        total_role_tasks += 1
                        rname = ob["role"]
                        tname = ob["task"]
                        bhash = ob.get("bound_hash") or ""
                        visited_roles: set[str] = set()
                        while True:
                            visited_roles.add(rname)
                            esc_by_role[rname] = esc_by_role.get(rname, 0) + 1
                            wait_min = rng.expovariate(1.0 / max(0.01, float(w.get("roleTaskLatencyMeanMin", 15.0))))
                            corr_lat += wait_min * 60_000.0
                            rdecl = roles.get(rname) or {}
                            sla_min = _parse_sla_minutes(rdecl.get("slaDuration"))
                            if wait_min > sla_min:
                                sla_breaches += 1
                                target_role = rdecl.get("escalateTarget")
                                if rdecl.get("timeoutAction") == "escalate" and target_role and target_role not in visited_roles:
                                    rname = target_role
                                    continue
                                to_type = role_task_timeout_msg_type(tname)
                                if any(h.get("handlerKind") == "role_task_timeout" and h.get("msgType") == to_type for h in actor.get("handlers") or []):
                                    tp = materialize_timeout_payload(actor, ekey, rname, tname, bhash)
                                    queue.append(OrgEnvelope(f"sim-{i}-rtto-{steps}", corr_id, ROLE_TASK_TIMEOUT_SENDER, env.target, to_type, tp))
                                break
                            if tname in kernel.role_tasks:
                                tdecl = kernel.role_tasks[tname]
                                prefer_auth = rng.random() <= float(role_task_rates.get(rname, 0.85))
                                resp = build_default_response(ir, tdecl, prefer_authorize=prefer_auth)
                                payload = materialize_response_payload(actor, ekey, rname, f"sim-{rname}@local", bhash, resp)
                                queue.append(OrgEnvelope(f"sim-{i}-rt-{steps}", corr_id, rname, env.target, tname, payload))
                            break
                    elif ok == "escalate":
                        esc_by_role[ob["role"]] = esc_by_role.get(ob["role"], 0) + 1
                    elif ok == "emit" and ob["target"] != "External":
                        queue.append(OrgEnvelope(f"sim-{i}-em-{steps}", corr_id, env.target, ob["target"], ob["msg_type"], dict(ob["payload"])))
                for u in (step.get("unstashed") or []):
                    queue.append(u)
            elif step["outcome"] == "stashed":
                states[skey] = step["state"]

        if any(
            (b.get("maxUsdPerCorrelation") is not None and corr_cost > float(b["maxUsdPerCorrelation"]) + 1e-9)
            or (b.get("maxLatencyMs") is not None and corr_lat > int(b["maxLatencyMs"]))
            for b in budgets
        ):
            budget_breaches += 1

        total_cost += corr_cost
        latencies.append(corr_lat)

    latencies.sort()

    def pct(p: float) -> float:
        if not latencies:
            return 0.0
        idx = min(len(latencies) - 1, int(math.floor(p * (len(latencies) - 1))))
        return round(latencies[idx], 2)

    return WorldSimulationReport(
        org_name=ir["name"],
        world_name=w["name"],
        runs=n_runs,
        seed=rng_seed,
        latency_p50_ms=pct(0.50),
        latency_p95_ms=pct(0.95),
        latency_p99_ms=pct(0.99),
        total_role_tasks_assigned=total_role_tasks,
        sla_breaches=sla_breaches,
        sla_breach_rate=round(sla_breaches / total_role_tasks, 4) if total_role_tasks > 0 else 0.0,
        escalations_by_role=esc_by_role,
        decision_counts=dec_counts,
        mean_cost_usd=round(total_cost / n_runs, 5) if n_runs > 0 else 0.0,
        budget_breaches=budget_breaches,
        elapsed_ms=int((time.monotonic() - t0) * 1000),
    )
