"""Typed `aorg.<env>.toml` bindings (.NET `OrgBindingsConfig` and `OrgRuntimeConfig`).

`load_bindings` parses, defaults, normalizes and validates a file once. The rest of the code reads fields. Stores, model
tiers and sandboxes keep the keys this module does not know in `extra`, for the backend that does.
"""
from __future__ import annotations

from collections.abc import Callable, Iterable, Iterator, Mapping
from dataclasses import dataclass, field, fields
import math
import os
from pathlib import Path
import re
import tomllib
from types import MappingProxyType
from typing import Any, TypeVar

from .messaging import MessagingBindings, parse_messaging


class OrgBindingsValidationError(ValueError):
    pass


# ---- Reading TOML tables --------------------------------------------------------------------------------------------

_INT32_MAX = 2**31 - 1
_INT64_MAX = 2**63 - 1
_WHOLE_NUMBER = re.compile(r"[+-]?\d+")
_EMPTY: Mapping[str, Any] = MappingProxyType({})
_T = TypeVar("_T")


def resolve_path(path: str, base_dir: Path | None) -> Path:
    """A path in a bindings file is relative to that file."""
    return ((base_dir or Path.cwd()) / path).resolve()


def _freeze(value: Any) -> Any:
    if isinstance(value, Mapping):
        return MappingProxyType({key: _freeze(item) for key, item in value.items()})
    if isinstance(value, (list, tuple)):
        return tuple(_freeze(item) for item in value)
    return value


def _toml_text(value: Any) -> str | None:
    """A string, or a number or boolean as TOML writes it. None for anything else."""
    if isinstance(value, bool):
        return "true" if value else "false"
    return str(value) if isinstance(value, (str, int, float)) else None


def _type_name(value: Any) -> str:
    names = ((bool, "a boolean"), (str, "a string"), ((int, float), "a number"), (Mapping, "a table"),
             ((list, tuple), "an array"))
    return next((name for kind, name in names if isinstance(value, kind)), type(value).__name__)


class SectionReader:
    """Reads the keys of one TOML table, converting each value once.

    Every error names the section and the key. A string of the wrong type is reported without its value, because it may
    be a secret. `quoted` says whether numbers and booleans may be written as text, such as `"${TIMEOUT}"`."""

    def __init__(self, section: str, table: Any, *, quoted: bool = True, repeated: bool = False):
        self.section = section
        self.label = f"[[{section}]]" if repeated else f"[{section}]"
        if not isinstance(table, Mapping):
            raise OrgBindingsValidationError(f"{self.label} must be a table.")
        self._table = table
        self._quoted = quoted
        self._read: set[str] = set()

    def __contains__(self, key: str) -> bool:
        return self._table.get(key) is not None

    def error(self, key: str, problem: str) -> OrgBindingsValidationError:
        return OrgBindingsValidationError(f"{self.label}.{key} {problem}")

    def _take(self, key: str) -> Any:
        self._read.add(key)
        return self._table.get(key)

    def allow_only(self, *keys: str) -> None:
        for key in self._table:
            if key not in keys:
                raise OrgBindingsValidationError(
                    f"Unknown key '{key}' in {self.label}. Expected one of: {', '.join(keys)}.")

    def extra(self) -> Mapping[str, Any]:
        """The keys nothing has read."""
        return _freeze({key: value for key, value in self._table.items() if key not in self._read})

    def text(self, key: str, *, strip: bool = True, blank: bool = True) -> str | None:
        """None when the key is absent or blank. With `blank=False`, a blank value is an error."""
        raw = self._take(key)
        if raw is None:
            return None
        if not isinstance(raw, str):
            raise self.error(key, f"must be a string (got {_type_name(raw)}).")
        if raw.strip():
            return raw.strip() if strip else raw
        if not blank:
            raise self.error(key, "cannot be empty.")
        return None

    def secret(self, key: str) -> str | None:
        """Text that is kept exactly as written."""
        return self.text(key, strip=False)

    def scalar(self, key: str) -> str | None:
        """Text, or a number or boolean as TOML writes it."""
        raw = self._take(key)
        value = _toml_text(raw)
        if raw is not None and value is None:
            raise self.error(key, f"must be a string (got {_type_name(raw)}).")
        return (value or "").strip() or None

    def required(self, key: str) -> str:
        value = self.text(key)
        if value is None:
            raise self.error(key, "is required.")
        return value

    def name(self, key: str, default: str) -> str:
        """A case-insensitive name, such as a provider."""
        return (self.text(key) or default).lower()

    def backend(self, default: str) -> str:
        return (self.text("backend", blank=False) or default).lower()

    def choice(self, key: str, default: str, allowed: Iterable[str], *, ignore_case: bool = True) -> str:
        if key not in self:
            return default
        value = self.text(key) or ""
        normalized = value.lower() if ignore_case else value
        if normalized not in allowed:
            raise self.error(key, f"must be one of {_quoted_list(allowed)} (got '{value}').")
        return normalized

    def integer(self, key: str, default: int, *, minimum: int = 0, maximum: int = _INT32_MAX) -> int:
        value = self.optional_integer(key, minimum=minimum, maximum=maximum)
        return default if value is None else value

    def optional_integer(self, key: str, *, minimum: int = 0, maximum: int = _INT32_MAX) -> int | None:
        raw = self._take(key)
        if raw is None:
            return None
        value: int | None = None
        if isinstance(raw, int) and not isinstance(raw, bool):
            value = raw
        elif isinstance(raw, str) and self._quoted and _WHOLE_NUMBER.fullmatch(raw.strip()):
            value = int(raw)
        if value is not None and minimum <= value <= maximum:
            return value
        too_large = value is not None and value > maximum
        bounds = f"in [{minimum}, {maximum}]" if too_large or maximum < _INT32_MAX else f">= {minimum}"
        raise self.error(key, f"must be an integer {bounds} (got '{raw}').")

    def number(
        self, key: str, default: float, *, positive: bool = False, minimum: float | None = 0.0,
        maximum: float | None = None,
    ) -> float:
        value = self.optional_number(key, positive=positive, minimum=minimum, maximum=maximum)
        return default if value is None else value

    def optional_number(
        self, key: str, *, positive: bool = False, minimum: float | None = 0.0, maximum: float | None = None,
        quoted: bool = False,
    ) -> float | None:
        """`positive` also rejects zero."""
        raw = self._take(key)
        if raw is None:
            return None
        value = math.nan
        if isinstance(raw, (int, float)) and not isinstance(raw, bool):
            value = float(raw)
        elif isinstance(raw, str) and (self._quoted or quoted):
            try:
                value = float(raw)
            except ValueError:
                pass
        if (math.isfinite(value) and (minimum is None or value >= minimum) and not (positive and value <= 0)
                and (maximum is None or value <= maximum)):
            return value
        expected = ""
        if maximum is not None:
            expected = f" in {'(' if positive else '['}{minimum}, {maximum}]"
        elif minimum is not None:
            expected = f" {'>' if positive else '>='} {minimum:g}"
        raise self.error(key, f"must be a finite number{expected} (got '{raw}').")

    def interval(
        self, key: str, default: tuple[float, float], unit: str, *, maximum: float = math.inf,
    ) -> tuple[float, float]:
        raw = self._take(key)
        if raw is None:
            return default
        if (isinstance(raw, (list, tuple)) and len(raw) == 2
                and all(isinstance(item, (int, float)) and not isinstance(item, bool) for item in raw)
                and 0 <= raw[0] <= raw[1] < math.inf and raw[1] <= maximum):
            return float(raw[0]), float(raw[1])
        limit = f" <= {maximum:.0f}" if maximum < math.inf else ""
        raise self.error(key, f"must be [min, max] {unit} with 0 <= min <= max{limit} (got '{raw}').")

    def boolean(self, key: str, default: bool, *, zero_one: bool = False) -> bool:
        value = self.optional_boolean(key, zero_one=zero_one)
        return default if value is None else value

    def optional_boolean(self, key: str, *, zero_one: bool = False) -> bool | None:
        """`zero_one` also accepts 1 and 0."""
        raw = self._take(key)
        if raw is None or isinstance(raw, bool):
            return raw
        text = "" if isinstance(raw, str) and not self._quoted else (_toml_text(raw) or "").strip().lower()
        if text == "true" or (zero_one and text == "1"):
            return True
        if text == "false" or (zero_one and text == "0"):
            return False
        raise self.error(key, f"must be true or false{', or 1 or 0' if zero_one else ''} (got '{raw}').")

    def strings(self, key: str, *, skip_blank: bool = False) -> tuple[str, ...] | None:
        raw = self._take(key)
        if raw is None:
            return None
        if (not isinstance(raw, (list, tuple)) or not all(isinstance(item, str) for item in raw)
                or not (skip_blank or all(item.strip() for item in raw))):
            raise self.error(key, "must be an array of non-empty strings.")
        return tuple(item.strip() for item in raw if item.strip())

    def arguments(self, key: str) -> tuple[str, ...]:
        """Command-line arguments, which may be empty or have outer spaces."""
        raw = self._take(key)
        if raw is None:
            return ()
        items = [_toml_text(item) for item in raw] if isinstance(raw, (list, tuple)) else [None]
        if None in items:
            raise self.error(key, "must be an array of strings.")
        return tuple(item for item in items if item is not None)

    def text_map(self, key: str) -> Mapping[str, str]:
        """A table of text, such as `env.NAME = "value"`. A number or boolean becomes text as TOML writes it."""
        raw = self._take(key)
        if raw is None:
            return _EMPTY
        if not isinstance(raw, Mapping):
            raise self.error(key, f"must be a table (got {_type_name(raw)}).")
        result: dict[str, str] = {}
        for name, value in raw.items():
            text = _toml_text(value)
            if text is None:
                raise self.error(f"{key}.{name}", f"must be a string (got {_type_name(value)}).")
            result[name] = text
        return result

    def table(self, key: str) -> SectionReader | None:
        raw = self._take(key)
        return None if raw is None else SectionReader(f"{self.section}.{key}", raw, quoted=self._quoted)

    def tables(self, key: str) -> list[SectionReader]:
        """An array of tables: `[[section.key]]`."""
        raw = self._take(key)
        if raw is None:
            return []
        name = f"{self.section}.{key}"
        if not isinstance(raw, (list, tuple)):
            raise OrgBindingsValidationError(f"[{name}] must be an array of tables (use [[{name}]]).")
        return [SectionReader(name, item, quoted=self._quoted, repeated=True) for item in raw]

    def entries(self, parse: Callable[[str, SectionReader], _T], *, dotted: bool = False) -> dict[str, _T]:
        """One entry for each `[section.<name>]`. With `dotted`, an unquoted `[section.a.b]` is the entry `a.b`, as in
        .NET. It also stays in the `extra` of `[section.a]`, because TOML writes a backend's own option table the same way."""
        def walk(prefix: str, table: Mapping[str, Any]) -> Iterator[tuple[str, Any]]:
            for name, value in table.items():
                nested = ({key: item for key, item in value.items() if isinstance(item, Mapping)}
                          if dotted and isinstance(value, Mapping) else {})
                if not nested or len(nested) < len(value):
                    yield f"{prefix}{name}", value
                yield from walk(f"{prefix}{name}.", nested)

        return {name: parse(name, SectionReader(f"{self.section}.{name}", value, quoted=self._quoted))
                for name, value in walk("", self._table)}

    def named(self, key: str, parse: Callable[[str, SectionReader], _T], *, dotted: bool = False) -> dict[str, _T]:
        """One entry for each `[section.key.<name>]`."""
        group = self.table(key)
        return {} if group is None else group.entries(parse, dotted=dotted)


