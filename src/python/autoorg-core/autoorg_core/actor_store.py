"""Canonical actor records and atomic state/batch persistence."""
from __future__ import annotations

from contextlib import AbstractContextManager, nullcontext
from copy import deepcopy
from dataclasses import asdict, dataclass, field
from datetime import datetime, timedelta, timezone
import hashlib
import json
import logging
import os
from pathlib import Path
import sqlite3
import struct
import threading
import time
import uuid
import warnings
from typing import Any, Callable

from . import atomic_files
from .bindings import ActorStoreBindingEntry, resolve_path
from .effects import decode_effect_ledger
from .kernel import ActorInstanceState, OrgEnvelope
from .outbox_retry import BatchFailure, advance, apply_failure, clear_failure, is_failed, parse_utc, recoverable
from .value_types import set_member, to_json_value


def identity_digest(*parts: str) -> str:
    digest = hashlib.sha256()
    for part in parts:
        encoded = part.encode("utf-8")
        digest.update(struct.pack(">I", len(encoded)))
        digest.update(encoded)
    return digest.hexdigest()


def hashed_name(value: str) -> str:
    readable = "".join(c if c.isascii() and (c.isalnum() or c in "-_") else "_" for c in value)[:24]
    return f"{readable}_{hashlib.sha256(value.encode('utf-8')).hexdigest()}"


def _json_fields(fields: dict[str, Any]) -> dict[str, Any]:
    return to_json_value(fields)


def _envelope_wire(e: OrgEnvelope) -> dict[str, Any]:
    wire = {
        "envelope_id": e.envelope_id,
        "correlation_id": e.correlation_id,
        "sender": e.sender,
        "target": e.target,
        "msg_type": e.msg_type,
        "payload": e.payload,
    }
    if e.root_envelope_id is not None:
        wire["root_envelope_id"] = e.root_envelope_id
    return to_json_value(wire)


def _serialize_state(state: ActorInstanceState) -> dict[str, Any]:
    return {
        "fields": _json_fields(state.fields),
        **({"actor_version": state.actor_version} if state.actor_version is not None else {}),
        "set_fields": sorted(k for k, v in state.fields.items() if isinstance(v, set)),
        "processed_ids": sorted(state.processed_envelope_ids),
        **({"effect_ledger": sorted(state.effect_ledger)} if state.effect_ledger else {}),
        "stashed_envelopes": [_envelope_wire(e) for e in state.stashed_envelopes],
    }


def _check_actor_keys(record: dict[str, Any]) -> None:
    # Only wire records have reserved names. Fields, payloads and arguments are application data.
    for name in record:
        if name == "processed_envelope_ids" or any("A" <= c <= "Z" for c in name):
            raise ValueError(f"Unsupported actor key {name!r}. Use snake_case and state.processed_ids")


def _deserialize_state(raw: dict[str, Any]) -> ActorInstanceState:
    _check_actor_keys(raw)
    if "actor_version" in raw and not isinstance(raw["actor_version"], str):
        raise ValueError("Actor version must be a string")
    fields = deepcopy(raw["fields"])
    if not isinstance(fields, dict):
        raise ValueError("Actor fields must be an object")
    for name in ("set_fields", "processed_ids"):
        if not isinstance(raw[name], list) or not all(isinstance(v, str) for v in raw[name]):
            raise ValueError(f"Actor {name} must be an array of strings")
    if not isinstance(raw["stashed_envelopes"], list):
        raise ValueError("Actor stashed_envelopes must be an array")
    for name in raw["set_fields"]:
        values = fields[name]
        if not isinstance(values, list):
            raise ValueError("Actor sets must be arrays")
        try:
            fields[name] = {set_member(x) for x in values}
        except (TypeError, ValueError) as exc:
            raise ValueError("Invalid actor set member") from exc
    return ActorInstanceState(
        fields=fields,
        actor_version=raw.get("actor_version"),
        processed_envelope_ids=set(raw["processed_ids"]),
        effect_ledger=decode_effect_ledger(raw.get("effect_ledger", [])),
        stashed_envelopes=[decode_envelope(e) for e in raw["stashed_envelopes"]],
    )


def decode_envelope(raw: dict[str, Any]) -> OrgEnvelope:
    _check_actor_keys(raw)
    for name in ("envelope_id", "correlation_id", "sender", "target", "msg_type"):
        if not isinstance(raw[name], str):
            raise ValueError(f"Envelope {name} must be a string")
    if not isinstance(raw["payload"], dict):
        raise ValueError("Envelope payload must be an object")
    root_id = raw.get("root_envelope_id")
    if root_id is not None and not isinstance(root_id, str):
        raise ValueError("Envelope root_envelope_id must be a string")
    return OrgEnvelope(
        envelope_id=raw["envelope_id"],
        correlation_id=raw["correlation_id"],
        sender=raw["sender"],
        target=raw["target"],
        msg_type=raw["msg_type"],
        payload=deepcopy(raw["payload"]),
        root_envelope_id=root_id,
    )


