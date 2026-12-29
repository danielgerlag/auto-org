"""Durable ingress inbox (`docs/server.md`, "Durable ingress inbox") for Python runtimes.

Mirrors .NET `IngressLane`, `InboxEntryCodec`, `IngressInbox` and `IngressDispatcher`. The canonical formats are
identical in both runtimes: lane strings, `autoorg.ingress.v1` entry JSON, receipt ids, and the Postgres schema, so
mixed .NET/Python replicas share one inbox. Stores live in `inbox_stores` (local) and `backends.postgres`.
"""
from __future__ import annotations

from dataclasses import dataclass, field, replace
from datetime import datetime, timedelta, timezone
from decimal import ROUND_HALF_UP, Decimal
import hashlib
import hmac
import json
import logging
import math
import os
import random
import re
import socket
import threading
import time
from typing import Any, Callable
import unicodedata
import uuid
import weakref

from .budget import ToolBudgetExceededError
from .cluster import ForwardedToolBudgetExceededError
from .ingress_admission import compute_retry_after_sec
from .value_types import OrgValueTypeError, coerce_payload, to_json_value
from .kernel import OrgAclDeniedError, OrgContractViolationError, OrgEnvelope, actor_instance_key
from .telemetry import OrgTelemetry, ingress_metrics

_log = logging.getLogger(__name__)
_TOOL_BUDGET_ERRORS = (ToolBudgetExceededError, ForwardedToolBudgetExceededError)

SCHEMA = "autoorg.ingress.v1"
SINGLETON = "__singleton__"
ACTOR_KIND = "actor"
THREAD_KIND = "thread"
FREE_KIND = "free"
RECEIPT_PREFIX = "rcpt_"
RECEIPT_DOMAIN = "autoorg.inbox_receipt.v1"


class InboxStatus:
    QUEUED = "queued"
    LEASED = "leased"
    HANDED_OFF = "handed_off"
    COMPLETED = "completed"
    FAILED = "failed"
    DEAD = "dead"
    CANCELLED = "cancelled"
    ALL = (QUEUED, LEASED, HANDED_OFF, COMPLETED, FAILED, DEAD, CANCELLED)

    @staticmethod
    def is_open(status: str) -> bool:
        return status in (InboxStatus.QUEUED, InboxStatus.LEASED)

    @staticmethod
    def is_terminal(status: str) -> bool:
        return status in (InboxStatus.COMPLETED, InboxStatus.FAILED, InboxStatus.DEAD, InboxStatus.CANCELLED)


class InboxOutcome:
    """Shared outcome vocabulary, identical in every runtime and host."""
    COMMITTED = "committed"
    DUPLICATE_IGNORED = "duplicate_ignored"
    GUARD_BLOCKED = "guard_blocked"
    STASHED = "stashed"
    AGENT_COMPLETED = "agent_completed"
    STATELESS_COMPLETED = "stateless_completed"
    ACL_DENIED = "acl_denied"
    CONTRACT_VIOLATION = "contract_violation"
    ENSURES_VIOLATION = "ensures_violation"
    BUDGET_EXCEEDED = "budget_exceeded"
    TARGET_REMOVED = "target_removed"
    INTERNAL_ERROR = "internal_error"
    # Control plane only (.NET `--mode api`): the org was deleted while the entry was open.
    ORG_DELETED = "org_deleted"


# ==================== lane function ====================

def encode_length_prefixed(*fields: str) -> str:
    """`{utf8ByteLength}:{value}` joined with `;`, shared with the ingress HMAC canonical string."""
    return ";".join(f"{len(f.encode('utf-8'))}:{f}" for f in fields)


def decode_length_prefixed(encoded: str) -> list[str]:
    data = encoded.encode("utf-8")
    fields: list[str] = []
    i = 0
    while i < len(data):
        colon = data.find(b":", i)
        if colon < 0 or not data[i:colon].isdigit() or colon + 1 + int(data[i:colon]) > len(data):
            raise ValueError(f"Malformed length-prefixed value '{encoded}'.")
        end = colon + 1 + int(data[i:colon])
        fields.append(data[colon + 1:end].decode("utf-8"))
        i = end
        if i < len(data):
            if data[i:i + 1] != b";":
                raise ValueError(f"Malformed length-prefixed value '{encoded}'.")
            i += 1
    return fields


def lane_target(lane_key: str) -> str | None:
    """The target named by an actor or thread lane, or None for a free lane."""
    fields = decode_length_prefixed(lane_key)
    return fields[1] if len(fields) >= 2 and fields[0] in (ACTOR_KIND, THREAD_KIND) else None


_NET_WHITESPACE = frozenset("\t\n\v\f\r \x85\xa0")


def _is_blank(s: str) -> bool:
    """.NET `string.IsNullOrWhiteSpace` for a non-null string."""
    return all(c in _NET_WHITESPACE or unicodedata.category(c) in ("Zs", "Zl", "Zp") for c in s)


def ingress_lane(ir: dict[str, Any], target: str, payload: dict[str, Any], envelope_id: str, correlation_id: str,
                 lane_concurrency: int = 1) -> str:
    """Lane for an envelope addressed to `target` (.NET `IngressLane.For`); raises ValueError for an undeclared target.
    Golden vectors: `tests/fixtures/ingress/lane-vectors.json`."""
    actor = next((a for a in ir.get("actors") or [] if a.get("name") == target), None)
    if actor is not None:
        if actor.get("isStateless"):
            return encode_length_prefixed(FREE_KIND, envelope_id)
        key = actor_instance_key(actor, payload)
        is_reentrant = bool(actor.get("isReentrant")) or any(
            bool(h.get("isReentrant")) for h in (actor.get("handlers") or []) if isinstance(h, dict)
        )
        if lane_concurrency > 1 and is_reentrant:
            digest = hashlib.sha256(envelope_id.encode("utf-8")).digest()
            slot = int.from_bytes(digest[:4], "big") % lane_concurrency
            return encode_length_prefixed(ACTOR_KIND, target, key, str(slot))
        return encode_length_prefixed(ACTOR_KIND, target, key)
    agent = next((a for a in ir.get("agents") or [] if a.get("name") == target), None)
    if agent is not None:
        thread = agent_thread_key(agent.get("threadByField"), payload, correlation_id)
        if thread is None:
            return encode_length_prefixed(FREE_KIND, envelope_id)
        return encode_length_prefixed(THREAD_KIND, target, thread)
    raise ValueError(f"Unknown actor or agent '{target}'.")


def agent_thread_key(thread_by: str | None, payload: dict[str, Any], correlation_id: str,
                     stringify: Callable[[Any], str | None] | None = None) -> str | None:
    """A threaded agent's thread key (.NET `ThreadKeyFor`): the payload value's text, or the correlation id when the
    value is missing, null, or blank. `0`, `False` and `0.0` are real keys. None when the agent is not threaded.
    The lane uses `canonical_key`; the engine's thread locks pass the text the engine keys its threads by."""
    if not thread_by or _is_blank(thread_by):
        return None
    value = payload.get(thread_by)
    text = None if value is None else (stringify or canonical_key)(value)
    return correlation_id if text is None or _is_blank(text) else text


_INT64_MIN, _INT64_MAX = -(2 ** 63), 2 ** 63 - 1


def canonical_key(value: Any) -> str | None:
    """Canonical text of a payload key value, pinned across runtimes (.NET `IngressLane.CanonicalKey`)."""
    if value is None:
        return None
    if isinstance(value, str):
        return value
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, int):
        return str(value) if _INT64_MIN <= value <= _INT64_MAX else format_double_r(float(value))
    if isinstance(value, float):
        return format_double_r(value)
    return _write_json(value, relaxed=True)


def format_double_r(d: float) -> str:
    """.NET `double.ToString("R", InvariantCulture)`: shortest round-trip digits, fixed notation for decimal
    exponents in (-5, 17), otherwise `d[.ddd]E+XX`."""
    if math.isnan(d):
        return "NaN"
    if math.isinf(d):
        return "Infinity" if d > 0 else "-Infinity"
    if d == 0:
        return "-0" if math.copysign(1.0, d) < 0 else "0"
    sign = "-" if d < 0 else ""
    t = Decimal(repr(abs(d))).as_tuple()
    raw = "".join(map(str, t.digits)).lstrip("0")
    digits = raw.rstrip("0")
    exp = len(digits) - 1 + int(t.exponent) + (len(raw) - len(digits))
    if -5 < exp < 17:
        if exp < 0:
            return f"{sign}0.{'0' * (-exp - 1)}{digits}"
        if len(digits) <= exp + 1:
            return sign + digits + "0" * (exp + 1 - len(digits))
        return f"{sign}{digits[:exp + 1]}.{digits[exp + 1:]}"
    mantissa = digits[0] + ("." + digits[1:] if len(digits) > 1 else "")
    return f"{sign}{mantissa}E{'+' if exp >= 0 else '-'}{abs(exp):02d}"


# ==================== .NET-compatible JSON writer ====================

