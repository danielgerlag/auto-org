#!/usr/bin/env python3
"""Render Chocolatey packages for aorg and aorg-server from release checksums."""
from __future__ import annotations

import argparse
import hashlib
from pathlib import Path
import re
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET


RELEASE_BASE = "https://github.com/danielgerlag/auto-org/releases/download"
SHA256_LINE = re.compile(r"^([0-9a-fA-F]{64})\s+\*?(.+)$")
VERSION_RE = re.compile(r"^[0-9A-Za-z.+-]+$")
PLACEHOLDER_RE = re.compile(r"__[A-Z0-9]+__")

REPO_ROOT = Path(__file__).resolve().parents[1]
TEMPLATE_ROOT = REPO_ROOT / "packaging" / "chocolatey"

PACKAGES = (
    {
        "id": "aorg",
        "archive": "aorg-win-x64.zip",
        "nuspec": "aorg.nuspec",
    },
    {
        "id": "aorg-server",
        "archive": "aorg-server-win-x64.zip",
        "nuspec": "aorg-server.nuspec",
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


def load_checksums(sha256sums: Path) -> dict[str, str]:
    if not sha256sums.is_file():
        raise ValueError(f"SHA256SUMS.txt not found: {sha256sums}")
    return parse_sha256sums(sha256sums.read_text(encoding="utf-8"))


def lookup_sha256(checksums: dict[str, str], archive: str) -> str:
    digest = checksums.get(archive)
    if not digest:
        raise ValueError(f"Missing SHA-256 for {archive}")
    return digest


def verify_dist_archives(dist_dir: Path, checksums: dict[str, str]) -> None:
    for spec in PACKAGES:
        archive = spec["archive"]
        path = dist_dir / archive
        if not path.is_file():
            raise ValueError(f"Release archive not found: {path}")
        expected = lookup_sha256(checksums, archive)
        actual = sha256_file(path)
        if actual != expected:
            raise ValueError(
                f"SHA-256 mismatch for {archive}: SHA256SUMS.txt has {expected}, file is {actual}"
            )


def render_text(template: str, version: str, digest: str) -> str:
    rendered = template.replace("__VERSION__", version).replace("__SHA256__", digest)
    leftover = PLACEHOLDER_RE.findall(rendered)
    if leftover:
        raise ValueError(f"Unresolved template placeholders: {', '.join(sorted(set(leftover)))}")
    return rendered


def write_rendered_file(src: Path, dest: Path, version: str, digest: str) -> None:
    dest.parent.mkdir(parents=True, exist_ok=True)
    raw = src.read_bytes()
    has_bom = raw.startswith(b"\xef\xbb\xbf")
    text = raw.decode("utf-8-sig")
    if src.suffix.lower() in {".nuspec", ".ps1", ".txt"} and (
        "__VERSION__" in text or "__SHA256__" in text
    ):
        text = render_text(text, version, digest)
    payload = text.encode("utf-8")
    if src.suffix.lower() == ".ps1" or has_bom:
        payload = b"\xef\xbb\xbf" + payload.lstrip(b"\xef\xbb\xbf")
    dest.write_bytes(payload)


def validate_nuspec(path: Path, package_id: str, version: str) -> None:
    tree = ET.parse(path)
    root = tree.getroot()
    ns = {"n": "http://schemas.microsoft.com/packaging/2015/06/nuspec.xsd"}
    metadata = root.find("n:metadata", ns)
    if metadata is None:
        raise ValueError(f"{path} is missing nuspec metadata")
    found_id = (metadata.findtext("n:id", default="", namespaces=ns) or "").strip()
    found_version = (metadata.findtext("n:version", default="", namespaces=ns) or "").strip()
    if found_id != package_id:
        raise ValueError(f"{path} id is {found_id!r}, expected {package_id!r}")
    if found_version != version:
        raise ValueError(f"{path} version is {found_version!r}, expected {version!r}")
    required = (
        "title",
        "authors",
        "projectUrl",
        "licenseUrl",
        "requireLicenseAcceptance",
        "packageSourceUrl",
        "projectSourceUrl",
        "bugTrackerUrl",
        "tags",
        "summary",
        "description",
        "releaseNotes",
    )
    for field in required:
        value = (metadata.findtext(f"n:{field}", default="", namespaces=ns) or "").strip()
        if not value:
            raise ValueError(f"{path} is missing <{field}>")
    license_url = metadata.findtext("n:licenseUrl", default="", namespaces=ns)
    if license_url != "https://github.com/danielgerlag/auto-org/blob/main/LICENSE":
        raise ValueError(f"{path} licenseUrl must point at the repository LICENSE")
    tags = metadata.findtext("n:tags", default="", namespaces=ns) or ""
    if "," in tags:
        raise ValueError(f"{path} tags must be space-separated")


def validate_install_script(path: Path, archive: str, version: str, digest: str) -> None:
    text = path.read_text(encoding="utf-8-sig")
    url = f"{RELEASE_BASE}/v{version}/{archive}"
    if url not in text:
        raise ValueError(f"{path} does not download {url}")
    if digest not in text:
        raise ValueError(f"{path} is missing the SHA-256 checksum")
    if "checksumType64 = 'sha256'" not in text:
        raise ValueError(f"{path} must set checksumType64 to sha256")
    if "Install-ChocolateyZipPackage" not in text:
        raise ValueError(f"{path} must call Install-ChocolateyZipPackage")


def render_package(
    spec: dict[str, str],
    version: str,
    checksums: dict[str, str],
    out_dir: Path,
    template_root: Path = TEMPLATE_ROOT,
) -> Path:
    package_id = spec["id"]
    archive = spec["archive"]
    digest = lookup_sha256(checksums, archive)
    src_dir = template_root / package_id
    dest_dir = out_dir / package_id
    if dest_dir.exists():
        shutil.rmtree(dest_dir)
    if not src_dir.is_dir():
        raise ValueError(f"Chocolatey template directory not found: {src_dir}")

    for src in sorted(src_dir.rglob("*")):
        if src.is_dir():
            continue
        relative = src.relative_to(src_dir)
        write_rendered_file(src, dest_dir / relative, version, digest)

    nuspec = dest_dir / spec["nuspec"]
    install = dest_dir / "tools" / "chocolateyinstall.ps1"
    license_txt = dest_dir / "tools" / "LICENSE.txt"
    verification = dest_dir / "tools" / "VERIFICATION.txt"
    for required in (nuspec, install, license_txt, verification):
        if not required.is_file():
            raise ValueError(f"Rendered package is missing {required.relative_to(dest_dir)}")

    validate_nuspec(nuspec, package_id, version)
    validate_install_script(install, archive, version, digest)
    verification_text = verification.read_text(encoding="utf-8")
    if f"{RELEASE_BASE}/v{version}/{archive}" not in verification_text:
        raise ValueError(f"{verification} does not reference the GitHub release archive")
    if f"{RELEASE_BASE}/v{version}/SHA256SUMS.txt" not in verification_text:
        raise ValueError(f"{verification} does not reference SHA256SUMS.txt")
    if digest not in verification_text:
        raise ValueError(f"{verification} is missing the SHA-256 checksum")
    return dest_dir


def render_all(
    version: str,
    checksums: dict[str, str],
    out_dir: Path,
    template_root: Path = TEMPLATE_ROOT,
) -> list[Path]:
    rendered: list[Path] = []
    for spec in PACKAGES:
        rendered.append(render_package(spec, version, checksums, out_dir, template_root))
    return rendered


def pack_packages(package_dirs: list[Path], output_dir: Path) -> list[Path]:
    choco = shutil.which("choco")
    if not choco:
        raise ValueError("choco is not available on PATH")
    output_dir.mkdir(parents=True, exist_ok=True)
    nupkgs: list[Path] = []
    for package_dir in package_dirs:
        nuspec = next(package_dir.glob("*.nuspec"))
        result = subprocess.run(
            [
                choco,
                "pack",
                str(nuspec),
                "--outputdirectory",
                str(output_dir),
                "--limit-output",
            ],
            check=False,
            capture_output=True,
            text=True,
        )
        if result.returncode != 0:
            raise ValueError(
                f"choco pack failed for {nuspec.name}: {result.stdout}{result.stderr}"
            )
        produced = sorted(output_dir.glob(f"{package_dir.name}.*.nupkg"))
        if not produced:
            raise ValueError(f"choco pack did not produce a nupkg for {package_dir.name}")
        nupkgs.append(produced[-1])
    return nupkgs


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version", required=True, help="Release version without a leading v")
    parser.add_argument("--sha256sums", type=Path, required=True, help="Path to SHA256SUMS.txt")
    parser.add_argument(
        "--dist-dir",
        type=Path,
        help="Directory of downloaded Windows zip archives to verify against SHA256SUMS.txt",
    )
    parser.add_argument("--out-dir", type=Path, help="Directory to write rendered packages")
    parser.add_argument(
        "--pack",
        action="store_true",
        help="Run choco pack on the rendered packages",
    )
    parser.add_argument(
        "--nupkg-dir",
        type=Path,
        help="Directory for packed .nupkg files (defaults to --out-dir)",
    )
    args = parser.parse_args(argv)

    try:
        version = normalize_version(args.version)
        checksums = load_checksums(args.sha256sums)
        for spec in PACKAGES:
            lookup_sha256(checksums, spec["archive"])
        if args.dist_dir is not None:
            verify_dist_archives(args.dist_dir, checksums)
        if args.out_dir is None:
            raise ValueError("Provide --out-dir for rendered Chocolatey packages")
        rendered = render_all(version, checksums, args.out_dir)
        packed: list[Path] = []
        if args.pack:
            packed = pack_packages(rendered, args.nupkg_dir or args.out_dir)
    except ValueError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 1

    for path in rendered:
        print(f"Wrote {path}")
    for path in packed:
        print(f"Packed {path}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
