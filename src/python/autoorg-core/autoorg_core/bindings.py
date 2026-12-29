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


VALID_COMPACTION_STRATEGIES = frozenset({"none", "sliding_window", "summarize", "prune_tools"})


def parse_compaction_binding(raw: dict[str, Any], section: str) -> dict[str, Any]:
    strategy = str(raw.get("strategy", "none")).strip().lower()
    if strategy not in VALID_COMPACTION_STRATEGIES:
        raise OrgBindingsValidationError(
            f"[{section}].strategy '{strategy}' is invalid "
            "(expected none|sliding_window|summarize|prune_tools)."
        )

    trigger_tokens = int(raw.get("trigger_tokens", 60_000))
    if trigger_tokens <= 0:
        raise OrgBindingsValidationError(f"[{section}].trigger_tokens must be > 0 (got {trigger_tokens}).")

    trigger_ratio = float(raw.get("trigger_ratio", 0.80))
    if not math.isfinite(trigger_ratio) or trigger_ratio <= 0.0 or trigger_ratio > 1.0:
        raise OrgBindingsValidationError(f"[{section}].trigger_ratio must be in (0.0, 1.0] (got {trigger_ratio}).")

    keep_last_turns = int(raw.get("keep_last_turns", 6))
    if keep_last_turns < 1:
        raise OrgBindingsValidationError(f"[{section}].keep_last_turns must be >= 1 (got {keep_last_turns}).")

    max_tool_result_chars: int | None = None
    if raw.get("max_tool_result_chars") is not None:
        max_tool_result_chars = int(raw["max_tool_result_chars"])
        if max_tool_result_chars <= 0:
            raise OrgBindingsValidationError(
                f"[{section}].max_tool_result_chars must be > 0 (got {max_tool_result_chars})."
            )

    return {
        "strategy": strategy,
        "trigger_tokens": trigger_tokens,
        "trigger_ratio": trigger_ratio,
        "keep_last_turns": keep_last_turns,
        "summarizer_tier": raw.get("summarizer_tier"),
        "max_tool_result_chars": max_tool_result_chars,
    }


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


_MODEL_TIER_FALLBACKS = ("*", "default", "default-llm")
_DECISION_TIER_FALLBACKS = ("*", "default", "default-judge")


def resolve_model_tier(
    model_tiers: dict[str, dict[str, Any]] | None,
    tier_name: str | None,
) -> dict[str, Any] | None:
    """Resolve a model tier by exact name, then '*', 'default', or 'default-llm'."""
    if not isinstance(model_tiers, dict):
        return None
    if tier_name and tier_name in model_tiers:
        return model_tiers[tier_name]
    for fb in _MODEL_TIER_FALLBACKS:
        if fb in model_tiers:
            return model_tiers[fb]
    return None


def require_model_tier(
    model_tiers: dict[str, dict[str, Any]] | None,
    tier_name: str,
) -> dict[str, Any]:
    cfg = resolve_model_tier(model_tiers, tier_name)
    if cfg is None:
        raise KeyError(f"Missing ModelTier binding for '{tier_name}'.")
    return cfg


def resolve_decision_tier(
    decision_tiers: dict[str, dict[str, Any]] | None,
    tier_name: str | None,
) -> dict[str, Any] | None:
    """Resolve a decision tier by exact name, then '*', 'default', or 'default-judge'."""
    if not isinstance(decision_tiers, dict):
        return None
    if tier_name and tier_name in decision_tiers:
        return decision_tiers[tier_name]
    for fb in _DECISION_TIER_FALLBACKS:
        if fb in decision_tiers:
            return decision_tiers[fb]
    return None