def _quoted_list(items: Iterable[str]) -> str:
    return ", ".join(f'"{item}"' for item in items)


# ---- Entries ---------------------------------------------------------------------------------------------------------


class _Frozen:
    """Makes read-only copies of the containers passed to an entry."""

    def __post_init__(self) -> None:
        for item in fields(self):  # type: ignore[arg-type]
            value = getattr(self, item.name)
            if isinstance(value, (dict, list)):
                object.__setattr__(self, item.name, _freeze(value))


def _mapping(*, repr: bool = True) -> Any:
    return field(default_factory=lambda: _EMPTY, repr=repr)


def _hidden(default: Any = None) -> Any:
    """A field that can hold a secret, so `repr` leaves it out."""
    return field(default=default, repr=False)


@dataclass(frozen=True)
class ModelTierEntry(_Frozen):
    """`[models.tiers.<name>]`. An empty `protocol` is the provider's own default."""
    deployment: str = ""
    protocol: str = ""
    provider: str = "foundry"
    reasoning_effort: str | None = None
    allow_builtin_tools: tuple[str, ...] | None = None
    system_message_mode: str | None = None
    input_usd_per_1m: float = 0.0
    output_usd_per_1m: float = 0.0
    cached_input_usd_per_1m: float = 0.0
    backend_provider: str | None = None
    extra: Mapping[str, Any] = _mapping(repr=False)

    @property
    def model_provider(self) -> str:
        """The vendor that serves the model. `deepagents` is a harness, so its tiers name one in `backend_provider`."""
        return (self.backend_provider or "foundry") if self.provider == "deepagents" else self.provider


@dataclass(frozen=True)
class DecisionTierEntry(_Frozen):
    """`[judges.decision_tiers.<name>]`. An empty `mode` is the provider's own default."""
    deployment: str = ""
    mode: str = ""
    provider: str = "foundry"
    input_usd_per_1m: float = 0.0
    output_usd_per_1m: float = 0.0
    extra: Mapping[str, Any] = _mapping(repr=False)


@dataclass(frozen=True)
class MemoryBindingEntry(_Frozen):
    """`[memories.<Store>]`, or `[memories."<Agent>.<store>"]` for private memory."""
    backend: str = "in_memory"
    path: str | None = None
    deployment: str | None = None
    extra: Mapping[str, Any] = _mapping(repr=False)


@dataclass(frozen=True)
class ThreadStoreBindingEntry(_Frozen):
    """`[threads]`."""
    backend: str = "in_memory"
    path: str | None = None
    ttl_hours: float | None = None
    extra: Mapping[str, Any] = _mapping(repr=False)


@dataclass(frozen=True)
class ActorStoreBindingEntry(_Frozen):
    """`[actors]`: actor state, and the reminders and ingress inbox that follow it."""
    backend: str = "in_memory"
    path: str | None = None
    extra: Mapping[str, Any] = _mapping(repr=False)


@dataclass(frozen=True)
class FileStoreBindingEntry(_Frozen):
    """`[files]`."""
    backend: str = "in_memory"
    path: str | None = None
    max_bytes: int = 25 * 1024 * 1024
    max_model_bytes: int = 10 * 1024 * 1024
    ttl_hours: float | None = None
    allowed_media_types: tuple[str, ...] | None = None
    extra: Mapping[str, Any] = _mapping(repr=False)


@dataclass(frozen=True)
class CheckpointerBindingEntry(_Frozen):
    """`[checkpointer]`."""
    backend: str = "memory"
    path: str | None = None
    connection_string: str | None = _hidden()
    extra: Mapping[str, Any] = _mapping(repr=False)


@dataclass(frozen=True)
class TelemetryBindingEntry(_Frozen):
    """`[telemetry]`."""
    otlp_endpoint: str | None = None
    service_name: str | None = None
    replay_log_path: str | None = None


