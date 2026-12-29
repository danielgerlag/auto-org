#!/usr/bin/env python3
"""Render Homebrew formulae for aorg and aorg-server from release checksums."""
from __future__ import annotations

import argparse
import hashlib
from pathlib import Path
import re
import sys


RELEASE_BASE = "https://github.com/danielgerlag/auto-org/releases/download"
HOMEPAGE = "https://danielgerlag.github.io/auto-org/"
SHA256_LINE = re.compile(r"^([0-9a-fA-F]{64})\s+\*?(.+)$")
VERSION_RE = re.compile(r"^[0-9A-Za-z.+-]+$")

# Archive names produced by scripts/publish_binaries.sh. Each tarball contains
# the matching binary at the archive root (`aorg` or `aorg-server`).
PLATFORMS = (
    ("macos", None, "osx-arm64"),
    ("linux", "arm", "linux-arm64"),
    ("linux", "intel", "linux-x64"),
)

FORMULAE = (
    {
        "filename": "aorg.rb",
        "class_name": "Aorg",
        "desc": "CLI for verifying, building, and running auto-org (.aorg) specifications",
        "binary": "aorg",
        "archive_prefix": "aorg",
    },
    {
        "filename": "aorg-server.rb",
        "class_name": "AorgServer",
        "desc": "No-code appliance and control-plane host for auto-org",
        "binary": "aorg-server",
        "archive_prefix": "aorg-server",
    },
)


def normalize_version(raw: str) -> str:
    version = raw[1:] if raw.startswith("v") else raw
    if not VERSION_RE.fullmatch(version):
        raise ValueError(f"Invalid release version: {raw}")
    return version


def parse_sha256sums(text: str) -> dict[str, str]:
    checksums: dict[str, str] = {}
    for lineno, raw_line in enumerate(text.splitlines(), start=1):
        line = raw_line.strip()
        if not line or line.startswith("#"):
            continue
        match = SHA256_LINE.fullmatch(line)
        if not match:
            raise ValueError(f"Invalid SHA256SUMS.txt line {lineno}: {raw_line}")
        digest, name = match.group(1).lower(), Path(match.group(2).strip()).name
        checksums[name] = digest
    if not checksums:
        raise ValueError("SHA256SUMS.txt did not contain any checksums")
    return checksums


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def compute_sha256sums(dist_dir: Path) -> dict[str, str]:
    checksums: dict[str, str] = {}
    for archive in sorted(dist_dir.glob("aorg-*")):
        if archive.is_file():
            checksums[archive.name] = sha256_file(archive)
    if not checksums:
        raise ValueError(f"No aorg-* archives found in {dist_dir}")
    return checksums


def load_checksums(sha256sums: Path | None, dist_dir: Path | None) -> dict[str, str]:
    if sha256sums is not None and sha256sums.is_file():
        return parse_sha256sums(sha256sums.read_text(encoding="utf-8"))
    if dist_dir is not None:
        sums_in_dist = dist_dir / "SHA256SUMS.txt"
        if sums_in_dist.is_file():
            return parse_sha256sums(sums_in_dist.read_text(encoding="utf-8"))
        return compute_sha256sums(dist_dir)
    raise ValueError("Provide --sha256sums or --dist-dir with release archives")


def required_archives(archive_prefix: str) -> list[str]:
    return [f"{archive_prefix}-{rid}.tar.gz" for _, _, rid in PLATFORMS]


def lookup_sha256(checksums: dict[str, str], archive: str) -> str:
    digest = checksums.get(archive)
    if not digest:
        raise ValueError(f"Missing SHA-256 for {archive}")
    return digest


def render_platform_block(indent: str, version: str, archive: str, digest: str) -> str:
    url = f"{RELEASE_BASE}/v{version}/{archive}"
    return (
        f"{indent}url \"{url}\"\n"
        f"{indent}sha256 \"{digest}\""
    )


def render_formula(spec: dict[str, str], version: str, checksums: dict[str, str]) -> str:
    archives = {
        rid: (
            f"{spec['archive_prefix']}-{rid}.tar.gz",
            lookup_sha256(checksums, f"{spec['archive_prefix']}-{rid}.tar.gz"),
        )
        for _, _, rid in PLATFORMS
    }

    def block(os_name: str, arch: str | None, rid: str) -> str:
        archive, digest = archives[rid]
        if arch is None:
            # Not in `on_arm`: a formula without a download is invalid on an Intel Mac. This way Homebrew says what it needs.
            return f"{render_platform_block('    ', version, archive, digest)}\n    depends_on arch: :arm64"
        inner = render_platform_block("      ", version, archive, digest)
        return (
            f"    on_{arch} do\n"
            f"{inner}\n"
            f"    end"
        )

    macos = "\n".join(
        block("macos", arch, rid) for os_name, arch, rid in PLATFORMS if os_name == "macos"
    )
    linux = "\n".join(
        block("linux", arch, rid) for os_name, arch, rid in PLATFORMS if os_name == "linux"
    )
    binary = spec["binary"]
    return (
        f"class {spec['class_name']} < Formula\n"
        f"  desc \"{spec['desc']}\"\n"
        f"  homepage \"{HOMEPAGE}\"\n"
        f"  version \"{version}\"\n"
        f"  license \"MIT\"\n"
        f"\n"
        f"  on_macos do\n"
        f"{macos}\n"
        f"  end\n"
        f"\n"
        f"  on_linux do\n"
        f"{linux}\n"
        f"  end\n"
        f"\n"
        f"  def install\n"
        f"    bin.install \"{binary}\"\n"
        f"  end\n"
        f"\n"
        f"  test do\n"
        f"    assert_match version.to_s, shell_output(\"#{{bin}}/{binary} --version\")\n"
        f"  end\n"
        f"end\n"
    )


def render_all(version: str, checksums: dict[str, str]) -> dict[str, str]:
    rendered: dict[str, str] = {}
    for spec in FORMULAE:
        for archive in required_archives(spec["archive_prefix"]):
            lookup_sha256(checksums, archive)
        rendered[spec["filename"]] = render_formula(spec, version, checksums)
    return rendered


def write_formulae(rendered: dict[str, str], out_dir: Path) -> None:
    out_dir.mkdir(parents=True, exist_ok=True)
    for filename, contents in rendered.items():
        (out_dir / filename).write_text(contents, encoding="utf-8")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version", required=True, help="Release version without a leading v")
    parser.add_argument("--sha256sums", type=Path, help="Path to SHA256SUMS.txt")
    parser.add_argument(
        "--dist-dir",
        type=Path,
        help="Directory of release archives; used when SHA256SUMS.txt is absent",
    )
    parser.add_argument("--out-dir", type=Path, help="Directory to write Formula/*.rb")
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Print rendered formulae to stdout without writing files",
    )
    args = parser.parse_args(argv)

    try:
        version = normalize_version(args.version)
        checksums = load_checksums(args.sha256sums, args.dist_dir)
        rendered = render_all(version, checksums)
    except ValueError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 1

    if args.dry_run or args.out_dir is None:
        for filename, contents in rendered.items():
            print(f"===== {filename} =====")
            print(contents, end="")
        return 0

    write_formulae(rendered, args.out_dir)
    for filename in rendered:
        print(f"Wrote {args.out_dir / filename}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
