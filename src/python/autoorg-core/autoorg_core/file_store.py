"""Claim-check file storage and `.aorg` `File` descriptor helpers (mirrors .NET `OrgFile` & `IFileStore`)."""
from __future__ import annotations

from dataclasses import dataclass
import hashlib
import json
import os
from pathlib import Path
import threading
import time
from typing import Any, Callable, Iterable, Mapping
import uuid

DEFAULT_MAX_BYTES = 25 * 1024 * 1024
DEFAULT_MAX_MODEL_BYTES = 10 * 1024 * 1024

FILE_MEMBER_NAMES = frozenset({"id", "sha256", "media_type", "filename", "size_bytes"})


class FileStoreError(ValueError):
    """Typed file-store boundary error (`invalid_request` | `too_large` | `unsupported_media_type` | `not_found`)."""

    def __init__(self, kind: str, message: str) -> None:
        super().__init__(message)
        self.kind = kind


def normalize_media_type(media_type: str) -> str:
    return (media_type or "").split(";", 1)[0].strip().lower()


def sanitize_filename(filename: str | None) -> str:
    if not filename or not filename.strip():
        return ""
    leaf = filename.replace("\\", "/").rsplit("/", 1)[-1]
    clean = "".join(c for c in leaf if ord(c) >= 32 and c not in ("/", "\\", '"', ";")).strip()
    return clean[:255]


def unwrap_optional_type(type_name: str | None) -> str:
    if not type_name:
        return ""
    t = type_name.strip()
    while True:
        if t.endswith("?"):
            t = t[:-1].rstrip()
            continue
        if len(t) > 8 and t.startswith("Option<") and t.endswith(">"):
            t = t[7:-1].strip()
            continue
        return t


def is_optional_type(type_name: str | None) -> bool:
    if not type_name:
        return False
    t = type_name.strip()
    return t.endswith("?") or (len(t) > 8 and t.startswith("Option<") and t.endswith(">"))


def is_file_type(type_name: str | None) -> bool:
    return unwrap_optional_type(type_name) == "File"


def is_file_list_type(type_name: str | None) -> bool:
    t = unwrap_optional_type(type_name)
    if len(t) <= 6 or not t.startswith("List<") or not t.endswith(">"):
        return False
    return is_file_type(t[5:-1])


def contains_file_type(type_name: str | None) -> bool:
    return is_file_type(type_name) or is_file_list_type(type_name)


def has_file_fields(msg_decl: Mapping[str, Any]) -> bool:
    return any(contains_file_type(_field_type(f)) for f in (msg_decl.get("fields") or []))


def _field_type(field_decl: Mapping[str, Any]) -> str:
    if field_decl.get("typeName"):
        return str(field_decl["typeName"])
    raw = field_decl.get("type")
    if isinstance(raw, str):
        return raw
    if isinstance(raw, Mapping) and raw.get("name"):
        return str(raw["name"])
    return ""


def is_image_media_type(media_type: str) -> bool:
    return normalize_media_type(media_type) in ("image/png", "image/jpeg", "image/gif", "image/webp")


def is_text_media_type(media_type: str) -> bool:
    mt = normalize_media_type(media_type)
    return (
        mt.startswith("text/")
        or mt in (
            "application/json",
            "application/xml",
            "application/javascript",
            "application/x-yaml",
            "application/yaml",
            "application/toml",
        )
        or mt.endswith("+json")
        or mt.endswith("+xml")
    )


