"""Google Cloud Storage `[files]` backend for `autoorg-core` (mirrors .NET `AutoOrg.Persistence.Gcs.GcsFileStore`)."""
from __future__ import annotations

from datetime import datetime
import hashlib
import io
import json
import time
import uuid
from typing import Any

from ..file_store import (
    DEFAULT_MAX_BYTES,
    DEFAULT_MAX_MODEL_BYTES,
    FileStore,
    FileStoreError,
    OrgFile,
    _normalize_scope,
    _validate_file_id,
    _validate_media_type,
    compute_sha256_hex,
    sanitize_filename,
)


def _is_not_found(exc: Exception) -> bool:
    code = getattr(exc, "code", None)
    if code == 404:
        return True
    if type(exc).__name__ == "NotFound":
        return True
    resp = getattr(exc, "response", None)
    if getattr(resp, "status_code", None) == 404:
        return True
    return False


class _BoundedBuffer(io.BytesIO):
    def __init__(self, max_bytes: int, file_id: str) -> None:
        super().__init__()
        self._max_bytes = max_bytes
        self._file_id = file_id

    def write(self, b: bytes | bytearray | memoryview) -> int:  # type: ignore[override]
        n = len(b)
        if self.tell() + n > self._max_bytes:
            raise FileStoreError(
                "too_large",
                f"File '{self._file_id}' exceeds read limit of {self._max_bytes} bytes.",
            )
        return super().write(b)