@dataclass(frozen=True)
class ShadowBindingEntry(_Frozen):
    """`[shadow]`."""
    bundle_path: str | None = None
    tunables_file: str | None = None
    divergence_log_path: str | None = None
    sample_rate: float = 1.0


@dataclass(frozen=True)
class CompactionBindingEntry(_Frozen):
    """`[threads.compaction]` or `[agents.<name>.compaction]`."""
    strategy: str = "none"
    trigger_tokens: int = 60_000
    trigger_ratio: float = 0.80
    keep_last_turns: int = 6
    summarizer_tier: str | None = None
    max_tool_result_chars: int | None = None


@dataclass(frozen=True)
class CopilotBindingEntry(_Frozen):
    """`[copilot]`, which only the .NET Copilot SDK driver uses."""
    working_directory: str | None = None
    github_token: str | None = _hidden()
    use_logged_in_user: bool = True
    cli_path: str | None = None


@dataclass(frozen=True)
class ToolBindingEntry(_Frozen):
    """`[tools.<Name>]`. `cost_usd_per_call` is None when omitted: the organization's declared price then applies."""
    backend: str = "native"
    transport: str | None = None
    command: str | None = None
    args: tuple[str, ...] = _hidden(())
    url: str | None = _hidden()
    working_directory: str | None = None
    timeout_seconds: int = 120
    op_map: Mapping[str, str] = _mapping()
    subcommands: Mapping[str, str] = _mapping()
    env: Mapping[str, str] = _mapping(repr=False)
    cost_usd_per_call: float | None = None
    headers: Mapping[str, str] = _mapping(repr=False)
    sandbox_profile: str | None = None
    sandbox_scope: str | None = None
    sandbox_workspace: str | None = None

    @property
    def effective_transport(self) -> str:
        return self.transport or ("http" if self.url else "stdio")

    @property
    def uses_sandbox(self) -> bool:
        return self.effective_sandbox_scope is not None

    @property
    def effective_sandbox_scope(self) -> str | None:
        if self.sandbox_scope:
            return self.sandbox_scope
        if self.sandbox_workspace:
            return "entity"
        return "shared" if self.sandbox_profile else None


@dataclass(frozen=True)
class ExternBindingEntry(_Frozen):
    """`[externs.<name>]`, which only .NET uses. A Python host passes its externs as functions."""
    backend: str = "http"
    url: str | None = _hidden()
    timeout_seconds: int = 30
    headers: Mapping[str, str] = _mapping(repr=False)
    module_path: str | None = None
    export_name: str | None = None
    fuel_limit: int = 1_000_000


@dataclass(frozen=True)
class ServerBindingEntry(_Frozen):
    """`[server]`, for `aorg-server` and for Python hosts that pass these values to their own server."""
    ingress_hmac_secret: str | None = _hidden()
    egress_webhook_url: str | None = _hidden()
    egress_hmac_secret: str | None = _hidden()
    role_task_mode: str | None = None
    role_task_hmac_secret: str | None = _hidden()
    role_task_webhook_url: str | None = _hidden()
    role_principals: Mapping[str, tuple[str, ...]] = _mapping()
    admin_api_key: str | None = _hidden()
    oidc_authority: str | None = None
    oidc_audience: str | None = None
    jwt_hmac_secret: str | None = _hidden()
    jwt_issuer: str | None = None
    jwt_audience: str | None = None
    ingress_require_timestamp: bool = False
    ingress_max_skew_seconds: int = 300
    admin_role: str | None = None
    cluster_forward_timeout_seconds: float | None = None
    orleans_response_timeout_seconds: float | None = None


@dataclass(frozen=True)
class IngressTargetEntry(_Frozen):
    """`[ingress.targets.<Target>]`."""
    max_concurrency: int = 0
    lane_concurrency: int = 1


@dataclass(frozen=True)
class IngressBindingEntry(_Frozen):
    """`[ingress]`: limits of the synchronous path (0 is unbounded), and the durable inbox, which is on by default."""
    max_inflight: int = 0
    max_waiters_per_key: int = 0
    inbox: str = "auto"
    mode: str = "sync"
    sync_wait_seconds: float = 0.0
    max_prefer_wait_seconds: float = 60.0
    lane_release: str = "handoff"
    max_lane_depth: int = 1000
    max_depth: int = 100_000
    dispatch_concurrency: int = 16
    cascade_concurrency: int = 64
    lease_seconds: float = 30.0
    max_attempts: int = 8
    retry_backoff_min_seconds: float = 1.0
    retry_backoff_max_seconds: float = 300.0
    on_poison: str = "skip"
    dedup_retention_hours: float = 24.0
    dead_retention_hours: float = 168.0
    require_idempotency_key: bool = False
    accept_while_paused: bool = False
    targets: Mapping[str, IngressTargetEntry] = _mapping()
    exact_depth: bool = False

    @property
    def effective_inbox(self) -> str:
        """`inbox`, unless `AORG_INGRESS_INBOX` is set."""
        return _environment_choice("AORG_INGRESS_INBOX", ("off", "on", "auto")) or self.inbox

    @property
    def effective_mode(self) -> str:
        """`mode`, unless `AORG_INGRESS_MODE` is set."""
        return _environment_choice("AORG_INGRESS_MODE", ("sync", "async")) or self.mode


@dataclass(frozen=True)
class DeliveryTargetEntry(_Frozen):
    """`[delivery.targets.<Target>]`."""
    max_concurrency: int = 0


@dataclass(frozen=True)
class DeliveryBindingEntry(_Frozen):
    """`[delivery]`: flow control for internal delivery. Without `receiver_wait_ms`, a delivery waits indefinitely.
    `retry_backoff_ms` applies to busy receivers, and the `failure_*` settings to deliveries that failed."""
    receiver_wait_ms: int | None = None
    max_waiters_per_key: int = 0
    max_hops: int = 0
    internal_concurrency: int = 64
    retry_concurrency: int = 32
    retry_backoff_min_ms: float = 25.0
    retry_backoff_max_ms: float = 2000.0
    targets: Mapping[str, DeliveryTargetEntry] = _mapping()
    failure_backoff_min_seconds: float = 1.0
    failure_backoff_max_seconds: float = 300.0
    failure_window_hours: float = 23.0
    failure_max_attempts: int = 8
    orleans_hold_dead_tools: bool = False  # Accepted for shared bindings. This host always holds dead tool batches.

    def target_max_concurrency(self, target: str) -> int:
        entry = self.targets.get(target)
        return entry.max_concurrency if entry is not None else 0


@dataclass(frozen=True)
class McpServerToolEntry(_Frozen):
    """`[mcp_server.tools.<name>]`."""
    target: str
    message: str
    sender: str
    description: str | None = None
    title: str | None = None
    destructive: bool = True


@dataclass(frozen=True)
class McpServerBindingEntry(_Frozen):
    """`[mcp_server]`, which `aorg-server` serves."""
    enabled: bool = True
    token: str | None = _hidden()
    jwt_role: str | None = None
    allowed_origins: tuple[str, ...] | None = None
    wait_seconds: float = 20.0
    instructions: str | None = None
    tools: Mapping[str, McpServerToolEntry] = _mapping()


@dataclass(frozen=True)
class SkillBindingEntry(_Frozen):
    """`[skills.<name>]`."""
    source_path: str


@dataclass(frozen=True)
class SandboxSeedFileEntry(_Frozen):
    """`[[sandboxes.profiles.<name>.seed_files]]`."""
    source_path: str | None = None
    file_store_scope: str | None = None
    file_id: str | None = None
    destination_path: str = "/workspace"
    read_only: bool = False


@dataclass(frozen=True)
class SandboxCredentialRuleEntry(_Frozen):
    """`[[sandboxes.profiles.<name>.credentials]]`. An empty `scheme` sends the secret alone."""
    name: str
    hosts: tuple[str, ...]
    header: str = "Authorization"
    scheme: str = "Bearer"
    secret_env: str | None = None
    secret_value: str | None = _hidden()


