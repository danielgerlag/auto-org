"""Azure Cosmos DB persistence backends for `autoorg-langgraph` (`[cosmos]` extra)."""
from __future__ import annotations

from datetime import datetime, timedelta, timezone
import json
import math
import time
import uuid
from typing import Any, Callable

from ..actor_store import (
    ActorLeaseLostError, ActorStateStore, ConditionalBatchClaims, LeaseLock, PersistedActorEntry,
    _deserialize_entry, held_lease, serialize_actor_entry,
)
from ..memory_backends import MemoryBackendBase
from .azure_storage import encode_azure_key
from ..thread_store import ThreadStore

_COSMOS_CLIENT_CACHE: dict[tuple[str, str, str, bool], Any] = {}


def _cosmos_container(cfg: dict[str, Any], default_container: str, enable_ttl: bool = False):
    try:
        from azure.cosmos import CosmosClient, PartitionKey  # type: ignore[import-not-found]
    except ImportError as exc:
        raise ImportError("Cosmos DB backend requires [cosmos] extra: pip install 'autoorg-langgraph[cosmos]'") from exc
    conn = str(cfg.get("connection_string") or "").strip()
    endpoint = str(cfg.get("endpoint") or "").strip()
    if not conn and not endpoint:
        raise ValueError("Cosmos DB backend requires 'connection_string' or 'endpoint'")
    if conn and endpoint:
        raise ValueError("Specify either 'connection_string' or 'endpoint' for Cosmos DB backend, not both")
    uses_entra_id = not conn
    client_id = str(cfg.get("managed_identity_client_id") or "").strip()
    if not uses_entra_id and client_id:
        raise ValueError("'managed_identity_client_id' cannot be combined with 'connection_string'; use 'endpoint'")
    normalized_endpoint = endpoint
    if uses_entra_id:
        from urllib.parse import urlparse, urlunparse
        parsed = urlparse(endpoint)
        if parsed.scheme.lower() not in ("https", "http") or not parsed.netloc:
            raise ValueError(f"Invalid Cosmos DB 'endpoint' URI: '{endpoint}'")
        scheme = parsed.scheme.lower()
        host = (parsed.hostname or "").lower()
        port = parsed.port
        if (scheme == "https" and port == 443) or (scheme == "http" and port == 80):
            port = None
        netloc = f"{host}:{port}" if port is not None else host
        normalized_endpoint = urlunparse((scheme, netloc, parsed.path or "/", "", "", ""))
    db_name = cfg.get("database", "autoorg")
    cont_name = cfg.get("container", default_container)
    verify_ssl = str(cfg.get("disable_ssl_verify", "false")).lower() != "true"
    cache_key = (
        "endpoint" if uses_entra_id else "connection_string",
        normalized_endpoint if uses_entra_id else conn,
        client_id,
        verify_ssl,
    )
    client = _COSMOS_CLIENT_CACHE.get(cache_key)
    if client is None:
        if uses_entra_id:
            try:
                from azure.identity import DefaultAzureCredential  # type: ignore[import-not-found]
            except ImportError as exc:
                raise ImportError(
                    "Cosmos DB Entra ID authentication requires azure-identity: pip install 'autoorg-langgraph[cosmos]'"
                ) from exc
            cred = DefaultAzureCredential(managed_identity_client_id=client_id) if client_id else DefaultAzureCredential()
            client = CosmosClient(url=endpoint, credential=cred, connection_verify=verify_ssl)
        else:
            client = CosmosClient.from_connection_string(conn, connection_verify=verify_ssl)
        _COSMOS_CLIENT_CACHE[cache_key] = client
    if uses_entra_id:
        return client.get_database_client(db_name).get_container_client(cont_name)
    db = client.create_database_if_not_exists(id=db_name)
    kwargs: dict[str, Any] = {"id": cont_name, "partition_key": PartitionKey(path="/pk")}
    if enable_ttl:
        kwargs["default_ttl"] = -1
    return db.create_container_if_not_exists(**kwargs)


