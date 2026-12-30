"""Shared `[files]` store over object storage buckets (mirrors .NET `AutoOrg.Runtime.ObjectFileStore`)."""
from __future__ import annotations

import hashlib
import io
import json
import math
import time
import uuid
from typing import Any, BinaryIO

from ..file_store import (
    FileStore,
    FileStoreError,
    OrgFile,
    _normalize_scope,
    _validate_file_id,
    _validate_media_type,
    compute_sha256_hex,
    sanitize_filename,
)


class _BoundedBuffer(io.BytesIO):
    """Stops a download that is larger than its metadata claims."""

    def __init__(self, max_bytes: int, file_id: str) -> None:
        super().__init__()
        self._max_bytes = max_bytes
        self._file_id = file_id

    def write(self, b: bytes | bytearray | memoryview) -> int:  # type: ignore[override]
        if self.tell() + len(b) > self._max_bytes:
            raise FileStoreError(
                "too_large",
                f"File '{self._file_id}' exceeds read limit of {self._max_bytes} bytes.",
            )
        return super().write(b)


class ObjectFileStore(FileStore):
    """Owns object naming, metadata, limits, hashing and TTL expiry; a provider supplies only the calls to its SDK.

    Stores file bytes as `<prefix>/<scope_hash>/<file_id>.bin` and metadata as `.json` beside it, in the same format as
    the .NET store.
    """

    def __init__(
        self,
        backend: str,
        bucket: str,
        *,
        prefix: str | None,
        max_bytes: int,
        max_model_bytes: int,
        ttl_hours: float | None,
        allowed_media_types: list[str] | None,
    ) -> None:
        if not bucket or not bucket.strip():
            raise ValueError(f"Missing required 'bucket' option for files.{backend} backend.")
        self._bucket = bucket.strip()
        self._prefix = (prefix or "").strip().strip("/")
        self.max_bytes = int(max_bytes)
        self.max_model_bytes = int(max_model_bytes)
        self._ttl_sec = float(ttl_hours) * 3600.0 if ttl_hours is not None else None
        self.allowed_media_types = list(allowed_media_types) if allowed_media_types else None
        self.backend_description = (
            f"{backend} ({self._bucket}/{self._prefix})" if self._prefix else f"{backend} ({self._bucket})"
        )

    def _put_object(self, key: str, content: bytes, content_type: str) -> None:
        raise NotImplementedError

    def _download_object(self, key: str, target: BinaryIO) -> None:
        """Write the object to `target` in chunks. `target.write` raises to stop a download that is too large."""
        raise NotImplementedError

    def _object_exists(self, key: str) -> bool:
        raise NotImplementedError

    def _delete_object(self, key: str) -> None:
        raise NotImplementedError

    @staticmethod
    def _is_not_found(exc: Exception) -> bool:
        """Whether an exception from one of the calls above means the object does not exist."""
        raise NotImplementedError

    def object_keys(self, scope: str, file_id: str) -> tuple[str, str]:
        scope_hash = hashlib.sha256(scope.encode("utf-8")).hexdigest()[:24]
        lead = f"{self._prefix}/{scope_hash}" if self._prefix else scope_hash
        return f"{lead}/{file_id}.bin", f"{lead}/{file_id}.json"

    def put_bytes(self, scope: str, content: bytes, media_type: str, filename: str | None = None) -> OrgFile:
        sc = _normalize_scope(scope)
        mt = _validate_media_type(media_type, self.allowed_media_types)
        if len(content) > self.max_bytes:
            raise FileStoreError("too_large", f"File exceeds max_bytes limit of {self.max_bytes} bytes.")
        desc = OrgFile(
            id=f"file_{uuid.uuid4().hex}",
            sha256=compute_sha256_hex(content),
            media_type=mt,
            size_bytes=len(content),
            filename=sanitize_filename(filename),
        )
        data_key, meta_key = self.object_keys(sc, desc.id)
        self._put_object(data_key, bytes(content), mt)
        metadata = json.dumps({"descriptor": desc.to_dict(), "stored_at": time.time()}).encode("utf-8")
        self._put_object(meta_key, metadata, "application/json")
        return desc

    def stat(self, scope: str, file_id: str) -> OrgFile | None:
        return self._read_descriptor(_normalize_scope(scope), _validate_file_id(file_id))

    def read_bytes(self, scope: str, file_id: str, max_bytes: int | None = None) -> tuple[OrgFile, bytes] | None:
        sc = _normalize_scope(scope)
        fid = _validate_file_id(file_id)
        desc = self._read_descriptor(sc, fid)
        if desc is None:
            return None
        cap = self.max_bytes if max_bytes is None else int(max_bytes)
        if desc.size_bytes > cap:
            raise FileStoreError("too_large", f"File '{fid}' ({desc.size_bytes} bytes) exceeds read limit of {cap} bytes.")
        buf = _BoundedBuffer(cap, fid)
        if not self._try_download(self.object_keys(sc, fid)[0], buf):
            return None
        return desc, buf.getvalue()

    def delete(self, scope: str, file_id: str) -> bool:
        data_key, meta_key = self.object_keys(_normalize_scope(scope), _validate_file_id(file_id))
        if not self._exists(meta_key) and not self._exists(data_key):
            return False
        self._delete_pair(data_key, meta_key)
        return True

    def _read_descriptor(self, scope: str, file_id: str) -> OrgFile | None:
        data_key, meta_key = self.object_keys(scope, file_id)
        buf = io.BytesIO()
        if not self._try_download(meta_key, buf):
            return None
        try:
            raw: Any = json.loads(buf.getvalue().decode("utf-8"))
        except ValueError:
            return None
        stored_at = raw.get("stored_at") if isinstance(raw, dict) else None
        if isinstance(stored_at, bool) or not isinstance(stored_at, (int, float)) or not math.isfinite(stored_at):
            return None
        desc, _ = OrgFile.try_from_obj(raw.get("descriptor"))
        if desc is None:
            return None
        if self._ttl_sec is not None and time.time() - stored_at > self._ttl_sec:
            self._delete_pair(data_key, meta_key)
            return None
        return desc

    def _try_download(self, key: str, target: BinaryIO) -> bool:
        try:
            self._download_object(key, target)
            return True
        except Exception as exc:
            if self._is_not_found(exc):
                return False
            raise

    def _exists(self, key: str) -> bool:
        try:
            return self._object_exists(key)
        except Exception as exc:
            if self._is_not_found(exc):
                return False
            raise

    def _delete_pair(self, data_key: str, meta_key: str) -> None:
        """Delete the data first, so an interrupted delete leaves metadata that a later delete or expiry can find."""
        for key in (data_key, meta_key):
            try:
                self._delete_object(key)
            except Exception as exc:
                if not self._is_not_found(exc):
                    raise