@dataclass(frozen=True)
class SandboxCloudIdentityEntry(_Frozen):
    """`[sandboxes.profiles.<name>.cloud_identity]`."""
    aws_role_arn: str | None = None
    aws_region: str | None = None
    aws_sts_endpoint: str | None = None
    azure_managed_identity_client_id: str | None = None
    azure_tenant_id: str | None = None
    azure_token_endpoint: str | None = None
    gcp_service_account: str | None = None
    gcp_token_endpoint: str | None = None
    token_ttl_seconds: int = 600


@dataclass(frozen=True)
class SandboxProfileEntry(_Frozen):
    """`[sandboxes.profiles.<name>]`."""
    name: str
    image: str | None = None
    devcontainer_path: str | None = None
    setup_script: str | None = None
    workdir: str = "/workspace"
    persist_user_toolchains: bool = True
    cpu: float = 2.0
    memory_mb: int = 2048
    disk_mb: int = 10240
    egress: str = "deny_all"
    allowed_hosts: tuple[str, ...] = ()
    env: Mapping[str, str] = _mapping(repr=False)
    seed_files: tuple[SandboxSeedFileEntry, ...] = ()
    credentials: tuple[SandboxCredentialRuleEntry, ...] = ()
    cloud_identity: SandboxCloudIdentityEntry | None = None
    extra: Mapping[str, Any] = _mapping(repr=False)

    @property
    def needs_proxy(self) -> bool:
        return self.egress == "proxy_only" or bool(self.credentials)

    @property
    def needs_identity(self) -> bool:
        cloud = self.cloud_identity
        return cloud is not None and bool(
            cloud.aws_role_arn or cloud.azure_managed_identity_client_id or cloud.gcp_service_account)


@dataclass(frozen=True)
class SandboxBindingEntry(_Frozen):
    """`[sandboxes]`."""
    backend: str = "local_dir"
    root_dir: str | None = None
    idle_ttl_minutes: float = 30.0
    snapshot_on_idle: bool = True
    workspace_archive: str = "none"
    container_cli: str | None = None
    profiles: Mapping[str, SandboxProfileEntry] = _mapping()
    extra: Mapping[str, Any] = _mapping(repr=False)


@dataclass(frozen=True)
class AgentSandboxBindingEntry(_Frozen):
    """The sandbox keys of `[agents.<name>]`."""
    sandbox_profile: str
    sandbox_workspace: str | None = None


@dataclass(frozen=True)
class OrgBindingsConfig(_Frozen):
    """A validated bindings file. An absent section has its defaults, or is None when absence turns the feature off."""
    providers: Mapping[str, Mapping[str, Any]] = _mapping(repr=False)
    model_tiers: Mapping[str, ModelTierEntry] = _mapping()
    decision_tiers: Mapping[str, DecisionTierEntry] = _mapping()
    tunables: Mapping[str, float] = _mapping()
    memories: Mapping[str, MemoryBindingEntry] = _mapping()
    threads: ThreadStoreBindingEntry = ThreadStoreBindingEntry()
    tools: Mapping[str, ToolBindingEntry] = _mapping()
    skills: Mapping[str, SkillBindingEntry] = _mapping()
    copilot: CopilotBindingEntry = CopilotBindingEntry()
    thread_compaction: CompactionBindingEntry | None = None
    agent_compactions: Mapping[str, CompactionBindingEntry] = _mapping()
    actors: ActorStoreBindingEntry = ActorStoreBindingEntry()
    checkpointer: CheckpointerBindingEntry = CheckpointerBindingEntry()
    telemetry: TelemetryBindingEntry = TelemetryBindingEntry()
    shadow: ShadowBindingEntry = ShadowBindingEntry()
    externs: Mapping[str, ExternBindingEntry] = _mapping()
    server: ServerBindingEntry = ServerBindingEntry()
    ingress: IngressBindingEntry = IngressBindingEntry()
    delivery: DeliveryBindingEntry = DeliveryBindingEntry()
    files: FileStoreBindingEntry = FileStoreBindingEntry()
    sandboxes: SandboxBindingEntry | None = None
    agent_sandboxes: Mapping[str, AgentSandboxBindingEntry] = _mapping()
    mcp_server: McpServerBindingEntry | None = None
    messaging: MessagingBindings = field(default_factory=MessagingBindings)

    def provider_value(self, provider: str, key: str) -> str | None:
        """A setting from a model vendor's own section, such as `[foundry]`. None when it is blank or names an
        environment variable that is not set."""
        value = self.providers.get(provider.lower(), _EMPTY).get(key)
        return value.strip() if isinstance(value, str) and value.strip() and "${" not in value else None

    def find_model_tier(self, name: str | None) -> ModelTierEntry | None:
        """The tier with this name, or else `*`, `default` or `default-llm`."""
        return _find_tier(self.model_tiers, name, "default-llm")

    def require_model_tier(self, name: str) -> ModelTierEntry:
        tier = self.find_model_tier(name)
        if tier is None:
            raise KeyError(f"Missing ModelTier binding for '{name}'.")
        return tier

    def find_decision_tier(self, name: str | None) -> DecisionTierEntry | None:
        """The tier with this name, or else `*`, `default` or `default-judge`."""
        return _find_tier(self.decision_tiers, name, "default-judge")

    def require_decision_tier(self, name: str) -> DecisionTierEntry:
        tier = self.find_decision_tier(name)
        if tier is None:
            raise KeyError(f"Missing DecisionTier binding for '{name}'.")
        return tier

    def resolve_compaction(self, agent_name: str) -> CompactionBindingEntry | None:
        """`[agents.<name>.compaction]`, or else `[threads.compaction]`."""
        return self.agent_compactions.get(agent_name, self.thread_compaction)

    def resolve_sandbox_profile(self, agent_name: str) -> SandboxProfileEntry | None:
        agent = self.agent_sandboxes.get(agent_name)
        return self._sandbox_profile(agent.sandbox_profile) if agent is not None else None

    def resolve_tool_sandbox_profile(self, tool: ToolBindingEntry) -> SandboxProfileEntry | None:
        """The tool's own profile, or the profile of an agent that uses the tool's workspace."""
        return self._sandbox_profile(self._tool_profile_name(tool))

    def _sandbox_profile(self, name: str | None) -> SandboxProfileEntry | None:
        return self.sandboxes.profiles.get(name) if self.sandboxes is not None and name else None

    def _tool_profile_name(self, tool: ToolBindingEntry) -> str | None:
        workspace = tool.sandbox_workspace
        if tool.sandbox_profile or not workspace:
            return tool.sandbox_profile
        owner = self.agent_sandboxes.get(workspace)
        if owner is not None and owner.sandbox_workspace in (None, workspace):
            return owner.sandbox_profile
        return next((agent.sandbox_profile for agent in self.agent_sandboxes.values()
                     if agent.sandbox_workspace == workspace), None)


def _find_tier(tiers: Mapping[str, _T], name: str | None, last_fallback: str) -> _T | None:
    return next((tiers[key] for key in (name, "*", "default", last_fallback) if key and key in tiers), None)


def _environment_choice(variable: str, allowed: tuple[str, ...]) -> str | None:
    value = os.environ.get(variable, "").strip().lower()
    if value and value not in allowed:
        raise OrgBindingsValidationError(f"{variable} must be one of {_quoted_list(allowed)} (got '{value}').")
    return value or None


# ---- Parsing ---------------------------------------------------------------------------------------------------------


