#!/usr/bin/env python3
"""Reflective Pareto hill-climber (with optional GEPA backend) for auto-org SKILL.md files."""
from __future__ import annotations

import argparse
from dataclasses import asdict, dataclass
import json
from pathlib import Path
import re
import sys
import tempfile
from typing import Any

EVAL_DIR = Path(__file__).resolve().parent
SCRIPTS_DIR = EVAL_DIR.parents[1] / "scripts"
for p in (EVAL_DIR, SCRIPTS_DIR):
    if str(p) not in sys.path:
        sys.path.insert(0, str(p))

from check_spec_and_skill_drift import check_implement_skill, check_skill_hygiene  # noqa: E402
from grade import ROOT, extract_markdown_document  # noqa: E402
from providers import ModelClient, build_client  # noqa: E402
from run_eval import EvalSummary, SKILL_PATHS, approx_tokens, evaluate_skill, load_tasks  # noqa: E402


@dataclass
class CandidateResult:
    iteration: int
    skill_text: str
    dev_summary: EvalSummary
    lines: int
    approx_tokens: int


@dataclass
class HillClimbOutcome:
    promoted: bool
    reason: str
    baseline_dev: EvalSummary
    baseline_holdout: EvalSummary
    best_dev: EvalSummary
    best_holdout: EvalSummary
    candidate_skill_text: str
    frontier_size: int
    rejected_candidates: list[str]

    def to_dict(self) -> dict[str, Any]:
        return {
            "promoted": self.promoted,
            "reason": self.reason,
            "baseline_dev": self.baseline_dev.to_dict(),
            "baseline_holdout": self.baseline_holdout.to_dict(),
            "best_dev": self.best_dev.to_dict(),
            "best_holdout": self.best_holdout.to_dict(),
            "frontier_size": self.frontier_size,
            "rejected_candidates": self.rejected_candidates,
        }


def _dominates(a: CandidateResult, b: CandidateResult) -> bool:
    """True when a is >= b on (dev_mean_score, dev_pass_at_1, -approx_tokens) and strictly better on at least one."""
    a_vec = (a.dev_summary.mean_score, a.dev_summary.pass_at_1, -a.approx_tokens)
    b_vec = (b.dev_summary.mean_score, b.dev_summary.pass_at_1, -b.approx_tokens)
    return all(x >= y for x, y in zip(a_vec, b_vec)) and any(x > y for x, y in zip(a_vec, b_vec))


def update_pareto_frontier(frontier: list[CandidateResult], candidate: CandidateResult) -> list[CandidateResult]:
    if any(_dominates(existing, candidate) for existing in frontier):
        return frontier
    kept = [existing for existing in frontier if not _dominates(candidate, existing)]
    kept.append(candidate)
    return kept


def validate_candidate_skill(skill: str, candidate_text: str, *, max_lines: int = 220, root: Path = ROOT) -> list[str]:
    """Enforce Layer 1 hygiene + implement-skill drift checks on any proposed SKILL.md."""
    errors: list[str] = []
    if not candidate_text.strip():
        return ["candidate skill is empty"]
    with tempfile.TemporaryDirectory(prefix="aorg-skill-check-") as td:
        tmp = Path(td)
        skill_dir = tmp / "skills" / f"auto-org-{skill}"
        skill_dir.mkdir(parents=True)
        (skill_dir / "SKILL.md").write_text(candidate_text, encoding="utf-8")
        errors.extend(check_skill_hygiene(tmp, max_lines=max_lines))
        if skill == "implement":
            core_dir = tmp / "src/core/AutoOrg.Core"
            core_dir.mkdir(parents=True)
            (core_dir / "BindingsConfig.cs").write_text(
                (root / "src/core/AutoOrg.Core/BindingsConfig.cs").read_text(encoding="utf-8"),
                encoding="utf-8",
            )
            errors.extend(check_implement_skill(tmp))
    return errors


