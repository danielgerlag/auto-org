"""
Bounded Counterfactual Replay Optimizer ("Plasticity Inside Proof") for `autoorg-langgraph`.
Mirrors `.NET` `LearnLoopEngine`: replays recorded `flight.jsonl` traces + frozen labels strictly inside
`.aorg`-proven `tunable(default, min..max)` bounds with zero LLM calls and zero invariant regressions.
"""
from __future__ import annotations

from dataclasses import dataclass
import json
from pathlib import Path
from typing import Any

from .bindings import extract_tunable_bounds
from .kernel import OrgEnvelope, PythonOrgStepKernel


@dataclass
class LearnLoopResult:
    learn_name: str
    baseline_tunables: dict[str, float]
    candidate_tunables: dict[str, float]
    baseline_score: float
    candidate_score: float
    total_labeled: int
    baseline_matches: int
    candidate_matches: int
    zero_contract_violations: bool
    diffs: list[dict[str, str]]


def _load_jsonl_or_array(path: str | Path) -> list[dict[str, Any]]:
    raw = Path(path).read_text(encoding="utf-8").strip()
    if not raw:
        return []
    if raw.startswith("["):
        return json.loads(raw)
    return [json.loads(line) for line in raw.splitlines() if line.strip()]


def _evaluate_profile(
    bundle: dict[str, Any],
    traces: list[dict[str, Any]],
    labels: list[dict[str, Any]],
    tunables: dict[str, float],
) -> tuple[float, int, int, dict[str, str]]:
    kernel = PythonOrgStepKernel(bundle, tunables)
    states: dict[str, Any] = {}
    outcomes: dict[str, str] = {}
    violations = 0

    work_queue: list[tuple[OrgEnvelope, list[Any]]] = []
    for tr in traces:
        target = tr.get("target") or tr.get("Target")
        if not target:
            continue
        payload = tr.get("payload") or tr.get("Payload") or {}
        corr_id = str(tr.get("correlationId") or tr.get("correlation_id") or "")
        env = OrgEnvelope(
            envelope_id=str(tr.get("envelopeId") or tr.get("envelope_id") or ""),
            correlation_id=corr_id,
            sender=str(tr.get("sender") or tr.get("Sender") or ""),
            target=str(target),
            msg_type=str(tr.get("msgType") or tr.get("msg_type") or ""),
            payload=payload,
        )
        effs = tr.get("effectResults") or tr.get("effect_results") or []
        work_queue.append((env, list(effs)))

    while work_queue:
        env, effs = work_queue.pop(0)
        if env.target not in kernel.actors:
            continue
        actor = kernel.actors[env.target]
        key_field = actor["keyBy"]["name"] if actor.get("keyBy") else None
        if key_field is not None:
            raw_kv = env.payload.get(key_field)
            ekey = str(raw_kv) if raw_kv is not None else env.correlation_id
        else:
            ekey = "__singleton__"
        skey = f"{env.target}::{ekey}"
        st = states.get(skey) or kernel.create_initial_state(env.target)
        sess = kernel.begin_turn(env.target, ekey, st, env)
        step = sess.advance()
        ei = 0
        while step["outcome"] == "need_effect":
            val = effs[ei] if ei < len(effs) else None
            ei += 1
            step = sess.resume(step["continuation_id"], val)

        if step["outcome"] == "committed":
            states[skey] = step["state"]
            decs = step.get("decisions_evaluated") or []
            if decs:
                outcomes[env.correlation_id] = str(decs[-1]["result"])
            elif env.correlation_id not in outcomes:
                ext = next((ob for ob in step["outbox"] if ob["kind"] == "emit" and ob["target"] == "External"), None)
                if ext is not None:
                    outcomes[env.correlation_id] = str(ext["payload"].get("status") or ext["msg_type"])
            for unstashed in step.get("unstashed") or []:
                work_queue.append((unstashed, []))
        elif step["outcome"] == "stashed":
            states[skey] = step["state"]
        elif step["outcome"] == "contract_violation":
            violations += 1

    total_w = sum(max(0.0, float(l.get("weight", 1.0))) for l in labels)
    matched_w = 0.0
    exact = 0
    for l in labels:
        cid = str(l.get("correlationId") or l.get("correlation_id") or "")
        exp = str(l.get("expectedVerdict") or l.get("expected_verdict") or "")
        if cid in outcomes and outcomes[cid].lower() == exp.lower():
            exact += 1
            matched_w += max(0.0, float(l.get("weight", 1.0)))
    score = (matched_w / total_w) if total_w > 0 else 0.0
    return score, exact, violations, outcomes