_SHORT_ESCAPES = {"\\": "\\\\", "\n": "\\n", "\r": "\\r", "\t": "\\t", "\b": "\\b", "\f": "\\f"}
_HTML_SENSITIVE = frozenset("\"&'+<>`")
_RELAXED_FORBIDDEN = frozenset(("Zs", "Zl", "Zp", "Cc", "Cf", "Cs", "Co", "Cn"))


def _u(o: int) -> str:
    if o > 0xFFFF:
        o -= 0x10000
        return f"\\u{0xD800 + (o >> 10):04X}\\u{0xDC00 + (o & 0x3FF):04X}"
    return f"\\u{o:04X}"


def _escape(s: str, relaxed: bool) -> str:
    """`System.Text.Json` string escaping: `JavaScriptEncoder.Default` (ASCII only, HTML-sensitive characters escaped)
    or `UnsafeRelaxedJsonEscaping` (relaxed)."""
    out = ['"']
    for ch in s:
        o = ord(ch)
        if ch in _SHORT_ESCAPES:
            out.append(_SHORT_ESCAPES[ch])
        elif ch == '"' and relaxed:
            out.append('\\"')
        elif 0x20 <= o < 0x7F:
            out.append(_u(o) if not relaxed and ch in _HTML_SENSITIVE else ch)
        elif relaxed and 0x9F < o <= 0xFFFF and unicodedata.category(ch) not in _RELAXED_FORBIDDEN:
            out.append(ch)
        else:
            out.append(_u(o))
    out.append('"')
    return "".join(out)


def _write_json(value: Any, relaxed: bool = False, float_fraction: bool = False) -> str:
    """Compact JSON as `System.Text.Json` writes it. `float_fraction` keeps a fraction on integral floats (`1.0`),
    as `InboxEntryCodec.PayloadToJson` does; nested values in a lane key serialize like `JsonSerializer` (`1`)."""
    if value is None:
        return "null"
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, int):
        return str(value)
    if isinstance(value, float):
        if not math.isfinite(value):
            return _escape(format_double_r(value), relaxed)
        text = format_double_r(value)
        if float_fraction and "." not in text and "E" not in text:
            text += ".0"
        return text
    if isinstance(value, str):
        return _escape(value, relaxed)
    if isinstance(value, dict):
        return "{" + ",".join(f"{_escape(str(k), relaxed)}:{_write_json(v, relaxed, float_fraction)}" for k, v in value.items()) + "}"
    if isinstance(value, (list, tuple, set, frozenset)):
        items = sorted(value) if isinstance(value, (set, frozenset)) else value
        return "[" + ",".join(_write_json(v, relaxed, float_fraction) for v in items) + "]"
    return _escape(str(value), relaxed)


# ==================== entry model ====================

@dataclass(frozen=True)
class InboxAdmission:
    admitted_at_ms: int
    ingress_pod: str
    body_sha256: str
    law_sha256: str = ""
    contract_sha256: str = ""
    generation: int = 0
    traceparent: str | None = None
    authenticated: str = "none"
    response_mode: str = "sync"


@dataclass(frozen=True)
class InboxEntry:
    """One admitted envelope; timestamps are UTC epoch milliseconds."""
    scope: str
    envelope: OrgEnvelope
    lane_key: str
    lane_seq: int
    admission: InboxAdmission
    receipt_id_sha256: str
    status: str = InboxStatus.QUEUED
    attempts: int = 0
    next_attempt_at_ms: int | None = None
    outcome: str | None = None
    last_error: str | None = None
    executed_pod: str | None = None
    outputs_complete: bool = True
    handed_off_at_ms: int | None = None
    completed_at_ms: int | None = None
    expires_at_ms: int | None = None

    @property
    def envelope_id(self) -> str:
        return self.envelope.envelope_id


@dataclass(frozen=True)
class InboxOutput:
    """One org output (`emit ... -> External`). `root_envelope_id` is the inbox entry whose cascade emitted it; only that
    entry's receipt returns it. None when the emitting delivery had no inbox root (a reaper or timer)."""
    envelope_id: str
    correlation_id: str
    sender: str
    msg_type: str
    payload: dict[str, Any]
    emitted_at_ms: int
    root_envelope_id: str | None = None


@dataclass(frozen=True)
class InboxLimits:
    max_lane_depth: int
    max_depth: int
    exact_depth: bool = False


class InboxAdmitDecision:
    ADMITTED = "admitted"
    DUPLICATE = "duplicate"
    CONFLICT = "conflict"
    LANE_FULL = "lane_full"
    SCOPE_FULL = "scope_full"


@dataclass(frozen=True)
class InboxAdmitResult:
    decision: str
    entry: InboxEntry | None
    lane_position: int
    lane_depth: int
    scope_depth: int


@dataclass(frozen=True)
class InboxClaim:
    """A lease on the head of one lane; every later transition is fenced on `(owner, epoch)`."""
    scope: str
    lane_key: str
    seq: int
    owner: str
    epoch: int
    entry: InboxEntry


class InboxTransition:
    """Fenced transitions of a leased lane head."""

    @dataclass(frozen=True)
    class HandOff:
        outcome: str
        executed_pod: str

    @dataclass(frozen=True)
    class Complete:
        outcome: str
        executed_pod: str
        retention_sec: float

    @dataclass(frozen=True)
    class Fail:
        outcome: str
        error: str
        retention_sec: float
        outputs_complete: bool = True

    @dataclass(frozen=True)
    class Retry:
        next_attempt_at_ms: int
        error: str

    @dataclass(frozen=True)
    class Dead:
        error: str
        block_lane: bool
        retention_sec: float


@dataclass(frozen=True)
class InboxStats:
    depth: int = 0
    oldest_age_sec: float = 0.0
    handed_off: int = 0
    dead: int = 0
    top_lanes: tuple[tuple[str, int], ...] = ()
    lanes: int = 0


@dataclass(frozen=True)
class InboxPage:
    entries: list[InboxEntry]
    next_cursor: str | None


# ==================== codec ====================

def now_ms(clock: Callable[[], float] = time.time) -> int:
    return int(math.floor(clock() * 1000.0))


_EPOCH = datetime(1970, 1, 1, tzinfo=timezone.utc)


def format_timestamp(ms: int) -> str:
    dt = _EPOCH + timedelta(milliseconds=ms)
    return f"{dt:%Y-%m-%dT%H:%M:%S}.{ms % 1000:03d}Z"


def parse_timestamp(s: str) -> int:
    dt = datetime.fromisoformat(s.strip().replace("z", "Z"))
    if dt.tzinfo is None:
        dt = dt.replace(tzinfo=timezone.utc)
    delta = dt - _EPOCH
    return (delta.days * 86_400 + delta.seconds) * 1000 + delta.microseconds // 1000


def sha256_hex(data: str | bytes) -> str:
    return hashlib.sha256(data.encode("utf-8") if isinstance(data, str) else data).hexdigest()


def _ts(ms: int | None) -> str | None:
    return None if ms is None else format_timestamp(ms)


def entry_to_dict(e: InboxEntry) -> dict[str, Any]:
    env, adm = e.envelope, e.admission
    env_dict: dict[str, Any] = {
        "envelopeId": env.envelope_id,
        "correlationId": env.correlation_id,
        "sender": env.sender,
        "target": env.target,
        "msgType": env.msg_type,
        "payload": env.payload,
    }
    if env.root_envelope_id is not None:
        env_dict["rootEnvelopeId"] = env.root_envelope_id
    return {
        "schema": SCHEMA,
        "scope": e.scope,
        "envelope": env_dict,
        "lane": {"key": e.lane_key, "seq": e.lane_seq},
        "admission": {
            "admittedAtUtc": format_timestamp(adm.admitted_at_ms),
            "ingressPod": adm.ingress_pod,
            "bodySha256": adm.body_sha256,
            "lawSha256": adm.law_sha256,
            "contractSha256": adm.contract_sha256,
            "generation": adm.generation,
            "traceparent": adm.traceparent,
            "authenticated": adm.authenticated,
            "responseMode": adm.response_mode,
        },
        "receiptIdSha256": e.receipt_id_sha256,
        "status": e.status,
        "attempts": e.attempts,
        "nextAttemptAtUtc": _ts(e.next_attempt_at_ms),
        "outcome": e.outcome,
        "lastError": e.last_error,
        "executedPod": e.executed_pod,
        "outputsComplete": e.outputs_complete,
        "handedOffAtUtc": _ts(e.handed_off_at_ms),
        "completedAtUtc": _ts(e.completed_at_ms),
        "expiresAtUtc": _ts(e.expires_at_ms),
    }


def serialize_entry(e: InboxEntry) -> str:
    """Canonical `autoorg.ingress.v1` JSON, byte-identical to .NET `InboxEntryCodec.Serialize`: non-ASCII and
    HTML-sensitive characters stay as they are (`UnsafeRelaxedJsonEscaping`). Nothing hashes this text."""
    return _write_json(entry_to_dict(e), relaxed=True, float_fraction=True)