def build_reflection_prompt(
    skill: str,
    current_skill: str,
    dev_summary: EvalSummary,
    *,
    max_lines: int,
) -> tuple[str, list[dict[str, str]]]:
    failures = [r for r in dev_summary.results if not r.passed_turn_1 or r.score_final < 1.0]
    trace_lines = []
    for rec in failures:
        diag = "\n  ".join(rec.diagnostics) if rec.diagnostics else "partial score"
        trace_lines.append(
            f"- Task `{rec.task_id}`: pass@1={rec.passed_turn_1}, score={rec.score_final:.2f}, "
            f"mut_kill={rec.mutation_kill_rate}\n  {diag}"
        )
    failure_block = "\n".join(trace_lines) if trace_lines else "All dev tasks passed; tighten conciseness without losing clarity."

    system = (
        f"You are optimizing `skills/auto-org-{skill}/SKILL.md` for an autonomous coding agent. "
        f"Keep valid YAML frontmatter (`name:` and `description:`), stay strictly under {max_lines} lines, "
        "NEVER delete existing syntax examples or required binding/provider sections, "
        "and fix root-cause grammar or config errors shown in the diagnostics by adding concise, exact 1-line syntax templates. "
        "Return ONLY the complete updated SKILL.md inside a ````markdown ... ```` block."
    )
    user = (
        f"Current dev metrics: pass@1={dev_summary.pass_at_1:.3f}, mean_score={dev_summary.mean_score:.3f}, "
        f"lines={dev_summary.skill_lines}/{max_lines}.\n\n"
        f"Failed or partial dev tasks and deterministic `aorg` diagnostics:\n{failure_block}\n\n"
        f"Current SKILL.md:\n````markdown\n{current_skill}\n````"
    )
    return system, [{"role": "user", "content": user}]


