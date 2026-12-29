#!/usr/bin/env python3
"""Tests for the desktop-agent packages and the launchers inside them."""
from __future__ import annotations

import contextlib
import copy
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import io
import json
import os
from pathlib import Path
import random
import re
import shutil
import signal
import subprocess
import sys
import tarfile
import tempfile
import threading
import time
import unittest
from unittest import mock
from urllib.parse import unquote
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parent))

from build_agent_packages import (
    LAUNCHER_PROJECT,
    ROOT,
    SOURCE,
    PackageBuilder,
    archive,
    build_windows_launcher,
    load_manifest,
    main,
    server_tools,
    source_version,
    stale_marketplaces,
    stale_packages,
    tool_differences,
    vscode_install_links,
    write_tree,
)


VERSION = "999.1.0"
MANIFEST = load_manifest()
CHECKSUMS = {asset: hashlib.sha256(asset.encode()).hexdigest() for asset in MANIFEST["server"]["assets"]}
WINDOWS = os.name == "nt"


def builder(manifest: dict = MANIFEST, version: str = VERSION, checksums: dict | None = CHECKSUMS) -> PackageBuilder:
    return PackageBuilder(manifest, version, checksums, b"windows launcher")


def schema_errors(value: object, schema: dict, root: dict, where: str = "$") -> list[str]:
    """Validate the JSON Schema keywords the vendored schemas use; fail on any other keyword."""
    types = {"object": dict, "array": list, "string": str, "boolean": bool, "number": (int, float)}
    ignored = {"$schema", "$id", "$defs", "title", "description", "format"}
    errors: list[str] = []
    for keyword, rule in schema.items():
        if keyword in ignored:
            continue
        if keyword == "$ref":
            target = root
            for part in rule.removeprefix("#/").split("/"):
                target = target[part]
            errors += schema_errors(value, target, root, where)
        elif keyword == "type":
            if not isinstance(value, types[rule]):
                return [f"{where}: not a {rule}"]
        elif keyword == "const":
            errors += [] if value == rule else [f"{where}: not {rule}"]
        elif keyword == "enum":
            errors += [] if value in rule else [f"{where}: not one of {rule}"]
        elif keyword == "pattern":
            errors += [] if re.search(rule, value) else [f"{where}: does not match {rule}"]
        elif keyword in ("minLength", "maxLength"):
            ok = len(value) >= rule if keyword == "minLength" else len(value) <= rule
            errors += [] if ok else [f"{where}: {keyword} {rule}"]
        elif keyword == "required":
            errors += [f"{where}: missing {name}" for name in rule if name not in value]
        elif keyword == "properties":
            for name in rule.keys() & value.keys():
                errors += schema_errors(value[name], rule[name], root, f"{where}.{name}")
        elif keyword == "additionalProperties":
            for name in value.keys() - schema.get("properties", {}).keys():
                errors += ([f"{where}: unexpected {name}"] if rule is False
                           else schema_errors(value[name], rule or {}, root, f"{where}.{name}"))
        elif keyword == "propertyNames":
            for name in value:
                errors += schema_errors(name, rule, root, f"{where} key {name}")
        elif keyword == "items":
            for index, item in enumerate(value):
                errors += schema_errors(item, rule, root, f"{where}[{index}]")
        elif keyword in ("oneOf", "anyOf"):
            matches = sum(not schema_errors(value, option, root, where) for option in rule)
            if matches == 0 or (keyword == "oneOf" and matches > 1):
                errors.append(f"{where}: matches {matches} of {keyword}")
        elif keyword == "not":
            errors += [] if schema_errors(value, rule, root, where) else [f"{where}: matches a forbidden schema"]
        else:
            raise NotImplementedError(f"schema keyword {keyword}")
    return errors