def serialize_payload(payload: dict[str, Any]) -> str:
    """.NET `InboxEntryCodec.SerializePayload`."""
    return _write_json(payload, relaxed=True, float_fraction=True)


def _str(o: dict[str, Any], name: str) -> str | None:
    v = o.get(name)
    return v if isinstance(v, str) else None


def _num(o: dict[str, Any], name: str, default: int = 0) -> int:
    v = o.get(name)
    return int(v) if isinstance(v, (int, float)) and not isinstance(v, bool) else default


def _opt_ts(o: dict[str, Any], name: str) -> int | None:
    s = _str(o, name)
    return None if s is None else parse_timestamp(s)


def parse_entry(data: str | dict[str, Any]) -> InboxEntry:
    """Parses `autoorg.ingress.v1`; an unknown schema version is an error."""
    root = json.loads(data) if isinstance(data, str) else data
    schema = root.get("schema") if isinstance(root, dict) else None
    if schema != SCHEMA:
        raise ValueError(f"Unsupported inbox entry schema '{schema}'. Expected '{SCHEMA}'.")
    env, lane, adm = root["envelope"], root["lane"], root["admission"]
    payload = env.get("payload")
    return InboxEntry(
        scope=root["scope"],
        envelope=OrgEnvelope(env["envelopeId"], env["correlationId"], env["sender"], env["target"], env["msgType"],
                             dict(payload) if isinstance(payload, dict) else {}, _str(env, "rootEnvelopeId")),
        lane_key=lane["key"],
        lane_seq=int(lane["seq"]),
        admission=InboxAdmission(
            admitted_at_ms=parse_timestamp(adm["admittedAtUtc"]),
            ingress_pod=_str(adm, "ingressPod") or "",
            body_sha256=_str(adm, "bodySha256") or "",
            law_sha256=_str(adm, "lawSha256") or "",
            contract_sha256=_str(adm, "contractSha256") or "",
            generation=_num(adm, "generation"),
            traceparent=_str(adm, "traceparent"),
            authenticated=_str(adm, "authenticated") or "none",
            response_mode=_str(adm, "responseMode") or "sync",
        ),
        receipt_id_sha256=_str(root, "receiptIdSha256") or "",
        status=_str(root, "status") or InboxStatus.QUEUED,
        attempts=_num(root, "attempts"),
        next_attempt_at_ms=_opt_ts(root, "nextAttemptAtUtc"),
        outcome=_str(root, "outcome"),
        last_error=_str(root, "lastError"),
        executed_pod=_str(root, "executedPod"),
        outputs_complete=root.get("outputsComplete") is not False,
        handed_off_at_ms=_opt_ts(root, "handedOffAtUtc"),
        completed_at_ms=_opt_ts(root, "completedAtUtc"),
        expires_at_ms=_opt_ts(root, "expiresAtUtc"),
    )


def output_to_dict(o: InboxOutput) -> dict[str, Any]:
    return {
        "envelopeId": o.envelope_id,
        "correlationId": o.correlation_id,
        "sender": o.sender,
        "msgType": o.msg_type,
        "payload": to_json_value(o.payload),
        "emittedAtUtc": format_timestamp(o.emitted_at_ms),
        "rootEnvelopeId": o.root_envelope_id,
    }


def serialize_output(o: InboxOutput) -> str:
    return _write_json(output_to_dict(o), relaxed=True, float_fraction=True)


def parse_output(data: str | dict[str, Any]) -> InboxOutput:
    r = json.loads(data) if isinstance(data, str) else data
    return InboxOutput(r["envelopeId"], r["correlationId"], r["sender"], r["msgType"], dict(r.get("payload") or {}),
                       parse_timestamp(r["emittedAtUtc"]), _str(r, "rootEnvelopeId"))


def write_json(value: Any) -> str:
    """Compact JSON with `System.Text.Json` default escaping (store documents shared with .NET)."""
    return _write_json(value, float_fraction=True)


# ==================== receipts ====================

def derive_receipt_id(secret: bytes, scope: str, envelope_id: str) -> str:
    """`rcpt_` + the first 128 bits of HMAC-SHA256(scope secret, LP(domain, scope, envelopeId)), lowercase hex."""
    mac = hmac.new(secret, encode_length_prefixed(RECEIPT_DOMAIN, scope, envelope_id).encode("utf-8"), hashlib.sha256).digest()
    return RECEIPT_PREFIX + mac[:16].hex()


def hash_receipt(receipt_id: str) -> str:
    return sha256_hex(receipt_id)


# ==================== options ====================

_PREFER_NUMBER = re.compile(r"\s*[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?\s*")


def format_seconds(x: float) -> str:
    """.NET `ToString("0.###", InvariantCulture)`."""
    text = format(Decimal(repr(float(x))).quantize(Decimal("0.001"), rounding=ROUND_HALF_UP), "f")
    text = text.rstrip("0").rstrip(".") if "." in text else text
    return "0" if text in ("", "-0") else text


@dataclass(frozen=True)
class IngressInboxOptions:
    """Validated `[ingress]` inbox settings (.NET `IngressInboxOptions`)."""
    async_by_default: bool = False
    sync_wait_sec: float | None = None
    max_prefer_wait_sec: float = 60.0
    release_at_handoff: bool = True
    max_lane_depth: int = 1000
    max_depth: int = 100_000
    dispatch_concurrency: int = 16
    cascade_concurrency: int = 64
    lease_sec: float = 30.0
    max_attempts: int = 8
    retry_backoff_min_sec: float = 1.0
    retry_backoff_max_sec: float = 300.0
    block_lane_on_poison: bool = False
    dedup_retention_sec: float = 24 * 3600.0
    dead_retention_sec: float = 168 * 3600.0
    require_idempotency_key: bool = False
    target_max_concurrency: dict[str, int] = field(default_factory=dict)
    target_lane_concurrency: dict[str, int] = field(default_factory=dict)
    exact_depth: bool = False

    @classmethod
    def from_bindings(cls, cfg: dict[str, Any] | None) -> IngressInboxOptions:
        """From an `[ingress]` table already checked by `bindings.validate_ingress_bindings`."""
        c = cfg or {}
        backoff = c.get("retry_backoff_sec") or [1, 300]
        sync_wait = float(c.get("sync_wait_sec", 0))

        def choice(key: str, default: str) -> str:
            return str(c.get(key, default)).strip()

        env_mode = os.environ.get("AORG_INGRESS_MODE")
        mode_val = env_mode.strip().lower() if env_mode and env_mode.strip() else choice("mode", "sync")
        if mode_val not in ("sync", "async"):
            raise ValueError(f"AORG_INGRESS_MODE must be 'sync' or 'async' (got {mode_val!r}).")

        return cls(
            async_by_default=mode_val == "async",
            sync_wait_sec=sync_wait if sync_wait > 0 else None,
            max_prefer_wait_sec=float(c.get("max_prefer_wait_sec", 60)),
            release_at_handoff=choice("lane_release", "handoff") != "completed",
            max_lane_depth=int(c.get("max_lane_depth", 1000)),
            max_depth=int(c.get("max_depth", 100_000)),
            dispatch_concurrency=int(c.get("dispatch_concurrency", 16)),
            cascade_concurrency=int(c.get("cascade_concurrency", 64)),
            lease_sec=float(c.get("lease_sec", 30)),
            max_attempts=int(c.get("max_attempts", 8)),
            retry_backoff_min_sec=float(backoff[0]),
            retry_backoff_max_sec=float(backoff[1]),
            block_lane_on_poison=choice("on_poison", "skip") == "block_lane",
            dedup_retention_sec=float(c.get("dedup_retention_hours", 24)) * 3600.0,
            dead_retention_sec=float(c.get("dead_retention_hours", 168)) * 3600.0,
            require_idempotency_key=bool(c.get("require_idempotency_key", False)),
            target_max_concurrency={
                name: int(t["max_concurrency"]) for name, t in (c.get("targets") or {}).items()
                if isinstance(t, dict) and int(t.get("max_concurrency", 0)) > 0
            },
            target_lane_concurrency={
                name: int(t["lane_concurrency"]) for name, t in (c.get("targets") or {}).items()
                if isinstance(t, dict) and int(t.get("lane_concurrency", 1)) > 1
            },
            exact_depth=bool(c.get("exact_depth", False)),
        )

    def resolve_wait(self, prefer_header: str | None) -> tuple[float | None, str | None]:
        """Seconds to wait before answering (None = until terminal) and the `Preference-Applied` value (RFC 7240)."""
        respond_async, wait = self.parse_prefer(prefer_header)
        if wait is not None:
            capped = min(wait, self.max_prefer_wait_sec)
            if self.sync_wait_sec is not None and not respond_async and not self.async_by_default:
                capped = min(capped, self.sync_wait_sec)
            applied = f"wait={format_seconds(capped)}"
            return capped, (f"respond-async, {applied}" if respond_async else applied)
        if respond_async:
            return 0.0, "respond-async"
        if self.async_by_default:
            return 0.0, None
        return self.sync_wait_sec, None

    @staticmethod
    def parse_prefer(header: str | None) -> tuple[bool, float | None]:
        respond_async, wait = False, None
        if not header or not header.strip():
            return False, None
        for raw in (p.strip() for p in header.split(",")):
            if not raw:
                continue
            token = raw.split(";", 1)[0].strip()
            if token.lower() == "respond-async":
                respond_async = True
            elif token.lower().startswith("wait="):
                text = token[5:].strip('"')
                if _PREFER_NUMBER.fullmatch(text):
                    w = float(text)
                    if math.isfinite(w) and w >= 0:
                        wait = w
        return respond_async, wait


