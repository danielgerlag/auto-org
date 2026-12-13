import contextlib
import io
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

from verify_examples import Verifier, documentation_blocks


class VerificationTests(unittest.TestCase):
    def test_expected_failure_requires_the_diagnostic(self):
        with tempfile.TemporaryDirectory() as directory, contextlib.redirect_stdout(io.StringIO()):
            verifier = Verifier(Path(directory), sys.executable, 10)
            command = [sys.executable, "-c", "print('expected diagnostic'); raise SystemExit(1)"]
            self.assertTrue(verifier.run("negative example", command, code=1, expected=("expected diagnostic",)))
            self.assertFalse(verifier.run("wrong failure", command, code=1, expected=("different diagnostic",)))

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
