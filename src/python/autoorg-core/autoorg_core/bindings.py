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


def _load_nearest_dotenv(start_dir: Path) -> dict[str, str]:
    cur = start_dir.resolve()
    while True:
        candidate = cur / ".env"
        if candidate.is_file():
            out: dict[str, str] = {}
            for raw in candidate.read_text(encoding="utf-8").splitlines():
                line = raw.strip()
                if not line or line.startswith("#"):
                    continue
                if line.startswith("export "):
                    line = line[7:].strip()
                if "=" not in line:
                    continue
                k, v = line.split("=", 1)
                k = k.strip()
                v = v.strip()
                if len(v) >= 2 and ((v[0] == '"' and v[-1] == '"') or (v[0] == "'" and v[-1] == "'")):
                    v = v[1:-1]
                if k:
                    out[k] = v
            return out
        if (cur / ".git").exists() or cur.parent == cur:
            break
        cur = cur.parent
    return {}


def _expand_env(obj: Any, fallback_env: dict[str, str] | None = None) -> Any:
    if isinstance(obj, str):
        if "${" not in obj:
            return obj

        def _repl(m: re.Match[str]) -> str:
            k = m.group(1)
            val = os.environ.get(k)
            if val:
                return val
            if fallback_env and k in fallback_env:
                return fallback_env[k]
            return m.group(0)

        return _ENV_RE.sub(_repl, obj)
    if isinstance(obj, dict):
        return {k: _expand_env(v, fallback_env) for k, v in obj.items()}
    if isinstance(obj, list):
        return [_expand_env(v, fallback_env) for v in obj]
    return obj


def load_bindings(path: str | Path) -> dict[str, Any]:
    p = Path(path).resolve()
    dotenv = _load_nearest_dotenv(p.parent)
    with open(p, "rb") as f:
        return _expand_env(tomllib.load(f), dotenv)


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

    # Phase 3: validate model tier & tool cost pricing fields (finite numbers >= 0) matching .NET BindingsConfig
    tiers = (bindings.get("models") or {}).get("tiers") or {}
    if isinstance(tiers, dict):
        for tname, tcfg in tiers.items():
            if not isinstance(tcfg, dict):
                continue
            for pkey in ("input_usd_per_1m", "output_usd_per_1m"):
                if tcfg.get(pkey) is not None:
                    pval = float(tcfg[pkey])
                    if not math.isfinite(pval) or pval < 0.0:
                        raise OrgBindingsValidationError(f"[models.tiers.{tname}].{pkey} must be a finite number >= 0 (got {pval}).")
            _validate_bedrock_tier(f"models.tiers.{tname}", tcfg, kind="model")
    judges = (bindings.get("judges") or {}).get("decision_tiers") or {}
    if isinstance(judges, dict):
        for tname, tcfg in judges.items():
            if isinstance(tcfg, dict):
                _validate_bedrock_tier(f"judges.decision_tiers.{tname}", tcfg, kind="judge")
    tools_cfg = bindings.get("tools") or {}
    if isinstance(tools_cfg, dict):
        for tname, tcfg in tools_cfg.items():
            if isinstance(tcfg, dict) and tcfg.get("cost_usd_per_call") is not None:
                cval = float(tcfg["cost_usd_per_call"])
                if not math.isfinite(cval) or cval < 0.0:
                    raise OrgBindingsValidationError(f"[tools.{tname}].cost_usd_per_call must be a finite number >= 0 (got {cval}).")

    return validate_tunables(bindings, bundle) if bundle is not None else {}


def _validate_bedrock_tier(section: str, cfg: dict[str, Any], *, kind: str) -> None:
    provider = str(cfg.get("provider") or "foundry").strip().lower()
    if provider != "bedrock":
        return
    deployment = str(cfg.get("deployment") or "").strip()
    if not deployment:
        raise OrgBindingsValidationError(
            f"[{section}] uses provider 'bedrock' and requires deployment set to a Bedrock model id or inference profile id."
        )
    if kind == "model":
        protocol = str(cfg.get("protocol") or "converse").strip().lower()
        if protocol != "converse":
            raise OrgBindingsValidationError(
                f"[{section}] uses provider 'bedrock', which only supports protocol 'converse' (got '{protocol}')."
            )
    else:
        mode = str(cfg.get("mode") or "constrained_token").strip().lower()
        if mode != "constrained_token":
            raise OrgBindingsValidationError(
                f"[{section}] uses provider 'bedrock', which only supports mode 'constrained_token' (got '{mode}'). "
                "Foundry modes 'calibrated_logprobs' and 'native_decisions' are not available on Bedrock."
            )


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