def require_decision_tier(
    decision_tiers: dict[str, dict[str, Any]] | None,
    tier_name: str,
) -> dict[str, Any]:
    cfg = resolve_decision_tier(decision_tiers, tier_name)
    if cfg is None:
        raise KeyError(f"Missing DecisionTier binding for '{tier_name}'.")
    return cfg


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
    if bindings.get("events"):
        raise OrgBindingsValidationError(
            f"[events.{next(iter(bindings['events']))}] works only in organizations created from an AI app "
            "(aorg-server --profile desktop or hosted). Nothing listens to it here."
        )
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
        parse_compaction_binding(comp, section_name)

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

    files_cfg = bindings.get("files")
    if files_cfg is not None:
        if not isinstance(files_cfg, dict):
            raise OrgBindingsValidationError("[files] must be a table.")
        backend = str(files_cfg.get("backend", "in_memory")).strip()
        if not backend:
            raise OrgBindingsValidationError("[files].backend cannot be empty.")
        for key in ("max_bytes", "max_model_bytes"):
            if files_cfg.get(key) is not None:
                raw = files_cfg[key]
                if isinstance(raw, bool) or not isinstance(raw, int) or raw <= 0:
                    raise OrgBindingsValidationError(f"[files].{key} must be an integer > 0 (got '{raw}').")
        if files_cfg.get("ttl_hours") is not None:
            ttl = float(files_cfg["ttl_hours"])
            if not math.isfinite(ttl) or ttl <= 0.0:
                raise OrgBindingsValidationError(f"[files].ttl_hours must be > 0 (got {ttl}).")
        if files_cfg.get("allowed_media_types") is not None:
            amt = files_cfg["allowed_media_types"]
            if not isinstance(amt, list) or not all(isinstance(x, str) and x.strip() for x in amt):
                raise OrgBindingsValidationError("[files].allowed_media_types must be an array of non-empty MIME strings.")

    validate_ingress_bindings(bindings)
    validate_delivery_bindings(bindings)
    validate_sandbox_bindings(bindings)
    if bundle is not None:
        ir = bundle.get("ir") if isinstance(bundle, dict) else None
        validate_ingress_targets_for_ir(bindings, ir)
        validate_tool_sandbox_for_ir(bindings, ir)

    return validate_tunables(bindings, bundle) if bundle is not None else {}


INGRESS_KEYS = (
    "max_inflight", "max_waiters_per_key", "inbox", "mode", "sync_wait_sec", "max_prefer_wait_sec", "lane_release",
    "max_lane_depth", "max_depth", "dispatch_concurrency", "cascade_concurrency", "lease_sec", "max_attempts",
    "retry_backoff_sec", "on_poison", "dedup_retention_hours", "dead_retention_hours", "require_idempotency_key",
    "accept_while_paused", "exact_depth",
)
_INGRESS_INTS = {"max_inflight": 0, "max_waiters_per_key": 0, "max_lane_depth": 1, "max_depth": 1,
                 "dispatch_concurrency": 1, "cascade_concurrency": 1, "max_attempts": 1}
_INGRESS_SECONDS = {"sync_wait_sec": False, "max_prefer_wait_sec": False, "lease_sec": True,
                    "dedup_retention_hours": True, "dead_retention_hours": True}
_INGRESS_CHOICES = {"inbox": ("off", "on", "auto"), "mode": ("sync", "async"), "lane_release": ("handoff", "completed"),
                    "on_poison": ("skip", "block_lane")}


def _is_number(raw: Any) -> bool:
    return isinstance(raw, (int, float)) and not isinstance(raw, bool) and math.isfinite(raw)


def validate_ingress_bindings(bindings: dict[str, Any]) -> None:
    """`[ingress]` and `[ingress.targets.<Target>]`, matching .NET `IngressBindingEntry` parsing: synchronous-path
    limits (`max_inflight`, `max_waiters_per_key`; 0 = unbounded) and the durable inbox keys (`inbox` defaults to
    `"auto"`: the inbox is on and its store follows `[actors]`; `"off"` is the synchronous path)."""
    if "ingress" not in bindings:
        return
    section = bindings["ingress"]
    if not isinstance(section, dict):
        raise OrgBindingsValidationError("[ingress] must be a table.")
    for key, raw in section.items():
        if key == "targets":
            _validate_ingress_targets(raw)
        elif key not in INGRESS_KEYS:
            raise OrgBindingsValidationError(f"Unknown key '{key}' in [ingress]. Expected one of: {', '.join(INGRESS_KEYS)}.")
        elif key in _INGRESS_INTS:
            low = _INGRESS_INTS[key]
            if isinstance(raw, bool) or not isinstance(raw, int) or raw < low:
                raise OrgBindingsValidationError(f"[ingress].{key} must be an integer >= {low} (got '{raw}').")
        elif key in _INGRESS_SECONDS:
            positive = _INGRESS_SECONDS[key]
            if not _is_number(raw) or raw < 0 or (positive and raw == 0):
                raise OrgBindingsValidationError(f"[ingress].{key} must be a finite number {'>' if positive else '>='} 0 (got '{raw}').")
        elif key in _INGRESS_CHOICES:
            allowed = _INGRESS_CHOICES[key]
            if not isinstance(raw, str) or raw.strip() not in allowed:
                raise OrgBindingsValidationError(
                    f"[ingress].{key} must be one of {', '.join(f'{chr(34)}{a}{chr(34)}' for a in allowed)} (got {raw!r}).")
        elif key == "retry_backoff_sec":
            if (not isinstance(raw, list) or len(raw) != 2 or not all(_is_number(v) for v in raw)
                    or raw[0] < 0 or raw[1] < raw[0]):
                raise OrgBindingsValidationError(
                    f"[ingress].retry_backoff_sec must be [min, max] seconds with 0 <= min <= max (got '{raw}').")
        elif not isinstance(raw, bool):
            raise OrgBindingsValidationError(f"[ingress].{key} must be true or false (got '{raw}').")


