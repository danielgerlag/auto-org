#!/usr/bin/env python3
"""Build the desktop-agent packages described by packaging/agents/manifest.json."""
from __future__ import annotations

import argparse
import io
import json
from pathlib import Path
import re
import shutil
from string import Template
import subprocess
import sys
from urllib.parse import quote
import zipfile

from render_homebrew_formulae import lookup_sha256, normalize_version, parse_sha256sums


ROOT = Path(__file__).resolve().parents[1]
SOURCE = Path("packaging/agents")
LAUNCHER_PROJECT = SOURCE / "launcher/windows/aorg-mcp.csproj"
DEFAULT_OUT_DIR = Path("dist-agents")
SEMVER = re.compile(r"\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?")
# Zip timestamps start in 1980. Entries are stored, because compressed bytes vary between zlib builds.
ZIP_EPOCH = (1980, 1, 1, 0, 0, 0)

AGENT_PLUGINS_SCHEMAS = "https://agent-plugins.org/schemas/1.0.0"
PORTABLE_DIR = "portable"
CLAUDE_DIR = "claude"

# A package is its files: archive path -> (contents, executable).
Files = dict[str, tuple[bytes, bool]]


def to_json(value: object) -> bytes:
    return (json.dumps(value, indent=2, ensure_ascii=False) + "\n").encode("utf-8")


def load_manifest(root: Path = ROOT) -> dict:
    return json.loads((root / SOURCE / "manifest.json").read_text(encoding="utf-8"))


def source_version(manifest: dict, root: Path = ROOT) -> str:
    source = root / manifest["versionSource"]
    match = re.search(r"<Version[^>]*>([^<]+)</Version>", source.read_text(encoding="utf-8"))
    if not match:
        raise ValueError(f"No <Version> in {source}")
    return match.group(1)


def build_windows_launcher(root: Path = ROOT) -> Path:
    project = root / LAUNCHER_PROJECT
    try:
        subprocess.run(
            ["dotnet", "build", str(project), "-c", "Release", "-f", "net472",
             "--nologo", "-v", "quiet", "-clp:NoSummary"],
            check=True, stdout=sys.stderr,
        )
    except (OSError, subprocess.CalledProcessError) as exc:
        raise ValueError(f"Could not build the Windows launcher ({exc}); "
                         "install the .NET SDK or pass --windows-launcher") from exc
    return project.parent / "bin/Release/net472/aorg-mcp.exe"


