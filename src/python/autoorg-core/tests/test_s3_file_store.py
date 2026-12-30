from __future__ import annotations

import io
import pytest

from autoorg_core.backends.s3 import S3FileStore
from autoorg_core.bindings import FileStoreBindingEntry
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


def test_s3_file_store_requires_bucket() -> None:
    with pytest.raises(ValueError, match="bucket"):
        create_file_store(FileStoreBindingEntry("s3"))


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
    body = Body(b"x" * 200_000)
    monkeypatch.setattr(client, "get_object", lambda **kwargs:
                        {"Body": body} if kwargs["Key"] == data_key else get_object(**kwargs))
    with pytest.raises(FileStoreError) as exc:
        store.read_bytes("s", desc.id, max_bytes=8)
    assert exc.value.kind == "too_large"
    assert len(reads) == 1 and 0 < reads[0] < 200_000
    assert body.closed