def _validate_ingress_targets(targets: Any) -> None:
    if not isinstance(targets, dict):
        raise OrgBindingsValidationError("[ingress.targets] must contain one table per target.")
    for target, cfg in targets.items():
        if not isinstance(cfg, dict):
            raise OrgBindingsValidationError(f"[ingress.targets.{target}] must be a table.")
        for key, raw in cfg.items():
            if key not in ("max_concurrency", "lane_concurrency"):
                raise OrgBindingsValidationError(
                    f"Unknown key '{key}' in [ingress.targets.{target}]. Expected 'max_concurrency' or 'lane_concurrency'.")
            low = 0 if key == "max_concurrency" else 1
            if isinstance(raw, bool) or not isinstance(raw, int) or raw < low:
                raise OrgBindingsValidationError(f"[ingress.targets.{target}].{key} must be an integer >= {low} (got '{raw}').")


def validate_ingress_targets_for_ir(bindings: dict[str, Any] | None, ir: dict[str, Any] | None) -> None:
    if not bindings or not ir:
        return
    targets = ((bindings.get("ingress") or {}).get("targets")) if isinstance(bindings.get("ingress"), dict) else None
    if not isinstance(targets, dict):
        return
    actors = {a["name"]: a for a in (ir.get("actors") or []) if isinstance(a, dict) and "name" in a}
    for target, cfg in targets.items():
        if not isinstance(cfg, dict):
            continue
        lc = cfg.get("lane_concurrency", 1)
        if isinstance(lc, int) and not isinstance(lc, bool) and lc > 1:
            actor = actors.get(target)
            reentrant = actor is not None and (
                bool(actor.get("isReentrant"))
                or any(bool(h.get("isReentrant")) for h in (actor.get("handlers") or []) if isinstance(h, dict))
            )
            if not reentrant:
                raise OrgBindingsValidationError(
                    f"[ingress.targets.{target}].lane_concurrency > 1 is only supported for reentrant actors.")


def effective_ingress_inbox(cfg: dict[str, Any] | None) -> str:
    env_val = os.environ.get("AORG_INGRESS_INBOX")
    if env_val is not None and env_val.strip():
        v = env_val.strip().lower()
        if v not in ("off", "on", "auto"):
            raise OrgBindingsValidationError(f"AORG_INGRESS_INBOX must be one of \"off\", \"on\", \"auto\" (got {env_val!r}).")
        return v
    return str((cfg or {}).get("inbox", "auto")).strip()


def ingress_inbox_enabled(bindings: dict[str, Any] | None) -> bool:
    return effective_ingress_inbox((bindings or {}).get("ingress")) in ("on", "auto")


DELIVERY_KEYS = (
    "receiver_wait_ms", "max_waiters_per_key", "max_hops",
    "internal_concurrency", "retry_concurrency", "retry_backoff_ms",
)
_DELIVERY_INTS = {
    "receiver_wait_ms": 0, "max_waiters_per_key": 0, "max_hops": 0,
    "internal_concurrency": 1, "retry_concurrency": 1,
}


