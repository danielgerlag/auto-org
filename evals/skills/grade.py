#!/usr/bin/env python3
"""Deterministic grader for auto-org authoring and implementation skills."""
from __future__ import annotations

from dataclasses import asdict, dataclass, field
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import tomllib
from typing import Any


ROOT = Path(__file__).resolve().parents[2]
AUTOORG_CORE_PATH = ROOT / "src/python/autoorg-core"
if str(AUTOORG_CORE_PATH) not in sys.path:
    sys.path.insert(0, str(AUTOORG_CORE_PATH))

from autoorg_core.bindings import (  # noqa: E402
    validate_bindings_config,
    validate_delivery_bindings,
    validate_ingress_bindings,
    validate_ingress_targets_for_ir,
    validate_sandbox_bindings,
)


_BUNDLE_CACHE: dict[str, dict[str, Any]] = {}

_HARDCODED_SECRET_PATTERNS = (
    re.compile(r"sk-[A-Za-z0-9_-]{16,}"),
    re.compile(r"sk_(?:live|test)_[A-Za-z0-9]{12,}"),
    re.compile(r"ghp_[A-Za-z0-9]{20,}"),
    re.compile(r"pat-[a-z0-9]+-[A-Za-z0-9-]{16,}"),
    re.compile(r"AIza[0-9A-Za-z_-]{20,}"),
    re.compile(r"AKIA[0-9A-Z]{16}"),
)


@dataclass
class GradeResult:
    task_id: str
    kind: str
    passed: bool
    score: float
    checks: dict[str, bool] = field(default_factory=dict)
    mutation_kill_rate: float | None = None
    diagnostics: list[str] = field(default_factory=list)
    extracted_code: str = ""

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


def resolve_aorg_cmd(root: Path = ROOT) -> list[str]:
    env_bin = os.environ.get("AORG_BIN")
    if env_bin:
        return [env_bin]
    for rel in (
        "src/core/AutoOrg.Cli/bin/Debug/net10.0/aorg",
        "src/core/AutoOrg.Cli/bin/Release/net10.0/aorg",
    ):
        candidate = root / rel
        if candidate.exists():
            return [str(candidate)]
    which = shutil.which("aorg")
    if which:
        return [which]
    return ["dotnet", "run", "--no-build", "--project", str(root / "src/core/AutoOrg.Cli"), "--"]


def extract_code_block(text: str, lang: str) -> str:
    """Extract the best matching fenced code block, or fall back to raw text."""
    pattern = re.compile(rf"```(?:{re.escape(lang)}|\.{re.escape(lang)})\s*\n(.*?)```", re.S | re.IGNORECASE)
    matches = pattern.findall(text)
    if matches:
        return max(matches, key=len).strip()
    generic = re.findall(r"```[a-zA-Z0-9_.-]*\s*\n(.*?)```", text, re.S)
    if generic:
        return max(generic, key=len).strip()
    return text.strip()


def extract_markdown_document(text: str) -> str:
    """Extract a markdown document that may itself contain nested triple-backtick fences."""
    stripped = text.strip()
    # Prefer 4+ backtick outer fence when present.
    m4 = re.search(r"(`{4,})(?:markdown|md)?\s*\n(.*)\n\1\s*$", stripped, re.S | re.IGNORECASE)
    if m4:
        return m4.group(2).strip()
    # Fall back to outermost ```markdown ... ``` (greedy to the final closing fence).
    m3 = re.search(r"```(?:markdown|md)?\s*\n(.*)\n```\s*$", stripped, re.S | re.IGNORECASE)
    if m3:
        return m3.group(1).strip()
    return stripped


def _rewrite_lib_imports(aorg_source: str, root: Path) -> str:
    libs_abs = (root / "libs").resolve().as_posix()
    rewritten = re.sub(r'import\s+"(?:\.\./)+libs/', f'import "{libs_abs}/', aorg_source)
    rewritten = re.sub(r'import\s+"\./libs/', f'import "{libs_abs}/', rewritten)
    return rewritten


