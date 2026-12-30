"""Unit tests for Azure Storage Entra ID / Managed Identity (DefaultAzureCredential) configuration."""
from __future__ import annotations

from pathlib import Path
import sys
import types
from typing import Any

import pytest

from autoorg_core.bindings import ActorStoreBindingEntry, MemoryBindingEntry, SectionReader, ThreadStoreBindingEntry
from autoorg_core.backends import (
    resolve_actor_store,
    resolve_inbox_store,
    resolve_memory_backend,
    resolve_reminder_store,
    resolve_thread_store,
)
from autoorg_core.backends.azure_storage import (
    create_blob_service_client,
    create_table_service_client,
    AzureStorageOptions,
    resolve_azure_blob_endpoint,
    resolve_azure_table_endpoint,
)


def _install_fake_azure(monkeypatch: pytest.MonkeyPatch) -> dict[str, list[Any]]:
    calls: dict[str, list[Any]] = {
        "credential": [],
        "table_conn": [],
        "table_entra": [],
        "blob_conn": [],
        "blob_entra": [],
    }

    class FakeCredential:
        def __init__(self, **kwargs: Any) -> None:
            self.kwargs = kwargs
            calls["credential"].append(kwargs)

    class FakeTableClient:
        def __init__(self, name: str, *, fail_create: bool = False) -> None:
            self.table_name = name
            self._fail_create = fail_create

        def create_table(self) -> None:
            if self._fail_create:
                raise PermissionError("Table-scoped SAS cannot create tables")

    class FakeTableServiceClient:
        fail_table_create = False

        def __init__(self, endpoint: str, credential: Any = None) -> None:
            self.endpoint = endpoint
            self.credential = credential
            calls["table_entra"].append((endpoint, credential))

        @classmethod
        def from_connection_string(cls, conn: str) -> "FakeTableServiceClient":
            obj = cls.__new__(cls)
            obj.endpoint = conn
            obj.credential = None
            calls["table_conn"].append(conn)
            return obj

        def create_table_if_not_exists(self, table_name: str) -> FakeTableClient:
            return FakeTableClient(table_name)

        def get_table_client(self, table_name: str) -> FakeTableClient:
            return FakeTableClient(table_name, fail_create=self.fail_table_create)

    class FakeContainerClient:
        def __init__(self, name: str) -> None:
            self.container_name = name

        def create_container(self) -> None:
            return None

    class FakeBlobServiceClient:
        def __init__(self, account_url: str, credential: Any = None) -> None:
            self.account_url = account_url
            self.credential = credential
            calls["blob_entra"].append((account_url, credential))

        @classmethod
        def from_connection_string(cls, conn: str) -> "FakeBlobServiceClient":
            obj = cls.__new__(cls)
            obj.account_url = conn
            obj.credential = None
            calls["blob_conn"].append(conn)
            return obj

        def get_container_client(self, container: str) -> FakeContainerClient:
            return FakeContainerClient(container)

    azure_pkg = types.ModuleType("azure")
    azure_core = types.ModuleType("azure.core")
    azure_core.MatchConditions = types.SimpleNamespace(IfNotModified="IfNotModified")
    azure_core_exc = types.ModuleType("azure.core.exceptions")
    azure_core_exc.ResourceExistsError = type("ResourceExistsError", (Exception,), {})
    azure_identity = types.ModuleType("azure.identity")
    azure_identity.DefaultAzureCredential = FakeCredential
    azure_data = types.ModuleType("azure.data")
    azure_tables = types.ModuleType("azure.data.tables")
    azure_tables.TableServiceClient = FakeTableServiceClient
    azure_tables.EdmType = types.SimpleNamespace(INT64="Edm.Int64")
    azure_storage = types.ModuleType("azure.storage")
    azure_blob = types.ModuleType("azure.storage.blob")
    azure_blob.BlobServiceClient = FakeBlobServiceClient

    for name, mod in {
        "azure": azure_pkg,
        "azure.core": azure_core,
        "azure.core.exceptions": azure_core_exc,
        "azure.identity": azure_identity,
        "azure.data": azure_data,
        "azure.data.tables": azure_tables,
        "azure.storage": azure_storage,
        "azure.storage.blob": azure_blob,
    }.items():
        monkeypatch.setitem(sys.modules, name, mod)

    return calls


