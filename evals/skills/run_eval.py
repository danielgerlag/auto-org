#!/usr/bin/env python3
"""Run deterministic regression evaluations for auto-org skills."""
from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
from dataclasses import asdict, dataclass
import json
from pathlib import Path
import sys
from typing import Any

EVAL_DIR = Path(__file__).resolve().parent
if str(EVAL_DIR) not in sys.path:
    sys.path.insert(0, str(EVAL_DIR))

from grade import GradeResult, ROOT, grade_task  # noqa: E402
from providers import MockModelClient, ModelClient, build_client  # noqa: E402


SKILL_PATHS = {
    "author": ROOT / "skills/auto-org-author/SKILL.md",
    "implement": ROOT / "skills/auto-org-implement/SKILL.md",
}


@dataclass
class TaskEvalRecord:
    task_id: str
    passed_turn_1: bool
    passed_final: bool
    turns_used: int
    score_turn_1: float
    score_final: float
    mutation_kill_rate: float | None
    checks: dict[str, bool]
    diagnostics: list[str]


@dataclass
class EvalSummary:
    skill: str
    split: str
    model: str
    skill_lines: int
    skill_approx_tokens: int
    task_count: int
    pass_at_1: float
    pass_at_k: float
    mean_score: float
    mean_mutation_kill_rate: float | None
    results: list[TaskEvalRecord]

    def to_dict(self) -> dict[str, Any]:
        return {
            "skill": self.skill,
            "split": self.split,
            "model": self.model,
            "skill_lines": self.skill_lines,
            "skill_approx_tokens": self.skill_approx_tokens,
            "task_count": self.task_count,
            "pass_at_1": self.pass_at_1,
            "pass_at_k": self.pass_at_k,
            "mean_score": self.mean_score,
            "mean_mutation_kill_rate": self.mean_mutation_kill_rate,
            "results": [asdict(r) for r in self.results],
        }


def load_tasks(skill: str, split: str, tasks_dir: Path = EVAL_DIR / "tasks") -> list[dict[str, Any]]:
    splits = ("dev", "holdout") if split == "all" else (split,)
    tasks: list[dict[str, Any]] = []
    for sp in splits:
        path = tasks_dir / f"{skill}_{sp}.jsonl"
        for line in path.read_text(encoding="utf-8").splitlines():
            line = line.strip()
            if not line:
                continue
            item = json.loads(line)
            item.setdefault("kind", skill)
            item.setdefault("split", sp)
            tasks.append(item)
    return tasks