@dataclass
class PersistedActorEntry:
    actor_name: str
    key: str
    state: ActorInstanceState
    pending_batches: list[dict[str, Any]] = field(default_factory=list)


_EFFECT_FIELDS = {
    "invoke_tool": ("idempotency_key", "tool_name", "op_name", "args"),
    "emit": ("envelope",),
    "assign_role_task": ("role_name", "task_name", "context_args", "bound_hash", "response_envelope"),
    "escalate": ("role_name", "reason"),
    "append_memory": ("memory_name", "entry"),
    "curate_memory": ("memory_name", "entry"),
    "schedule_timer": ("timer_name", "after_duration", "every_duration"),
    "cancel_timer": ("timer_name",),
    "schedule_reminder": ("reminder_name", "after_duration", "every_duration"),
    "cancel_reminder": ("reminder_name",),
}


class UnknownEmitTargetError(RuntimeError):
    """Raised when an internal emit addresses a target that does not exist (e.g. removed by a hot-swap)."""

    def __init__(self, target: str, sender: str, msg_type: str, correlation_id: str = "") -> None:
        super().__init__(f"Emit target '{target}' does not exist (from '{sender}', msg '{msg_type}').")
        self.target = target
        self.sender = sender
        self.msg_type = msg_type
        self.correlation_id = correlation_id


def _normalize_batch(batch: dict[str, Any]) -> dict[str, Any]:
    out = deepcopy(batch)
    if out.get("attempts", 0) == 0:
        out.pop("attempts", None)
    if out.get("last_error") is None:
        out.pop("last_error", None)
    if out.get("never_sent") is not True:
        out.pop("never_sent", None)
    if not out.get("dead", False):
        out.pop("dead", None)
    if out.get("limited_attempts", 0) == 0:
        out.pop("limited_attempts", None)
    if (out.get("failed_effect") or 0) <= (out.get("delivered_through") or 0):
        out.pop("failed_effect", None)
    for name in ("first_failed_at_utc", "next_attempt_at_utc"):
        if out.get(name) is None:
            out.pop(name, None)
    return out


def _validate_batch(batch: dict[str, Any]) -> None:
    _check_actor_keys(batch)
    for name in ("batch_id", "input_envelope_id", "correlation_id", "created_at_utc", "law_sha256"):
        if not isinstance(batch[name], str):
            raise ValueError(f"Batch {name} must be a string")
    created = datetime.fromisoformat(batch["created_at_utc"].replace("Z", "+00:00"))
    if created.utcoffset() != timedelta(0):
        raise ValueError("Batch timestamp must be UTC")
    if not isinstance(batch["approval_fields"], dict):
        raise ValueError("Batch approval_fields must be an object")
    if not isinstance(batch["memory_groups"], list) or not all(isinstance(g, str) for g in batch["memory_groups"]):
        raise ValueError("Batch memory_groups must contain strings")
    if "attempts" in batch:
        if type(batch["attempts"]) is not int or batch["attempts"] < 0:
            raise ValueError("Batch attempts must be a non-negative integer")
    if "last_error" in batch and batch["last_error"] is not None:
        if not isinstance(batch["last_error"], str):
            raise ValueError("Batch last_error must be a string or null")
    if "dead" in batch:
        if not isinstance(batch["dead"], bool):
            raise ValueError("Batch dead must be a boolean")
    for name in ("effects", "replay_envelopes"):
        if not isinstance(batch[name], list):
            raise ValueError(f"Batch {name} must be an array")
    for name in ("first_failed_at_utc", "next_attempt_at_utc"):
        if batch.get(name) is not None and parse_utc(batch[name]).utcoffset() != timedelta(0):
            raise ValueError(f"Batch {name} must be a UTC timestamp")
    for opt in ("delivered_through", "hop_count", "limited_attempts", "failed_effect"):
        if opt in batch and batch[opt] is not None:
            if type(batch[opt]) is not int or batch[opt] < 0:
                raise ValueError(f"Batch {opt} must be a non-negative integer")
    for envelope in batch["replay_envelopes"]:
        decode_envelope(envelope)
    for effect in batch["effects"]:
        _check_actor_keys(effect)
        kind = effect["kind"]
        if kind not in _EFFECT_FIELDS:
            raise ValueError(f"Unknown actor effect kind {kind!r}")
        if not isinstance(effect["effect_id"], str):
            raise ValueError("Effect identity must be a string")
        for name in _EFFECT_FIELDS[kind]:
            value = effect[name]
            if name in ("envelope", "response_envelope"):
                decode_envelope(value)
            elif name in ("args", "context_args"):
                if not isinstance(value, dict):
                    raise ValueError(f"Effect {name} must be an object")
            elif name == "every_duration" and value is None:
                continue
            elif not isinstance(value, str):
                raise ValueError(f"Effect {name} must be a string")


