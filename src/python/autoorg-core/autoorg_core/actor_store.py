"""
Pluggable durable actor state + two-phase post-commit outbox stores for Python LangGraph hosts.
Supports:
  - `in_memory` (default ephemeral)
  - `json_dir`  (atomic temp-file + rename per `<actor>/<key>.actor.json`)
  - `sqlite`    (built-in stdlib sqlite3 with WAL mode, single database file)
"""
from __future__ import annotations

from contextlib import AbstractContextManager, nullcontext
from dataclasses import dataclass
import json
import os
from pathlib import Path
import sqlite3
import threading
import uuid
from typing import Any

from .kernel import ActorInstanceState, OrgEnvelope


@dataclass
class PersistedActorEntry:
    actor_name: str
    key: str
    correlation_id: str
    state: ActorInstanceState
    pending_outbox: list[dict[str, Any]]


def _serialize_state(state: ActorInstanceState) -> dict[str, Any]:
    return {
        "fields": {
            k: ({"__set__": sorted(v)} if isinstance(v, set) else v)
            for k, v in state.fields.items()
        },
        "processed_ids": sorted(state.processed_envelope_ids),
        "stashed": [
            {
                "envelope_id": e.envelope_id,
                "correlation_id": e.correlation_id,
                "sender": e.sender,
                "target": e.target,
                "msg_type": e.msg_type,
                "payload": e.payload,
            }
            for e in state.stashed_envelopes
        ],
    }


def _deserialize_state(snap: dict[str, Any]) -> ActorInstanceState:
    fields = {
        k: (set(v["__set__"]) if isinstance(v, dict) and "__set__" in v else v)
        for k, v in snap.get("fields", {}).items()
    }
    stashed = [
        OrgEnvelope(
            envelope_id=e["envelope_id"],
            correlation_id=e["correlation_id"],
            sender=e["sender"],
            target=e["target"],
            msg_type=e["msg_type"],
            payload=e["payload"],
        )
        for e in snap.get("stashed", [])
    ]
    return ActorInstanceState(
        fields=fields,
        processed_envelope_ids=set(snap.get("processed_ids", [])),
        stashed_envelopes=stashed,
    )


def _translate_dotnet_outbox(item: dict[str, Any]) -> dict[str, Any]:
    if "kind" in item:
        return item
    kind = str(item.get("Kind") or "")
    tgt = str(item.get("TargetOrTool") or "")
    op = str(item.get("OpOrDetail") or "")
    idem = str(item.get("IdempotencyKey") or "")
    args = dict(item.get("Args") or {})
    if kind == "irreversible_tool":
        return {"kind": "irreversible_tool", "idempotency_key": idem, "tool": tgt, "op": op, "args": args}
    if kind in ("emit_message", "emit"):
        return {"kind": "emit", "target": tgt, "msg_type": op, "payload": args}
    if kind == "request_approval":
        return {"kind": "request_approval", "role": tgt, "bound_hash": op}
    if kind == "escalate":
        return {"kind": "escalate", "role": tgt, "reason": op}
    if kind == "append_memory":
        return {"kind": "append_memory", "memory": tgt, "entry": op}
    if kind == "curate_memory":
        return {"kind": "curate_memory", "memory": tgt, "entry": op}
    return {"kind": kind, "target": tgt, "op": op, "args": args}