def validate_delivery_bindings(bindings: dict[str, Any]) -> None:
    """`[delivery]` and `[delivery.targets.<Target>]`, matching .NET `DeliveryBindingEntry` parsing."""
    if "delivery" not in bindings:
        return
    section = bindings["delivery"]
    if not isinstance(section, dict):
        raise OrgBindingsValidationError("[delivery] must be a table.")
    for key, raw in section.items():
        if key == "targets":
            _validate_delivery_targets(raw)
        elif key not in DELIVERY_KEYS:
            raise OrgBindingsValidationError(
                f"Unknown key '{key}' in [delivery]. Expected one of: {', '.join(DELIVERY_KEYS)}."
            )
        elif key in _DELIVERY_INTS:
            low = _DELIVERY_INTS[key]
            if isinstance(raw, bool) or not isinstance(raw, int) or raw < low:
                raise OrgBindingsValidationError(f"[delivery].{key} must be an integer >= {low} (got '{raw}').")
        elif key == "retry_backoff_ms":
            if (not isinstance(raw, list) or len(raw) != 2 or not all(_is_number(v) for v in raw)
                    or raw[0] < 0 or raw[1] < raw[0]):
                raise OrgBindingsValidationError(
                    f"[delivery].retry_backoff_ms must be [min, max] milliseconds with 0 <= min <= max (got '{raw}')."
                )


def _validate_delivery_targets(targets: Any) -> None:
    if not isinstance(targets, dict):
        raise OrgBindingsValidationError("[delivery.targets] must contain one table per target.")
    for target, cfg in targets.items():
        if not isinstance(cfg, dict):
            raise OrgBindingsValidationError(f"[delivery.targets.{target}] must be a table.")
        for key, raw in cfg.items():
            if key != "max_concurrency":
                raise OrgBindingsValidationError(
                    f"Unknown key '{key}' in [delivery.targets.{target}]. Expected 'max_concurrency'."
                )
            if isinstance(raw, bool) or not isinstance(raw, int) or raw < 0:
                raise OrgBindingsValidationError(
                    f"[delivery.targets.{target}].max_concurrency must be an integer >= 0 (got '{raw}')."
                )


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