# ==================== inbox ====================

STORE_UNAVAILABLE_MESSAGE = "The inbox store is unavailable."
"""The only text a client sees when the store fails (.NET `IngressInbox.StoreUnavailableMessage`)."""


class IngressRejectedError(Exception):
    """An inbox admission was refused; hosts reply `status_code` (400, 409, 429, 503) and `Retry-After` when set."""
    IDEMPOTENCY_CONFLICT = "idempotency_conflict"
    LANE_FULL = "lane_full"
    SCOPE_FULL = "scope_full"
    UNAVAILABLE = "inbox_unavailable"
    SHUTTING_DOWN = "shutting_down"
    INVALID_PAYLOAD = "invalid_payload"

    def __init__(self, status_code: int, code: str, retry_after_sec: int | None, message: str) -> None:
        super().__init__(message)
        self.status_code = status_code
        self.code = code
        self.retry_after_sec = retry_after_sec


@dataclass(frozen=True)
class IngressSubmission:
    envelope: OrgEnvelope
    body_sha256: str
    ingress_pod: str
    authenticated: str = "none"
    response_mode: str = "sync"
    traceparent: str | None = None


@dataclass(frozen=True)
class IngressAdmitted:
    entry: InboxEntry
    receipt_id: str
    duplicate: bool
    lane_position: int


@dataclass
class IngressHandoff:
    """Result of `submit_external_with_handoff`: the root's outcome and its not-yet-delivered descendants
    (`(actor_name, key, batch)`). `cascade_on_owner` means another pod committed the root and drains its cascade.
    `interrupts` holds outer-graph results parked on an approval `interrupt()`. `root_envelope_id` attributes the
    cascade's External outputs to its inbox entry; `incomplete` means part of the cascade is known to be left to another
    deliverer (a skipped batch, or a redelivered root whose first delivery still has batches pending)."""
    outcome: str
    pending: list[tuple[str, str, dict[str, Any]]] = field(default_factory=list)
    executed_pod: str = ""
    cascade_on_owner: bool = False
    interrupts: list[dict[str, Any]] = field(default_factory=list)
    root_envelope_id: str | None = None
    incomplete: bool = False


@dataclass(frozen=True)
class InboxEntryOutputs:
    """The outputs an entry's cascade emitted, and whether that list is known to be whole (.NET `InboxEntryOutputs`)."""
    outputs: list[InboxOutput]
    complete: bool


def validate_external_route(ir: dict[str, Any], target: str, sender: str, msg_type: str) -> str | None:
    """Mirrors .NET `ExternalIngressGuard.ValidateRoute`: an actor needs a handler for `msg_type` admitting `sender`;
    an agent must list `msg_type` in `receives`. Hosts answer an error with 422."""
    actor = next((a for a in ir.get("actors") or [] if a.get("name") == target), None)
    if actor is not None:
        if not any(h.get("msgType") == msg_type and (sender in (h.get("allowedSources") or []) or "*" in (h.get("allowedSources") or []))
                   for h in actor.get("handlers") or []):
            return f"OrgFabric Routing ACL Deny: '{sender}' is not permitted to send '{msg_type}' to actor '{target}'."
        return None
    agent = next((a for a in ir.get("agents") or [] if a.get("name") == target), None)
    if agent is not None and msg_type not in (agent.get("receives") or []):
        return f"OrgFabric Routing ACL Deny: Agent '{target}' does not accept message '{msg_type}'."
    return None