def test_endpoint_resolution_precedence_and_derivation() -> None:
    specific, generic = "https://specific.table.core.windows.net", "https://generic.table.core.windows.net"
    assert resolve_azure_table_endpoint(
        AzureStorageOptions(table_endpoint=specific, account_url=generic, account_name="myacct")) == specific
    assert resolve_azure_table_endpoint(AzureStorageOptions(account_url=generic, account_name="myacct")) == generic
    assert (resolve_azure_table_endpoint(AzureStorageOptions(account_name="  MyStorageAcct01 "))
            == "https://mystorageacct01.table.core.windows.net")
    assert (resolve_azure_blob_endpoint(AzureStorageOptions(account_name="mystorageacct02"))
            == "https://mystorageacct02.blob.core.windows.net")


@pytest.mark.parametrize(
    "options",
    [
        AzureStorageOptions(),
        AzureStorageOptions(table_endpoint="not-a-uri"),
        AzureStorageOptions(table_endpoint="ftp://example.com"),
        AzureStorageOptions(account_url="/relative/path"),
        AzureStorageOptions(account_name="ab"),
        AzureStorageOptions(account_name="bad-name"),
        AzureStorageOptions(account_name="evil.com#"),
    ],
)
def test_endpoint_resolution_rejects_invalid_or_missing_config(options: AzureStorageOptions) -> None:
    with pytest.raises(ValueError):
        resolve_azure_table_endpoint(options, context="actors.azure_table")


def test_create_service_clients_connection_string_vs_entra_id(monkeypatch: pytest.MonkeyPatch) -> None:
    calls = _install_fake_azure(monkeypatch)

    create_table_service_client("UseDevelopmentStorage=true")
    create_blob_service_client("UseDevelopmentStorage=true")
    assert calls["table_conn"] == ["UseDevelopmentStorage=true"]
    assert calls["blob_conn"] == ["UseDevelopmentStorage=true"]

    create_table_service_client(AzureStorageOptions(
        table_endpoint="https://entratable.table.core.windows.net", managed_identity_client_id="client-id-1"))
    create_blob_service_client(AzureStorageOptions.read(SectionReader("files", {
        "blob_endpoint": "https://entrablob.blob.core.windows.net", "azure_managed_identity_client_id": "client-id-2"})))
    assert calls["table_entra"][0][0] == "https://entratable.table.core.windows.net"
    assert calls["blob_entra"][0][0] == "https://entrablob.blob.core.windows.net"
    assert calls["credential"] == [
        {"managed_identity_client_id": "client-id-1"},
        {"managed_identity_client_id": "client-id-2"},
    ]


def test_all_resolvers_support_entra_id_without_connection_string(monkeypatch: pytest.MonkeyPatch, tmp_path: Path) -> None:
    calls = _install_fake_azure(monkeypatch)
    table_cfg = {
        "table_endpoint": "https://entratable.table.core.windows.net",
        "managed_identity_client_id": "uami-123",
    }
    blob_cfg = {
        "blob_endpoint": "https://entrablob.blob.core.windows.net",
    }

    assert resolve_memory_backend("azure_blob", "Docs", "Kv", MemoryBindingEntry("azure_blob", extra=blob_cfg), tmp_path) is not None
    assert resolve_memory_backend("azure_table", "Facts", "Kv", MemoryBindingEntry("azure_table", extra=table_cfg), tmp_path) is not None
    assert resolve_actor_store("azure_table", ActorStoreBindingEntry("azure_table", extra=table_cfg), tmp_path) is not None
    assert resolve_thread_store("azure_table", ThreadStoreBindingEntry("azure_table", extra=table_cfg), tmp_path, ttl_hours=12.0) is not None
    assert resolve_reminder_store("azure_table", ActorStoreBindingEntry("azure_table", extra=table_cfg), tmp_path) is not None
    assert resolve_inbox_store("azure_table", ActorStoreBindingEntry("azure_table", extra=table_cfg), tmp_path) is not None

    assert len(calls["table_entra"]) == 5
    assert len(calls["blob_entra"]) == 1
    assert calls["table_conn"] == []
    assert calls["blob_conn"] == []


def test_reminder_and_inbox_tolerate_table_create_auth_error(monkeypatch: pytest.MonkeyPatch, tmp_path: Path) -> None:
    _install_fake_azure(monkeypatch)
    sys.modules["azure.data.tables"].TableServiceClient.fail_table_create = True
    cfg = {"connection_string": "TableEndpoint=https://acct.table.core.windows.net;SharedAccessSignature=sv=2024"}
    assert resolve_reminder_store("azure_table", ActorStoreBindingEntry("azure_table", extra=cfg), tmp_path) is not None
    assert resolve_inbox_store("azure_table", ActorStoreBindingEntry("azure_table", extra=cfg), tmp_path) is not None