class PackageBuilder:
    def __init__(self, manifest: dict, version: str, checksums: dict[str, str] | None,
                 windows_launcher: bytes, root: Path = ROOT):
        if not SEMVER.fullmatch(version):
            raise ValueError(f"Not a semantic version: {version}")
        self.manifest = manifest
        self.version = version
        self.windows_launcher = windows_launcher
        self.root = root
        self.download_url = manifest["server"]["downloadUrl"].format(version=version)
        self.digests = {} if checksums is None else {
            asset: lookup_sha256(checksums, asset) for asset in manifest["server"]["assets"]
        }

    def packages(self) -> dict[str, Files]:
        return {
            "aorg-claude-desktop.mcpb": self.claude_desktop(),
            "aorg-claude-plugin.zip": self.claude_plugin(),
            "aorg-agent-plugin.zip": self.agent_plugin(),
        }

    def claude_desktop(self) -> Files:
        manifest, server = self.manifest, self.manifest["server"]
        return self._common_files() | {
            "icon.png": self._icon(),
            "manifest.json": (to_json({
                "manifest_version": "0.3",
                "name": manifest["name"],
                "display_name": manifest["displayName"],
                "version": self.version,
                "description": manifest["description"],
                "long_description": manifest["longDescription"],
                "author": manifest["author"],
                "repository": {"type": "git", "url": manifest["repository"]},
                "homepage": manifest["homepage"],
                "documentation": manifest["documentation"],
                "support": manifest["support"],
                "icon": "icon.png",
                "server": {
                    "type": "binary",
                    "entry_point": "launcher/aorg-mcp",
                    "mcp_config": {
                        # Going through sh works even if the client unpacks without execute permissions.
                        "command": "/bin/sh",
                        "args": ["${__dirname}/launcher/aorg-mcp"],
                        "env": {},
                        "platform_overrides": {
                            "win32": {"command": "${__dirname}/launcher/aorg-mcp.exe", "args": []},
                        },
                    },
                },
                "tools": manifest["tools"],
                "keywords": manifest["keywords"],
                "license": manifest["license"],
                "compatibility": {"platforms": ["darwin", "win32", "linux"]},
            }), False),
        }

    def claude_plugin(self) -> Files:
        manifest = self.manifest
        return self._common_files() | self._skills() | {
            ".claude-plugin/plugin.json": (to_json({
                "name": manifest["name"],
                "displayName": manifest["displayName"],
                **self._shared_metadata(),
            }), False),
            ".claude-plugin/icon.png": self._icon(),
            ".mcp.json": (to_json({
                "mcpServers": {
                    manifest["server"]["name"]: {"command": "${CLAUDE_PLUGIN_ROOT}/launcher/aorg-mcp"},
                },
            }), False),
        }

    def agent_plugin(self) -> Files:
        manifest = self.manifest
        return self._common_files() | self._skills() | {
            "assets/icon.png": self._icon(),
            "plugin.json": (to_json({
                "$schema": f"{AGENT_PLUGINS_SCHEMAS}/plugin.schema.json",
                "name": manifest["name"],
                **self._shared_metadata(),
                "extensions": {
                    "com.openai": {
                        "interface": {
                            "displayName": manifest["displayName"],
                            "shortDescription": manifest["description"],
                            "longDescription": manifest["longDescription"],
                            "developerName": manifest["author"]["name"],
                            "category": manifest["category"],
                            "capabilities": ["Read", "Write"],
                            "websiteURL": manifest["homepage"],
                            "defaultPrompt": manifest["prompts"],
                            "composerIcon": "./assets/icon.png",
                            "logo": "./assets/icon.png",
                        },
                    },
                },
            }), False),
            "mcp.json": (to_json({
                "$schema": f"{AGENT_PLUGINS_SCHEMAS}/mcp.schema.json",
                "mcpServers": {
                    manifest["server"]["name"]: {"type": "stdio", "command": "./launcher/aorg-mcp"},
                },
            }), False),
            # Antigravity reads mcp.json only behind its enable-agent-plugins-spec flag, and this file otherwise.
            "mcp_config.json": (to_json({
                "mcpServers": {
                    manifest["server"]["name"]: {"command": "./launcher/aorg-mcp", "cwd": "${PLUGIN_ROOT}"},
                },
            }), False),
        }

    def _shared_metadata(self) -> dict:
        return {"version": self.version} | {
            field: self.manifest[field]
            for field in ("description", "author", "homepage", "repository", "license", "keywords")
        }

    def _common_files(self) -> Files:
        return {
            "LICENSE": ((self.root / "LICENSE").read_bytes(), False),
            "README.md": (self._readme(), False),
            "launcher/aorg-mcp": ((self.root / SOURCE / "launcher/aorg-mcp").read_bytes(), True),
            "launcher/aorg-mcp.exe": (self.windows_launcher, True),
            "launcher/server.pin": (self._pin(), False),
        }

    def _pin(self) -> bytes:
        fields = {
            "version": self.version,
            "command": self.manifest["server"]["command"],
            "base_url": self.download_url,
            "install_url": self.manifest["server"]["installUrl"],
            "support_url": self.manifest["support"],
        } | self.digests
        return "".join(f"{key}={value}\n" for key, value in fields.items()).encode("utf-8")

    def _readme(self) -> bytes:
        template = Template((self.root / SOURCE / "package-readme.md").read_text(encoding="utf-8"))
        server = self.manifest["server"]
        return template.substitute(
            {key: value for key, value in self.manifest.items() if isinstance(value, str)},
            prompts="\n".join(f'- "{prompt}"' for prompt in self.manifest["prompts"]),
            version=self.version,
            executable=server["executable"],
            downloadUrl=self.download_url,
            installUrl=server["installUrl"],
        ).encode("utf-8")

    def _icon(self) -> tuple[bytes, bool]:
        return (self.root / self.manifest["icon"]).read_bytes(), False

    def _skills(self) -> Files:
        files: Files = {}
        for skill in self.manifest["skills"]:
            source = self.root / skill
            if not (source / "SKILL.md").is_file():
                raise ValueError(f"No SKILL.md in {source}")
            for path in sorted(source.rglob("*")):
                relative = path.relative_to(source)
                if path.is_file() and not any(part.startswith(".") for part in relative.parts):
                    executable = bool(path.stat().st_mode & 0o100)
                    files[f"skills/{source.name}/{relative.as_posix()}"] = (path.read_bytes(), executable)
        return files


