"""Azure Blob and Table Storage persistence backends for `autoorg-langgraph` (`[azure]` extra)."""
from __future__ import annotations

from datetime import datetime, timedelta, timezone
import hashlib
import json
import re
import time
from urllib.parse import urlparse
import uuid
from typing import Any, Callable, Mapping

from ..actor_store import (
    ActorLeaseLostError, ActorStateStore, ConditionalBatchClaims, LeaseLock, PersistedActorEntry,
    _deserialize_entry, held_lease, serialize_actor_entry,
)
from ..memory_backends import MemoryBackendBase
from ..thread_store import ThreadStore


_ACCOUNT_NAME_RE = re.compile(r"^[a-z0-9]{3,24}$")


def _opt(cfg: Mapping[str, Any] | None, key: str) -> str | None:
    if not cfg:
        return None
    raw = cfg.get(key)
    if raw is None:
        return None
    val = str(raw).strip()
    return val or None


def _parse_http_url(raw: str, key: str, context: str) -> str:
    parsed = urlparse(raw)
    if parsed.scheme not in ("http", "https") or not parsed.netloc:
        raise ValueError(f"Invalid '{key}' URI '{raw}' for {context} backend: expected an absolute http/https URL.")
    return raw


def _resolve_azure_endpoint(
    cfg: Mapping[str, Any] | None,
    service_endpoint_key: str,
    service_subdomain: str,
    service_label: str,
    context: str,
) -> str:
    specific = _opt(cfg, service_endpoint_key)
    if specific is not None:
        return _parse_http_url(specific, service_endpoint_key, context)
    account_url = _opt(cfg, "account_url")
    if account_url is not None:
        return _parse_http_url(account_url, "account_url", context)
    account_name = _opt(cfg, "account_name")
    if account_name is not None:
        normalized = account_name.lower()
        if not _ACCOUNT_NAME_RE.match(normalized):
            raise ValueError(
                f"Invalid 'account_name' value '{account_name}' for {context} backend: "
                "expected 3-24 lowercase alphanumeric characters."
            )
        return f"https://{normalized}.{service_subdomain}.core.windows.net"
    raise ValueError(
        f"Missing {service_label} configuration for {context} backend: specify 'connection_string', or "
        f"'{service_endpoint_key}' / 'account_url' / 'account_name' for Entra ID (DefaultAzureCredential) authentication."
    )


def resolve_azure_table_endpoint(cfg: Mapping[str, Any] | None, context: str = "azure_table") -> str:
    return _resolve_azure_endpoint(cfg, "table_endpoint", "table", "Azure Table Storage", context)


def resolve_azure_blob_endpoint(cfg: Mapping[str, Any] | None, context: str = "azure_blob") -> str:
    return _resolve_azure_endpoint(cfg, "blob_endpoint", "blob", "Azure Blob Storage", context)


def _get_managed_identity_client_id(
    cfg: Mapping[str, Any] | None = None,
    managed_identity_client_id: str | None = None,
) -> str | None:
    if managed_identity_client_id is not None and str(managed_identity_client_id).strip():
        return str(managed_identity_client_id).strip()
    return _opt(cfg, "managed_identity_client_id") or _opt(cfg, "azure_managed_identity_client_id")


def build_azure_credential(
    cfg: Mapping[str, Any] | None = None,
    *,
    managed_identity_client_id: str | None = None,
) -> Any:
    try:
        from azure.identity import DefaultAzureCredential  # type: ignore[import-not-found]
    except ImportError as exc:
        raise ImportError(
            "Azure Entra ID authentication requires azure-identity: pip install 'autoorg-langgraph[azure]'"
        ) from exc
    client_id = _get_managed_identity_client_id(cfg, managed_identity_client_id)
    if client_id:
        return DefaultAzureCredential(managed_identity_client_id=client_id)
    return DefaultAzureCredential()


def _merge_cfg(
    connection_string: str | None,
    *,
    account_url: str | None = None,
    endpoint_key: str,
    endpoint_val: str | None = None,
    account_name: str | None = None,
    managed_identity_client_id: str | None = None,
    cfg: Mapping[str, Any] | None = None,
) -> dict[str, Any]:
    merged: dict[str, Any] = dict(cfg) if cfg else {}
    if connection_string is not None and str(connection_string).strip():
        merged["connection_string"] = str(connection_string).strip()
    if endpoint_val is not None and str(endpoint_val).strip():
        merged[endpoint_key] = str(endpoint_val).strip()
    if account_url is not None and str(account_url).strip():
        merged["account_url"] = str(account_url).strip()
    if account_name is not None and str(account_name).strip():
        merged["account_name"] = str(account_name).strip()
    if managed_identity_client_id is not None and str(managed_identity_client_id).strip():
        merged["managed_identity_client_id"] = str(managed_identity_client_id).strip()
    return merged


