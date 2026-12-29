#!/usr/bin/env python3
"""Unit tests for Homebrew formula rendering."""
from __future__ import annotations

from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))

from render_homebrew_formulae import (
    load_checksums,
    normalize_version,
    parse_sha256sums,
    render_all,
)


SAMPLE_SUMS = """\
d6c05232c23cd61d4b5026ca304bec0fc2b60a67cd70f8086e0aa25e85c72017  aorg-linux-arm64.tar.gz
02b8dd21fb09a909a4681cf80dde46c8fee9139f6d4d875b720a64134665db72  aorg-linux-x64.tar.gz
d25adc8e134278abd2bf3a4140c309994db84fbed37491c40cdf0dde7e19519e  aorg-osx-arm64.tar.gz
ff7636cf4b3ce110a97813e55851398e54ddd00720204ff969d541a14b03bdde  aorg-server-linux-arm64.tar.gz
c15f1a3ffe98dfac59c10a6f11358bfbeeb1a7659ea7fd70830c3269bf17b67c  aorg-server-linux-x64.tar.gz
6bdce86ea80e349844b81f99ea74d358b26c4fa33f58631fd5d615d1f3426d31  aorg-server-osx-arm64.tar.gz
ca9406ab8abde2b5a3c73010adc06073796d440794c08ca9d97a53e0d7f37aec  aorg-server-win-x64.zip
dc8953710a7aa0ed9e3315d59a6f153d1a3a7e6796120d052fad71d7022bc65d  aorg-win-x64.zip
"""

SCRIPT = Path(__file__).with_name("render_homebrew_formulae.py").resolve()


class RenderHomebrewFormulaeTests(unittest.TestCase):
    def test_normalize_version_strips_leading_v(self):
        self.assertEqual("0.1.0-preview.9", normalize_version("v0.1.0-preview.9"))
        self.assertEqual("0.1.0", normalize_version("0.1.0"))

    def test_parse_sha256sums_accepts_binary_marker(self):
        checksums = parse_sha256sums(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa *aorg-linux-x64.tar.gz\n"
        )
        self.assertEqual(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            checksums["aorg-linux-x64.tar.gz"],
        )

    def test_render_matches_release_archives_and_root_binaries(self):
        rendered = render_all("0.1.0-preview.9", parse_sha256sums(SAMPLE_SUMS))
        aorg = rendered["aorg.rb"]
        server = rendered["aorg-server.rb"]

        self.assertIn('class Aorg < Formula', aorg)
        self.assertIn('version "0.1.0-preview.9"', aorg)
        self.assertIn(
            'url "https://github.com/danielgerlag/auto-org/releases/download/v0.1.0-preview.9/aorg-osx-arm64.tar.gz"',
            aorg,
        )
        self.assertIn(
            'sha256 "d25adc8e134278abd2bf3a4140c309994db84fbed37491c40cdf0dde7e19519e"',
            aorg,
        )
        self.assertIn('bin.install "aorg"', aorg)
        self.assertNotIn("aorg-server-", aorg)

        self.assertIn("class AorgServer < Formula", server)
        self.assertIn(
            'url "https://github.com/danielgerlag/auto-org/releases/download/v0.1.0-preview.9/aorg-server-linux-x64.tar.gz"',
            server,
        )
        self.assertIn(
            'sha256 "c15f1a3ffe98dfac59c10a6f11358bfbeeb1a7659ea7fd70830c3269bf17b67c"',
            server,
        )
        self.assertIn('bin.install "aorg-server"', server)
        self.assertNotIn("aorg-osx-arm64.tar.gz", server)

        for rid in ("osx-arm64", "linux-arm64", "linux-x64"):
            self.assertIn(f"aorg-{rid}.tar.gz", aorg)
            self.assertIn(f"aorg-server-{rid}.tar.gz", server)
        for formula in (aorg, server):
            self.assertRegex(formula, r'on_macos do\n    url "[^"]+-osx-arm64\.tar\.gz"\n    sha256 "[0-9a-f]{64}"\n    depends_on arch: :arm64\n  end')
            self.assertNotIn("osx-x64", formula)

    def test_missing_archive_checksum_fails(self):
        checksums = parse_sha256sums(SAMPLE_SUMS)
        del checksums["aorg-linux-arm64.tar.gz"]
        with self.assertRaises(ValueError):
            render_all("0.1.0-preview.9", checksums)

    def test_compute_checksums_from_dist_dir(self):
        with tempfile.TemporaryDirectory() as tmp:
            dist = Path(tmp)
            payload = b"fake-archive"
            (dist / "aorg-linux-x64.tar.gz").write_bytes(payload)
            checksums = load_checksums(None, dist)
            self.assertEqual(64, len(checksums["aorg-linux-x64.tar.gz"]))

    def test_cli_dry_run_against_sample_sums(self):
        with tempfile.TemporaryDirectory() as tmp:
            sums = Path(tmp) / "SHA256SUMS.txt"
            sums.write_text(SAMPLE_SUMS, encoding="utf-8")
            result = subprocess.run(
                [
                    sys.executable,
                    str(SCRIPT),
                    "--version",
                    "0.1.0-preview.9",
                    "--sha256sums",
                    str(sums),
                    "--dry-run",
                ],
                check=False,
                capture_output=True,
                text=True,
            )
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertIn("===== aorg.rb =====", result.stdout)
            self.assertIn("===== aorg-server.rb =====", result.stdout)
            self.assertIn('bin.install "aorg"', result.stdout)
            self.assertIn('bin.install "aorg-server"', result.stdout)

            ruby = subprocess.run(["ruby", "-v"], capture_output=True)
            if ruby.returncode == 0:
                out_dir = Path(tmp) / "Formula"
                write = subprocess.run(
                    [
                        sys.executable,
                        str(SCRIPT),
                        "--version",
                        "0.1.0-preview.9",
                        "--sha256sums",
                        str(sums),
                        "--out-dir",
                        str(out_dir),
                    ],
                    check=False,
                    capture_output=True,
                    text=True,
                )
                self.assertEqual(0, write.returncode, write.stderr)
                for name in ("aorg.rb", "aorg-server.rb"):
                    syntax = subprocess.run(
                        ["ruby", "-c", str(out_dir / name)],
                        check=False,
                        capture_output=True,
                        text=True,
                    )
                    self.assertEqual(0, syntax.returncode, syntax.stderr)
                    self.assertIn("Syntax OK", syntax.stdout)


if __name__ == "__main__":
    unittest.main()