class IngressInbox:
    """Durable ingress inbox for one org scope (.NET `IngressInbox`): admission (dedup, lane and scope depth, receipts),
    the output log fed by the engine's `on_external_output` hook, completion waits, and the `IngressDispatcher`.

    `engine` provides `ir`, `bundle`, `submit_external_with_handoff`, `deliver_pending`, `on_external_output`, and
    optionally `record_ingress_event`. Handlers added with `add_interrupt_handler` (and `on_interrupt`) receive
    `(correlation_id, result)` for outer-graph results parked on a LangGraph `interrupt()` gate so hosts can register them."""

    def __init__(
        self,
        engine: Any,
        store: Any,
        options: IngressInboxOptions | dict[str, Any] | None = None,
        scope: str | None = None,
        pod_id: str | None = None,
        clock: Callable[[], float] | None = None,
        owns_store: bool = False,
        recover_outboxes: bool = False,
    ) -> None:
        # Hosts without their own stale-batch reaper (standalone ingress, the visualizer) set `recover_outboxes` so a
        # cascade whose delivery failed after the handoff is still finished: startup recovery, then the reaper's 2 s
        # tick for batches older than 3 s. Hosts that run the reaper themselves leave it off.
        self.recover_outboxes = recover_outboxes
        self.engine = engine
        self.store = store
        self.options = options if isinstance(options, IngressInboxOptions) else IngressInboxOptions.from_bindings(options)
        if self.options.target_lane_concurrency:
            from .bindings import validate_ingress_targets_for_ir
            validate_ingress_targets_for_ir(
                {"ingress": {"targets": {k: {"lane_concurrency": v} for k, v in self.options.target_lane_concurrency.items()}}},
                engine.ir,
            )
        self.scope = scope or str(engine.ir.get("name") or "")
        self.pod_id = pod_id or socket.gethostname()
        self.clock = clock or time.time
        self.on_interrupt: Callable[[str, dict[str, Any]], None] | None = None
        self._interrupt_handlers: list[Callable[[str, dict[str, Any]], None]] = []
        self._owns_store = owns_store
        self._secret: bytes | None = None
        self._stopping = False
        self._closed = False
        self._changed = threading.Condition()
        self._generation = 0
        self.dispatcher = IngressDispatcher(self, engine)
        self._prev_output_hook = engine.on_external_output
        self._output_hook = self._make_output_hook(self._prev_output_hook)
        engine.on_external_output = self._output_hook
        self._telemetry: OrgTelemetry = getattr(engine, "telemetry", None) or OrgTelemetry()
        self._org_attrs: dict[str, str] = {"org.name": self.scope}
        ingress_metrics().register_inbox(self)

    def _make_output_hook(self, prev: Callable[[dict[str, Any]], None] | None) -> Callable[[dict[str, Any]], None]:
        def hook(ev: dict[str, Any]) -> None:
            self.store.append_output(self.scope, InboxOutput(
                str(ev.get("envelope_id") or ""), str(ev.get("correlation_id") or ""), str(ev.get("sender") or ""),
                str(ev.get("msg_type") or ""), dict(ev.get("payload") or {}), now_ms(self.clock), ev.get("root_envelope_id") or None))
            if prev is not None:
                prev(ev)
        return hook

    def add_interrupt_handler(self, handler: Callable[[str, dict[str, Any]], None]) -> Callable[[], None]:
        """Subscribes a host (ingress server, visualizer) to parked approval gates; returns an unsubscribe."""
        with self._changed:
            self._interrupt_handlers.append(handler)

        def remove() -> None:
            with self._changed:
                if handler in self._interrupt_handlers:
                    self._interrupt_handlers.remove(handler)
        return remove

    def interrupt_handlers(self) -> list[Callable[[str, dict[str, Any]], None]]:
        with self._changed:
            handlers = list(self._interrupt_handlers)
        return ([self.on_interrupt] if self.on_interrupt is not None else []) + handlers

    def event(self, correlation_id: str, kind: str, detail: str) -> None:
        record = getattr(self.engine, "record_ingress_event", None)
        if record is not None:
            record(correlation_id, kind, detail)

    def start(self) -> None:
        self.dispatcher.start()

    def receipt_id_for(self, envelope_id: str) -> str:
        if self._secret is None:
            self._secret = self.store.get_scope_secret(self.scope)
        return derive_receipt_id(self._secret, self.scope, envelope_id)

    def admit(self, submission: IngressSubmission) -> IngressAdmitted:
        """Admits one submission or raises `IngressRejectedError`; never runs the envelope on the caller."""
        env = submission.envelope
        with self._telemetry.start_span("org.ingress.admit", {
            "org.name": self.scope,
            "org.envelope_id": env.envelope_id,
            "org.correlation_id": env.correlation_id,
        }) as span:
            if self._stopping:
                span.set_attribute("org.ingress.decision", "rejected")
                ingress_metrics().rejected({**self._org_attrs, "reason": IngressRejectedError.SHUTTING_DOWN})
                raise self._reject(503, IngressRejectedError.SHUTTING_DOWN, 1, "The server is shutting down; retry on another replica.")
            # A payload its declared types can't hold (e.g. an Int beyond int32) is the client's error: refuse it before it is queued.
            messages = {m["name"]: m for m in self.engine.ir.get("messages") or []}
            try:
                env = replace(env, payload=coerce_payload(messages, env.msg_type, env.payload))
            except OrgValueTypeError as exc:
                span.set_attribute("org.ingress.decision", "rejected")
                ingress_metrics().rejected({**self._org_attrs, "reason": IngressRejectedError.INVALID_PAYLOAD})
                raise IngressRejectedError(400, IngressRejectedError.INVALID_PAYLOAD, None, str(exc)) from exc
            if env.root_envelope_id is None:
                env = replace(env, root_envelope_id=env.envelope_id)
            lc = self.options.target_lane_concurrency.get(env.target, 1)
            lane = ingress_lane(self.engine.ir, env.target, env.payload, env.envelope_id, env.correlation_id, lane_concurrency=lc)
            span.set_attribute("org.lane", lane)
            bundle = self.engine.bundle
            try:
                receipt_id = self.receipt_id_for(env.envelope_id)
                entry = InboxEntry(
                    self.scope, env, lane, 0,
                    InboxAdmission(now_ms(self.clock), submission.ingress_pod, submission.body_sha256,
                                   str(bundle.get("lawSha256") or ""), str(bundle.get("contractSha256") or ""), 0,
                                   submission.traceparent, submission.authenticated, submission.response_mode),
                    hash_receipt(receipt_id))
                result = self.store.try_admit(entry, InboxLimits(self.options.max_lane_depth, self.options.max_depth, self.options.exact_depth))
            except Exception as exc:
                # The detail (connection strings, hosts, SDK text) stays server-side: log and flight recorder.
                _log.exception("inbox store admission failed for %s/%s", self.scope, env.envelope_id)
                self.event(env.correlation_id, "INGRESS_STORE_ERROR", f"{env.envelope_id}: {type(exc).__name__}: {exc}")
                span.set_attribute("org.ingress.decision", "rejected")
                ingress_metrics().rejected({**self._org_attrs, "reason": IngressRejectedError.UNAVAILABLE})
                raise self._reject(503, IngressRejectedError.UNAVAILABLE, 1, STORE_UNAVAILABLE_MESSAGE) from exc

            if result.decision == InboxAdmitDecision.ADMITTED:
                span.set_attribute("org.ingress.decision", "admitted")
                ingress_metrics().admitted(self._org_attrs)
                self.event(env.correlation_id, "INGRESS_QUEUED", f"{env.msg_type} -> {env.target} lane position {result.lane_position}")
                if result.lane_position == 0:
                    self.dispatcher.try_dispatch_lane(lane, env.target)
                self.dispatcher.signal()
                return IngressAdmitted(result.entry, receipt_id, False, result.lane_position)
            if result.decision == InboxAdmitDecision.DUPLICATE:
                span.set_attribute("org.ingress.decision", "duplicate")
                self.event(env.correlation_id, "INGRESS_DEDUP", f"duplicate envelope {env.envelope_id} ({result.entry.status})")
                return IngressAdmitted(result.entry, receipt_id, True, result.lane_position)
            if result.decision == InboxAdmitDecision.CONFLICT:
                span.set_attribute("org.ingress.decision", "conflict")
                ingress_metrics().rejected({**self._org_attrs, "reason": IngressRejectedError.IDEMPOTENCY_CONFLICT})
                raise self._reject(409, IngressRejectedError.IDEMPOTENCY_CONFLICT, None,
                                   f"Envelope '{env.envelope_id}' was already admitted with a different body.")
            if result.decision == InboxAdmitDecision.LANE_FULL:
                span.set_attribute("org.ingress.decision", "rejected")
                ingress_metrics().rejected({**self._org_attrs, "reason": IngressRejectedError.LANE_FULL})
                raise self._reject(429, IngressRejectedError.LANE_FULL, self.dispatcher.retry_after_sec(result.lane_depth),
                                   f"The lane for this key is full ({result.lane_depth} of {self.options.max_lane_depth} entries).")
            span.set_attribute("org.ingress.decision", "rejected")
            ingress_metrics().rejected({**self._org_attrs, "reason": IngressRejectedError.SCOPE_FULL})
            raise self._reject(503, IngressRejectedError.SCOPE_FULL,
                               self.dispatcher.retry_after_sec(result.scope_depth, self.options.dispatch_concurrency),
                               f"The inbox is full ({result.scope_depth} of {self.options.max_depth} entries).")

    def _reject(self, status: int, code: str, retry_after: int | None, message: str) -> IngressRejectedError:
        self.event("system", "INGRESS_REJECTED", f"{code}: {message}")
        return IngressRejectedError(status, code, retry_after, message)

    def wait_for_terminal(self, envelope_id: str, timeout_sec: float | None) -> InboxEntry | None:
        """Waits until the entry is terminal or `timeout_sec` elapses (None = no limit); returns its latest state."""
        deadline = None if timeout_sec is None else time.monotonic() + timeout_sec
        poll = min(self.store.safety_reconcile_sec, 1.0)
        while True:
            with self._changed:
                seen = self._generation
            entry = self.store.get(self.scope, envelope_id)
            if entry is None or InboxStatus.is_terminal(entry.status) or self._closed:
                return entry
            remaining = deadline - time.monotonic() if deadline is not None else poll
            if remaining <= 0:
                return entry
            with self._changed:
                if self._generation == seen:
                    self._changed.wait(min(remaining, poll))

    def notify_changed(self, envelope_id: str | None = None) -> None:
        with self._changed:
            self._generation += 1
            self._changed.notify_all()

    def find_by_receipt(self, receipt_id: str) -> InboxEntry | None:
        if not receipt_id or not receipt_id.startswith(RECEIPT_PREFIX):
            return None
        entry = self.store.find_by_receipt(self.scope, hash_receipt(receipt_id))
        return entry if entry is not None and entry.scope == self.scope else None

    def outputs_for(self, entry: InboxEntry) -> list[InboxOutput]:
        """Outputs attributed to `entry`: emitted by its own cascade, never by another entry that reused its correlation id."""
        return self.entry_outputs(entry).outputs

    def entry_outputs(self, entry: InboxEntry) -> InboxEntryOutputs:
        """The outputs attributed to `entry` and whether they are known to be all of them: not when the entry finished
        without its cascade (a sweep, a skipped batch) or its correlation has outputs no entry can claim (a reaper)."""
        found = self.store.list_outputs(self.scope, entry.envelope.correlation_id, entry.admission.admitted_at_ms)
        return InboxEntryOutputs([o for o in found if o.root_envelope_id == entry.envelope_id],
                                 entry.outputs_complete and all(o.root_envelope_id is not None for o in found))

    @property
    def shared_store(self) -> bool:
        """Every replica reads and writes the same entries (`multi-writer`), so a cluster owner can complete them."""
        return "multi-writer" in self.store.capabilities.split(";")

    def complete_forwarded_root(self, envelope_id: str) -> bool:
        """Called by a cluster owner once the cascade of an inbox root it committed drained: completes the shared entry
        (`outputsComplete = true`), waiting briefly for the ingress pod to record `handed_off`."""
        deadline = time.monotonic() + max(self.options.lease_sec, 30.0)
        while True:
            entry = self.store.get(self.scope, envelope_id)
            if entry is None or InboxStatus.is_terminal(entry.status):
                return False
            if entry.status == InboxStatus.HANDED_OFF:
                completed = self.store.complete(self.scope, envelope_id, True, self.options.dedup_retention_sec)
                if completed:
                    self.event(entry.envelope.correlation_id, "INGRESS_COMPLETED", f"{envelope_id} cascade drained on {self.pod_id}")
                self.notify_changed(envelope_id)
                return completed
            if time.monotonic() >= deadline:
                return False
            time.sleep(0.05)

    def receipt(self, entry: InboxEntry, receipt_id: str) -> dict[str, Any]:
        """The receipt document (`GET /inbox/{receiptId}`)."""
        outputs = (self.entry_outputs(entry) if entry.status in (InboxStatus.HANDED_OFF, InboxStatus.COMPLETED)
                   else InboxEntryOutputs([], entry.outputs_complete))
        complete = outputs.complete if entry.status == InboxStatus.COMPLETED else None
        if entry.status == InboxStatus.FAILED and entry.outcome == InboxOutcome.BUDGET_EXCEEDED and not entry.outputs_complete:
            complete = False
        return {
            "receiptId": receipt_id,
            "status": entry.status,
            "outcome": entry.outcome,
            "correlationId": entry.envelope.correlation_id,
            "envelopeId": entry.envelope_id,
            "target": entry.envelope.target,
            "msgType": entry.envelope.msg_type,
            "attempts": entry.attempts,
            "admittedAt": format_timestamp(entry.admission.admitted_at_ms),
            "handedOffAt": _ts(entry.handed_off_at_ms),
            "completedAt": _ts(entry.completed_at_ms),
            "lastError": self.public_error(entry),
            "lanePosition": self.store.lane_position(self.scope, entry.envelope_id),
            "externalOutputs": [{"sender": o.sender, "msgType": o.msg_type, "payload": o.payload} for o in outputs.outputs],
            "outputsComplete": complete,
        }

    @staticmethod
    def public_error(entry: InboxEntry) -> str | None:
        """The error a submitter may see (.NET `IngressInbox.PublicError`): route, contract, and removal errors verbatim;
        anything internal (exceptions behind retries, dead letters, `internal_error`) as "Internal server error."."""
        if entry.last_error is None:
            return None
        if entry.outcome in (InboxOutcome.ACL_DENIED, InboxOutcome.CONTRACT_VIOLATION, InboxOutcome.ENSURES_VIOLATION,
                             InboxOutcome.BUDGET_EXCEEDED, InboxOutcome.TARGET_REMOVED, InboxOutcome.ORG_DELETED):
            return entry.last_error
        return "Internal server error."

    @staticmethod
    def terminal_status_code(entry: InboxEntry) -> int:
        """200 completed, 404 target removed, 422 route/contract/ensures/budget, 409 cancelled, else 500."""
        if entry.status == InboxStatus.COMPLETED:
            return 200
        if entry.status == InboxStatus.CANCELLED:
            return 409
        if entry.status == InboxStatus.FAILED and entry.outcome == InboxOutcome.TARGET_REMOVED:
            return 404
        if entry.status == InboxStatus.FAILED and entry.outcome in (
                InboxOutcome.ACL_DENIED, InboxOutcome.CONTRACT_VIOLATION, InboxOutcome.ENSURES_VIOLATION, InboxOutcome.BUDGET_EXCEEDED):
            return 422
        return 500

    def receipt_retry_after_sec(self, lane_position: int | None) -> int:
        return self.dispatcher.retry_after_sec(max(1, (lane_position or 0) + 1))

    def health(self) -> dict[str, Any]:
        s = self.dispatcher.cached_stats
        return {"enabled": True, "depth": s.depth, "oldestAgeSec": s.oldest_age_sec, "dead": s.dead,
                "handedOff": s.handed_off, "dispatcherRunning": self.dispatcher.running,
                "dispatching": self.dispatcher.dispatching, "cascading": self.dispatcher.cascading}

    def stop(self, grace_sec: float = 3.0) -> None:
        """Stops admitting, then stops the dispatcher, releasing leases it could not finish within `grace_sec`."""
        self._stopping = True
        self.dispatcher.stop(grace_sec)

    def close(self) -> None:
        if self._closed:
            return
        self.stop(3.0)
        self._closed = True
        if getattr(self.engine, "on_external_output", None) is self._output_hook:
            self.engine.on_external_output = self._prev_output_hook
        self.notify_changed()
        if self._owns_store:
            try:
                self.store.close()
            except Exception:
                _log.exception("Closing the inbox store failed")

    def __enter__(self) -> IngressInbox:
        return self

    def __exit__(self, *args: Any) -> None:
        self.close()


