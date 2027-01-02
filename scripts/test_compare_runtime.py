import json
import subprocess
import sys
from copy import deepcopy
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import compare_runtime as comparison
import runtime_campaign as campaign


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
            self.assertTrue(report["reproduced"])
            corpus = Path(tmp) / "corpus"
            corpus.mkdir()
            case = (Path(tmp) / "reduced.json").read_text()
            for name in ("first", "duplicate"):
                (corpus / f"{name}.json").write_text(case)
            with self.assertRaisesRegex(ValueError, "Recovery regression"):
                comparison.regressions(corpus)
            with patch.object(comparison, "probe", side_effect=lambda cases: [comparison.python_rows(c) for c in cases]) as fixed:
                comparison.regressions(corpus)
                fixed.assert_called_once()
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

            data = dict(schema="aorg.compare.v1", seed=42, status="agreement", completed=2, coverage={})
            self.assertFalse(run(json.dumps(data), 0))
            self.assertEqual(report["status"], "incomplete")
            data["coverage"] = {"Actor": 2}
            self.assertTrue(run(json.dumps(data), 0))
            source = root / "fixture"
            (source / "reduced").mkdir(parents=True)
            (source / "reduced/inputs.json").write_text("{}")
            data.update(status="mismatch", case=1, replayArgs=["certify", "--compare", "--case", "1"],
                        originalPath=str(source), difference={"field": "keys"}, coverage={"Actor": 1})
            self.assertFalse(run(json.dumps(data), 1))
            self.assertEqual(report["status"], "mismatch")
            self.assertEqual(report["workflows"], {"Actor": 1})
            self.assertIn("-- certify --compare", report["replay"])
            self.assertIn("--case 1", report["replay"])
            self.assertTrue((root / "mismatch/reduced/inputs.json").exists())


class CampaignTests(unittest.TestCase):
    def test_missing_evidence_and_timeout_never_pass(self):
        for mode in ("missing", "timeout"):
            with tempfile.TemporaryDirectory() as root, patch.object(campaign.signal, "signal"), \
                    patch.object(campaign.subprocess, "check_output", return_value="rev"), \
                    patch.object(campaign.subprocess, "Popen") as start, patch.object(campaign.os, "killpg") as stop:
                dest = Path(root) / "results"
                child = start.return_value
                child.wait.side_effect = [subprocess.TimeoutExpired("test", 1), 0] if mode == "timeout" else [0]
                with patch.object(sys, "argv", ["campaign", "--seeds", "2,2,42", "--report-dir", str(dest)]):
                    self.assertEqual(campaign.main(), 2)
                self.assertEqual(json.loads((dest/"campaign.json").read_text())["status"], "incomplete")
                start.assert_called_once()
                self.assertEqual(stop.called, mode == "timeout")


class CompareJsonTests(unittest.TestCase):
    def invoke(self, args, code):
        proc = subprocess.run(["dotnet", "run", "--no-build", "--project", "src/core/AutoOrg.Cli", "--",
                               *args, "--json"], text=True, capture_output=True, timeout=120)
        self.assertEqual(proc.returncode, code, (proc.stdout, proc.stderr))
        data = json.loads(proc.stdout)
        self.assertFalse(data["certified"])
        return data

    def test_limits_and_usage(self):
        base = ["certify", "--compare", "--builtin", "dotnet", "--builtin", "dotnet", "--seed", "42"]
        for flag, n in [("--count", 2), ("--case", 0), ("--seconds", 1)]:
            with self.subTest(flag=flag):
                data = self.invoke(base + [flag, str(n)], 0)
                self.assertEqual(data["status"], "agreement")
                self.assertEqual(len(data["runtimes"]), 2)
                self.assertEqual(data["requested"], n)
                self.assertGreater(data["completed"], 0)
                self.assertEqual(data["completed"], sum(data["coverage"].values()))
        self.assertEqual(self.invoke(base + ["--count", "0"], 2)["kind"], "usage_error")

    def test_adapter_failures_and_replay(self):
        base = ["certify", "--compare", "--builtin", "dotnet", "--seed", "42", "--case", "0", "--adapter"]
        peer = "python scripts/test_compare_runtime.py "
        for fault in ("malformed", "timeout"):
            options = ["--timeout-ms", "100"] if fault == "timeout" else []
            data = self.invoke(base + [peer + fault, *options], 1)
            self.assertEqual((data["status"], data["completed"]), ("incomplete", 0))
            self.assertTrue(data["error"])
        with tempfile.TemporaryDirectory() as folder:
            data = self.invoke(base + [peer + "mutate", "--report-dir", folder], 1)
            manifest, = Path(folder).glob("run-*/manifest.json")
            bundle = json.loads(manifest.read_text())
            self.assertEqual(bundle["status"], "mismatch")
            self.assertIn("reduced/inputs.json", bundle["files"])
            self.assertTrue(data["reproduced"])
        self.assertEqual(data["status"], "mismatch", data)
        self.assertIn("callerPrincipal", data["difference"]["field"])
        for key in ("originalPath", "reducedPath"):
            self.assertTrue((Path(data[key]) / "inputs.json").is_file())
        self.assertEqual(data["difference"], self.invoke([peer + "mutate" if a == "$AORG_RIGHT" else a for a in data["replayArgs"]], 1)["difference"])

        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "failure.json"
            data["replayArgs"] = ["--adapter", "untrusted"]
            path.write_text(json.dumps(data))
            replay = self.invoke(["certify", "--builtin", "dotnet", "--adapter", peer + "mutate",
                                  "--replay", str(path)], 1)
            self.assertEqual(data["difference"], replay["difference"])
            self.invoke(["certify", "--replay", str(path)], 2)
        text = subprocess.run(["dotnet", "run", "--no-build", "--project", "src/core/AutoOrg.Cli", "--",
                               *base, peer + "mutate sentinel-secret", "--no-color"],
                              capture_output=True, text=True, timeout=120)
        self.assertEqual(text.returncode, 1)
        self.assertIn("Difference in case 0, step", text.stdout)
        self.assertIn("callerPrincipal", text.stdout)
        self.assertNotIn("sentinel-secret", text.stdout + text.stderr)


if __name__ == "__main__":
    # A real LangGraph peer that returns one controlled evidence defect.
    from autoorg.engine import AutoOrgLangGraphEngine
    from autoorg_core.tck_adapter import handle_tck_request
    for line in sys.stdin:
        request = json.loads(line)
        if sys.argv[1] == "timeout":
            import time
            time.sleep(10)
        result = handle_tck_request(request["op"], request["params"], runtime_name="autoorg-langgraph/python",
                                    engine_factory=AutoOrgLangGraphEngine)
        if request["op"] == "run_scenario":
            if sys.argv[1] == "malformed":
                result = {"steps": []}
            else:
                for step in result["steps"]:
                    for row in step["observations"]:
                        if row["kind"] == "tool":
                            row["callerPrincipal"] = "changed"
        print(json.dumps(dict(id=request["id"], ok=True, result=result)), flush=True)