class CosmosKvMemoryBackend(MemoryBackendBase):
    capabilities = {**MemoryBackendBase.capabilities, "durability": "item"}
    def __init__(self, store_name: str, kind: str, cfg: dict[str, Any]) -> None:
        self.store_name = store_name
        self.kind = kind
        self._container = _cosmos_container(cfg, "autoorg-memories")
        self.backend_description = f"cosmos_kv ({store_name})"

    def read_all(self) -> list[str]:
        items = list(self._container.query_items(
            query="SELECT * FROM c WHERE c.pk = @pk",
            parameters=[{"name": "@pk", "value": self.store_name}],
            enable_cross_partition_query=True,
        ))
        return [f"{i['origKey']}={i['content']}" if self.kind == "Kv" and "origKey" in i else i["content"] for i in items]

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        doc_id = encode_azure_key(key) if key is not None else uuid.uuid4().hex
        self._container.upsert_item({
            "id": doc_id,
            "pk": self.store_name,
            "origKey": key if key is not None else doc_id,
            "content": content,
            "author": author,
        })

    def query(self, query_text: str, top_k: int = 5) -> list[str]:
        if top_k <= 0:
            return []
        if self.kind == "Kv":
            from azure.cosmos.exceptions import CosmosResourceNotFoundError
            try:
                item = self._container.read_item(item=encode_azure_key(query_text.strip()), partition_key=self.store_name)
            except CosmosResourceNotFoundError:
                pass
            else:
                return [f"{item['origKey']}={item['content']}"]
        return super().query(query_text, top_k)

    def propose(self, content: str, author: str) -> None:
        self._container.upsert_item({
            "id": uuid.uuid4().hex,
            "pk": f"{self.store_name}__staged",
            "content": content,
            "author": author,
        })

    def peek_staged(self) -> list[tuple[str, str]]:
        items = list(self._container.query_items(
            query="SELECT * FROM c WHERE c.pk = @pk",
            parameters=[{"name": "@pk", "value": f"{self.store_name}__staged"}],
            enable_cross_partition_query=True,
        ))
        return [(i["author"], i["content"]) for i in items]

    def clear_staged(self) -> None:
        pk = f"{self.store_name}__staged"
        items = list(self._container.query_items(
            query="SELECT c.id FROM c WHERE c.pk = @pk",
            parameters=[{"name": "@pk", "value": pk}],
            enable_cross_partition_query=True,
        ))
        for i in items:
            self._container.delete_item(item=i["id"], partition_key=pk)

    def curate_staged(self, pred: Callable[[str], bool] | None = None) -> int:
        pk = f"{self.store_name}__staged"
        items = list(self._container.query_items(
            query="SELECT * FROM c WHERE c.pk = @pk",
            parameters=[{"name": "@pk", "value": pk}],
            enable_cross_partition_query=True,
        ))
        n = 0
        for i in items:
            if pred is None or pred(i["content"]):
                self.write_or_append("curated_" + i["id"], i["content"], i["author"])
                n += 1
            self._container.delete_item(item=i["id"], partition_key=pk)
        return n

    def curate_staged_at_index(self, index: int, promote: bool) -> int:
        if index < 0:
            return 0
        pk = f"{self.store_name}__staged"
        items = list(self._container.query_items(
            query="SELECT * FROM c WHERE c.pk = @pk",
            parameters=[{"name": "@pk", "value": pk}],
            enable_cross_partition_query=True,
        ))
        if index >= len(items):
            return 0
        target = items[index]
        if promote:
            self.write_or_append("curated_" + target["id"], target["content"], target["author"])
        self._container.delete_item(item=target["id"], partition_key=pk)
        return 1 if promote else 0

    def curate_matching_staged(self, entry: str, curator: str) -> int:
        if entry == "*":
            return self.curate_staged()
        pk = f"{self.store_name}__staged"
        items = list(self._container.query_items(
            query="SELECT * FROM c WHERE c.pk = @pk AND c.content = @c",
            parameters=[{"name": "@pk", "value": pk}, {"name": "@c", "value": entry}],
            enable_cross_partition_query=True,
        ))
        match = items[0] if items else None
        self.write_or_append("curated_" + match["id"] if match else None, entry, match["author"] if match is not None else curator)
        if match is not None:
            self._container.delete_item(item=match["id"], partition_key=pk)
        return 1


