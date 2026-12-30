"""Google Cloud Storage `[files]` backend for `autoorg-core` (mirrors .NET `AutoOrg.Persistence.Gcs.GcsFileStore`)."""
from __future__ import annotations

from typing import Any, BinaryIO

from ..file_store import DEFAULT_MAX_BYTES, DEFAULT_MAX_MODEL_BYTES
from .object_store import ObjectFileStore


class GcsFileStore(ObjectFileStore):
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
        super().__init__(
            "gcs",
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

    def _blob(self, key: str) -> Any:
        return self._client.bucket(self._bucket).blob(key)

    def _put_object(self, key: str, content: bytes, content_type: str) -> None:
        self._blob(key).upload_from_string(content, content_type=content_type)

    def _download_object(self, key: str, target: BinaryIO) -> None:
        self._blob(key).download_to_file(target)

    def _object_exists(self, key: str) -> bool:
        return bool(self._blob(key).exists())

    def _delete_object(self, key: str) -> None:
        self._blob(key).delete()

    @staticmethod
    def _is_not_found(exc: Exception) -> bool:
        return (
            getattr(exc, "code", None) == 404
            or type(exc).__name__ == "NotFound"
            or getattr(getattr(exc, "response", None), "status_code", None) == 404
        )
