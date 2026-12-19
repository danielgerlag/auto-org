"""Pluggable portable agent sandbox contracts, canonical path-jail, archive helpers, and cross-runtime lease store."""
from __future__ import annotations

from contextlib import contextmanager
from contextvars import ContextVar
from dataclasses import dataclass, field
from datetime import datetime, timezone
import hashlib
import io
import os
from pathlib import Path, PurePosixPath
import socket
import tarfile
import threading
from typing import Any, Callable, Iterator, Protocol

from .file_store import FileStore
from .thread_store import ThreadStore


LEASE_AGENT_PREFIX = "__sandbox_lease__:"
LEASE_INDEX_AGENT = "__sandbox_lease_index__"
LEASE_INDEX_KEY = "agents"


class SandboxError(RuntimeError):
    def __init__(self, code: str, message: str) -> None:
        super().__init__(message)
        self.code = code


@dataclass
class SandboxLeaseRef:
    agent_name: str
    thread_key: str
    profile_name: str
    profile_hash: str
    backend: str
    sandbox_id: str
    host_node: str
    state: str = "running"
    schema_version: int = 1
    snapshot_id: str | None = None
    workspace_archive_file_id: str | None = None
    workspace_archive_scope: str | None = None
    migration_count: int = 0
    created_at_utc: str | None = None
    last_active_utc: str | None = None
    metadata: dict[str, str] = field(default_factory=dict)

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {
            "schemaVersion": self.schema_version,
            "agentName": self.agent_name,
            "threadKey": self.thread_key,
            "profileName": self.profile_name,
            "profileHash": self.profile_hash,
            "backend": self.backend,
            "sandboxId": self.sandbox_id,
            "hostNode": self.host_node,
            "state": self.state,
            "migrationCount": self.migration_count,
        }
        if self.snapshot_id is not None:
            out["snapshotId"] = self.snapshot_id
        if self.workspace_archive_file_id is not None:
            out["workspaceArchiveFileId"] = self.workspace_archive_file_id
        if self.workspace_archive_scope is not None:
            out["workspaceArchiveScope"] = self.workspace_archive_scope
        if self.created_at_utc is not None:
            out["createdAtUtc"] = self.created_at_utc
        if self.last_active_utc is not None:
            out["lastActiveUtc"] = self.last_active_utc
        if self.metadata:
            out["metadata"] = dict(self.metadata)
        return out

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> SandboxLeaseRef:
        return cls(
            schema_version=int(raw.get("schemaVersion", 1)),
            agent_name=str(raw.get("agentName", "")),
            thread_key=str(raw.get("threadKey", "")),
            profile_name=str(raw.get("profileName", "")),
            profile_hash=str(raw.get("profileHash", "")),
            backend=str(raw.get("backend", "")),
            sandbox_id=str(raw.get("sandboxId", "")),
            host_node=str(raw.get("hostNode", "")),
            state=str(raw.get("state", "running")),
            snapshot_id=raw.get("snapshotId"),
            workspace_archive_file_id=raw.get("workspaceArchiveFileId"),
            workspace_archive_scope=raw.get("workspaceArchiveScope"),
            migration_count=int(raw.get("migrationCount", 0)),
            created_at_utc=raw.get("createdAtUtc"),
            last_active_utc=raw.get("lastActiveUtc"),
            metadata=dict(raw.get("metadata") or {}),
        )


@dataclass
class SandboxExecResult:
    exit_code: int
    stdout: str
    stderr: str
    duration_ms: int
    timed_out: bool = False


@dataclass
class SandboxFileEntry:
    path: str
    is_directory: bool
    size_bytes: int
    modified_utc: str
    readonly: bool = False

    def to_dict(self) -> dict[str, Any]:
        return {
            "path": self.path,
            "isDirectory": self.is_directory,
            "sizeBytes": self.size_bytes,
            "modifiedUtc": self.modified_utc,
            "readOnly": self.readonly,
        }


@dataclass
class SandboxAuditEvent:
    timestamp_utc: str
    kind: str
    agent_name: str
    thread_key: str
    summary: str
    attributes: dict[str, str] = field(default_factory=dict)

    def to_dict(self) -> dict[str, Any]:
        return {
            "timestampUtc": self.timestamp_utc,
            "kind": self.kind,
            "agentName": self.agent_name,
            "threadKey": self.thread_key,
            "summary": self.summary,
            "attributes": dict(self.attributes),
        }