def optimize_tunables(
    bundle: dict[str, Any],
    trace_path: str | Path,
    labels_path: str | Path,
    baseline_overrides: dict[str, float] | None = None,
    step_size: float = 0.05,
    learn_name: str = "DefaultLearn",
    targets: list[str] | None = None,
) -> LearnLoopResult:
    traces = _load_jsonl_or_array(trace_path)
    labels = _load_jsonl_or_array(labels_path)
    bounds = extract_tunable_bounds(bundle)
    active_targets = [t for t in (targets or list(bounds.keys())) if t in bounds]

    # Extract defaults from IR
    defaults: dict[str, float] = {}
    for dec in bundle["ir"].get("decisions") or []:
        c = [0]

        def scan(expr: dict[str, Any]) -> None:
            k = expr["$type"]
            if k == "tunable":
                defaults[f"{dec['name']}#{c[0]}"] = float(expr["defaultVal"])
                c[0] += 1
            elif k == "unary":
                scan(expr["operand"])
            elif k == "binary":
                scan(expr["left"])
                scan(expr["right"])
            elif k == "call":
                for a in expr["args"]:
                    scan(a)

        for row in dec.get("rows") or []:
            scan(row["condition"])
            scan(row["result"])

    baseline = {}
    for k, (lo, hi) in bounds.items():
        v = float((baseline_overrides or {}).get(k, defaults.get(k, lo)))
        baseline[k] = min(hi, max(lo, v))

    base_score, base_matches, base_viols, base_outcomes = _evaluate_profile(bundle, traces, labels, baseline)
    best = dict(baseline)
    best_score, best_matches, best_viols, best_outcomes = base_score, base_matches, base_viols, base_outcomes

    for _ in range(2):
        improved = False
        for k in active_targets:
            lo, hi = bounds[k]
            lo_c, hi_c = (lo, hi) if lo <= hi else (hi, lo)
            grid = {round(lo_c, 6), round(hi_c, 6), round(best[k], 6)}
            if step_size > 0 and hi_c > lo_c:
                max_points = 200
                raw_steps = (hi_c - lo_c) / step_size
                if raw_steps > max_points:
                    n_steps = max_points
                    eff_step = (hi_c - lo_c) / max_points
                else:
                    n_steps = int(raw_steps) + 1
                    eff_step = step_size
                for i in range(n_steps + 1):
                    grid.add(round(min(hi_c, lo_c + i * eff_step), 6))
            for val in sorted(grid):
                trial = dict(best)
                trial[k] = val
                sc, mt, vl, outs = _evaluate_profile(bundle, traces, labels, trial)
                if vl == 0 and (best_viols > 0 or sc > best_score + 1e-9):
                    best, best_score, best_matches, best_viols, best_outcomes = trial, sc, mt, vl, outs
                    improved = True
        if not improved:
            break

    diffs: list[dict[str, str]] = []
    for l in labels:
        cid = str(l.get("correlationId") or l.get("correlation_id") or "")
        exp = str(l.get("expectedVerdict") or l.get("expected_verdict") or "")
        b_act = base_outcomes.get(cid, "(none)")
        c_act = best_outcomes.get(cid, "(none)")
        if b_act != c_act:
            diffs.append({"correlationId": cid, "expected": exp, "baseline": b_act, "candidate": c_act})

    return LearnLoopResult(
        learn_name=learn_name,
        baseline_tunables=baseline,
        candidate_tunables=best,
        baseline_score=round(base_score, 4),
        candidate_score=round(best_score, 4),
        total_labeled=len(labels),
        baseline_matches=base_matches,
        candidate_matches=best_matches,
        zero_contract_violations=(best_viols == 0),
        diffs=diffs,
    )