def compute_sha256_hex(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest().lower()


@dataclass(frozen=True)
class OrgFile:
    id: str
    sha256: str
    media_type: str
    size_bytes: int
    filename: str = ""

    def to_dict(self) -> dict[str, Any]:
        return {
            "id": self.id,
            "sha256": self.sha256,
            "media_type": self.media_type,
            "filename": self.filename,
            "size_bytes": int(self.size_bytes),
        }

    @classmethod
    def try_from_obj(cls, value: Any) -> tuple[OrgFile | None, str | None]:
        if value is None:
            return None, "File value cannot be null."
        if isinstance(value, OrgFile):
            return cls._validate(value)
        if not isinstance(value, Mapping):
            return None, f"File must be an object with id, sha256, media_type, and size_bytes (got {type(value).__name__})."
        raw_id = value.get("id")
        if not isinstance(raw_id, str) or not raw_id.strip():
            return None, "File.id must be a non-empty string."
        raw_sha = value.get("sha256")
        if not isinstance(raw_sha, str) or not raw_sha.strip():
            return None, "File.sha256 must be a non-empty string."
        raw_mt = value.get("media_type")
        if not isinstance(raw_mt, str) or not raw_mt.strip():
            return None, "File.media_type must be a non-empty MIME type string."
        raw_size = value.get("size_bytes")
        if isinstance(raw_size, bool) or not isinstance(raw_size, (int, float)):
            return None, "File.size_bytes must be a non-negative integer."
        if isinstance(raw_size, float) and (not raw_size.is_integer() or raw_size < 0):
            return None, "File.size_bytes must be a non-negative integer."
        size_bytes = int(raw_size)
        if size_bytes < 0:
            return None, f"File.size_bytes must be >= 0 (got {size_bytes})."
        raw_name = value.get("filename")
        if raw_name is not None and not isinstance(raw_name, str):
            return None, "File.filename must be a string when present."
        return cls._validate(
            cls(
                id=raw_id.strip(),
                sha256=raw_sha.strip(),
                media_type=raw_mt.strip(),
                size_bytes=size_bytes,
                filename=sanitize_filename(raw_name),
            )
        )

    @classmethod
    def _validate(cls, candidate: OrgFile) -> tuple[OrgFile | None, str | None]:
        if (
            not candidate.id
            or any(c.isspace() for c in candidate.id)
            or "/" in candidate.id
            or "\\" in candidate.id
            or ".." in candidate.id
        ):
            return None, f"File.id '{candidate.id}' is invalid."
        if not candidate.sha256 or any(c.isspace() for c in candidate.sha256):
            return None, f"File.sha256 '{candidate.sha256}' is invalid."
        slash = candidate.media_type.find("/")
        if slash <= 0 or slash == len(candidate.media_type) - 1 or any(c.isspace() for c in candidate.media_type):
            return None, f"File.media_type '{candidate.media_type}' must be a valid MIME type (e.g. 'application/pdf')."
        if candidate.size_bytes < 0:
            return None, f"File.size_bytes must be >= 0 (got {candidate.size_bytes})."
        return OrgFile(
            id=candidate.id,
            sha256=candidate.sha256,
            media_type=candidate.media_type,
            size_bytes=int(candidate.size_bytes),
            filename=sanitize_filename(candidate.filename),
        ), None


def extract_files(payload: Mapping[str, Any], fields: Iterable[Mapping[str, Any]]) -> list[tuple[str, OrgFile]]:
    out: list[tuple[str, OrgFile]] = []
    for f in fields:
        fname = str(f["name"])
        ftype = _field_type(f)
        val = payload.get(fname)
        if val is None:
            continue
        if is_file_type(ftype):
            parsed, _ = OrgFile.try_from_obj(val)
            if parsed is not None:
                out.append((fname, parsed))
        elif is_file_list_type(ftype) and isinstance(val, (list, tuple)):
            for item in val:
                parsed, _ = OrgFile.try_from_obj(item)
                if parsed is not None:
                    out.append((fname, parsed))
    return out


def _normalize_scope(scope: str) -> str:
    if not scope or not scope.strip():
        raise FileStoreError("invalid_request", "File scope cannot be empty.")
    return scope.strip()


def _validate_file_id(file_id: str) -> str:
    if (
        not file_id
        or not file_id.strip()
        or any(c.isspace() for c in file_id)
        or "/" in file_id
        or "\\" in file_id
        or ".." in file_id
    ):
        raise FileStoreError("invalid_request", f"Invalid file id '{file_id}'.")
    return file_id.strip()


def _validate_media_type(media_type: str, allowed: list[str] | None) -> str:
    mt = normalize_media_type(media_type)
    slash = mt.find("/")
    if slash <= 0 or slash == len(mt) - 1 or any(c.isspace() for c in mt):
        raise FileStoreError("unsupported_media_type", f"Invalid media_type '{media_type}'.")
    if allowed:
        prefix = mt[:slash]
        ok = False
        for raw in allowed:
            pat = normalize_media_type(raw)
            if pat in ("*", "*/*"):
                ok = True
                break
            if pat.endswith("/*") and prefix == pat[:-2]:
                ok = True
                break
            if mt == pat:
                ok = True
                break
        if not ok:
            raise FileStoreError(
                "unsupported_media_type",
                f"Media type '{mt}' is not permitted by [files].allowed_media_types.",
            )
    return mt


class FileStore:
    backend_description: str
    max_bytes: int
    max_model_bytes: int
    allowed_media_types: list[str] | None

    def put_bytes(self, scope: str, content: bytes, media_type: str, filename: str | None = None) -> OrgFile:
        raise NotImplementedError

    def stat(self, scope: str, file_id: str) -> OrgFile | None:
        raise NotImplementedError

    def read_bytes(self, scope: str, file_id: str, max_bytes: int | None = None) -> tuple[OrgFile, bytes] | None:
        raise NotImplementedError

    def delete(self, scope: str, file_id: str) -> bool:
        raise NotImplementedError


class InMemoryFileStore(FileStore):
    def __init__(
        self,
        max_bytes: int = DEFAULT_MAX_BYTES,
        max_model_bytes: int = DEFAULT_MAX_MODEL_BYTES,
        ttl_hours: float | None = None,
        allowed_media_types: list[str] | None = None,
    ) -> None:
        self.max_bytes = int(max_bytes)
        self.max_model_bytes = int(max_model_bytes)
        self._ttl_sec = float(ttl_hours) * 3600.0 if ttl_hours is not None else None
        self.allowed_media_types = list(allowed_media_types) if allowed_media_types else None
        self.backend_description = f"in_memory (ttl={ttl_hours:g}h)" if ttl_hours is not None else "in_memory"
        self._lock = threading.Lock()
        self._items: dict[tuple[str, str], tuple[OrgFile, bytes, float]] = {}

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
        with self._lock:
            self._items[(sc, desc.id)] = (desc, bytes(content), time.time())
        return desc

    def _get_valid(self, scope: str, file_id: str) -> tuple[OrgFile, bytes] | None:
        key = (_normalize_scope(scope), _validate_file_id(file_id))
        with self._lock:
            entry = self._items.get(key)
            if entry is None:
                return None
            desc, data, stored_at = entry
            if self._ttl_sec is not None and (time.time() - stored_at) > self._ttl_sec:
                self._items.pop(key, None)
                return None
            return desc, data

    def stat(self, scope: str, file_id: str) -> OrgFile | None:
        hit = self._get_valid(scope, file_id)
        return hit[0] if hit is not None else None

    def read_bytes(self, scope: str, file_id: str, max_bytes: int | None = None) -> tuple[OrgFile, bytes] | None:
        hit = self._get_valid(scope, file_id)
        if hit is None:
            return None
        desc, data = hit
        cap = self.max_bytes if max_bytes is None else int(max_bytes)
        if len(data) > cap:
            raise FileStoreError("too_large", f"File '{file_id}' ({len(data)} bytes) exceeds read limit of {cap} bytes.")
        return desc, data

    def delete(self, scope: str, file_id: str) -> bool:
        key = (_normalize_scope(scope), _validate_file_id(file_id))
        with self._lock:
            return self._items.pop(key, None) is not None


class LocalFileStore(FileStore):
    def __init__(
        self,
        root_dir: str | Path,
        max_bytes: int = DEFAULT_MAX_BYTES,
        max_model_bytes: int = DEFAULT_MAX_MODEL_BYTES,
        ttl_hours: float | None = None,
        allowed_media_types: list[str] | None = None,
    ) -> None:
        self._root = Path(root_dir).resolve()
        self._root.mkdir(parents=True, exist_ok=True)
        self.max_bytes = int(max_bytes)
        self.max_model_bytes = int(max_model_bytes)
        self._ttl_sec = float(ttl_hours) * 3600.0 if ttl_hours is not None else None
        self.allowed_media_types = list(allowed_media_types) if allowed_media_types else None
        self.backend_description = f"local ({self._root})"

    def _paths(self, scope: str, file_id: str) -> tuple[Path, Path]:
        scope_hash = hashlib.sha256(scope.encode("utf-8")).hexdigest()[:24]
        scope_dir = self._root / scope_hash
        scope_dir.mkdir(parents=True, exist_ok=True)
        return scope_dir / f"{file_id}.bin", scope_dir / f"{file_id}.json"

    def put_bytes(self, scope: str, content: bytes, media_type: str, filename: str | None = None) -> OrgFile:
        sc = _normalize_scope(scope)
        mt = _validate_media_type(media_type, self.allowed_media_types)
        if len(content) > self.max_bytes:
            raise FileStoreError("too_large", f"File exceeds max_bytes limit of {self.max_bytes} bytes.")
        file_id = f"file_{uuid.uuid4().hex}"
        data_path, meta_path = self._paths(sc, file_id)
        desc = OrgFile(
            id=file_id,
            sha256=compute_sha256_hex(content),
            media_type=mt,
            size_bytes=len(content),
            filename=sanitize_filename(filename),
        )
        tmp_data = data_path.with_suffix(f".bin.tmp.{uuid.uuid4().hex}")
        tmp_meta = meta_path.with_suffix(f".json.tmp.{uuid.uuid4().hex}")
        try:
            tmp_data.write_bytes(content)
            tmp_meta.write_text(json.dumps({"descriptor": desc.to_dict(), "stored_at": time.time()}), encoding="utf-8")
            os.replace(tmp_data, data_path)
            os.replace(tmp_meta, meta_path)
            return desc
        except Exception:
            for p in (tmp_data, tmp_meta):
                try:
                    p.unlink(missing_ok=True)
                except OSError:
                    pass
            raise

    def _read_meta(self, data_path: Path, meta_path: Path) -> OrgFile | None:
        if not data_path.is_file() or not meta_path.is_file():
            return None
        try:
            raw = json.loads(meta_path.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            return None
        stored_at = float(raw.get("stored_at") or 0.0)
        if self._ttl_sec is not None and (time.time() - stored_at) > self._ttl_sec:
            data_path.unlink(missing_ok=True)
            meta_path.unlink(missing_ok=True)
            return None
        desc, _ = OrgFile.try_from_obj(raw.get("descriptor"))
        return desc

    def stat(self, scope: str, file_id: str) -> OrgFile | None:
        data_path, meta_path = self._paths(_normalize_scope(scope), _validate_file_id(file_id))
        return self._read_meta(data_path, meta_path)

    def read_bytes(self, scope: str, file_id: str, max_bytes: int | None = None) -> tuple[OrgFile, bytes] | None:
        data_path, meta_path = self._paths(_normalize_scope(scope), _validate_file_id(file_id))
        desc = self._read_meta(data_path, meta_path)
        if desc is None:
            return None
        cap = self.max_bytes if max_bytes is None else int(max_bytes)
        if desc.size_bytes > cap:
            raise FileStoreError("too_large", f"File '{file_id}' ({desc.size_bytes} bytes) exceeds read limit of {cap} bytes.")
        return desc, data_path.read_bytes()

    def delete(self, scope: str, file_id: str) -> bool:
        data_path, meta_path = self._paths(_normalize_scope(scope), _validate_file_id(file_id))
        existed = data_path.exists() or meta_path.exists()
        data_path.unlink(missing_ok=True)
        meta_path.unlink(missing_ok=True)
        return existed


_FILE_STORE_REGISTRY: dict[str, Callable[[dict[str, Any], Path | None], FileStore]] = {}


def register_file_store(backend: str, factory: Callable[[dict[str, Any], Path | None], FileStore]) -> None:
    _FILE_STORE_REGISTRY[backend.strip().lower()] = factory


def create_file_store(files_cfg: Mapping[str, Any] | None, base_dir: Path | None = None) -> FileStore:
    cfg = dict(files_cfg or {})
    backend = str(cfg.get("backend") or "in_memory").strip().lower()
    max_bytes = int(cfg.get("max_bytes") or DEFAULT_MAX_BYTES)
    max_model_bytes = int(cfg.get("max_model_bytes") or DEFAULT_MAX_MODEL_BYTES)
    ttl_hours = float(cfg["ttl_hours"]) if cfg.get("ttl_hours") is not None else None
    allowed = [str(x) for x in cfg["allowed_media_types"]] if cfg.get("allowed_media_types") else None

    if backend in _FILE_STORE_REGISTRY:
        return _FILE_STORE_REGISTRY[backend](cfg, base_dir)
    if backend in ("in_memory", "memory"):
        return InMemoryFileStore(max_bytes=max_bytes, max_model_bytes=max_model_bytes, ttl_hours=ttl_hours, allowed_media_types=allowed)
    if backend in ("local", "file", "filesystem"):
        raw_path = str(cfg.get("path") or ".aorg-files")
        p = Path(raw_path)
        if not p.is_absolute() and base_dir is not None:
            p = (base_dir / p).resolve()
        return LocalFileStore(p, max_bytes=max_bytes, max_model_bytes=max_model_bytes, ttl_hours=ttl_hours, allowed_media_types=allowed)
    if backend == "gcs":
        from .backends.gcs import GcsFileStore
        raw_unauth = cfg.get("unauthenticated")
        unauth = (
            raw_unauth
            if isinstance(raw_unauth, bool)
            else str(raw_unauth or "").strip().lower() == "true"
        )
        return GcsFileStore(
            bucket=str(cfg.get("bucket") or ""),
            prefix=str(cfg["prefix"]) if cfg.get("prefix") is not None else None,
            project=str(cfg["project"]) if cfg.get("project") is not None else None,
            endpoint_url=str(cfg.get("endpoint") or cfg.get("endpoint_url") or "") or None,
            credentials_path=str(cfg.get("credentials_path") or cfg.get("credentials_file") or "") or None,
            unauthenticated=unauth,
            max_bytes=max_bytes,
            max_model_bytes=max_model_bytes,
            ttl_hours=ttl_hours,
            allowed_media_types=allowed,
        )
    if backend == "s3":
        from .backends.s3 import S3FileStore
        raw_fps = cfg.get("force_path_style")
        fps: bool | None = None
        if raw_fps is not None:
            fps = str(raw_fps).strip().lower() == "true" if not isinstance(raw_fps, bool) else raw_fps
        return S3FileStore(
            bucket=str(cfg.get("bucket") or ""),
            prefix=str(cfg["prefix"]) if cfg.get("prefix") is not None else None,
            region=str(cfg["region"]) if cfg.get("region") is not None else None,
            endpoint_url=str(cfg.get("endpoint") or cfg.get("endpoint_url") or "") or None,
            force_path_style=fps,
            access_key_id=str(cfg["access_key_id"]) if cfg.get("access_key_id") is not None else None,
            secret_access_key=str(cfg["secret_access_key"]) if cfg.get("secret_access_key") is not None else None,
            session_token=str(cfg["session_token"]) if cfg.get("session_token") is not None else None,
            max_bytes=max_bytes,
            max_model_bytes=max_model_bytes,
            ttl_hours=ttl_hours,
            allowed_media_types=allowed,
        )
    raise ValueError(f"Unknown [files].backend '{backend}'. Expected 'in_memory', 'local', 'gcs', 's3', or a registered plugin.")