class CosmosActorStateStore(ConditionalBatchClaims, ActorStateStore):
    """Actor records, their turn locks and outbox claims share one container and the actor's partition.
    Lock and claim ids contain `~`, which `encode_azure_key` (the actor id encoding) never produces."""
    is_distributed = True
    capabilities = {**ActorStateStore.capabilities, "durability": "conditional-item",
                    "turn_coordination": "lease-lock"}
    lock_ttl_sec = 30.0
    lock_wait_sec = 120.0

    def __init__(self, cfg: dict[str, Any]) -> None:
        self._container = _cosmos_container(cfg, "autoorg-actors")

    def load_all(self) -> list[PersistedActorEntry]:
        items = list(self._container.query_items(
            query="SELECT * FROM c WHERE IS_DEFINED(c.payloadJson)", enable_cross_partition_query=True))
        return [_deserialize_entry(json.loads(i["payloadJson"])) for i in items]

    def get_pending_outbox_stats(self) -> tuple[int, float]:
        from ..actor_store import _accumulate_pending_batch_stats
        items = list(self._container.query_items(
            query="SELECT c.payloadJson FROM c WHERE IS_DEFINED(c.payloadJson)", enable_cross_partition_query=True))
        rows = [json.loads(i["payloadJson"]) for i in items if i.get("payloadJson")]
        return _accumulate_pending_batch_stats(rows)

    @staticmethod
    def _lock_id(key: str) -> str:
        return "actor-lock~" + encode_azure_key(key)

    @classmethod
    def _lock_doc(cls, actor_name: str, key: str, owner: str, expires_at: float) -> dict[str, Any]:
        return {"id": cls._lock_id(key), "pk": actor_name, "kind": "actor_lock", "owner": owner,
                "expiresAtMs": int(expires_at * 1000)}

    def acquire_distributed_lock(self, actor_name: str, key: str):
        from azure.core import MatchConditions
        from azure.cosmos.exceptions import (
            CosmosAccessConditionFailedError, CosmosResourceExistsError, CosmosResourceNotFoundError,
        )
        lock_id = self._lock_id(key)
        lost = (CosmosAccessConditionFailedError, CosmosResourceExistsError, CosmosResourceNotFoundError)

        def try_acquire(owner: str, expires_at: float) -> Any:
            try:
                cur = self._container.read_item(item=lock_id, partition_key=actor_name)
            except CosmosResourceNotFoundError:
                cur = None
            try:
                if cur is None:
                    return self._container.create_item(self._lock_doc(actor_name, key, owner, expires_at))["_etag"]
                if int(cur.get("expiresAtMs") or 0) > int(time.time() * 1000):
                    return None
                return self._container.replace_item(item=lock_id, body=self._lock_doc(actor_name, key, owner, expires_at),
                                                    etag=cur["_etag"], match_condition=MatchConditions.IfNotModified)["_etag"]
            except lost:
                return None

        def renew(etag: Any, owner: str, expires_at: float) -> Any:
            try:
                return self._container.replace_item(item=lock_id, body=self._lock_doc(actor_name, key, owner, expires_at),
                                                    etag=etag, match_condition=MatchConditions.IfNotModified)["_etag"]
            except lost:
                return None

        def release(etag: Any, owner: str) -> None:
            try:
                self._container.delete_item(item=lock_id, partition_key=actor_name, etag=etag,
                                            match_condition=MatchConditions.IfNotModified)
            except lost:
                pass

        return LeaseLock(f"{actor_name}/{key}", try_acquire, renew, release, self.lock_ttl_sec, self.lock_wait_sec,
                         scope=(id(self), actor_name, key))

    def load_one(self, actor_name: str, key: str) -> PersistedActorEntry | None:
        from azure.cosmos.exceptions import CosmosResourceNotFoundError
        try:
            doc = self._container.read_item(item=encode_azure_key(key), partition_key=actor_name)
        except CosmosResourceNotFoundError:
            return None
        return _deserialize_entry(json.loads(doc["payloadJson"]))

    def _mutate(self, actor_name: str, key: str, mutation: Callable) -> None:
        from azure.core import MatchConditions
        from azure.cosmos.exceptions import (
            CosmosAccessConditionFailedError, CosmosBatchOperationError, CosmosResourceExistsError,
            CosmosResourceNotFoundError,
        )
        doc_id = encode_azure_key(key)
        lease = held_lease((id(self), actor_name, key))
        for _ in range(32):
            try:
                old = self._container.read_item(item=doc_id, partition_key=actor_name)
            except CosmosResourceNotFoundError:
                old = None
            entry = mutation(_deserialize_entry(json.loads(old["payloadJson"])) if old else None)
            if entry is None:
                return
            doc = {"id": doc_id, "pk": actor_name,
                   "payloadJson": json.dumps(serialize_actor_entry(entry), allow_nan=False)}
            if len(json.dumps(doc).encode("utf-8")) > 2 * 1024 * 1024:
                raise ValueError("Actor record exceeds Cosmos DB's 2 MiB item limit")
            if lease is not None:
                write = ("create", (doc,)) if old is None else ("replace", (doc_id, doc), {"if_match_etag": old["_etag"]})
                committed = False

                def fenced(handle: Any, owner: str, expires_at: float) -> Any:
                    # The lock renewal and the actor write commit together or not at all.
                    nonlocal committed
                    try:
                        results = self._container.execute_item_batch(
                            [("replace", (self._lock_id(key), self._lock_doc(actor_name, key, owner, expires_at)),
                              {"if_match_etag": handle}), write],
                            partition_key=actor_name)
                    except CosmosBatchOperationError as exc:
                        if exc.error_index == 0 and exc.status_code in (404, 412):
                            raise ActorLeaseLostError(
                                f"Distributed actor lock '{actor_name}/{key}' was lost; the turn was not committed") from None
                        if exc.status_code not in (404, 409, 412):
                            raise
                        return handle
                    committed = True
                    return results[0].get("eTag") or results[0]["resourceBody"]["_etag"]

                lease.fenced_write(fenced)
                if committed:
                    return
                continue
            try:
                if old is None:
                    self._container.create_item(doc)
                else:
                    self._container.replace_item(old, doc, etag=old["_etag"], match_condition=MatchConditions.IfNotModified)
                return
            except (CosmosResourceExistsError, CosmosAccessConditionFailedError, CosmosResourceNotFoundError):
                continue
        raise RuntimeError("Actor record changed repeatedly during conditional mutation")

    # Outbox claims use the .NET CosmosBatchLeaseRecords id and fields, so mixed replicas share them.
    @staticmethod
    def _claim_id(key: str, batch_id: str) -> str:
        return "outbox-claim~" + encode_azure_key(key) + "~" + encode_azure_key(batch_id)

    @classmethod
    def _claim_doc(cls, actor_name: str, key: str, batch_id: str, owner: str, until: float) -> dict[str, Any]:
        return {"id": cls._claim_id(key, batch_id), "pk": actor_name, "claimedBy": owner,
                "claimedUntilMs": int(until * 1000)}

    def _read_claim(self, actor_name: str, key: str, batch_id: str) -> tuple[str, float, Any] | None:
        from azure.cosmos.exceptions import CosmosResourceNotFoundError
        try:
            doc = self._container.read_item(item=self._claim_id(key, batch_id), partition_key=actor_name)
        except CosmosResourceNotFoundError:
            return None
        return str(doc.get("claimedBy") or ""), int(doc.get("claimedUntilMs") or 0) / 1000.0, doc["_etag"]

    def _create_claim(self, actor_name: str, key: str, batch_id: str, owner: str, until: float) -> bool:
        from azure.cosmos.exceptions import CosmosResourceExistsError
        try:
            self._container.create_item(self._claim_doc(actor_name, key, batch_id, owner, until))
            return True
        except CosmosResourceExistsError:
            return False

    def _replace_claim(self, actor_name: str, key: str, batch_id: str, owner: str, until: float, etag: Any) -> bool:
        from azure.core import MatchConditions
        from azure.cosmos.exceptions import CosmosAccessConditionFailedError, CosmosResourceNotFoundError
        try:
            self._container.replace_item(item=self._claim_id(key, batch_id),
                                         body=self._claim_doc(actor_name, key, batch_id, owner, until),
                                         etag=etag, match_condition=MatchConditions.IfNotModified)
            return True
        except (CosmosAccessConditionFailedError, CosmosResourceNotFoundError):
            return False

    def _delete_claim(self, actor_name: str, key: str, batch_id: str, etag: Any | None) -> None:
        from azure.core import MatchConditions
        from azure.cosmos.exceptions import CosmosAccessConditionFailedError, CosmosResourceNotFoundError
        conditional = {} if etag is None else {"etag": etag, "match_condition": MatchConditions.IfNotModified}
        try:
            self._container.delete_item(item=self._claim_id(key, batch_id), partition_key=actor_name, **conditional)
        except (CosmosAccessConditionFailedError, CosmosResourceNotFoundError):
            pass

    def try_checkpoint_batch(
        self, actor_name: str, key: str, batch_id: str, owner: str, delivered_through: int
    ) -> bool:
        if type(delivered_through) is not int or delivered_through < 0:
            raise ValueError("delivered_through must be a non-negative integer")
        from azure.cosmos.exceptions import CosmosBatchOperationError, CosmosResourceNotFoundError
        doc_id = encode_azure_key(key)
        claim_id = self._claim_id(key, batch_id)
        for _ in range(32):
            claim = self._read_claim(actor_name, key, batch_id)
            if claim is None or claim[0] != owner or claim[1] <= time.time():
                return False
            try:
                old = self._container.read_item(item=doc_id, partition_key=actor_name)
            except CosmosResourceNotFoundError:
                return False
            entry = _deserialize_entry(json.loads(old["payloadJson"]))
            found = False
            for b in entry.pending_batches:
                if b["batch_id"] == batch_id:
                    prev = int(b.get("delivered_through", 0) or 0)
                    if delivered_through > prev:
                        b["delivered_through"] = delivered_through
                    found = True
                    break
            if not found:
                return False
            doc = {"id": doc_id, "pk": actor_name,
                   "payloadJson": json.dumps(serialize_actor_entry(entry), allow_nan=False)}
            try:
                self._container.execute_item_batch(
                    [
                        ("replace", (claim_id, self._claim_doc(actor_name, key, batch_id, claim[0], claim[1])),
                         {"if_match_etag": claim[2]}),
                        ("replace", (doc_id, doc), {"if_match_etag": old["_etag"]}),
                    ],
                    partition_key=actor_name,
                )
                return True
            except CosmosBatchOperationError as exc:
                if exc.status_code in (404, 412):
                    continue
                raise
        return False


