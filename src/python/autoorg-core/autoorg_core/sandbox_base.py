"""Behavior shared by the built-in sandbox providers.

`SandboxProviderBase` owns locking, leases, audit events, workspace archives and idle reaping.
`SandboxBase` owns a handle's lease identity and runtime hooks, and `ShellSandbox` adds file operations that run as
path-jailed POSIX shell commands inside the sandbox. Backend calls, network policy, recovery and seeding strategy
stay in each provider.
"""
from __future__ import annotations

import base64
from collections import deque
from contextlib import AbstractContextManager, contextmanager, nullcontext
from datetime import datetime, timezone
import gzip
import io
import json
import os
from pathlib import Path
import re
import shlex
import shutil
import stat
import tempfile
import threading
import time
from typing import Any, Callable, Iterable, Iterator
import zlib

from .bindings import SandboxBindingEntry, SandboxProfileEntry, SandboxSeedFileEntry, SectionReader, resolve_path
from .file_store import FileStore
from .sandbox import (
    SandboxAuditEvent,
    SandboxError,
    SandboxExecResult,
    SandboxFileEntry,
    SandboxLeaseRef,
    SandboxRuntimeHooks,
    ThreadBackedSandboxLeaseStore,
    archive_scope,
    extract_tar_gz_to_dir,
    resolve_jailed_path,
    resolve_jailed_posix_path,
    safe_token,
    utc_now_iso,
)
from .sandbox_proxy import SandboxProxyOptions, build_provision_proxy_ca_cmd


_MAX_AUDIT_EVENTS = 1000
_LIVE_STATES = frozenset({"running", "snapshotted"})

# Exit codes used by the path-jailed file commands below.
_EXIT_NOT_FOUND = 44
_EXIT_PATH_JAIL = 45
_EXIT_READ_ONLY = 46
_EXIT_TOO_LARGE = 47


# ---- Shell commands ------------------------------------------------------------------------------------------------


def jailed_list_cmd(workdir: str, target: str) -> str:
    return (
        f"w=$(cd {shlex.quote(workdir)} && pwd -P); d={shlex.quote(target)}; "
        '[ -d "$d" ] || exit 44; rp=$(cd "$d" 2>/dev/null && pwd -P) || exit 45; '
        'case "$rp" in "$w"|"$w"/*) ;; *) exit 45 ;; esac; '
        'for p in "$d"/* "$d"/.[!.]* "$d"/..?*; do '
        '[ -e "$p" ] || continue; rel="${p#"$w"/}"; [ "$rel" = ".aorg-archive-gen" ] && continue; '
        'if [ -d "$p" ]; then t=d; sz=0; else t=f; sz=$(wc -c < "$p" 2>/dev/null || echo 0); fi; '
        'printf "%s\\t%s\\t%s\\n" "$t" "$sz" "$rel"; done'
    )


def parse_list_output(stdout: str, readonly_set: set[str]) -> list[SandboxFileEntry]:
    now = utc_now_iso()
    out: list[SandboxFileEntry] = []
    for line in stdout.splitlines():
        parts = line.split("\t")
        if len(parts) < 3:
            continue
        is_dir = parts[0] == "d"
        try:
            size = int(parts[1].strip())
        except ValueError:
            size = 0
        rel = parts[2].strip()
        if not rel or rel == ".aorg-archive-gen":
            continue
        out.append(SandboxFileEntry(rel, is_dir, 0 if is_dir else size, now, rel in readonly_set))
    return sorted(out, key=lambda e: e.path)


def jailed_read_cmd(workdir: str, target: str, max_bytes: int) -> str:
    return (
        f"w=$(cd {shlex.quote(workdir)} && pwd -P); f={shlex.quote(target)}; "
        '[ ! -L "$f" ] || exit 45; [ -f "$f" ] || exit 44; '
        'rp=$(readlink -f "$f" 2>/dev/null) || exit 45; '
        'case "$rp" in "$w"/*) ;; *) exit 45 ;; esac; '
        f'sz=$(wc -c < "$f"); [ "$sz" -le {int(max_bytes)} ] || exit 47; '
        'base64 "$f" | tr -d "\\n"'
    )


def decode_cmd(data: bytes) -> str:
    """Command that writes `data` to stdout."""
    return f'printf "%s" {shlex.quote(base64.b64encode(data).decode("ascii"))} | base64 -d'


def jailed_write_cmd(workdir: str, target: str, content_cmd: str) -> str:
    """Command that writes the stdout of `content_cmd` to `target`."""
    return (
        f"w=$(cd {shlex.quote(workdir)} && pwd -P); f={shlex.quote(target)}; "
        '[ ! -L "$f" ] || exit 45; anc=$(dirname "$f"); '
        'while [ ! -e "$anc" ] && [ "$anc" != "/" ]; do anc=$(dirname "$anc"); done; '
        '[ ! -L "$anc" ] || exit 45; rp=$(cd "$anc" 2>/dev/null && pwd -P) || exit 45; '
        'case "$rp" in "$w"|"$w"/*) ;; *) exit 45 ;; esac; '
        'if [ -e "$f" ] && [ ! -w "$f" ]; then exit 46; fi; '
        f'mkdir -p "$(dirname "$f")" && {content_cmd} > "$f"'
    )


def jailed_delete_cmd(workdir: str, target: str) -> str:
    return (
        f"w=$(cd {shlex.quote(workdir)} && pwd -P); f={shlex.quote(target)}; "
        '[ -e "$f" ] || [ -L "$f" ] || exit 44; anc=$(dirname "$f"); '
        'rp=$(cd "$anc" 2>/dev/null && pwd -P) || exit 45; '
        'case "$rp" in "$w"|"$w"/*) ;; *) exit 45 ;; esac; rm -rf "$f"'
    )


def export_tar_gz_cmd(workdir: str) -> str:
    """Archive through a temporary file so a failing `tar` fails the command.

    Piping `tar` into `base64` would report the last command's status and return a truncated archive.
    """
    return (
        '_tmp=$(mktemp /tmp/.aorg-export-XXXXXX.tar.gz 2>/dev/null || printf \'/tmp/.aorg-export-%s.tar.gz\' "$$") && '
        'trap \'rm -f "$_tmp"\' EXIT && '
        f'tar -czf "$_tmp" -C {shlex.quote(workdir)} . && '
        'base64 "$_tmp" | tr -d "\\n"'
    )


