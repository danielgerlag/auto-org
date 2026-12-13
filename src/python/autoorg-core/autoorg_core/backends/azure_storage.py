"""Azure Blob and Table Storage persistence backends for `autoorg-langgraph` (`[azure]` extra)."""
from __future__ import annotations

from datetime import datetime, timedelta, timezone
import hashlib
import json
import re
import uuid
from typing import Any, Callable

from ..actor_store import ActorStateStore, PersistedActorEntry, _deserialize_entry, _serialize_state
from ..kernel import ActorInstanceState
from ..memory_backends import MemoryBackendBase


def encode_azure_key(s: str) -> str:
    h = hashlib.sha256(s.encode("utf-8")).hexdigest()[:12]
    prefix = "".join(c if (c.isalnum() or c in "-_") else "_" for c in s)[:40]
    return f"{prefix}_{h}"


def sanitize_azure_container(raw: str) -> str:
    clean = re.sub(r"[^a-z0-9-]+", "-", raw.lower()).strip("-")
    clean = re.sub(r"-{2,}", "-", clean)
    if len(clean) < 3:
        return "autoorg-store"
    return clean[:63].rstrip("-")


def sanitize_azure_table(raw: str) -> str:
    clean = "".join(c for c in raw if c.isalnum())
    if not clean or not clean[0].isalpha():
        clean = "T" + clean
    return clean[:63]


class AzureBlobMemoryBackend(MemoryBackendBase):
    def __init__(self, store_name: str, kind: str, connection_string: str, container_name: str) -> None:
        try:
            from azure.storage.blob import BlobServiceClient  # type: ignore[import-not-found]
        except ImportError as exc:
            raise ImportError("Azure Blob backend requires [azure] extra: pip install 'autoorg-langgraph[azure]'") from exc
        self.store_name = store_name
        self.kind = kind
        svc = BlobServiceClient.from_connection_string(connection_string)
        self._container = svc.get_container_client(container_name)
        try:
            self._container.create_container()
        except Exception:
            pass
        self.backend_description = f"azure_blob ({container_name})"

    def read_all(self) -> list[str]:
        out: list[str] = []
        for b in self._container.list_blobs(name_starts_with="entries/"):
            txt = self._container.get_blob_client(b.name).download_blob().readall().decode("utf-8")
            short_name = b.name[len("entries/"):]
            out.append(f"[{short_name}] {txt}" if self.kind == "Artifact" else txt)
        return out

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        if self.kind == "Artifact":
            sha = hashlib.sha256(content.encode("utf-8")).hexdigest()[:16]
            name = f"entries/{sha}.txt"
        else:
            safe = encode_azure_key(key) if key else f"entry-{uuid.uuid4().hex}"
            name = f"entries/{safe}.txt"
        self._container.get_blob_client(name).upload_blob(content.encode("utf-8"), overwrite=True)

    def propose(self, content: str, author: str) -> None:
        name = f"staged/{int(datetime.now(timezone.utc).timestamp()*1000)}-{uuid.uuid4().hex}.json"
        self._container.get_blob_client(name).upload_blob(
            json.dumps({"ProposedBy": author, "Entry": content}).encode("utf-8"), overwrite=True
        )

    def _list_staged_with_names(self) -> list[tuple[str, str, str]]:
        out: list[tuple[str, str, str]] = []
        for b in self._container.list_blobs(name_starts_with="staged/"):
            raw = json.loads(self._container.get_blob_client(b.name).download_blob().readall().decode("utf-8"))
            author = str(raw.get("ProposedBy") or raw.get("author") or "")
            entry = str(raw.get("Entry") or raw.get("entry") or "")
            out.append((b.name, author, entry))
        return out

    def peek_staged(self) -> list[tuple[str, str]]:
        return [(a, e) for _, a, e in self._list_staged_with_names()]

    def clear_staged(self) -> None:
        for b in self._container.list_blobs(name_starts_with="staged/"):
            self._container.delete_blob(b.name)

    def curate_staged(self, pred: Callable[[str], bool] | None = None) -> int:
        staged = self._list_staged_with_names()
        n = 0
        for blob_name, author, entry in staged:
            if pred is None or pred(entry):
                self.write_or_append(None, entry, author)
                n += 1
            self._container.delete_blob(blob_name)
        return n

    def curate_staged_at_index(self, index: int, promote: bool) -> int:
        staged = self._list_staged_with_names()
        if index < 0 or index >= len(staged):
            return 0
        blob_name, author, entry = staged[index]
        if promote:
            self.write_or_append(None, entry, author)
        self._container.delete_blob(blob_name)
        return 1 if promote else 0

    def curate_matching_staged(self, entry: str, curator: str) -> int:
        if entry == "*":
            return self.curate_staged()
        staged = self._list_staged_with_names()
        match = next(((b, a) for b, a, e in staged if e == entry), None)
        self.write_or_append(None, entry, match[1] if match is not None else curator)
        if match is not None:
            self._container.delete_blob(match[0])
        return 1