def serialize_actor_entry(entry: PersistedActorEntry) -> dict[str, Any]:
    raw = {
        "schema_version": 1,
        "actor_name": entry.actor_name,
        "key": entry.key,
        "state": _serialize_state(entry.state),
        "pending_batches": [_normalize_batch(b) for b in entry.pending_batches],
    }
    _deserialize_entry(raw)
    json.dumps(raw, allow_nan=False)
    return raw


def _deserialize_entry(raw: dict[str, Any]) -> PersistedActorEntry:
    _check_actor_keys(raw)
    if type(raw.get("schema_version")) is not int or raw["schema_version"] != 1:
        raise ValueError("Unsupported actor schema_version; expected 1")
    for name in ("actor_name", "key"):
        if not isinstance(raw[name], str):
            raise ValueError(f"Actor {name} must be a string")
    batches = raw["pending_batches"]
    if not isinstance(batches, list):
        raise ValueError("Actor pending_batches must be an array")
    for batch in batches:
        _validate_batch(batch)
    json.dumps(raw, allow_nan=False)
    return PersistedActorEntry(raw["actor_name"], raw["key"], _deserialize_state(raw["state"]), deepcopy(batches))


def materialize_batch(
    org_name: str, actor_name: str, key: str, envelope: OrgEnvelope,
    state: ActorInstanceState, outbox: list[dict[str, Any]], replay: list[OrgEnvelope],
    law_sha256: str, memory_groups: list[str], key_field: str | None,
    hop_count: int = 0,
) -> dict[str, Any] | None:
    if not outbox and not replay:
        return None
    batch_id = "batch_" + identity_digest("autoorg.batch.v1", org_name, actor_name, key, envelope.envelope_id)
    root_id = envelope.root_envelope_id
    effects = []
    for ordinal, item in enumerate(outbox):
        effect_id = "effect_" + identity_digest("autoorg.effect.v1", batch_id, str(ordinal))
        digest = effect_id.removeprefix("effect_")
        kind = item["kind"]
        effect: dict[str, Any] = {"effect_id": effect_id, "kind": kind}
        if kind == "irreversible_tool":
            effect.update(kind="invoke_tool", idempotency_key=item["idempotency_key"],
                          tool_name=item["tool"], op_name=item["op"], args=to_json_value(item["args"]))
        elif kind == "emit":
            effect["envelope"] = _envelope_wire(OrgEnvelope("emit_" + digest, envelope.correlation_id,
                                                            actor_name, item["target"], item["msg_type"], item["payload"], root_id))
        elif kind == "assign_role_task":
            effect.update(
                role_name=item["role"],
                task_name=item["task"],
                context_args=to_json_value(item.get("context_args") or {}),
                bound_hash=item.get("bound_hash") or "",
                response_envelope=_envelope_wire(OrgEnvelope(
                    "rt_" + digest, envelope.correlation_id, item["role"], actor_name,
                    item["task"], {key_field or "task_id": key, "role": item["role"], "hash": item.get("bound_hash") or ""}, root_id)),
            )
        elif kind == "escalate":
            effect.update(role_name=item["role"], reason=item["reason"])
        elif kind in ("append_memory", "curate_memory"):
            effect.update(memory_name=item["memory"], entry=item["entry"])
        elif kind in ("schedule_timer", "cancel_timer", "schedule_reminder", "cancel_reminder"):
            for name in _EFFECT_FIELDS[kind]:
                effect[name] = item[name]
        else:
            raise ValueError(f"Unknown actor effect kind {kind!r}")
        effects.append(effect)
    batch = {
        "batch_id": batch_id, "input_envelope_id": envelope.envelope_id,
        "correlation_id": envelope.correlation_id,
        "created_at_utc": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "law_sha256": law_sha256, "memory_groups": list(memory_groups),
        "approval_fields": _json_fields(state.fields), "effects": effects,
        "replay_envelopes": [_envelope_wire(e) for e in replay],
    }
    if hop_count > 0:
        batch["hop_count"] = int(hop_count)
    _validate_batch(batch)
    return batch


_log = logging.getLogger(__name__)


class ActorLeaseLostError(RuntimeError):
    """The distributed actor lock expired or was taken over before the turn committed; nothing was written,
    so the turn must be retried rather than committed."""


_HELD_LEASES = threading.local()


def held_lease(scope: Any) -> "LeaseLock | None":
    """The lease the current thread holds for `scope` (a store-defined actor identity), if any."""
    return getattr(_HELD_LEASES, "by_scope", {}).get(scope)


