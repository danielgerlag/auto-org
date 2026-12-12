"""Declarative `aorg.<env>.toml` bindings loader + tunable interval validator (Python 3.11+ stdlib `tomllib`)."""
from __future__ import annotations

import math
import os
from pathlib import Path
import re
import tomllib
from typing import Any


class OrgBindingsValidationError(ValueError):
    pass


_ENV_RE = re.compile(r"\$\{([A-Za-z_][A-Za-z0-9_]*)\}")


def _expand_env(obj: Any) -> Any:
    if isinstance(obj, str):
        if "${" not in obj:
            return obj
        return _ENV_RE.sub(lambda m: os.environ.get(m.group(1), m.group(0)), obj)
    if isinstance(obj, dict):
        return {k: _expand_env(v) for k, v in obj.items()}
    if isinstance(obj, list):
        return [_expand_env(v) for v in obj]
    return obj


def load_bindings(path: str | Path) -> dict[str, Any]:
    with open(path, "rb") as f:
        return _expand_env(tomllib.load(f))


def extract_tunable_bounds(bundle: dict[str, Any]) -> dict[str, tuple[float, float]]:
    bounds: dict[str, tuple[float, float]] = {}

    def scan(expr: dict[str, Any], dec_name: str, counter: list[int]) -> None:
        k = expr["$type"]
        if k == "tunable":
            bounds[f"{dec_name}#{counter[0]}"] = (float(expr["minVal"]), float(expr["maxVal"]))
            counter[0] += 1
        elif k == "unary":
            scan(expr["operand"], dec_name, counter)
        elif k == "binary":
            scan(expr["left"], dec_name, counter)
            scan(expr["right"], dec_name, counter)
        elif k == "call":
            for a in expr["args"]:
                scan(a, dec_name, counter)

    for dec in bundle["ir"]["decisions"]:
        c = [0]
        for row in dec["rows"]:
            scan(row["condition"], dec["name"], c)
            scan(row["result"], dec["name"], c)
    return bounds


def validate_tunables(bindings: dict[str, Any], bundle: dict[str, Any]) -> dict[str, float]:
    overrides = bindings.get("tunables", {})
    bounds = extract_tunable_bounds(bundle)
    validated: dict[str, float] = {}
    for k, val in overrides.items():
        if k not in bounds:
            raise OrgBindingsValidationError(f"Unknown tunable override '{k}'")
        lo, hi = bounds[k]
        fval = float(val)
        if not math.isfinite(fval) or fval < lo or fval > hi:
            raise OrgBindingsValidationError(f"Tunable '{k}={fval}' outside proven finite range [{lo}..{hi}]")
        validated[k] = fval
    return validated


def validate_bindings_config(bindings: dict[str, Any], bundle: dict[str, Any] | None = None) -> dict[str, float]:
    """Eagerly validate TOML binding sections matching `.NET` `OrgBindingsLoader` rules."""
    th = bindings.get("threads") or {}
    if th.get("ttl_hours") is not None:
        ttl = float(th["ttl_hours"])
        if not math.isfinite(ttl) or ttl <= 0.0:
            raise OrgBindingsValidationError(f"[threads].ttl_hours must be a finite number > 0 (got {ttl}).")

    sh = bindings.get("shadow") or {}
    if sh.get("sample_rate") is not None:
        sr = float(sh["sample_rate"])
        if not math.isfinite(sr) or sr < 0.0 or sr > 1.0:
            raise OrgBindingsValidationError(f"[shadow].sample_rate must be a finite number in [0.0, 1.0] (got {sr}).")

    for section_name, comp in _iter_compaction_sections(bindings):
        strategy = str(comp.get("strategy", "sliding_window")).strip().lower()
        if strategy not in ("none", "sliding_window", "summarize"):
            raise OrgBindingsValidationError(f"[{section_name}].strategy '{strategy}' is invalid (expected none|sliding_window|summarize).")
        if comp.get("trigger_tokens") is not None and int(comp["trigger_tokens"]) <= 0:
            raise OrgBindingsValidationError(f"[{section_name}].trigger_tokens must be > 0.")
        if comp.get("trigger_ratio") is not None:
            tr = float(comp["trigger_ratio"])
            if not math.isfinite(tr) or tr <= 0.0 or tr > 1.0:
                raise OrgBindingsValidationError(f"[{section_name}].trigger_ratio must be in (0.0, 1.0].")
        if comp.get("keep_recent_turns") is not None and int(comp["keep_recent_turns"]) < 0:
            raise OrgBindingsValidationError(f"[{section_name}].keep_recent_turns must be >= 0.")

    return validate_tunables(bindings, bundle) if bundle is not None else {}


def _iter_compaction_sections(bindings: dict[str, Any]) -> list[tuple[str, dict[str, Any]]]:
    out: list[tuple[str, dict[str, Any]]] = []
    tc = (bindings.get("threads") or {}).get("compaction")
    if isinstance(tc, dict):
        out.append(("threads.compaction", tc))
    agents = bindings.get("agents") or {}
    if isinstance(agents, dict):
        for ag_name, ag_cfg in agents.items():
            if isinstance(ag_cfg, dict) and isinstance(ag_cfg.get("compaction"), dict):
                out.append((f"agents.{ag_name}.compaction", ag_cfg["compaction"]))
    return out