class PackageTests(unittest.TestCase):
    def setUp(self):
        self.packages = builder().packages()

    def read_json(self, package: str, path: str) -> dict:
        return json.loads(self.packages[package][path][0])

    def assert_valid(self, value: dict, schema_file: str) -> None:
        schema = json.loads((ROOT / SOURCE / "schemas" / schema_file).read_text(encoding="utf-8"))
        self.assertEqual([], schema_errors(value, schema, schema))

    def test_manifests_match_the_official_schemas(self):
        self.assert_valid(self.read_json("aorg-claude-desktop.mcpb", "manifest.json"), "mcpb-manifest-v0.3.schema.json")
        self.assert_valid(self.read_json("aorg-agent-plugin.zip", "plugin.json"),
                          "agent-plugins-1.0.0-plugin.schema.json")
        self.assert_valid(self.read_json("aorg-agent-plugin.zip", "mcp.json"), "agent-plugins-1.0.0-mcp.schema.json")

    def test_schema_validation_catches_mistakes(self):
        mcp = self.read_json("aorg-agent-plugin.zip", "mcp.json")
        mcp["mcpServers"]["aorg"]["env"] = {"PLUGIN_ROOT": "x"}
        with self.assertRaises(AssertionError):
            self.assert_valid(mcp, "agent-plugins-1.0.0-mcp.schema.json")

    def test_every_configured_command_is_packaged_and_executable(self):
        desktop = self.read_json("aorg-claude-desktop.mcpb", "manifest.json")["server"]
        config = desktop["mcp_config"]
        self.assertEqual("/bin/sh", config["command"])
        commands = {
            "aorg-claude-desktop.mcpb": [desktop["entry_point"], config["args"][0],
                                         config["platform_overrides"]["win32"]["command"]],
            "aorg-claude-plugin.zip": [
                self.read_json("aorg-claude-plugin.zip", ".mcp.json")["mcpServers"]["aorg"]["command"]],
            "aorg-agent-plugin.zip": [
                self.read_json("aorg-agent-plugin.zip", name)["mcpServers"]["aorg"]["command"]
                for name in ("mcp.json", "mcp_config.json")],
        }
        for package, paths in commands.items():
            for path in paths:
                relative = re.sub(r"^(\$\{\w+\}|\.)/", "", path)
                self.assertTrue(self.packages[package][relative][1], f"{package}: {path}")

    def test_layout_is_accepted_by_every_claude_surface(self):
        for name, files in self.packages.items():
            self.assertFalse([path for path in files if path.startswith("bin/")], name)
            self.assertLess(len(files), 5000)
            self.assertGreater(len(files["README.md"][0].split()), 40)
            self.assertNotIn(b"$", files["README.md"][0])

    def test_plugins_carry_every_skill(self):
        for package in ("aorg-claude-plugin.zip", "aorg-agent-plugin.zip"):
            for skill in MANIFEST["skills"]:
                name = Path(skill).name
                text = self.packages[package][f"skills/{name}/SKILL.md"][0].decode("utf-8")
                self.assertRegex(text, rf"(?m)^name: {name}$")

    def test_pin_embeds_the_release_and_its_digests(self):
        for name, files in self.packages.items():
            pin = files["launcher/server.pin"][0].decode().splitlines()
            self.assertIn(f"version={VERSION}", pin, name)
            self.assertIn(f"base_url=https://github.com/danielgerlag/auto-org/releases/download/v{VERSION}", pin)
            for asset, digest in CHECKSUMS.items():
                self.assertIn(f"{asset}={digest}", pin)

    def test_a_missing_digest_or_bad_version_stops_the_build(self):
        with self.assertRaisesRegex(ValueError, "aorg-server-win-x64.zip"):
            builder(checksums={k: v for k, v in CHECKSUMS.items() if not k.endswith(".zip")})
        with self.assertRaisesRegex(ValueError, "semantic version"):
            builder(version="latest")

    def test_archives_are_deterministic_and_keep_permissions(self):
        for name, files in builder().packages().items():
            data = archive(files)
            self.assertEqual(data, archive(dict(reversed(list(self.packages[name].items())))), name)
            with zipfile.ZipFile(io.BytesIO(data)) as package:
                self.assertIsNone(package.testzip())
                mode = package.getinfo("launcher/aorg-mcp").external_attr >> 16
                self.assertEqual(0o100755, mode)

    def test_vscode_links_describe_an_installed_server(self):
        links = vscode_install_links(MANIFEST).splitlines()
        self.assertEqual(["vscode", "vscode-insiders"], [link.split(":")[0] for link in links])
        config = json.loads(unquote(links[0].split("?", 1)[1]))
        self.assertEqual({"name": "aorg", "command": "aorg-server", "args": ["mcp"]}, config)