def marketplaces(manifest: dict) -> dict[str, tuple[str, bytes]]:
    """Committed catalogs that let clients install from this repository: path -> (label, contents)."""
    market = manifest["marketplace"]

    def source(folder: str) -> dict:
        return {"source": "git-subdir", "url": market["gitUrl"], "path": folder, "ref": market["branch"]}

    return {
        ".claude-plugin/marketplace.json": ("Claude marketplace", to_json({
            "name": market["name"],
            "description": manifest["description"],
            "owner": {"name": manifest["author"]["name"]},
            "plugins": [{
                "name": manifest["name"],
                "source": source(CLAUDE_DIR),
                "description": manifest["description"],
                "category": manifest["category"].lower(),
                "homepage": manifest["homepage"],
            }],
        })),
        ".agents/plugins/marketplace.json": ("OpenAI marketplace", to_json({
            "name": market["name"],
            "interface": {"displayName": manifest["displayName"]},
            "plugins": [{
                "name": manifest["name"],
                "source": source(f"./{PORTABLE_DIR}"),
                "policy": {"installation": "AVAILABLE", "authentication": "ON_INSTALL"},
                "category": manifest["category"],
            }],
        })),
    }


def vscode_install_links(manifest: dict) -> str:
    """Links that add an already installed server; a link cannot carry the launcher."""
    server = manifest["server"]
    config = {"name": server["name"], "command": server["executable"], "args": [server["command"]]}
    encoded = quote(json.dumps(config, separators=(",", ":")), safe="")
    return "".join(f"{scheme}:mcp/install?{encoded}\n" for scheme in ("vscode", "vscode-insiders"))


def archive(files: Files) -> bytes:
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w", zipfile.ZIP_STORED) as output:
        for name, (contents, executable) in sorted(files.items()):
            entry = zipfile.ZipInfo(name, ZIP_EPOCH)
            entry.create_system = 3  # Unix, so clients honour the permissions
            entry.external_attr = (0o100755 if executable else 0o100644) << 16
            output.writestr(entry, contents)
    return buffer.getvalue()


def write_tree(files: Files, directory: Path) -> None:
    for name, (contents, executable) in files.items():
        path = directory / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(contents)
        path.chmod(0o755 if executable else 0o644)


def write_outputs(builder: PackageBuilder, out_dir: Path, root: Path) -> list[Path]:
    packages = builder.packages()
    out_dir.mkdir(parents=True, exist_ok=True)
    written = {out_dir / name: archive(files) for name, files in packages.items()}
    written[out_dir / "vscode-install-links.txt"] = vscode_install_links(builder.manifest).encode("utf-8")
    written |= {root / path: contents for path, (_, contents) in marketplaces(builder.manifest).items()}
    for path, contents in written.items():
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(contents)

    # The tree published to the marketplace branch.
    tree = out_dir / "marketplace"
    shutil.rmtree(tree, ignore_errors=True)
    write_tree(packages["aorg-claude-plugin.zip"], tree / CLAUDE_DIR)
    write_tree(packages["aorg-agent-plugin.zip"], tree / PORTABLE_DIR)
    return [*written, tree]


def stale_marketplaces(manifest: dict, root: Path) -> list[str]:
    return [
        f"{label} ({path})" for path, (label, contents) in marketplaces(manifest).items()
        if not (root / path).is_file() or (root / path).read_bytes() != contents
    ]


