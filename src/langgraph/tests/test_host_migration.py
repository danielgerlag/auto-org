from pathlib import Path

import pytest
from autoorg.model_drivers import ModelDrivers
from autoorg_core.bindings import FileStoreBindingEntry, load_bindings
from autoorg_core.file_store import LocalFileStore, create_file_store


def test_langgraph_migration(tmp_path, monkeypatch):
    monkeypatch.setenv("POSTGRES_CONN", "postgresql://localhost/example")
    config = load_bindings(Path(__file__).resolve().parents[3] / "examples/host-migration/langgraph.toml")
    assert config.actors.backend == "postgres"
    assert isinstance(create_file_store(config.files, tmp_path), LocalFileStore)
    drivers = ModelDrivers.from_bindings(config)
    tier = config.model_tiers["coding"]
    assert drivers[tier.provider].name == "deepagents"
    assert drivers[tier.backend_provider].name == "foundry"
    with pytest.raises(ValueError, match="LangGraph.*copilot_sdk.*register_model_driver"):
        drivers["copilot_sdk"]
    with pytest.raises(ValueError, match=r"Python host.*\[files\].*azure_blob.*s3"):
        create_file_store(FileStoreBindingEntry(backend="azure_blob"), tmp_path)


@pytest.mark.parametrize("backend", ["s3", "gcs"])
def test_cloud_file_factory_requires_bucket_before_credentials(backend):
    with pytest.raises(ValueError, match="bucket"):
        create_file_store(FileStoreBindingEntry(backend=backend))