class CosmosThreadStore(ThreadStore):
    capabilities = {**ThreadStore.capabilities, "durability": "item"}
    def __init__(self, cfg: dict[str, Any], ttl_hours: float | None = None) -> None:
        self._ttl = timedelta(hours=ttl_hours) if ttl_hours else None
        self._container = _cosmos_container(cfg, "autoorg-threads", enable_ttl=True)
        self.backend_description = f"cosmos (ttl={ttl_hours}h)" if ttl_hours else "cosmos"

    def load(self, agent_name: str, thread_key: str) -> list[dict[str, Any]] | None:
        from azure.cosmos.exceptions import CosmosResourceNotFoundError  # type: ignore[import-not-found]
        try:
            doc = self._container.read_item(item=encode_azure_key(thread_key), partition_key=agent_name)
        except CosmosResourceNotFoundError:
            return None
        if self._ttl is not None and doc.get("savedAtUtc"):
            if datetime.now(timezone.utc) - datetime.fromisoformat(doc["savedAtUtc"]) > self._ttl:
                self._container.delete_item(item=doc["id"], partition_key=agent_name)
                return None
        return json.loads(doc["sessionJson"])

    def save(self, agent_name: str, thread_key: str, history: list[dict[str, Any]]) -> None:
        doc: dict[str, Any] = {
            "id": encode_azure_key(thread_key),
            "pk": agent_name,
            "threadKey": thread_key,
            "sessionJson": json.dumps(history),
            "savedAtUtc": datetime.now(timezone.utc).isoformat(),
        }
        if self._ttl is not None:
            doc["ttl"] = max(1, int(math.ceil(self._ttl.total_seconds())))
        self._container.upsert_item(doc)

    def delete(self, agent_name: str, thread_key: str) -> None:
        from azure.cosmos.exceptions import CosmosResourceNotFoundError
        try:
            self._container.delete_item(item=encode_azure_key(thread_key), partition_key=agent_name)
        except CosmosResourceNotFoundError:
            pass

    def list_keys(self, agent_name: str) -> list[str]:
        now = datetime.now(timezone.utc)
        items = list(self._container.query_items(
            query="SELECT c.threadKey, c.savedAtUtc FROM c WHERE c.pk = @pk",
            parameters=[{"name": "@pk", "value": agent_name}],
            enable_cross_partition_query=True,
        ))
        out: list[str] = []
        for i in items:
            if self._ttl is not None and i.get("savedAtUtc"):
                if now - datetime.fromisoformat(i["savedAtUtc"]) > self._ttl:
                    continue
            out.append(str(i["threadKey"]))
        return sorted(out)


