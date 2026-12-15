import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

from ci_scope import JOBS, gate_errors, select_jobs


SCRIPT = Path(__file__).with_name("ci_scope.py").resolve()


class ScopeTests(unittest.TestCase):
    def test_documentation_keeps_snippets_without_expensive_jobs(self):
        self.assertEqual({"python"}, select_jobs(["README.md", "docs/testing.md"]))
        self.assertEqual(set(), select_jobs(["docs/public/logo.svg", "docs/package.json"]))

    def test_runtime_and_harness_dependencies(self):
        cases = {
            "src/core/AutoOrg.Core/OrgStepKernel.cs": set(JOBS) - {"helm", "tlaps"},
            "src/maf/AutoOrg.Server/Program.cs":
                {"dotnet", "orleans", "persistence", "binaries", "python"},
            "src/maf/AutoOrg.Runtime.Maf/TypedContractAdapters.cs":
                {"dotnet", "orleans", "persistence", "binaries", "python"},
            "src/python/autoorg-core/autoorg_core/kernel.py":
                {"python", "persistence", "dotnet"},
            "src/langgraph/autoorg/engine.py": {"python", "persistence"},
            "tests/AutoOrg.Tests/OrleansProviderTests.cs":
                {"dotnet", "orleans", "persistence", "python"},
            "infra/kubernetes/helm/auto-org/templates/service.yaml":
                {"helm", "dotnet", "binaries"},
            "infra/scale-test/python-host/server.py":
                {"dotnet", "python", "persistence"},
            "infra/aws/ecs/aorg-ecs.yaml": {"dotnet", "binaries"},
            "examples/ExternContractGate/refund-calculator.aorg": {"dotnet", "python"},
            "specs/tla/PersistenceBatches.tla": {"dotnet", "python"},
            "specs/tla/proofs/PerKeyInduction.tla": {"tlaps"},
            "scripts/check_tla_proofs.sh": {"tlaps"},
            "scripts/verify_orleans.sh": {"orleans"},
            "scripts/test_verify_persistence.py": {"persistence"},
            "scripts/verify_memory_interop.cs": {"persistence"},
            "scripts/test_verify_persistence_tla.py": {"dotnet"},
            "scripts/test_verify_examples.py": {"dotnet", "python"},
            "scripts/publish_binaries.sh": {"binaries"},
        }
        for path, expected in cases.items():
            with self.subTest(path=path):
                self.assertEqual(expected, select_jobs([path]))

    def test_ci_shared_configuration_and_unknown_inputs_run_everything(self):
        for path in (".github/workflows/ci.yml", "scripts/ci_scope.py",
                     "scripts/test_ci_scope.py", "src/Directory.Build.props",
                     "AutoOrg.slnx", "global.json", "new-runtime/kernel.rs"):
            with self.subTest(path=path):
                self.assertEqual(set(JOBS), select_jobs([path]))

    def test_changes_are_combined(self):
        self.assertEqual({"python", "orleans"}, select_jobs([
            "docs/testing.md", "scripts/verify_orleans.sh",
        ]))

    def test_git_diff_includes_deleted_and_renamed_paths_not_base_branch_changes(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)

            def git(*args):
                return subprocess.check_output(["git", *args], cwd=root, text=True).strip()

            git("init", "-q")
            git("config", "user.email", "ci-test@example.invalid")
            git("config", "user.name", "CI test")
            (root / "scripts").mkdir()
            old = root / "scripts/verify_orleans.sh"
            old.write_text("provider test\n")
            git("add", ".")
            git("commit", "-qm", "base")
            base = git("rev-parse", "HEAD")
            git("mv", "scripts/verify_orleans.sh", "README.md")
            git("commit", "-qm", "rename provider script to documentation")
            head = git("rev-parse", "HEAD")
            git("checkout", "-q", "--detach", base)
            (root / "new-shared-config").write_text("base-only change\n")
            git("add", ".")
            git("commit", "-qm", "advance base")
            advanced_base = git("rev-parse", "HEAD")
            output_file = root / "outputs"
            env = dict(os.environ, GITHUB_OUTPUT=str(output_file))
            result = subprocess.run(
                [sys.executable, str(SCRIPT), "--base", advanced_base, "--head", head],
                cwd=root, env=env, text=True, capture_output=True, check=True,
            )
            expected = "".join(
                f"{key}={str(key in {'orleans', 'python'}).lower()}\n" for key in JOBS
            )
            self.assertEqual(expected, result.stdout)
            self.assertEqual(expected, output_file.read_text())
            result = subprocess.run(
                [sys.executable, str(SCRIPT), "--all"],
                cwd=root, env=env, text=True, capture_output=True, check=True,
            )
            self.assertTrue(all(line.endswith("=true") for line in result.stdout.splitlines()))


class GateTests(unittest.TestCase):
    def needs(self):
        return {
            "changes": {"result": "success", "outputs": {
                key: "true" if key == "python" else "false" for key in JOBS
            }},
            **{job: {"result": "success" if key == "python" else "skipped"}
               for key, job in JOBS.items()},
        }

    def test_accepts_success_and_intentional_skips(self):
        self.assertEqual([], gate_errors(self.needs()))

    def test_rejects_failure_cancellation_and_unexpected_skip(self):
        for result in ("failure", "cancelled", "skipped"):
            needs = self.needs()
            needs["python-langgraph"]["result"] = result
            with self.subTest(result=result):
                self.assertTrue(gate_errors(needs))

    def test_rejects_detector_failure_missing_output_and_unselected_failure(self):
        needs = self.needs()
        needs["changes"]["result"] = "failure"
        self.assertTrue(gate_errors(needs))
        needs = self.needs()
        del needs["changes"]["outputs"]["python"]
        self.assertTrue(gate_errors(needs))
        needs = self.needs()
        needs["helm-chart"]["result"] = "failure"
        self.assertTrue(gate_errors(needs))

    def test_gate_command_exits_nonzero_on_failure(self):
        needs = self.needs()
        needs["python-langgraph"]["result"] = "cancelled"
        result = subprocess.run(
            [sys.executable, str(SCRIPT), "--check-results"],
            env=dict(os.environ, NEEDS_JSON=json.dumps(needs)),
            text=True, capture_output=True,
        )
        self.assertEqual(1, result.returncode)
        self.assertIn("python-langgraph", result.stderr)


if __name__ == "__main__":
    unittest.main()