def create_blob_service_client(
    connection_string: str | None = None,
    *,
    account_url: str | None = None,
    blob_endpoint: str | None = None,
    account_name: str | None = None,
    managed_identity_client_id: str | None = None,
    credential: Any = None,
    cfg: Mapping[str, Any] | None = None,
    context: str = "azure_blob",
) -> Any:
    try:
        from azure.storage.blob import BlobServiceClient  # type: ignore[import-not-found]
    except ImportError as exc:
        raise ImportError("Azure Blob backend requires [azure] extra: pip install 'autoorg-langgraph[azure]'") from exc
    merged = _merge_cfg(
        connection_string,
        account_url=account_url,
        endpoint_key="blob_endpoint",
        endpoint_val=blob_endpoint,
        account_name=account_name,
        managed_identity_client_id=managed_identity_client_id,
        cfg=cfg,
    )
    conn = _opt(merged, "connection_string")
    if conn is not None:
        return BlobServiceClient.from_connection_string(conn)
    endpoint = resolve_azure_blob_endpoint(merged, context=context)
    cred = credential if credential is not None else build_azure_credential(merged)
    return BlobServiceClient(account_url=endpoint, credential=cred)


def create_table_service_client(
    connection_string: str | None = None,
    *,
    account_url: str | None = None,
    table_endpoint: str | None = None,
    account_name: str | None = None,
    managed_identity_client_id: str | None = None,
    credential: Any = None,
    cfg: Mapping[str, Any] | None = None,
    context: str = "azure_table",
) -> Any:
    try:
        from azure.data.tables import TableServiceClient  # type: ignore[import-not-found]
    except ImportError as exc:
        raise ImportError("Azure Table backend requires [azure] extra: pip install 'autoorg-langgraph[azure]'") from exc
    merged = _merge_cfg(
        connection_string,
        account_url=account_url,
        endpoint_key="table_endpoint",
        endpoint_val=table_endpoint,
        account_name=account_name,
        managed_identity_client_id=managed_identity_client_id,
        cfg=cfg,
    )
    conn = _opt(merged, "connection_string")
    if conn is not None:
        return TableServiceClient.from_connection_string(conn)
    endpoint = resolve_azure_table_endpoint(merged, context=context)
    cred = credential if credential is not None else build_azure_credential(merged)
    return TableServiceClient(endpoint=endpoint, credential=cred)


def encode_azure_key(s: str) -> str:
    h = hashlib.sha256(s.encode("utf-8")).hexdigest()
    # Match .NET's UTF-16 prefix, including both surrogate code units.
    prefix = "".join(c if c.isascii() and (c.isalnum() or c in "-_") else "__" if ord(c) > 0xFFFF else "_" for c in s)[:40]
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
    capabilities = {**MemoryBackendBase.capabilities, "durability": "blob"}
    def __init__(
        self,
        store_name: str,
        kind: str,
        connection_string: str | None = None,
        container_name: str = "autoorg-store",
        *,
        account_url: str | None = None,
        blob_endpoint: str | None = None,
        account_name: str | None = None,
        managed_identity_client_id: str | None = None,
        credential: Any = None,
        cfg: Mapping[str, Any] | None = None,
    ) -> None:
        self.store_name = store_name
        self.kind = kind
        self._prefix = "stores/" + hashlib.sha256(store_name.encode("utf-8")).hexdigest() + "/"
        svc = create_blob_service_client(
            connection_string,
            account_url=account_url,
            blob_endpoint=blob_endpoint,
            account_name=account_name,
            managed_identity_client_id=managed_identity_client_id,
            credential=credential,
            cfg=cfg,
            context="azure_blob",
        )
        self._container = svc.get_container_client(container_name)
        from azure.core.exceptions import ResourceExistsError
        try:
            self._container.create_container()
        except ResourceExistsError:
            pass
        self.backend_description = f"azure_blob ({container_name})"

    def read_all(self) -> list[str]:
        out: list[str] = []
        for b in self._container.list_blobs(name_starts_with=self._prefix + "entries/"):
            txt = self._container.get_blob_client(b.name).download_blob().readall().decode("utf-8")
            short_name = b.name[len(self._prefix + "entries/"):]
            if self.kind == "Kv":
                item = json.loads(txt)
                txt = f"{item['key']}={item['content']}"
            out.append(f"[{short_name}] {txt}" if self.kind == "Artifact" else txt)
        return out

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        if self.kind == "Artifact":
            sha = hashlib.sha256(content.encode("utf-8")).hexdigest()[:16]
            name = f"{self._prefix}entries/{sha}.txt"
        else:
            safe = encode_azure_key(key) if key is not None else f"entry-{uuid.uuid4().hex}"
            name = f"{self._prefix}entries/{safe}.txt"
        if self.kind == "Kv":
            content = json.dumps({"key": key if key is not None else safe, "content": content, "author": author})
        self._container.get_blob_client(name).upload_blob(content.encode("utf-8"), overwrite=True)

    def query(self, query_text: str, top_k: int = 5) -> list[str]:
        if top_k <= 0:
            return []
        if self.kind == "Kv":
            from azure.core.exceptions import ResourceNotFoundError
            name = self._prefix + "entries/" + encode_azure_key(query_text.strip()) + ".txt"
            try:
                item = json.loads(self._container.get_blob_client(name).download_blob().readall().decode("utf-8"))
            except ResourceNotFoundError:
                pass
            else:
                return [f"{item['key']}={item['content']}"]
        return super().query(query_text, top_k)

    def propose(self, content: str, author: str) -> None:
        name = f"{self._prefix}staged/{int(datetime.now(timezone.utc).timestamp()*1000)}-{uuid.uuid4().hex}.json"
        self._container.get_blob_client(name).upload_blob(
            json.dumps({"ProposedBy": author, "Entry": content}).encode("utf-8"), overwrite=True
        )

    def _list_staged_with_names(self) -> list[tuple[str, str, str]]:
        out: list[tuple[str, str, str]] = []
        for b in self._container.list_blobs(name_starts_with=self._prefix + "staged/"):
            raw = json.loads(self._container.get_blob_client(b.name).download_blob().readall().decode("utf-8"))
            author = str(raw.get("ProposedBy") or raw.get("author") or "")
            entry = str(raw.get("Entry") or raw.get("entry") or "")
            out.append((b.name, author, entry))
        return out

    def peek_staged(self) -> list[tuple[str, str]]:
        return [(a, e) for _, a, e in self._list_staged_with_names()]

    def clear_staged(self) -> None:
        for b in self._container.list_blobs(name_starts_with=self._prefix + "staged/"):
            self._container.delete_blob(b.name)

    def curate_staged(self, pred: Callable[[str], bool] | None = None) -> int:
        staged = self._list_staged_with_names()
        n = 0
        for blob_name, author, entry in staged:
            if pred is None or pred(entry):
                self.write_or_append("curated_" + hashlib.sha256(blob_name.encode("utf-8")).hexdigest(), entry, author)
                n += 1
            self._container.delete_blob(blob_name)
        return n

    def curate_staged_at_index(self, index: int, promote: bool) -> int:
        staged = self._list_staged_with_names()
        if index < 0 or index >= len(staged):
            return 0
        blob_name, author, entry = staged[index]
        if promote:
            self.write_or_append("curated_" + hashlib.sha256(blob_name.encode("utf-8")).hexdigest(), entry, author)
        self._container.delete_blob(blob_name)
        return 1 if promote else 0

    def curate_matching_staged(self, entry: str, curator: str) -> int:
        if entry == "*":
            return self.curate_staged()
        staged = self._list_staged_with_names()
        match = next(((b, a) for b, a, e in staged if e == entry), None)
        self.write_or_append("curated_" + hashlib.sha256(match[0].encode("utf-8")).hexdigest() if match else None,
                             entry, match[1] if match is not None else curator)
        if match is not None:
            self._container.delete_blob(match[0])
        return 1


