from __future__ import annotations

import time
import pytest

from autoorg_core.backends.gcs import GcsFileStore
from autoorg_core.file_store import FileStoreError, create_file_store


class _FakeNotFoundError(Exception):
    code = 404

    def __init__(self, key: str) -> None:
        super().__init__(f"No such object: {key}")


class _FakeBlob:
    def __init__(self, objects: dict[tuple[str, str], tuple[bytes, str]], bucket: str, key: str) -> None:
        self._objects = objects
        self._bucket = bucket
        self._key = key

    def upload_from_string(self, data: bytes, content_type: str = "application/octet-stream") -> None:
        self._objects[(self._bucket, self._key)] = (bytes(data), content_type)

    def download_as_bytes(self) -> bytes:
        hit = self._objects.get((self._bucket, self._key))
        if hit is None:
            raise _FakeNotFoundError(self._key)
        return hit[0]

    def download_to_file(self, file_obj) -> None:
        data = self.download_as_bytes()
        for i in range(0, len(data), 4):
            file_obj.write(data[i : i + 4])

    def exists(self) -> bool:
        return (self._bucket, self._key) in self._objects

    def delete(self) -> None:
        if (self._bucket, self._key) not in self._objects:
            raise _FakeNotFoundError(self._key)
        self._objects.pop((self._bucket, self._key), None)


class _FakeBucket:
    def __init__(self, objects: dict[tuple[str, str], tuple[bytes, str]], name: str) -> None:
        self._objects = objects
        self._name = name

    def blob(self, key: str) -> _FakeBlob:
        return _FakeBlob(self._objects, self._name, key)


class _FakeGcsClient:
    def __init__(self) -> None:
        self.objects: dict[tuple[str, str], tuple[bytes, str]] = {}

    def bucket(self, name: str) -> _FakeBucket:
        return _FakeBucket(self.objects, name)


def test_gcs_file_store_round_trip_and_scope_isolation() -> None:
    client = _FakeGcsClient()
    store = GcsFileStore("aorg-gcs-files", prefix="/sandboxes/", client=client)
    assert store.backend_description == "gcs (aorg-gcs-files/sandboxes)"

    payload = b"workspace archive bytes"
    desc = store.put_bytes("orgA:Builder", payload, "application/gzip", "ws.tar.gz")
    assert desc.id.startswith("file_")
    assert desc.size_bytes == len(payload)
    assert desc.filename == "ws.tar.gz"

    data_key, meta_key = store.object_keys("orgA:Builder", desc.id)
    assert data_key.startswith("sandboxes/")
    assert ("aorg-gcs-files", data_key) in client.objects
    assert ("aorg-gcs-files", meta_key) in client.objects

    assert store.stat("orgA:Builder", desc.id) == desc
    assert store.stat("orgB:Builder", desc.id) is None
    assert store.read_bytes("orgB:Builder", desc.id) is None

    got = store.read_bytes("orgA:Builder", desc.id)
    assert got == (desc, payload)

    assert store.delete("orgA:Builder", desc.id) is True
    assert store.delete("orgA:Builder", desc.id) is False
    assert store.stat("orgA:Builder", desc.id) is None


def test_gcs_file_store_limits_and_ttl() -> None:
    client = _FakeGcsClient()
    store = GcsFileStore(
        "aorg-gcs-files",
        max_bytes=10,
        ttl_hours=0.00001,  # ~36ms
        allowed_media_types=["application/gzip"],
        client=client,
    )

    with pytest.raises(FileStoreError) as too_large:
        store.put_bytes("s", b"01234567890", "application/gzip")
    assert too_large.value.kind == "too_large"

    with pytest.raises(FileStoreError) as bad_mt:
        store.put_bytes("s", b"ok", "text/plain")
    assert bad_mt.value.kind == "unsupported_media_type"

    desc = store.put_bytes("s", b"hello", "application/gzip")
    with pytest.raises(FileStoreError) as read_cap:
        store.read_bytes("s", desc.id, max_bytes=2)
    assert read_cap.value.kind == "too_large"

    time.sleep(0.06)
    assert store.stat("s", desc.id) is None
    assert client.objects == {}


def test_gcs_file_store_requires_bucket() -> None:
    with pytest.raises(ValueError, match="bucket"):
        create_file_store({"backend": "gcs"})


def test_gcs_file_store_reads_dotnet_metadata_and_ttl() -> None:
    client = _FakeGcsClient()
    store = GcsFileStore("aorg-gcs-files", ttl_hours=1.0, client=client)
    data_key, meta_key = store.object_keys("org:agent", "file_net123")
    client.objects[("aorg-gcs-files", data_key)] = (b"from dotnet", "application/gzip")
    # Expired .NET PascalCase ISO-8601 metadata should expire cleanly
    client.objects[("aorg-gcs-files", meta_key)] = (
        b'{"Descriptor":{"id":"file_net123","sha256":"abc","media_type":"application/gzip","size_bytes":11,"filename":"ws.tar.gz"},"StoredAtUtc":"2020-01-01T00:00:00+00:00"}',
        "application/json",
    )
    assert store.stat("org:agent", "file_net123") is None
    assert client.objects == {}


def test_gcs_file_store_aborts_oversized_download_when_metadata_underreports_size() -> None:
    client = _FakeGcsClient()
    store = GcsFileStore("aorg-gcs-files", max_bytes=8, client=client)
    data_key, meta_key = store.object_keys("org:agent", "file_big")
    client.objects[("aorg-gcs-files", data_key)] = (b"x" * 64, "application/octet-stream")
    client.objects[("aorg-gcs-files", meta_key)] = (
        b'{"descriptor":{"id":"file_big","sha256":"abc","media_type":"application/octet-stream","size_bytes":4,"filename":"big.bin"},"stored_at":1700000000}',
        "application/json",
    )
    with pytest.raises(FileStoreError) as exc:
        store.read_bytes("org:agent", "file_big")
    assert exc.value.kind == "too_large"