class CosmosReminderStore:
    """Azure Cosmos DB durable reminder store with optimistic `_etag` leases."""

    safety_reconcile_sec: float | None = 2.0
    lease_sec: float = 60.0

    def __init__(self, cfg: dict[str, Any]) -> None:
        import threading
        from azure.core import MatchConditions  # type: ignore[import-not-found]
        rem_cfg = dict(cfg)
        if "reminders_container" in cfg:
            rem_cfg["container"] = cfg["reminders_container"]
        elif "container" in rem_cfg:
            rem_cfg.pop("container")
        self._container = _cosmos_container(rem_cfg, "autoorg-reminders")
        self._match_conditions = MatchConditions
        self._lock = threading.Lock()
        self._listeners: list[Callable[[], None]] = []

    @staticmethod
    def _doc_id(key: str, reminder_name: str) -> str:
        # \x1f cannot be confused with user text, unlike the legacy "__" join ("a__b"+"c" == "a"+"b__c").
        return encode_azure_key(f"{key}\x1f{reminder_name}")

    @staticmethod
    def _legacy_doc_id(key: str, reminder_name: str) -> str:
        return encode_azure_key(f"{key}__{reminder_name}")

    def _read_doc(self, actor_name: str, key: str, reminder_name: str) -> dict[str, Any] | None:
        """Reads the reminder under its current id, falling back to a legacy id that belongs to it."""
        from azure.cosmos.exceptions import CosmosResourceNotFoundError
        for doc_id in (self._doc_id(key, reminder_name), self._legacy_doc_id(key, reminder_name)):
            try:
                doc = self._container.read_item(item=doc_id, partition_key=actor_name)
            except CosmosResourceNotFoundError:
                continue
            if doc.get("actorKey") == key and doc.get("reminderName") == reminder_name:
                return doc
        return None

    def _delete_legacy(self, actor_name: str, key: str, reminder_name: str) -> None:
        from azure.cosmos.exceptions import CosmosResourceNotFoundError
        legacy_id = self._legacy_doc_id(key, reminder_name)
        try:
            doc = self._container.read_item(item=legacy_id, partition_key=actor_name)
        except CosmosResourceNotFoundError:
            return
        if doc.get("actorKey") == key and doc.get("reminderName") == reminder_name:
            try:
                self._container.delete_item(item=legacy_id, partition_key=actor_name)
            except CosmosResourceNotFoundError:
                pass

    def schedule(
        self, actor_name: str, key: str, reminder_name: str,
        correlation_id: str, after_sec: float, every_sec: float | None = None,
    ) -> None:
        import time
        due_at = time.time() + max(0.0, after_sec)
        self._container.upsert_item({
            "id": self._doc_id(key, reminder_name),
            "pk": actor_name,
            "actorName": actor_name,
            "actorKey": key,
            "reminderName": reminder_name,
            "correlationId": correlation_id,
            "scheduleId": uuid.uuid4().hex[:8],
            "nextDueEpochMs": int(due_at * 1000),
            "periodMs": int(every_sec * 1000) if (every_sec and every_sec > 0) else None,
            "tickSeq": 0,
        })
        self._delete_legacy(actor_name, key, reminder_name)
        with self._lock:
            listeners = list(self._listeners)
        for cb in listeners:
            try:
                cb()
            except Exception:
                pass

    def cancel(self, actor_name: str, key: str, reminder_name: str) -> None:
        from azure.cosmos.exceptions import CosmosResourceNotFoundError
        try:
            self._container.delete_item(item=self._doc_id(key, reminder_name), partition_key=actor_name)
        except CosmosResourceNotFoundError:
            pass
        self._delete_legacy(actor_name, key, reminder_name)

    def peek_next_due(self, actor_prefix: str | None = None) -> float | None:
        q = (
            "SELECT VALUE MIN(c.nextDueEpochMs) FROM c"
            if actor_prefix is None
            else "SELECT VALUE MIN(c.nextDueEpochMs) FROM c WHERE STARTSWITH(c.actorName, @pfx)"
        )
        params = [] if actor_prefix is None else [{"name": "@pfx", "value": actor_prefix}]
        vals = list(self._container.query_items(query=q, parameters=params, enable_cross_partition_query=True))
        if vals and vals[0]:
            return int(vals[0]) / 1000.0
        return None

    def claim_due(self, actor_prefix: str | None = None) -> list[Any]:
        import time
        from ..schedulers import DueReminderTick
        now_ms = int(time.time() * 1000)
        q = (
            "SELECT * FROM c WHERE c.nextDueEpochMs <= @now"
            if actor_prefix is None
            else "SELECT * FROM c WHERE c.nextDueEpochMs <= @now AND STARTSWITH(c.actorName, @pfx)"
        )
        params: list[dict[str, Any]] = [{"name": "@now", "value": now_ms}]
        if actor_prefix is not None:
            params.append({"name": "@pfx", "value": actor_prefix})
        claimed: list[DueReminderTick] = []
        for doc in list(self._container.query_items(query=q, parameters=params, enable_cross_partition_query=True)):
            etag = doc.get("_etag")
            seq = int(doc.get("tickSeq") or 0)
            pms = doc.get("periodMs")
            doc["nextDueEpochMs"] = now_ms + int(self.lease_sec * 1000)
            try:
                self._container.replace_item(item=doc["id"], body=doc, etag=etag, match_condition=self._match_conditions.IfNotModified)
            except Exception:
                # Another claimer leased it first (ETag mismatch) or it was cancelled.
                continue
            claimed.append(DueReminderTick(
                doc["actorName"], doc["actorKey"], doc["reminderName"],
                doc["correlationId"], seq + 1, str(doc.get("scheduleId") or ""),
                now_ms / 1000.0, int(pms) / 1000.0 if (pms and int(pms) > 0) else None,
            ))
        return claimed

    def complete(self, tick: Any) -> None:
        from azure.cosmos.exceptions import CosmosAccessConditionFailedError, CosmosResourceNotFoundError
        doc = self._read_doc(tick.actor_name, tick.key, tick.reminder_name)
        if doc is None or str(doc.get("scheduleId") or "") != tick.schedule_id or int(doc.get("tickSeq") or 0) != tick.tick_seq - 1:
            return
        etag = doc.get("_etag")
        try:
            if tick.period_sec:
                doc["tickSeq"] = tick.tick_seq
                doc["nextDueEpochMs"] = int((tick.claimed_at + tick.period_sec) * 1000)
                self._container.replace_item(item=doc["id"], body=doc, etag=etag, match_condition=self._match_conditions.IfNotModified)
            else:
                self._container.delete_item(item=doc["id"], partition_key=doc["pk"], etag=etag, match_condition=self._match_conditions.IfNotModified)
        except (CosmosAccessConditionFailedError, CosmosResourceNotFoundError):
            return

    def list_active(self, actor_prefix: str | None = None) -> list[Any]:
        from ..schedulers import ScheduledReminderInfo
        q = (
            "SELECT * FROM c"
            if actor_prefix is None
            else "SELECT * FROM c WHERE STARTSWITH(c.actorName, @pfx)"
        )
        params = [] if actor_prefix is None else [{"name": "@pfx", "value": actor_prefix}]
        out = [
            ScheduledReminderInfo(
                d["actorName"], d["actorKey"], d["reminderName"], d["correlationId"],
                int(d.get("nextDueEpochMs") or 0) / 1000.0,
                int(d["periodMs"]) / 1000.0 if d.get("periodMs") else None,
                int(d.get("tickSeq") or 0),
            )
            for d in self._container.query_items(query=q, parameters=params, enable_cross_partition_query=True)
        ]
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