class AzureTableMemoryBackend(MemoryBackendBase):
    capabilities = {**MemoryBackendBase.capabilities, "durability": "entity"}
    def __init__(
        self,
        store_name: str,
        kind: str,
        connection_string: str | None = None,
        table_name: str = "AutoOrgMem",
        *,
        account_url: str | None = None,
        table_endpoint: str | None = None,
        account_name: str | None = None,
        managed_identity_client_id: str | None = None,
        credential: Any = None,
        cfg: Mapping[str, Any] | None = None,
    ) -> None:
        self.store_name = store_name
        self.kind = kind
        self._pk = encode_azure_key(store_name)
        svc = create_table_service_client(
            connection_string,
            account_url=account_url,
            table_endpoint=table_endpoint,
            account_name=account_name,
            managed_identity_client_id=managed_identity_client_id,
            credential=credential,
            cfg=cfg,
            context="azure_table",
        )
        self._table = svc.create_table_if_not_exists(table_name)
        self.backend_description = f"azure_table ({table_name})"

    def read_all(self) -> list[str]:
        rows = self._table.query_entities("PartitionKey eq @pk", parameters={"pk": self._pk})
        out: list[str] = []
        for e in rows:
            val = str(e.get("Content", ""))
            ok = e.get("OrigKey")
            out.append(f"{ok}={val}" if self.kind == "Kv" and ok is not None else val)
        return out

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        rk = encode_azure_key(key) if key is not None else f"{int(datetime.now(timezone.utc).timestamp()*1000):019d}_{uuid.uuid4().hex[:12]}"
        self._table.upsert_entity({
            "PartitionKey": self._pk,
            "RowKey": rk,
            "OrigKey": key if key is not None else rk,
            "Content": content,
            "Author": author,
        })

    def query(self, query_text: str, top_k: int = 5) -> list[str]:
        if top_k <= 0:
            return []
        if self.kind == "Kv":
            from azure.core.exceptions import ResourceNotFoundError
            try:
                item = self._table.get_entity(self._pk, encode_azure_key(query_text.strip()))
            except ResourceNotFoundError:
                pass
            else:
                return [f"{item['OrigKey']}={item['Content']}"]
        return super().query(query_text, top_k)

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
                self.write_or_append("curated_" + e["RowKey"], entry, author)
                n += 1
            self._table.delete_entity(e["PartitionKey"], e["RowKey"])
        return n

    def curate_staged_at_index(self, index: int, promote: bool) -> int:
        rows = list(self._table.query_entities("PartitionKey eq @pk", parameters={"pk": f"{self._pk}_staged"}))
        if index < 0 or index >= len(rows):
            return 0
        target = rows[index]
        if promote:
            self.write_or_append("curated_" + target["RowKey"], str(target.get("Content", "")), str(target.get("Author", "")))
        self._table.delete_entity(target["PartitionKey"], target["RowKey"])
        return 1 if promote else 0

    def curate_matching_staged(self, entry: str, curator: str) -> int:
        if entry == "*":
            return self.curate_staged()
        rows = list(self._table.query_entities("PartitionKey eq @pk", parameters={"pk": f"{self._pk}_staged"}))
        match = next((e for e in rows if str(e.get("Content", "")) == entry), None)
        self.write_or_append("curated_" + match["RowKey"] if match else None,
                             entry, str(match.get("Author", "")) if match is not None else curator)
        if match is not None:
            self._table.delete_entity(match["PartitionKey"], match["RowKey"])
        return 1