@dataclass
class SandboxRuntimeHooks:
    lease_token: str
    container_env: dict[str, str]
    host_env: dict[str, str]
    revoke: Callable[[], None]
    proxy_ca_pem: str | None = None


class SandboxProcess(Protocol):
    @property
    def has_exited(self) -> bool: ...
    def write_line(self, line: str, timeout_sec: float | None = None) -> None: ...
    def read_line(self, timeout_sec: float | None = None) -> str | None: ...
    def kill(self) -> None: ...
    def close(self) -> None: ...


@dataclass
class ActiveCallerSandbox:
    sandbox: Any
    owner_name: str
    lease_key: str
    profile_name: str
    profile_cfg: dict[str, Any]


_CALLER_SANDBOX_VAR: ContextVar[ActiveCallerSandbox | None] = ContextVar("autoorg_caller_sandbox", default=None)


def get_caller_sandbox() -> ActiveCallerSandbox | None:
    return _CALLER_SANDBOX_VAR.get()


@contextmanager
def push_caller_sandbox(active: ActiveCallerSandbox | None) -> Iterator[None]:
    if active is None:
        yield
        return
    token = _CALLER_SANDBOX_VAR.set(active)
    try:
        yield
    finally:
        _CALLER_SANDBOX_VAR.reset(token)


def utc_now_iso() -> str:
    return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")


def default_host_node() -> str:
    return os.environ.get("AORG_NODE_ID") or socket.gethostname() or "local"


def safe_token(value: str) -> str:
    digest = hashlib.sha256(value.encode("utf-8")).hexdigest()[:16]
    prefix = "".join(c for c in value if c.isalnum() or c in ("-", "_"))[:20].lower()
    return f"{prefix}-{digest}" if prefix else digest


def compute_sandbox_id(backend: str, agent_name: str, thread_key: str, org_scope: str | None = None) -> str:
    if org_scope and org_scope.strip():
        raw = f"autoorg.sandbox.v2|{org_scope.strip()}|{backend}|{agent_name}|{thread_key}".encode("utf-8")
    else:
        raw = f"autoorg.sandbox.v1|{backend}|{agent_name}|{thread_key}".encode("utf-8")
    return "aorg-sbx-" + hashlib.sha256(raw).hexdigest()[:24]


def archive_scope(agent_name: str, org_scope: str | None = None) -> str:
    if org_scope and org_scope.strip():
        return f"__sandbox__:{org_scope.strip()}:{agent_name}"
    return f"__sandbox__:{agent_name}"


def resolve_path(path_str: str, base_dir: Path | None) -> Path:
    p = Path(path_str)
    if p.is_absolute():
        return p.resolve()
    root = base_dir if base_dir is not None else Path.cwd()
    return (root / p).resolve()


def compute_profile_hash(profile_cfg: dict[str, Any], base_dir: Path | None) -> str:
    parts = [
        f"v1|img={profile_cfg.get('image') or ''}",
        f"|dc={profile_cfg.get('devcontainer') or ''}",
        f"|wd={profile_cfg.get('workdir') or '/workspace'}",
        f"|tc={bool(profile_cfg.get('persist_user_toolchains', True))}",
        f"|eg={str(profile_cfg.get('egress') or 'deny_all').strip().lower()}",
    ]
    setup = profile_cfg.get("setup_script")
    if setup:
        rp = resolve_path(str(setup), base_dir)
        if rp.is_file():
            parts.append("|setup=" + hashlib.sha256(rp.read_bytes()).hexdigest())
        else:
            parts.append(f"|setup={setup}")
    dc = profile_cfg.get("devcontainer")
    if dc:
        rp_dc = resolve_path(str(dc), base_dir)
        if rp_dc.is_file():
            parts.append("|dcsha=" + hashlib.sha256(rp_dc.read_bytes()).hexdigest())
    for sf in profile_cfg.get("seed_files") or []:
        if isinstance(sf, dict):
            parts.append(
                f"|seed={sf.get('src') or sf.get('file_store_scope')}->{sf.get('dest', '/workspace')}:{bool(sf.get('readonly', False))}"
            )
    return hashlib.sha256("".join(parts).encode("utf-8")).hexdigest()[:24]


