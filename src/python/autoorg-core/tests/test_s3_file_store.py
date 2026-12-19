from __future__ import annotations

import io
import time
import pytest

from autoorg_core.backends.s3 import S3FileStore
from autoorg_core.file_store import FileStoreError, create_file_store


class _FakeNotFoundError(Exception):
    def __init__(self, key: str) -> None:
        super().__init__(f"NoSuchKey: {key}")
        self.response = {"Error": {"Code": "NoSuchKey"}, "ResponseMetadata": {"HTTPStatusCode": 404}}


class _FakeS3Client:
    def __init__(self) -> None:
        self.objects: dict[tuple[str, str], tuple[bytes, str]] = {}

    def put_object(self, *, Bucket: str, Key: str, Body: bytes, ContentType: str = "application/octet-stream") -> dict:
        self.objects[(Bucket, Key)] = (bytes(Body), ContentType)
        return {}

    def get_object(self, *, Bucket: str, Key: str) -> dict:
        hit = self.objects.get((Bucket, Key))
        if hit is None:
            raise _FakeNotFoundError(Key)
        return {"Body": io.BytesIO(hit[0]), "ContentType": hit[1]}

    def head_object(self, *, Bucket: str, Key: str) -> dict:
        hit = self.objects.get((Bucket, Key))
        if hit is None:
            raise _FakeNotFoundError(Key)
        return {"ContentLength": len(hit[0])}

    def delete_object(self, *, Bucket: str, Key: str) -> dict:
        self.objects.pop((Bucket, Key), None)
        return {}


def test_s3_file_store_round_trip_and_scope_isolation() -> None:
    client = _FakeS3Client()
    store = S3FileStore("aorg-files", prefix="/sandboxes/", client=client)
    assert store.backend_description == "s3 (aorg-files/sandboxes)"

    payload = b"workspace archive bytes"
    desc = store.put_bytes("orgA:Builder", payload, "application/gzip", "ws.tar.gz")
    assert desc.id.startswith("file_")
    assert desc.size_bytes == len(payload)
    assert desc.filename == "ws.tar.gz"

    data_key, meta_key = store.object_keys("orgA:Builder", desc.id)
    assert data_key.startswith("sandboxes/")
    assert ("aorg-files", data_key) in client.objects
    assert ("aorg-files", meta_key) in client.objects

    assert store.stat("orgA:Builder", desc.id) == desc
    assert store.stat("orgB:Builder", desc.id) is None
    assert store.read_bytes("orgB:Builder", desc.id) is None

    got = store.read_bytes("orgA:Builder", desc.id)
    assert got == (desc, payload)

    assert store.delete("orgA:Builder", desc.id) is True
    assert store.delete("orgA:Builder", desc.id) is False
    assert store.stat("orgA:Builder", desc.id) is None


def test_s3_file_store_limits_and_ttl() -> None:
    client = _FakeS3Client()
    store = S3FileStore(
        "aorg-files",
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


def test_s3_file_store_requires_bucket() -> None:
    with pytest.raises(ValueError, match="bucket"):
        create_file_store({"backend": "s3"})


def test_s3_aborts_oversized_download_and_closes_body(monkeypatch) -> None:
    client = _FakeS3Client()
    store = S3FileStore("aorg-files", client=client)
    desc = store.put_bytes("s", b"x", "application/gzip")
    data_key, _ = store.object_keys("s", desc.id)
    reads = []

    class Body(io.BytesIO):
        def read(self, size=-1):
            reads.append(size)
            return super().read(size)

    get_object = client.get_object
    body = Body(b"x" * 100)
    monkeypatch.setattr(client, "get_object", lambda **kwargs:
                        {"Body": body} if kwargs["Key"] == data_key else get_object(**kwargs))
    with pytest.raises(FileStoreError) as exc:
        store.read_bytes("s", desc.id, max_bytes=8)
    assert exc.value.kind == "too_large"
    assert reads == [9]
    assert body.closed


def test_s3_file_store_reads_dotnet_metadata_and_ttl() -> None:
    client = _FakeS3Client()
    store = S3FileStore("aorg-files", ttl_hours=1.0, client=client)
    data_key, meta_key = store.object_keys("org:agent", "file_net123")
    client.objects[("aorg-files", data_key)] = (b"from dotnet", "application/gzip")
    # Expired .NET PascalCase ISO-8601 metadata should expire cleanly
    client.objects[("aorg-files", meta_key)] = (
        b'{"Descriptor":{"id":"file_net123","sha256":"abc","media_type":"application/gzip","size_bytes":11,"filename":"ws.tar.gz"},"StoredAtUtc":"2020-01-01T00:00:00+00:00"}',
        "application/json",
    )
    assert store.stat("org:agent", "file_net123") is None
    assert client.objects == {}