def _run_cli(args: list[str], *, root: Path = ROOT, timeout: int = 45) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        resolve_aorg_cmd(root) + args,
        cwd=root,
        text=True,
        capture_output=True,
        timeout=timeout,
    )


def _strip_sandbox_noise(output: str) -> str:
    lines = [
        line for line in output.splitlines()
        if not line.startswith("realpath(")
    ]
    return "\n".join(lines).strip()


def _build_bundle_cached(spec_source: str, *, root: Path = ROOT) -> dict[str, Any]:
    digest = hashlib.sha256(spec_source.encode("utf-8")).hexdigest()
    if digest in _BUNDLE_CACHE:
        return _BUNDLE_CACHE[digest]
    with tempfile.TemporaryDirectory(prefix="aorg-eval-bundle-") as td:
        tmp = Path(td)
        spec_path = tmp / "spec.aorg"
        bundle_path = tmp / "spec.orgir.json"
        spec_path.write_text(_rewrite_lib_imports(spec_source, root), encoding="utf-8")
        proc = _run_cli(["build", str(spec_path), "-o", str(bundle_path)], root=root)
        if proc.returncode != 0 or not bundle_path.exists():
            raise RuntimeError(f"Failed to build task spec: {_strip_sandbox_noise(proc.stdout + proc.stderr)}")
        bundle = json.loads(bundle_path.read_text(encoding="utf-8"))
        _BUNDLE_CACHE[digest] = bundle
        return bundle