class AzureTableMemoryBackend(MemoryBackendBase):
    def __init__(self, store_name: str, kind: str, connection_string: str, table_name: str) -> None:
        try:
            from azure.data.tables import TableServiceClient  # type: ignore[import-not-found]
        except ImportError as exc:
            raise ImportError("Azure Table backend requires [azure] extra: pip install 'autoorg-langgraph[azure]'") from exc
        self.store_name = store_name
        self.kind = kind
        self._pk = encode_azure_key(store_name)
        svc = TableServiceClient.from_connection_string(connection_string)
        self._table = svc.create_table_if_not_exists(table_name)
        self.backend_description = f"azure_table ({table_name})"

    def read_all(self) -> list[str]:
        rows = self._table.query_entities("PartitionKey eq @pk", parameters={"pk": self._pk})
        out: list[str] = []
        for e in rows:
            val = str(e.get("Content", ""))
            ok = e.get("OrigKey")
            out.append(f"{ok}={val}" if self.kind == "Kv" and ok else val)
        return out

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        rk = encode_azure_key(key) if (self.kind == "Kv" and key) else f"{int(datetime.now(timezone.utc).timestamp()*1000):019d}_{uuid.uuid4().hex[:12]}"
        self._table.upsert_entity({
            "PartitionKey": self._pk,
            "RowKey": rk,
            "OrigKey": key or rk,
            "Content": content,
            "Author": author,
        })

    def propose(self, content: str, author: str) -> None:
        self._table.upsert_entity({
            "PartitionKey": f"{self._pk}_staged",
            "RowKey": f"{int(datetime.now(timezone.utc).timestamp()*1000):019d}_{uuid.uuid4().hex[:12]}",
            "Content": content,
            "Author": author,
        })

    def peek_staged(self) -> list[tuple[str, str]]:
        return [
            (str(e.get("Author", "")), str(e.get("Content", "")))
            for e in self._table.query_entities("PartitionKey eq @pk", parameters={"pk": f"{self._pk}_staged"})
        ]

    def clear_staged(self) -> None:
        for e in list(self._table.query_entities("PartitionKey eq @pk", parameters={"pk": f"{self._pk}_staged"})):
            self._table.delete_entity(e["PartitionKey"], e["RowKey"])

    def curate_staged(self, pred: Callable[[str], bool] | None = None) -> int:
        rows = list(self._table.query_entities("PartitionKey eq @pk", parameters={"pk": f"{self._pk}_staged"}))
        n = 0
        for e in rows:
            author = str(e.get("Author", ""))
            entry = str(e.get("Content", ""))
            if pred is None or pred(entry):
                self.write_or_append(None, entry, author)
                n += 1
            self._table.delete_entity(e["PartitionKey"], e["RowKey"])
        return n

    def curate_staged_at_index(self, index: int, promote: bool) -> int:
        rows = list(self._table.query_entities("PartitionKey eq @pk", parameters={"pk": f"{self._pk}_staged"}))
        if index < 0 or index >= len(rows):
            return 0
        target = rows[index]
        if promote:
            self.write_or_append(None, str(target.get("Content", "")), str(target.get("Author", "")))
        self._table.delete_entity(target["PartitionKey"], target["RowKey"])
        return 1 if promote else 0

    def curate_matching_staged(self, entry: str, curator: str) -> int:
        if entry == "*":
            return self.curate_staged()
        rows = list(self._table.query_entities("PartitionKey eq @pk", parameters={"pk": f"{self._pk}_staged"}))
        match = next((e for e in rows if str(e.get("Content", "")) == entry), None)
        self.write_or_append(None, entry, str(match.get("Author", "")) if match is not None else curator)
        if match is not None:
            self._table.delete_entity(match["PartitionKey"], match["RowKey"])
        return 1