class LeaseLock(AbstractContextManager[None]):
    """Renewable lease lock over a conditional-write store (Cosmos `_etag`, Azure Table ETag).

    `try_acquire(owner, expires_at)` returns a version handle or None while another live lease
    exists; `renew(handle, owner, expires_at)` returns a new handle or None if the lease was lost;
    `release(handle, owner)` drops it. A heartbeat renews the lease so long turns keep it. While held,
    the lease is registered for `scope` on the entering thread so the store can fence its writes with it."""

    def __init__(
        self,
        name: str,
        try_acquire: Callable[[str, float], Any],
        renew: Callable[[Any, str, float], Any],
        release: Callable[[Any, str], None],
        ttl_sec: float = 30.0,
        wait_sec: float = 120.0,
        scope: Any = None,
    ) -> None:
        self._name = name
        self._try_acquire, self._renew, self._release = try_acquire, renew, release
        self._ttl, self._wait = ttl_sec, wait_sec
        self._scope = scope
        self._owner = uuid.uuid4().hex
        self._handle: Any = None
        self._lost = False
        self._mutex = threading.Lock()
        self._stop = threading.Event()
        self._heartbeat: threading.Thread | None = None

    def __enter__(self) -> None:
        deadline = time.time() + self._wait
        delay = 0.02
        while True:
            self._handle = self._try_acquire(self._owner, time.time() + self._ttl)
            if self._handle is not None:
                break
            if time.time() >= deadline:
                raise TimeoutError(f"Timed out waiting for distributed actor lock '{self._name}'")
            time.sleep(delay)
            delay = min(delay * 2, 0.5)
        if self._scope is not None:
            if not hasattr(_HELD_LEASES, "by_scope"):
                _HELD_LEASES.by_scope = {}
            _HELD_LEASES.by_scope[self._scope] = self
        self._heartbeat = threading.Thread(target=self._renew_loop, name="aorg-actor-lease", daemon=True)
        self._heartbeat.start()
        return None

    def _renew_loop(self) -> None:
        while not self._stop.wait(self._ttl / 3):
            with self._mutex:
                if self._lost:
                    return
                try:
                    handle = self._renew(self._handle, self._owner, time.time() + self._ttl)
                except Exception:
                    _log.exception("Renewing distributed actor lock '%s' failed", self._name)
                    continue
                if handle is None:
                    self._lost = True
                    _log.error("Distributed actor lock '%s' was lost before the turn finished", self._name)
                    return
                self._handle = handle

    def fenced_write(self, write: Callable[[Any, str, float], Any]) -> None:
        """Runs `write(handle, owner, expires_at)` with no renewal racing it. `write` must commit atomically
        with a conditional renewal of this lease and return the renewed handle, or raise
        `ActorLeaseLostError` when the lease no longer matches `handle`."""
        with self._mutex:
            if self._lost:
                raise ActorLeaseLostError(f"Distributed actor lock '{self._name}' was lost; the turn was not committed")
            try:
                self._handle = write(self._handle, self._owner, time.time() + self._ttl)
            except ActorLeaseLostError:
                self._lost = True
                raise

    def __exit__(self, *exc: Any) -> None:
        self._stop.set()
        if self._heartbeat is not None:
            self._heartbeat.join()
        if self._scope is not None and held_lease(self._scope) is self:
            del _HELD_LEASES.by_scope[self._scope]
        try:
            self._release(self._handle, self._owner)
        except Exception:
            _log.exception("Releasing distributed actor lock '%s' failed; it expires after its lease", self._name)
        return None


class BatchLeaseTable:
    """Process-local outbox batch leases for stores that only one process mutates (mirrors .NET)."""

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._leases: dict[tuple[str, str, str], tuple[str, float]] = {}
        # Batches that their holder is changing, and in how many calls. Nobody else can claim them meanwhile.
        self._changing: dict[tuple[str, str, str], int] = {}

    def try_claim(self, actor_name: str, key: str, batch_id: str, owner: str, lease_sec: float, now: float) -> bool:
        with self._lock:
            held = self._leases.get((actor_name, key, batch_id))
            if held is not None and held[0] != owner and held[1] > now:
                return False
            if (actor_name, key, batch_id) in self._changing and (held is None or held[0] != owner):
                return False
            self._leases[(actor_name, key, batch_id)] = (owner, now + lease_sec)
            return True

    def is_held_by(self, actor_name: str, key: str, batch_id: str, owner: str, now: float) -> bool:
        with self._lock:
            held = self._leases.get((actor_name, key, batch_id))
            return held is not None and held[0] == owner and held[1] > now

    def run_if_held_by(
        self, actor_name: str, key: str, batch_id: str, owner: str, now: float, fn: Callable[[], bool]
    ) -> bool:
        """Runs `fn` if the owner's lease is live, and keeps others from taking the batch until it returns. Other batches
        aren't blocked, because `fn` can have to wait for a file."""
        batch = (actor_name, key, batch_id)
        with self._lock:
            held = self._leases.get(batch)
            if held is None or held[0] != owner or held[1] <= now:
                return False
            self._changing[batch] = self._changing.get(batch, 0) + 1
        try:
            return fn()
        finally:
            with self._lock:
                self._changing[batch] -= 1
                if not self._changing[batch]:
                    del self._changing[batch]

    def release(self, actor_name: str, key: str, batch_id: str, owner: str | None = None) -> None:
        with self._lock:
            held = self._leases.get((actor_name, key, batch_id))
            if held is not None and (owner is None or held[0] == owner):
                del self._leases[(actor_name, key, batch_id)]