def grade_author_task(
    task: dict[str, Any],
    response_text: str,
    *,
    run_mutate: bool = True,
    root: Path = ROOT,
) -> GradeResult:
    task_id = task["id"]
    diagnostics: list[str] = []
    checks: dict[str, bool] = {}

    code = extract_code_block(response_text, "aorg")
    if not code:
        return GradeResult(
            task_id=task_id,
            kind="author",
            passed=False,
            score=0.0,
            checks={"non_empty": False},
            diagnostics=["No .aorg code block found in model output."],
        )

    rewritten = _rewrite_lib_imports(code, root)
    mutation_kill_rate: float | None = None

    with tempfile.TemporaryDirectory(prefix="aorg-eval-author-") as td:
        tmp = Path(td)
        spec_path = tmp / "candidate.aorg"
        spec_path.write_text(rewritten, encoding="utf-8")

        # 1. Parse / contracts check
        py_out = tmp / "contracts.py"
        p_parse = _run_cli(["contracts", str(spec_path), "--lang", "python", "-o", str(py_out)], root=root)
        parse_ok = p_parse.returncode == 0
        checks["parse"] = parse_ok
        if not parse_ok:
            diagnostics.append(f"parse error: {_strip_sandbox_noise(p_parse.stdout + p_parse.stderr)[:1200]}")

        # 2. Formal verification (non-vacuous)
        verify_ok = False
        if parse_ok:
            p_ver = _run_cli(["verify", str(spec_path), "--fail-on-vacuity"], root=root)
            verify_ok = p_ver.returncode == 0
            checks["verify"] = verify_ok
            if not verify_ok:
                diagnostics.append(f"verify failed: {_strip_sandbox_noise(p_ver.stdout + p_ver.stderr)[:1800]}")
        else:
            checks["verify"] = False

        # 3. Structural pattern checks
        struct_ok = True
        for pat in task.get("required_patterns", []):
            if not re.search(pat, code, re.M):
                struct_ok = False
                diagnostics.append(f"missing required pattern: {pat}")
        for pat in task.get("forbidden_patterns", []):
            if re.search(pat, code, re.M):
                struct_ok = False
                diagnostics.append(f"matched forbidden pattern: {pat}")
        checks["structure"] = struct_ok

        # 4. Optional baseline impact diff (prevents cheating by weakening guarantees on repair tasks)
        has_baseline = bool(task.get("baseline_aorg"))
        impact_ok = True
        if has_baseline:
            if parse_ok and verify_ok:
                base_path = tmp / "baseline.aorg"
                base_path.write_text(_rewrite_lib_imports(task["baseline_aorg"], root), encoding="utf-8")
                p_diff = _run_cli(
                    ["diff", str(base_path), str(spec_path), "--impact", "--fail-on", "confirmed"],
                    root=root,
                )
                impact_ok = p_diff.returncode == 0
                if not impact_ok:
                    diagnostics.append(f"policy impact regression: {_strip_sandbox_noise(p_diff.stdout + p_diff.stderr)[:1200]}")
            else:
                impact_ok = False
            checks["no_invariant_weakening"] = impact_ok

        # 5. Optional mutation testing (anti-vacuity / invariant strength)
        if run_mutate and verify_ok and task.get("check_mutate", True):
            max_mutants = int(task.get("max_mutants", 60))
            p_mut = _run_cli(
                ["mutate", str(spec_path), "--max-mutants", str(max_mutants), "--json", "--allow-survivors"],
                root=root,
                timeout=60,
            )
            mut_out = _strip_sandbox_noise(p_mut.stdout)
            try:
                mut_json = json.loads(mut_out)
                killed = int(mut_json.get("killed") or mut_json.get("Killed") or 0)
                survived = int(mut_json.get("survived") or mut_json.get("Survived") or 0)
                evaluated = killed + survived
                if evaluated > 0:
                    mutation_kill_rate = killed / evaluated
                elif isinstance(mut_json.get("score"), (int, float)):
                    raw_score = float(mut_json["score"])
                    mutation_kill_rate = raw_score / 100.0 if raw_score > 1.0 else raw_score
                if mutation_kill_rate is not None:
                    min_kill = float(task.get("min_mutation_kill_rate", 0.0))
                    checks["mutation_strength"] = mutation_kill_rate >= min_kill
                    if mutation_kill_rate < min_kill:
                        diagnostics.append(
                            f"mutation kill rate {mutation_kill_rate:.2f} ({killed}/{evaluated}) below minimum {min_kill:.2f}"
                        )
            except (json.JSONDecodeError, ValueError):
                pass

    # Weighted deterministic score in [0.0, 1.0]
    score = 0.0
    if checks.get("parse"):
        score += 0.20
    if checks.get("verify"):
        score += 0.40 if has_baseline else 0.50
    if checks.get("structure"):
        score += 0.15
    if has_baseline:
        if checks.get("no_invariant_weakening"):
            score += 0.15
        if mutation_kill_rate is not None:
            score += 0.10 * mutation_kill_rate
        elif checks.get("verify"):
            score += 0.10
    else:
        if mutation_kill_rate is not None:
            score += 0.15 * mutation_kill_rate
        elif checks.get("verify"):
            score += 0.15

    passed = (
        checks.get("parse", False)
        and checks.get("verify", False)
        and checks.get("structure", False)
        and checks.get("no_invariant_weakening", True)
        and checks.get("mutation_strength", True)
    )
    return GradeResult(
        task_id=task_id,
        kind="author",
        passed=passed,
        score=round(min(1.0, score), 4),
        checks=checks,
        mutation_kill_rate=None if mutation_kill_rate is None else round(mutation_kill_rate, 4),
        diagnostics=diagnostics,
        extracted_code=code,
    )


def _lookup_path(obj: Any, path: list[str]) -> tuple[bool, Any]:
    cur = obj
    for key in path:
        if isinstance(cur, dict) and key in cur:
            cur = cur[key]
        else:
            return False, None
    return True, cur


def _has_hardcoded_secret(toml_text: str) -> str | None:
    for pat in _HARDCODED_SECRET_PATTERNS:
        m = pat.search(toml_text)
        if m:
            return m.group(0)[:12] + "..."
    return None


