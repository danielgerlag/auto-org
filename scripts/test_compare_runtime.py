from copy import deepcopy
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import compare_runtime as comparison


class RecoveryTests(unittest.TestCase):
    def test_regression_454_and_replay(self):
        case = comparison.history(42, 4)
        self.assertEqual(case, comparison.history(42, 4))
        first, second = comparison.python_rows(case)
        self.assertTrue(first["neverSent"])
        self.assertFalse(second["neverSent"])
        self.assertEqual(second["confirm"], second["keys"][1])
        self.assertEqual(second["remaining"], ["effect-2"])
        self.assertNotEqual(first["cutoff"], second["cutoff"])

    def test_equivalent_instants_and_recovery_mutations(self):
        rows = comparison.python_rows(comparison.history(42, 1))
        other = deepcopy(rows)
        other[0]["first"] = rows[0]["first"].replace("Z", "+00:00")
        self.assertIsNone(comparison.difference(rows, other))
        for field, changed in dict(confirm=None, neverSent=True, cutoff=rows[0]["first"],
                                   keys=["replaced"], remaining=[]).items():
            with self.subTest(field=field):
                other = deepcopy(rows)
                other[0][field] = changed
                self.assertEqual(comparison.difference(rows, other)["field"], field)
        with self.assertRaises(ValueError):
            comparison.difference(rows, [])

    def test_mismatch_reduces_and_records_replay(self):
        def mutate(cases):
            rows = [comparison.python_rows(case) for case in cases]
            rows[0][-1]["keys"][0] = "rotated"
            return rows

        with tempfile.TemporaryDirectory() as tmp, patch.object(comparison, "probe", mutate):
            report = {}
            self.assertFalse(comparison.recovery(42, [2], Path(tmp), report))
            self.assertEqual(report["difference"]["field"], "keys")
            self.assertIn("--case 2", report["replay"])
            self.assertLess((Path(tmp) / "reduced.json").stat().st_size, (Path(tmp) / "input.json").stat().st_size)

    def test_agreement_requires_full_coverage_and_mismatch_retains_reduced_input(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            report = {"status": "incomplete"}

            def run(lines, code):
                def fake_cli(command, **kwargs):
                    print(lines, file=kwargs["stdout"])
                    return comparison.subprocess.CompletedProcess(command, code)
                with patch.object(comparison.subprocess, "run", fake_cli):
                    return comparison.workflows(42, 2, root, report)

            self.assertFalse(run("Agree: 2 workflows (1 ms/workflow).", 0))
            self.assertEqual(report["status"], "incomplete")
            self.assertTrue(run('Agree: 2 workflows (1 ms/workflow).\nCoverage: {"Actor":2}', 0))
            source = root / "fixture"
            (source / "reduced").mkdir(parents=True)
            (source / "reduced/inputs.json").write_text("{}")
            self.assertFalse(run(f"Difference in case 1, step 1, keys: left a, right b.\nSaved: {source}", 1))
            self.assertEqual(report["status"], "mismatch")
            self.assertIn("--case 1", report["replay"])
            self.assertTrue((root / "mismatch/reduced/inputs.json").exists())
