"""Exercise preflight and failure handling with the same CLI as persistence CI."""
import os
from pathlib import Path
import subprocess
import tempfile
import unittest


class InteropCommandTests(unittest.TestCase):
    def invoke(self, *targets, python_path=None):
        env = dict(os.environ, AUTOORG_PERSISTENCE_POSTGRES="Password=sentinel-secret",
                   AUTOORG_PERSISTENCE_POSTGRES_DSN="bad_dsn=sentinel-secret")
        if python_path:
            env["PYTHONPATH"] = str(python_path)
        with tempfile.TemporaryDirectory() as directory:
            result = subprocess.run(["dotnet", "run", "--no-build", "--project", "src/core/AutoOrg.Cli", "--",
                                     "certify", "--interop", *targets, "--store", "postgres", "--report-dir", directory],
                                    capture_output=True, text=True, env=env, timeout=90)
            self.assertNotIn("sentinel-secret", result.stdout + result.stderr)
            manifest, = Path(directory).glob("run-*/manifest.json")
            self.assertNotIn("sentinel-secret", manifest.read_text())
            self.assertIn('"certified": false', manifest.read_text())
            return result

    def test_requires_two_distinct_peers(self):
        for targets in (["--builtin", "dotnet"], ["--builtin", "dotnet"] * 2):
            self.assertEqual(self.invoke(*targets).returncode, 2)

    def test_unsupported_peer_rejected_before_connecting(self):
        result = self.invoke("--adapter", "python --version", "--builtin", "dotnet")
        self.assertEqual(result.returncode, 1)
        self.assertIn("Unsupported left peer", result.stdout)

    def test_database_failure_does_not_disclose_connection_settings(self):
        result = self.invoke("--adapter", "python -m autoorg.tck_adapter", "--builtin", "dotnet")
        self.assertEqual(result.returncode, 1)
        self.assertIn("INCOMPLETE ProgrammingError", result.stdout)

    def test_empty_successful_supervisor_is_incomplete(self):
        with tempfile.TemporaryDirectory() as tmp:
            package = Path(tmp) / "autoorg_core"
            package.mkdir()
            (package / "__init__.py").touch()
            (package / "tck_interop.py").touch()
            result = self.invoke("--builtin", "dotnet", "--adapter", "unused", python_path=tmp)
            self.assertEqual(result.returncode, 1)
            self.assertIn("Incomplete", result.stderr)