class GcsFileStore(FileStore):
    """Google Cloud Storage implementation of `FileStore` for `.aorg` `File` fields and workspace archives."""

    def __init__(
        self,
        bucket: str,
        *,
        prefix: str | None = None,
        project: str | None = None,
        endpoint_url: str | None = None,
        credentials_path: str | None = None,
        unauthenticated: bool = False,
        max_bytes: int = DEFAULT_MAX_BYTES,
        max_model_bytes: int = DEFAULT_MAX_MODEL_BYTES,
        ttl_hours: float | None = None,
        allowed_media_types: list[str] | None = None,
        client: Any | None = None,
    ) -> None:
        if not bucket or not bucket.strip():
            raise ValueError("Missing required 'bucket' option for files.gcs backend.")
        self._bucket = bucket.strip()
        self._prefix = (prefix or "").strip().strip("/")
        self.max_bytes = int(max_bytes)
        self.max_model_bytes = int(max_model_bytes)
        self._ttl_sec = float(ttl_hours) * 3600.0 if ttl_hours is not None else None
        self.allowed_media_types = list(allowed_media_types) if allowed_media_types else None
        self.backend_description = (
            f"gcs ({self._bucket}/{self._prefix})" if self._prefix else f"gcs ({self._bucket})"
        )
        if client is not None:
            self._client = client
        else:
            self._client = self._create_client(
                project=project,
                endpoint_url=endpoint_url,
                credentials_path=credentials_path,
                unauthenticated=unauthenticated,
            )

    @staticmethod
    def _create_client(
        *,
        project: str | None,
        endpoint_url: str | None,
        credentials_path: str | None,
        unauthenticated: bool,
    ) -> Any:
        try:
            from google.cloud import storage
        except ImportError as exc:
            raise ImportError(
                "Google Cloud Storage [files] backend requires google-cloud-storage. Install with: pip install 'autoorg-core[gcs]'"
            ) from exc

        kwargs: dict[str, Any] = {}
        if project and project.strip():
            kwargs["project"] = project.strip()
        if endpoint_url and endpoint_url.strip():
            kwargs["client_options"] = {"api_endpoint": endpoint_url.strip()}

        if unauthenticated:
            from google.auth.credentials import AnonymousCredentials
            anon_kwargs = {k: v for k, v in kwargs.items() if k != "project"}
            return storage.Client(
                project=kwargs.get("project", "<none>"),
                credentials=AnonymousCredentials(),
                **anon_kwargs,
            )
        if credentials_path and credentials_path.strip():
            return storage.Client.from_service_account_json(credentials_path.strip(), **kwargs)
        return storage.Client(**kwargs)

    def object_keys(self, scope: str, file_id: str) -> tuple[str, str]:
        scope_hash = hashlib.sha256(scope.encode("utf-8")).hexdigest()[:24]
        lead = f"{self._prefix}/{scope_hash}" if self._prefix else scope_hash
        return f"{lead}/{file_id}.bin", f"{lead}/{file_id}.json"

    def _blob(self, key: str) -> Any:
        return self._client.bucket(self._bucket).blob(key)

    def put_bytes(self, scope: str, content: bytes, media_type: str, filename: str | None = None) -> OrgFile:
        sc = _normalize_scope(scope)
        mt = _validate_media_type(media_type, self.allowed_media_types)
        if len(content) > self.max_bytes:
            raise FileStoreError("too_large", f"File exceeds max_bytes limit of {self.max_bytes} bytes.")
        file_id = f"file_{uuid.uuid4().hex}"
        data_key, meta_key = self.object_keys(sc, file_id)
        desc = OrgFile(
            id=file_id,
            sha256=compute_sha256_hex(content),
            media_type=mt,
            size_bytes=len(content),
            filename=sanitize_filename(filename),
        )
        self._blob(data_key).upload_from_string(bytes(content), content_type=mt)
        meta_payload = json.dumps({"descriptor": desc.to_dict(), "stored_at": time.time()}).encode("utf-8")
        self._blob(meta_key).upload_from_string(meta_payload, content_type="application/json")
        return desc

    def _read_meta(self, scope: str, file_id: str) -> OrgFile | None:
        data_key, meta_key = self.object_keys(scope, file_id)
        try:
            body = self._blob(meta_key).download_as_bytes()
            raw = json.loads(body.decode("utf-8"))
        except Exception as exc:
            if _is_not_found(exc) or isinstance(exc, json.JSONDecodeError):
                return None
            raise
        stored_at = float(raw.get("stored_at") or 0.0)
        if stored_at <= 0.0:
            raw_iso = raw.get("StoredAtUtc")
            if isinstance(raw_iso, str) and raw_iso:
                try:
                    stored_at = datetime.fromisoformat(raw_iso.replace("Z", "+00:00")).timestamp()
                except ValueError:
                    stored_at = 0.0
        if self._ttl_sec is not None and stored_at > 0.0 and (time.time() - stored_at) > self._ttl_sec:
            self._try_delete(data_key)
            self._try_delete(meta_key)
            return None
        desc_obj = raw.get("descriptor") or raw.get("Descriptor")
        desc, _ = OrgFile.try_from_obj(desc_obj)
        return desc

    def stat(self, scope: str, file_id: str) -> OrgFile | None:
        return self._read_meta(_normalize_scope(scope), _validate_file_id(file_id))

    def read_bytes(self, scope: str, file_id: str, max_bytes: int | None = None) -> tuple[OrgFile, bytes] | None:
        sc = _normalize_scope(scope)
        fid = _validate_file_id(file_id)
        desc = self._read_meta(sc, fid)
        if desc is None:
            return None
        cap = self.max_bytes if max_bytes is None else int(max_bytes)
        if desc.size_bytes > cap:
            raise FileStoreError("too_large", f"File '{file_id}' ({desc.size_bytes} bytes) exceeds read limit of {cap} bytes.")
        data_key, _ = self.object_keys(sc, fid)
        buf = _BoundedBuffer(cap, file_id)
        try:
            self._blob(data_key).download_to_file(buf)
        except FileStoreError:
            raise
        except Exception as exc:
            if _is_not_found(exc):
                return None
            raise
        return desc, buf.getvalue()

    def delete(self, scope: str, file_id: str) -> bool:
        data_key, meta_key = self.object_keys(_normalize_scope(scope), _validate_file_id(file_id))
        existed = self._exists(meta_key) or self._exists(data_key)
        if not existed:
            return False
        self._try_delete(data_key)
        self._try_delete(meta_key)
        return True

    def _exists(self, key: str) -> bool:
        try:
            return bool(self._blob(key).exists())
        except Exception as exc:
            if _is_not_found(exc):
                return False
            raise

    def _try_delete(self, key: str) -> None:
        try:
            self._blob(key).delete()
        except Exception as exc:
            if not _is_not_found(exc):
                raise
