import contextlib
import io
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import zipfile

import package_server_plugin as pack


class PluginPackagingTests(unittest.TestCase):
    def package(self, output, assembly):
        def publish(command, check):
            root = Path(command[-1])
            native = root / "runtimes/linux-x64/native/lib.so"
            native.parent.mkdir(parents=True)
            native.write_bytes(b"native")
            (root / f"{assembly}.dll").touch()
            (root / f"{assembly}.deps.json").touch()

        args = ["pack", "Provider.csproj", "--id", "sample", "--version", "1.2.3", "--output", output]
        with patch("sys.argv", args), patch.object(pack.subprocess, "run", publish):
            pack.main()

    def test_unsupported_publish_names_do_not_produce_assets(self):
        with tempfile.TemporaryDirectory() as output, contextlib.redirect_stderr(io.StringIO()):
            for assembly in ["My Provider", "My#Provider"]:
                with self.subTest(assembly=assembly), self.assertRaises(SystemExit):
                    self.package(output, assembly)
            self.assertEqual([], list(Path(output).iterdir()))

    def test_preserves_native_asset_paths(self):
        with tempfile.TemporaryDirectory() as output, contextlib.redirect_stdout(io.StringIO()):
            self.package(output, "My.Provider")
            with zipfile.ZipFile(Path(output) / "aorg-plugin-sample-1.2.3.zip") as archive:
                self.assertEqual(b"native", archive.read("runtimes/linux-x64/native/lib.so"))
                self.assertIn("My.Provider.deps.json", archive.namelist())


if __name__ == "__main__":
    unittest.main()