class CosmosInboxDocumentStore:
    """Durable inbox documents in one Cosmos DB container (`inbox_container`, default `autoorg-inbox`; partition key
    `/pk`), the same items as .NET `CosmosInboxDocumentStore`: `{id, pk, ...fields}`, `_etag` conditions, and
    transactional batches."""

    _SYSTEM = frozenset(("id", "pk", "_rid", "_self", "_etag", "_attachments", "_ts"))

    def __init__(self, cfg: dict[str, Any], container: Any = None) -> None:
        if container is not None:
            self._container = container
            return
        inbox_cfg = dict(cfg)
        if "inbox_container" in cfg:
            inbox_cfg["container"] = cfg["inbox_container"]
        else:
            inbox_cfg.pop("container", None)
        self._container = _cosmos_container(inbox_cfg, "autoorg-inbox")

    @classmethod
    def _doc(cls, item: dict[str, Any]) -> Any:
        from ..inbox_documents import InboxDocument
        fields = {k: v for k, v in item.items() if k not in cls._SYSTEM}
        return InboxDocument(item["pk"], item["id"], fields, item.get("_etag"))

    @staticmethod
    def _body(pk: str, doc_id: str, fields: dict[str, Any]) -> dict[str, Any]:
        return {"id": doc_id, "pk": pk, **{k: v for k, v in fields.items() if v is not None}}

    def read(self, pk: str, doc_id: str) -> Any:
        from azure.cosmos.exceptions import CosmosResourceNotFoundError
        try:
            return self._doc(self._container.read_item(item=doc_id, partition_key=pk))
        except CosmosResourceNotFoundError:
            return None

    def query(self, pk=None, pk_prefix=None, id_from=None, id_to=None, filters=(), take=None) -> list[Any]:
        clauses: list[str] = []
        params: list[dict[str, Any]] = []

        def param(value: Any) -> str:
            name = f"@p{len(params)}"
            params.append({"name": name, "value": list(value) if isinstance(value, tuple) else value})
            return name

        if pk is not None:
            clauses.append(f"c.pk = {param(pk)}")
        if pk_prefix is not None:
            clauses.append(f"STARTSWITH(c.pk, {param(pk_prefix)})")
        if id_from is not None:
            clauses.append(f"c.id >= {param(id_from)}")
        if id_to is not None:
            clauses.append(f"c.id < {param(id_to)}")
        ops = {"eq": "=", "lt": "<", "le": "<=", "gt": ">", "ge": ">="}
        for field, op, value in filters:
            if op == "in":
                clauses.append(f'ARRAY_CONTAINS({param(value)}, c["{field}"])')
            else:
                clauses.append(f'c["{field}"] {ops[op]} {param(value)}')
        sql = (f"SELECT TOP {int(take)} * FROM c" if take is not None else "SELECT * FROM c")
        if clauses:
            sql += " WHERE " + " AND ".join(clauses)
        if pk is not None:
            sql += " ORDER BY c.id"
            items = self._container.query_items(query=sql, parameters=params, partition_key=pk)
        else:
            items = self._container.query_items(query=sql, parameters=params, enable_cross_partition_query=True)
        out = []
        for item in items:
            out.append(self._doc(item))
            if take is not None and len(out) >= take:
                break
        return out

    def try_batch(self, pk: str, ops: list[tuple]) -> bool:
        from azure.cosmos.exceptions import CosmosBatchOperationError
        batch: list[tuple] = []
        for op in ops:
            kind, doc_id = op[0], op[1]
            if kind == "create":
                batch.append(("create", (self._body(pk, doc_id, op[2]),)))
            elif kind == "replace":
                batch.append(("replace", (doc_id, self._body(pk, doc_id, op[2])), {"if_match_etag": op[3]} if op[3] is not None else {}))
            elif kind == "upsert":
                batch.append(("upsert", (self._body(pk, doc_id, op[2]),)))
            else:
                batch.append(("delete", (doc_id,), {"if_match_etag": op[2]} if op[2] is not None else {}))
        try:
            self._container.execute_item_batch(batch, partition_key=pk)
            return True
        except CosmosBatchOperationError as exc:
            if exc.status_code in (404, 409, 412):
                return False
            raise


def cosmos_inbox_store(cfg: dict[str, Any]) -> Any:
    """The `[actors] backend = "cosmos"` inbox store."""
    from ..inbox_documents import DocumentInboxStore
    return DocumentInboxStore(CosmosInboxDocumentStore(cfg))