class AzureTableActorStateStore(ActorStateStore):
    def __init__(self, connection_string: str, table_name: str = "AutoOrgActors") -> None:
        try:
            from azure.data.tables import TableServiceClient  # type: ignore[import-not-found]
        except ImportError as exc:
            raise ImportError("Azure Table actor store requires [azure] extra: pip install 'autoorg-langgraph[azure]'") from exc
        svc = TableServiceClient.from_connection_string(connection_string)
        self._table = svc.create_table_if_not_exists(table_name)

    def load_all(self) -> list[PersistedActorEntry]:
        return [_deserialize_entry(json.loads(str(e["PayloadJson"]))) for e in self._table.list_entities()]

    def save(
        self,
        actor_name: str,
        key: str,
        state: ActorInstanceState,
        pending_outbox: list[dict[str, Any]],
        correlation_id: str,
    ) -> None:
        payload = json.dumps({
            "actor_name": actor_name,
            "key": key,
            "correlation_id": correlation_id,
            "state": _serialize_state(state),
            "pending_outbox": pending_outbox,
        })
        self._table.upsert_entity({
            "PartitionKey": encode_azure_key(actor_name),
            "RowKey": encode_azure_key(key),
            "PayloadJson": payload,
        })


class AzureTableThreadStore:
    def __init__(self, connection_string: str, table_name: str = "AutoOrgThreads", ttl_hours: float | None = None) -> None:
        try:
            from azure.data.tables import TableServiceClient  # type: ignore[import-not-found]
        except ImportError as exc:
            raise ImportError("Azure Table thread store requires [azure] extra: pip install 'autoorg-langgraph[azure]'") from exc
        self._ttl = timedelta(hours=ttl_hours) if ttl_hours else None
        svc = TableServiceClient.from_connection_string(connection_string)
        self._table = svc.create_table_if_not_exists(table_name)
        self.backend_description = f"azure_table ({table_name})"

    def load(self, agent_name: str, thread_key: str) -> list[dict[str, Any]] | None:
        from azure.core.exceptions import ResourceNotFoundError  # type: ignore[import-not-found]
        try:
            e = self._table.get_entity(encode_azure_key(agent_name), encode_azure_key(thread_key))
        except ResourceNotFoundError:
            return None
        if self._ttl is not None and e.get("SavedAtUtc"):
            saved_at = datetime.fromisoformat(str(e["SavedAtUtc"]))
            if datetime.now(timezone.utc) - saved_at > self._ttl:
                self._table.delete_entity(e["PartitionKey"], e["RowKey"])
                return None
        return json.loads(str(e["SessionJson"]))

    def save(self, agent_name: str, thread_key: str, history: list[dict[str, Any]]) -> None:
        self._table.upsert_entity({
            "PartitionKey": encode_azure_key(agent_name),
            "RowKey": encode_azure_key(thread_key),
            "ThreadKey": thread_key,
            "SessionJson": json.dumps(history),
            "SavedAtUtc": datetime.now(timezone.utc).isoformat(),
        })

    def delete(self, agent_name: str, thread_key: str) -> None:
        try:
            self._table.delete_entity(encode_azure_key(agent_name), encode_azure_key(thread_key))
        except Exception:
            pass

    def list_keys(self, agent_name: str) -> list[str]:
        pk = encode_azure_key(agent_name)
        now = datetime.now(timezone.utc)
        out: list[str] = []
        for e in self._table.query_entities("PartitionKey eq @pk", parameters={"pk": pk}):
            if self._ttl is not None and e.get("SavedAtUtc"):
                if now - datetime.fromisoformat(str(e["SavedAtUtc"])) > self._ttl:
                    continue
            out.append(str(e.get("ThreadKey") or e["RowKey"]))
        return sorted(out)