def validate_sandbox_bindings(bindings: dict[str, Any]) -> None:
    """Validate `[sandboxes]`, `[sandboxes.profiles.*]`, and `[agents.*].sandbox_profile` matching .NET."""
    sandboxes = bindings.get("sandboxes")
    profiles: dict[str, dict[str, Any]] = {}
    if sandboxes is not None:
        if not isinstance(sandboxes, dict):
            raise OrgBindingsValidationError("[sandboxes] must be a table.")
        backend = str(sandboxes.get("backend", "local_dir")).strip()
        if not backend:
            raise OrgBindingsValidationError("[sandboxes].backend cannot be empty.")
        if sandboxes.get("idle_ttl_minutes") is not None:
            ttl = sandboxes["idle_ttl_minutes"]
            if not _is_number(ttl) or float(ttl) <= 0.0:
                raise OrgBindingsValidationError(
                    f"[sandboxes].idle_ttl_minutes must be a finite number > 0 (got '{ttl}')."
                )
        if sandboxes.get("snapshot_on_idle") is not None and not isinstance(sandboxes["snapshot_on_idle"], bool):
            raise OrgBindingsValidationError(
                f"[sandboxes].snapshot_on_idle must be true or false (got '{sandboxes['snapshot_on_idle']}')."
            )
        archive = str(sandboxes.get("workspace_archive", "none")).strip().lower()
        if archive not in ("none", "filestore"):
            raise OrgBindingsValidationError(
                f"[sandboxes].workspace_archive must be \"none\" or \"filestore\" (got '{archive}')."
            )

        raw_profiles = sandboxes.get("profiles")
        if raw_profiles is not None:
            if not isinstance(raw_profiles, dict):
                raise OrgBindingsValidationError("[sandboxes.profiles] must be a table.")
            for pname, pcfg in raw_profiles.items():
                if not isinstance(pcfg, dict):
                    raise OrgBindingsValidationError(f"[sandboxes.profiles.{pname}] must be a table.")
                profiles[pname] = pcfg
                if pcfg.get("cpu") is not None:
                    if not _is_number(pcfg["cpu"]) or float(pcfg["cpu"]) <= 0.0:
                        raise OrgBindingsValidationError(
                            f"[sandboxes.profiles.{pname}].cpu must be a finite number > 0 (got '{pcfg['cpu']}')."
                        )
                for ikey in ("memory_mb", "disk_mb"):
                    if pcfg.get(ikey) is not None:
                        v = pcfg[ikey]
                        if isinstance(v, bool) or not isinstance(v, int) or v <= 0:
                            raise OrgBindingsValidationError(
                                f"[sandboxes.profiles.{pname}].{ikey} must be an integer > 0 (got '{v}')."
                            )
                if pcfg.get("persist_user_toolchains") is not None and not isinstance(pcfg["persist_user_toolchains"], bool):
                    raise OrgBindingsValidationError(
                        f"[sandboxes.profiles.{pname}].persist_user_toolchains must be true or false."
                    )
                egress = str(pcfg.get("egress", "deny_all")).strip().lower()
                if egress not in ("deny_all", "proxy_only", "allow_all"):
                    raise OrgBindingsValidationError(
                        f"[sandboxes.profiles.{pname}].egress must be \"deny_all\", \"proxy_only\", or \"allow_all\" (got '{egress}')."
                    )
                if pcfg.get("allowed_hosts") is not None:
                    ah = pcfg["allowed_hosts"]
                    if not isinstance(ah, list) or not all(isinstance(x, str) and x.strip() for x in ah):
                        raise OrgBindingsValidationError(
                            f"[sandboxes.profiles.{pname}].allowed_hosts must be an array of host strings."
                        )
                if pcfg.get("env") is not None and not isinstance(pcfg["env"], dict):
                    raise OrgBindingsValidationError(f"[sandboxes.profiles.{pname}].env must be a table.")
                seeds = pcfg.get("seed_files")
                if seeds is not None:
                    if not isinstance(seeds, list):
                        raise OrgBindingsValidationError(f"[sandboxes.profiles.{pname}].seed_files must be an array of tables.")
                    for item in seeds:
                        if not isinstance(item, dict):
                            raise OrgBindingsValidationError(f"[[sandboxes.profiles.{pname}.seed_files]] entries must be tables.")
                        if not str(item.get("src") or "").strip() and not str(item.get("file_store_scope") or "").strip():
                            raise OrgBindingsValidationError(
                                f"[[sandboxes.profiles.{pname}.seed_files]] requires either 'src' or 'file_store_scope'."
                            )
                        if not str(item.get("dest", "/workspace")).strip():
                            raise OrgBindingsValidationError(
                                f"[[sandboxes.profiles.{pname}.seed_files]].dest cannot be empty."
                            )
                        if item.get("readonly") is not None and not isinstance(item["readonly"], bool):
                            raise OrgBindingsValidationError(
                                f"[[sandboxes.profiles.{pname}.seed_files]].readonly must be true or false."
                            )
                creds = pcfg.get("credentials")
                if creds is not None:
                    if not isinstance(creds, list):
                        raise OrgBindingsValidationError(f"[sandboxes.profiles.{pname}].credentials must be an array of tables.")
                    for item in creds:
                        if not isinstance(item, dict):
                            raise OrgBindingsValidationError(f"[[sandboxes.profiles.{pname}.credentials]] entries must be tables.")
                        cname = str(item.get("name") or "").strip()
                        if not cname:
                            raise OrgBindingsValidationError(f"[[sandboxes.profiles.{pname}.credentials]].name is required.")
                        hosts = item.get("hosts")
                        if not isinstance(hosts, list) or not [h for h in hosts if isinstance(h, str) and h.strip()]:
                            raise OrgBindingsValidationError(
                                f"[[sandboxes.profiles.{pname}.credentials]] '{cname}' requires at least one entry in 'hosts'."
                            )
                        if not str(item.get("header", "Authorization")).strip():
                            raise OrgBindingsValidationError(
                                f"[[sandboxes.profiles.{pname}.credentials]] '{cname}'.header cannot be empty."
                            )
                        if not str(item.get("secret_env") or "").strip() and not item.get("secret_value"):
                            raise OrgBindingsValidationError(
                                f"[[sandboxes.profiles.{pname}.credentials]] '{cname}' requires 'secret_env' (or 'secret_value')."
                            )
                cid = pcfg.get("cloud_identity")
                if cid is not None:
                    if not isinstance(cid, dict):
                        raise OrgBindingsValidationError(f"[sandboxes.profiles.{pname}.cloud_identity] must be a table.")
                    if cid.get("token_ttl_sec") is not None:
                        ttl_s = cid["token_ttl_sec"]
                        if isinstance(ttl_s, bool) or not isinstance(ttl_s, int) or ttl_s < 60 or ttl_s > 43200:
                            raise OrgBindingsValidationError(
                                f"[sandboxes.profiles.{pname}.cloud_identity].token_ttl_sec must be in [60, 43200] (got '{ttl_s}')."
                            )

    workspace_profiles: dict[str, tuple[str, str]] = {}

    def _register_workspace(ws: str, pname: str, source: str) -> None:
        existing = workspace_profiles.get(ws)
        if existing is not None and existing[0] != pname:
            raise OrgBindingsValidationError(
                f"Shared sandbox_workspace '{ws}' has conflicting sandbox_profile bindings: "
                f"'{existing[0]}' ({existing[1]}) vs '{pname}' ({source})."
            )
        workspace_profiles[ws] = (pname, source)

    agents = bindings.get("agents")
    if isinstance(agents, dict):
        for ag_name, ag_cfg in agents.items():
            if not isinstance(ag_cfg, dict):
                continue
            sp: str | None = None
            if "sandbox_profile" in ag_cfg:
                sp = str(ag_cfg.get("sandbox_profile") or "").strip()
                if not sp:
                    raise OrgBindingsValidationError(f"[agents.{ag_name}].sandbox_profile cannot be empty.")
                if sp not in profiles:
                    raise OrgBindingsValidationError(
                        f"[agents.{ag_name}].sandbox_profile '{sp}' is not defined under [sandboxes.profiles.*]."
                    )
            sw: str | None = None
            if "sandbox_workspace" in ag_cfg:
                sw = str(ag_cfg.get("sandbox_workspace") or "").strip()
                if not sw:
                    raise OrgBindingsValidationError(f"[agents.{ag_name}].sandbox_workspace cannot be empty.")
                if sp is None:
                    raise OrgBindingsValidationError(
                        f"[agents.{ag_name}].sandbox_workspace requires sandbox_profile to be set."
                    )
            if sp is not None:
                _register_workspace(sw or ag_name, sp, f"[agents.{ag_name}]")

    tools = bindings.get("tools")
    if isinstance(tools, dict):
        for tname, tcfg in tools.items():
            if not isinstance(tcfg, dict) or not tool_uses_sandbox(tcfg):
                continue
            backend = str(tcfg.get("backend") or "native").strip().lower()
            transport = str(tcfg.get("transport") or ("http" if tcfg.get("url") else "stdio")).strip().lower()
            if not (backend == "cli" or (backend == "mcp" and transport == "stdio")):
                raise OrgBindingsValidationError(
                    f"[tools.{tname}] sandbox options are only supported for backend='cli' or backend='mcp' with transport='stdio' "
                    f"(got backend='{backend}', transport='{transport}')."
                )
            if sandboxes is None:
                raise OrgBindingsValidationError(
                    f"[tools.{tname}] specifies sandbox execution, but no [sandboxes] section is configured."
                )
            if "sandbox_profile" in tcfg and not str(tcfg.get("sandbox_profile") or "").strip():
                raise OrgBindingsValidationError(f"[tools.{tname}].sandbox_profile cannot be empty.")
            if "sandbox_workspace" in tcfg and not str(tcfg.get("sandbox_workspace") or "").strip():
                raise OrgBindingsValidationError(f"[tools.{tname}].sandbox_workspace cannot be empty.")
            scope = effective_tool_sandbox_scope(tcfg)
            if scope not in ("shared", "correlation", "entity", "caller"):
                raise OrgBindingsValidationError(
                    f"[tools.{tname}].sandbox_scope must be \"shared\", \"correlation\", \"entity\", or \"caller\" "
                    f"(got '{tcfg.get('sandbox_scope')}')."
                )
            ws = str(tcfg.get("sandbox_workspace") or "").strip() or None
            if scope == "caller":
                if ws:
                    raise OrgBindingsValidationError(
                        f"[tools.{tname}] cannot combine sandbox_scope = \"caller\" with sandbox_workspace."
                    )
                if str(tcfg.get("sandbox_profile") or "").strip():
                    raise OrgBindingsValidationError(
                        f"[tools.{tname}] cannot combine sandbox_scope = \"caller\" with sandbox_profile "
                        "(the calling agent's own sandbox profile is always used)."
                    )
                continue
            resolved_pname = resolve_effective_tool_sandbox_profile_name(bindings, tcfg)
            if not resolved_pname:
                raise OrgBindingsValidationError(
                    f"[tools.{tname}] requires sandbox_profile (or a sandbox_workspace referencing an agent with sandbox_profile)."
                )
            if resolved_pname not in profiles:
                raise OrgBindingsValidationError(
                    f"[tools.{tname}].sandbox_profile '{resolved_pname}' is not defined under [sandboxes.profiles.*]."
                )
            if ws:
                _register_workspace(ws, resolved_pname, f"[tools.{tname}]")