_LEASE_TABLES: dict[str, BatchLeaseTable] = {}
_LEASE_TABLES_LOCK = threading.Lock()


def _find_batch(entry: PersistedActorEntry | None, batch_id: str) -> dict[str, Any] | None:
    return next((b for b in entry.pending_batches if b["batch_id"] == batch_id), None) if entry is not None else None


def _update_batch(entry: PersistedActorEntry, batch_id: str, delivered_through: int | None) -> bool:
    """Mutate the current record inside the store's lease-fenced transaction."""
    for index, batch in enumerate(entry.pending_batches):
        if batch["batch_id"] == batch_id:
            if delivered_through is None:
                del entry.pending_batches[index]
            elif delivered_through > int(batch.get("delivered_through", 0) or 0):
                advance(batch, delivered_through)
            return True
    return False


class ActorStateStore:
    is_distributed = False
    capabilities = {"durability": "backend-defined", "turn_coordination": "single-writer",
                    "atomic_batches": True, "delivery": "at-least-once"}

    def load_all(self) -> list[PersistedActorEntry]:
        raise NotImplementedError

    def load_one(self, actor_name: str, key: str) -> PersistedActorEntry | None:
        raise NotImplementedError

    def acquire_distributed_lock(self, actor_name: str, key: str) -> AbstractContextManager[None]:
        return nullcontext()

    def get_pending_outbox_stats(self) -> tuple[int, float]:
        """Cheap backlog summary `(pending_batches, oldest_pending_age_seconds)` without full deserialization."""
        return (0, 0.0)

    def _mutate(self, actor_name: str, key: str, mutation: Callable[[PersistedActorEntry | None], PersistedActorEntry | None]) -> None:
        raise NotImplementedError

    def commit(self, actor_name: str, key: str, state: ActorInstanceState, batch: dict[str, Any] | None) -> None:
        detached = _deserialize_state(_serialize_state(state))
        if batch is not None:
            _validate_batch(batch)
        def mutate(current: PersistedActorEntry | None) -> PersistedActorEntry:
            batches = deepcopy(current.pending_batches) if current else []
            if batch is not None and not any(b["batch_id"] == batch["batch_id"] for b in batches):
                batches.append(deepcopy(batch))
            return PersistedActorEntry(actor_name, key, detached, batches)
        self._mutate(actor_name, key, mutate)

    def save_state(self, actor_name: str, key: str, state: ActorInstanceState) -> None:
        self.commit(actor_name, key, state, None)

    def acknowledge(self, actor_name: str, key: str, batch_id: str, owner: str | None = None) -> bool:
        """Return whether the batch was removed. An owner must hold the live delivery lease."""
        if owner is not None:
            removed = self._write_claimed_batch(
                actor_name, key, batch_id, owner, lambda entry: _update_batch(entry, batch_id, None),
            )
            if removed:
                self.release_batch_claim(actor_name, key, batch_id, owner)
            return removed

        removed = False

        def mutate(current: PersistedActorEntry | None) -> PersistedActorEntry | None:
            nonlocal removed
            removed = current is not None and _update_batch(current, batch_id, None)
            return current

        self._mutate(actor_name, key, mutate)
        self._drop_batch_claim(actor_name, key, batch_id, owner)
        return removed

    def record_batch_failure(
        self, actor_name: str, key: str, batch_id: str, failure: BatchFailure, *, owner: str | None = None,
    ) -> dict[str, Any] | None:
        """Counts a failed attempt, and stores its error and the time of the next one. Without a next one the batch is parked
        as `dead`. Returns the updated batch, or None if it was already acknowledged or `owner` lost its lease."""
        updated: dict[str, Any] | None = None

        def mutate(current: PersistedActorEntry | None) -> PersistedActorEntry | None:
            nonlocal updated
            updated = None
            batch = _find_batch(current, batch_id)
            if batch is not None:
                apply_failure(batch, failure)
                updated = deepcopy(batch)
            return current

        if owner is not None:
            def apply(current: PersistedActorEntry) -> bool:
                mutate(current)
                return updated is not None
            if not self._write_claimed_batch(actor_name, key, batch_id, owner, apply):
                return None
        else:
            self._mutate(actor_name, key, mutate)
        if updated is not None and updated.get("dead"):
            self._drop_batch_claim(actor_name, key, batch_id, owner)
        return updated

    def requeue_batch(
        self, actor_name: str, key: str, batch_id: str, owner: str, *, dead: bool, restart_window: bool,
        delivered_through: int = 0,
    ) -> bool:
        """Makes a batch due now, with a new count of attempts. `dead` is the state it must be in: dead, or failed and tried
        again by itself. False when it isn't, or when `owner` no longer holds a live lease on it. `restart_window` also
        forgets when it first failed, because someone checked that repeating it is safe."""
        def apply(current: PersistedActorEntry) -> bool:
            batch = _find_batch(current, batch_id)
            if batch is None or not is_failed(batch, dead):
                return False
            if delivered_through:
                # Record a verified success and requeue the suffix in the same fenced write.
                advance(batch, delivered_through)
            clear_failure(batch, keep_first=not restart_window)
            batch.pop("dead", None)
            return True

        return self._write_claimed_batch(actor_name, key, batch_id, owner, apply)

    def discard_dead_batch(self, actor_name: str, key: str, batch_id: str) -> bool:
        """Explicitly discards a dead batch (admin action)."""
        discarded = False

        def mutate(current: PersistedActorEntry | None) -> PersistedActorEntry | None:
            nonlocal discarded
            if current is None:
                return None
            if any(b["batch_id"] == batch_id and b.get("dead") for b in current.pending_batches):
                current.pending_batches = [b for b in current.pending_batches if b["batch_id"] != batch_id]
                discarded = True
            return current

        self._mutate(actor_name, key, mutate)
        if discarded:
            self._drop_batch_claim(actor_name, key, batch_id, None)
        return discarded

    def _drop_batch_claim(self, actor_name: str, key: str, batch_id: str, owner: str | None) -> None:
        self._batch_lease_table().release(actor_name, key, batch_id, owner)

    def _lease_scope(self) -> str:
        """Instances sharing a scope share process-local batch leases (e.g. the same directory/file)."""
        return f"instance:{id(self)}"

    def _batch_lease_table(self) -> BatchLeaseTable:
        with _LEASE_TABLES_LOCK:
            return _LEASE_TABLES.setdefault(self._lease_scope(), BatchLeaseTable())

    def try_claim_batch(self, actor_name: str, key: str, batch_id: str, owner: str, lease_sec: float) -> bool:
        """Leases a pending batch to one deliverer until `lease_sec` elapses. Succeeds when the batch is
        unclaimed, its lease expired, or `owner` already holds it (renewal). Stores shared across processes
        must override this; the default only suits stores that a single process can see."""
        return self._batch_lease_table().try_claim(actor_name, key, batch_id, owner, lease_sec, time.time())

    def release_batch_claim(self, actor_name: str, key: str, batch_id: str, owner: str) -> None:
        """Drops `owner`'s lease so another deliverer can retry the batch immediately."""
        self._batch_lease_table().release(actor_name, key, batch_id, owner)

    def _is_batch_claimed_by(self, actor_name: str, key: str, batch_id: str, owner: str) -> bool:
        return self._batch_lease_table().is_held_by(actor_name, key, batch_id, owner, time.time())

    def try_checkpoint_batch(
        self, actor_name: str, key: str, batch_id: str, owner: str, delivered_through: int
    ) -> bool:
        """Lease-fenced conditional cursor write: atomically validates `owner`'s live lease and advances `delivered_through`."""
        if type(delivered_through) is not int or delivered_through < 0:
            raise ValueError("delivered_through must be a non-negative integer")

        return self._write_claimed_batch(
            actor_name, key, batch_id, owner, lambda entry: _update_batch(entry, batch_id, delivered_through)
        )

    def _write_claimed_batch(
        self, actor_name: str, key: str, batch_id: str, owner: str, update: Callable[[PersistedActorEntry], bool],
    ) -> bool:
        """Fence cursor advances, failures and acknowledgements with the same live lease."""
        def apply() -> bool:
            updated = False

            def mutate(current: PersistedActorEntry | None) -> PersistedActorEntry | None:
                nonlocal updated
                if current is not None:
                    updated = update(current)
                return current

            self._mutate(actor_name, key, mutate)
            return updated

        return self._batch_lease_table().run_if_held_by(actor_name, key, batch_id, owner, time.time(), apply)

    def load_stale_pending_outboxes(self, min_age_seconds: float = 3.0) -> list[PersistedActorEntry]:
        """The `recoverable` batches older than this. Discovery only: another deliverer may have leased one."""
        return self._recoverable(self.load_all(), min_age_seconds)

    @staticmethod
    def _recoverable(entries: list[PersistedActorEntry], min_age_seconds: float) -> list[PersistedActorEntry]:
        now = datetime.now(timezone.utc)
        created_before = now - timedelta(seconds=max(0, min_age_seconds))
        for entry in entries:
            entry.pending_batches = recoverable(entry.pending_batches, created_before, now)
        return [entry for entry in entries if entry.pending_batches]