_TAR_BLOCK = 512
_MAX_PAX_HEADER_BYTES = 1024 * 1024


def _tar_octal(field: bytes) -> int:
    """Return -1 for anything but a plain octal field."""
    match = re.match(rb" *([0-7]+)(?:[ \0]|$)", field)
    return int(match.group(1), 8) if match else -1


def _tar_pax_path(records: bytes) -> bytes | None:
    """Read `path` from `"length key=value\\n"` records; raise ValueError when malformed or resizing the entry."""
    path = None
    while records:
        match = re.match(rb"([0-9]{1,9}) ", records)
        length = int(match.group(1)) if match else 0
        if not match or length <= match.end() or length > len(records) or records[length - 1] != 0x0A:
            raise ValueError("malformed pax record")
        key, sep, value = records[match.end():length - 1].partition(b"=")
        records = records[length:]
        if not key or not sep or key == b"size" or key.startswith(b"GNU.sparse."):
            raise ValueError("unsupported pax record")
        if key == b"path":
            path = value
    return path


def strip_archive_root_entry(data: bytes) -> bytes:
    """Drop the leading `./` entry that `tar -c .` writes for the workspace root.

    Extracting that entry makes `tar` reset the root's mtime and mode, which fails when the root belongs to another
    user, as a Kubernetes emptyDir with an `fsGroup` does. Every other entry is copied unchanged. Archives without
    that entry, and archives that cannot be read, are returned as they are so `tar` reports any damage.
    """
    if len(data) < 18 or data[:2] != b"\x1f\x8b":
        return data
    try:
        with gzip.GzipFile(fileobj=io.BytesIO(data), mode="rb") as source:
            global_headers = b""
            saw_entry_header = False
            pax_path = None
            while True:
                header = source.read(_TAR_BLOCK)
                if len(header) < _TAR_BLOCK:
                    return data
                if _tar_octal(header[148:156]) != sum(header[:148]) + 8 * 32 + sum(header[156:]):
                    return data
                size = _tar_octal(header[124:136])
                kind = header[156:157]
                if kind in (b"g", b"x"):
                    if size < 0 or size > _MAX_PAX_HEADER_BYTES or (kind == b"g" and saw_entry_header):
                        return data
                    padded = -(-size // _TAR_BLOCK) * _TAR_BLOCK
                    body = source.read(padded)
                    if len(body) < padded:
                        return data
                    path = _tar_pax_path(body[:size])
                    if kind == b"g":
                        if path is not None:
                            return data
                        global_headers += header + body
                    else:
                        saw_entry_header = True
                        if path is not None:
                            pax_path = path
                    continue

                if kind != b"5" or size != 0:
                    return data
                name = pax_path
                if name is None:
                    name = header[:100].split(b"\0", 1)[0]
                    # Only POSIX ustar keeps a path prefix here; GNU tar uses the same bytes for timestamps.
                    prefix = header[345:500].split(b"\0", 1)[0] if header[257:263] == b"ustar\0" else b""
                    if prefix:
                        name = prefix + b"/" + name
                parts = [p for p in name.split(b"/") if p]
                if not parts or any(p != b"." for p in parts):
                    return data
                break

            out = io.BytesIO()
            with gzip.GzipFile(fileobj=out, mode="wb", compresslevel=6, mtime=0) as target:
                target.write(global_headers)
                shutil.copyfileobj(source, target, 1024 * 1024)
            return out.getvalue()
    except (OSError, EOFError, ValueError, zlib.error):
        return data


def error_detail(res: SandboxExecResult) -> str:
    return res.stderr if res.stderr.strip() else res.stdout


def parse_export_result(res: SandboxExecResult) -> bytes:
    if res.timed_out or res.exit_code != 0:
        raise SandboxError("PROVIDER_ERROR", f"{'Export timed out' if res.timed_out else 'Export failed'}: {error_detail(res)}")
    return base64.b64decode(res.stdout.strip())


def env_exports(env: dict[str, str]) -> str:
    """Build `export NAME='value'; ` statements, skipping names a POSIX shell cannot export."""
    return "".join(
        f"export {name}={shlex.quote(str(value))}; "
        for name, value in env.items()
        if re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", name)
    )


def credential_env_names(profile: SandboxProfileEntry) -> set[str]:
    return {rule.secret_env for rule in profile.credentials if rule.secret_env}


# ---- Read-only paths and seed files --------------------------------------------------------------------------------


def check_not_readonly(workdir: str, relative_path: str, readonly_set: set[str], check_descendants: bool = False) -> None:
    _, rel = resolve_jailed_posix_path(workdir, relative_path)
    if rel in readonly_set:
        raise SandboxError("READ_ONLY_VIOLATION", f"Path '{relative_path}' is read-only.")
    if check_descendants:
        prefix = "" if rel == "." else rel + "/"
        if any(ro.startswith(prefix) for ro in readonly_set):
            raise SandboxError("READ_ONLY_VIOLATION", f"Directory '{relative_path}' contains read-only files.")


def load_readonly_paths(lease: SandboxLeaseRef | None) -> set[str]:
    """Read the read-only paths recorded on a lease.

    Unreadable metadata is an error: treating it as empty would silently drop write protection.
    """
    raw = lease.metadata.get("readonlyPaths") if lease is not None else None
    if lease is None or not raw:
        return set()
    try:
        items = json.loads(raw)
    except (TypeError, ValueError):
        items = None
    if not isinstance(items, list) or not all(isinstance(item, str) for item in items):
        raise SandboxError(
            "PROVIDER_ERROR",
            f"Lease for sandbox '{lease.sandbox_id}' contains invalid readonlyPaths metadata. "
            "Destroy the sandbox lease and acquire it again.",
        )
    return set(items)


def store_readonly_paths(metadata: dict[str, str], readonly_set: set[str]) -> None:
    if readonly_set:
        metadata["readonlyPaths"] = json.dumps(sorted(readonly_set))


def seed_source_not_found(seed: SandboxSeedFileEntry) -> SandboxError:
    return SandboxError("NOT_FOUND", f"Seed source path '{seed.source_path}' not found.")


def _load_stored_seed(file_store: FileStore | None, seed: SandboxSeedFileEntry) -> tuple[str, bytes] | None:
    """Load a seed held in the file store, or return None when the seed does not name one."""
    if not seed.file_store_scope or not seed.file_id:
        return None
    if file_store is None:
        raise SandboxError("PROVIDER_ERROR", "Seed file references file_store_scope but no FileStore is configured.")
    loaded = file_store.read_bytes(seed.file_store_scope, seed.file_id)
    if loaded is None:
        raise SandboxError("NOT_FOUND", f"Seed file '{seed.file_id}' not found in scope '{seed.file_store_scope}'.")
    desc, data = loaded
    return desc.filename or desc.id, data


def _host_seed_files(base_dir: Path | None, seed: SandboxSeedFileEntry, dest_rel: str) -> Iterator[tuple[Path, str]]:
    """Map a host seed to the files it writes, as `(host_path, workspace_relative_path)`."""
    source = resolve_path(seed.source_path or "", base_dir)
    if source.is_dir():
        for item in sorted(source.rglob("*"), key=lambda p: p.as_posix()):
            if item.is_file():
                sub = item.relative_to(source).as_posix()
                yield item, sub if dest_rel == "." else f"{dest_rel}/{sub}"
    elif source.is_file():
        yield source, source.name if dest_rel == "." else dest_rel
    else:
        raise seed_source_not_found(seed)


def apply_seed_files(
    sandbox: Any,
    base_dir: Path | None,
    file_store: FileStore | None,
    seeds: Iterable[SandboxSeedFileEntry],
    readonly_set: set[str],
) -> None:
    """Write seeds through the sandbox's own file API."""

    def write(seed: SandboxSeedFileEntry, rel_out: str, data: bytes) -> None:
        sandbox.write_file_bytes(rel_out, data)
        if seed.read_only:
            readonly_set.add(rel_out)

    for seed in seeds:
        _, dest_rel = resolve_jailed_posix_path(sandbox.workdir, seed.destination_path)
        if seed.source_path:
            for host_path, rel_out in _host_seed_files(base_dir, seed, dest_rel):
                write(seed, rel_out, host_path.read_bytes())
        else:
            stored = _load_stored_seed(file_store, seed)
            if stored is not None:
                write(seed, stored[0] if dest_rel == "." else dest_rel, stored[1])


def prepare_seed_targets_writable(sandbox: Any, base_dir: Path | None, seeds: Iterable[SandboxSeedFileEntry]) -> None:
    """Make existing seed targets writable during trusted provisioning, such as after a snapshot restore."""
    targets: set[str] = set()
    for seed in seeds:
        dest_abs, dest_rel = resolve_jailed_posix_path(sandbox.workdir, seed.destination_path)
        if seed.source_path:
            targets.update(
                resolve_jailed_posix_path(sandbox.workdir, rel_out)[0]
                for _, rel_out in _host_seed_files(base_dir, seed, dest_rel)
            )
        elif seed.file_store_scope and seed.file_id and dest_rel != ".":
            targets.add(dest_abs)
    if targets:
        quoted = " ".join(shlex.quote(p) for p in sorted(targets))
        sandbox.exec(f'for p in {quoted}; do [ -e "$p" ] && chmod u+w "$p" 2>/dev/null || true; done', timeout_sec=30)


def enforce_readonly_seed_files(sandbox: Any, readonly_paths: set[str]) -> None:
    """Best-effort `chmod a-w` on read-only seed files to deter accidental writes.

    Strict enforcement for remote backends happens in the file tools (`write_file_bytes`, `edit_file`, `delete_file`);
    shell commands running as the file owner can still change permissions or replace files in writable directories.
    """
    if not readonly_paths:
        return
    quoted = " ".join(shlex.quote(resolve_jailed_posix_path(sandbox.workdir, rel)[0]) for rel in sorted(readonly_paths))
    res = sandbox.exec(f"chmod a-w {quoted}", timeout_sec=30)
    if res.exit_code != 0:
        raise SandboxError("PROVIDER_ERROR", f"Failed to apply read-only permissions on seed files: {error_detail(res)}")


def copy_seed_files(
    seeds: Iterable[SandboxSeedFileEntry],
    virtual_workdir: str,
    root_dir: Path,
    base_dir: Path | None,
    file_store: FileStore | None,
    on_copied: Callable[[Path, SandboxSeedFileEntry], None],
) -> None:
    """Copy seeds into a host directory, calling `on_copied` with each written file."""
    root = root_dir.resolve()
    for seed in seeds:
        dest = resolve_jailed_path(root, seed.destination_path, virtual_workdir)

        def prepare(out: Path) -> Path:
            # An acquire that failed after seeding leaves read-only seeds behind, and the retry has to replace them.
            out.parent.mkdir(parents=True, exist_ok=True)
            if out.is_file():
                out.chmod(out.stat().st_mode | stat.S_IWUSR)
            return out

        def place(name: str, dest: Path = dest) -> Path:
            return prepare(dest / name if dest.is_dir() else dest)

        if seed.source_path:
            source = resolve_path(seed.source_path or "", base_dir)
            if source.is_dir():
                dest.mkdir(parents=True, exist_ok=True)
                for item in source.rglob("*"):
                    if not item.is_file():
                        continue
                    rel_out = (dest.relative_to(root) / item.relative_to(source)).as_posix()
                    out = prepare(resolve_jailed_path(root, rel_out, virtual_workdir))
                    shutil.copy2(item, out)
                    on_copied(out, seed)
            elif source.is_file():
                out = place(source.name)
                shutil.copy2(source, out)
                on_copied(out, seed)
            else:
                raise seed_source_not_found(seed)
        else:
            stored = _load_stored_seed(file_store, seed)
            if stored is not None:
                out = place(stored[0])
                out.write_bytes(stored[1])
                on_copied(out, seed)


# ---- Host workspace directories ------------------------------------------------------------------------------------


def force_rmtree(path: Path) -> None:
    if not path.exists():
        return
    for p in path.rglob("*"):
        try:
            os.chmod(p, stat.S_IRUSR | stat.S_IWUSR | (stat.S_IXUSR if p.is_dir() else 0))
        except OSError:
            pass
    shutil.rmtree(path, ignore_errors=True)


def list_directory_entries(
    workspace_dir: Path,
    relative_path: str = ".",
    virtual_workdir: str = "/workspace",
    readonly_rel_paths: set[str] | None = None,
) -> list[SandboxFileEntry]:
    ro = readonly_rel_paths or set()
    target = resolve_jailed_path(workspace_dir, relative_path, virtual_workdir)
    if not target.is_dir():
        raise SandboxError("NOT_FOUND", f"Directory '{relative_path}' not found.")
    root_full = workspace_dir.resolve()
    entries: list[SandboxFileEntry] = []
    for child in sorted(target.iterdir(), key=lambda x: x.name):
        rel = child.relative_to(root_full).as_posix()
        if rel.startswith(".aorg-meta"):
            continue
        st = child.lstat()
        mtime = datetime.fromtimestamp(st.st_mtime, tz=timezone.utc).isoformat().replace("+00:00", "Z")
        is_dir = child.is_dir()
        is_ro = (rel in ro) or (not is_dir and not bool(st.st_mode & stat.S_IWUSR))
        entries.append(SandboxFileEntry(rel, is_dir, 0 if is_dir else st.st_size, mtime, is_ro))
    return entries


def read_directory_preview(workspace_dir: Path, relative_path: str, max_bytes: int) -> tuple[bytes, str] | None:
    target = resolve_jailed_path(workspace_dir, relative_path)
    if not target.is_file():
        return None
    if target.stat().st_size > max_bytes:
        raise SandboxError("PROVIDER_ERROR", f"File '{relative_path}' exceeds preview limit of {max_bytes} bytes.")
    return target.read_bytes(), target.name


def _timestamp(iso: str | None) -> float | None:
    if not iso:
        return None
    try:
        return datetime.fromisoformat(iso.replace("Z", "+00:00")).timestamp()
    except ValueError:
        return None


# ---- Sandbox handles -----------------------------------------------------------------------------------------------


class SandboxBase:
    """Lease identity, runtime hooks and text helpers shared by every built-in sandbox handle."""

    def __init__(
        self,
        provider: Any,
        profile: SandboxProfileEntry,
        readonly_set: set[str],
        lease: SandboxLeaseRef,
        hooks: SandboxRuntimeHooks | None,
    ) -> None:
        self._provider = provider
        self._profile = profile
        self._readonly = readonly_set
        self.current_lease = lease
        self._hooks = hooks
        self._hooks_attached_monotonic = time.monotonic()
        self._last_exec_ts: float | None = None
        self.workdir = profile.workdir

    @property
    def agent_name(self) -> str:
        return self.current_lease.agent_name

    @property
    def thread_key(self) -> str:
        return self.current_lease.thread_key

    @property
    def profile_name(self) -> str:
        return self.current_lease.profile_name

    @property
    def backend(self) -> str:
        return self.current_lease.backend

    @property
    def sandbox_id(self) -> str:
        return self.current_lease.sandbox_id

    def revoke_hooks(self) -> None:
        hooks, self._hooks = self._hooks, None
        revoke_quietly(hooks)

    def _touch_lease(self) -> None:
        self.current_lease.last_active_utc = utc_now_iso()
        self.current_lease.state = "running"
        self._provider._lease_store.save(self.current_lease)

    def _ensure_writable(self, relative_path: str, check_descendants: bool = False) -> None:
        check_not_readonly(self.workdir, relative_path, self._readonly, check_descendants)

    def read_file_bytes(self, relative_path: str, max_bytes: int = 10 * 1024 * 1024) -> bytes:
        raise NotImplementedError

    def write_file_bytes(self, relative_path: str, data: bytes) -> None:
        raise NotImplementedError

    def read_file_text(self, relative_path: str, max_bytes: int = 2 * 1024 * 1024) -> str:
        return self.read_file_bytes(relative_path, max_bytes).decode("utf-8", errors="replace")

    def write_file_text(self, relative_path: str, content: str) -> None:
        self.write_file_bytes(relative_path, content.encode("utf-8"))

    def edit_file(self, relative_path: str, old_text: str, new_text: str) -> bool:
        """Replace the first occurrence of `old_text`.

        Works on bytes so line endings and any content that is not valid UTF-8 survive the edit.
        """
        self._ensure_writable(relative_path)
        current = self.read_file_bytes(relative_path)
        old = old_text.encode("utf-8")
        index = current.find(old)
        if index < 0:
            return False
        self.write_file_bytes(relative_path, current[:index] + new_text.encode("utf-8") + current[index + len(old) :])
        return True

    def destroy(self, purge_workspace: bool = False) -> None:
        with self._provider._exclusive(self.agent_name, self.thread_key):
            self._destroy_under_gate(purge_workspace)

    def _destroy_under_gate(self, purge_workspace: bool) -> bool:
        """Destroy the sandbox, or only retire this handle and return False if another sandbox replaced it."""
        if self._provider._find_replacement_id(self) is not None:
            self._provider._deactivate(self.agent_name, self.thread_key, only=self)
            self.revoke_hooks()
            return False
        # A newer handle to the same sandbox loses it too.
        published = self._provider._deactivate(self.agent_name, self.thread_key)
        if published is not None:
            published.revoke_hooks()
        self.revoke_hooks()
        self._provider._destroy_backend(self.current_lease, purge_workspace)
        self._provider._retire_lease(self.current_lease, purge_workspace)
        return True


class ShellSandbox(SandboxBase):
    """Sandbox whose file operations run as path-jailed POSIX shell commands inside the sandbox."""

    def exec(
        self,
        command: str,
        working_directory: str | None = None,
        timeout_sec: int = 60,
        extra_env: dict[str, str] | None = None,
    ) -> SandboxExecResult:
        raise NotImplementedError

    def _run_file_command(self, command: str) -> SandboxExecResult:
        return self.exec(command)

    def _run_write_command(self, target: str, data: bytes) -> SandboxExecResult:
        return self._run_file_command(jailed_write_cmd(self.workdir, target, decode_cmd(data)))

    def _on_workspace_changed(self) -> None:
        pass

    def _exec_dir(self, working_directory: str | None) -> str:
        return resolve_jailed_posix_path(self.workdir, working_directory)[0] if working_directory else self.workdir

    @staticmethod
    def _raise_if_failed(res: SandboxExecResult, operation: str, relative_path: str, max_bytes: int = 0) -> None:
        if res.exit_code == 0 and not res.timed_out:
            return
        if res.exit_code == _EXIT_NOT_FOUND:
            raise SandboxError("NOT_FOUND", f"Path '{relative_path}' not found.")
        if res.exit_code == _EXIT_PATH_JAIL:
            raise SandboxError("PATH_JAIL_VIOLATION", f"Path '{relative_path}' escapes workspace via symlink.")
        if res.exit_code == _EXIT_READ_ONLY:
            raise SandboxError("READ_ONLY_VIOLATION", f"Path '{relative_path}' is read-only.")
        if res.exit_code == _EXIT_TOO_LARGE:
            raise SandboxError("PROVIDER_ERROR", f"File '{relative_path}' exceeds max {max_bytes} bytes.")
        raise SandboxError("PROVIDER_ERROR", f"Failed to {operation} '{relative_path}': {error_detail(res)}")

    def list_files(self, relative_path: str = ".") -> list[SandboxFileEntry]:
        target, _ = resolve_jailed_posix_path(self.workdir, relative_path)
        res = self._run_file_command(jailed_list_cmd(self.workdir, target))
        self._raise_if_failed(res, "list", relative_path)
        return parse_list_output(res.stdout, self._readonly)

    def read_file_bytes(self, relative_path: str, max_bytes: int = 10 * 1024 * 1024) -> bytes:
        target, _ = resolve_jailed_posix_path(self.workdir, relative_path)
        res = self._run_file_command(jailed_read_cmd(self.workdir, target, max_bytes))
        self._raise_if_failed(res, "read", relative_path, max_bytes)
        return base64.b64decode(res.stdout.strip())

    def write_file_bytes(self, relative_path: str, data: bytes) -> None:
        self._ensure_writable(relative_path)
        target, _ = resolve_jailed_posix_path(self.workdir, relative_path)
        self._raise_if_failed(self._run_write_command(target, data), "write", relative_path)
        self._on_workspace_changed()

    def delete_file(self, relative_path: str) -> bool:
        self._ensure_writable(relative_path, check_descendants=True)
        target, rel = resolve_jailed_posix_path(self.workdir, relative_path)
        if rel == ".":
            raise SandboxError("PATH_JAIL_VIOLATION", "Cannot delete workspace root.")
        res = self._run_file_command(jailed_delete_cmd(self.workdir, target))
        if res.exit_code == _EXIT_NOT_FOUND:
            return False
        self._raise_if_failed(res, "delete", relative_path)
        self._on_workspace_changed()
        return True

    def export_workspace_tar_gz(self) -> bytes:
        return parse_export_result(self.exec(export_tar_gz_cmd(self.workdir)))

    def import_workspace_tar_gz(self, data: bytes) -> None:
        res = self.exec(f"{decode_cmd(strip_archive_root_entry(data))} | tar -xzf - -C {shlex.quote(self.workdir)}")
        if res.exit_code != 0 or res.timed_out:
            raise SandboxError("PROVIDER_ERROR", f"Import failed: {error_detail(res)}")


class RecoverySuppression:
    """Counts nested provisioning scopes during which a remote sandbox must report a lost backend.

    The provider already holds the gate that recovery needs, so replacing the sandbox there would deadlock.
    """

    def __init__(self) -> None:
        self._depth = 0

    @property
    def is_active(self) -> bool:
        return self._depth > 0

    @contextmanager
    def __call__(self) -> Iterator[None]:
        self._depth += 1
        try:
            yield
        finally:
            self._depth -= 1


# ---- Providers -----------------------------------------------------------------------------------------------------


def revoke_quietly(hooks: SandboxRuntimeHooks | None) -> None:
    if hooks is None:
        return
    try:
        hooks.revoke()
    except Exception:
        pass


def provision_proxy_ca(
    hooks: SandboxRuntimeHooks | None, sandbox_description: str, run: Callable[[str, int], SandboxExecResult]
) -> None:
    """Install the egress proxy CA inside the sandbox, if there is one. `run` takes a command and a timeout."""
    if hooks is None or not hooks.proxy_ca_pem:
        return
    res = run(build_provision_proxy_ca_cmd(hooks.proxy_ca_pem), 30)
    if res.exit_code != 0:
        raise SandboxError("PROVIDER_ERROR", f"Failed to provision proxy CA bundle in {sandbox_description}: {error_detail(res)}")


def ensure_egress_policy_unchanged(
    existing: SandboxLeaseRef, profile_hash: str, network_policy_hash: str | None, requested_egress: str, provider_label: str
) -> None:
    """Provider-enforced egress cannot be changed in place, so a live sandbox must match the requested policy."""
    if requested_egress not in ("deny_all", "proxy_only"):
        return
    if existing.profile_hash == profile_hash and existing.metadata.get("networkPolicyHash") == network_policy_hash:
        return
    raise SandboxError(
        "PROVIDER_ERROR",
        f"Existing {provider_label} sandbox '{existing.sandbox_id}' does not match the requested profile/network policy under egress='{requested_egress}'. "
        "Destroy the existing sandbox lease before re-acquiring with the updated egress policy.",
    )



class SandboxProviderBase:
    """Locking, lease, audit, archive and lookup behavior shared by the built-in providers."""

    backend_name: str
    backend_description: str

    def __init__(
        self,
        binding: SandboxBindingEntry,
        *,
        base_dir: Path | None,
        lease_store: ThreadBackedSandboxLeaseStore,
        file_store: FileStore | None = None,
        host_node: str = "local",
        on_audit_event: Callable[[SandboxAuditEvent], None] | None = None,
        attach_runtime_hooks: Callable[[SandboxProfileEntry, str, str], SandboxRuntimeHooks | None] | None = None,
        org_scope: str | None = None,
        resolve_turn_lock_agent: Callable[[str], str] | None = None,
        is_turn_active: Callable[[str, str], bool] | None = None,
    ) -> None:
        self._binding = binding
        self._options = SectionReader("sandboxes", binding.extra)
        self._proxy = SandboxProxyOptions.read(self._options)
        self._base_dir = base_dir
        self._lease_store = lease_store
        self._file_store = file_store
        self._host_node = host_node
        self._on_audit_event = on_audit_event
        self._attach_hooks = attach_runtime_hooks
        self._org_scope = (org_scope or "").strip() or None
        self._resolve_turn_lock_agent = resolve_turn_lock_agent
        self._is_turn_active = is_turn_active
        self._lock = threading.Lock()
        self._active: dict[tuple[str, str], Any] = {}
        self._gates: dict[tuple[str, str], threading.Lock] = {}
        self._audit: deque[SandboxAuditEvent] = deque(maxlen=_MAX_AUDIT_EVENTS)

    def _acquire_under_gate(
        self, agent_name: str, thread_key: str, profile_name: str, profile: SandboxProfileEntry
    ) -> tuple[Any, SandboxLeaseRef, bool, bool]:
        """Acquire a sandbox while holding both the workspace ownership lock and the in-process gate."""
        raise NotImplementedError

    def _destroy_backend(self, lease: SandboxLeaseRef, purge_workspace: bool) -> None:
        """Remove the backend resources a lease refers to. Called with the in-process gate held."""
        raise NotImplementedError

    def acquire(
        self, agent_name: str, thread_key: str, profile_name: str, profile: SandboxProfileEntry
    ) -> tuple[Any, SandboxLeaseRef, bool, bool]:
        with self._exclusive(agent_name, thread_key):
            return self._acquire_under_gate(agent_name, thread_key, profile_name, profile)

    # -- Locking

    def _gate(self, agent_name: str, thread_key: str) -> threading.Lock:
        with self._lock:
            return self._gates.setdefault((agent_name, thread_key), threading.Lock())

    def _resolve_lock_agent(self, agent_name: str, thread_key: str, lease: SandboxLeaseRef | None = None) -> str:
        persisted = str(lease.metadata.get("turnLockAgent") or "").strip() if lease is not None else ""
        if persisted:
            return persisted
        if self._resolve_turn_lock_agent is not None:
            resolved = str(self._resolve_turn_lock_agent(agent_name) or "").strip()
            if resolved:
                return resolved
        if lease is None:
            existing = self._lease_store.load(agent_name, thread_key)
            if existing is not None:
                return str(existing.metadata.get("turnLockAgent") or "").strip() or agent_name
        return agent_name

    def _lock_ownership(
        self, agent_name: str, thread_key: str, lease: SandboxLeaseRef | None = None
    ) -> AbstractContextManager[Any]:
        """Take the distributed workspace lock, which an active turn in this process already holds."""
        if self._is_turn_active is not None and self._is_turn_active(agent_name, thread_key):
            return nullcontext()
        return self._lease_store.lock_sandbox(self._resolve_lock_agent(agent_name, thread_key, lease), thread_key)

    @contextmanager
    def _exclusive(self, agent_name: str, thread_key: str) -> Iterator[None]:
        """Hold the ownership lock and the gate, so no replica can acquire a replacement during a change."""
        with self._lock_ownership(agent_name, thread_key), self._gate(agent_name, thread_key):
            yield

    # -- Active sandboxes and runtime hooks

    def _get_active(self, agent_name: str, thread_key: str) -> Any:
        with self._lock:
            return self._active.get((agent_name, thread_key))

    def _activate(self, sandbox: Any) -> None:
        """Publish a sandbox handle and revoke the replaced handle's hooks unless both share them."""
        key = (sandbox.agent_name, sandbox.thread_key)
        with self._lock:
            previous = self._active.get(key)
            self._active[key] = sandbox
        if previous is not None and previous is not sandbox and previous._hooks is not sandbox._hooks:
            previous.revoke_hooks()

    def _deactivate(self, agent_name: str, thread_key: str, only: Any = None) -> Any:
        """Remove and return the published handle, or only `only` if it is still published."""
        with self._lock:
            current = self._active.get((agent_name, thread_key))
            if current is None or (only is not None and current is not only):
                return None
            return self._active.pop((agent_name, thread_key))

    def _mint_hooks(self, profile: SandboxProfileEntry, agent_name: str, thread_key: str) -> SandboxRuntimeHooks | None:
        return self._attach_hooks(profile, agent_name, thread_key) if self._attach_hooks else None

    def _reuse_or_mint_hooks(
        self,
        profile: SandboxProfileEntry,
        agent_name: str,
        thread_key: str,
        profile_hash: str,
        sandbox_id: str,
        *,
        still_running: bool,
    ) -> tuple[SandboxRuntimeHooks | None, bool]:
        """Return `(hooks, minted)`; the caller must revoke minted hooks if acquisition fails.

        A sandbox still running under the same profile keeps its hooks, so in-flight processes keep their proxy lease.
        """
        active = self._get_active(agent_name, thread_key) if still_running else None
        if (
            active is not None
            and active._hooks is not None
            and active.current_lease.profile_hash == profile_hash
            and active.sandbox_id == sandbox_id
        ):
            return active._hooks, False
        hooks = self._mint_hooks(profile, agent_name, thread_key)
        return hooks, hooks is not None

    # -- Leases

    def _load_recoverable_lease(self, sandbox: SandboxBase) -> SandboxLeaseRef:
        """Load the lease of a lost remote sandbox so its handle can replace it.

        Refuses when the sandbox was destroyed on purpose or another handle already took over; a retained handle would
        otherwise bring it back, or orphan the newer sandbox, on its next command.
        """
        stored = self._load_lease_for_current_handle(sandbox)
        if stored is None:
            raise SandboxError(
                "PROVIDER_ERROR", f"{self.backend_name} sandbox lease for '{sandbox.sandbox_id}' was removed and cannot be recovered."
            )
        if str(stored.metadata.get("explicitlyDestroyed") or "").lower() == "true":
            raise SandboxError("PROVIDER_ERROR", f"{self.backend_name} sandbox '{sandbox.sandbox_id}' has been destroyed and cannot be recovered.")
        return stored

    def _find_replacement_id(self, sandbox: SandboxBase) -> str | None:
        """Return the ID of the sandbox that took over this handle's agent and thread, or None when it is current.

        An old handle must not touch the lease of its replacement.
        """
        active = self._get_active(sandbox.agent_name, sandbox.thread_key)
        if active is not None and active.sandbox_id != sandbox.sandbox_id:
            return active.sandbox_id
        stored = self._lease_store.load(sandbox.agent_name, sandbox.thread_key)
        return stored.sandbox_id if stored is not None and stored.sandbox_id != sandbox.sandbox_id else None

    def _load_lease_for_current_handle(self, sandbox: SandboxBase) -> SandboxLeaseRef | None:
        """Load the lease for a change made through `sandbox`, and reject a handle that is no longer the published one.

        An older handle to the same sandbox is rejected too, because it would save outdated lease data.
        """
        active = self._get_active(sandbox.agent_name, sandbox.thread_key)
        if active is not None and active is not sandbox:
            raise SandboxError(
                "PROVIDER_ERROR",
                f"{self.backend_name} sandbox handle for '{sandbox.sandbox_id}' is obsolete; active sandbox is '{active.sandbox_id}'.",
            )
        stored = self._lease_store.load(sandbox.agent_name, sandbox.thread_key)
        if stored is not None and stored.sandbox_id != sandbox.sandbox_id:
            raise SandboxError(
                "PROVIDER_ERROR",
                f"{self.backend_name} sandbox handle for '{sandbox.sandbox_id}' is obsolete; persisted lease references '{stored.sandbox_id}'.",
            )
        return stored
    @staticmethod
    def _is_live_state(state: str | None) -> bool:
        return str(state or "").lower() in _LIVE_STATES

    def _count_migrations(self, existing: SandboxLeaseRef | None) -> int:
        if existing is None:
            return 0
        return existing.migration_count + (0 if existing.host_node == self._host_node else 1)

    def _build_lease(
        self,
        agent_name: str,
        thread_key: str,
        profile_name: str,
        profile_hash: str,
        sandbox_id: str,
        existing: SandboxLeaseRef | None,
        migration_count: int,
        metadata: dict[str, str],
    ) -> SandboxLeaseRef:
        """Build a running lease that carries forward the snapshot, archive and creation time of `existing`."""
        # Persist the lock owner so a replica without the org's IR still coordinates on the same lock.
        if self._resolve_turn_lock_agent is not None:
            lock_agent = self._resolve_turn_lock_agent(agent_name)
        else:
            lock_agent = existing.metadata.get("turnLockAgent") if existing is not None else None
        if lock_agent and lock_agent != agent_name:
            metadata["turnLockAgent"] = lock_agent
        now = utc_now_iso()
        return SandboxLeaseRef(
            agent_name=agent_name,
            thread_key=thread_key,
            profile_name=profile_name,
            profile_hash=profile_hash,
            backend=self.backend_name,
            sandbox_id=sandbox_id,
            host_node=self._host_node,
            state="running",
            snapshot_id=existing.snapshot_id if existing else None,
            workspace_archive_file_id=existing.workspace_archive_file_id if existing else None,
            workspace_archive_scope=existing.workspace_archive_scope if existing else None,
            migration_count=migration_count,
            created_at_utc=existing.created_at_utc if existing else now,
            last_active_utc=now,
            metadata=metadata,
        )

    def list_leases(self, agent_name: str | None = None) -> list[SandboxLeaseRef]:
        return self._lease_store.list_leases(agent_name)

    def snapshot(self, agent_name: str, thread_key: str) -> SandboxLeaseRef | None:
        sandbox = self._get_active(agent_name, thread_key)
        return sandbox.snapshot() if sandbox is not None else self._lease_store.load(agent_name, thread_key)

    def destroy(self, agent_name: str, thread_key: str, purge_workspace: bool = False) -> bool:
        with self._exclusive(agent_name, thread_key):
            sandbox = self._get_active(agent_name, thread_key)
            if sandbox is not None and sandbox._destroy_under_gate(purge_workspace):
                return True
            existing = self._lease_store.load(agent_name, thread_key)
            if existing is None:
                return False
            self._destroy_backend(existing, purge_workspace)
            self._retire_lease(existing, purge_workspace)
            return True

    def _retire_lease(self, lease: SandboxLeaseRef, purge_workspace: bool) -> None:
        """Delete a purged lease or mark a kept one terminated, and record the destroy.

        The marker lets `_load_recoverable_lease` tell an explicit destroy from a sandbox the backend lost.
        """
        lease.state = "terminated"
        lease.last_active_utc = utc_now_iso()
        lease.metadata["explicitlyDestroyed"] = "true"
        if purge_workspace:
            self._lease_store.delete(lease.agent_name, lease.thread_key)
        else:
            self._lease_store.save(lease)
        self._record_audit(
            "lifecycle",
            lease.agent_name,
            lease.thread_key,
            f"Destroyed {self.backend_name} sandbox '{lease.sandbox_id}' (purge={purge_workspace}).",
        )

    # -- Idle reaping

    def _resolve_active_for_reap(self, lease: SandboxLeaseRef) -> Any:
        """Return the published handle for a lease about to be reaped.

        A provider can drop a handle that no longer describes the leased sandbox.
        """
        return self._get_active(lease.agent_name, lease.thread_key)

    def _reap_idle_leases(
        self,
        idle_ttl_sec: float,
        is_turn_active: Callable[[str, str], bool] | None,
        is_eligible: Callable[[SandboxLeaseRef], bool],
        reap: Callable[[SandboxLeaseRef, Any, float], bool],
    ) -> int:
        """Run `reap` for each eligible lease idle since before the cutoff.

        Holds the lease's locks and skips active turns. `reap` returns whether it reaped the sandbox.
        """
        turn_active = is_turn_active or self._is_turn_active

        def can_reap(lease: SandboxLeaseRef) -> bool:
            return (
                str(lease.backend or "").lower() == self.backend_name
                and is_eligible(lease)
                and not (turn_active is not None and turn_active(lease.agent_name, lease.thread_key))
            )

        cutoff = time.time() - idle_ttl_sec
        reaped = 0
        for candidate in self._lease_store.list_leases(None):
            if not can_reap(candidate):
                continue
            with self._lock_ownership(candidate.agent_name, candidate.thread_key, candidate):
                gate = self._gate(candidate.agent_name, candidate.thread_key)
                if not gate.acquire(blocking=False):
                    continue
                try:
                    lease = self._lease_store.load(candidate.agent_name, candidate.thread_key)
                    if lease is None or not can_reap(lease):
                        continue
                    active = self._resolve_active_for_reap(lease)
                    seen = [_timestamp(lease.last_active_utc or lease.created_at_utc), active._last_exec_ts if active is not None else None]
                    last_active = max((ts for ts in seen if ts is not None), default=None)
                    if last_active is None or last_active >= cutoff:
                        continue
                    if reap(lease, active, cutoff):
                        reaped += 1
                finally:
                    gate.release()
        return reaped + self._release_orphaned_handles(turn_active)

    def _release_orphaned_handles(self, turn_active: Callable[[str, str], bool] | None) -> int:
        """Drop handles whose lease another replica purged.

        No lease scan visits them, so their proxy and identity tokens would otherwise stay valid for as long as this
        process runs.
        """
        with self._lock:
            sandboxes = list(self._active.values())
        released = 0
        for sandbox in sandboxes:
            agent_name, thread_key = sandbox.agent_name, sandbox.thread_key
            if turn_active is not None and turn_active(agent_name, thread_key):
                continue
            gate = self._gate(agent_name, thread_key)
            if not gate.acquire(blocking=False):
                continue
            try:
                if self._lease_store.load(agent_name, thread_key) is None:
                    self._deactivate(agent_name, thread_key, only=sandbox)
                    sandbox.revoke_hooks()
                    released += 1
            finally:
                gate.release()
        return released

    def _reap_local_handles(
        self,
        idle_ttl_sec: float,
        snapshot_on_idle: bool,
        is_turn_active: Callable[[str, str], bool] | None,
        release: Callable[[Any], None],
    ) -> int:
        """Release idle sandboxes opened by this process on a node-local backend.

        The workspace stays on the node, so a failed snapshot does not block revoking proxy and identity tokens.
        """

        def reap(lease: SandboxLeaseRef, active: Any, _cutoff: float) -> bool:
            if active is None:
                return False
            # Another node owns a migrated workspace; archiving this stale copy would overwrite its work.
            if snapshot_on_idle and lease.host_node == self._host_node:
                try:
                    active.snapshot()
                except Exception as exc:
                    self._record_audit(
                        "lifecycle",
                        lease.agent_name,
                        lease.thread_key,
                        f"Snapshot before idle reap failed for {self.backend_name} sandbox '{lease.sandbox_id}': {exc}",
                    )
            release(active)
            active.revoke_hooks()
            self._deactivate(lease.agent_name, lease.thread_key, only=active)
            return True

        return self._reap_idle_leases(
            idle_ttl_sec,
            is_turn_active,
            lambda lease: self._get_active(lease.agent_name, lease.thread_key) is not None,
            reap,
        )

    # -- Workspace archives

    @property
    def _archives_to_file_store(self) -> bool:
        return self._file_store is not None and self._binding.workspace_archive == "filestore"

    def _store_archive(self, lease: SandboxLeaseRef, tar_gz: bytes) -> str:
        """Archive the workspace, record it on the lease and return its file ID. Does not save the lease."""
        assert self._file_store is not None
        scope = archive_scope(lease.agent_name, self._org_scope)
        stored = self._file_store.put_bytes(scope, tar_gz, "application/gzip", f"{safe_token(lease.thread_key)}.tar.gz")
        lease.workspace_archive_file_id = stored.id
        lease.workspace_archive_scope = scope
        return stored.id

    def _save_snapshotted(self, lease: SandboxLeaseRef, snapshot_id: str | None) -> None:
        lease.state = "snapshotted"
        lease.snapshot_id = snapshot_id
        lease.last_active_utc = utc_now_iso()
        self._lease_store.save(lease)

    def _load_archive(self, lease: SandboxLeaseRef | None) -> bytes | None:
        if lease is None or not lease.workspace_archive_file_id or self._file_store is None:
            return None
        scope = lease.workspace_archive_scope or archive_scope(lease.agent_name, self._org_scope)
        loaded = self._file_store.read_bytes(scope, lease.workspace_archive_file_id)
        return (loaded[1] or None) if loaded is not None else None

    def _read_archived_workspace(self, agent_name: str, thread_key: str, read: Callable[[Path], Any]) -> Any:
        tar_gz = self._load_archive(self._lease_store.load(agent_name, thread_key))
        if tar_gz is None:
            return None
        with tempfile.TemporaryDirectory() as td:
            extract_tar_gz_to_dir(tar_gz, Path(td))
            return read(Path(td))

    def list_workspace_files(self, agent_name: str, thread_key: str, relative_path: str = ".") -> list[SandboxFileEntry] | None:
        sandbox = self._get_active(agent_name, thread_key)
        if sandbox is not None:
            return sandbox.list_files(relative_path)
        return self._read_archived_workspace(agent_name, thread_key, lambda root: list_directory_entries(root, relative_path))

    def read_workspace_file(
        self, agent_name: str, thread_key: str, relative_path: str, max_bytes: int = 256 * 1024
    ) -> tuple[bytes, str] | None:
        sandbox = self._get_active(agent_name, thread_key)
        if sandbox is not None:
            return sandbox.read_file_bytes(relative_path, max_bytes), Path(relative_path).name
        return self._read_archived_workspace(
            agent_name, thread_key, lambda root: read_directory_preview(root, relative_path, max_bytes)
        )

    # -- Audit and identity

    def _record_audit(
        self, kind: str, agent_name: str, thread_key: str, summary: str, attrs: dict[str, str] | None = None
    ) -> None:
        event = SandboxAuditEvent(utc_now_iso(), kind, agent_name, thread_key, summary, attrs or {})
        with self._lock:
            self._audit.append(event)
        if self._on_audit_event is not None:
            self._on_audit_event(event)

    def get_audit_events(
        self, agent_name: str | None = None, thread_key: str | None = None, limit: int = 200
    ) -> list[SandboxAuditEvent]:
        with self._lock:
            items = list(self._audit)
        filtered = [
            e for e in items
            if (not agent_name or e.agent_name == agent_name) and (not thread_key or e.thread_key == thread_key)
        ]
        return filtered[-max(1, min(limit, _MAX_AUDIT_EVENTS)) :]

    def revoke_active_identity(self, agent_name: str, thread_key: str) -> bool:
        sandbox = self._get_active(agent_name, thread_key)
        if sandbox is None:
            return False
        sandbox.revoke_hooks()
        self._record_audit("identity_revoke", agent_name, thread_key, "Revoked active proxy & cloud identity lease tokens.")
        return True

    def close(self) -> None:
        with self._lock:
            sandboxes = list(self._active.values())
            self._active.clear()
        for sandbox in sandboxes:
            sandbox.revoke_hooks()