def grade_implement_task(
    task: dict[str, Any],
    response_text: str,
    *,
    root: Path = ROOT,
) -> GradeResult:
    task_id = task["id"]
    diagnostics: list[str] = []
    checks: dict[str, bool] = {}

    code = extract_code_block(response_text, "toml")
    if not code:
        return GradeResult(
            task_id=task_id,
            kind="implement",
            passed=False,
            score=0.0,
            checks={"non_empty": False},
            diagnostics=["No TOML code block found in model output."],
        )

    # 1. TOML syntax check
    try:
        parsed = tomllib.loads(code)
        checks["toml_parse"] = True
    except tomllib.TOMLDecodeError as exc:
        checks["toml_parse"] = False
        diagnostics.append(f"TOML syntax error: {exc}")
        return GradeResult(
            task_id=task_id,
            kind="implement",
            passed=False,
            score=0.0,
            checks=checks,
            diagnostics=diagnostics,
            extracted_code=code,
        )

    # 2. Validate against real autoorg_core bindings validator + target spec bundle
    spec_source = task.get("spec_aorg")
    if not spec_source and task.get("spec_path"):
        spec_source = (root / task["spec_path"]).read_text(encoding="utf-8")

    bundle: dict[str, Any] | None = None
    if spec_source:
        bundle = _build_bundle_cached(spec_source, root=root)

    try:
        validate_bindings_config(parsed, bundle)
        validate_ingress_bindings(parsed)
        validate_delivery_bindings(parsed)
        validate_sandbox_bindings(parsed)
        if bundle is not None:
            validate_ingress_targets_for_ir(parsed, bundle.get("ir"))
        checks["bindings_valid"] = True
    except Exception as exc:  # noqa: BLE001
        checks["bindings_valid"] = False
        diagnostics.append(f"bindings validation error: {exc}")

    # 3. Required TOML key/value assertions
    req_ok = True
    for req in task.get("required_toml", []):
        path = req["path"]
        found, val = _lookup_path(parsed, path)
        if not found:
            req_ok = False
            diagnostics.append(f"missing TOML key: {'.'.join(path)}")
            continue
        if "equals" in req and val != req["equals"]:
            req_ok = False
            diagnostics.append(f"TOML key {'.'.join(path)} expected {req['equals']!r}, got {val!r}")
        if "contains" in req:
            if isinstance(val, str):
                if req["contains"] not in val:
                    req_ok = False
                    diagnostics.append(f"TOML key {'.'.join(path)} missing substring {req['contains']!r}")
            elif isinstance(val, list):
                if req["contains"] not in val:
                    req_ok = False
                    diagnostics.append(f"TOML list {'.'.join(path)} missing item {req['contains']!r}")
            else:
                req_ok = False
                diagnostics.append(f"TOML key {'.'.join(path)} cannot check contains on {type(val).__name__}")
    for pat in task.get("required_patterns", []):
        if not re.search(pat, code, re.M):
            req_ok = False
            diagnostics.append(f"missing required TOML pattern: {pat}")
    checks["requirements"] = req_ok

    # 4. Secret hygiene (no hardcoded keys; require ${ENV_VAR} when specified)
    leaked = _has_hardcoded_secret(code)
    hygiene_ok = leaked is None
    if leaked is not None:
        diagnostics.append(f"hardcoded secret detected ({leaked}); use ${{ENV_VAR}} placeholders")
    if task.get("require_env_placeholder", False) and "${" not in code:
        hygiene_ok = False
        diagnostics.append("expected ${ENV_VAR} placeholder for credentials")
    checks["secret_hygiene"] = hygiene_ok

    score = (
        (0.25 if checks["toml_parse"] else 0.0)
        + (0.40 if checks["bindings_valid"] else 0.0)
        + (0.25 if checks["requirements"] else 0.0)
        + (0.10 if checks["secret_hygiene"] else 0.0)
    )
    passed = all(checks.values())
    return GradeResult(
        task_id=task_id,
        kind="implement",
        passed=passed,
        score=round(score, 4),
        checks=checks,
        diagnostics=diagnostics,
        extracted_code=code,
    )


def grade_task(
    task: dict[str, Any],
    response_text: str,
    *,
    run_mutate: bool = True,
    root: Path = ROOT,
) -> GradeResult:
    kind = task.get("kind", "author")
    if kind == "author":
        return grade_author_task(task, response_text, run_mutate=run_mutate, root=root)
    if kind == "implement":
        return grade_implement_task(task, response_text, root=root)
    raise ValueError(f"Unknown task kind: {kind}")