def _parse_model_tier(_: str, s: SectionReader) -> ModelTierEntry:
    return ModelTierEntry(
        deployment=s.text("deployment") or "",
        protocol=s.name("protocol", ""),
        provider=s.name("provider", "foundry"),
        reasoning_effort=s.text("reasoning_effort"),
        allow_builtin_tools=s.strings("allow_builtin_tools"),
        system_message_mode=s.text("system_message_mode"),
        input_usd_per_1m=s.number("input_usd_per_1m", 0.0),
        output_usd_per_1m=s.number("output_usd_per_1m", 0.0),
        cached_input_usd_per_1m=s.number("cached_input_usd_per_1m", 0.0),
        backend_provider=s.name("backend_provider", "") or None,
        extra=s.extra(),
    )


def _parse_decision_tier(_: str, s: SectionReader) -> DecisionTierEntry:
    return DecisionTierEntry(
        deployment=s.text("deployment") or "",
        mode=s.name("mode", ""),
        provider=s.name("provider", "foundry"),
        input_usd_per_1m=s.number("input_usd_per_1m", 0.0),
        output_usd_per_1m=s.number("output_usd_per_1m", 0.0),
        extra=s.extra(),
    )


def _parse_memory(_: str, s: SectionReader) -> MemoryBindingEntry:
    return MemoryBindingEntry(s.backend("in_memory"), s.text("path"), s.text("deployment"), s.extra())


def _parse_threads(s: SectionReader) -> tuple[ThreadStoreBindingEntry, CompactionBindingEntry | None]:
    compaction = s.table("compaction")
    entry = ThreadStoreBindingEntry(
        s.backend("in_memory"), s.text("path"), s.optional_number("ttl_hours", positive=True), s.extra())
    return entry, None if compaction is None else _parse_compaction(compaction)


def _parse_compaction(s: SectionReader) -> CompactionBindingEntry:
    return CompactionBindingEntry(
        strategy=s.choice("strategy", "none", ("none", "sliding_window", "summarize", "prune_tools")),
        trigger_tokens=s.integer("trigger_tokens", 60_000, minimum=1),
        trigger_ratio=s.number("trigger_ratio", 0.80, positive=True, maximum=1.0),
        keep_last_turns=s.integer("keep_last_turns", 6, minimum=1),
        summarizer_tier=s.text("summarizer_tier"),
        max_tool_result_chars=s.optional_integer("max_tool_result_chars", minimum=1),
    )


def _parse_actors(s: SectionReader) -> ActorStoreBindingEntry:
    return ActorStoreBindingEntry(s.backend("in_memory"), s.text("path"), s.extra())


def _parse_files(s: SectionReader) -> FileStoreBindingEntry:
    return FileStoreBindingEntry(
        backend=s.backend("in_memory"),
        path=s.text("path"),
        max_bytes=s.integer("max_bytes", 25 * 1024 * 1024, minimum=1, maximum=_INT64_MAX),
        max_model_bytes=s.integer("max_model_bytes", 10 * 1024 * 1024, minimum=1, maximum=_INT64_MAX),
        ttl_hours=s.optional_number("ttl_hours", positive=True, quoted=True),
        allowed_media_types=s.strings("allowed_media_types"),
        extra=s.extra(),
    )


def _parse_checkpointer(s: SectionReader) -> CheckpointerBindingEntry:
    return CheckpointerBindingEntry(
        s.choice("backend", "memory", ("memory", "sqlite", "postgres")), s.text("path"), s.text("connection_string"),
        s.extra())


def _parse_telemetry(s: SectionReader) -> TelemetryBindingEntry:
    return TelemetryBindingEntry(s.text("otlp_endpoint"), s.text("service_name"), s.text("replay_log"))


def _parse_shadow(s: SectionReader) -> ShadowBindingEntry:
    return ShadowBindingEntry(
        s.text("bundle"), s.text("tunables_file"), s.text("divergence_log"), s.number("sample_rate", 1.0, maximum=1.0))


def _parse_copilot(s: SectionReader) -> CopilotBindingEntry:
    return CopilotBindingEntry(
        s.text("cwd"), s.text("github_token"), s.boolean("use_logged_in_user", True), s.text("cli_path"))


def _parse_tool(_: str, s: SectionReader) -> ToolBindingEntry:
    return ToolBindingEntry(
        backend=s.name("backend", "native"),
        transport=s.name("transport", "") or None,
        command=s.text("command"),
        args=s.arguments("args"),
        url=s.text("url"),
        working_directory=s.text("cwd"),
        timeout_seconds=s.integer("timeout_sec", 120),
        op_map=s.text_map("map"),
        subcommands=s.text_map("subcommand"),
        env=s.text_map("env"),
        cost_usd_per_call=s.optional_number("cost_usd_per_call"),
        headers=s.text_map("header"),
        sandbox_profile=s.text("sandbox_profile", blank=False),
        sandbox_scope=s.choice("sandbox_scope", "", ("shared", "correlation", "entity", "caller")) or None,
        sandbox_workspace=s.text("sandbox_workspace", blank=False),
    )


def _parse_extern(_: str, s: SectionReader) -> ExternBindingEntry:
    return ExternBindingEntry(
        backend=s.name("backend", "http"),
        url=s.text("url"),
        timeout_seconds=s.integer("timeout_sec", 30),
        headers=s.text_map("header"),
        module_path=s.text("module"),
        export_name=s.text("export"),
        fuel_limit=s.integer("fuel", 1_000_000, minimum=1, maximum=_INT64_MAX),
    )


def _parse_server(s: SectionReader) -> ServerBindingEntry:
    # `role_principal.Reviewer = "ana, bo"`, or the same roles in a `[server.role_principals]` table.
    listed = {**s.text_map("role_principal"), **s.text_map("role_principals")}
    principals = {role: tuple(name.strip() for name in names.split(",") if name.strip()) for role, names in listed.items()}
    return ServerBindingEntry(
        ingress_hmac_secret=s.secret("ingress_hmac_secret"),
        egress_webhook_url=s.text("egress_webhook_url"),
        egress_hmac_secret=s.secret("egress_hmac_secret"),
        role_task_mode=s.text("role_task_mode"),
        role_task_hmac_secret=s.secret("role_task_hmac_secret"),
        role_task_webhook_url=s.text("role_task_webhook_url"),
        role_principals={role: names for role, names in principals.items() if names},
        admin_api_key=s.secret("admin_api_key"),
        oidc_authority=s.text("oidc_authority"),
        oidc_audience=s.text("oidc_audience"),
        jwt_hmac_secret=s.secret("jwt_hmac_secret"),
        jwt_issuer=s.text("jwt_issuer"),
        jwt_audience=s.text("jwt_audience"),
        ingress_require_timestamp=s.boolean("ingress_require_timestamp", False),
        ingress_max_skew_seconds=s.integer("ingress_max_skew_sec", 300, minimum=1),
        admin_role=s.text("admin_role"),
        cluster_forward_timeout_seconds=s.optional_number("cluster_forward_timeout_sec", positive=True),
        orleans_response_timeout_seconds=s.optional_number("orleans_response_timeout_sec", positive=True),
    )


