"""Amazon S3 `[files]` backend for `autoorg-core` (mirrors .NET `AutoOrg.Persistence.S3.S3FileStore`)."""
from __future__ import annotations

from contextlib import closing
from datetime import datetime
import hashlib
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
    resp = getattr(exc, "response", None)
    if isinstance(resp, dict):
        err = resp.get("Error") or {}
        code = str(err.get("Code") or "")
        if code in ("NoSuchKey", "NotFound", "404"):
            return True
        meta = resp.get("ResponseMetadata") or {}
        if meta.get("HTTPStatusCode") == 404:
            return True
    return False


class S3FileStore(FileStore):
    """Amazon S3 implementation of `FileStore` for `.aorg` `File` fields and workspace archives."""

    def __init__(
        self,
        bucket: str,
        *,
        prefix: str | None = None,
        region: str | None = None,
        endpoint_url: str | None = None,
        force_path_style: bool | None = None,
        access_key_id: str | None = None,
        secret_access_key: str | None = None,
        session_token: str | None = None,
        max_bytes: int = DEFAULT_MAX_BYTES,
        max_model_bytes: int = DEFAULT_MAX_MODEL_BYTES,
        ttl_hours: float | None = None,
        allowed_media_types: list[str] | None = None,
        client: Any | None = None,
    ) -> None:
        if not bucket or not bucket.strip():
            raise ValueError("Missing required 'bucket' option for files.s3 backend.")
        self._bucket = bucket.strip()
        self._prefix = (prefix or "").strip().strip("/")
        self.max_bytes = int(max_bytes)
        self.max_model_bytes = int(max_model_bytes)
        self._ttl_sec = float(ttl_hours) * 3600.0 if ttl_hours is not None else None
        self.allowed_media_types = list(allowed_media_types) if allowed_media_types else None
        self.backend_description = (
            f"s3 ({self._bucket}/{self._prefix})" if self._prefix else f"s3 ({self._bucket})"
        )
        if client is not None:
            self._client = client
        else:
            self._client = self._create_client(
                region=region,
                endpoint_url=endpoint_url,
                force_path_style=force_path_style,
                access_key_id=access_key_id,
                secret_access_key=secret_access_key,
                session_token=session_token,
            )

    @staticmethod
    def _create_client(
        *,
        region: str | None,
        endpoint_url: str | None,
        force_path_style: bool | None,
        access_key_id: str | None,
        secret_access_key: str | None,
        session_token: str | None,
    ) -> Any:
        try:
            import boto3
            from botocore.config import Config
        except ImportError as exc:
            raise ImportError(
                "Amazon S3 [files] backend requires boto3. Install with: pip install 'autoorg-core[s3]'"
            ) from exc

        kwargs: dict[str, Any] = {}
        if region and region.strip():
            kwargs["region_name"] = region.strip()
        if endpoint_url and endpoint_url.strip():
            kwargs["endpoint_url"] = endpoint_url.strip()
        if access_key_id and secret_access_key:
            kwargs["aws_access_key_id"] = access_key_id.strip()
            kwargs["aws_secret_access_key"] = secret_access_key.strip()
            if session_token:
                kwargs["aws_session_token"] = session_token.strip()

        use_path = force_path_style if force_path_style is not None else bool(endpoint_url and endpoint_url.strip())
        if use_path:
            kwargs["config"] = Config(s3={"addressing_style": "path"})
        return boto3.client("s3", **kwargs)

    def object_keys(self, scope: str, file_id: str) -> tuple[str, str]:
        scope_hash = hashlib.sha256(scope.encode("utf-8")).hexdigest()[:24]
        lead = f"{self._prefix}/{scope_hash}" if self._prefix else scope_hash
        return f"{lead}/{file_id}.bin", f"{lead}/{file_id}.json"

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
        self._client.put_object(
            Bucket=self._bucket,
            Key=data_key,
            Body=bytes(content),
            ContentType=mt,
        )
        meta_payload = json.dumps({"descriptor": desc.to_dict(), "stored_at": time.time()}).encode("utf-8")
        self._client.put_object(
            Bucket=self._bucket,
            Key=meta_key,
            Body=meta_payload,
            ContentType="application/json",
        )
        return desc

    def _read_meta(self, scope: str, file_id: str) -> OrgFile | None:
        data_key, meta_key = self.object_keys(scope, file_id)
        try:
            resp = self._client.get_object(Bucket=self._bucket, Key=meta_key)
            with closing(resp["Body"]) as stream:
                body = stream.read()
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
        try:
            resp = self._client.get_object(Bucket=self._bucket, Key=data_key)
            with closing(resp["Body"]) as stream:
                data = bytearray()
                while chunk := stream.read(min(64 * 1024, cap - len(data) + 1)):
                    if len(data) + len(chunk) > cap:
                        raise FileStoreError("too_large", f"File '{file_id}' exceeds read limit of {cap} bytes.")
                    data.extend(chunk)
        except Exception as exc:
            if _is_not_found(exc):
                return None
            raise
        return desc, bytes(data)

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
            self._client.head_object(Bucket=self._bucket, Key=key)
            return True
        except Exception as exc:
            if _is_not_found(exc):
                return False
            raise

    def _try_delete(self, key: str) -> None:
        try:
            self._client.delete_object(Bucket=self._bucket, Key=key)
        except Exception as exc:
            if not _is_not_found(exc):
                raise
