"""Smoke-test the installed server against its release or the validated CI plugin artifact."""

import argparse
import os
from pathlib import Path
import re
import subprocess
from tempfile import TemporaryDirectory

from render_homebrew_formulae import load_checksums, lookup_sha256


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", default="aorg-server")
    parser.add_argument("--artifacts", type=Path, help="Use the server-plugins artifact from a trusted PR run")
    args = parser.parse_args()
    env = os.environ.copy()
    env.pop("GH_TOKEN", None)
    with TemporaryDirectory() as tmp:
        root = Path(tmp) / "plugins"
        root.mkdir()
        assets = args.artifacts
        output = subprocess.check_output([args.server, "--version"], text=True, env=env).strip()
        match = re.fullmatch(r"aorg-server (\d+\.\d+\.\d+(?:-[A-Za-z0-9.-]+)?)", output)
        if not match:
            raise ValueError(f"Unexpected server version: {output}")
        version = match[1]
        if assets is None:
            if re.fullmatch(r"0\.1\.0-preview\.(?:[0-9]|1[0-2])", version):
                print(f"::notice::{version} predates server plugins")
                return
            assets = Path(tmp) / "release"
            subprocess.run(["gh", "release", "download", f"v{version}", "--repo", "danielgerlag/auto-org",
                            "--pattern", "SHA256SUMS.txt", "--pattern", "aorg-plugin-*.zip",
                            "--dir", assets], check=True)

        def plugin(*command, check=True):
            return subprocess.run([args.server, "plugin", *command, "--plugin-dir", root],
                                  env=env, text=True, stdout=subprocess.PIPE,
                                  stderr=None if check else subprocess.PIPE, check=check)

        checksums = load_checksums(assets / "SHA256SUMS.txt", None)
        providers = ("amqp", "aws", "azure-storage", "kafka")
        for provider in providers:
            archive = assets / f"aorg-plugin-{provider}-{version}.zip"
            digest = lookup_sha256(checksums, archive.name)
            if provider == providers[0]:
                bad = plugin("install", archive, "--sha256", "0" * 64, check=False)
                if not bad.returncode or "SHA-256 mismatch" not in bad.stderr or any(root.iterdir()):
                    raise RuntimeError("A bad checksum must fail without installing anything")
            print(plugin("install", archive, "--sha256", digest).stdout.strip())
        # Published installers may predate verify. CI artifacts must always exercise it.
        if args.artifacts is not None or "verify --all" in subprocess.check_output(
                [args.server, "plugin", "--help"], text=True, env=env):
            verified = plugin("verify", "--all").stdout.splitlines()
            for provider in providers:
                if f"Verified messaging:{provider} ({provider})" not in verified:
                    raise RuntimeError(f"Missing messaging export: {provider}")
        listed = plugin("list").stdout.splitlines()
        if sorted(line.split("\t")[:2] for line in listed) != [[name, version] for name in providers]:
            raise RuntimeError(f"Unexpected installed plugins: {listed}")
        for provider in providers:
            plugin("remove", provider)
        if plugin("list").stdout.strip():
            raise RuntimeError("Plugin removal left installed packages")


if __name__ == "__main__":
    main()
