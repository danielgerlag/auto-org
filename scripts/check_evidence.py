"""Validate the evidence bundle of a trusted CI build against an independent release policy."""
import argparse
from collections import Counter
import json
from pathlib import Path

from jsonschema import validate

SCHEMA = json.loads((Path(__file__).resolve().parents[1] / "docs/evidence.schema.json").read_text())
SIZES = (10, 8, 4, 5, 5, 6, 5, 4, 2, 3, 15, 7, 19, 12, 13)


def required(profile):
    if profile == "integration":
        return {"L1", "L2", "L3"}
    if profile in ("distributed", "interoperable"):
        return set(("D1", "D2", "D3") if profile == "distributed" else (f"I{i}" for i in range(1, 7)))
    if profile not in ("portable", "durable"):
        raise ValueError("Unsupported release policy")
    result = set()
    for i, size in enumerate(SIZES, 1):
        if profile == "durable" and i not in (4, 13):
            continue
        for n in range(size):
            suffix = ("1", "2", "2b", "3", "4")[n] if i == 7 else n + (i != 14)
            result.add(f"{i}.{suffix}")
    return result


def check(path, profile):
    manifest = json.loads(path.read_text())
    validate(manifest, SCHEMA)
    expected = required(profile)
    rows = manifest["checks"]
    if not (manifest["profile"] == profile and manifest["complete"] and manifest["certified"]
            and manifest["status"] == "passed" and len(rows) == len(expected)
            and {c["id"] for c in rows} == expected and all(c["status"] == "passed" for c in rows)
            and Counter(manifest["counts"]) == Counter(passed=len(expected))):
        raise ValueError("Incomplete, inconsistent or unsuccessful profile")
    for link in manifest["files"]:
        target = (path.parent / link).resolve()
        if not target.is_relative_to(path.parent.resolve()) or not target.is_file():
            raise ValueError("Missing or unsafe evidence link")
    report = json.loads((path.parent / "result.json").read_text())
    checks = [c for suite in report["suites"] for c in suite["checks"]]
    if not (report["certified"] and report["passed"] and not report["partial"]
            and report["protocolVersion"] == "4.0" and report["profile"] == profile
            and len(checks) == len(expected) and {c["id"] for c in checks if c["passed"] and not c["notRun"]} == expected):
        raise ValueError("Underlying checks disagree with manifest")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("manifest", type=Path)
    parser.add_argument("--profile", required=True)
    args = parser.parse_args()
    check(args.manifest, args.profile)
