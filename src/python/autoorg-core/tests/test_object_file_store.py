from __future__ import annotations

import json
import time

import pytest

from autoorg_core.backends.object_store import ObjectFileStore
from autoorg_core.file_store import FileStoreError


class _InMemoryObjects(ObjectFileStore):
    def __init__(self, *, max_bytes: int = 1024, ttl_hours: float | None = None, allowed: list[str] | None = None) -> None:
        super().__init__(
            "test",
            "bucket",
            prefix=None,
            max_bytes=max_bytes,
            max_model_bytes=max_bytes,
            ttl_hours=ttl_hours,
            allowed_media_types=allowed,
        )
        self.objects: dict[str, bytes] = {}

    def put_metadata(self, scope: str, file_id: str, size_bytes: int, stored_at: float = 1700000000) -> None:
        # Key order and types as written by the .NET store.
        descriptor = {"id": file_id, "sha256": "abc", "media_type": "text/plain", "size_bytes": size_bytes, "filename": ""}
        self.objects[self.object_keys(scope, file_id)[1]] = json.dumps(
            {"descriptor": descriptor, "stored_at": stored_at}
        ).encode()

    def _put_object(self, key, content, content_type):
        self.objects[key] = content

    def _download_object(self, key, target):
        for byte in self.objects[key]:
            target.write(bytes([byte]))

    def _object_exists(self, key):
        return key in self.objects

    def _delete_object(self, key):
        del self.objects[key]

    @staticmethod
    def _is_not_found(exc):
        return isinstance(exc, KeyError)


def test_limits_and_ttl() -> None:
    store = _InMemoryObjects(max_bytes=10, ttl_hours=1.0, allowed=["application/gzip"])

    with pytest.raises(FileStoreError) as too_large:
        store.put_bytes("s", b"01234567890", "application/gzip")
    assert too_large.value.kind == "too_large"
    with pytest.raises(FileStoreError) as bad_mt:
        store.put_bytes("s", b"ok", "text/plain")
    assert bad_mt.value.kind == "unsupported_media_type"

    desc = store.put_bytes("s", b"hello", "application/gzip")
    assert store.stat("s", desc.id) == desc

    store.put_metadata("s", desc.id, size_bytes=5, stored_at=time.time() - 7200)
    assert store.stat("s", desc.id) is None
    assert store.objects == {}


def test_writes_the_metadata_format_dotnet_reads() -> None:
    store = _InMemoryObjects()
    desc = store.put_bytes("s", b"hello", "text/plain", "a.txt")
    raw = json.loads(store.objects[store.object_keys("s", desc.id)[1]])
    assert raw["descriptor"] == desc.to_dict()
    assert raw["stored_at"] == pytest.approx(time.time(), abs=60)
    assert set(raw) == {"descriptor", "stored_at"}


@pytest.mark.parametrize(
    "metadata",
    [
        b"{not-json",
        b"\xff",
        b"[]",
        b'{"descriptor":{"id":"file_x","sha256":"abc","media_type":"text/plain","size_bytes":1}}',
        b'{"descriptor":{"id":"file_x","sha256":"abc","media_type":"text/plain","size_bytes":-1},"stored_at":1700000000}',
    ],
)
def test_unreadable_metadata_reads_as_missing_but_can_be_deleted(metadata: bytes) -> None:
    store = _InMemoryObjects()
    data_key, meta_key = store.object_keys("s", "file_x")
    store.objects = {data_key: b"x", meta_key: metadata}
    assert store.stat("s", "file_x") is None
    assert store.read_bytes("s", "file_x") is None
    assert store.delete("s", "file_x") is True
    assert store.objects == {}


def test_read_limit_uses_declared_and_actual_size() -> None:
    store = _InMemoryObjects(max_bytes=8)
    store.put_metadata("s", "file_big", size_bytes=9)
    # The data object is absent, so downloading it would report a missing file instead of the size error.
    with pytest.raises(FileStoreError) as declared:
        store.read_bytes("s", "file_big")
    assert declared.value.kind == "too_large"
    assert store.read_bytes("s", "file_big", max_bytes=9) is None

    store.put_metadata("s", "file_big", size_bytes=4)
    store.objects[store.object_keys("s", "file_big")[0]] = b"x" * 64
    with pytest.raises(FileStoreError) as actual:
        store.read_bytes("s", "file_big")
    assert actual.value.kind == "too_large"