class DriftTests(unittest.TestCase):
    def test_committed_marketplaces_are_current(self):
        self.assertEqual([], stale_marketplaces(MANIFEST, ROOT))

    def test_a_changed_manifest_names_the_stale_marketplace(self):
        changed = copy.deepcopy(MANIFEST)
        changed["displayName"] = "Renamed"
        self.assertEqual(["OpenAI marketplace (.agents/plugins/marketplace.json)"], stale_marketplaces(changed, ROOT))

    def test_a_changed_tool_or_version_names_the_stale_packages(self):
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp)
            for name, files in builder().packages().items():
                (out / name).write_bytes(archive(files))
            self.assertEqual([], stale_packages(builder(), out))

            changed = copy.deepcopy(MANIFEST)
            changed["tools"][0]["description"] = "Something else"
            self.assertEqual([str(out / "aorg-claude-desktop.mcpb")], stale_packages(builder(changed), out))
            self.assertEqual(3, len(stale_packages(builder(version="999.2.0"), out)))

    def test_tools_are_compared_with_a_running_server(self):
        fake = """
import json, sys
tools = [{"name": "verify_org"}, {"name": "brand_new"},
         {"name": "mission_read", "_meta": {"ui": {"visibility": ["app"]}}}]
for line in sys.stdin:
    message = json.loads(line)
    if message["method"] == "initialize":
        result = {}
    elif message["method"] == "tools/list":
        page = int(message["params"].get("cursor", 0))
        result = {"tools": [tools[page]]} | ({"nextCursor": str(page + 1)} if page < 2 else {})
    else:
        continue
    print(json.dumps({"jsonrpc": "2.0", "id": message["id"], "result": result}), flush=True)
"""
        names = server_tools([sys.executable, "-c", fake])
        self.assertEqual({"verify_org", "brand_new"}, names)
        differences = tool_differences(MANIFEST, names)
        self.assertIn(f"tool brand_new is not in {SOURCE}/manifest.json", differences)
        self.assertIn("tool create_org is no longer served", differences)
        self.assertNotIn("tool verify_org is no longer served", differences)

    def test_check_command_reports_stale_packages(self):
        with tempfile.TemporaryDirectory() as tmp:
            launcher = Path(tmp) / "aorg-mcp.exe"
            launcher.write_bytes(b"windows launcher")
            arguments = ["--check", "--out-dir", tmp, "--windows-launcher", str(launcher)]
            errors = io.StringIO()
            with contextlib.redirect_stderr(errors):
                self.assertEqual(1, main(arguments))
            self.assertIn("aorg-claude-plugin.zip is stale", errors.getvalue())
            for name, files in builder(version=source_version(MANIFEST), checksums=None).packages().items():
                (Path(tmp) / name).write_bytes(archive(files))
            self.assertEqual(0, main(arguments))


class ReleaseServer(ThreadingHTTPServer):
    """Serves release assets with range support, and can cut transfers short or stall them."""

    daemon_threads = True

    def __init__(self, folder: Path):
        super().__init__(("127.0.0.1", 0), ReleaseHandler)
        self.folder = folder
        self.ranges: list[str | None] = []  # the Range header of each request
        self.cut_after: int | None = None
        self.stall: threading.Event | None = None
        self.supports_ranges = True
        self.stalled = threading.Event()
        threading.Thread(target=self.serve_forever, daemon=True).start()

    @property
    def url(self) -> str:
        return f"http://127.0.0.1:{self.server_port}"

    def handle_error(self, request, client_address):
        pass


