"""Rebuild broken Orleans engines in a disposable copy, never changing the CLI or its verdict."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]
GRAIN = "maf/AutoOrg.Runtime.Orleans/OrgActorGrain.cs"


class OrleansSourceFaults(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        scratch = tempfile.TemporaryDirectory(prefix="aorg-orleans-")
        cls.addClassCleanup(scratch.cleanup)
        cls.root = Path(scratch.name)
        tracked = subprocess.check_output(["git", "ls-files", "-z"], cwd=ROOT).decode()
        for name in tracked.split("\0"):
            if name and (ROOT / name).is_file():
                target = cls.root / name
                target.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(ROOT / name, target)
        cls.build("src/core/AutoOrg.Cli")
        cls.build("src/maf/AutoOrg.Server")
        cls.run_profile(expected=set())

    @classmethod
    def build(cls, project):
        subprocess.run(["dotnet", "build", project, "-c", "Release", "-v:q", "-clp:ErrorsOnly"],
                       cwd=cls.root, check=True, timeout=300)

    @classmethod
    def run_profile(cls, expected):
        server = cls.root / "src/maf/AutoOrg.Server/bin/Release/net10.0"
        cli = cls.root / "src/core/AutoOrg.Cli/bin/Release/net10.0/aorg.dll"
        run = subprocess.run(["dotnet", cli, "certify", "--builtin", "orleans", "--json"],
                             cwd=cls.root, text=True, stdout=subprocess.PIPE, timeout=100,
                             env={**os.environ, "PATH": str(server) + os.pathsep + os.environ["PATH"]})
        report = json.loads(run.stdout)
        checks = [check for suite in report["suites"] for check in suite["checks"]]
        failed = {c["id"]: c["detail"] for c in checks if not c["passed"]}
        if (run.returncode != int(bool(expected)) or report["passed"] != (not expected)
                or len(checks) != 25 or report["notRunChecks"] or failed.keys() != expected):
            raise AssertionError(run.stdout)
        return failed

    def mutate(self, file, original, replacement, expected):
        path = self.root / "src" / file
        source = path.read_text(encoding="utf-8")
        self.assertEqual(source.count(original), 1)
        try:
            path.write_text(source.replace(original, replacement), encoding="utf-8")
            self.build("src/maf/AutoOrg.Server")
            return self.run_profile(expected)
        finally:
            path.write_text(source, encoding="utf-8")

    def test_model_detects_overtaking_and_replays(self):
        path = self.root / "src" / GRAIN
        source = path.read_text(encoding="utf-8")
        guard = "var toolsHeld = storage.State.HeldToolItemId is not null;"
        self.assertEqual(source.count(guard), 1)
        server = self.root / "src/maf/AutoOrg.Server/bin/Release/net10.0"
        cli = self.root / "src/core/AutoOrg.Cli/bin/Release/net10.0/aorg.dll"

        def violation(*args):
            run = subprocess.run(["dotnet", cli, "certify", "--builtin", "orleans", "--json", *args],
                                 cwd=self.root, text=True, stdout=subprocess.PIPE, timeout=100,
                                 env={**os.environ, "PATH": str(server) + os.pathsep + os.environ["PATH"]})
            report = json.loads(run.stdout)
            self.assertEqual(run.returncode, 1, run.stdout)
            self.assertEqual(report["status"], "violation", run.stdout)
            self.assertIn("expected held, observed B", report["error"])
            return report["counterexample"]

        try:
            path.write_text(source.replace(guard, "var toolsHeld = false;"), encoding="utf-8")
            self.build("src/maf/AutoOrg.Server")
            replay = violation("--model", "ordered-tool-delivery")
            violation("--replay", replay)
        finally:
            path.write_text(source, encoding="utf-8")

    def test_no_hop_limit(self):
        failures = self.mutate("core/AutoOrg.Runtime/InternalDeliveryController.cs",
                               "nextHopCount <= Binding.MaxHops", "nextHopCount <= int.MaxValue",
                               {"O6.1", "O6.2"})
        self.assertIn("timed out", failures["O6.2"])
        self.assertIn("agent-hops", failures["O6.2"])

    def test_blocked_agent_router(self):
        failures = self.mutate("maf/AutoOrg.Runtime.Maf/Delivery/EnvelopeRouter.cs",
                               "if (!flow.IsHopLimitExceeded(hop)) return hop;",
                               "while (true) System.Threading.Thread.Sleep(1000);", {"O6.2"})
        self.assertIn("timed out", failures["O6.2"])

    def test_ignore_retry_window(self):
        failures = self.mutate("core/AutoOrg.Runtime/OutboxRetryPolicy.cs",
                               "return next < (firstFailedAt ?? now) + Window ? next : null;",
                               "return next;", {"O9.2"})
        self.assertIn('"pending":1', failures["O9.2"])

    def test_ignore_concurrent_commit(self):
        failures = self.mutate("core/AutoOrg.Core/OrgStepKernel.cs",
                               "if (freshCommitted.ProcessedEnvelopeIds.Contains(_env.EnvelopeId))",
                               "if (false)", {"O10.1"})
        self.assertIn('"resumed":"Committed"', failures["O10.1"])

    def test_overtake_waiting_tool(self):
        failures = self.mutate(GRAIN, "toolsHeld |= item.TurnCallsTool;", "", {"O9.3"})
        self.assertIn('"waiting":["first:1"]', failures["O9.3"])

    def test_skip_requeue_confirmation(self):
        failures = self.mutate(GRAIN, "if (!confirmed && turn.Any(_settings.NeedsConfirmation))",
                               "if (false)", {"O9.4"})
        self.assertIn('"refused":"Done"', failures["O9.4"])

    def test_no_outbox_wakeup(self):
        failures = self.mutate(GRAIN, "if (_outboxReminderRegistered) return;", "return;", {"O1.5"})
        self.assertIn('"registered":false', failures["O1.5"])

    def test_unbounded_unknown_failures(self):
        failures = self.mutate(GRAIN, "if (kind == DeliveryFailureKind.Limited) failed.LimitedAttempts++;",
                               "", {"O9.5"})
        self.assertIn('"calls":9,"pending":1', failures["O9.5"])


if __name__ == "__main__":
    unittest.main()