class AzureTableReminderStore:
    """Azure Table Storage durable reminder store with ETag optimistic-concurrency claims."""

    safety_reconcile_sec: float | None = 15.0

    def __init__(self, connection_string: str, table_name: str = "AutoOrgReminders") -> None:
        try:
            from azure.data.tables import TableClient  # type: ignore[import-not-found]
            from azure.core import MatchConditions  # type: ignore[import-not-found]
        except ImportError as exc:
            raise ImportError("Azure Table backend requires [azure] extra: pip install 'autoorg-langgraph[azure]'") from exc
        import threading
        self._match_conditions = MatchConditions
        self._table = TableClient.from_connection_string(connection_string, table_name=table_name)
        try:
            self._table.create_table()
        except Exception:
            pass
        self._lock = threading.Lock()
        self._listeners: list[Callable[[], None]] = []

    @staticmethod
    def _rk(key: str, reminder_name: str) -> str:
        return encode_azure_key(f"{key}\x1f{reminder_name}")

    def schedule(
        self, actor_name: str, key: str, reminder_name: str,
        correlation_id: str, after_sec: float, every_sec: float | None = None,
    ) -> None:
        import time
        due_at = time.time() + max(0.0, after_sec)
        self._table.upsert_entity({
            "PartitionKey": encode_azure_key(actor_name),
            "RowKey": self._rk(key, reminder_name),
            "ActorName": actor_name,
            "ActorKey": key,
            "ReminderName": reminder_name,
            "CorrelationId": correlation_id,
            "ScheduleId": uuid.uuid4().hex[:8],
            "NextDueEpochMs": int(due_at * 1000),
            "PeriodMs": int(every_sec * 1000) if (every_sec and every_sec > 0) else 0,
            "TickSeq": 0,
        })
        with self._lock:
            listeners = list(self._listeners)
        for cb in listeners:
            try:
                cb()
            except Exception:
                pass

    def cancel(self, actor_name: str, key: str, reminder_name: str) -> None:
        try:
            self._table.delete_entity(encode_azure_key(actor_name), self._rk(key, reminder_name))
        except Exception:
            pass

    def peek_next_due(self, actor_prefix: str | None = None) -> float | None:
        earliest: float | None = None
        for e in self._table.list_entities():
            an = str(e.get("ActorName") or "")
            if actor_prefix is not None and not an.startswith(actor_prefix):
                continue
            ms = int(e.get("NextDueEpochMs") or 0)
            if ms > 0:
                due = ms / 1000.0
                if earliest is None or due < earliest:
                    earliest = due
        return earliest

    def claim_due(self, actor_prefix: str | None = None) -> list[Any]:
        import time
        from ..schedulers import DueReminderTick
        now_ms = int(time.time() * 1000)
        claimed: list[DueReminderTick] = []
        for e in self._table.query_entities("NextDueEpochMs le @now", parameters={"now": now_ms}):
            an = str(e.get("ActorName") or "")
            if actor_prefix is not None and not an.startswith(actor_prefix):
                continue
            etag = e.metadata.get("etag") if hasattr(e, "metadata") else None
            next_seq = int(e.get("TickSeq") or 0) + 1
            period_ms = int(e.get("PeriodMs") or 0)
            try:
                if period_ms > 0:
                    e["TickSeq"] = next_seq
                    e["NextDueEpochMs"] = now_ms + period_ms
                    self._table.update_entity(e, etag=etag, match_condition=self._match_conditions.IfNotModified)
                else:
                    self._table.delete_entity(e["PartitionKey"], e["RowKey"], etag=etag, match_condition=self._match_conditions.IfNotModified)
                claimed.append(DueReminderTick(
                    an, str(e.get("ActorKey") or ""), str(e.get("ReminderName") or ""),
                    str(e.get("CorrelationId") or ""), next_seq, str(e.get("ScheduleId") or ""),
                ))
            except Exception:
                continue
        return claimed

    def list_active(self, actor_prefix: str | None = None) -> list[Any]:
        from ..schedulers import ScheduledReminderInfo
        out: list[ScheduledReminderInfo] = []
        for e in self._table.list_entities():
            an = str(e.get("ActorName") or "")
            if actor_prefix is not None and not an.startswith(actor_prefix):
                continue
            pms = int(e.get("PeriodMs") or 0)
            out.append(ScheduledReminderInfo(
                an, str(e.get("ActorKey") or ""), str(e.get("ReminderName") or ""),
                str(e.get("CorrelationId") or ""), int(e.get("NextDueEpochMs") or 0) / 1000.0,
                pms / 1000.0 if pms > 0 else None, int(e.get("TickSeq") or 0),
            ))
        return sorted(out, key=lambda x: x.next_due_at)

    def start_wakeup_listener(self, on_earlier_due: Callable[[], None]) -> Callable[[], None]:
        with self._lock:
            self._listeners.append(on_earlier_due)

        def _unsub() -> None:
            with self._lock:
                try:
                    self._listeners.remove(on_earlier_due)
                except ValueError:
                    pass

        return _unsub

    def close(self) -> None:
        return