def _deserialize_entry(raw: dict[str, Any]) -> PersistedActorEntry:
    # Accept both Python snake_case and .NET ActorStateCodec PascalCase payloads for cross-runtime storage sharing
    if "ActorName" in raw and "actor_name" not in raw:
        raw_fields = raw.get("Fields") or {}
        fields = {
            k: (set(v) if isinstance(v, list) else v)
            for k, v in raw_fields.items()
        }
        stashed = [
            OrgEnvelope(
                envelope_id=e.get("EnvelopeId", ""),
                correlation_id=e.get("CorrelationId", ""),
                sender=e.get("Sender", ""),
                target=e.get("Target", ""),
                msg_type=e.get("MsgType", ""),
                payload=e.get("Payload") or {},
            )
            for e in (raw.get("StashedEnvelopes") or [])
        ]
        state = ActorInstanceState(
            fields=fields,
            processed_envelope_ids=set(raw.get("ProcessedEnvelopeIds") or []),
            stashed_envelopes=stashed,
        )
        return PersistedActorEntry(
            actor_name=raw["ActorName"],
            key=raw["Key"],
            correlation_id=raw.get("CorrelationId", raw["Key"]),
            state=state,
            pending_outbox=[_translate_dotnet_outbox(o) for o in (raw.get("PendingOutbox") or [])],
        )
    return PersistedActorEntry(
        actor_name=raw["actor_name"],
        key=raw["key"],
        correlation_id=raw.get("correlation_id", raw["key"]),
        state=_deserialize_state(raw["state"]),
        pending_outbox=[_translate_dotnet_outbox(o) for o in (raw.get("pending_outbox") or [])],
    )


def _sanitize(s: str) -> str:
    return "".join(c if (c.isalnum() or c in "-_.") else "_" for c in s)


class ActorStateStore:
    is_distributed: bool = False

    def load_all(self) -> list[PersistedActorEntry]:
        raise NotImplementedError

    def load_one(self, actor_name: str, key: str) -> PersistedActorEntry | None:
        return None

    def acquire_distributed_lock(self, actor_name: str, key: str) -> AbstractContextManager[None]:
        return nullcontext()

    def save(
        self,
        actor_name: str,
        key: str,
        state: ActorInstanceState,
        pending_outbox: list[dict[str, Any]],
        correlation_id: str,
    ) -> None:
        raise NotImplementedError

    def load_stale_pending_outboxes(self, min_age_seconds: float = 3.0) -> list[ActorPersistedEntry]:
        return []

    def clear_pending_outbox(
        self,
        actor_name: str,
        key: str,
        state: ActorInstanceState,
        correlation_id: str,
    ) -> None:
        self.save(actor_name, key, state, [], correlation_id)


class InMemoryActorStateStore(ActorStateStore):
    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._rows: dict[tuple[str, str], PersistedActorEntry] = {}

    def load_all(self) -> list[PersistedActorEntry]:
        with self._lock:
            return [
                PersistedActorEntry(
                    actor_name=e.actor_name,
                    key=e.key,
                    correlation_id=e.correlation_id,
                    state=_deserialize_state(_serialize_state(e.state)),
                    pending_outbox=list(e.pending_outbox),
                )
                for e in self._rows.values()
            ]

    def save(
        self,
        actor_name: str,
        key: str,
        state: ActorInstanceState,
        pending_outbox: list[dict[str, Any]],
        correlation_id: str,
    ) -> None:
        with self._lock:
            self._rows[(actor_name, key)] = PersistedActorEntry(
                actor_name=actor_name,
                key=key,
                correlation_id=correlation_id,
                state=_deserialize_state(_serialize_state(state)),
                pending_outbox=list(pending_outbox),
            )


class JsonDirActorStateStore(ActorStateStore):
    def __init__(self, root_dir: str | Path) -> None:
        self.root_dir = Path(root_dir).resolve()
        self.root_dir.mkdir(parents=True, exist_ok=True)
        self._lock = threading.Lock()

    def load_all(self) -> list[PersistedActorEntry]:
        entries: list[PersistedActorEntry] = []
        if not self.root_dir.exists():
            return entries
        with self._lock:
            for actor_dir in sorted(self.root_dir.iterdir()):
                if not actor_dir.is_dir():
                    continue
                for path in sorted(actor_dir.glob("*.actor.json")):
                    raw = json.loads(path.read_text(encoding="utf-8"))
                    entries.append(_deserialize_entry(raw))
        return entries

    def save(
        self,
        actor_name: str,
        key: str,
        state: ActorInstanceState,
        pending_outbox: list[dict[str, Any]],
        correlation_id: str,
    ) -> None:
        actor_dir = self.root_dir / _sanitize(actor_name)
        target = actor_dir / f"{_sanitize(key)}.actor.json"
        payload = {
            "actor_name": actor_name,
            "key": key,
            "correlation_id": correlation_id,
            "state": _serialize_state(state),
            "pending_outbox": pending_outbox,
        }
        data = json.dumps(payload, indent=2)
        with self._lock:
            actor_dir.mkdir(parents=True, exist_ok=True)
            tmp = actor_dir / f"{target.name}.{uuid.uuid4().hex}.tmp"
            tmp.write_text(data, encoding="utf-8")
            os.replace(tmp, target)


