#!/usr/bin/env python3
"""Unit tests for Scoop manifest updates."""
from __future__ import annotations

import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))

from update_scoop_manifests import (
    normalize_version,
    parse_sha256sums,
    update_bucket,
)

SAMPLE_SUMS = """\
B44C5E59CCDED392F7B006C95F38638AEE658FC70E3B1F136BCA152FE00030A9  aorg-win-x64.zip
7db71296d8ee9ebd987df2f9a7819482fd92d4435198e7d8e2a89b660cab9c1b  aorg-server-win-x64.zip
"""

SCRIPT = Path(__file__).with_name("update_scoop_manifests.py").resolve()


class UpdateScoopManifestsTests(unittest.TestCase):
    def test_normalize_version_strips_leading_v(self):
        self.assertEqual("0.1.0-preview.10", normalize_version("v0.1.0-preview.10"))

    def test_updates_existing_manifests_and_preserves_extra_fields(self):
        checksums = parse_sha256sums(SAMPLE_SUMS)
        with tempfile.TemporaryDirectory() as tmp:
            bucket = Path(tmp)
            manifest_dir = bucket / "bucket"
            manifest_dir.mkdir()
            (manifest_dir / "aorg.json").write_text(
                json.dumps(
                    {
                        "version": "0.0.1",
                        "description": "existing aorg manifest",
                        "homepage": "https://danielgerlag.github.io/auto-org/",
                        "license": "MIT",
                        "architecture": {
                            "64bit": {
                                "url": "https://example.invalid/old.zip",
                                "hash": "0" * 64,
                            }
                        },
                        "bin": "aorg.exe",
                        "notes": "keep-me",
                    },
                    indent=4,
                )
                + "\n",
                encoding="utf-8",
            )
            (manifest_dir / "aorg-server.json").write_text(
                json.dumps(
                    {
                        "version": "0.0.1",
                        "architecture": {"64bit": {"url": "https://example.invalid/old.zip", "hash": "1" * 64}},
                        "bin": "aorg-server.exe",
                    },
                    indent=4,
                )
                + "\n",
                encoding="utf-8",
            )

            update_bucket(bucket, "0.1.0-preview.10", checksums)

            aorg = json.loads((manifest_dir / "aorg.json").read_text(encoding="utf-8"))
            server = json.loads((manifest_dir / "aorg-server.json").read_text(encoding="utf-8"))
            self.assertEqual("0.1.0-preview.10", aorg["version"])
            self.assertEqual(
                "https://github.com/danielgerlag/auto-org/releases/download/v0.1.0-preview.10/aorg-win-x64.zip",
                aorg["architecture"]["64bit"]["url"],
            )
            self.assertEqual(
                "b44c5e59ccded392f7b006c95f38638aee658fc70e3b1f136bca152fe00030a9",
                aorg["architecture"]["64bit"]["hash"],
            )
            self.assertEqual("keep-me", aorg["notes"])
            self.assertEqual("existing aorg manifest", aorg["description"])
            self.assertEqual(
                "https://github.com/danielgerlag/auto-org/releases/download/v0.1.0-preview.10/aorg-server-win-x64.zip",
                server["architecture"]["64bit"]["url"],
            )
            self.assertEqual(
                "7db71296d8ee9ebd987df2f9a7819482fd92d4435198e7d8e2a89b660cab9c1b",
                server["architecture"]["64bit"]["hash"],
            )

    def test_creates_manifests_when_bucket_files_are_absent(self):
        checksums = parse_sha256sums(SAMPLE_SUMS)
        with tempfile.TemporaryDirectory() as tmp:
            bucket = Path(tmp)
            update_bucket(bucket, "0.1.0-preview.10", checksums)
            aorg = json.loads((bucket / "bucket" / "aorg.json").read_text(encoding="utf-8"))
            self.assertEqual("aorg.exe", aorg["bin"])
            self.assertEqual("MIT", aorg["license"])
            json.loads((bucket / "bucket" / "aorg-server.json").read_text(encoding="utf-8"))

    def test_cli_updates_bucket(self):
        with tempfile.TemporaryDirectory() as tmp:
            sums = Path(tmp) / "SHA256SUMS.txt"
            sums.write_text(SAMPLE_SUMS, encoding="utf-8")
            bucket = Path(tmp) / "scoop-bucket"
            result = subprocess.run(
                [
                    sys.executable,
                    str(SCRIPT),
                    "--version",
                    "v0.1.0-preview.10",
                    "--sha256sums",
                    str(sums),
                    "--bucket-dir",
                    str(bucket),
                ],
                check=False,
                capture_output=True,
                text=True,
            )
            self.assertEqual(0, result.returncode, result.stderr)
            parsed = json.loads((bucket / "bucket" / "aorg.json").read_text(encoding="utf-8"))
            self.assertEqual("0.1.0-preview.10", parsed["version"])


if __name__ == "__main__":
    unittest.main()