def stale_packages(builder: PackageBuilder, out_dir: Path) -> list[str]:
    return [
        str(out_dir / name) for name, files in builder.packages().items()
        if not (out_dir / name).is_file() or (out_dir / name).read_bytes() != archive(files)
    ]


def server_tools(command: list[str]) -> set[str]:
    """Names of the tools a running server shows to the model."""
    process = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding="utf-8")

    def send(message: dict) -> None:
        process.stdin.write(json.dumps({"jsonrpc": "2.0"} | message) + "\n")
        process.stdin.flush()

    def request(identifier: int, method: str, params: dict) -> dict:
        send({"id": identifier, "method": method, "params": params})
        for line in process.stdout:
            reply = json.loads(line)
            if reply.get("id") == identifier and "method" not in reply:
                if "error" in reply:
                    raise ValueError(f"{method} failed: {reply['error']}")
                return reply["result"]
        raise ValueError(f"{command[0]} exited before answering {method}")

    try:
        request(1, "initialize", {
            "protocolVersion": "2025-06-18",
            "capabilities": {},
            "clientInfo": {"name": "build-agent-packages", "version": "1.0.0"},
        })
        send({"method": "notifications/initialized"})
        names: set[str] = set()
        cursor, identifier = {}, 2
        while cursor is not None:
            page = request(identifier, "tools/list", cursor)
            for tool in page["tools"]:
                visibility = tool.get("_meta", {}).get("ui", {}).get("visibility", ["model"])
                if "model" in visibility:
                    names.add(tool["name"])
            cursor = {"cursor": page["nextCursor"]} if page.get("nextCursor") else None
            identifier += 1
        return names
    finally:
        process.stdin.close()
        try:
            process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait()
        process.stdout.close()


def tool_differences(manifest: dict, actual: set[str]) -> list[str]:
    listed = {tool["name"] for tool in manifest["tools"]}
    return ([f"tool {name} is not in {SOURCE}/manifest.json" for name in sorted(actual - listed)]
            + [f"tool {name} is no longer served" for name in sorted(listed - actual)])


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version", help="Release version without a leading v (default: the repository version)")
    parser.add_argument("--sha256sums", type=Path, help="SHA256SUMS.txt of the release the packages download from")
    parser.add_argument("--out-dir", type=Path, help=f"Directory for the packages (default: {DEFAULT_OUT_DIR})")
    parser.add_argument("--windows-launcher", type=Path, help="Prebuilt, for example signed, aorg-mcp.exe")
    parser.add_argument(
        "--check",
        action="store_true",
        help="Write nothing; fail if a committed marketplace, or a package in --out-dir, is stale",
    )
    parser.add_argument("--server", type=Path, help="With --check, compare the listed tools with this aorg-server")
    args = parser.parse_args(argv)
    if args.server and not args.check:
        parser.error("--server requires --check")

    try:
        manifest = load_manifest()
        builder = None
        if not args.check or args.out_dir:
            builder = PackageBuilder(
                manifest,
                normalize_version(args.version or source_version(manifest)),
                parse_sha256sums(args.sha256sums.read_text(encoding="utf-8")) if args.sha256sums else None,
                (args.windows_launcher or build_windows_launcher()).read_bytes(),
            )
        if args.check:
            problems = [f"{name} is stale" for name in stale_marketplaces(manifest, ROOT)]
            if builder:
                problems += [f"{name} is stale" for name in stale_packages(builder, args.out_dir)]
            if args.server:
                problems += tool_differences(
                    manifest, server_tools([str(args.server), manifest["server"]["command"]]))
            for problem in problems:
                print(f"error: {problem}", file=sys.stderr)
            if problems:
                print("Update the manifest if needed, then run: python3 scripts/build_agent_packages.py",
                      file=sys.stderr)
            return 1 if problems else 0
        for path in write_outputs(builder, args.out_dir or ROOT / DEFAULT_OUT_DIR, ROOT):
            print(f"Wrote {path}")
    except (OSError, ValueError) as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 1

    if not args.sha256sums:
        print("warning: built without --sha256sums, so these packages only start an installed server",
              file=sys.stderr)
    return 0


if __name__ == "__main__":
    sys.exit(main())
