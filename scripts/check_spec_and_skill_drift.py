#!/usr/bin/env python3
"""Zero-LLM drift checks keeping runtime-target-spec, libs/, and skills/ aligned with code."""
from __future__ import annotations

import argparse
from pathlib import Path
import re
import subprocess
import sys
import tomllib


ROOT = Path(__file__).resolve().parents[1]
DEFAULT_MAX_SKILL_LINES = 220


def resolve_aorg_cmd(root: Path) -> list[str]:
    """The CLI built from this checkout. An `aorg` on PATH may be another version, so it is never used."""
    builds = [
        dll for configuration in ("Debug", "Release")
        if (dll := root / f"src/core/AutoOrg.Cli/bin/{configuration}/net10.0/aorg.dll").exists()
    ]
    if not builds:
        raise RuntimeError(f"No aorg CLI is built in {root}. Run: dotnet build src/core/AutoOrg.Cli")
    return ["dotnet", str(max(builds, key=lambda dll: dll.stat().st_mtime))]


def check_runtime_target_spec(root: Path) -> list[str]:
    errors: list[str] = []
    spec_path = root / "docs/runtime-target-spec.md"
    spec_text = spec_path.read_text(encoding="utf-8")

    adapter_text = (root / "src/core/AutoOrg.Cli/DotNetRuntimeTckAdapter.cs").read_text(encoding="utf-8")
    op_switch = re.search(r"op switch\s*\{(.*?)\b_\s*=>", adapter_text, re.S)
    op_region = op_switch.group(1) if op_switch else adapter_text
    adapter_ops = sorted(set(re.findall(r'^\s+"([a-z][a-z0-9_]*)"\s*=>', op_region, re.MULTILINE)))
    for op in adapter_ops:
        if f"`{op}`" not in spec_text:
            errors.append(f"docs/runtime-target-spec.md is missing TCK protocol op `{op}` from DotNetRuntimeTckAdapter.cs")

    harness_text = (root / "src/core/AutoOrg.Verify/RuntimeCertificationHarness.cs").read_text(encoding="utf-8")
    suite_nums = sorted({int(m) for m in re.findall(r"RunSuite(\d+)[A-Za-z0-9_]*Async\(", harness_text)})
    if suite_nums:
        expected_suites = max(suite_nums)
        if f"all {expected_suites} suites" not in spec_text:
            errors.append(
                f"docs/runtime-target-spec.md does not state 'all {expected_suites} suites' matching RuntimeCertificationHarness.cs"
            )
    if adapter_ops and f"The {len(adapter_ops)} protocol operations" not in spec_text:
        errors.append(
            f"docs/runtime-target-spec.md does not state 'The {len(adapter_ops)} protocol operations' (found {len(adapter_ops)} in DotNetRuntimeTckAdapter.cs)"
        )

    bundle_text = (root / "src/core/AutoOrg.Core/OrgBundle.cs").read_text(encoding="utf-8")
    contract_prefixes = sorted(set(re.findall(r'contractCanonical\.Append\("([A-Z]+:)', bundle_text)))
    for prefix in contract_prefixes:
        if prefix not in spec_text:
            errors.append(f"docs/runtime-target-spec.md contractSha256 section is missing '{prefix}' from OrgBundle.cs")

    return errors


def check_implement_skill(root: Path) -> list[str]:
    errors: list[str] = []
    skill_text = (root / "skills/auto-org-implement/SKILL.md").read_text(encoding="utf-8")
    bindings_text = (root / "src/core/AutoOrg.Core/BindingsConfig.cs").read_text(encoding="utf-8")

    # Every compaction strategy validated by ParseCompactionProps must be documented in the skill.
    m = re.search(r'strategy is not \(([^)]+)\)', bindings_text)
    if m:
        strategies = re.findall(r'"([a-z_]+)"', m.group(1))
        for strat in strategies:
            if strat not in skill_text:
                errors.append(f"skills/auto-org-implement/SKILL.md is missing compaction strategy '{strat}' from BindingsConfig.cs")

    required_sections = (
        "[foundry]", "[bedrock]", "[vertex]", "[openrouter]", "[copilot]",
        "[actors]", "[memories.*]", "[threads]", "[files]", "[sandboxes]",
        "[ingress]", "[delivery]", "[mcp_server]", "[tunables]", "[telemetry]", "[shadow]",
    )
    for section in required_sections:
        if section not in skill_text:
            errors.append(f"skills/auto-org-implement/SKILL.md is missing binding section '{section}'")

    return errors