def run_reflective_hillclimb(
    *,
    skill: str,
    initial_skill_text: str,
    dev_tasks: list[dict[str, Any]],
    holdout_tasks: list[dict[str, Any]],
    eval_client: ModelClient,
    proposer_client: ModelClient,
    model_label: str,
    iterations: int = 3,
    max_lines: int = 220,
    repair_turns: int = 1,
    run_mutate: bool = True,
    root: Path = ROOT,
) -> HillClimbOutcome:
    baseline_dev = evaluate_skill(
        skill=skill,
        skill_text=initial_skill_text,
        tasks=dev_tasks,
        client=eval_client,
        model_label=model_label,
        split="dev",
        repair_turns=repair_turns,
        run_mutate=run_mutate,
        root=root,
    )
    baseline_holdout = evaluate_skill(
        skill=skill,
        skill_text=initial_skill_text,
        tasks=holdout_tasks,
        client=eval_client,
        model_label=model_label,
        split="holdout",
        repair_turns=repair_turns,
        run_mutate=run_mutate,
        root=root,
    )

    seed = CandidateResult(
        iteration=0,
        skill_text=initial_skill_text,
        dev_summary=baseline_dev,
        lines=len(initial_skill_text.splitlines()),
        approx_tokens=approx_tokens(initial_skill_text),
    )
    frontier: list[CandidateResult] = [seed]
    rejected: list[str] = []

    for it in range(1, iterations + 1):
        # Pick the highest-scoring frontier candidate (tie-break by smallest token count) to reflect on.
        parent = max(frontier, key=lambda c: (c.dev_summary.mean_score, c.dev_summary.pass_at_1, -c.approx_tokens))
        sys_p, msgs = build_reflection_prompt(skill, parent.skill_text, parent.dev_summary, max_lines=max_lines)
        raw_proposal = proposer_client.complete(sys_p, msgs)
        candidate_text = extract_markdown_document(raw_proposal)

        validation_errors = validate_candidate_skill(skill, candidate_text, max_lines=max_lines, root=root)
        if validation_errors:
            rejected.append(f"iter {it}: rejected by static hygiene ({'; '.join(validation_errors)})")
            continue

        cand_dev = evaluate_skill(
            skill=skill,
            skill_text=candidate_text,
            tasks=dev_tasks,
            client=eval_client,
            model_label=model_label,
            split="dev",
            repair_turns=repair_turns,
            run_mutate=run_mutate,
            root=root,
        )
        cand = CandidateResult(
            iteration=it,
            skill_text=candidate_text,
            dev_summary=cand_dev,
            lines=len(candidate_text.splitlines()),
            approx_tokens=approx_tokens(candidate_text),
        )
        frontier = update_pareto_frontier(frontier, cand)

    best = max(frontier, key=lambda c: (c.dev_summary.mean_score, c.dev_summary.pass_at_1, -c.approx_tokens))

    if best.iteration == 0:
        return HillClimbOutcome(
            promoted=False,
            reason="No candidate beat the baseline on the dev split.",
            baseline_dev=baseline_dev,
            baseline_holdout=baseline_holdout,
            best_dev=baseline_dev,
            best_holdout=baseline_holdout,
            candidate_skill_text=initial_skill_text,
            frontier_size=len(frontier),
            rejected_candidates=rejected,
        )

    best_holdout = evaluate_skill(
        skill=skill,
        skill_text=best.skill_text,
        tasks=holdout_tasks,
        client=eval_client,
        model_label=model_label,
        split="holdout",
        repair_turns=repair_turns,
        run_mutate=run_mutate,
        root=root,
    )

    dev_improved = (
        best.dev_summary.mean_score > baseline_dev.mean_score
        or (
            best.dev_summary.mean_score == baseline_dev.mean_score
            and best.dev_summary.pass_at_1 > baseline_dev.pass_at_1
        )
        or (
            best.dev_summary.mean_score == baseline_dev.mean_score
            and best.dev_summary.pass_at_1 == baseline_dev.pass_at_1
            and best.approx_tokens < seed.approx_tokens
        )
    )
    holdout_non_regressing = (
        best_holdout.mean_score >= baseline_holdout.mean_score
        and best_holdout.pass_at_1 >= baseline_holdout.pass_at_1
    )

    if dev_improved and holdout_non_regressing:
        return HillClimbOutcome(
            promoted=True,
            reason=(
                f"Candidate from iteration {best.iteration} improved dev "
                f"({baseline_dev.mean_score:.3f} -> {best.dev_summary.mean_score:.3f}) "
                f"with non-regressing holdout ({baseline_holdout.mean_score:.3f} -> {best_holdout.mean_score:.3f})."
            ),
            baseline_dev=baseline_dev,
            baseline_holdout=baseline_holdout,
            best_dev=best.dev_summary,
            best_holdout=best_holdout,
            candidate_skill_text=best.skill_text,
            frontier_size=len(frontier),
            rejected_candidates=rejected,
        )

    reason = (
        f"Candidate from iteration {best.iteration} regressed holdout "
        f"(score {baseline_holdout.mean_score:.3f} -> {best_holdout.mean_score:.3f}, "
        f"pass@1 {baseline_holdout.pass_at_1:.3f} -> {best_holdout.pass_at_1:.3f}); rejected."
    )
    rejected.append(reason)
    return HillClimbOutcome(
        promoted=False,
        reason=reason,
        baseline_dev=baseline_dev,
        baseline_holdout=baseline_holdout,
        best_dev=best.dev_summary,
        best_holdout=best_holdout,
        candidate_skill_text=initial_skill_text,
        frontier_size=len(frontier),
        rejected_candidates=rejected,
    )


