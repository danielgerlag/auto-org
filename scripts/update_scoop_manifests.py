#!/usr/bin/env python3
"""Update Scoop manifests for aorg and aorg-server from release checksums."""
from __future__ import annotations

import argparse
import json
from pathlib import Path
import re
import sys


RELEASE_BASE = "https://github.com/danielgerlag/auto-org/releases/download"
SHA256_LINE = re.compile(r"^([0-9a-fA-F]{64})\s+\*?(.+)$")
VERSION_RE = re.compile(r"^[0-9A-Za-z.+-]+$")
SHA256_HEX = re.compile(r"^[0-9a-f]{64}$")

MANIFESTS = (
    {
        "filename": "aorg.json",
        "archive": "aorg-win-x64.zip",
        "bin": "aorg.exe",
        "description": "CLI for verifying, building, and running auto-org (.aorg) specifications",
    },
    {
        "filename": "aorg-server.json",
        "archive": "aorg-server-win-x64.zip",
        "bin": "aorg-server.exe",
        "description": "No-code HTTP host for auto-org (.aorg) specifications",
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


def lookup_sha256(checksums: dict[str, str], archive: str) -> str:
    digest = checksums.get(archive)
    if not digest:
        raise ValueError(f"Missing SHA-256 for {archive}")
    if not SHA256_HEX.fullmatch(digest):
        raise ValueError(f"Invalid SHA-256 for {archive}: {digest}")
    return digest


def default_manifest(spec: dict[str, str], version: str, digest: str) -> dict:
    archive = spec["archive"]
    url = f"{RELEASE_BASE}/v{version}/{archive}"
    return {
        "version": version,
        "description": spec["description"],
        "homepage": "https://danielgerlag.github.io/auto-org/",
        "license": "MIT",
        "architecture": {
            "64bit": {
                "url": url,
                "hash": digest,
            }
        },
        "bin": spec["bin"],
        "checkver": {
            "github": "https://github.com/danielgerlag/auto-org",
        },
        "autoupdate": {
            "architecture": {
                "64bit": {
                    "url": f"{RELEASE_BASE}/v$version/{archive}",
                }
            },
            "hash": {
                "url": "$baseurl/SHA256SUMS.txt",
                "regex": f"$sha256\\s+{re.escape(archive)}",
            },
        },
    }


def load_manifest(path: Path) -> dict:
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except json.JSONDecodeError as exc:
        raise ValueError(f"Invalid JSON in {path}: {exc}") from exc
    if not isinstance(data, dict):
        raise ValueError(f"{path} must contain a JSON object")
    return data


def update_manifest(data: dict, spec: dict[str, str], version: str, digest: str) -> dict:
    archive = spec["archive"]
    data["version"] = version
    architecture = data.get("architecture")
    if not isinstance(architecture, dict):
        architecture = {}
        data["architecture"] = architecture
    bit = architecture.get("64bit")
    if not isinstance(bit, dict):
        bit = {}
        architecture["64bit"] = bit
    bit["url"] = f"{RELEASE_BASE}/v{version}/{archive}"
    bit["hash"] = digest
    return data


def validate_manifest(data: dict, spec: dict[str, str], version: str, digest: str) -> None:
    if data.get("version") != version:
        raise ValueError(f"{spec['filename']} version was not updated")
    architecture = data.get("architecture")
    if not isinstance(architecture, dict):
        raise ValueError(f"{spec['filename']} is missing architecture")
    bit = architecture.get("64bit")
    if not isinstance(bit, dict):
        raise ValueError(f"{spec['filename']} is missing architecture.64bit")
    expected_url = f"{RELEASE_BASE}/v{version}/{spec['archive']}"
    if bit.get("url") != expected_url:
        raise ValueError(f"{spec['filename']} architecture.64bit.url was not updated")
    hash_value = bit.get("hash")
    if hash_value != digest:
        raise ValueError(f"{spec['filename']} architecture.64bit.hash was not updated")
    if not isinstance(hash_value, str) or hash_value != hash_value.lower():
        raise ValueError(f"{spec['filename']} hash must be lowercase hex")


def write_manifest(path: Path, data: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, indent=4) + "\n", encoding="utf-8")


def update_bucket(bucket_dir: Path, version: str, checksums: dict[str, str]) -> list[Path]:
    written: list[Path] = []
    manifest_dir = bucket_dir / "bucket"
    for spec in MANIFESTS:
        digest = lookup_sha256(checksums, spec["archive"])
        path = manifest_dir / spec["filename"]
        if path.is_file():
            data = load_manifest(path)
        else:
            data = default_manifest(spec, version, digest)
        update_manifest(data, spec, version, digest)
        validate_manifest(data, spec, version, digest)
        write_manifest(path, data)
        # Re-read to confirm the written file is valid JSON with the expected fields.
        written_data = load_manifest(path)
        validate_manifest(written_data, spec, version, digest)
        written.append(path)
    return written


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version", required=True, help="Release version without a leading v")
    parser.add_argument("--sha256sums", type=Path, required=True, help="Path to SHA256SUMS.txt")
    parser.add_argument(
        "--bucket-dir",
        type=Path,
        required=True,
        help="Scoop bucket checkout containing bucket/aorg.json and bucket/aorg-server.json",
    )
    args = parser.parse_args(argv)

    try:
        version = normalize_version(args.version)
        checksums = parse_sha256sums(args.sha256sums.read_text(encoding="utf-8"))
        written = update_bucket(args.bucket_dir, version, checksums)
    except (OSError, ValueError) as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 1

    for path in written:
        print(f"Wrote {path}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