class AzureTableActorStateStore(ConditionalBatchClaims, ActorStateStore):
    """Actor records, their turn locks and outbox claims share the actor's partition. Lock and claim row keys
    contain `~`, which `encode_azure_key` (the actor row key encoding) never produces, and carry no
    `PayloadJson`, so actor scans skip them."""
    is_distributed = True
    capabilities = {**ActorStateStore.capabilities, "durability": "conditional-entity",
                    "turn_coordination": "lease-lock"}
    lock_ttl_sec = 30.0
    lock_wait_sec = 120.0
    def __init__(
        self,
        connection_string: str | None = None,
        table_name: str = "AutoOrgActors",
        *,
        account_url: str | None = None,
        table_endpoint: str | None = None,
        account_name: str | None = None,
        managed_identity_client_id: str | None = None,
        credential: Any = None,
        cfg: Mapping[str, Any] | None = None,
    ) -> None:
        svc = create_table_service_client(
            connection_string,
            account_url=account_url,
            table_endpoint=table_endpoint,
            account_name=account_name,
            managed_identity_client_id=managed_identity_client_id,
            credential=credential,
            cfg=cfg,
            context="actors.azure_table",
        )
        self._table = svc.create_table_if_not_exists(table_name)

    def load_all(self) -> list[PersistedActorEntry]:
        return [_deserialize_entry(json.loads(str(e["PayloadJson"])))
                for e in self._table.list_entities() if "PayloadJson" in e]

    def get_pending_outbox_stats(self) -> tuple[int, float]:
        from ..actor_store import _accumulate_pending_batch_stats
        rows = [json.loads(str(e["PayloadJson"])) for e in self._table.list_entities(select=["PayloadJson"]) if "PayloadJson" in e]
        return _accumulate_pending_batch_stats(rows)

    @staticmethod
    def _lock_entity(actor_name: str, key: str, owner: str, expires_at: float) -> dict[str, Any]:
        return {"PartitionKey": encode_azure_key(actor_name), "RowKey": encode_azure_key(key) + "~actor-lock",
                "LockOwner": owner, "ExpiresAtMs": str(int(expires_at * 1000))}

    def acquire_distributed_lock(self, actor_name: str, key: str):
        from azure.core import MatchConditions
        from azure.core.exceptions import ResourceExistsError, ResourceModifiedError, ResourceNotFoundError
        from azure.data.tables import UpdateMode
        probe = self._lock_entity(actor_name, key, "", 0)
        pk, rk = probe["PartitionKey"], probe["RowKey"]
        lost = (ResourceExistsError, ResourceModifiedError, ResourceNotFoundError)

        def try_acquire(owner: str, expires_at: float) -> Any:
            try:
                cur = self._table.get_entity(pk, rk)
            except ResourceNotFoundError:
                cur = None
            try:
                if cur is None:
                    return self._table.create_entity(self._lock_entity(actor_name, key, owner, expires_at))["etag"]
                if int(cur.get("ExpiresAtMs") or 0) > int(time.time() * 1000):
                    return None
                return self._table.update_entity(self._lock_entity(actor_name, key, owner, expires_at), mode=UpdateMode.REPLACE,
                                                 etag=cur.metadata["etag"], match_condition=MatchConditions.IfNotModified)["etag"]
            except lost:
                return None

        def renew(etag: Any, owner: str, expires_at: float) -> Any:
            try:
                return self._table.update_entity(self._lock_entity(actor_name, key, owner, expires_at), mode=UpdateMode.REPLACE,
                                                 etag=etag, match_condition=MatchConditions.IfNotModified)["etag"]
            except lost:
                return None

        def release(etag: Any, owner: str) -> None:
            try:
                self._table.delete_entity(pk, rk, etag=etag, match_condition=MatchConditions.IfNotModified)
            except lost:
                pass

        return LeaseLock(f"{actor_name}/{key}", try_acquire, renew, release, self.lock_ttl_sec, self.lock_wait_sec,
                         scope=(id(self), actor_name, key))

    def load_one(self, actor_name: str, key: str) -> PersistedActorEntry | None:
        from azure.core.exceptions import ResourceNotFoundError
        try:
            entity = self._table.get_entity(encode_azure_key(actor_name), encode_azure_key(key))
        except ResourceNotFoundError:
            return None
        return _deserialize_entry(json.loads(entity["PayloadJson"]))

    def _mutate(self, actor_name: str, key: str, mutation: Callable) -> None:
        from azure.core import MatchConditions
        from azure.core.exceptions import ResourceNotFoundError, ResourceExistsError, ResourceModifiedError
        from azure.data.tables import TableTransactionError, UpdateMode
        pk, rk = encode_azure_key(actor_name), encode_azure_key(key)
        lease = held_lease((id(self), actor_name, key))
        for _ in range(32):
            try:
                old = self._table.get_entity(pk, rk)
            except ResourceNotFoundError:
                old = None
            entry = mutation(_deserialize_entry(json.loads(old["PayloadJson"])) if old else None)
            if entry is None:
                return
            payload = json.dumps(serialize_actor_entry(entry), allow_nan=False)
            if len(payload.encode("utf-16-le")) > 65536:
                raise ValueError("Actor record exceeds Azure Table's 64 KiB property limit")
            entity = {"PartitionKey": pk, "RowKey": rk, "PayloadJson": payload}
            if lease is not None:
                write = ("create", entity) if old is None else (
                    "update", entity, {"mode": UpdateMode.REPLACE, "etag": old.metadata["etag"],
                                       "match_condition": MatchConditions.IfNotModified})
                committed = False

                def fenced(handle: Any, owner: str, expires_at: float) -> Any:
                    # The lock renewal and the actor write commit together or not at all.
                    nonlocal committed
                    lock = self._lock_entity(actor_name, key, owner, expires_at)
                    try:
                        results = self._table.submit_transaction([
                            ("update", lock, {"mode": UpdateMode.REPLACE, "etag": handle,
                                              "match_condition": MatchConditions.IfNotModified}),
                            write,
                        ])
                    except TableTransactionError as exc:
                        if exc.status_code not in (404, 409, 412):
                            raise
                        try:
                            current = self._table.get_entity(lock["PartitionKey"], lock["RowKey"]).metadata["etag"]
                        except ResourceNotFoundError:
                            current = None
                        if current != handle:
                            raise ActorLeaseLostError(
                                f"Distributed actor lock '{actor_name}/{key}' was lost; the turn was not committed") from None
                        return handle
                    committed = True
                    return results[0]["etag"]

                lease.fenced_write(fenced)
                if committed:
                    return
                continue
            try:
                if old is None:
                    self._table.create_entity(entity)
                else:
                    self._table.update_entity(entity, mode=UpdateMode.REPLACE,
                                              etag=old.metadata["etag"], match_condition=MatchConditions.IfNotModified)
                return
            except (ResourceExistsError, ResourceModifiedError, ResourceNotFoundError):
                continue
        raise RuntimeError("Actor record changed repeatedly during conditional mutation")

    # Outbox claims use the .NET AzureTableBatchLeaseRecords keys and properties, so mixed replicas share them.
    @staticmethod
    def _claim_keys(actor_name: str, key: str, batch_id: str) -> tuple[str, str]:
        return encode_azure_key(actor_name), encode_azure_key(key) + "~outbox-claim~" + encode_azure_key(batch_id)

    @classmethod
    def _claim_entity(cls, actor_name: str, key: str, batch_id: str, owner: str, until: float) -> dict[str, Any]:
        from azure.data.tables import EdmType, EntityProperty
        pk, rk = cls._claim_keys(actor_name, key, batch_id)
        return {"PartitionKey": pk, "RowKey": rk, "ClaimedBy": owner,
                "ClaimedUntilMs": EntityProperty(int(until * 1000), EdmType.INT64)}

    def _read_claim(self, actor_name: str, key: str, batch_id: str) -> tuple[str, float, Any] | None:
        from azure.core.exceptions import ResourceNotFoundError
        try:
            entity = self._table.get_entity(*self._claim_keys(actor_name, key, batch_id))
        except ResourceNotFoundError:
            return None
        until = entity.get("ClaimedUntilMs") or 0
        until = getattr(until, "value", until)
        return str(entity.get("ClaimedBy") or ""), int(until) / 1000.0, entity.metadata["etag"]

    def _create_claim(self, actor_name: str, key: str, batch_id: str, owner: str, until: float) -> bool:
        from azure.core.exceptions import ResourceExistsError
        try:
            self._table.create_entity(self._claim_entity(actor_name, key, batch_id, owner, until))
            return True
        except ResourceExistsError:
            return False

    def _replace_claim(self, actor_name: str, key: str, batch_id: str, owner: str, until: float, etag: Any) -> bool:
        from azure.core import MatchConditions
        from azure.core.exceptions import ResourceModifiedError, ResourceNotFoundError
        from azure.data.tables import UpdateMode
        try:
            self._table.update_entity(self._claim_entity(actor_name, key, batch_id, owner, until), mode=UpdateMode.REPLACE,
                                      etag=etag, match_condition=MatchConditions.IfNotModified)
            return True
        except (ResourceModifiedError, ResourceNotFoundError):
            return False

    def try_checkpoint_batch(
        self, actor_name: str, key: str, batch_id: str, owner: str, delivered_through: int
    ) -> bool:
        if type(delivered_through) is not int or delivered_through < 0:
            raise ValueError("delivered_through must be a non-negative integer")
        from azure.core import MatchConditions
        from azure.core.exceptions import ResourceModifiedError, ResourceNotFoundError
        from azure.data.tables import TableTransactionError, UpdateMode
        pk, rk = encode_azure_key(actor_name), encode_azure_key(key)
        for _ in range(32):
            claim = self._read_claim(actor_name, key, batch_id)
            if claim is None or claim[0] != owner or claim[1] <= time.time():
                return False
            try:
                old = self._table.get_entity(pk, rk)
            except ResourceNotFoundError:
                return False
            entry = _deserialize_entry(json.loads(old["PayloadJson"]))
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
            actor_entity = {"PartitionKey": pk, "RowKey": rk,
                            "PayloadJson": json.dumps(serialize_actor_entry(entry), allow_nan=False)}
            claim_entity = self._claim_entity(actor_name, key, batch_id, claim[0], claim[1])
            try:
                self._table.submit_transaction([
                    ("update", claim_entity, {"mode": UpdateMode.REPLACE, "etag": claim[2],
                                              "match_condition": MatchConditions.IfNotModified}),
                    ("update", actor_entity, {"mode": UpdateMode.REPLACE, "etag": old.metadata["etag"],
                                              "match_condition": MatchConditions.IfNotModified}),
                ])
                return True
            except (TableTransactionError, ResourceModifiedError, ResourceNotFoundError) as exc:
                status = getattr(exc, "status_code", None)
                if status is None or status in (404, 412):
                    continue
                raise
        return False

    def _delete_claim(self, actor_name: str, key: str, batch_id: str, etag: Any | None) -> None:
        from azure.core import MatchConditions
        from azure.core.exceptions import ResourceModifiedError, ResourceNotFoundError
        conditional = {} if etag is None else {"etag": etag, "match_condition": MatchConditions.IfNotModified}
        try:
            self._table.delete_entity(*self._claim_keys(actor_name, key, batch_id), **conditional)
        except (ResourceModifiedError, ResourceNotFoundError):
            pass