class SqliteActorStateStore(ActorStateStore):
    def __init__(self, db_path: str | Path) -> None:
        self.db_path = Path(db_path).resolve()
        self.db_path.parent.mkdir(parents=True, exist_ok=True)
        self._lock = threading.Lock()
        with self._connect() as conn:
            conn.execute("PRAGMA journal_mode=WAL")
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS actor_states (
                    actor_name TEXT NOT NULL,
                    actor_key TEXT NOT NULL,
                    correlation_id TEXT NOT NULL,
                    state_json TEXT NOT NULL,
                    pending_outbox_json TEXT NOT NULL,
                    PRIMARY KEY (actor_name, actor_key)
                )
                """
            )

    def _connect(self) -> sqlite3.Connection:
        return sqlite3.connect(str(self.db_path), timeout=30.0)

    def load_all(self) -> list[PersistedActorEntry]:
        with self._lock, self._connect() as conn:
            rows = conn.execute(
                "SELECT actor_name, actor_key, correlation_id, state_json, pending_outbox_json FROM actor_states"
            ).fetchall()
        return [
            PersistedActorEntry(
                actor_name=r[0],
                key=r[1],
                correlation_id=r[2],
                state=_deserialize_state(json.loads(r[3])),
                pending_outbox=json.loads(r[4]),
            )
            for r in rows
        ]

    def save(
        self,
        actor_name: str,
        key: str,
        state: ActorInstanceState,
        pending_outbox: list[dict[str, Any]],
        correlation_id: str,
    ) -> None:
        state_json = json.dumps(_serialize_state(state))
        outbox_json = json.dumps(pending_outbox)
        with self._lock, self._connect() as conn:
            conn.execute(
                """
                INSERT INTO actor_states (actor_name, actor_key, correlation_id, state_json, pending_outbox_json)
                VALUES (?, ?, ?, ?, ?)
                ON CONFLICT(actor_name, actor_key) DO UPDATE SET
                    correlation_id = excluded.correlation_id,
                    state_json = excluded.state_json,
                    pending_outbox_json = excluded.pending_outbox_json
                """,
                (actor_name, key, correlation_id, state_json, outbox_json),
            )


def create_actor_state_store(cfg: dict[str, Any] | None, base_dir: Path) -> ActorStateStore:
    if not cfg:
        return InMemoryActorStateStore()
    backend = str(cfg.get("backend", "in_memory")).strip().lower()
    if backend == "in_memory":
        return InMemoryActorStateStore()
    if backend == "json_dir":
        rel = cfg.get("path", "data/actors")
        p = Path(rel) if Path(rel).is_absolute() else (base_dir / rel).resolve()
        return JsonDirActorStateStore(p)
    if backend == "sqlite":
        rel = cfg.get("path", "data/actors.db")
        p = Path(rel) if Path(rel).is_absolute() else (base_dir / rel).resolve()
        return SqliteActorStateStore(p)
    from .backends import resolve_actor_store
    resolved = resolve_actor_store(backend, cfg, base_dir)
    if resolved is not None:
        return resolved
    raise ValueError(f"Unsupported [actors] backend '{backend}'. Expected 'in_memory', 'json_dir', 'sqlite', 'postgres', 'azure_table', 'cosmos', or a registered plugin.")