def resolve_jailed_posix_path(virtual_workdir: str, relative_path: str) -> tuple[str, str]:
    """Pure POSIX path-jail for container & remote sandboxes (no host filesystem access).
    Returns `(absolute_posix_path, relative_posix_path)`.
    """
    vwd = (virtual_workdir or "/workspace").replace("\\", "/").rstrip("/")
    if not vwd.startswith("/"):
        vwd = "/" + vwd
    raw = (relative_path or ".").strip()
    if "\x00" in raw or "\r" in raw or "\n" in raw:
        raise SandboxError("PATH_JAIL_VIOLATION", "Path contains illegal control character.")
    normalized = raw.replace("\\", "/")
    if len(normalized) >= 2 and normalized[0].isalpha() and normalized[1] == ":":
        raise SandboxError("PATH_JAIL_VIOLATION", f"Absolute drive path '{relative_path}' escapes workspace.")
    if normalized.startswith("/"):
        if normalized == vwd:
            normalized = "."
        elif normalized.startswith(vwd + "/"):
            normalized = normalized[len(vwd) + 1 :]
        else:
            raise SandboxError("PATH_JAIL_VIOLATION", f"Absolute path '{relative_path}' is outside '{vwd}'.")
    parts: list[str] = []
    for seg in [s for s in normalized.split("/") if s]:
        if seg == ".":
            continue
        if seg == "..":
            raise SandboxError("PATH_JAIL_VIOLATION", f"Path traversal segment '..' denied in '{relative_path}'.")
        parts.append(seg)
    if not parts:
        return vwd, "."
    rel = "/".join(parts)
    return f"{vwd}/{rel}", rel


def resolve_jailed_path(workspace_root: Path, relative_path: str, virtual_workdir: str = "/workspace") -> Path:
    """Resolve `relative_path` strictly inside `workspace_root`; reject traversal, drive escapes, and symlinks."""
    root_full = workspace_root.resolve()
    raw = (relative_path or ".").strip()
    if "\x00" in raw:
        raise SandboxError("PATH_JAIL_VIOLATION", "Path contains null byte.")

    normalized = raw.replace("\\", "/")
    if len(normalized) >= 2 and normalized[0].isalpha() and normalized[1] == ":":
        raise SandboxError("PATH_JAIL_VIOLATION", f"Absolute drive path '{relative_path}' escapes workspace.")

    vwd = virtual_workdir.replace("\\", "/").rstrip("/")
    if normalized.startswith("/"):
        if normalized == vwd:
            normalized = "."
        elif normalized.startswith(vwd + "/"):
            normalized = normalized[len(vwd) + 1 :]
        else:
            raise SandboxError("PATH_JAIL_VIOLATION", f"Absolute path '{relative_path}' is outside '{virtual_workdir}'.")

    for seg in [s for s in normalized.split("/") if s]:
        if seg == "..":
            raise SandboxError("PATH_JAIL_VIOLATION", f"Path traversal segment '..' denied in '{relative_path}'.")

    if normalized in ("", "."):
        return root_full

    target = root_full.joinpath(*[s for s in normalized.split("/") if s and s != "."])
    # Walk component by component to catch symlinks before resolving outside root.
    cur = root_full
    for part in [s for s in normalized.split("/") if s and s != "."]:
        cur = cur / part
        if cur.is_symlink():
            try:
                resolved = cur.resolve(strict=True)
            except OSError as exc:
                raise SandboxError("PATH_JAIL_VIOLATION", f"Unresolvable symlink '{part}' denied.") from exc
            try:
                resolved.relative_to(root_full)
            except ValueError as exc:
                raise SandboxError("PATH_JAIL_VIOLATION", f"Symlink '{part}' points outside workspace root.") from exc

    resolved_target = target.resolve(strict=False)
    try:
        resolved_target.relative_to(root_full)
    except ValueError as exc:
        raise SandboxError("PATH_JAIL_VIOLATION", f"Path '{relative_path}' escapes workspace root.") from exc
    return target