class ReleaseHandler(BaseHTTPRequestHandler):
    server: ReleaseServer

    def log_message(self, *args):
        pass

    def do_GET(self):
        requested = self.headers.get("Range")
        self.server.ranges.append(requested)
        path = self.server.folder / Path(self.path).name
        if not path.is_file():
            self.send_error(404)
            return
        body = path.read_bytes()
        start = 0
        if requested and self.server.supports_ranges:
            start = int(re.fullmatch(r"bytes=(\d+)-", requested).group(1))
            if start >= len(body):
                self.send_error(416)
                return
            self.send_response(206)
            self.send_header("Content-Range", f"bytes {start}-{len(body) - 1}/{len(body)}")
        else:
            self.send_response(200)
        body = body[start:]
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        if self.server.cut_after is not None:
            body = body[:self.server.cut_after]
        elif self.server.stall:
            self.wfile.write(body[:len(body) // 2])
            self.wfile.flush()
            self.server.stalled.set()
            self.server.stall.wait(30)
            body = body[len(body) // 2:]
        self.wfile.write(body)
        self.close_connection = True


class LauncherScenarios:
    """Behaviour both launchers must share. The fake server echoes stdin and exits with 7."""

    executable: str
    asset: str

    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name) / "folder with spaces"
        self.release = self.root / "release"
        self.installed = self.root / "installed"
        for folder in (self.release, self.installed, self.root / "home"):
            folder.mkdir(parents=True)
        self.http = ReleaseServer(self.release)
        self.addCleanup(self.http.server_close)
        self.addCleanup(self.http.shutdown)
        self.publish()

    def publish(self, extra: dict[str, bytes] | None = None, pinned: bool = True) -> None:
        """Put a server archive in the fake release and install a package pinned to it."""
        server = self.fake_server(VERSION, "downloaded")
        members = (extra or {}) | {self.executable: server}
        path = self.release / self.asset
        if path.suffix == ".zip":
            with zipfile.ZipFile(path, "w") as output:
                for name, contents in members.items():
                    entry = zipfile.ZipInfo(name)
                    entry.create_system = 3
                    entry.external_attr = 0o100755 << 16
                    output.writestr(entry, contents)
        else:
            with tarfile.open(path, "w:gz") as output:
                for name, contents in members.items():
                    entry = tarfile.TarInfo(name)
                    entry.size, entry.mode = len(contents), 0o755
                    output.addfile(entry, io.BytesIO(contents))
        self.digest = hashlib.sha256(path.read_bytes()).hexdigest()
        checksums = CHECKSUMS | {self.asset: self.digest} if pinned else None
        self.package = self.root / "package"
        shutil.rmtree(self.package, ignore_errors=True)
        write_tree(builder(checksums=checksums).packages()["aorg-agent-plugin.zip"], self.package)

    def fake_server(self, version: str, label: str) -> bytes:
        # Padding that does not compress, so a cut transfer always leaves a partial file.
        padding = random.Random(1).randbytes(100_000).hex()
        return f"""#!/bin/sh
case "$1" in
  --version) echo "aorg-server {version}"; exit 0 ;;
  mcp) ;;
  *) exit 9 ;;
esac
echo "{label} server started" >&2
cat
exit 7
# {padding}
""".encode()

    def install(self, version: str) -> None:
        path = self.installed / self.executable
        path.write_bytes(self.fake_server(version, "installed"))
        path.chmod(0o755)

    def environment(self) -> dict[str, str]:
        home = str(self.root / "home")
        environment = {key: value for key, value in os.environ.items() if key != "XDG_DATA_HOME"}
        return environment | {
            "HOME": home, "USERPROFILE": home, "LOCALAPPDATA": home, "ProgramData": home,
            "PATH": os.pathsep.join([str(self.installed), *self.system_path()]),
            "AORG_DOWNLOAD_BASE_URL": self.http.url,
        }

    def system_path(self) -> list[str]:
        return ["/usr/bin", "/bin"]

    def start(self) -> subprocess.Popen:
        return subprocess.Popen(self.command(), env=self.environment(), stdin=subprocess.PIPE,
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE)

    def finish(self, process: subprocess.Popen, message: bytes = b'{"jsonrpc":"2.0"}\n') -> tuple[int, bytes, str]:
        stdout, stderr = process.communicate(message, timeout=60)
        return process.returncode, stdout, stderr.decode(errors="replace")

    def assert_serves(self, result: tuple[int, bytes, str], label: str = "downloaded") -> None:
        code, stdout, stderr = result
        self.assertEqual((7, b'{"jsonrpc":"2.0"}\n'), (code, stdout), stderr)
        self.assertIn(f"{label} server started", stderr)

    def home_files(self) -> list[str]:
        return [path.name for path in (self.root / "home").rglob("*") if path.is_file()]

    def test_first_start_downloads_and_later_starts_do_not(self):
        self.assert_serves(self.finish(self.start()))
        self.assert_serves(self.finish(self.start()))
        self.assertEqual([None], self.http.ranges)
        self.assertFalse([name for name in self.home_files() if name.endswith((".part", ".tmp"))])

    def test_an_altered_download_is_refused_and_deleted_then_a_good_one_works(self):
        path = self.release / self.asset
        original = path.read_bytes()
        path.write_bytes(original[:-1] + bytes([original[-1] ^ 1]))
        code, stdout, stderr = self.finish(self.start())
        self.assertEqual((1, b""), (code, stdout))
        self.assertIn("refusing to run", stderr)
        self.assertIn(self.digest, stderr)
        self.assertIn(hashlib.sha256(path.read_bytes()).hexdigest(), stderr)
        self.assertNotIn("server started", stderr)
        self.assertFalse([name for name in self.home_files() if name.endswith((".part", self.executable))])

        path.write_bytes(original)
        self.assert_serves(self.finish(self.start()))

    def test_an_interrupted_download_is_resumed_by_the_next_start(self):
        self.http.cut_after = 20_000
        code, stdout, stderr = self.finish(self.start())
        self.assertEqual((1, b""), (code, stdout))
        self.assertIn("could not download", stderr)
        self.assertEqual([None, "bytes=20000-", "bytes=40000-"], self.http.ranges)

        self.http.cut_after = None
        self.assert_serves(self.finish(self.start()))
        self.assertEqual("bytes=60000-", self.http.ranges[-1])

    def test_a_host_without_ranges_restarts_the_download(self):
        self.http.cut_after = 20_000
        self.finish(self.start())
        self.http.cut_after, self.http.supports_ranges = None, False
        self.assert_serves(self.finish(self.start()))

    def test_a_killed_launcher_does_not_block_the_next_one(self):
        self.http.stall = release = threading.Event()
        self.addCleanup(release.set)
        killed = self.start()
        self.assertTrue(self.http.stalled.wait(30))
        killed.kill()
        killed.communicate(timeout=10)
        self.http.stall = None
        following = self.start()
        release.set()
        self.assert_serves(self.finish(following))

    def test_concurrent_starts_share_one_download(self):
        self.assert_shared_download()

    def assert_shared_download(self):
        self.http.stall = release = threading.Event()
        self.addCleanup(release.set)
        processes = [self.start() for _ in range(5)]
        self.assertTrue(self.http.stalled.wait(30))
        time.sleep(1)
        release.set()
        for process in processes:
            self.assert_serves(self.finish(process))
        self.assertEqual(1, len(self.http.ranges))

    def test_only_a_compatible_installed_server_is_used(self):
        self.finish(self.start())
        for version, compatible in {
            VERSION: True, "999.1.1-preview.1": True, "999.10.0+build.5": True,
            "999.1.0-preview.3": False, "999.0.9": False, "1000.0.0": False, "unknown": False,
        }.items():
            with self.subTest(version):
                self.install(version)
                self.assert_serves(self.finish(self.start()), "installed" if compatible else "downloaded")

    def test_prerelease_and_zero_major_versions_follow_semver(self):
        pin = self.package / "launcher/server.pin"
        pinned = pin.read_text()
        for wanted, installed, compatible in (
            ("0.1.0-preview.9", "0.1.0-preview.10", True),
            ("0.1.0-preview.10", "0.1.0-preview.9", False),
            ("0.1.0-preview.9", "0.1.0", True),
            ("0.1.0-preview.9", "0.1.0-preview.9.1", True),
            ("0.1.0-preview.9", "0.1.0-alpha.20", False),
            ("0.1.0-1", "0.1.0-alpha", True),
            ("0.1.0-preview.9", "0.2.0", False),
            ("1.2.0", "1.10.0", True),
        ):
            with self.subTest(wanted=wanted, installed=installed):
                pin.write_text(pinned.replace(f"version={VERSION}", f"version={wanted}"))
                self.install(installed)
                self.assert_serves(self.finish(self.start()), "installed" if compatible else "downloaded")

    def test_archive_paths_cannot_escape(self):
        self.publish({"../../escaped": b"x", "../../../../escaped": b"x", "other": b"x"})
        self.assert_serves(self.finish(self.start()))
        names = [path.name for path in self.root.rglob("*")]
        self.assertNotIn("escaped", names)
        self.assertNotIn("other", names)

    def test_a_package_without_digests_never_downloads(self):
        self.publish(pinned=False)
        code, stdout, stderr = self.finish(self.start())
        self.assertEqual((1, b""), (code, stdout))
        self.assertIn(f"Install aorg-server {VERSION} or newer", stderr)
        self.assertEqual([], self.http.ranges)


@unittest.skipIf(WINDOWS, "the POSIX launcher does not run on Windows")
class PosixLauncherTests(LauncherScenarios, unittest.TestCase):
    executable = "aorg-server"

    @property
    def asset(self) -> str:
        machine = "arm64" if os.uname().machine in ("arm64", "aarch64") else "x64"
        return f"aorg-server-{'osx' if sys.platform == 'darwin' else 'linux'}-{machine}.tar.gz"

    def command(self) -> list[str]:
        return [str(self.package / "launcher/aorg-mcp")]

    def test_concurrent_starts_share_one_download_even_if_mkdir_reports_multiple_winners(self):
        # Ubuntu 26.04's mkdir can report success to several creators of the same directory.
        mkdir = self.installed / "mkdir"
        mkdir.write_text('#!/bin/sh\nexec /bin/mkdir -p "$@"\n')
        mkdir.chmod(0o755)
        self.assert_shared_download()

    def test_signals_reach_the_server(self):
        process = self.start()
        process.stdin.write(b"ready\n")
        process.stdin.flush()
        self.assertEqual(b"ready\n", process.stdout.readline())
        process.send_signal(signal.SIGTERM)
        self.finish(process, b"")
        self.assertEqual(-signal.SIGTERM, process.returncode)

    def test_an_abandoned_download_does_not_hold_the_client_pipes(self):
        self.http.stall = release = threading.Event()
        self.addCleanup(release.set)
        process = self.start()
        self.assertTrue(self.http.stalled.wait(30))
        process.kill()
        # communicate() returns only once every process holding stdout and stderr has let go.
        process.communicate(timeout=10)

    def test_an_intel_mac_is_told_what_to_do_and_an_intel_app_gets_the_arm_server(self):
        for name, body in {"uname": 'case "$1" in -s) echo Darwin ;; -m) echo x86_64 ;; esac',
                           "sysctl": 'echo "$FAKE_ARM64"'}.items():
            (self.installed / name).write_text(f"#!/bin/sh\n{body}\n")
            (self.installed / name).chmod(0o755)
        with mock.patch.object(type(self), "asset", "aorg-server-osx-arm64.tar.gz"):
            self.publish()
            with mock.patch.dict(os.environ, FAKE_ARM64="0"):
                code, stdout, stderr = self.finish(self.start())
            self.assertEqual((1, b"", []), (code, stdout, self.http.ranges))
            self.assertIn("no aorg-server build for Intel Macs", stderr)
            with mock.patch.dict(os.environ, FAKE_ARM64="1"):
                self.assert_serves(self.finish(self.start()))


@unittest.skipUnless(shutil.which("dotnet"), "the .NET SDK is not installed")
class WindowsLauncherTests(LauncherScenarios, unittest.TestCase):
    """Runs the shipped net472 exe on Windows, and the same source on .NET 10 elsewhere."""

    executable = "aorg-server.exe"
    asset = "aorg-server-win-x64.zip"

    @classmethod
    def setUpClass(cls):
        cls.build = ROOT / LAUNCHER_PROJECT.parent / "bin/Release/net10.0"
        if WINDOWS:
            cls.build = build_windows_launcher().parent
        else:
            subprocess.run(["dotnet", "build", str(ROOT / LAUNCHER_PROJECT), "-c", "Release", "-f", "net10.0",
                            "--nologo", "-v", "quiet"], check=True, stdout=subprocess.DEVNULL)

    def publish(self, extra: dict[str, bytes] | None = None, pinned: bool = True) -> None:
        super().publish(extra, pinned)
        for path in self.build.iterdir():
            if path.is_file():
                shutil.copy2(path, self.package / "launcher")

    def command(self) -> list[str]:
        launcher = self.package / "launcher"
        return [str(launcher / "aorg-mcp.exe")] if WINDOWS else [
            shutil.which("dotnet"), str(launcher / "aorg-mcp.dll")]

    def system_path(self) -> list[str]:
        return [os.path.join(os.environ["SystemRoot"], "System32")] if WINDOWS else super().system_path()

    def fake_server(self, version: str, label: str) -> bytes:
        if not WINDOWS:
            return super().fake_server(version, label)
        source = """
using System;
static class Fake {
  static int Main(string[] args) {
    if (args.Length == 1 && args[0] == "--version") { Console.WriteLine("aorg-server VERSION"); return 0; }
    if (args.Length != 1 || args[0] != "mcp") return 9;
    Console.Error.WriteLine("LABEL server started");
    using (var output = Console.OpenStandardOutput()) Console.OpenStandardInput().CopyTo(output);
    return 7;
  }
}""".replace("VERSION", version).replace("LABEL", label)
        target = self.root / f"fake-{version}-{label}.exe"
        if not target.exists():
            subprocess.run(
                ["powershell.exe", "-NoProfile", "-Command",
                 "Add-Type -TypeDefinition ([Console]::In.ReadToEnd()) -OutputType ConsoleApplication "
                 f"-OutputAssembly '{target}'"],
                input=source, text=True, check=True)
        # Bytes after the image are ignored by the loader.
        return target.read_bytes() + random.Random(1).randbytes(100_000)


if __name__ == "__main__":
    unittest.main()