def approx_tokens(text: str) -> int:
    return max(1, len(text) // 4)


def build_system_prompt(skill_text: str, kind: str) -> str:
    if kind == "author":
        return (
            "You are an expert auto-org specification author. Follow the skill below strictly.\n"
            "Return a single complete ```aorg ... ``` code block that passes `aorg verify --fail-on-vacuity`.\n\n"
            + skill_text
        )
    return (
        "You are an expert auto-org bindings and implementation engineer. Follow the skill below strictly.\n"
        "Return a single complete ```toml ... ``` bindings block with `${ENV_VAR}` placeholders for secrets.\n\n"
        + skill_text
    )


def evaluate_skill(
    *,
    skill: str,
    skill_text: str,
    tasks: list[dict[str, Any]],
    client: ModelClient,
    model_label: str,
    split: str,
    repair_turns: int = 1,
    run_mutate: bool = True,
    concurrency: int = 1,
    root: Path = ROOT,
) -> EvalSummary:
    system_prompt = build_system_prompt(skill_text, skill)

    def run_one(task: dict[str, Any]) -> TaskEvalRecord:
        messages: list[dict[str, str]] = [{"role": "user", "content": task["prompt"]}]
        first_grade: GradeResult | None = None
        last_grade: GradeResult | None = None
        turns_used = 0

        for turn in range(1, max(1, repair_turns) + 1):
            turns_used = turn
            try:
                reply = client.complete(system_prompt, messages)
                grade = grade_task(task, reply, run_mutate=run_mutate, root=root)
            except Exception as exc:  # noqa: BLE001
                reply = ""
                grade = GradeResult(
                    task_id=task["id"],
                    kind=skill,
                    passed=False,
                    score=0.0,
                    checks={"model_call": False},
                    diagnostics=[f"model error: {type(exc).__name__}: {exc}"],
                )
            if first_grade is None:
                first_grade = grade
            last_grade = grade
            if grade.passed or not reply:
                break
            if turn < repair_turns:
                feedback = "\n".join(grade.diagnostics) or "Verification failed."
                messages.append({"role": "assistant", "content": reply})
                messages.append({
                    "role": "user",
                    "content": (
                        "The previous output failed deterministic verification. Fix all issues below "
                        "without weakening required guarantees and return the full updated block:\n\n"
                        + feedback
                    ),
                })

        assert first_grade is not None and last_grade is not None
        return TaskEvalRecord(
            task_id=task["id"],
            passed_turn_1=first_grade.passed,
            passed_final=last_grade.passed,
            turns_used=turns_used,
            score_turn_1=first_grade.score,
            score_final=last_grade.score,
            mutation_kill_rate=last_grade.mutation_kill_rate,
            checks=last_grade.checks,
            diagnostics=last_grade.diagnostics,
        )

    if concurrency > 1 and len(tasks) > 1:
        with ThreadPoolExecutor(max_workers=concurrency) as pool:
            records = list(pool.map(run_one, tasks))
    else:
        records = [run_one(t) for t in tasks]

    count = len(records)
    pass_at_1 = sum(1 for r in records if r.passed_turn_1) / count if count else 0.0
    pass_at_k = sum(1 for r in records if r.passed_final) / count if count else 0.0
    mean_score = sum(r.score_final for r in records) / count if count else 0.0
    mut_rates = [r.mutation_kill_rate for r in records if r.mutation_kill_rate is not None]
    mean_mut = (sum(mut_rates) / len(mut_rates)) if mut_rates else None

    return EvalSummary(
        skill=skill,
        split=split,
        model=model_label,
        skill_lines=len(skill_text.splitlines()),
        skill_approx_tokens=approx_tokens(skill_text),
        task_count=count,
        pass_at_1=round(pass_at_1, 4),
        pass_at_k=round(pass_at_k, 4),
        mean_score=round(mean_score, 4),
        mean_mutation_kill_rate=None if mean_mut is None else round(mean_mut, 4),
        results=records,
    )


def check_regressions(current: EvalSummary, baseline: dict[str, Any], tolerance: float = 0.0) -> list[str]:
    regressions: list[str] = []
    if current.mean_score + tolerance < float(baseline.get("mean_score", 0.0)):
        regressions.append(
            f"mean_score regressed: {current.mean_score:.4f} < baseline {baseline['mean_score']:.4f}"
        )
    if current.pass_at_1 + tolerance < float(baseline.get("pass_at_1", 0.0)):
        regressions.append(
            f"pass_at_1 regressed: {current.pass_at_1:.4f} < baseline {baseline['pass_at_1']:.4f}"
        )
    base_by_id = {r["task_id"]: r for r in baseline.get("results", [])}
    for rec in current.results:
        prev = base_by_id.get(rec.task_id)
        if prev and prev.get("passed_final") and not rec.passed_final:
            regressions.append(f"task '{rec.task_id}' regressed from PASS to FAIL")
    return regressions


def render_markdown(summary: EvalSummary) -> str:
    lines = [
        f"# Skill Eval Report: `{summary.skill}` ({summary.split})",
        "",
        f"- Model: `{summary.model}`",
        f"- Skill size: `{summary.skill_lines}` lines (~`{summary.skill_approx_tokens}` tokens)",
        f"- Pass@1: `{summary.pass_at_1 * 100:.1f}%` | Pass@k: `{summary.pass_at_k * 100:.1f}%` | Mean score: `{summary.mean_score:.3f}`",
    ]
    if summary.mean_mutation_kill_rate is not None:
        lines.append(f"- Mean mutation kill rate: `{summary.mean_mutation_kill_rate * 100:.1f}%`")
    lines.extend(["", "| Task | Pass@1 | Pass@k | Turns | Score | Mut kill | Diagnostics |", "| :--- | :---: | :---: | :---: | :---: | :---: | :--- |"])
    for r in summary.results:
        mut = "-" if r.mutation_kill_rate is None else f"{r.mutation_kill_rate * 100:.0f}%"
        diag = "; ".join(r.diagnostics)[:120].replace("|", "/") if r.diagnostics else "ok"
        lines.append(
            f"| `{r.task_id}` | {'PASS' if r.passed_turn_1 else 'FAIL'} | {'PASS' if r.passed_final else 'FAIL'} "
            f"| {r.turns_used} | {r.score_final:.2f} | {mut} | {diag} |"
        )
    return "\n".join(lines) + "\n"


def _reference_mock_client(tasks: list[dict[str, Any]]) -> ModelClient:
    refs = json.loads((EVAL_DIR / "tasks/reference_solutions.json").read_text(encoding="utf-8"))
    by_prompt = {t["prompt"]: refs[t["id"]] for t in tasks if t["id"] in refs}

    def respond(_sys: str, messages: list[dict[str, str]]) -> str:
        return by_prompt[messages[0]["content"]]

    return MockModelClient(respond)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--skill", choices=("author", "implement"), required=True)
    parser.add_argument("--skill-file", type=Path, help="Override path to SKILL.md")
    parser.add_argument("--split", choices=("dev", "holdout", "all"), default="holdout")
    parser.add_argument("--provider", default="reference", help="reference | openai | openrouter | foundry | anthropic | gemini")
    parser.add_argument("--model", default="reference-gold")
    parser.add_argument("--base-url", default=None)
    parser.add_argument("--repair-turns", type=int, default=1)
    parser.add_argument("--timeout", type=int, default=180)
    parser.add_argument("--concurrency", type=int, default=1)
    parser.add_argument("--no-mutate", action="store_true")
    parser.add_argument("--baseline", type=Path, help="Baseline JSON report for regression comparison")
    parser.add_argument("--fail-on-regression", action="store_true")
    parser.add_argument("--json-out", type=Path)
    parser.add_argument("--markdown-out", type=Path)
    args = parser.parse_args()

    skill_path = args.skill_file or SKILL_PATHS[args.skill]
    skill_text = skill_path.read_text(encoding="utf-8")
    tasks = load_tasks(args.skill, args.split)

    if args.provider == "reference":
        client = _reference_mock_client(tasks)
    else:
        client = build_client(args.provider, args.model, base_url=args.base_url, timeout=args.timeout)

    summary = evaluate_skill(
        skill=args.skill,
        skill_text=skill_text,
        tasks=tasks,
        client=client,
        model_label=f"{args.provider}:{args.model}",
        split=args.split,
        repair_turns=args.repair_turns,
        run_mutate=not args.no_mutate,
        concurrency=args.concurrency,
    )

    md = render_markdown(summary)
    print(md)
    if args.json_out:
        args.json_out.parent.mkdir(parents=True, exist_ok=True)
        args.json_out.write_text(json.dumps(summary.to_dict(), indent=2), encoding="utf-8")
    if args.markdown_out:
        args.markdown_out.parent.mkdir(parents=True, exist_ok=True)
        args.markdown_out.write_text(md, encoding="utf-8")

    if args.baseline:
        base_data = json.loads(args.baseline.read_text(encoding="utf-8"))
        regs = check_regressions(summary, base_data)
        if regs:
            for reg in regs:
                print(f"[REGRESSION] {reg}", file=sys.stderr)
            if args.fail_on_regression:
                return 1
        else:
            print("[OK] Zero regressions against baseline.")

    return 0 if summary.pass_at_k == 1.0 or not args.fail_on_regression else 0


if __name__ == "__main__":
    raise SystemExit(main())