def build_workspace_toolchain_env(workdir: str, is_windows: bool = False) -> dict[str, str]:
    sep = "\\" if is_windows else "/"
    clean_workdir = workdir.rstrip("/\\")
    tools_root = f"{clean_workdir}{sep}.aorg-tools"
    path_sep = ";" if is_windows else ":"
    venv_bin = "Scripts" if is_windows else "bin"
    bin_dirs = [
        f"{tools_root}{sep}bin",
        f"{tools_root}{sep}venv{sep}{venv_bin}",
        f"{tools_root}{sep}pip{sep}bin",
        f"{tools_root}{sep}npm{sep}bin",
        f"{tools_root}{sep}cargo{sep}bin",
        f"{tools_root}{sep}go{sep}bin",
    ]
    return {
        "AORG_WORKSPACE": workdir,
        "AORG_TOOLS_DIR": tools_root,
        "UV_PROJECT_ENVIRONMENT": f"{tools_root}{sep}venv",
        "UV_CACHE_DIR": f"{tools_root}{sep}uv-cache",
        "PIP_TARGET": f"{tools_root}{sep}pip",
        "PYTHONPATH": f"{tools_root}{sep}pip",
        "NPM_CONFIG_PREFIX": f"{tools_root}{sep}npm",
        "NPM_CONFIG_CACHE": f"{tools_root}{sep}npm-cache",
        "CARGO_HOME": f"{tools_root}{sep}cargo",
        "GOPATH": f"{tools_root}{sep}go",
        "XDG_CACHE_HOME": f"{tools_root}{sep}cache",
        "AORG_TOOLS_PATH_PREFIX": path_sep.join(bin_dirs),
    }


def _is_safe_internal_relative_symlink(root_full: Path, link_path: Path, link_target: str) -> bool:
    if not link_target or "\x00" in link_target:
        return False
    norm = link_target.replace("\\", "/")
    if norm.startswith("/") or (len(norm) >= 2 and norm[0].isalpha() and norm[1] == ":"):
        return False
    parent = link_path.parent.resolve(strict=False)
    candidate = (parent / Path(*[s for s in norm.split("/") if s])).resolve(strict=False)
    try:
        candidate.relative_to(root_full)
        return True
    except ValueError:
        return False


def create_tar_gz_from_dir(directory: Path) -> bytes:
    buf = io.BytesIO()
    root = directory.resolve()
    with tarfile.open(fileobj=buf, mode="w:gz") as tf:
        for p in sorted(root.rglob("*"), key=lambda x: x.as_posix()):
            rel = p.relative_to(root).as_posix()
            if rel.startswith(".aorg-meta") or rel == ".aorg-archive-gen":
                continue
            if p.is_symlink():
                target = os.readlink(p)
                if not _is_safe_internal_relative_symlink(root, p, target):
                    continue
                ti = tarfile.TarInfo(name=rel)
                ti.type = tarfile.SYMTYPE
                ti.linkname = target.replace("\\", "/")
                tf.addfile(ti)
                continue
            tf.add(p, arcname=rel, recursive=False)
    return buf.getvalue()


def extract_tar_gz_to_dir(data: bytes, directory: Path) -> None:
    directory.mkdir(parents=True, exist_ok=True)
    root = directory.resolve()
    deferred_symlinks: list[tuple[Path, str]] = []
    with tarfile.open(fileobj=io.BytesIO(data), mode="r:gz") as tf:
        for member in tf.getmembers():
            if member.islnk():
                continue
            name = member.name.lstrip("/")
            if not name or name == "." or name.startswith(".aorg-meta") or name == ".aorg-archive-gen":
                continue
            dest = resolve_jailed_path(root, name)
            if member.issym():
                target = member.linkname or ""
                if not _is_safe_internal_relative_symlink(root, dest, target):
                    raise SandboxError("PATH_JAIL_VIOLATION", f"Archive symlink '{name}' -> '{target}' escapes workspace root.")
                deferred_symlinks.append((dest, target))
                continue
            if member.isdir():
                dest.mkdir(parents=True, exist_ok=True)
            elif member.isfile():
                dest.parent.mkdir(parents=True, exist_ok=True)
                if dest.exists():
                    try:
                        os.chmod(dest, 0o644)
                    except OSError:
                        pass
                src = tf.extractfile(member)
                if src is not None:
                    dest.write_bytes(src.read())
                if os.name != "nt" and member.mode:
                    safe_mode = int(member.mode) & 0o777
                    if safe_mode:
                        try:
                            os.chmod(dest, safe_mode)
                        except OSError:
                            pass
    for dest, target in deferred_symlinks:
        dest.parent.mkdir(parents=True, exist_ok=True)
        if dest.exists() or dest.is_symlink():
            try:
                dest.unlink()
            except OSError:
                pass
        try:
            dest.symlink_to(target)
        except OSError:
            pass