def run_gepa_hillclimb(
    *,
    skill: str,
    initial_skill_text: str,
    dev_tasks: list[dict[str, Any]],
    holdout_tasks: list[dict[str, Any]],
    eval_client: ModelClient,
    reflection_lm: str,
    max_metric_calls: int,
    max_lines: int,
    run_mutate: bool,
    root: Path = ROOT,
) -> HillClimbOutcome:
    try:
        import gepa  # type: ignore[import-not-found]
    except ImportError as exc:
        raise RuntimeError(
            "The optional `gepa` package is not installed. Run `pip install gepa` or use `--optimizer reflective`."
        ) from exc

    from grade import grade_task
    from run_eval import build_system_prompt

    baseline_dev = evaluate_skill(
        skill=skill, skill_text=initial_skill_text, tasks=dev_tasks,
        client=eval_client, model_label="gepa-eval", split="dev", run_mutate=run_mutate, root=root,
    )
    baseline_holdout = evaluate_skill(
        skill=skill, skill_text=initial_skill_text, tasks=holdout_tasks,
        client=eval_client, model_label="gepa-eval", split="holdout", run_mutate=run_mutate, root=root,
    )

    class AutoOrgGepaAdapter:
        def evaluate(self, batch: list[dict[str, Any]], candidate: dict[str, str], capture_traces: bool = False):
            skill_text = candidate["skill_md"]
            hygiene_errs = validate_candidate_skill(skill, skill_text, max_lines=max_lines, root=root)
            outputs, scores, trajectories = [], [], []
            sys_prompt = build_system_prompt(skill_text, skill)
            for item in batch:
                if hygiene_errs:
                    outputs.append("")
                    scores.append(0.0)
                    trajectories.append({"task": item["id"], "diagnostics": hygiene_errs})
                    continue
                reply = eval_client.complete(sys_prompt, [{"role": "user", "content": item["prompt"]}])
                g = grade_task(item, reply, run_mutate=run_mutate, root=root)
                outputs.append(g.extracted_code)
                scores.append(g.score)
                trajectories.append({"task": item["id"], "diagnostics": g.diagnostics, "checks": g.checks})
            return gepa.EvaluationBatch(outputs=outputs, scores=scores, trajectories=trajectories if capture_traces else None)

        def make_reflective_dataset(self, candidate: dict[str, str], eval_batch: Any, components_to_update: list[str]):
            records = []
            for out, score, traj in zip(eval_batch.outputs, eval_batch.scores, eval_batch.trajectories or []):
                records.append({
                    "Inputs": {"task_id": traj["task"]},
                    "Generated Outputs": out[:800],
                    "Feedback": f"score={score:.2f}; diagnostics={'; '.join(traj.get('diagnostics', [])) or 'ok'}",
                })
            return {comp: records for comp in components_to_update}

    result = gepa.optimize(
        seed_candidate={"skill_md": initial_skill_text},
        trainset=dev_tasks,
        valset=dev_tasks,
        adapter=AutoOrgGepaAdapter(),
        reflection_lm=reflection_lm,
        max_metric_calls=max_metric_calls,
    )
    candidate_text = result.best_candidate["skill_md"]
    hygiene_errs = validate_candidate_skill(skill, candidate_text, max_lines=max_lines, root=root)
    if hygiene_errs:
        return HillClimbOutcome(
            promoted=False,
            reason=f"GEPA best candidate failed hygiene: {'; '.join(hygiene_errs)}",
            baseline_dev=baseline_dev,
            baseline_holdout=baseline_holdout,
            best_dev=baseline_dev,
            best_holdout=baseline_holdout,
            candidate_skill_text=initial_skill_text,
            frontier_size=1,
            rejected_candidates=hygiene_errs,
        )

    best_dev = evaluate_skill(
        skill=skill, skill_text=candidate_text, tasks=dev_tasks,
        client=eval_client, model_label="gepa-eval", split="dev", run_mutate=run_mutate, root=root,
    )
    best_holdout = evaluate_skill(
        skill=skill, skill_text=candidate_text, tasks=holdout_tasks,
        client=eval_client, model_label="gepa-eval", split="holdout", run_mutate=run_mutate, root=root,
    )
    promoted = (
        best_dev.mean_score > baseline_dev.mean_score
        and best_holdout.mean_score >= baseline_holdout.mean_score
        and best_holdout.pass_at_1 >= baseline_holdout.pass_at_1
    )
    return HillClimbOutcome(
        promoted=promoted,
        reason=(
            f"GEPA dev {baseline_dev.mean_score:.3f} -> {best_dev.mean_score:.3f}; "
            f"holdout {baseline_holdout.mean_score:.3f} -> {best_holdout.mean_score:.3f}"
        ),
        baseline_dev=baseline_dev,
        baseline_holdout=baseline_holdout,
        best_dev=best_dev,
        best_holdout=best_holdout,
        candidate_skill_text=candidate_text if promoted else initial_skill_text,
        frontier_size=1,
        rejected_candidates=[] if promoted else ["holdout regression or no dev gain"],
    )


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--skill", choices=("author", "implement"), required=True)
    parser.add_argument("--optimizer", choices=("reflective", "gepa"), default="reflective")
    parser.add_argument("--provider", required=True, help="openai | openrouter | foundry | anthropic | gemini")
    parser.add_argument("--model", required=True, help="Target model evaluated with SKILL.md")
    parser.add_argument("--proposer-provider", help="Provider for reflective edits (defaults to --provider)")
    parser.add_argument("--proposer-model", help="Model for reflective edits (defaults to --model)")
    parser.add_argument("--base-url", default=None)
    parser.add_argument("--iterations", type=int, default=3)
    parser.add_argument("--max-lines", type=int, default=220)
    parser.add_argument("--repair-turns", type=int, default=1)
    parser.add_argument("--no-mutate", action="store_true")
    parser.add_argument("--out", type=Path, help="Write promoted candidate SKILL.md to this path")
    parser.add_argument("--write", action="store_true", help="Overwrite skills/auto-org-<skill>/SKILL.md if promoted")
    parser.add_argument("--report-out", type=Path, help="Write JSON optimization report")
    args = parser.parse_args()

    skill_path = SKILL_PATHS[args.skill]
    initial_text = skill_path.read_text(encoding="utf-8")
    dev_tasks = load_tasks(args.skill, "dev")
    holdout_tasks = load_tasks(args.skill, "holdout")

    eval_client = build_client(args.provider, args.model, base_url=args.base_url)
    if args.optimizer == "gepa":
        outcome = run_gepa_hillclimb(
            skill=args.skill,
            initial_skill_text=initial_text,
            dev_tasks=dev_tasks,
            holdout_tasks=holdout_tasks,
            eval_client=eval_client,
            reflection_lm=args.proposer_model or args.model,
            max_metric_calls=max(10, args.iterations * len(dev_tasks)),
            max_lines=args.max_lines,
            run_mutate=not args.no_mutate,
        )
    else:
        proposer_client = build_client(
            args.proposer_provider or args.provider,
            args.proposer_model or args.model,
            base_url=args.base_url,
            temperature=0.2,
        )
        outcome = run_reflective_hillclimb(
            skill=args.skill,
            initial_skill_text=initial_text,
            dev_tasks=dev_tasks,
            holdout_tasks=holdout_tasks,
            eval_client=eval_client,
            proposer_client=proposer_client,
            model_label=f"{args.provider}:{args.model}",
            iterations=args.iterations,
            max_lines=args.max_lines,
            repair_turns=args.repair_turns,
            run_mutate=not args.no_mutate,
        )

    print(f"[HILLCLIMB] promoted={outcome.promoted} | {outcome.reason}")
    if args.report_out:
        args.report_out.parent.mkdir(parents=True, exist_ok=True)
        args.report_out.write_text(json.dumps(outcome.to_dict(), indent=2), encoding="utf-8")
    if outcome.promoted:
        if args.out:
            args.out.parent.mkdir(parents=True, exist_ok=True)
            args.out.write_text(outcome.candidate_skill_text, encoding="utf-8")
            print(f"[HILLCLIMB] wrote candidate to {args.out}")
        if args.write:
            skill_path.write_text(outcome.candidate_skill_text, encoding="utf-8")
            print(f"[HILLCLIMB] updated {skill_path}")
    return 0 if outcome.promoted else 2


if __name__ == "__main__":
    raise SystemExit(main())
