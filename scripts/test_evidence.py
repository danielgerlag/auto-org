import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

from jsonschema import ValidationError, validate
from check_evidence import SCHEMA, check


class EvidenceTests(unittest.TestCase):
    def test_cli(self):
        with tempfile.TemporaryDirectory() as root:
            directory = Path(root) / "reports"
            cmd = ["dotnet", "run", "--project", "src/core/AutoOrg.Cli", "--no-build", "--", "certify",
                   "--json", "--report-dir", str(directory)]
            def run(code, *args):
                before = set(directory.glob("run-*"))
                proc = subprocess.run(cmd + list(args), text=True, capture_output=True, timeout=150)
                self.assertEqual(proc.returncode, code, proc.stderr)
                json.loads(proc.stdout)
                path, = set(directory.glob("run-*")) - before
                doc = json.loads((path / "manifest.json").read_text())
                validate(doc, SCHEMA)
                self.assertEqual(sum(doc["counts"].values()), len(doc["checks"]))
                self.assertNotIn("sentinel", "".join(f.read_text() for f in path.glob("*.json")))
                return path, doc
            full, doc = run(0, "--profile", "durable", "--builtin", "dotnet")
            self.assertEqual(("passed", 24, True), (doc["status"], doc["counts"]["passed"], doc["complete"]))
            moved = Path(shutil.move(full, Path(root) / "moved")) / "manifest.json"
            check(moved, "durable")
            for change in (dict(complete=False), dict(schema="unknown"), dict(checks=doc["checks"][1:])):
                moved.write_text(json.dumps(dict(doc, **change)))
                with self.assertRaises((ValidationError, ValueError)):
                    check(moved, "durable")
            _, partial = run(0, "--builtin", "dotnet", "--suite", "4")
            self.assertEqual(("partial", False), (partial["status"], partial["certified"]))
            _, failure = run(1, "--adapter", "python tests/AutoOrg.Tests/tck_fault.py refuse 4.0 sentinel", "--suite", "4")
            self.assertEqual("failed", failure["status"])
            _, failed = run(1, "--adapter", "missing-tck-adapter-sentinel")
            self.assertFalse(failed["complete"])
            self.assertEqual("incomplete",failed["status"])
            _, model = run(0, "--builtin", "dotnet", "--model", "reentrant-upgrade")
            self.assertEqual("bounded-pass", model["status"])
            proc = subprocess.run([*cmd[:-1], str(moved), "--builtin", "dotnet"], capture_output=True, text=True)
            self.assertIn("writable --report-dir", proc.stdout)
            self.assertNotEqual(proc.returncode, 0)

    def test_interrupted_and_mismatch(self):
        for status in ("interrupted", "mismatch"):
            fixture = dict(schema="aorg.evidence.v1", protocol="4.0", toolVersion="dev", revision=None,
                           profile="comparison", targets=["a","b"], status=status, complete=False, certified=False,
                           elapsedMs=0, checks=[], files=[], counts=dict(passed=0, failed=0, unsupported=0, notRun=0))
            validate(fixture, SCHEMA)