_shared_lock = threading.Lock()
_shared: weakref.WeakKeyDictionary[Any, list[Any]] = weakref.WeakKeyDictionary()


def acquire_shared_inbox(engine: Any, create: Callable[[], IngressInbox | None]) -> IngressInbox | None:
    """The one inbox every host in this process (ingress server, visualizer) uses for `engine`, created by `create` on
    first use: json_dir and sqlite stores are single-writer caches, so two inboxes over one store would diverge."""
    with _shared_lock:
        try:
            held = _shared.get(engine)
        except TypeError:
            return create()
        if held is not None and not held[0]._closed:
            held[1] += 1
            return held[0]
        inbox = create()
        if inbox is not None:
            _shared[engine] = [inbox, 1]
        return inbox


def release_shared_inbox(engine: Any, inbox: IngressInbox) -> None:
    """Closes a shared inbox once the last host that acquired it released it."""
    with _shared_lock:
        try:
            held = _shared.get(engine)
        except TypeError:
            held = None
        if held is not None and held[0] is inbox:
            held[1] -= 1
            if held[1] > 0:
                return
            del _shared[engine]
    inbox.close()


# ==================== dispatcher ====================

_EWMA_ALPHA = 0.2
# The appliance's stale-batch reaper cadence: a 2 s tick redelivering batches pending at least 3 s.
OUTBOX_REAP_INTERVAL_SEC = 2.0
OUTBOX_REAP_MIN_AGE_SEC = 3.0


def classify_violation(message: str) -> str:
    if "acl deny" in message.lower():
        return InboxOutcome.ACL_DENIED
    if message.startswith("Budget"):
        return InboxOutcome.BUDGET_EXCEEDED
    if "ensures" in message.lower():
        return InboxOutcome.ENSURES_VIOLATION
    return InboxOutcome.CONTRACT_VIOLATION


def budget_exceeded_error(env: OrgEnvelope) -> str:
    """The receiver's budget refused the root (.NET `IngressDispatcher.BudgetExceededError`): a non-retryable failure (422)."""
    return f"Budget exceeded for correlation '{env.correlation_id}' at '{env.target}'."


def _non_retryable_outcome(exc: BaseException) -> str | None:
    """Route, contract, `ensures`, and budget failures, and a rendezvous owner's 404/422: retrying would re-run
    pre-commit judges, tools, and externs for nothing."""
    message = str(exc)
    if isinstance(exc, _TOOL_BUDGET_ERRORS):
        return InboxOutcome.BUDGET_EXCEEDED
    if isinstance(exc, OrgAclDeniedError):
        return InboxOutcome.ACL_DENIED
    if isinstance(exc, (OrgContractViolationError, PermissionError)):
        return classify_violation(message)
    if isinstance(exc, RuntimeError) and message.startswith("Peer '"):
        if "(404)" in message:
            return InboxOutcome.TARGET_REMOVED
        if "(422)" in message:
            return classify_violation(message)
    return None


class _Run:
    __slots__ = ("claim", "lost", "renewing", "abandoned")

    def __init__(self, claim: InboxClaim) -> None:
        self.claim = claim
        self.lost = threading.Event()
        self.renewing = True
        self.abandoned = False


