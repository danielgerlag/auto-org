import contextlib
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import zipfile

import package_server_plugin as pack


class PluginPackagingTests(unittest.TestCase):
    def package(self, output, assembly, *extra):
        def publish(command, check):
            root = Path(command[-1])
            native = root / "runtimes/linux-x64/native/lib.so"
            native.parent.mkdir(parents=True)
            native.write_bytes(b"native")
            (root / f"{assembly}.dll").touch()
            (root / f"{assembly}.deps.json").touch()

        args = ["pack", "Provider.csproj", "--id", "sample", "--version", "1.2.3", "--output", output, *extra]
        with patch("sys.argv", args), patch.object(pack.subprocess, "run", publish):
            pack.main()

    def test_unsupported_publish_names_do_not_produce_assets(self):
        with tempfile.TemporaryDirectory() as output, contextlib.redirect_stderr(io.StringIO()):
            for assembly in ["My Provider", "My#Provider"]:
                with self.subTest(assembly=assembly), self.assertRaises(SystemExit):
                    self.package(output, assembly, "--export", "messaging:test")
            self.assertEqual([], list(Path(output).iterdir()))

    def test_memory_exports_and_binding_schema(self):
        with tempfile.TemporaryDirectory() as output, contextlib.redirect_stdout(io.StringIO()):
            schemas = Path(output) / "schemas.json"
            schemas.write_text('{"memory:kv": {"type": "object"}}')
            self.package(output, "Board", "--export", "memory:kv", "--entry-type", "Board.Plugin",
                         "--schemas", str(schemas), "--require", "memory:kv=model:foundry")
            with zipfile.ZipFile(Path(output) / "aorg-plugin-sample-1.2.3.zip") as archive:
                manifest = json.loads(archive.read("plugin.json"))
                self.assertEqual(2, manifest["schemaVersion"])
                self.assertEqual({"memory:kv": ["model:foundry"]}, manifest["requires"])
                self.assertEqual(["memory:kv"], manifest["exports"])
                self.assertEqual("Board.Plugin", manifest["entryType"])
                self.assertEqual({"memory:kv": {"type": "object"}}, manifest["schemas"])

    def test_host_range(self):
        with tempfile.TemporaryDirectory() as output, contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            for lo, hi in [("1.0.0", "1.0.0+meta"), ("1.0.0", "1.0.0-beta"),
                           ("1.0", "2.0.0"), ("1.0.0-01", "2.0.0"), ("v1.0.0", "2.0.0")]:
                with self.subTest(lo=lo, hi=hi), self.assertRaises(SystemExit):
                    self.package(output, "Board", "--export", "messaging:board", "--min-host-version", lo, "--max-host-version", hi)
            self.package(output, "Board", "--export", "messaging:board",
                         "--min-host-version", "1.0.0-preview.9", "--max-host-version", "1.0.0-preview.10")
            with zipfile.ZipFile(Path(output) / "aorg-plugin-sample-1.2.3.zip") as archive:
                manifest = json.loads(archive.read("plugin.json"))
                self.assertEqual("1.0.0-preview.9", manifest["minHostVersion"])
                self.assertEqual("1.0.0-preview.10", manifest["maxHostVersion"])

    def test_rejects_inconsistent_exports(self):
        with tempfile.TemporaryDirectory() as output, contextlib.redirect_stderr(io.StringIO()):
            for args in [(), ("--export", "memory:kv"), ("--entry-type", "Board"),
                         ("--export", "messaging:a", "--export", "messaging:a"),
                         ("--export", "messaging:a", "--require", "messaging:b=model:test"),
                         ("--export", "messaging:a", "--require", "messaging:a=messaging:a"),
                         ("--export", "messaging:a", "--require", "messaging:a=model:test",
                          "--require", "messaging:a=model:TEST")]:
                with self.assertRaises(SystemExit):
                    self.package(output, "Board", *args)

    def test_preserves_native_asset_paths(self):
        with tempfile.TemporaryDirectory() as output, contextlib.redirect_stdout(io.StringIO()):
            self.package(output, "My.Provider", "--export", "messaging:test")
            with zipfile.ZipFile(Path(output) / "aorg-plugin-sample-1.2.3.zip") as archive:
                self.assertEqual(b"native", archive.read("runtimes/linux-x64/native/lib.so"))
                self.assertIn("My.Provider.deps.json", archive.namelist())


if __name__ == "__main__":
    unittest.main()
