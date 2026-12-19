"""Unit tests for Cosmos DB Entra ID / Managed Identity authentication configuration."""
from __future__ import annotations

import sys
import types
import pytest

from autoorg_core.backends import cosmos as cosmos_mod


def _install_fake_azure(monkeypatch):
    calls: dict[str, list] = {
        "from_connection_string": [],
        "cosmos_client_init": [],
        "default_credential": [],
        "create_db": [],
        "get_db": [],
    }

    class FakeContainer:
        def __init__(self, db_name: str, name: str, ttl: int | None = None):
            self.db_name = db_name
            self.name = name
            self.ttl = ttl

    class FakeDatabase:
        def __init__(self, name: str):
            self.name = name

        def create_container_if_not_exists(self, **kwargs):
            return FakeContainer(self.name, kwargs["id"], kwargs.get("default_ttl"))

        def get_container_client(self, container: str):
            return FakeContainer(self.name, container)

    class FakeCosmosClient:
        def __init__(self, url: str, credential=None, connection_verify: bool = True):
            self.url = url
            self.credential = credential
            self.connection_verify = connection_verify
            calls["cosmos_client_init"].append((url, credential, connection_verify))

        @classmethod
        def from_connection_string(cls, conn: str, connection_verify: bool = True):
            calls["from_connection_string"].append((conn, connection_verify))
            return cls(url=conn, credential="key", connection_verify=connection_verify)

        def create_database_if_not_exists(self, id: str):
            calls["create_db"].append(id)
            return FakeDatabase(id)

        def get_database_client(self, database: str):
            calls["get_db"].append(database)
            return FakeDatabase(database)

    class FakePartitionKey:
        def __init__(self, path: str):
            self.path = path

    class FakeDefaultAzureCredential:
        def __init__(self, managed_identity_client_id: str | None = None):
            self.managed_identity_client_id = managed_identity_client_id
            calls["default_credential"].append(managed_identity_client_id)

    azure_pkg = types.ModuleType("azure")
    azure_cosmos = types.ModuleType("azure.cosmos")
    azure_cosmos.CosmosClient = FakeCosmosClient
    azure_cosmos.PartitionKey = FakePartitionKey
    azure_identity = types.ModuleType("azure.identity")
    azure_identity.DefaultAzureCredential = FakeDefaultAzureCredential

    monkeypatch.setitem(sys.modules, "azure", azure_pkg)
    monkeypatch.setitem(sys.modules, "azure.cosmos", azure_cosmos)
    monkeypatch.setitem(sys.modules, "azure.identity", azure_identity)
    cosmos_mod._COSMOS_CLIENT_CACHE.clear()
    return calls


def test_cosmos_endpoint_uses_default_azure_credential_and_skips_ddl(monkeypatch):
    calls = _install_fake_azure(monkeypatch)
    ep = "https://autoorg-py.documents.azure.com:443/"

    c1 = cosmos_mod._cosmos_container({"endpoint": ep, "database": "mydb"}, "autoorg-actors")
    assert c1.db_name == "mydb"
    assert c1.name == "autoorg-actors"
    assert calls["default_credential"] == [None]
    assert len(calls["cosmos_client_init"]) == 1
    assert calls["cosmos_client_init"][0][0] == ep
    assert calls["create_db"] == []
    assert calls["get_db"] == ["mydb"]

    # Equivalent normalized URI (no explicit :443, trailing slash, or different host case) reuses cached client.
    c2 = cosmos_mod._cosmos_container(
        {"endpoint": "https://AUTOORG-PY.documents.azure.com"}, "autoorg-threads", enable_ttl=True
    )
    assert c2.name == "autoorg-threads"
    assert len(calls["cosmos_client_init"]) == 1


def test_cosmos_endpoint_passes_managed_identity_client_id_and_isolates_cache(monkeypatch):
    calls = _install_fake_azure(monkeypatch)
    ep = "https://autoorg-py-mi.documents.azure.com:443/"

    cosmos_mod._cosmos_container(
        {"endpoint": ep, "managed_identity_client_id": "11111111-1111-1111-1111-111111111111"},
        "autoorg-actors",
    )
    cosmos_mod._cosmos_container(
        {"endpoint": ep, "managed_identity_client_id": "22222222-2222-2222-2222-222222222222"},
        "autoorg-actors",
    )
    assert calls["default_credential"] == [
        "11111111-1111-1111-1111-111111111111",
        "22222222-2222-2222-2222-222222222222",
    ]
    assert len(calls["cosmos_client_init"]) == 2


def test_cosmos_connection_string_preserves_existing_path(monkeypatch):
    calls = _install_fake_azure(monkeypatch)
    conn = "AccountEndpoint=https://example.documents.azure.com:443/;AccountKey=abc==;"

    c = cosmos_mod._cosmos_container({"connection_string": conn}, "autoorg-threads", enable_ttl=True)
    assert c.name == "autoorg-threads"
    assert c.ttl == -1
    assert calls["from_connection_string"] == [(conn, True)]
    assert calls["create_db"] == ["autoorg"]
    assert calls["default_credential"] == []


def test_cosmos_missing_connection_string_and_endpoint_raises(monkeypatch):
    _install_fake_azure(monkeypatch)
    with pytest.raises(ValueError, match="connection_string.*endpoint"):
        cosmos_mod._cosmos_container({}, "autoorg-actors")


def test_cosmos_both_connection_string_and_endpoint_raises(monkeypatch):
    _install_fake_azure(monkeypatch)
    with pytest.raises(ValueError, match="not both"):
        cosmos_mod._cosmos_container(
            {
                "connection_string": "AccountEndpoint=https://example.documents.azure.com:443/;AccountKey=abc==;",
                "endpoint": "https://example.documents.azure.com:443/",
            },
            "autoorg-actors",
        )


def test_cosmos_invalid_endpoint_raises(monkeypatch):
    _install_fake_azure(monkeypatch)
    with pytest.raises(ValueError, match="Invalid Cosmos DB 'endpoint' URI"):
        cosmos_mod._cosmos_container({"endpoint": "not-a-valid-uri"}, "autoorg-actors")