class IngressDispatcher:
    """Leased lane-head dispatcher for one inbox (.NET `IngressDispatcher`), modeled on `ReminderScheduler`: claims up
    to `dispatch_concurrency` free lane heads (skipping targets at `max_concurrency`, pausing while the cascade pool is
    full), renews each lease every `lease_sec/3`, and releases the lane at the durable receiver point. Retries use
    full-jitter exponential backoff; after `max_attempts` the entry is dead-lettered and `on_poison` decides whether
    the lane moves on. Shutdown releases unfinished leases so a peer takes over at once."""

    def __init__(self, inbox: IngressInbox, engine: Any) -> None:
        self._inbox = inbox
        self._engine = engine
        self.owner = f"{socket.gethostname()}:{os.getpid()}:{uuid.uuid4().hex}"
        self._lock = threading.Lock()
        self._wake = threading.Event()
        self._stop_claiming = threading.Event()
        self._hard_stop = threading.Event()
        self._loop: threading.Thread | None = None
        self._renewer: threading.Thread | None = None
        self._unsub: Callable[[], None] | None = None
        self._threads: set[threading.Thread] = set()
        self._runs: set[_Run] = set()
        self._target_inflight: dict[str, int] = {}
        self._dispatching = 0
        self._cascading = 0
        self._ewma_sec: float | None = None
        self._last_housekeeping = float("-inf")
        self._last_stats = float("-inf")
        self.cached_stats = InboxStats()
        self.handoff_sweep_age_sec = max(300.0, inbox.options.lease_sec * 10)
        self.housekeeping_interval_sec = 30.0

    @property
    def _opts(self) -> IngressInboxOptions:
        return self._inbox.options

    @property
    def _store(self) -> Any:
        return self._inbox.store

    @property
    def running(self) -> bool:
        return self._loop is not None and self._loop.is_alive() and not self._stop_claiming.is_set()

    @property
    def dispatching(self) -> int:
        return self._dispatching

    @property
    def cascading(self) -> int:
        return self._cascading

    def start(self) -> None:
        with self._lock:
            if self._loop is not None:
                return
            scope = self._inbox.scope
            self._unsub = self._store.start_wakeup_listener(lambda s: self.signal() if s == scope else None)
            self._loop = threading.Thread(target=self._run_loop, name="aorg-inbox-dispatch", daemon=True)
            self._renewer = threading.Thread(target=self._renew_loop, name="aorg-inbox-renew", daemon=True)
            self._loop.start()
            self._renewer.start()
            if self._inbox.recover_outboxes:
                threading.Thread(target=self._recover_outboxes, name="aorg-inbox-recovery", daemon=True).start()

    def _recover_outboxes(self) -> None:
        """Startup recovery, then the stale-batch reaper (.NET `IngressDispatcher.RecoverOutboxesAsync`)."""
        recover = getattr(self._engine, "recover_pending_outboxes", None)
        reap = getattr(self._engine, "recover_stale_distributed_outboxes", None)
        if recover is not None:
            try:
                recover()
            except Exception:
                _log.exception("Startup outbox recovery failed")
        while reap is not None and not self._stop_claiming.wait(OUTBOX_REAP_INTERVAL_SEC):
            try:
                reap(OUTBOX_REAP_MIN_AGE_SEC)
            except Exception:
                _log.exception("Stale outbox recovery failed")

    def signal(self) -> None:
        self._wake.set()

    def retry_after_sec(self, depth: int, parallelism: int = 1) -> int:
        """`ceil(depth x ewma service time / parallelism)` clamped to [1, 300] s."""
        ewma = self._ewma_sec / max(1, parallelism) if self._ewma_sec is not None else None
        return compute_retry_after_sec(ewma, max(1, int(depth)))

    def _run_loop(self) -> None:
        safety = self._store.safety_reconcile_sec
        while not self._stop_claiming.is_set():
            try:
                self._wake.clear()
                self._claim_and_run()
                self._housekeeping()
                self._wake.wait(safety)
            except Exception:
                _log.exception("Inbox dispatch cycle failed")
                self._stop_claiming.wait(safety)

    def _claim_and_run(self) -> None:
        while not self._stop_claiming.is_set():
            reserved = self._reserve(None)
            if reserved is None:
                return
            slots, targets, excluded = reserved
            claims: list[InboxClaim] = []
            try:
                claims = self._store.claim_lane_heads(self._inbox.scope, self.owner, slots, self._opts.lease_sec, excluded)
            finally:
                self._settle(slots, targets, claims)
            if not claims:
                return
            for claim in claims:
                self._launch(claim)

    def _reserve(self, target: str | None) -> tuple[int, dict[str, int], list[str]] | None:
        """Atomically reserves dispatch slots for one claim (.NET `IngressDispatcher.Reserve`) so the loop and the inline
        fast path never overrun `dispatch_concurrency` or a target's `max_concurrency`. `target` reserves one slot for an
        inline claim; None reserves a batch no larger than any capped target's remaining capacity, held for each of them."""
        caps = self._opts.target_max_concurrency
        with self._lock:
            excluded = [t for t, m in caps.items() if self._target_inflight.get(t, 0) >= m]
            slots = min(1 if target is not None else self._opts.dispatch_concurrency,
                        self._opts.dispatch_concurrency - self._dispatching, self._opts.cascade_concurrency - self._cascading)
            if slots <= 0 or (target is not None and target in excluded):
                return None
            capped = ([t for t, m in caps.items() if m > self._target_inflight.get(t, 0)] if target is None
                      else [target] if target in caps else [])
            for t in capped:
                slots = min(slots, caps[t] - self._target_inflight.get(t, 0))
            targets = {t: slots for t in capped}
            self._dispatching += slots
            for t, n in targets.items():
                self._target_inflight[t] = self._target_inflight.get(t, 0) + n
            return slots, targets, excluded

    def _settle(self, slots: int, targets: dict[str, int], claims: list[InboxClaim]) -> None:
        """Keeps the reserved slots the claims use and returns the rest."""
        with self._lock:
            self._dispatching -= slots - len(claims)
            for t, n in targets.items():
                self._target_inflight[t] = self._target_inflight.get(t, 0) - (n - sum(1 for c in claims if c.entry.envelope.target == t))
            for c in claims:
                t = c.entry.envelope.target
                if t not in targets:
                    self._target_inflight[t] = self._target_inflight.get(t, 0) + 1

    def try_dispatch_lane(self, lane_key: str, target: str | None = None) -> None:
        """Inline fast path: claims and runs the lane head right away when this pod has a free slot. `target` names the
        head's target for free lanes, whose key does not, so per-target caps still apply."""
        if self._loop is None or self._stop_claiming.is_set():
            return
        reserved = self._reserve(target or lane_target(lane_key) or "")
        if reserved is None:
            return
        slots, targets, _ = reserved
        claims: list[InboxClaim] = []
        try:
            claim = self._store.try_claim_lane(self._inbox.scope, lane_key, self.owner, self._opts.lease_sec)
            if claim is not None:
                claims.append(claim)
        except Exception:
            pass
        finally:
            self._settle(slots, targets, claims)
        if not claims:
            self.signal()
        for claim in claims:
            self._launch(claim)

    def _launch(self, claim: InboxClaim) -> None:
        """Runs a claim whose dispatch and target slots `_settle` already counted."""
        self._spawn(lambda: self._run_claim(claim), "aorg-inbox-run")

    def _spawn(self, fn: Callable[[], None], name: str) -> None:
        def body() -> None:
            try:
                fn()
            finally:
                with self._lock:
                    self._threads.discard(threading.current_thread())
        t = threading.Thread(target=body, name=name, daemon=True)
        with self._lock:
            self._threads.add(t)
        t.start()

    def _renew_loop(self) -> None:
        period = max(0.05, self._opts.lease_sec / 3)
        while not self._hard_stop.wait(period):
            with self._lock:
                runs = [r for r in self._runs if r.renewing and not r.lost.is_set()]
            for run in runs:
                try:
                    held = self._store.renew(run.claim, self._opts.lease_sec)
                except Exception:
                    continue
                if not held and run.renewing:
                    run.lost.set()

    def _run_claim(self, claim: InboxClaim) -> None:
        entry = claim.entry
        env = entry.envelope
        run = _Run(claim)
        with self._lock:
            self._runs.add(run)
        slot_held = [True]

        def free_slot() -> None:
            if not slot_held[0]:
                return
            slot_held[0] = False
            with self._lock:
                self._dispatching -= 1
                self._target_inflight[env.target] = max(0, self._target_inflight.get(env.target, 0) - 1)
            self.signal()

        started = time.monotonic()
        metrics = ingress_metrics()
        org_attrs = self._inbox._org_attrs
        metrics.attempt(org_attrs)
        if entry.attempts == 1:
            metrics.queue_wait((now_ms(self._inbox.clock) - entry.admission.admitted_at_ms) / 1000.0, org_attrs)
        with self._inbox._telemetry.start_span("org.ingress.dispatch", {
            "org.name": self._inbox.scope,
            "org.envelope_id": env.envelope_id,
            "org.correlation_id": env.correlation_id,
            "org.lane": claim.lane_key,
            "org.attempt": entry.attempts,
        }) as span:
            try:
                if entry.attempts > self._opts.max_attempts:
                    self._dead_letter(run, entry.last_error or "The lease expired on every attempt.")
                    return
                from .ingress import validate_external_ingress, validate_external_ingress_target
                ir = self._engine.ir
                target_err = validate_external_ingress_target(ir, env.target)
                if target_err is not None:
                    span.set_attribute("org.outcome", InboxOutcome.TARGET_REMOVED)
                    self._finish(run, InboxTransition.Fail(InboxOutcome.TARGET_REMOVED, target_err, self._opts.dedup_retention_sec))
                    return
                route_err = validate_external_ingress(ir, env.sender, env.msg_type) or validate_external_route(ir, env.target, env.sender, env.msg_type)
                if route_err is not None:
                    span.set_attribute("org.outcome", InboxOutcome.ACL_DENIED)
                    self._finish(run, InboxTransition.Fail(InboxOutcome.ACL_DENIED, route_err, self._opts.dedup_retention_sec))
                    return

                # `lane_release = "completed"` holds the lane until the cascade drained everywhere. Handoff mode lets a
                # cluster owner answer at its commit only when it can complete the entry in a store this pod shares.
                await_forwarded = not self._opts.release_at_handoff or not self._inbox.shared_store
                handoff = self._engine.submit_external_with_handoff(env, await_forwarded_cascade=await_forwarded)
                self._report_interrupts(env.correlation_id, handoff.interrupts)
                service = time.monotonic() - started
                metrics.handoff_latency(service, org_attrs)
                with self._lock:
                    self._ewma_sec = service if self._ewma_sec is None else self._ewma_sec + _EWMA_ALPHA * (service - self._ewma_sec)
                pod = handoff.executed_pod or self._inbox.pod_id
                span.set_attribute("org.outcome", handoff.outcome)

                if handoff.outcome == InboxOutcome.BUDGET_EXCEEDED:
                    self._finish(run, InboxTransition.Fail(InboxOutcome.BUDGET_EXCEEDED, budget_exceeded_error(env),
                                                           self._opts.dedup_retention_sec))
                    return

                if self._opts.release_at_handoff:
                    run.renewing = False
                    if not self._store.transition(claim, InboxTransition.HandOff(handoff.outcome, pod)):
                        self._lease_lost(entry)
                        # The batches are durable and lease-protected; delivering them now only saves the reaper's delay.
                        self._spawn(lambda: self._deliver_quietly(handoff), "aorg-inbox-cascade")
                        return
                    self._inbox.event(env.correlation_id, "INGRESS_HANDOFF", f"{env.envelope_id} {handoff.outcome} on {pod}")
                    with self._lock:
                        self._cascading += 1
                    free_slot()
                    self._cascade(entry, handoff)
                else:
                    self._report_interrupts(env.correlation_id, self._engine.deliver_pending(handoff, await_forwarded_cascade=True))
                    if not handoff.incomplete:
                        self._finish(run, InboxTransition.Complete(handoff.outcome, pod, self._opts.dedup_retention_sec))
                    else:
                        # Another deliverer owns part of the cascade: release the lane without claiming the cascade finished.
                        self._finish(run, InboxTransition.HandOff(handoff.outcome, pod))
                        self._store.complete(self._inbox.scope, env.envelope_id, False, self._opts.dedup_retention_sec)
                        self._inbox.notify_changed(env.envelope_id)
                    metrics.end_to_end((now_ms(self._inbox.clock) - entry.admission.admitted_at_ms) / 1000.0, org_attrs)
                    self._inbox.event(env.correlation_id, "INGRESS_HANDOFF", f"{env.envelope_id} {handoff.outcome} on {pod} (completed)")
            except Exception as exc:
                if run.abandoned:
                    return
                outcome = _non_retryable_outcome(exc)
                if outcome is not None:
                    span.set_attribute("org.outcome", outcome)
                    self._finish(run, InboxTransition.Fail(
                        outcome, str(exc), self._opts.dedup_retention_sec, outputs_complete=not isinstance(exc, _TOOL_BUDGET_ERRORS)))
                elif entry.attempts >= self._opts.max_attempts:
                    self._dead_letter(run, str(exc))
                else:
                    cap = min(self._opts.retry_backoff_max_sec, self._opts.retry_backoff_min_sec * 2 ** max(0, entry.attempts - 1))
                    next_at = now_ms(self._inbox.clock) + int(random.random() * cap * 1000)
                    run.renewing = False
                    if self._store.transition(claim, InboxTransition.Retry(next_at, str(exc))):
                        self._inbox.event(env.correlation_id, "INGRESS_RETRY", f"{env.envelope_id} attempt {entry.attempts} failed: {exc}")
                    else:
                        self._lease_lost(entry)
            finally:
                run.renewing = False
                with self._lock:
                    self._runs.discard(run)
                free_slot()

    def _report_interrupts(self, correlation_id: str, results: list[dict[str, Any]] | None) -> None:
        handlers = self._inbox.interrupt_handlers()
        for res in results or []:
            if isinstance(res, dict) and "__interrupt__" in res:
                for callback in handlers:
                    try:
                        callback(correlation_id, res)
                    except Exception:
                        _log.exception("Registering a parked approval gate for %s failed", correlation_id)

    def _deliver_quietly(self, handoff: IngressHandoff) -> None:
        try:
            self._engine.deliver_pending(handoff)
        except Exception:
            pass

    def _cascade(self, entry: InboxEntry, handoff: IngressHandoff) -> None:
        corr = entry.envelope.correlation_id
        with self._inbox._telemetry.start_span("org.ingress.cascade", {
            "org.name": self._inbox.scope,
            "org.envelope_id": entry.envelope_id,
            "org.correlation_id": corr,
        }):
            try:
                if handoff.cascade_on_owner:
                    # The owner pod drains the cascade and completes the shared entry; the handed-off sweep covers its crash.
                    self._inbox.event(corr, "INGRESS_CASCADE_ON_OWNER", f"{entry.envelope_id} on {handoff.executed_pod}")
                    return
                heartbeat = threading.Event()
                threading.Thread(target=self._renew_handoff, args=(entry.envelope_id, heartbeat), name="aorg-inbox-heartbeat",
                                 daemon=True).start()
                try:
                    self._report_interrupts(corr, self._engine.deliver_pending(handoff, await_forwarded_cascade=True))
                finally:
                    heartbeat.set()
                # Skipped batches, or a redelivered root whose first delivery still owns batches, leave the cascade to others.
                self._store.complete(self._inbox.scope, entry.envelope_id, not handoff.incomplete, self._opts.dedup_retention_sec)
                ingress_metrics().end_to_end((now_ms(self._inbox.clock) - entry.admission.admitted_at_ms) / 1000.0, self._inbox._org_attrs)
            except _TOOL_BUDGET_ERRORS as exc:
                # The root already committed and released its lane. Its dead-lettered suffix cannot complete.
                self._inbox.event(corr, "INGRESS_BUDGET_EXCEEDED", f"{entry.envelope_id}: {exc}")
                self._store.complete(self._inbox.scope, entry.envelope_id, False, self._opts.dedup_retention_sec)
            except Exception as exc:
                # The pending batches are durable; the stale-batch reaper (or startup recovery) delivers them and the
                # handed-off sweep completes the entry with outputsComplete = false.
                self._inbox.event(corr, "INGRESS_CASCADE_DEFERRED", f"{entry.envelope_id}: {exc}")
            finally:
                with self._lock:
                    self._cascading -= 1
                self._inbox.notify_changed(entry.envelope_id)
                self.signal()

    def _renew_handoff(self, envelope_id: str, stop: threading.Event) -> None:
        """Keeps this pod's claim on a handed-off entry whose cascade it drains, so the handed-off sweep, which completes
        only entries whose worker's lease expired, never mistakes a long cascade for an orphan."""
        period = max(0.05, self._opts.lease_sec / 3)
        while not stop.is_set() and not self._hard_stop.is_set():
            try:
                self._store.renew_handoff(self._inbox.scope, envelope_id, self._opts.lease_sec)
            except Exception:
                pass
            stop.wait(period)

    def _finish(self, run: _Run, transition: Any) -> None:
        run.renewing = False
        claim = run.claim
        if not self._store.transition(claim, transition):
            self._lease_lost(claim.entry)
            return
        if isinstance(transition, InboxTransition.Fail):
            self._inbox.event(claim.entry.envelope.correlation_id, "INGRESS_FAILED",
                              f"{claim.entry.envelope_id} {transition.outcome}: {transition.error}")
        self._inbox.notify_changed(claim.entry.envelope_id)

    def _dead_letter(self, run: _Run, error: str) -> None:
        run.renewing = False
        claim = run.claim
        block = self._opts.block_lane_on_poison
        if not self._store.transition(claim, InboxTransition.Dead(error, block, self._opts.dead_retention_sec)):
            self._lease_lost(claim.entry)
            return
        ingress_metrics().dead_lettered(self._inbox._org_attrs)
        self._inbox.event(claim.entry.envelope.correlation_id, "INGRESS_DEAD",
                          f"{claim.entry.envelope_id} after {claim.entry.attempts} attempts{' (lane blocked)' if block else ''}: {error}")
        self._inbox.notify_changed(claim.entry.envelope_id)

    def _lease_lost(self, entry: InboxEntry) -> None:
        ingress_metrics().lease_lost(self._inbox._org_attrs)
        self._inbox.event(entry.envelope.correlation_id, "INGRESS_LEASE_LOST",
                          f"{entry.envelope_id} lane lease was taken over; the new holder redelivers it")

    def _housekeeping(self) -> None:
        now = time.monotonic()
        if now - self._last_stats >= 1.0:
            self._last_stats = now
            try:
                self.cached_stats = self._store.stats(self._inbox.scope, 10)
            except Exception:
                pass
        if now - self._last_housekeeping < self.housekeeping_interval_sec:
            return
        self._last_housekeeping = now
        try:
            self._store.sweep_handed_off(self._inbox.scope, self.handoff_sweep_age_sec, self._opts.dedup_retention_sec)
            self._store.purge_expired(self._opts.dedup_retention_sec, 1000)
        except Exception:
            _log.exception("Inbox housekeeping failed")

    def refresh_stats(self) -> InboxStats:
        self.cached_stats = self._store.stats(self._inbox.scope, 10)
        return self.cached_stats

    def stop(self, grace_sec: float = 3.0) -> None:
        """Stops claiming, lets in-flight work finish within `grace_sec`, then releases the leases still held."""
        self._stop_claiming.set()
        self._wake.set()
        if self._unsub is not None:
            try:
                self._unsub()
            except Exception:
                pass
            self._unsub = None
        loop = self._loop
        if loop is not None and loop is not threading.current_thread():
            loop.join(timeout=max(1.0, grace_sec))
        deadline = time.monotonic() + grace_sec
        while time.monotonic() < deadline:
            with self._lock:
                busy = bool(self._runs)
            if not busy:
                break
            time.sleep(0.02)
        with self._lock:
            unfinished = list(self._runs)
        for run in unfinished:
            run.abandoned = True
            run.renewing = False
            run.lost.set()
            try:
                self._store.release(run.claim)
            except Exception:
                pass
        self._hard_stop.set()
        renewer = self._renewer
        if renewer is not None and renewer is not threading.current_thread():
            renewer.join(timeout=2.0)