class ThreadBackedSandboxLeaseStore:
    """Cross-runtime durable lease store backed by any `ThreadStore` (shares `autoorg_threads` with .NET)."""

    def __init__(self, threads: ThreadStore, org_scope: str | None = None) -> None:
        self._threads = threads
        self._known_agents: set[str] = set()
        self._lock = threading.Lock()
        scope = (org_scope or "").strip()
        self._agent_prefix = f"{LEASE_AGENT_PREFIX}{scope}:" if scope else LEASE_AGENT_PREFIX
        self._index_agent = f"{LEASE_INDEX_AGENT}:{scope}" if scope else LEASE_INDEX_AGENT
        self.backend_description = f"thread_backed ({threads.backend_description})"

    def lock_sandbox(self, lock_agent: str, thread_key: str):
        return self._threads.acquire_distributed_lock(lock_agent, thread_key)

    def load(self, agent_name: str, thread_key: str) -> SandboxLeaseRef | None:
        raw = self._threads.load(self._agent_prefix + agent_name, thread_key)
        if not raw:
            return None
        if isinstance(raw, list) and raw and isinstance(raw[0], dict):
            return SandboxLeaseRef.from_dict(raw[0])
        if isinstance(raw, dict):
            return SandboxLeaseRef.from_dict(raw)
        return None

    def save(self, lease: SandboxLeaseRef) -> None:
        self._threads.save(self._agent_prefix + lease.agent_name, lease.thread_key, [lease.to_dict()])
        with self._lock:
            is_new = lease.agent_name not in self._known_agents
            self._known_agents.add(lease.agent_name)
        if is_new:
            self._persist_index()

    def delete(self, agent_name: str, thread_key: str) -> None:
        self._threads.delete(self._agent_prefix + agent_name, thread_key)

    def list_leases(self, agent_name: str | None = None) -> list[SandboxLeaseRef]:
        if agent_name:
            agents = {agent_name}
        else:
            with self._lock:
                agents = set(self._known_agents)
            idx = self._threads.load(self._index_agent, LEASE_INDEX_KEY)
            if isinstance(idx, list):
                for item in idx:
                    if isinstance(item, dict) and item.get("agentName"):
                        agents.add(str(item["agentName"]))
                    elif isinstance(item, str):
                        agents.add(item)
        out: list[SandboxLeaseRef] = []
        for ag in sorted(agents):
            for key in self._threads.list_keys(self._agent_prefix + ag):
                lease = self.load(ag, key)
                if lease is not None:
                    out.append(lease)
        return out

    def _persist_index(self) -> None:
        try:
            with self._lock:
                agents = set(self._known_agents)
            existing = self._threads.load(self._index_agent, LEASE_INDEX_KEY)
            if isinstance(existing, list):
                for item in existing:
                    if isinstance(item, dict) and item.get("agentName"):
                        agents.add(str(item["agentName"]))
                    elif isinstance(item, str):
                        agents.add(item)
            self._threads.save(
                self._index_agent,
                LEASE_INDEX_KEY,
                [{"agentName": a} for a in sorted(agents)],
            )
        except Exception:
            pass


