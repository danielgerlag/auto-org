#!/usr/bin/env python3
"""Unit tests for Chocolatey package rendering."""
from __future__ import annotations

from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET

sys.path.insert(0, str(Path(__file__).resolve().parent))

from render_chocolatey_packages import (
    ICON_URL,
    TEMPLATE_ROOT,
    chocolatey_package_version,
    lookup_sha256,
    normalize_version,
    parse_sha256sums,
    render_all,
    sha256_file,
    verify_dist_archives,
)

SAMPLE_SUMS = """\
c77a05c4c0a4f5d417b4ed91244d6adbee94a613d54a5eb6fd8717f6ee668334  aorg-linux-arm64.tar.gz
b44c5e59ccded392f7b006c95f38638aee658fc70e3b1f136bca152fe00030a9  aorg-win-x64.zip
7db71296d8ee9ebd987df2f9a7819482fd92d4435198e7d8e2a89b660cab9c1b  aorg-server-win-x64.zip
"""

SCRIPT = Path(__file__).with_name("render_chocolatey_packages.py").resolve()
NS = {"n": "http://schemas.microsoft.com/packaging/2015/06/nuspec.xsd"}
RELEASE_BASE = "https://github.com/danielgerlag/auto-org/releases/download"


class RenderChocolateyPackagesTests(unittest.TestCase):
    def test_normalize_version_keeps_prerelease(self):
        self.assertEqual("0.1.0-preview.10", normalize_version("v0.1.0-preview.10"))
        self.assertEqual("0.1.0", normalize_version("0.1.0"))

    def test_chocolatey_package_version_maps_semver_1(self):
        self.assertEqual("1.2.3", chocolatey_package_version("1.2.3"))
        self.assertEqual("0.1.0", chocolatey_package_version("v0.1.0"))
        self.assertEqual("0.1.0-preview10", chocolatey_package_version("0.1.0-preview.10"))
        self.assertEqual("0.1.0-preview10", chocolatey_package_version("v0.1.0-preview.10"))
        self.assertEqual("0.1.0-rc1", chocolatey_package_version("0.1.0-rc.1"))

    def test_templates_exist_for_both_packages(self):
        for package_id, nuspec in (("aorg", "aorg.nuspec"), ("aorg-server", "aorg-server.nuspec")):
            root = TEMPLATE_ROOT / package_id
            self.assertTrue((root / nuspec).is_file())
            self.assertTrue((root / "tools" / "chocolateyinstall.ps1").is_file())
            self.assertTrue((root / "tools" / "LICENSE.txt").is_file())
            self.assertTrue((root / "tools" / "VERIFICATION.txt").is_file())
            nuspec_text = (root / nuspec).read_text(encoding="utf-8")
            self.assertIn(f"<iconUrl>{ICON_URL}</iconUrl>", nuspec_text)
            self.assertNotIn("raw.githubusercontent.com", nuspec_text)

    def _assert_rendered_package(
        self,
        out_dir: Path,
        release_version: str,
        package_version: str,
    ) -> None:
        aorg = out_dir / "aorg"
        server = out_dir / "aorg-server"
        aorg_nuspec = ET.parse(aorg / "aorg.nuspec").getroot()
        server_nuspec = ET.parse(server / "aorg-server.nuspec").getroot()

        self.assertEqual("aorg", aorg_nuspec.findtext("n:metadata/n:id", namespaces=NS))
        self.assertEqual(
            package_version,
            aorg_nuspec.findtext("n:metadata/n:version", namespaces=NS),
        )
        self.assertEqual(
            ICON_URL,
            aorg_nuspec.findtext("n:metadata/n:iconUrl", namespaces=NS),
        )
        self.assertEqual(
            "https://github.com/danielgerlag/auto-org/blob/main/LICENSE",
            aorg_nuspec.findtext("n:metadata/n:licenseUrl", namespaces=NS),
        )
        self.assertEqual(
            f"https://github.com/danielgerlag/auto-org/releases/tag/v{release_version}",
            aorg_nuspec.findtext("n:metadata/n:releaseNotes", namespaces=NS),
        )
        self.assertEqual(
            "aorg-server",
            server_nuspec.findtext("n:metadata/n:id", namespaces=NS),
        )
        self.assertEqual(
            package_version,
            server_nuspec.findtext("n:metadata/n:version", namespaces=NS),
        )
        self.assertEqual(
            ICON_URL,
            server_nuspec.findtext("n:metadata/n:iconUrl", namespaces=NS),
        )
        self.assertEqual(
            f"https://github.com/danielgerlag/auto-org/releases/tag/v{release_version}",
            server_nuspec.findtext("n:metadata/n:releaseNotes", namespaces=NS),
        )

        aorg_install = (aorg / "tools" / "chocolateyinstall.ps1").read_text(encoding="utf-8-sig")
        self.assertIn(
            f"{RELEASE_BASE}/v{release_version}/aorg-win-x64.zip",
            aorg_install,
        )
        self.assertIn("b44c5e59ccded392f7b006c95f38638aee658fc70e3b1f136bca152fe00030a9", aorg_install)
        self.assertIn("checksumType64 = 'sha256'", aorg_install)
        self.assertIn("Install-ChocolateyZipPackage", aorg_install)
        self.assertNotIn("__VERSION__", aorg_install)
        self.assertNotIn("__RELEASE_VERSION__", aorg_install)
        self.assertNotIn("__SHA256__", aorg_install)
        if package_version != release_version:
            self.assertNotIn(f"/v{package_version}/", aorg_install)

        verification = (aorg / "tools" / "VERIFICATION.txt").read_text(encoding="utf-8")
        self.assertIn("SHA256SUMS.txt", verification)
        self.assertIn(
            f"{RELEASE_BASE}/v{release_version}/aorg-win-x64.zip",
            verification,
        )
        self.assertIn(
            f"{RELEASE_BASE}/v{release_version}/SHA256SUMS.txt",
            verification,
        )
        license_txt = (aorg / "tools" / "LICENSE.txt").read_text(encoding="utf-8")
        self.assertIn("MIT License", license_txt)
        self.assertIn("Daniel Gerlag", license_txt)

        server_install = (server / "tools" / "chocolateyinstall.ps1").read_text(
            encoding="utf-8-sig"
        )
        self.assertIn(
            f"{RELEASE_BASE}/v{release_version}/aorg-server-win-x64.zip",
            server_install,
        )
        self.assertIn("7db71296d8ee9ebd987df2f9a7819482fd92d4435198e7d8e2a89b660cab9c1b", server_install)
        self.assertNotIn("aorg-win-x64.zip", server_install)

        packed_text = (aorg / "aorg.nuspec").read_text(encoding="utf-8")
        self.assertNotIn("__VERSION__", packed_text)
        self.assertNotIn("__RELEASE_VERSION__", packed_text)
        self.assertIn(
            f"https://github.com/danielgerlag/auto-org/releases/tag/v{release_version}",
            packed_text,
        )

    def test_render_stable_packages_keep_release_version(self):
        checksums = parse_sha256sums(SAMPLE_SUMS)
        with tempfile.TemporaryDirectory() as tmp:
            out_dir = Path(tmp)
            rendered = render_all("1.2.3", checksums, out_dir)
            self.assertEqual(2, len(rendered))
            self._assert_rendered_package(out_dir, "1.2.3", "1.2.3")

    def test_render_prerelease_packages_with_release_checksums(self):
        checksums = parse_sha256sums(SAMPLE_SUMS)
        with tempfile.TemporaryDirectory() as tmp:
            out_dir = Path(tmp)
            rendered = render_all("0.1.0-preview.10", checksums, out_dir)
            self.assertEqual(2, len(rendered))
            self._assert_rendered_package(out_dir, "0.1.0-preview.10", "0.1.0-preview10")

            aorg_nuspec = ET.parse(out_dir / "aorg" / "aorg.nuspec").getroot()
            self.assertEqual(
                "0.1.0-preview10",
                aorg_nuspec.findtext("n:metadata/n:version", namespaces=NS),
            )
            self.assertNotEqual(
                "0.1.0-preview.10",
                aorg_nuspec.findtext("n:metadata/n:version", namespaces=NS),
            )

    def test_missing_windows_checksum_fails(self):
        checksums = parse_sha256sums(SAMPLE_SUMS)
        del checksums["aorg-win-x64.zip"]
        with self.assertRaises(ValueError):
            lookup_sha256(checksums, "aorg-win-x64.zip")

    def test_verify_dist_archives_matches_sha256sums(self):
        with tempfile.TemporaryDirectory() as tmp:
            dist = Path(tmp)
            aorg_zip = dist / "aorg-win-x64.zip"
            server_zip = dist / "aorg-server-win-x64.zip"
            aorg_zip.write_bytes(b"aorg-zip")
            server_zip.write_bytes(b"server-zip")
            checksums = {
                "aorg-win-x64.zip": sha256_file(aorg_zip),
                "aorg-server-win-x64.zip": sha256_file(server_zip),
            }
            verify_dist_archives(dist, checksums)
            checksums["aorg-win-x64.zip"] = "0" * 64
            with self.assertRaises(ValueError):
                verify_dist_archives(dist, checksums)

    def test_cli_renders_packages(self):
        with tempfile.TemporaryDirectory() as tmp:
            sums = Path(tmp) / "SHA256SUMS.txt"
            sums.write_text(SAMPLE_SUMS, encoding="utf-8")
            out_dir = Path(tmp) / "out"
            result = subprocess.run(
                [
                    sys.executable,
                    str(SCRIPT),
                    "--version",
                    "0.1.0-preview.10",
                    "--sha256sums",
                    str(sums),
                    "--out-dir",
                    str(out_dir),
                ],
                check=False,
                capture_output=True,
                text=True,
            )
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertTrue((out_dir / "aorg" / "aorg.nuspec").is_file())
            self.assertTrue((out_dir / "aorg-server" / "aorg-server.nuspec").is_file())
            nuspec = ET.parse(out_dir / "aorg" / "aorg.nuspec").getroot()
            self.assertEqual(
                "0.1.0-preview10",
                nuspec.findtext("n:metadata/n:version", namespaces=NS),
            )

            if shutil.which("choco"):
                packed = subprocess.run(
                    [
                        sys.executable,
                        str(SCRIPT),
                        "--version",
                        "0.1.0-preview.10",
                        "--sha256sums",
                        str(sums),
                        "--out-dir",
                        str(out_dir),
                        "--pack",
                        "--nupkg-dir",
                        str(Path(tmp) / "nupkgs"),
                    ],
                    check=False,
                    capture_output=True,
                    text=True,
                )
                self.assertEqual(0, packed.returncode, packed.stderr)
                nupkg_dir = Path(tmp) / "nupkgs"
                self.assertTrue(any(nupkg_dir.glob("aorg.0.1.0-preview10.nupkg")))
                self.assertTrue(any(nupkg_dir.glob("aorg-server.0.1.0-preview10.nupkg")))
                self.assertFalse(any(nupkg_dir.glob("aorg.0.1.0-preview.10.nupkg")))


if __name__ == "__main__":
    unittest.main()