class ConditionalBatchClaims:
    """Outbox batch leases persisted beside the actor records with ETag-conditional writes, so every replica
    sharing the store sees them (mirrors .NET `ConditionalBatchLeases`). A claim succeeds when the batch is
    unclaimed, its lease expired, or the caller already owns it; release is owner-only; acknowledgement drops
    the lease; the stale-outbox reaper skips batches with a live lease. Mix in ahead of `ActorStateStore`."""

    def _read_claim(self, actor_name: str, key: str, batch_id: str) -> tuple[str, float, Any] | None:
        """Returns (owner, claimed_until_epoch_sec, etag) or None."""
        raise NotImplementedError

    def _create_claim(self, actor_name: str, key: str, batch_id: str, owner: str, until: float) -> bool:
        raise NotImplementedError

    def _replace_claim(self, actor_name: str, key: str, batch_id: str, owner: str, until: float, etag: Any) -> bool:
        raise NotImplementedError

    def _delete_claim(self, actor_name: str, key: str, batch_id: str, etag: Any | None) -> None:
        """Deletes the claim, only if it still has `etag` when one is given; a missing claim is not an error."""
        raise NotImplementedError

    def try_claim_batch(self, actor_name: str, key: str, batch_id: str, owner: str, lease_sec: float) -> bool:
        now = time.time()
        until = now + max(1.0, float(lease_sec))
        current = self._read_claim(actor_name, key, batch_id)
        if current is None:
            return self._create_claim(actor_name, key, batch_id, owner, until)
        held_by, held_until, etag = current
        if held_by != owner and held_until > now:
            return False
        return self._replace_claim(actor_name, key, batch_id, owner, until, etag)

    def release_batch_claim(self, actor_name: str, key: str, batch_id: str, owner: str) -> None:
        current = self._read_claim(actor_name, key, batch_id)
        if current is not None and current[0] == owner:
            self._delete_claim(actor_name, key, batch_id, current[2])

    def _drop_batch_claim(self, actor_name: str, key: str, batch_id: str, owner: str | None) -> None:
        if owner is None:
            self._delete_claim(actor_name, key, batch_id, None)
        else:
            self.release_batch_claim(actor_name, key, batch_id, owner)

    def load_stale_pending_outboxes(self, min_age_seconds: float = 3.0) -> list[PersistedActorEntry]:
        result = []
        for entry in super().load_stale_pending_outboxes(min_age_seconds):  # type: ignore[misc]
            entry.pending_batches = [b for b in entry.pending_batches if not self._claim_is_live(entry.actor_name, entry.key, b["batch_id"])]
            if entry.pending_batches:
                result.append(entry)
        return result

    def _claim_is_live(self, actor_name: str, key: str, batch_id: str) -> bool:
        current = self._read_claim(actor_name, key, batch_id)
        return current is not None and current[1] > time.time()

    def _is_batch_claimed_by(self, actor_name: str, key: str, batch_id: str, owner: str) -> bool:
        current = self._read_claim(actor_name, key, batch_id)
        return current is not None and current[0] == owner and current[1] > time.time()