def tool_uses_sandbox(tool_cfg: dict[str, Any] | None) -> bool:
    if not isinstance(tool_cfg, dict):
        return False
    return any(k in tool_cfg and tool_cfg[k] is not None for k in ("sandbox_profile", "sandbox_scope", "sandbox_workspace"))


def effective_tool_sandbox_scope(tool_cfg: dict[str, Any] | None) -> str | None:
    if not isinstance(tool_cfg, dict):
        return None
    raw_scope = tool_cfg.get("sandbox_scope")
    if raw_scope is not None:
        return str(raw_scope).strip().lower()
    if str(tool_cfg.get("sandbox_workspace") or "").strip():
        return "entity"
    if str(tool_cfg.get("sandbox_profile") or "").strip():
        return "shared"
    return None


def resolve_effective_tool_sandbox_profile_name(bindings: dict[str, Any] | None, tool_cfg: dict[str, Any]) -> str | None:
    explicit = str(tool_cfg.get("sandbox_profile") or "").strip()
    if explicit:
        return explicit
    ws = str(tool_cfg.get("sandbox_workspace") or "").strip()
    if not ws or not isinstance(bindings, dict):
        return None
    agents = bindings.get("agents")
    if not isinstance(agents, dict):
        return None
    direct = agents.get(ws)
    if isinstance(direct, dict):
        dsp = str(direct.get("sandbox_profile") or "").strip()
        dsw = str(direct.get("sandbox_workspace") or "").strip()
        if dsp and (not dsw or dsw == ws):
            return dsp
    for ag_cfg in agents.values():
        if isinstance(ag_cfg, dict) and str(ag_cfg.get("sandbox_workspace") or "").strip() == ws:
            sp = str(ag_cfg.get("sandbox_profile") or "").strip()
            if sp:
                return sp
    return None


