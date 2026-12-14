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


def resolve_model_provider(tier_cfg: dict[str, Any] | None) -> str:
    """Which model vendor actually serves a tier.

    An omitted ``provider`` is Foundry. ``provider = "deepagents"`` selects the
    LangChain harness and uses ``backend_provider`` (also Foundry when omitted).
    Every other provider name is used as written, so a Bedrock summarizer tier
    does not inherit the calling agent's provider.
    """
    cfg = tier_cfg or {}
    provider = str(cfg.get("provider") or "foundry").strip().lower() or "foundry"
    if provider == "deepagents":
        return str(cfg.get("backend_provider") or "foundry").strip().lower() or "foundry"
    return provider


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
    tools_cfg = bindings.get("tools") or {}
    if isinstance(tools_cfg, dict):
        for tname, tcfg in tools_cfg.items():
            if isinstance(tcfg, dict) and tcfg.get("cost_usd_per_call") is not None:
                cval = float(tcfg["cost_usd_per_call"])
                if not math.isfinite(cval) or cval < 0.0:
                    raise OrgBindingsValidationError(f"[tools.{tname}].cost_usd_per_call must be a finite number >= 0 (got {cval}).")

    for key in SERVER_TIMEOUT_KEYS:
        server_timeout_sec(bindings, key)

    validate_ingress_bindings(bindings)

    return validate_tunables(bindings, bundle) if bundle is not None else {}


INGRESS_KEYS = ("max_inflight", "max_waiters_per_key")


def validate_ingress_bindings(bindings: dict[str, Any]) -> None:
    """`[ingress]` accepts only `max_inflight` and `max_waiters_per_key`, each an integer >= 0 (0 = unbounded),
    matching .NET `IngressBindingEntry` parsing."""
    if "ingress" not in bindings:
        return
    section = bindings["ingress"]
    if not isinstance(section, dict):
        raise OrgBindingsValidationError("[ingress] must be a table.")
    for key, raw in section.items():
        if key not in INGRESS_KEYS:
            raise OrgBindingsValidationError(f"Unknown key '{key}' in [ingress]. Expected 'max_inflight' or 'max_waiters_per_key'.")
        if isinstance(raw, bool) or not isinstance(raw, int) or raw < 0:
            raise OrgBindingsValidationError(f"[ingress].{key} must be an integer >= 0 (got '{raw}').")


SERVER_TIMEOUT_KEYS = ("cluster_forward_timeout_sec", "orleans_response_timeout_sec")


def server_timeout_sec(bindings: dict[str, Any], key: str, default: float | None = None) -> float | None:
    """A validated `[server]` timeout in seconds, matching .NET `ServerBindingEntry` parsing: absent returns
    `default`; present must be a finite number > 0."""
    raw = (bindings.get("server") or {}).get(key)
    if raw is None:
        return default
    try:
        value = float(raw) if not isinstance(raw, bool) else math.nan
    except (TypeError, ValueError):
        value = math.nan
    if not math.isfinite(value) or value <= 0.0:
        raise OrgBindingsValidationError(f"[server].{key} must be a finite number > 0 (got '{raw}').")
    return value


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