def check_skill_hygiene(root: Path, max_lines: int = DEFAULT_MAX_SKILL_LINES) -> list[str]:
    errors: list[str] = []
    for skill_file in sorted((root / "skills").glob("*/SKILL.md")):
        text = skill_file.read_text(encoding="utf-8")
        lines = text.splitlines()
        rel = skill_file.relative_to(root).as_posix()
        if not text.startswith("---\n") or "\n---\n" not in text[4:]:
            errors.append(f"{rel} is missing YAML frontmatter")
        else:
            fm = text[4:text.index("\n---\n", 4)]
            for key in ("name:", "description:"):
                if not re.search(rf"^{key}\s+\S+", fm, re.MULTILINE):
                    errors.append(f"{rel} frontmatter is missing '{key}'")
        if len(lines) > max_lines:
            errors.append(f"{rel} has {len(lines)} lines, exceeding cap of {max_lines} lines")

    author_skill = root / "skills/auto-org-author/SKILL.md"
    vscode_skill = root / "editors/vscode-aorg/aorg-author-skill.md"
    if author_skill.exists() and vscode_skill.exists():
        if author_skill.read_bytes() != vscode_skill.read_bytes():
            errors.append(
                "editors/vscode-aorg/aorg-author-skill.md is out of sync with skills/auto-org-author/SKILL.md"
            )
    return errors


def check_libs(root: Path, aorg_cmd: list[str] | None = None, check_fmt: bool = True) -> list[str]:
    errors: list[str] = []
    libs_dir = root / "libs"
    if not libs_dir.exists():
        return errors

    for toml_path in sorted(libs_dir.glob("*/*.toml")):
        try:
            tomllib.loads(toml_path.read_text(encoding="utf-8"))
        except tomllib.TOMLDecodeError as exc:
            errors.append(f"{toml_path.relative_to(root).as_posix()}: invalid TOML: {exc}")

    if check_fmt:
        cmd_prefix = aorg_cmd or resolve_aorg_cmd(root)
        for aorg_path in sorted(libs_dir.glob("*/*.aorg")):
            proc = subprocess.run(
                cmd_prefix + ["fmt", str(aorg_path), "--check"],
                cwd=root, text=True, capture_output=True,
            )
            if proc.returncode != 0:
                detail = (proc.stdout + proc.stderr).strip()
                errors.append(f"{aorg_path.relative_to(root).as_posix()}: aorg fmt --check failed: {detail}")

    return errors


def run_all_checks(root: Path, *, max_skill_lines: int = DEFAULT_MAX_SKILL_LINES, check_fmt: bool = True) -> list[str]:
    errors: list[str] = []
    errors.extend(check_runtime_target_spec(root))
    errors.extend(check_implement_skill(root))
    errors.extend(check_skill_hygiene(root, max_lines=max_skill_lines))
    errors.extend(check_libs(root, check_fmt=check_fmt))
    return errors


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--max-skill-lines", type=int, default=DEFAULT_MAX_SKILL_LINES)
    parser.add_argument("--skip-fmt", action="store_true", help="Skip calling `aorg fmt --check` on libs/")
    args = parser.parse_args()

    errors = run_all_checks(ROOT, max_skill_lines=args.max_skill_lines, check_fmt=not args.skip_fmt)
    if errors:
        for err in errors:
            print(f"[DRIFT] {err}", file=sys.stderr)
        return 1
    print("[OK] Runtime target spec, skills/, and libs/ drift checks passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
