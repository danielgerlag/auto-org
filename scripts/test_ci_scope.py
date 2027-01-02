import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import unittest

from ci_scope import JOBS, gate_errors, select_jobs


SCRIPT = Path(__file__).with_name("ci_scope.py").resolve()


class ScopeTests(unittest.TestCase):
    def test_documentation_keeps_snippets_without_expensive_jobs(self):
        self.assertEqual({"snippets"}, select_jobs(["README.md", "docs/testing.md"]))
        self.assertEqual(set(), select_jobs(["docs/public/logo.svg", "docs/public/auto-org-mark-dark.svg", "docs/package.json"]))

    def test_runtime_and_harness_dependencies(self):
        shared_runtime = set(JOBS) - {"helm", "tlaps", "microsaas_macos", "desktop_safeguards", "messaging", "aws_templates"}
        cases = {
            "src/maf/AutoOrg.Plugin.Postgres/PostgresOrgRegistryStore.cs":
                {"dotnet", "binaries", "persistence", "desktop", "orleans", "persistence_tla"},
            "src/messaging/AutoOrg.Messaging.Kafka/Kafka.cs": {"dotnet", "messaging", "binaries"},
            "scripts/check_installed_plugins.py": {"dotnet", "binaries"},
            ".github/workflows/test-installers.yml": {"dotnet", "binaries"},
            "examples/EventDrivenOrders/bindings/kafka.toml": {"dotnet", "dotnet_examples", "python", "snippets", "messaging"},
            "tests/AutoOrg.Messaging.Amqp.Tests/AmqpTests.cs": {"dotnet"},
            "scripts/package_server_plugin.py": {"dotnet", "messaging", "binaries"},
            "scripts/package_server_plugins.sh": {"dotnet", "messaging", "binaries"},
            "scripts/test_package_server_plugin.py": {"dotnet"},
            "src/python/autoorg-messaging-aws/pyproject.toml": {"python", "messaging"},
            "src/python/autoorg-messaging-azure-storage/tests/test_queue.py": {"python", "messaging"},
            "src/core/AutoOrg.Core/OrgStepKernel.cs": shared_runtime,
            "src/core/AutoOrg.Runtime/OrgActor.cs": shared_runtime,
            "src/maf/AutoOrg.Server/Program.cs":
                {"dotnet", "orleans", "persistence", "persistence_tla", "binaries", "desktop", "windows_arm"},
            "src/maf/AutoOrg.Runtime.Maf/TypedContractAdapters.cs": shared_runtime,
            "src/core/AutoOrg.Verify/TlaEmitter.cs":
                {"dotnet", "dotnet_examples", "python", "snippets", "binaries", "desktop"},
            "src/maf/AutoOrg.Runtime.Orleans/OrgGrain.cs":
                {"dotnet", "orleans", "persistence_tla", "binaries"},
            "src/maf/AutoOrg.Persistence.Postgres/PostgresActorStateStore.cs":
                {"dotnet", "persistence", "persistence_tla", "binaries", "desktop"},
            "infra/hosted/docker-compose.yml": {"desktop"},
            "infra/aws/ecs/Dockerfile": {"dotnet", "binaries", "desktop"},
            "src/maf/AutoOrg.Runtime.Bedrock/BedrockModelDriver.cs":
                {"dotnet", "dotnet_examples", "python", "snippets", "binaries"},
            "src/python/autoorg-core/autoorg_core/kernel.py":
                {"python", "persistence", "dotnet", "snippets"},
            "src/python/autoorg-core/autoorg_core/atomic_files.py":
                {"python", "persistence", "dotnet", "snippets", "desktop"},
            "src/python/autoorg-core/pyproject.toml":
                {"python", "persistence", "dotnet", "snippets"},
            "src/langgraph/autoorg/engine.py": {"python", "persistence", "dotnet", "snippets"},
            "tests/AutoOrg.Tests/tck_event_fault.py": {"dotnet"},
            "tests/AutoOrg.Tests/OrleansProviderTests.cs":
                {"dotnet", "orleans"},
            "tests/AutoOrg.Tests/PersistenceContractTests.cs": {"dotnet", "persistence"},
            "tests/AutoOrg.Tests/PersistenceProviderContractTests.cs": {"dotnet", "persistence"},
            "tests/AutoOrg.Tests/IngressInboxTests.Orleans.cs":
                {"dotnet", "orleans", "persistence"},
            "tests/AutoOrg.Tests/InductiveProofTests.cs": {"dotnet"},
            "tests/fixtures/bundles/mixed-effects-progress.aorg": {"dotnet", "python"},
            "tests/AutoOrg.Tests/FileInUseTests.cs": {"dotnet", "desktop"},
            "src/python/autoorg-core/tests/test_kernel.py": {"python"},
            "src/python/autoorg-core/tests/test_files_in_use.py": {"python", "desktop"},
            "src/langgraph/tests/test_cross_runtime_parity_e2e.py": {"python"},
            "src/python/autoorg-core/tests/test_persistence_provider_contracts.py":
                {"python", "persistence"},
            "src/python/autoorg-core/tests/test_persistence_contracts.py":
                {"python", "persistence"},
            "src/python/autoorg-core/tests/inbox_contract.py":
                {"python", "persistence"},
            "src/langgraph/tests/test_persistence_provider_contracts.py":
                {"python", "persistence"},
            "src/langgraph/tests/test_agent_replay.py": {"python", "persistence"},
            "src/langgraph/tests/conftest.py": {"python", "persistence"},
            "infra/kubernetes/helm/auto-org/templates/service.yaml":
                {"helm", "dotnet", "binaries"},
            "infra/scale-test/python-host/server.py":
                {"dotnet", "python", "persistence"},
            "infra/aws/ecs/aorg-ecs.yaml": {"dotnet", "binaries", "aws_templates"},
            "infra/aws/ec2/aorg-ec2.yaml": {"dotnet", "binaries", "aws_templates"},
            ".github/workflows/release.yml": {"aws_templates"},
            ".github/workflows/publish-aws-templates.yml": {"aws_templates"},
            "scripts/publish-aws-templates.sh": {"aws_templates"},
            "scripts/test_publish_aws_templates.py": {"aws_templates"},
            "examples/ExternContractGate/refund-calculator.aorg":
                {"dotnet", "dotnet_examples", "python", "snippets"},
            "examples/ExternContractGate/maf/Program.cs":
                {"dotnet", "dotnet_examples", "snippets"},
            "examples/ExternContractGate/langgraph/app.py": {"python", "dotnet_examples"},
            "examples/MicroSaaSCompany/world/web/walkthroughs.js":
                {"dotnet", "dotnet_examples", "python", "snippets", "microsaas_macos"},
            "specs/tla/PersistenceBatches.tla": {"dotnet", "persistence_tla"},
            "specs/tla/proofs/PerKeyInduction.tla": {"tlaps"},
            "scripts/check_tla_proofs.sh": {"tlaps"},
            "scripts/verify_orleans.sh": {"orleans"},
            "scripts/test_verify_persistence.py": {"persistence"},
            "scripts/verify_memory_interop.cs": {"persistence"},
            "scripts/verify_inbox_interop.py": {"persistence"},
            "scripts/test_verify_persistence_tla.py": {"persistence_tla"},
            "scripts/test_verify_examples.py": {"dotnet_examples", "python", "snippets"},
            "scripts/check_spec_and_skill_drift.py": {"snippets"},
            "libs/stripe/stripe.aorg": {"snippets"},
            "evals/skills/grade.py": {"snippets"},
            "scripts/publish_binaries.sh": {"binaries", "windows_arm"},
            "tests/desktop/wasm.test.mjs": {"desktop", "desktop_safeguards", "windows_arm"},
            "tests/desktop/phase1.test.mjs": {"desktop", "desktop_safeguards", "windows_arm"},
            "tests/desktop/package-lock.json": {"desktop", "desktop_safeguards", "windows_arm"},
            "tools/map-app/main.js": {"desktop"},
            "templates/schema.json": {"desktop"},
            "examples/LiveTreasuryBank/app/server.py": {"dotnet", "dotnet_examples", "python", "snippets", "desktop"},
            "examples/RequestBoard/board.py": {"dotnet", "dotnet_examples", "python", "snippets", "desktop"},
            "examples/GitHubSoftwareFactory/ai-app/server.py": {"dotnet", "dotnet_examples", "python", "snippets", "desktop"},
            "packaging/agents/manifest.json": {"desktop"},
        }
        for path, expected in cases.items():
            with self.subTest(path=path):
                self.assertEqual(expected, select_jobs([path]))

    def test_safeguard_mutations_run_only_for_safeguards_and_their_tests(self):
        server = {"dotnet", "orleans", "persistence", "persistence_tla", "binaries", "desktop", "windows_arm"}
        shared_runtime = set(JOBS) - {"helm", "tlaps", "microsaas_macos", "messaging", "aws_templates"}
        cases = {
            "src/maf/AutoOrg.Server/Desktop/OwnerGate.cs": server | {"desktop_safeguards"},
            "src/maf/AutoOrg.Server/Desktop/DesktopHost.cs": server | {"desktop_safeguards"},
            "src/core/AutoOrg.Core/AorgParser.cs": shared_runtime,
            "src/core/AutoOrg.Runtime/InboxStores.cs": shared_runtime,
            "tests/desktop/phase1.cases.mjs": {"desktop", "desktop_safeguards", "windows_arm"},
            "scripts/check_desktop_safeguards.py": {"desktop", "desktop_safeguards"},
            "scripts/test_desktop_safeguards.py": {"desktop", "desktop_safeguards"},
            "tests/desktop/safeguard-reporter.mjs": {"desktop", "desktop_safeguards", "windows_arm"},
            "src/maf/AutoOrg.Server/Program.cs": server,
            "src/core/AutoOrg.Verify/TlaEmitter.cs":
                {"dotnet", "dotnet_examples", "python", "snippets", "binaries", "desktop"},
        }
        for path, expected in cases.items():
            with self.subTest(path=path):
                self.assertEqual(expected, select_jobs([path]))

    def test_ci_shared_configuration_and_unknown_inputs_run_everything(self):
        for path in (".github/workflows/ci.yml", "scripts/ci_scope.py",
                     "scripts/test_ci_scope.py", "src/Directory.Build.props",
                     "AutoOrg.slnx", "global.json", "new-runtime/kernel.rs",
                     "src/maf/AutoOrg.NewAdapter/Adapter.cs",
                     "tests/AutoOrg.Tests/RequestCaptureServer.cs"):
            with self.subTest(path=path):
                self.assertEqual(set(JOBS), select_jobs([path]))

    def test_changes_are_combined(self):
        self.assertEqual({"snippets", "orleans"}, select_jobs([
            "docs/testing.md", "scripts/verify_orleans.sh",
        ]))

    def test_workflow_requires_every_selectable_job(self):
        workflow = (SCRIPT.parent.parent / ".github/workflows/ci.yml").read_text()
        outputs = set(re.findall(r"steps\.scope\.outputs\.(\w+)", workflow))
        jobs = set(re.findall(
            r"^  ([a-z][a-z-]+):$", workflow.split("\njobs:\n", 1)[1], re.MULTILINE,
        ))
        gate = workflow.split("\n  ci:\n", 1)[1]
        required = set(re.findall(r"^      - ([a-z][a-z-]+)$", gate, re.MULTILINE))
        self.assertEqual(set(JOBS), outputs)
        self.assertEqual(set(JOBS.values()) | {"changes", "ci"}, jobs)
        self.assertEqual(set(JOBS.values()) | {"changes"}, required)
        for key, job in JOBS.items():
            with self.subTest(job=job):
                section = re.split(
                    r"\n  [a-z][a-z-]+:\n", workflow.split(f"\n  {job}:\n", 1)[1], maxsplit=1,
                )[0]
                self.assertIn(f"if: needs.changes.outputs.{key} == 'true'", section)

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
                f"{key}={str(key in {'orleans', 'snippets'}).lower()}\n" for key in JOBS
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
        for key, job in JOBS.items():
            for result in ("failure", "cancelled", "skipped"):
                needs = self.needs()
                needs["changes"]["outputs"][key] = "true"
                needs[job]["result"] = result
                with self.subTest(job=job, result=result):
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