def _accumulate_pending_batch_stats(
    rows: Any,
    now: datetime | None = None,
) -> tuple[int, float]:
    now = now or datetime.now(timezone.utc)
    count = 0
    oldest: datetime | None = None
    for row in rows:
        for batch in (row.get("pending_batches") if isinstance(row, dict) else None) or ():
            count += 1
            created = batch.get("created_at_utc")
            if isinstance(created, str):
                ts = datetime.fromisoformat(created.replace("Z", "+00:00"))
                if oldest is None or ts < oldest:
                    oldest = ts
    age = max(0.0, (now - oldest).total_seconds()) if oldest is not None else 0.0
    return (count, age)


class InMemoryActorStateStore(ActorStateStore):
    capabilities = {**ActorStateStore.capabilities, "durability": "process"}

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._rows: dict[tuple[str, str], dict[str, Any]] = {}

    def load_all(self) -> list[PersistedActorEntry]:
        with self._lock:
            return [_deserialize_entry(r) for r in self._rows.values()]

    def load_one(self, actor_name: str, key: str) -> PersistedActorEntry | None:
        with self._lock:
            row = self._rows.get((actor_name, key))
            return _deserialize_entry(row) if row is not None else None

    def _mutate(self, actor_name: str, key: str, mutation: Callable) -> None:
        with self._lock:
            row = self._rows.get((actor_name, key))
            entry = mutation(_deserialize_entry(row) if row else None)
            if entry is not None:
                self._rows[(actor_name, key)] = serialize_actor_entry(entry)

    def get_pending_outbox_stats(self) -> tuple[int, float]:
        with self._lock:
            return _accumulate_pending_batch_stats(self._rows.values())


_FILE_GATES: dict[str, threading.RLock] = {}
_FILE_GATES_LOCK = threading.Lock()


def file_gate(path: Path) -> threading.RLock:
    with _FILE_GATES_LOCK:
        return _FILE_GATES.setdefault(str(path.resolve()), threading.RLock())


def fsync_dir(path: Path) -> None:
    if os.name == "nt":
        return
    directory = os.open(path, os.O_RDONLY)
    try:
        os.fsync(directory)
    finally:
        os.close(directory)


