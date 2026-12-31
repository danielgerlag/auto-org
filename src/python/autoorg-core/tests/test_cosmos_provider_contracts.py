"""Opt-in Cosmos DB provider contracts (`scripts/verify_persistence.py --with-cosmos` runs the emulator and sets
AUTOORG_PERSISTENCE_COSMOS); kept apart from the required provider set, like .NET `CosmosProviderContractTests`."""
import os
import uuid

import pytest

from test_persistence_contracts import assert_actor_contract, assert_retry_times
from test_persistence_provider_contracts import document_inbox_contract


@pytest.fixture
def cosmos():
    value = os.environ.get("AUTOORG_PERSISTENCE_COSMOS")
    if not value:
        pytest.skip("Cosmos contracts require AUTOORG_PERSISTENCE_COSMOS pointing at a disposable emulator.")
    return value


def test_cosmos_actor_store_passes_the_actor_contract_and_keeps_retry_times(cosmos):
    from azure.cosmos import CosmosClient
    from autoorg_core.backends.cosmos import CosmosActorStateStore, CosmosOptions
    container = "actors-" + uuid.uuid4().hex
    store = CosmosActorStateStore(CosmosOptions(container, connection_string=cosmos, database="autoorg-contracts"))
    try:
        assert_actor_contract(store)
        assert_retry_times(store)
    finally:
        CosmosClient.from_connection_string(cosmos).get_database_client("autoorg-contracts").delete_container(container)


def test_cosmos_inbox_store_passes_the_inbox_contract_across_replicas(cosmos):
    from azure.cosmos import CosmosClient
    from autoorg_core.backends.cosmos import CosmosInboxDocumentStore, CosmosOptions
    container = "inbox-" + uuid.uuid4().hex
    options = CosmosOptions(container, connection_string=cosmos, database="autoorg-contracts")
    try:
        document_inbox_contract(lambda: CosmosInboxDocumentStore(options), "contracts")
    finally:
        CosmosClient.from_connection_string(cosmos).get_database_client("autoorg-contracts").delete_container(container)
