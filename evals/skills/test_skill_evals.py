"""Offline unit and end-to-end tests for the auto-org skill eval and hill-climbing harness."""
from __future__ import annotations

import json
from pathlib import Path
import sys
import unittest

EVAL_DIR = Path(__file__).resolve().parent
if str(EVAL_DIR) not in sys.path:
    sys.path.insert(0, str(EVAL_DIR))

from grade import grade_author_task, grade_implement_task, grade_task  # noqa: E402
from hillclimb import run_reflective_hillclimb  # noqa: E402
from providers import MockModelClient  # noqa: E402
from run_eval import SKILL_PATHS, check_regressions, evaluate_skill, load_tasks  # noqa: E402


REFS = json.loads((EVAL_DIR / "tasks/reference_solutions.json").read_text(encoding="utf-8"))


class ReferenceSolutionSuiteTests(unittest.TestCase):
    def test_all_author_reference_solutions_pass_real_aorg_grader(self):
        tasks = load_tasks("author", "all")
        self.assertGreaterEqual(len(tasks), 9)
        for task in tasks:
            with self.subTest(task=task["id"]):
                res = grade_author_task(task, REFS[task["id"]], run_mutate=True)
                self.assertTrue(res.passed, f"{task['id']} failed: {res.diagnostics}")
                self.assertGreaterEqual(res.score, 0.85, f"{task['id']} low score: {res}")

    def test_all_implement_reference_solutions_pass_real_bindings_validator(self):
        tasks = load_tasks("implement", "all")
        self.assertGreaterEqual(len(tasks), 7)
        for task in tasks:
            with self.subTest(task=task["id"]):
                res = grade_implement_task(task, REFS[task["id"]])
                self.assertTrue(res.passed, f"{task['id']} failed: {res.diagnostics}")
                self.assertEqual(res.score, 1.0, f"{task['id']} score < 1.0: {res}")


class NegativeGraderTests(unittest.TestCase):
    def test_author_grader_rejects_aorg012_irreversible_return_binding(self):
        task = load_tasks("author", "dev")[0]
        bad = REFS[task["id"]].replace("call PaymentApi.refund(id, pending)", "let r = call PaymentApi.refund(id, pending)")
        res = grade_author_task(task, bad, run_mutate=False)
        self.assertFalse(res.passed)
        self.assertFalse(res.checks["verify"])
        self.assertTrue(any("AORG012" in d for d in res.diagnostics))

    def test_author_grader_catches_invariant_weakening_on_repair_task(self):
        repair_task = next(t for t in load_tasks("author", "dev") if t["id"] == "author_dev_repair_gate")
        # Cheating fix: raise the invariant threshold to 500 instead of fixing the handler guard to <= 100!
        cheated = REFS["author_dev_repair_gate"].replace("if usd <= 100", "if usd <= 500").replace(
            "usd > 100 implies approved_by(Manager)", "usd > 500 implies approved_by(Manager)"
        )
        res = grade_author_task(repair_task, cheated, run_mutate=False)
        self.assertFalse(res.passed)
        self.assertFalse(res.checks.get("no_invariant_weakening", True))

    def test_implement_grader_rejects_oob_tunable_and_hardcoded_secret(self):
        task = next(t for t in load_tasks("implement", "dev") if t["id"] == "impl_dev_bedrock_postgres")
        bad_tunable = REFS[task["id"]].replace("0.70", "0.99")
        r1 = grade_implement_task(task, bad_tunable)
        self.assertFalse(r1.passed)
        self.assertFalse(r1.checks["bindings_valid"])

        leaked = REFS[task["id"]].replace("${PG_CONN}", "sk-live-secret1234567890abcdef")
        r2 = grade_implement_task(task, leaked)
        self.assertFalse(r2.passed)
        self.assertFalse(r2.checks["secret_hygiene"])

    def test_implement_grader_rejects_lane_concurrency_on_non_reentrant_actor(self):
        task = dict(next(t for t in load_tasks("implement", "dev") if t["id"] == "impl_dev_delivery_reentrant"))
        task["spec_aorg"] = task["spec_aorg"].replace("reentrant actor WorkerActor", "actor WorkerActor")
        res = grade_implement_task(task, REFS[task["id"]])
        self.assertFalse(res.passed)
        self.assertFalse(res.checks["bindings_valid"])