class JsonDirActorStateStore(ActorStateStore):
    capabilities = {**ActorStateStore.capabilities, "durability": "atomic-file"}

    def __init__(self, root_dir: str | Path) -> None:
        self.root_dir = Path(root_dir).resolve()
        self.root_dir.mkdir(parents=True, exist_ok=True)

    def _path(self, actor_name: str, key: str) -> Path:
        return self.root_dir / identity_digest(actor_name) / f"{identity_digest(actor_name, key)}.actor.json"

    def _lease_scope(self) -> str:
        return f"json_dir:{self.root_dir}"

    def load_all(self) -> list[PersistedActorEntry]:
        return [_deserialize_entry(row) for row in self._read_all()]

    def _read_all(self) -> list[dict[str, Any]]:
        rows = []
        for path in sorted(self.root_dir.glob("*/*.actor.json")):
            with file_gate(path):
                rows.append(json.loads(atomic_files.read_text(path)))
        return rows

    def load_one(self, actor_name: str, key: str) -> PersistedActorEntry | None:
        path = self._path(actor_name, key)
        with file_gate(path):
            return _deserialize_entry(json.loads(atomic_files.read_text(path))) if path.exists() else None

    def _mutate(self, actor_name: str, key: str, mutation: Callable) -> None:
        target = self._path(actor_name, key)
        with file_gate(target):
            entry = mutation(self.load_one(actor_name, key))
            if entry is None:
                return
            data = json.dumps(serialize_actor_entry(entry), allow_nan=False)
            target.parent.mkdir(parents=True, exist_ok=True)
            temporary = target.with_name(f".{uuid.uuid4().hex}.tmp")
            try:
                with temporary.open("w", encoding="utf-8") as handle:
                    handle.write(data)
                    handle.flush()
                    os.fsync(handle.fileno())
                atomic_files.replace(temporary, target)
                fsync_dir(target.parent)
            finally:
                atomic_files.discard(temporary)

    def get_pending_outbox_stats(self) -> tuple[int, float]:
        return _accumulate_pending_batch_stats(self._read_all())


class SqliteActorStateStore(ActorStateStore):
    capabilities = {**ActorStateStore.capabilities, "durability": "transactional"}

    def __init__(self, db_path: str | Path) -> None:
        self.db_path = Path(db_path).resolve()
        self.db_path.parent.mkdir(parents=True, exist_ok=True)
        with self._connect() as conn:
            conn.execute("PRAGMA journal_mode=WAL")
            conn.execute("""CREATE TABLE IF NOT EXISTS actor_states (
                actor_name TEXT NOT NULL, actor_key TEXT NOT NULL, payload_json TEXT NOT NULL,
                PRIMARY KEY (actor_name, actor_key))""")

    def _connect(self) -> sqlite3.Connection:
        return sqlite3.connect(str(self.db_path), timeout=30.0)

    def _lease_scope(self) -> str:
        return f"sqlite:{self.db_path}"

    def load_all(self) -> list[PersistedActorEntry]:
        with self._connect() as conn:
            return [_deserialize_entry(json.loads(r[0])) for r in conn.execute("SELECT payload_json FROM actor_states")]

    def load_one(self, actor_name: str, key: str) -> PersistedActorEntry | None:
        with self._connect() as conn:
            row = conn.execute("SELECT payload_json FROM actor_states WHERE actor_name=? AND actor_key=?", (actor_name, key)).fetchone()
            return _deserialize_entry(json.loads(row[0])) if row else None

    def _mutate(self, actor_name: str, key: str, mutation: Callable) -> None:
        with self._connect() as conn:
            conn.execute("BEGIN IMMEDIATE")
            row = conn.execute("SELECT payload_json FROM actor_states WHERE actor_name=? AND actor_key=?", (actor_name, key)).fetchone()
            entry = mutation(_deserialize_entry(json.loads(row[0])) if row else None)
            if entry is not None:
                conn.execute("""INSERT INTO actor_states VALUES (?, ?, ?)
                    ON CONFLICT(actor_name,actor_key) DO UPDATE SET payload_json=excluded.payload_json""",
                             (actor_name, key, json.dumps(serialize_actor_entry(entry), allow_nan=False)))

    def get_pending_outbox_stats(self) -> tuple[int, float]:
        with self._connect() as conn:
            rows = [json.loads(r[0]) for r in conn.execute("SELECT payload_json FROM actor_states")]
        return _accumulate_pending_batch_stats(rows)


def create_actor_state_store(actors: ActorStoreBindingEntry, base_dir: Path) -> ActorStateStore:
    backend = actors.backend
    if backend == "in_memory":
        return InMemoryActorStateStore()
    if backend == "json_dir":
        return JsonDirActorStateStore(resolve_path(actors.path or "data/actors", base_dir))
    if backend == "sqlite":
        return SqliteActorStateStore(resolve_path(actors.path or "data/actors.db", base_dir))
    from .backends import resolve_actor_store
    resolved = resolve_actor_store(backend, actors, base_dir)
    if resolved is not None:
        if type(resolved).acquire_distributed_lock is ActorStateStore.acquire_distributed_lock:
            warnings.warn(
                f"[actors] backend '{backend}' has no distributed actor lock: running several replicas against it "
                "can lose concurrent turn updates. Run one replica or route turns with OrgClusterRouter.",
                RuntimeWarning,
                stacklevel=2,
            )
        return resolved
    raise ValueError(f"Unsupported [actors] backend '{backend}'")