class AgentSandbox(Protocol):
    agent_name: str
    thread_key: str
    profile_name: str
    backend: str
    sandbox_id: str
    workdir: str
    current_lease: SandboxLeaseRef

    def exec(self, command: str, working_directory: str | None = None, timeout_sec: int = 60, extra_env: dict[str, str] | None = None) -> SandboxExecResult: ...
    def list_files(self, relative_path: str = ".") -> list[SandboxFileEntry]: ...
    def read_file_bytes(self, relative_path: str, max_bytes: int = 10 * 1024 * 1024) -> bytes: ...
    def read_file_text(self, relative_path: str, max_bytes: int = 2 * 1024 * 1024) -> str: ...
    def write_file_bytes(self, relative_path: str, data: bytes) -> None: ...
    def write_file_text(self, relative_path: str, content: str) -> None: ...
    def edit_file(self, relative_path: str, old_text: str, new_text: str) -> bool: ...
    def delete_file(self, relative_path: str) -> bool: ...
    def export_workspace_tar_gz(self) -> bytes: ...
    def import_workspace_tar_gz(self, data: bytes) -> None: ...
    def snapshot(self) -> SandboxLeaseRef: ...
    def destroy(self, purge_workspace: bool = False) -> None: ...


_SANDBOX_PLUGINS: dict[str, Callable[..., Any]] = {}


def register_sandbox_provider(backend_name: str, factory: Callable[..., Any]) -> None:
    _SANDBOX_PLUGINS[backend_name.strip().lower()] = factory


def create_sandbox_provider(
    sandboxes_cfg: dict[str, Any],
    *,
    base_dir: Path | None,
    lease_store: ThreadBackedSandboxLeaseStore,
    file_store: FileStore | None = None,
    host_node: str | None = None,
    on_audit_event: Callable[[SandboxAuditEvent], None] | None = None,
    attach_runtime_hooks: Callable[[dict[str, Any], str, str], SandboxRuntimeHooks | None] | None = None,
    org_scope: str | None = None,
    resolve_turn_lock_agent: Callable[[str], str] | None = None,
    is_turn_active: Callable[[str, str], bool] | None = None,
) -> Any:
    backend = str(sandboxes_cfg.get("backend", "local_dir")).strip().lower()
    node = host_node or default_host_node()
    if backend in _SANDBOX_PLUGINS:
        return _SANDBOX_PLUGINS[backend](
            sandboxes_cfg=sandboxes_cfg,
            base_dir=base_dir,
            lease_store=lease_store,
            file_store=file_store,
            host_node=node,
            on_audit_event=on_audit_event,
            attach_runtime_hooks=attach_runtime_hooks,
            org_scope=org_scope,
        )
    if backend == "local_dir":
        from .sandbox_local import LocalDirSandboxProvider

        return LocalDirSandboxProvider(
            sandboxes_cfg,
            base_dir=base_dir,
            lease_store=lease_store,
            file_store=file_store,
            host_node=node,
            on_audit_event=on_audit_event,
            attach_runtime_hooks=attach_runtime_hooks,
            org_scope=org_scope,
        )
    if backend in ("docker", "oci"):
        from .sandbox_docker import DockerSandboxProvider

        return DockerSandboxProvider(
            sandboxes_cfg,
            base_dir=base_dir,
            lease_store=lease_store,
            file_store=file_store,
            host_node=node,
            on_audit_event=on_audit_event,
            attach_runtime_hooks=attach_runtime_hooks,
            org_scope=org_scope,
        )
    provider_kwargs = {
        "base_dir": base_dir,
        "lease_store": lease_store,
        "file_store": file_store,
        "host_node": node,
        "on_audit_event": on_audit_event,
        "attach_runtime_hooks": attach_runtime_hooks,
        "org_scope": org_scope,
    }
    if backend == "e2b":
        from .sandbox_e2b import create_e2b_sandbox_provider

        return create_e2b_sandbox_provider(sandboxes_cfg, **provider_kwargs)
    if backend == "daytona":
        from .sandbox_daytona import create_daytona_sandbox_provider

        return create_daytona_sandbox_provider(sandboxes_cfg, **provider_kwargs)
    if backend in ("k8s_agent_sandbox", "aca_sandbox"):
        from .sandbox_cloud import create_cloud_sandbox_provider

        return create_cloud_sandbox_provider(
            backend,
            sandboxes_cfg,
            resolve_turn_lock_agent=resolve_turn_lock_agent,
            is_turn_active=is_turn_active,
            **provider_kwargs,
        )
    raise ValueError(
        f"Unknown [sandboxes].backend '{backend}'. Built-in backends: local_dir, docker, k8s_agent_sandbox, aca_sandbox, daytona, e2b."
    )