def resolve_tool_sandbox_profile(bindings: dict[str, Any] | None, tool_cfg: dict[str, Any]) -> tuple[str, dict[str, Any]] | None:
    if not isinstance(bindings, dict):
        return None
    pname = resolve_effective_tool_sandbox_profile_name(bindings, tool_cfg)
    if not pname:
        return None
    profiles = (bindings.get("sandboxes") or {}).get("profiles") or {}
    pcfg = profiles.get(pname)
    if not isinstance(pcfg, dict):
        return None
    return pname, pcfg


def resolve_agent_sandbox_workspace(bindings: dict[str, Any] | None, agent_name: str) -> str | None:
    if not isinstance(bindings, dict):
        return None
    agents = bindings.get("agents")
    if not isinstance(agents, dict):
        return None
    ag_cfg = agents.get(agent_name)
    if not isinstance(ag_cfg, dict):
        return None
    ws = str(ag_cfg.get("sandbox_workspace") or "").strip()
    return ws or None


def validate_tool_sandbox_for_ir(bindings: dict[str, Any] | None, ir: dict[str, Any] | None) -> None:
    if not isinstance(bindings, dict) or not isinstance(ir, dict):
        return
    tools = bindings.get("tools")
    if not isinstance(tools, dict) or not tools:
        return

    actor_callers: dict[str, set[str]] = {}

    def _scan_stmts(actor_name: str, stmts: list[Any]) -> None:
        for stmt in stmts or []:
            if not isinstance(stmt, dict):
                continue
            kind = stmt.get("$type") or stmt.get("kind")
            if kind == "let_call":
                tn = stmt.get("toolName") or stmt.get("tool_name")
                if tn:
                    actor_callers.setdefault(str(tn), set()).add(actor_name)
            elif kind == "if":
                _scan_stmts(actor_name, stmt.get("thenBranch") or stmt.get("then_branch") or [])
                _scan_stmts(actor_name, stmt.get("elseBranch") or stmt.get("else_branch") or [])

    for actor in ir.get("actors") or []:
        if not isinstance(actor, dict):
            continue
        aname = str(actor.get("name") or "")
        for h in actor.get("handlers") or []:
            if isinstance(h, dict):
                _scan_stmts(aname, h.get("body") or [])

    agent_callers: dict[str, list[dict[str, Any]]] = {}
    agents_by_name: dict[str, dict[str, Any]] = {}
    for ag in ir.get("agents") or []:
        if not isinstance(ag, dict):
            continue
        aname = str(ag.get("name") or "")
        agents_by_name[aname] = ag
        for tb in ag.get("tools") or []:
            tn = tb.get("toolName") if isinstance(tb, dict) else str(tb)
            if tn:
                agent_callers.setdefault(str(tn), []).append(ag)

    agents_cfg = bindings.get("agents") if isinstance(bindings.get("agents"), dict) else {}
    for tname, tcfg in tools.items():
        if not isinstance(tcfg, dict) or not tool_uses_sandbox(tcfg):
            continue
        scope = effective_tool_sandbox_scope(tcfg)
        calling_actors = sorted(actor_callers.get(tname) or ())
        calling_agents = agent_callers.get(tname) or []

        if scope == "caller":
            if calling_actors:
                raise OrgBindingsValidationError(
                    f"[tools.{tname}] uses sandbox_scope = \"caller\" (agent-only), but actor(s) [{', '.join(calling_actors)}] call it. "
                    "Use sandbox_workspace + sandbox_scope = \"correlation\" or \"entity\" so actors and agents share the workspace."
                )
            for ag in calling_agents:
                aname = str(ag.get("name") or "")
                acfg = agents_cfg.get(aname) if isinstance(agents_cfg, dict) else None
                if not isinstance(acfg, dict) or not str(acfg.get("sandbox_profile") or "").strip():
                    raise OrgBindingsValidationError(
                        f"[tools.{tname}] uses sandbox_scope = \"caller\", but agent '{aname}' has no [agents.{aname}].sandbox_profile."
                    )
        else:
            ws = str(tcfg.get("sandbox_workspace") or "").strip()
            if ws:
                target_agent = agents_by_name.get(ws)
                acfg = agents_cfg.get(ws) if isinstance(agents_cfg, dict) else None
                if (
                    target_agent is not None
                    and isinstance(acfg, dict)
                    and not str(acfg.get("sandbox_workspace") or "").strip()
                    and not str(target_agent.get("threadByField") or "").strip()
                ):
                    raise OrgBindingsValidationError(
                        f"[tools.{tname}] targets agent '{ws}' via sandbox_workspace = \"{ws}\", "
                        f"but agent '{ws}' has no thread key and no explicit [agents.{ws}].sandbox_workspace "
                        "(stateless agents key their sandbox by inboundEnvelopeId, which cannot be addressed by workspace name). "
                        f"Declare agent {ws}[field] or set sandbox_workspace = \"{ws}\" on [agents.{ws}]."
                    )


def resolve_agent_sandbox_profile(bindings: dict[str, Any] | None, agent_name: str) -> tuple[str, dict[str, Any]] | None:
    if not isinstance(bindings, dict):
        return None
    agents = bindings.get("agents")
    if not isinstance(agents, dict):
        return None
    ag_cfg = agents.get(agent_name)
    if not isinstance(ag_cfg, dict):
        return None
    pname = str(ag_cfg.get("sandbox_profile") or "").strip()
    if not pname:
        return None
    profiles = (bindings.get("sandboxes") or {}).get("profiles") or {}
    pcfg = profiles.get(pname)
    if not isinstance(pcfg, dict):
        return None
    return pname, pcfg
