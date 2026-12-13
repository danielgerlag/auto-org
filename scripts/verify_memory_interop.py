#!/usr/bin/env python3
"""Verify .NET/Python local memory and live Blob interoperability in fresh processes."""
from __future__ import annotations

import argparse
import os
from pathlib import Path
import subprocess
import sys
import tempfile
from unittest.mock import patch
import uuid

ROOT = Path(__file__).resolve().parents[1]
KEY = "key:/\u00e9"
DOTNET_CONTENT = 'from-dotnet\n{"literal":true} \u6771\u4eac'
PYTHON_CONTENT = 'from-python\n{"literal":true} \u6771\u4eac'


def verify_python_phase(directory: Path, phase: str, connection: str, container: str) -> None:
    from autoorg_core.memory_backends import (
        ContentAddressedArtifactBackend, FoundrySemanticMemoryBackend, JsonFileKvMemoryBackend,
    )
    from autoorg_core.backends.azure_storage import AzureBlobMemoryBackend

    stores = {
        "kv": JsonFileKvMemoryBackend("Store", directory / "kv.json"),
        "artifact": ContentAddressedArtifactBackend("Store", directory / "artifacts"),
        "semantic": FoundrySemanticMemoryBackend("Store", directory / "semantic.json", lambda _: [1, 0]),
        "blob": AzureBlobMemoryBackend("Store", "Kv", connection, container),
    }
    for name, store in stores.items():
        if phase == "step":
            assert len(store.read_all()) == (2 if name == "blob" else 1), name
            assert any(item.endswith(DOTNET_CONTENT) for item in store.read_all()), name
            expected = ["discard-dotnet", "promote-dotnet"] + (["retry-dotnet"] if name == "blob" else [])
            assert sorted(entry for _, entry in store.peek_staged()) == expected, name
            if store.kind == "Kv":
                assert store.query(KEY, 1)[0].endswith(DOTNET_CONTENT), name
            assert store.curate_matching_staged("promote-dotnet", "curator") == 1, name
            discard = next(i for i, (_, entry) in enumerate(store.peek_staged()) if entry == "discard-dotnet")
            assert store.curate_staged_at_index(discard, False) == 0, name
            if name == "blob":
                assert store.curate_matching_staged("retry-dotnet", "curator") == 1
            assert len(store.read_all()) == (3 if name == "blob" else 2), name
            assert store.peek_staged() == [], name
            store.write_or_append("python-key", PYTHON_CONTENT, "python")
            store.propose("promote-python", "python")
            store.propose("discard-python", "python")
            if name == "blob":
                store.propose("retry-python", "python")
                with patch.object(store._container, "delete_blob", side_effect=OSError("delete fault")):
                    try:
                        store.curate_matching_staged("retry-python", "curator")
                    except OSError as error:
                        assert str(error) == "delete fault"
                    else:
                        raise AssertionError("Blob curation unexpectedly deleted a proposal")
                assert len(store.read_all()) == 5
                assert len(store.peek_staged()) == 3
        else:
            assert store.peek_staged() == [], name
            canonical = store.read_all()
            assert len(canonical) == (6 if name == "blob" else 4 if name == "kv" else 5), name
            for content in (PYTHON_CONTENT, "promote-dotnet", "promote-python"):
                assert sum(item.endswith(content) for item in canonical) == 1, (name, content)
            assert not any("discard-" in item for item in canonical), name
            if store.kind == "Kv":
                assert store.query(KEY, 1)[0].endswith("replacement-dotnet"), name
            else:
                assert any(item.endswith("finished-dotnet") for item in canonical), name
            if name == "blob":
                for content in ("retry-dotnet", "retry-python"):
                    assert sum(item.endswith(content) for item in canonical) == 1, content
    print(f"Python memory interoperability {phase}: {len(stores)} backends passed.", flush=True)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--phase", choices=("step", "check"))
    parser.add_argument("--directory", type=Path)
    options = parser.parse_args()
    if not __debug__:
        parser.error("Run without -O or PYTHONOPTIMIZE so interoperability assertions execute")
    connection = os.environ.get("AUTOORG_PERSISTENCE_AZURE")
    if not connection:
        parser.error("AUTOORG_PERSISTENCE_AZURE is required; run scripts/verify_persistence.py")
    if options.phase:
        if options.directory is None:
            parser.error("--directory is required with --phase")
        verify_python_phase(options.directory, options.phase, connection, os.environ["AUTOORG_INTEROP_CONTAINER"])
        return
    from azure.storage.blob import BlobServiceClient
    container_name = "interop-" + uuid.uuid4().hex
    container = BlobServiceClient.from_connection_string(connection).get_container_client(container_name)
    container.create_container()
    try:
        env = {**os.environ, "AUTOORG_INTEROP_CONTAINER": container_name}
        env["PYTHONPATH"] = os.pathsep.join(filter(None, [str(ROOT / "src/python/autoorg-core"), env.get("PYTHONPATH")]))
        with tempfile.TemporaryDirectory(prefix="autoorg-memory-interop-") as directory:
            for phase in ("seed", "step", "finish", "check"):
                command = (["dotnet", "run", "--file", "scripts/verify_memory_interop.cs", "--", phase, directory]
                           if phase in ("seed", "finish")
                           else [sys.executable, __file__, "--phase", phase, "--directory", directory])
                subprocess.run(command, cwd=ROOT, env=env, check=True, timeout=600)
    finally:
        container.delete_container()


if __name__ == "__main__":
    main()
