"""Amazon S3 `[files]` backend for `autoorg-core` (mirrors .NET `AutoOrg.Persistence.S3.S3FileStore`)."""
from __future__ import annotations

from contextlib import closing
from typing import Any, BinaryIO

from ..file_store import DEFAULT_MAX_BYTES, DEFAULT_MAX_MODEL_BYTES
from .object_store import ObjectFileStore

_CHUNK_BYTES = 64 * 1024


class S3FileStore(ObjectFileStore):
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
        super().__init__(
            "s3",
            bucket,
            prefix=prefix,
            max_bytes=max_bytes,
            max_model_bytes=max_model_bytes,
            ttl_hours=ttl_hours,
            allowed_media_types=allowed_media_types,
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

    def _put_object(self, key: str, content: bytes, content_type: str) -> None:
        self._client.put_object(Bucket=self._bucket, Key=key, Body=content, ContentType=content_type)

    def _download_object(self, key: str, target: BinaryIO) -> None:
        resp = self._client.get_object(Bucket=self._bucket, Key=key)
        with closing(resp["Body"]) as body:
            while chunk := body.read(_CHUNK_BYTES):
                target.write(chunk)

    def _object_exists(self, key: str) -> bool:
        self._client.head_object(Bucket=self._bucket, Key=key)
        return True

    def _delete_object(self, key: str) -> None:
        self._client.delete_object(Bucket=self._bucket, Key=key)

    @staticmethod
    def _is_not_found(exc: Exception) -> bool:
        resp = getattr(exc, "response", None)
        if not isinstance(resp, dict):
            return False
        code = str((resp.get("Error") or {}).get("Code") or "")
        status = (resp.get("ResponseMetadata") or {}).get("HTTPStatusCode")
        return code in ("NoSuchKey", "NotFound", "404") or status == 404