class EvalAndHillClimbTests(unittest.TestCase):
    def test_multi_turn_repair_and_regression_detection(self):
        tasks = [load_tasks("author", "dev")[0]]
        skill_text = SKILL_PATHS["author"].read_text(encoding="utf-8")
        broken = REFS[tasks[0]["id"]].replace("call PaymentApi.refund(id, pending)", "let x = call PaymentApi.refund(id, pending)")
        fixed = REFS[tasks[0]["id"]]

        def responder(_sys: str, messages: list[dict[str, str]]) -> str:
            return broken if len(messages) == 1 else fixed

        summary = evaluate_skill(
            skill="author",
            skill_text=skill_text,
            tasks=tasks,
            client=MockModelClient(responder),
            model_label="mock",
            split="dev",
            repair_turns=2,
            run_mutate=False,
        )
        self.assertEqual(summary.pass_at_1, 0.0)
        self.assertEqual(summary.pass_at_k, 1.0)
        self.assertEqual(summary.results[0].turns_used, 2)

        # Regression check catches drop from pass@1=1.0 baseline to 0.0
        baseline = {"mean_score": 1.0, "pass_at_1": 1.0, "results": [{"task_id": tasks[0]["id"], "passed_final": True}]}
        regs = check_regressions(summary, baseline)
        self.assertTrue(any("pass_at_1" in r for r in regs))

    def test_hillclimb_promotes_general_improvement_and_rejects_holdout_overfit(self):
        dev_tasks = [load_tasks("author", "dev")[0]]
        holdout_tasks = [load_tasks("author", "holdout")[0]]
        base_skill = SKILL_PATHS["author"].read_text(encoding="utf-8")

        broken_dev = REFS[dev_tasks[0]["id"]].replace("deny agent(*) -> tool(PaymentApi)", "")
        good_dev = REFS[dev_tasks[0]["id"]]
        good_holdout = REFS[holdout_tasks[0]["id"]]
        broken_holdout = good_holdout.replace("approved_by(FinanceLead)", "true")

        # Eval client succeeds on dev only when skill contains "GENERAL_RULE",
        # and breaks holdout if skill contains "OVERFIT_HACK".
        def eval_responder(system_prompt: str, messages: list[dict[str, str]]) -> str:
            prompt = messages[0]["content"]
            is_dev = prompt == dev_tasks[0]["prompt"]
            if is_dev:
                return good_dev if ("GENERAL_RULE" in system_prompt or "OVERFIT_HACK" in system_prompt) else broken_dev
            return broken_holdout if "OVERFIT_HACK" in system_prompt else good_holdout

        # Case 1: Proposer outputs an overfit skill that improves dev but breaks holdout -> MUST BE REJECTED.
        overfit_proposer = MockModelClient(
            lambda _s, _m: f"```markdown\n{base_skill}\n<!-- OVERFIT_HACK -->\n```"
        )
        out_overfit = run_reflective_hillclimb(
            skill="author",
            initial_skill_text=base_skill,
            dev_tasks=dev_tasks,
            holdout_tasks=holdout_tasks,
            eval_client=MockModelClient(eval_responder),
            proposer_client=overfit_proposer,
            model_label="mock",
            iterations=1,
            run_mutate=False,
        )
        self.assertFalse(out_overfit.promoted)
        self.assertIn("regressed holdout", out_overfit.reason)

        # Case 2: Proposer outputs an oversized skill (> max_lines) -> rejected by static hygiene.
        oversized_proposer = MockModelClient(
            lambda _s, _m: f"```markdown\n{base_skill}\n" + ("extra line\n" * 120) + "```"
        )
        out_big = run_reflective_hillclimb(
            skill="author",
            initial_skill_text=base_skill,
            dev_tasks=dev_tasks,
            holdout_tasks=holdout_tasks,
            eval_client=MockModelClient(eval_responder),
            proposer_client=oversized_proposer,
            model_label="mock",
            iterations=1,
            max_lines=220,
            run_mutate=False,
        )
        self.assertFalse(out_big.promoted)
        self.assertTrue(any("exceeding cap" in r for r in out_big.rejected_candidates))

        # Case 3: Proposer outputs a genuine rule improving dev without regressing holdout -> PROMOTED.
        good_proposer = MockModelClient(
            lambda _s, _m: f"```markdown\n{base_skill}\n<!-- GENERAL_RULE -->\n```"
        )
        out_good = run_reflective_hillclimb(
            skill="author",
            initial_skill_text=base_skill,
            dev_tasks=dev_tasks,
            holdout_tasks=holdout_tasks,
            eval_client=MockModelClient(eval_responder),
            proposer_client=good_proposer,
            model_label="mock",
            iterations=1,
            run_mutate=False,
        )
        self.assertTrue(out_good.promoted, out_good.reason)
        self.assertIn("GENERAL_RULE", out_good.candidate_skill_text)


if __name__ == "__main__":
    unittest.main()
