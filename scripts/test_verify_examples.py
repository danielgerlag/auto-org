import contextlib
import io
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

from verify_examples import Result, Verifier, documentation_blocks, main


class VerificationTests(unittest.TestCase):
    def test_cli_build_is_reused_with_the_selected_configuration(self):
        for configuration, skip_build in (("Debug", False), ("Release", False), ("Release", True)):
            args = ["verify_examples.py", "--group", "python", "--configuration", configuration]
            if skip_build:
                args.append("--skip-cli-build")
            with self.subTest(configuration=configuration, skip_build=skip_build), \
                    patch.object(sys, "argv", args), \
                    patch("verify_examples.documentation_blocks", return_value=[]), \
                    patch.object(Verifier, "offline_apps"), \
                    patch.object(Verifier, "run", autospec=True, return_value=True) as run, \
                    contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(0, main())
                builds = [call.args[2] for call in run.call_args_list if call.args[1] == "build-cli"]
                self.assertEqual(0 if skip_build else 1, len(builds))
                commands = builds + [
                    call.args[2] for call in run.call_args_list if call.args[1] == "tck-python"
                ]
                for command in commands:
                    self.assertEqual(configuration, command[command.index("--configuration") + 1])
                self.assertIn("--no-build", commands[-1])

    def test_reusing_a_missing_cli_fails_without_rebuilding(self):
        def run(verifier, name, command, **kwargs):
            if name == "tck-python":
                verifier.results.append(Result(name, "failed", command, "CLI output is missing"))
                return False
            return True

        with patch.object(sys, "argv", [
                "verify_examples.py", "--group", "python", "--skip-cli-build",
        ]), patch("verify_examples.documentation_blocks", return_value=[]), \
                patch.object(Verifier, "offline_apps"), \
                patch.object(Verifier, "run", autospec=True, side_effect=run) as commands, \
                contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(1, main())
            self.assertNotIn("build-cli", [call.args[1] for call in commands.call_args_list])

    def test_dotnet_examples_build_and_run_the_same_configuration(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            project = root / "examples/Sample/maf/Sample.csproj"
            project.parent.mkdir(parents=True)
            project.touch()
            with patch("verify_examples.ROOT", root), \
                    patch.object(Verifier, "run", autospec=True, return_value=True) as run:
                verifier = Verifier(root, sys.executable, 10, "Release")
                verifier.build_apps()
                build = run.call_args.args[2]
                app = verifier.app_command("Sample", "dotnet")
                for command in (build, app, verifier.cli):
                    self.assertEqual("Release", command[command.index("--configuration") + 1])
                self.assertIn("--no-build", app)

    def test_expected_failure_requires_the_diagnostic(self):
        with tempfile.TemporaryDirectory() as directory, contextlib.redirect_stdout(io.StringIO()):
            verifier = Verifier(Path(directory), sys.executable, 10)
            command = [sys.executable, "-c", "print('expected diagnostic'); raise SystemExit(1)"]
            self.assertTrue(verifier.run("negative example", command, code=1, expected=("expected diagnostic",)))
            self.assertFalse(verifier.run("wrong failure", command, code=1, expected=("different diagnostic",)))

    def test_enterprise_specs_are_verified_through_the_composed_roots(self):
        roots = ["examples/EnterpriseOrderFlow/order-flow.aorg", "examples/EnterpriseOrderFlow/order-flow-v2.aorg"]
        module = "examples/EnterpriseOrderFlow/domains/intake.aorg"
        listing = subprocess.CompletedProcess([], 0, stdout="\n".join([module, *roots]))
        with tempfile.TemporaryDirectory() as directory, \
                patch("verify_examples.subprocess.run", return_value=listing), \
                patch.object(Verifier, "run", return_value=False) as run:
            Verifier(Path(directory), sys.executable, 10).verify_specs()
            self.assertEqual([f"verify:{root}" for root in roots], [call.args[0] for call in run.call_args_list])

    def test_pages_and_dashboard_select_the_same_specs(self):
        workflows = Path(__file__).resolve().parents[1] / ".github/workflows"

        def expected_failures(name):
            text = (workflows / name).read_text()
            _, used, step = text.partition("uses: ./actions/verify-dashboard\n")
            self.assertTrue(used, name)
            # Limit the checks to this action's inputs, ignoring comments and other steps.
            inputs = step.split("\n\n", 1)[0]
            self.assertRegex(inputs, r"(?m)^ +paths: examples$", name)
            self.assertRegex(inputs, r"(?m)^ +exclude: examples/EnterpriseOrderFlow/domains/\*\.aorg$", name)
            self.assertNotRegex(inputs, r"(?m)^ +allow-failures:", name)
            block = re.search(r"(?m)^( +)expected-fail: \|\n((?:\1  .+(?:\n|$))+)", inputs)
            self.assertIsNotNone(block, name)
            return {line.strip() for line in block.group(2).splitlines()}

        self.assertEqual(expected_failures("verify-dashboard.yml"), expected_failures("deploy-docs.yml"))

    def test_missing_executable_and_timeout_are_reported_as_failures(self):
        with tempfile.TemporaryDirectory() as directory, contextlib.redirect_stdout(io.StringIO()):
            verifier = Verifier(Path(directory), sys.executable, 1)
            self.assertFalse(verifier.run("missing", [str(Path(directory) / "missing")]))
            self.assertFalse(verifier.run("timeout", [sys.executable, "-c", "import time; time.sleep(10)"]))
            self.assertIn("Timed out", verifier.results[-1].output)

    def test_inventory_handles_quoted_fences_and_rejects_unclosed_blocks(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            readme = root / "README.md"
            readme.write_text("> ```python\n> assert True\n> ```\n\n```text\noutput\n```\n")
            listing = subprocess.CompletedProcess([], 0, stdout="README.md\n", stderr="")
            with patch("verify_examples.subprocess.run", return_value=listing):
                blocks = documentation_blocks(root)
                self.assertEqual(blocks[0]["code"], "assert True")
                self.assertEqual(blocks[0]["source"], "README.md:1")
                self.assertEqual(blocks[1]["status"], "illustrative-output")
                readme.write_text("```python\nassert True\n")
                with self.assertRaisesRegex(ValueError, "unterminated"):
                    documentation_blocks(root)


if __name__ == "__main__":
    unittest.main()