def _parse_ingress(s: SectionReader) -> IngressBindingEntry:
    s.allow_only(
        "max_inflight", "max_waiters_per_key", "inbox", "mode", "sync_wait_sec", "max_prefer_wait_sec", "lane_release",
        "max_lane_depth", "max_depth", "dispatch_concurrency", "cascade_concurrency", "lease_sec", "max_attempts",
        "retry_backoff_sec", "on_poison", "dedup_retention_hours", "dead_retention_hours", "require_idempotency_key",
        "accept_while_paused", "exact_depth", "targets")
    backoff = s.interval("retry_backoff_sec", (1.0, 300.0), "seconds")

    def target(_: str, t: SectionReader) -> IngressTargetEntry:
        t.allow_only("max_concurrency", "lane_concurrency")
        return IngressTargetEntry(t.integer("max_concurrency", 0), t.integer("lane_concurrency", 1, minimum=1))

    return IngressBindingEntry(
        max_inflight=s.integer("max_inflight", 0),
        max_waiters_per_key=s.integer("max_waiters_per_key", 0),
        inbox=s.choice("inbox", "auto", ("off", "on", "auto"), ignore_case=False),
        mode=s.choice("mode", "sync", ("sync", "async"), ignore_case=False),
        sync_wait_seconds=s.number("sync_wait_sec", 0.0),
        max_prefer_wait_seconds=s.number("max_prefer_wait_sec", 60.0),
        lane_release=s.choice("lane_release", "handoff", ("handoff", "completed"), ignore_case=False),
        max_lane_depth=s.integer("max_lane_depth", 1000, minimum=1),
        max_depth=s.integer("max_depth", 100_000, minimum=1),
        dispatch_concurrency=s.integer("dispatch_concurrency", 16, minimum=1),
        cascade_concurrency=s.integer("cascade_concurrency", 64, minimum=1),
        lease_seconds=s.number("lease_sec", 30.0, positive=True),
        max_attempts=s.integer("max_attempts", 8, minimum=1),
        retry_backoff_min_seconds=backoff[0],
        retry_backoff_max_seconds=backoff[1],
        on_poison=s.choice("on_poison", "skip", ("skip", "block_lane"), ignore_case=False),
        dedup_retention_hours=s.number("dedup_retention_hours", 24.0, positive=True),
        dead_retention_hours=s.number("dead_retention_hours", 168.0, positive=True),
        require_idempotency_key=s.boolean("require_idempotency_key", False),
        accept_while_paused=s.boolean("accept_while_paused", False),
        targets=s.named("targets", target),
        exact_depth=s.boolean("exact_depth", False),
    )


def _parse_delivery(s: SectionReader) -> DeliveryBindingEntry:
    s.allow_only("receiver_wait_ms", "max_waiters_per_key", "max_hops", "internal_concurrency", "retry_concurrency",
                 "retry_backoff_ms", "failure_backoff_sec", "failure_window_hours", "failure_max_attempts", "orleans_hold_dead_tools", "targets")
    backoff = s.interval("retry_backoff_ms", (25.0, 2000.0), "milliseconds")
    failure_backoff = s.interval("failure_backoff_sec", (1.0, 300.0), "seconds", maximum=86_400)

    def target(_: str, t: SectionReader) -> DeliveryTargetEntry:
        t.allow_only("max_concurrency")
        return DeliveryTargetEntry(t.integer("max_concurrency", 0))

    return DeliveryBindingEntry(
        receiver_wait_ms=s.optional_integer("receiver_wait_ms"),
        max_waiters_per_key=s.integer("max_waiters_per_key", 0),
        max_hops=s.integer("max_hops", 0),
        internal_concurrency=s.integer("internal_concurrency", 64, minimum=1),
        retry_concurrency=s.integer("retry_concurrency", 32, minimum=1),
        retry_backoff_min_ms=backoff[0],
        retry_backoff_max_ms=backoff[1],
        targets=s.named("targets", target),
        failure_backoff_min_seconds=failure_backoff[0],
        failure_backoff_max_seconds=failure_backoff[1],
        failure_window_hours=s.number("failure_window_hours", 23.0, maximum=8760.0),
        failure_max_attempts=s.integer("failure_max_attempts", 8, minimum=1),
        orleans_hold_dead_tools=s.boolean("orleans_hold_dead_tools", False),
    )


def _parse_mcp_server(s: SectionReader) -> McpServerBindingEntry:
    s.allow_only("enabled", "token", "jwt_role", "allowed_origins", "wait_sec", "instructions", "tools")

    def tool(name: str, t: SectionReader) -> McpServerToolEntry:
        if not re.fullmatch(r"[A-Za-z0-9_-]{1,64}", name):
            raise OrgBindingsValidationError(
                f"{t.label}: MCP tool names must be 1-64 characters of A-Z, a-z, 0-9, '_' or '-'.")
        t.allow_only("target", "message", "sender", "description", "title", "destructive")
        return McpServerToolEntry(
            t.required("target"), t.required("message"), t.required("sender"), t.text("description"), t.text("title"),
            t.boolean("destructive", True))

    return McpServerBindingEntry(
        enabled=s.boolean("enabled", True),
        token=s.text("token", blank=False),
        jwt_role=s.text("jwt_role", blank=False),
        allowed_origins=s.strings("allowed_origins"),
        wait_seconds=s.number("wait_sec", 20.0, maximum=300.0),
        instructions=s.text("instructions"),
        tools=s.named("tools", tool),
    )


def _parse_sandboxes(s: SectionReader) -> SandboxBindingEntry:
    root_dir, path = s.text("root_dir"), s.text("path")
    return SandboxBindingEntry(
        backend=s.backend("local_dir"),
        root_dir=root_dir or path,
        idle_ttl_minutes=s.number("idle_ttl_minutes", 30.0, positive=True),
        snapshot_on_idle=s.boolean("snapshot_on_idle", True),
        workspace_archive=s.choice("workspace_archive", "none", ("none", "filestore")),
        container_cli=s.text("container_cli"),
        profiles=s.named("profiles", _parse_sandbox_profile),
        extra=s.extra(),
    )


def _parse_sandbox_profile(name: str, s: SectionReader) -> SandboxProfileEntry:
    identity = s.table("cloud_identity")
    return SandboxProfileEntry(
        name=name,
        image=s.text("image"),
        devcontainer_path=s.text("devcontainer"),
        setup_script=s.text("setup_script"),
        workdir=s.text("workdir") or "/workspace",
        persist_user_toolchains=s.boolean("persist_user_toolchains", True),
        cpu=s.number("cpu", 2.0, positive=True),
        memory_mb=s.integer("memory_mb", 2048, minimum=1),
        disk_mb=s.integer("disk_mb", 10240, minimum=1),
        egress=s.choice("egress", "deny_all", ("deny_all", "proxy_only", "allow_all")),
        allowed_hosts=s.strings("allowed_hosts") or (),
        env=s.text_map("env"),
        seed_files=tuple(_parse_seed_file(item) for item in s.tables("seed_files")),
        credentials=tuple(_parse_credential_rule(item) for item in s.tables("credentials")),
        cloud_identity=None if identity is None else _parse_cloud_identity(identity),
        extra=s.extra(),
    )


def _parse_seed_file(s: SectionReader) -> SandboxSeedFileEntry:
    source, scope = s.text("src"), s.text("file_store_scope")
    if source is None and scope is None:
        raise OrgBindingsValidationError(f"{s.label} requires either 'src' or 'file_store_scope'.")
    return SandboxSeedFileEntry(
        source, scope, s.text("file_id"), s.text("dest", blank=False) or "/workspace", s.boolean("readonly", False))


def _parse_credential_rule(s: SectionReader) -> SandboxCredentialRuleEntry:
    name, hosts = s.required("name"), s.strings("hosts", skip_blank=True)
    if not hosts:
        raise OrgBindingsValidationError(f"{s.label} '{name}' requires at least one entry in 'hosts'.")
    secret_env, secret_value = s.text("secret_env"), s.secret("secret_value")
    if secret_env is None and secret_value is None:
        raise OrgBindingsValidationError(f"{s.label} '{name}' requires 'secret_env' (or 'secret_value').")
    scheme = s.text("scheme")
    return SandboxCredentialRuleEntry(
        name, hosts, s.text("header", blank=False) or "Authorization",
        scheme or ("" if "scheme" in s else "Bearer"), secret_env, secret_value)