class AzureTableThreadStore(ThreadStore):
    capabilities = {**ThreadStore.capabilities, "durability": "entity"}
    def __init__(
        self,
        connection_string: str | None = None,
        table_name: str = "AutoOrgThreads",
        ttl_hours: float | None = None,
        *,
        account_url: str | None = None,
        table_endpoint: str | None = None,
        account_name: str | None = None,
        managed_identity_client_id: str | None = None,
        credential: Any = None,
        cfg: Mapping[str, Any] | None = None,
    ) -> None:
        self._ttl = timedelta(hours=ttl_hours) if ttl_hours else None
        svc = create_table_service_client(
            connection_string,
            account_url=account_url,
            table_endpoint=table_endpoint,
            account_name=account_name,
            managed_identity_client_id=managed_identity_client_id,
            credential=credential,
            cfg=cfg,
            context="threads.azure_table",
        )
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
        from azure.core.exceptions import ResourceNotFoundError
        try:
            self._table.delete_entity(encode_azure_key(agent_name), encode_azure_key(thread_key))
        except ResourceNotFoundError:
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
    """Azure Table Storage durable reminder store with ETag optimistic-concurrency leases."""

    safety_reconcile_sec: float | None = 2.0
    lease_sec: float = 60.0

    def __init__(
        self,
        connection_string: str | None = None,
        table_name: str = "AutoOrgReminders",
        *,
        account_url: str | None = None,
        table_endpoint: str | None = None,
        account_name: str | None = None,
        managed_identity_client_id: str | None = None,
        credential: Any = None,
        cfg: Mapping[str, Any] | None = None,
    ) -> None:
        try:
            from azure.data.tables import EdmType  # type: ignore[import-not-found]
            from azure.core import MatchConditions  # type: ignore[import-not-found]
        except ImportError as exc:
            raise ImportError("Azure Table backend requires [azure] extra: pip install 'autoorg-langgraph[azure]'") from exc
        import threading
        self._edm_int64 = EdmType.INT64
        self._match_conditions = MatchConditions
        svc = create_table_service_client(
            connection_string,
            account_url=account_url,
            table_endpoint=table_endpoint,
            account_name=account_name,
            managed_identity_client_id=managed_identity_client_id,
            credential=credential,
            cfg=cfg,
            context="reminders.azure_table",
        )
        self._table = svc.get_table_client(table_name)
        try:
            self._table.create_table()
        except Exception:
            pass
        self._lock = threading.Lock()
        self._listeners: list[Callable[[], None]] = []

    @staticmethod
    def _rk(key: str, reminder_name: str) -> str:
        return encode_azure_key(f"{key}\x1f{reminder_name}")

    @staticmethod
    def _edm_int(val: Any) -> int:
        if val is None:
            return 0
        if hasattr(val, "value"):
            val = val.value
        return int(val) if val is not None else 0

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
            "NextDueEpochMs": (int(due_at * 1000), self._edm_int64),
            "PeriodMs": (int(every_sec * 1000) if (every_sec and every_sec > 0) else 0, self._edm_int64),
            "TickSeq": (0, self._edm_int64),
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
            ms = self._edm_int(e.get("NextDueEpochMs"))
            if ms > 0:
                due = ms / 1000.0
                if earliest is None or due < earliest:
                    earliest = due
        return earliest

    def claim_due(self, actor_prefix: str | None = None) -> list[Any]:
        import time
        from azure.core.exceptions import ResourceModifiedError, ResourceNotFoundError
        from ..schedulers import DueReminderTick
        now_ms = int(time.time() * 1000)
        claimed: list[DueReminderTick] = []
        for e in self._table.query_entities(f"NextDueEpochMs le {now_ms}L"):
            an = str(e.get("ActorName") or "")
            if actor_prefix is not None and not an.startswith(actor_prefix):
                continue
            etag = e.metadata.get("etag") if hasattr(e, "metadata") else None
            seq = self._edm_int(e.get("TickSeq"))
            period_ms = self._edm_int(e.get("PeriodMs"))
            try:
                self._table.update_entity(
                    self._entity_with(e, now_ms + int(self.lease_sec * 1000), seq),
                    etag=etag, match_condition=self._match_conditions.IfNotModified,
                )
            except (ResourceModifiedError, ResourceNotFoundError):
                # Another claimer leased it first (ETag mismatch) or it was cancelled.
                continue
            claimed.append(DueReminderTick(
                an, str(e.get("ActorKey") or ""), str(e.get("ReminderName") or ""),
                str(e.get("CorrelationId") or ""), seq + 1, str(e.get("ScheduleId") or ""),
                now_ms / 1000.0, period_ms / 1000.0 if period_ms > 0 else None,
            ))
        return claimed

    def _entity_with(self, e: Any, next_due_ms: int, tick_seq: int) -> dict[str, Any]:
        return {
            "PartitionKey": e["PartitionKey"],
            "RowKey": e["RowKey"],
            "ActorName": str(e.get("ActorName") or ""),
            "ActorKey": str(e.get("ActorKey") or ""),
            "ReminderName": str(e.get("ReminderName") or ""),
            "CorrelationId": str(e.get("CorrelationId") or ""),
            "ScheduleId": str(e.get("ScheduleId") or ""),
            "NextDueEpochMs": (next_due_ms, self._edm_int64),
            "PeriodMs": (self._edm_int(e.get("PeriodMs")), self._edm_int64),
            "TickSeq": (tick_seq, self._edm_int64),
        }

    def complete(self, tick: Any) -> None:
        from azure.core.exceptions import ResourceModifiedError, ResourceNotFoundError
        try:
            e = self._table.get_entity(encode_azure_key(tick.actor_name), self._rk(tick.key, tick.reminder_name))
        except ResourceNotFoundError:
            return
        if str(e.get("ScheduleId") or "") != tick.schedule_id or self._edm_int(e.get("TickSeq")) != tick.tick_seq - 1:
            return
        etag = e.metadata.get("etag")
        try:
            if tick.period_sec:
                next_ms = round(tick.claimed_at * 1000) + round(tick.period_sec * 1000)
                self._table.update_entity(self._entity_with(e, next_ms, tick.tick_seq),
                                          etag=etag, match_condition=self._match_conditions.IfNotModified)
            else:
                self._table.delete_entity(e["PartitionKey"], e["RowKey"], etag=etag,
                                          match_condition=self._match_conditions.IfNotModified)
        except (ResourceModifiedError, ResourceNotFoundError):
            return

    def list_active(self, actor_prefix: str | None = None) -> list[Any]:
        from ..schedulers import ScheduledReminderInfo
        out: list[ScheduledReminderInfo] = []
        for e in self._table.list_entities():
            an = str(e.get("ActorName") or "")
            if actor_prefix is not None and not an.startswith(actor_prefix):
                continue
            pms = self._edm_int(e.get("PeriodMs"))
            out.append(ScheduledReminderInfo(
                an, str(e.get("ActorKey") or ""), str(e.get("ReminderName") or ""),
                str(e.get("CorrelationId") or ""), self._edm_int(e.get("NextDueEpochMs")) / 1000.0,
                pms / 1000.0 if pms > 0 else None, self._edm_int(e.get("TickSeq")),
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


class AzureTableInboxDocumentStore:
    """Durable inbox documents on one Azure Table (default `AutoOrgInbox`), the same entities as .NET
    `AzureTableInboxDocumentStore`: partition key and row key are the document's partition and id, integers are
    `Edm.Int64`, and strings longer than 30,000 UTF-16 code units (never split inside a surrogate pair) continue in
    `{field}__1`, `{field}__2`, ... properties.
    Batches are entity group transactions."""

    _CHUNK = 30_000

    def __init__(
        self,
        connection_string: str | None = None,
        table_name: str = "AutoOrgInbox",
        *,
        account_url: str | None = None,
        table_endpoint: str | None = None,
        account_name: str | None = None,
        managed_identity_client_id: str | None = None,
        credential: Any = None,
        cfg: Mapping[str, Any] | None = None,
    ) -> None:
        svc = create_table_service_client(
            connection_string,
            account_url=account_url,
            table_endpoint=table_endpoint,
            account_name=account_name,
            managed_identity_client_id=managed_identity_client_id,
            credential=credential,
            cfg=cfg,
            context="inbox.azure_table",
        )
        self._table = svc.get_table_client(table_name)
        try:
            self._table.create_table()
        except Exception:
            pass

    def _entity(self, pk: str, doc_id: str, fields: dict[str, Any]) -> dict[str, Any]:
        from azure.data.tables import EdmType, EntityProperty
        from ..inbox_documents import split_utf16, utf16_len
        e: dict[str, Any] = {"PartitionKey": pk, "RowKey": doc_id}
        for k, v in fields.items():
            if v is None:
                continue
            if isinstance(v, bool):
                e[k] = v
            elif isinstance(v, int):
                e[k] = EntityProperty(v, EdmType.INT64)
            elif isinstance(v, str) and utf16_len(v) > self._CHUNK:
                for n, part in enumerate(split_utf16(v, self._CHUNK)):
                    e[k if n == 0 else f"{k}__{n}"] = part
            else:
                e[k] = v
        return e

    @staticmethod
    def _doc(entity: Any) -> Any:
        from ..inbox_documents import InboxDocument
        fields: dict[str, Any] = {}
        for k, v in entity.items():
            if k in ("PartitionKey", "RowKey", "Timestamp") or "__" in k or k.startswith("odata"):
                continue
            if isinstance(v, tuple) and hasattr(v, "value"):
                v = v.value
            if isinstance(v, str) and f"{k}__1" in entity:
                n, parts = 1, [v]
                while f"{k}__{n}" in entity:
                    parts.append(entity[f"{k}__{n}"])
                    n += 1
                v = "".join(parts)
            fields[k] = v
        etag = (getattr(entity, "metadata", None) or {}).get("etag")
        return InboxDocument(entity["PartitionKey"], entity["RowKey"], fields, etag)

    @staticmethod
    def _quote(s: str) -> str:
        return "'" + s.replace("'", "''") + "'"

    @classmethod
    def _literal(cls, v: Any) -> str:
        if isinstance(v, bool):
            return "true" if v else "false"
        if isinstance(v, int):
            return f"{v}L"
        return cls._quote(str(v))

    @classmethod
    def query_filter(cls, pk=None, pk_prefix=None, id_from=None, id_to=None, filters=()) -> str | None:
        clauses = []
        if pk is not None:
            clauses.append(f"PartitionKey eq {cls._quote(pk)}")
        if pk_prefix:
            clauses.append(f"PartitionKey ge {cls._quote(pk_prefix)} and PartitionKey lt {cls._quote(pk_prefix[:-1] + chr(ord(pk_prefix[-1]) + 1))}")
        if id_from is not None:
            clauses.append(f"RowKey ge {cls._quote(id_from)}")
        if id_to is not None:
            clauses.append(f"RowKey lt {cls._quote(id_to)}")
        for field, op, value in filters:
            if op == "in":
                clauses.append("(" + " or ".join(f"{field} eq {cls._quote(v)}" for v in value) + ")")
            else:
                clauses.append(f"{field} {op} {cls._literal(value)}")
        return " and ".join(clauses) if clauses else None

    def read(self, pk: str, doc_id: str) -> Any:
        from azure.core.exceptions import ResourceNotFoundError
        try:
            return self._doc(self._table.get_entity(partition_key=pk, row_key=doc_id))
        except ResourceNotFoundError:
            return None

    def query(self, pk=None, pk_prefix=None, id_from=None, id_to=None, filters=(), take=None) -> list[Any]:
        flt = self.query_filter(pk, pk_prefix, id_from, id_to, filters)
        page = min(take, 1000) if take else None
        entities = (self._table.query_entities(flt, results_per_page=page) if flt is not None
                    else self._table.list_entities(results_per_page=page))
        out = []
        for e in entities:
            out.append(self._doc(e))
            if take is not None and len(out) >= take:
                break
        return out

    def try_batch(self, pk: str, ops: list[tuple]) -> bool:
        from azure.core import MatchConditions
        from azure.core.exceptions import HttpResponseError
        from azure.data.tables import TableTransactionError, UpdateMode
        actions: list[tuple] = []
        for op in ops:
            kind, doc_id = op[0], op[1]
            if kind == "create":
                actions.append(("create", self._entity(pk, doc_id, op[2])))
            elif kind == "replace":
                options: dict[str, Any] = {"mode": UpdateMode.REPLACE}
                if op[3] is not None:
                    options.update(etag=op[3], match_condition=MatchConditions.IfNotModified)
                actions.append(("update", self._entity(pk, doc_id, op[2]), options))
            elif kind == "upsert":
                actions.append(("upsert", self._entity(pk, doc_id, op[2]), {"mode": UpdateMode.REPLACE}))
            elif op[2] is not None:
                actions.append(("delete", {"PartitionKey": pk, "RowKey": doc_id},
                                {"etag": op[2], "match_condition": MatchConditions.IfNotModified}))
            else:
                actions.append(("delete", {"PartitionKey": pk, "RowKey": doc_id}))
        try:
            self._table.submit_transaction(actions)
            return True
        except (TableTransactionError, HttpResponseError) as exc:
            if getattr(exc, "status_code", None) in (404, 409, 412):
                return False
            raise


def azure_table_inbox_store(cfg: dict[str, Any]) -> Any:
    """The `[actors] backend = "azure_table"` inbox store (`inbox_table`, default `AutoOrgInbox`)."""
    from ..inbox_documents import DocumentInboxStore
    return DocumentInboxStore(
        AzureTableInboxDocumentStore(cfg.get("connection_string"), str(cfg.get("inbox_table", "AutoOrgInbox")), cfg=cfg)
    )