def _parse_cloud_identity(s: SectionReader) -> SandboxCloudIdentityEntry:
    return SandboxCloudIdentityEntry(
        aws_role_arn=s.text("aws_role_arn"),
        aws_region=s.text("aws_region"),
        aws_sts_endpoint=s.text("aws_sts_endpoint"),
        azure_managed_identity_client_id=s.text("azure_managed_identity_client_id"),
        azure_tenant_id=s.text("azure_tenant_id"),
        azure_token_endpoint=s.text("azure_token_endpoint"),
        gcp_service_account=s.text("gcp_service_account"),
        gcp_token_endpoint=s.text("gcp_token_endpoint"),
        token_ttl_seconds=s.integer("token_ttl_sec", 600, minimum=60, maximum=43200),
    )


def _parse_agent_sandbox(s: SectionReader) -> AgentSandboxBindingEntry | None:
    profile, workspace = s.text("sandbox_profile", blank=False), s.text("sandbox_workspace", blank=False)
    if profile is None:
        if workspace is not None:
            raise s.error("sandbox_workspace", "requires sandbox_profile to be set.")
        return None
    return AgentSandboxBindingEntry(profile, workspace)


# Any other section is a model vendor's own.
_SECTIONS = frozenset((
    "models", "judges", "memories", "tools", "externs", "skills", "tunables", "threads", "actors", "files",
    "checkpointer", "telemetry", "shadow", "copilot", "server", "ingress", "delivery", "sandboxes", "agents",
    "mcp_server", "events", "messaging", "inputs", "outputs",
))


def _parse_providers(table: Mapping[str, Any]) -> dict[str, dict[str, Any]]:
    providers: dict[str, dict[str, Any]] = {}
    for name, values in table.items():
        if name in _SECTIONS or not isinstance(values, Mapping):
            continue
        provider = providers.setdefault(name.lower(), {})
        for key, value in values.items():
            text = _toml_text(value)
            provider[key] = value if text is None else text
    return providers


def parse_bindings(table: Mapping[str, Any]) -> OrgBindingsConfig:
    """Validates a parsed TOML document. `load_bindings` also reads the file and fills in `${NAME}` variables."""
    if table.get("events"):
        raise OrgBindingsValidationError(
            f"[events.{next(iter(table['events']))}] works only in organizations created from an AI app "
            "(aorg-server --profile desktop or hosted). Nothing listens to it here.")

    def section(name: str, *, quoted: bool = True) -> SectionReader:
        return SectionReader(name, table.get(name, {}), quoted=quoted)

    threads, thread_compaction = _parse_threads(section("threads"))
    agents = section("agents").entries(lambda _, s: (_parse_agent_sandbox(s), s.table("compaction")))
    skills = section("skills").entries(lambda _, s: s.text("source"))
    tunables = section("tunables")
    config = OrgBindingsConfig(
        messaging=parse_messaging(table),
        providers=_parse_providers(table),
        model_tiers=section("models").named("tiers", _parse_model_tier, dotted=True),
        decision_tiers=section("judges").named("decision_tiers", _parse_decision_tier, dotted=True),
        tunables={key: tunables.number(key, 0.0, minimum=None) for key in table.get("tunables", {})},
        memories=section("memories").entries(_parse_memory, dotted=True),
        threads=threads,
        tools=section("tools").entries(_parse_tool),
        skills={name: SkillBindingEntry(source) for name, source in skills.items() if source},
        copilot=_parse_copilot(section("copilot")),
        thread_compaction=thread_compaction,
        agent_compactions={name: _parse_compaction(s) for name, (_, s) in agents.items() if s is not None},
        actors=_parse_actors(section("actors")),
        checkpointer=_parse_checkpointer(section("checkpointer")),
        telemetry=_parse_telemetry(section("telemetry")),
        shadow=_parse_shadow(section("shadow")),
        externs=section("externs").entries(_parse_extern),
        server=_parse_server(section("server")),
        ingress=_parse_ingress(section("ingress", quoted=False)),
        delivery=_parse_delivery(section("delivery", quoted=False)),
        files=_parse_files(section("files", quoted=False)),
        sandboxes=_parse_sandboxes(section("sandboxes", quoted=False)) if "sandboxes" in table else None,
        agent_sandboxes={name: sandbox for name, (sandbox, _) in agents.items() if sandbox is not None},
        mcp_server=_parse_mcp_server(section("mcp_server", quoted=False)) if "mcp_server" in table else None,
    )
    _validate_sandbox_references(config)
    return config


def _validate_sandbox_references(config: OrgBindingsConfig) -> None:
    profiles = config.sandboxes.profiles if config.sandboxes is not None else _EMPTY
    workspaces: dict[str, tuple[str, str]] = {}

    def register_workspace(workspace: str, profile: str, source: str) -> None:
        first_profile, first_source = workspaces.setdefault(workspace, (profile, source))
        if first_profile != profile:
            raise OrgBindingsValidationError(
                f"Shared sandbox_workspace '{workspace}' has conflicting sandbox_profile bindings: "
                f"'{first_profile}' ({first_source}) vs '{profile}' ({source}).")

    for name, agent in config.agent_sandboxes.items():
        if agent.sandbox_profile not in profiles:
            raise OrgBindingsValidationError(
                f"[agents.{name}].sandbox_profile '{agent.sandbox_profile}' is not defined under [sandboxes.profiles.*].")
        register_workspace(agent.sandbox_workspace or name, agent.sandbox_profile, f"[agents.{name}]")

    for name, tool in config.tools.items():
        if not tool.uses_sandbox:
            continue
        if tool.backend != "cli" and (tool.backend, tool.effective_transport) != ("mcp", "stdio"):
            raise OrgBindingsValidationError(
                f"[tools.{name}] sandbox options are only supported for backend='cli' or backend='mcp' with transport='stdio' "
                f"(got backend='{tool.backend}', transport='{tool.effective_transport}').")
        if config.sandboxes is None:
            raise OrgBindingsValidationError(
                f"[tools.{name}] specifies sandbox execution, but no [sandboxes] section is configured.")
        if tool.sandbox_scope == "caller":
            if tool.sandbox_workspace:
                raise OrgBindingsValidationError(
                    f"[tools.{name}] cannot combine sandbox_scope = \"caller\" with sandbox_workspace.")
            if tool.sandbox_profile:
                raise OrgBindingsValidationError(
                    f"[tools.{name}] cannot combine sandbox_scope = \"caller\" with sandbox_profile "
                    "(the calling agent's own sandbox profile is always used).")
            continue
        profile = config._tool_profile_name(tool)
        if profile is None:
            raise OrgBindingsValidationError(
                f"[tools.{name}] requires sandbox_profile (or a sandbox_workspace referencing an agent with sandbox_profile).")
        if profile not in profiles:
            raise OrgBindingsValidationError(
                f"[tools.{name}].sandbox_profile '{profile}' is not defined under [sandboxes.profiles.*].")
        if tool.sandbox_workspace:
            register_workspace(tool.sandbox_workspace, profile, f"[tools.{name}]")


# ---- Files and environment variables ---------------------------------------------------------------------------------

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


def load_bindings(path: str | Path) -> OrgBindingsConfig:
    """Reads a bindings file. `${NAME}` comes from the environment, or else from the nearest `.env` file."""
    p = Path(path).resolve()
    dotenv = _load_nearest_dotenv(p.parent)
    with open(p, "rb") as f:
        return parse_bindings(_expand_env(tomllib.load(f), dotenv))


# ---- Checks against an organization ----------------------------------------------------------------------------------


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
        elif k == "member":
            scan(expr["target"], dec_name, counter)
        elif k == "set":
            for element in expr["elements"]:
                scan(element, dec_name, counter)

    for dec in bundle["ir"]["decisions"]:
        c = [0]
        for row in dec["rows"]:
            scan(row["condition"], dec["name"], c)
            scan(row["result"], dec["name"], c)
        utility = dec.get("utility") or {}
        for constraint in utility.get("hardConstraints") or []:
            scan(constraint, dec["name"], c)
        for term in utility.get("terms") or []:
            scan(term["valueExpr"], dec["name"], c)
    return bounds


def validate_tunables(bindings: OrgBindingsConfig, bundle: dict[str, Any]) -> dict[str, float]:
    """The `[tunables]` overrides, each inside the range the organization was verified with."""
    bounds = extract_tunable_bounds(bundle)
    for name, value in bindings.tunables.items():
        if name not in bounds:
            raise OrgBindingsValidationError(f"Unknown tunable override '{name}'")
        lo, hi = bounds[name]
        if not lo <= value <= hi:
            raise OrgBindingsValidationError(f"Tunable '{name}={value}' outside proven finite range [{lo}..{hi}]")
    return dict(bindings.tunables)


def validate_against_bundle(
    bindings: OrgBindingsConfig, bundle: dict[str, Any], *, running: dict[str, Any] | None = None,
) -> dict[str, float]:
    """Checks what only the organization can tell (.NET `OrgBindingsLoader.ValidateAgainstSpec`). Returns the tunable
    overrides. `running` is the bundle an upgrade replaces, whose agent turns can still be in progress."""
    bindings.messaging.validate(bundle["ir"])
    validate_lane_concurrency({name: target.lane_concurrency for name, target in bindings.ingress.targets.items()}, bundle["ir"])
    _validate_tool_sandboxes(bindings, bundle["ir"])
    _validate_workspace_lock_order(bindings, [version["ir"] for version in (running, bundle) if version is not None])
    return validate_tunables(bindings, bundle)


def validate_lane_concurrency(lanes: Mapping[str, int], ir: dict[str, Any]) -> None:
    reentrant = {
        actor["name"] for actor in ir.get("actors") or []
        if actor.get("isReentrant") or any(handler.get("isReentrant") for handler in actor.get("handlers") or [])
    }
    for name, count in lanes.items():
        if count > 1 and name not in reentrant:
            raise OrgBindingsValidationError(
                f"[ingress.targets.{name}].lane_concurrency > 1 is only supported for reentrant actors.")


def _called_tools(statements: list[dict[str, Any]]) -> Iterator[str]:
    for statement in statements:
        if statement["$type"] == "let_call":
            yield statement["toolName"]
        elif statement["$type"] == "if":
            yield from _called_tools(statement.get("thenBranch") or [])
            yield from _called_tools(statement.get("elseBranch") or [])


def _validate_workspace_lock_order(bindings: OrgBindingsConfig, versions: list[dict[str, Any]]) -> None:
    """Rejects bindings under which agents of these organization versions could wait for each other's locks forever.

    A turn locks its conversation, then its workspace, then the workspace of each tool it calls. A workspace named after an
    agent shares the lock of that agent's conversation. Different turns can have equal keys of different kinds, such as one
    turn's thread key and another's correlation, so locks with one name count as the same lock here."""
    for workspace in [entry.sandbox_workspace for entry in (*bindings.agent_sandboxes.values(), *bindings.tools.values())]:
        # The database lock is "<name>:<key>", so a colon in the name could make it equal to another name's lock.
        if workspace and (workspace.startswith("__") or ":" in workspace):
            raise OrgBindingsValidationError(
                f"sandbox_workspace = \"{workspace}\" is not allowed: a name can't contain \":\", and names that start with "
                "\"__\" are reserved for the runtime's own locks.")
    taken_while_held: dict[str, set[str]] = {}
    for agent in [agent for ir in versions for agent in ir.get("agents") or []]:
        name, sandbox = agent["name"], bindings.agent_sandboxes.get(agent["name"])
        turn_key = "thread" if agent.get("threadByField") else "correlation"
        held = [(name, "thread" if agent.get("threadByField") else "envelope")]
        if sandbox is not None:
            held.append((sandbox.sandbox_workspace or name, turn_key if sandbox.sandbox_workspace else held[0][1]))
        kinds = {"entity": turn_key, "correlation": "correlation", "shared": "default"}
        tools = (bindings.tools.get(use["toolName"]) for use in agent.get("tools") or [])
        called = [(tool.sandbox_workspace, kinds[tool.effective_sandbox_scope]) for tool in tools
                  if tool is not None and tool.sandbox_workspace and tool.effective_sandbox_scope in kinds]
        called = [lock for lock in called if lock not in held]  # A turn never waits for a lock it holds.
        for index, (lock, kind) in enumerate(held):
            following = taken_while_held.setdefault(lock, set())
            for other, other_kind in [*held[index + 1:], *called]:
                # Two turns can hold each other's key of one name only if one of the keys is a correlation: it can equal
                # another turn's thread key or envelope id. The single key "default" can't form a circle on its own.
                if other != lock or {kind, other_kind} in ({"thread", "correlation"}, {"envelope", "correlation"}):
                    following.add(other)

    def find_cycle(path: list[str]) -> list[str] | None:
        for following in sorted(taken_while_held.get(path[-1], ())):
            if following in path:
                return path[path.index(following):] + [following]
            if following not in cleared and (cycle := find_cycle([*path, following])):
                return cycle
        cleared.add(path[-1])
        return None

    cleared: set[str] = set()
    for start in sorted(taken_while_held):
        cycle = find_cycle([start]) if start not in cleared else None
        if cycle:
            raise OrgBindingsValidationError(
                f"sandbox_workspace bindings can deadlock: agents lock {' -> '.join(cycle)} in a circle. "
                "Give the agents and tools that work together the same sandbox_workspace, with a name that is not an agent's, "
                "and the tools sandbox_scope = \"entity\".")


def _validate_tool_sandboxes(bindings: OrgBindingsConfig, ir: dict[str, Any]) -> None:
    sandboxed = {name: tool for name, tool in bindings.tools.items() if tool.uses_sandbox}
    if not sandboxed:
        return
    actors_by_tool: dict[str, set[str]] = {}
    for actor in ir.get("actors") or []:
        for handler in actor.get("handlers") or []:
            for tool_name in _called_tools(handler.get("body") or []):
                actors_by_tool.setdefault(tool_name, set()).add(actor["name"])
    agents = {agent["name"]: agent for agent in ir.get("agents") or []}

    for name, tool in sandboxed.items():
        if tool.sandbox_scope == "caller":
            if name in actors_by_tool:
                raise OrgBindingsValidationError(
                    f"[tools.{name}] uses sandbox_scope = \"caller\" (agent-only), but actor(s) "
                    f"[{', '.join(sorted(actors_by_tool[name]))}] call it. "
                    "Use sandbox_workspace + sandbox_scope = \"correlation\" or \"entity\" so actors and agents share the workspace.")
            for agent_name, agent in agents.items():
                if (agent_name not in bindings.agent_sandboxes
                        and any(use["toolName"] == name for use in agent.get("tools") or [])):
                    raise OrgBindingsValidationError(
                        f"[tools.{name}] uses sandbox_scope = \"caller\", but agent '{agent_name}' has no "
                        f"[agents.{agent_name}].sandbox_profile.")
            continue
        workspace = tool.sandbox_workspace or ""
        owner = bindings.agent_sandboxes.get(workspace)
        if (workspace in agents and owner is not None and owner.sandbox_workspace is None
                and not agents[workspace].get("threadByField")):
            raise OrgBindingsValidationError(
                f"[tools.{name}] targets agent '{workspace}' via sandbox_workspace = \"{workspace}\", "
                f"but agent '{workspace}' has no thread key and no explicit [agents.{workspace}].sandbox_workspace "
                "(stateless agents key their sandbox by inboundEnvelopeId, which cannot be addressed by workspace name). "
                f"Declare agent {workspace}[field] or give the tool and [agents.{workspace}] one sandbox_workspace that is not "
                "an agent's name.")
