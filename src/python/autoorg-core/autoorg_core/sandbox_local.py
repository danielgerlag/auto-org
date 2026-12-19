"""Cross-platform `local_dir` sandbox provider (macOS, Linux, Windows; works on local disk or NFS/SMB)."""
from __future__ import annotations

from collections import deque
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import queue
import shutil
import stat
import subprocess
import tempfile
import threading
import time
from typing import Any, Callable
import uuid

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
    build_workspace_toolchain_env,
    compute_profile_hash,
    compute_sandbox_id,
    create_tar_gz_from_dir,
    extract_tar_gz_to_dir,
    resolve_jailed_path,
    resolve_path,
    safe_token,
    utc_now_iso,
)


def _force_rmtree(path: Path) -> None:
    if not path.exists():
        return
    for p in path.rglob("*"):
        try:
            os.chmod(p, stat.S_IRUSR | stat.S_IWUSR | (stat.S_IXUSR if p.is_dir() else 0))
        except OSError:
            pass
    shutil.rmtree(path, ignore_errors=True)


def _load_readonly_set(meta_dir: Path) -> set[str]:
    p = meta_dir / "readonly.json"
    if not p.is_file():
        return set()
    try:
        data = json.loads(p.read_text(encoding="utf-8"))
        return set(data) if isinstance(data, list) else set()
    except Exception:
        return set()


def _save_readonly_set(meta_dir: Path, items: set[str]) -> None:
    meta_dir.mkdir(parents=True, exist_ok=True)
    (meta_dir / "readonly.json").write_text(json.dumps(sorted(items)), encoding="utf-8")


def _read_archive_gen(meta_dir: Path) -> str | None:
    p = meta_dir / "archive-gen.txt"
    return p.read_text(encoding="utf-8").strip() if p.is_file() else None


def _write_archive_gen(meta_dir: Path, archive_id: str | None) -> None:
    meta_dir.mkdir(parents=True, exist_ok=True)
    p = meta_dir / "archive-gen.txt"
    if archive_id:
        p.write_text(archive_id.strip(), encoding="utf-8")
    elif p.exists():
        p.unlink(missing_ok=True)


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


class _LocalSandboxProcess:
    def __init__(self, proc: subprocess.Popen[str]) -> None:
        self._proc = proc
        self._lines: queue.Queue[str | None] = queue.Queue()
        self._outgoing: queue.Queue[tuple[str, threading.Event, list[BaseException]] | None] = queue.Queue()
        self._closed = False
        self._reader = threading.Thread(target=self._pump_stdout, daemon=True)
        self._writer = threading.Thread(target=self._pump_stdin, daemon=True)
        self._reader.start()
        self._writer.start()

    def _pump_stdout(self) -> None:
        try:
            assert self._proc.stdout is not None
            for line in self._proc.stdout:
                self._lines.put(line.rstrip("\r\n"))
        except Exception:
            pass
        finally:
            self._lines.put(None)

    def _pump_stdin(self) -> None:
        try:
            while True:
                item = self._outgoing.get()
                if item is None:
                    break
                payload, done, err_box = item
                try:
                    if self._closed or self._proc.stdin is None:
                        raise RuntimeError("Local sandbox process has already exited.")
                    self._proc.stdin.write(payload)
                    self._proc.stdin.flush()
                except BaseException as exc:  # noqa: BLE001
                    err_box.append(exc)
                finally:
                    done.set()
        except Exception:
            pass

    @property
    def has_exited(self) -> bool:
        return self._closed or self._proc.poll() is not None

    def write_line(self, line: str, timeout_sec: float | None = None) -> None:
        if self.has_exited or self._proc.stdin is None:
            raise RuntimeError("Local sandbox process has already exited.")
        done = threading.Event()
        err_box: list[BaseException] = []
        self._outgoing.put((line + "\n", done, err_box))
        if not done.wait(timeout=timeout_sec):
            self.kill()
            raise TimeoutError(f"Timed out writing to local sandbox process stdin after {timeout_sec}s.")
        if err_box:
            raise err_box[0]

    def read_line(self, timeout_sec: float | None = None) -> str | None:
        try:
            return self._lines.get(timeout=timeout_sec)
        except queue.Empty as exc:
            raise TimeoutError(f"Timed out waiting for local sandbox process output after {timeout_sec}s.") from exc

    def kill(self) -> None:
        self._closed = True
        self._outgoing.put(None)
        try:
            self._proc.terminate()
            self._proc.wait(timeout=3)
        except Exception:
            try:
                self._proc.kill()
            except Exception:
                pass

    def close(self) -> None:
        self.kill()


class LocalDirSandbox:
    def __init__(
        self,
        provider: LocalDirSandboxProvider,
        profile_cfg: dict[str, Any],
        workspace_dir: Path,
        meta_dir: Path,
        readonly_rel_paths: set[str],
        lease: SandboxLeaseRef,
        hooks: SandboxRuntimeHooks | None,
    ) -> None:
        self._provider = provider
        self._profile = profile_cfg
        self._workspace_dir = workspace_dir
        self._meta_dir = meta_dir
        self._readonly = readonly_rel_paths
        self.current_lease = lease
        self._hooks = hooks

        self.agent_name = lease.agent_name
        self.thread_key = lease.thread_key
        self.profile_name = lease.profile_name
        self.backend = lease.backend
        self.sandbox_id = lease.sandbox_id
        self.workdir = str(workspace_dir)

    def revoke_hooks(self) -> None:
        h = self._hooks
        self._hooks = None
        if h is not None:
            try:
                h.revoke()
            except Exception:
                pass

    def _virtual_workdir(self) -> str:
        return str(self._profile.get("workdir") or "/workspace")

    def _check_not_readonly(self, target: Path, rel_path: str, check_descendants: bool = False) -> None:
        rel = target.resolve(strict=False).relative_to(self._workspace_dir.resolve()).as_posix().rstrip("/")
        if rel in self._readonly or (target.is_file() and not bool(target.stat().st_mode & stat.S_IWUSR)):
            raise SandboxError("READ_ONLY_VIOLATION", f"Path '{rel_path}' is read-only.")
        if check_descendants and target.is_dir():
            prefix = "" if rel in ("", ".") else rel + "/"
            if any((not prefix) or ro.startswith(prefix) for ro in self._readonly):
                raise SandboxError("READ_ONLY_VIOLATION", f"Directory '{rel_path}' contains read-only files.")
            for child in target.rglob("*"):
                if child.is_file() and not bool(child.stat().st_mode & stat.S_IWUSR):
                    raise SandboxError("READ_ONLY_VIOLATION", f"Directory '{rel_path}' contains read-only files.")

    def _touch(self) -> None:
        self.current_lease.last_active_utc = utc_now_iso()
        self.current_lease.state = "running"
        self._provider._lease_store.save(self.current_lease)

    def exec(
        self,
        command: str,
        working_directory: str | None = None,
        timeout_sec: int = 60,
        extra_env: dict[str, str] | None = None,
        argv: list[str] | None = None,
    ) -> SandboxExecResult:
        egress = str(self._profile.get("egress", "deny_all")).strip().lower()
        if not self._provider._trust_local_exec and egress != "allow_all":
            raise SandboxError(
                "PROVIDER_ERROR",
                f"local_dir cannot enforce OS/network isolation for shell commands under egress='{egress}'. "
                "Use backend='docker' (or k8s_agent_sandbox/aca_sandbox) for isolated execution, "
                "or set [sandboxes].trust_local_exec = true for trusted local development.",
            )
        wd = (
            resolve_jailed_path(self._workspace_dir, working_directory, self._virtual_workdir())
            if working_directory
            else self._workspace_dir
        )
        if not wd.is_dir():
            raise SandboxError("NOT_FOUND", f"Working directory '{working_directory}' not found.")
        res = self._provider._run_local_command(
            command, self._workspace_dir, wd, self._profile, timeout_sec, extra_env=extra_env, hooks=self._hooks, argv=argv
        )
        self._provider._record_audit(
            "exec",
            self.agent_name,
            self.thread_key,
            f"exec exit={res.exit_code} ({res.duration_ms}ms): {command[:120]}",
            {"exitCode": str(res.exit_code), "durationMs": str(res.duration_ms)},
        )
        self._touch()
        return res

    def start_process(
        self,
        command: str,
        args: list[str] | None = None,
        *,
        working_directory: str | None = None,
        extra_env: dict[str, str] | None = None,
    ) -> _LocalSandboxProcess:
        egress = str(self._profile.get("egress", "deny_all")).strip().lower()
        if not self._provider._trust_local_exec and egress != "allow_all":
            raise SandboxError(
                "PROVIDER_ERROR",
                f"local_dir cannot enforce OS/network isolation for child processes under egress='{egress}'. "
                "Use backend='docker' (or k8s_agent_sandbox) for isolated process execution, "
                "or set [sandboxes].trust_local_exec = true for trusted local development.",
            )
        wd = (
            resolve_jailed_path(self._workspace_dir, working_directory, self._virtual_workdir())
            if working_directory
            else self._workspace_dir
        )
        if not wd.is_dir():
            raise SandboxError("NOT_FOUND", f"Working directory '{working_directory}' not found.")

        env = os.environ.copy()
        for cred in self._profile.get("credentials") or []:
            if isinstance(cred, dict) and cred.get("secret_env"):
                env.pop(str(cred["secret_env"]), None)
        if bool(self._profile.get("persist_user_toolchains", True)):
            tc = build_workspace_toolchain_env(str(self._workspace_dir), is_windows=(os.name == "nt"))
            for k, v in tc.items():
                if k == "AORG_TOOLS_PATH_PREFIX":
                    cur = env.get("PATH", "")
                    env["PATH"] = f"{v}{os.pathsep}{cur}" if cur else v
                else:
                    env[k] = v
        for k, v in (self._profile.get("env") or {}).items():
            env[str(k)] = str(v)
        if self._hooks is not None:
            env.update(self._hooks.host_env)
        for k, v in (extra_env or {}).items():
            env[str(k)] = str(v)
        for cred in self._profile.get("credentials") or []:
            if isinstance(cred, dict) and cred.get("secret_env"):
                env.pop(str(cred["secret_env"]), None)

        argv = [str(command)] + [str(a) for a in (args or [])]
        try:
            proc = subprocess.Popen(
                argv,
                stdin=subprocess.PIPE,
                stdout=subprocess.PIPE,
                stderr=subprocess.DEVNULL,
                text=True,
                encoding="utf-8",
                cwd=str(wd),
                env=env,
            )
        except OSError as exc:
            raise SandboxError("PROVIDER_ERROR", f"Failed to start local sandbox process '{command}': {exc}") from exc

        self._provider._record_audit("exec", self.agent_name, self.thread_key, f"local stdio process started: {command[:120]}")
        self._touch()
        return _LocalSandboxProcess(proc)

    def list_files(self, relative_path: str = ".") -> list[SandboxFileEntry]:
        return list_directory_entries(self._workspace_dir, relative_path, self._virtual_workdir(), self._readonly)

    def read_file_bytes(self, relative_path: str, max_bytes: int = 10 * 1024 * 1024) -> bytes:
        target = resolve_jailed_path(self._workspace_dir, relative_path, self._virtual_workdir())
        if not target.is_file():
            raise SandboxError("NOT_FOUND", f"File '{relative_path}' not found.")
        sz = target.stat().st_size
        if sz > max_bytes:
            raise SandboxError("PROVIDER_ERROR", f"File '{relative_path}' ({sz} bytes) exceeds max {max_bytes}.")
        return target.read_bytes()

    def read_file_text(self, relative_path: str, max_bytes: int = 2 * 1024 * 1024) -> str:
        return self.read_file_bytes(relative_path, max_bytes).decode("utf-8", errors="replace")

    def write_file_bytes(self, relative_path: str, data: bytes) -> None:
        target = resolve_jailed_path(self._workspace_dir, relative_path, self._virtual_workdir())
        self._check_not_readonly(target, relative_path)
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        self._touch()

    def write_file_text(self, relative_path: str, content: str) -> None:
        self.write_file_bytes(relative_path, content.encode("utf-8"))

    def edit_file(self, relative_path: str, old_text: str, new_text: str) -> bool:
        target = resolve_jailed_path(self._workspace_dir, relative_path, self._virtual_workdir())
        self._check_not_readonly(target, relative_path)
        if not target.is_file():
            raise SandboxError("NOT_FOUND", f"File '{relative_path}' not found.")
        text = target.read_text(encoding="utf-8")
        idx = text.find(old_text)
        if idx < 0:
            return False
        target.write_text(text[:idx] + new_text + text[idx + len(old_text) :], encoding="utf-8")
        self._touch()
        return True

    def delete_file(self, relative_path: str) -> bool:
        target = resolve_jailed_path(self._workspace_dir, relative_path, self._virtual_workdir())
        self._check_not_readonly(target, relative_path, check_descendants=True)
        if target.is_file():
            target.unlink()
            self._touch()
            return True
        if target.is_dir() and target.resolve() != self._workspace_dir.resolve():
            _force_rmtree(target)
            self._touch()
            return True
        return False

    def export_workspace_tar_gz(self) -> bytes:
        return create_tar_gz_from_dir(self._workspace_dir)

    def import_workspace_tar_gz(self, data: bytes) -> None:
        extract_tar_gz_to_dir(data, self._workspace_dir)

    def snapshot(self) -> SandboxLeaseRef:
        archive_id = self.current_lease.workspace_archive_file_id
        archive_scope_val = self.current_lease.workspace_archive_scope
        if (
            self._provider._file_store is not None
            and str(self._provider._cfg.get("workspace_archive", "none")).strip().lower() == "filestore"
        ):
            tar_gz = self.export_workspace_tar_gz()
            archive_scope_val = archive_scope(self.agent_name, self._provider._org_scope)
            stored = self._provider._file_store.put_bytes(
                archive_scope_val, tar_gz, "application/gzip", f"{safe_token(self.thread_key)}.tar.gz"
            )
            archive_id = stored.id
            _write_archive_gen(self._meta_dir, archive_id)
        snap_id = f"snap_{datetime.now(timezone.utc).strftime('%Y%m%d%H%M%S')}_{uuid.uuid4().hex[:8]}"
        self.current_lease.state = "snapshotted"
        self.current_lease.snapshot_id = snap_id
        self.current_lease.workspace_archive_file_id = archive_id
        self.current_lease.workspace_archive_scope = archive_scope_val
        self.current_lease.last_active_utc = utc_now_iso()
        self._provider._lease_store.save(self.current_lease)
        self._provider._record_audit(
            "snapshot",
            self.agent_name,
            self.thread_key,
            f"Snapshotted sandbox '{self.sandbox_id}' -> snapshot={snap_id}, archive={archive_id or 'none'}.",
            {"snapshotId": snap_id, "archiveFileId": archive_id or ""},
        )
        return self.current_lease

    def destroy(self, purge_workspace: bool = False) -> None:
        self.revoke_hooks()
        if purge_workspace:
            _force_rmtree(self._workspace_dir.parent)
            self._provider._lease_store.delete(self.agent_name, self.thread_key)
        else:
            self.current_lease.state = "terminated"
            self.current_lease.last_active_utc = utc_now_iso()
            self._provider._lease_store.save(self.current_lease)
        self._provider._record_audit(
            "lifecycle", self.agent_name, self.thread_key, f"Destroyed sandbox '{self.sandbox_id}' (purge={purge_workspace})."
        )


class LocalDirSandboxProvider:
    backend_name = "local_dir"

    def __init__(
        self,
        sandboxes_cfg: dict[str, Any],
        *,
        base_dir: Path | None,
        lease_store: ThreadBackedSandboxLeaseStore,
        file_store: FileStore | None = None,
        host_node: str = "local",
        on_audit_event: Callable[[SandboxAuditEvent], None] | None = None,
        attach_runtime_hooks: Callable[[dict[str, Any], str, str], SandboxRuntimeHooks | None] | None = None,
        org_scope: str | None = None,
    ) -> None:
        self._cfg = sandboxes_cfg
        self._base_dir = base_dir
        self._lease_store = lease_store
        self._file_store = file_store
        self._host_node = host_node
        self._on_audit_event = on_audit_event
        self._attach_hooks = attach_runtime_hooks
        self._org_scope = (org_scope or "").strip() or None
        raw_trust = sandboxes_cfg.get("trust_local_exec", False)
        self._trust_local_exec = bool(raw_trust) if isinstance(raw_trust, bool) else str(raw_trust).strip().lower() == "true"
        raw_root = sandboxes_cfg.get("root_dir") or sandboxes_cfg.get("path")
        base_root = (
            resolve_path(str(raw_root), base_dir)
            if raw_root
            else Path(tempfile.gettempdir()) / "autoorg-sandboxes"
        )
        self._root_dir = (base_root / safe_token(self._org_scope)) if self._org_scope else base_root
        self._root_dir.mkdir(parents=True, exist_ok=True)
        self.backend_description = f"local_dir ({self._root_dir})"
        self._active: dict[tuple[str, str], LocalDirSandbox] = {}
        self._audit: deque[SandboxAuditEvent] = deque(maxlen=1000)
        self._lock = threading.Lock()
        self._posix_shell = "/bin/sh"

    def _record_audit(self, kind: str, agent_name: str, thread_key: str, summary: str, attrs: dict[str, str] | None = None) -> None:
        ev = SandboxAuditEvent(utc_now_iso(), kind, agent_name, thread_key, summary, attrs or {})
        with self._lock:
            self._audit.append(ev)
        if self._on_audit_event is not None:
            self._on_audit_event(ev)

    def acquire(
        self, agent_name: str, thread_key: str, profile_name: str, profile_cfg: dict[str, Any]
    ) -> tuple[LocalDirSandbox, SandboxLeaseRef, bool, bool]:
        now = utc_now_iso()
        profile_hash = compute_profile_hash(profile_cfg, self._base_dir)
        existing = self._lease_store.load(agent_name, thread_key)
        sandbox_id = existing.sandbox_id if existing is not None else compute_sandbox_id(self.backend_name, agent_name, thread_key, self._org_scope)

        instance_dir = self._root_dir / safe_token(agent_name) / safe_token(thread_key)
        workspace_dir = instance_dir / "workspace"
        meta_dir = instance_dir / ".aorg-meta"
        existed = workspace_dir.is_dir() and any(workspace_dir.iterdir())

        created = existing is None
        hydrated = False
        migration_count = existing.migration_count if existing is not None else 0

        workspace_dir.mkdir(parents=True, exist_ok=True)
        meta_dir.mkdir(parents=True, exist_ok=True)

        local_gen = _read_archive_gen(meta_dir)
        needs_hydration = (
            existing is not None
            and bool(existing.workspace_archive_file_id)
            and self._file_store is not None
            and (not existed or local_gen != existing.workspace_archive_file_id)
        )
        if needs_hydration:
            assert existing is not None and existing.workspace_archive_file_id and self._file_store is not None
            scope = existing.workspace_archive_scope or archive_scope(agent_name, self._org_scope)
            loaded = self._file_store.read_bytes(scope, existing.workspace_archive_file_id)
            if loaded is not None:
                _, data = loaded
                _force_rmtree(workspace_dir)
                workspace_dir.mkdir(parents=True, exist_ok=True)
                extract_tar_gz_to_dir(data, workspace_dir)
                _write_archive_gen(meta_dir, existing.workspace_archive_file_id)
                hydrated = True
                if existing.host_node != self._host_node:
                    migration_count += 1
                self._record_audit(
                    "hydrate",
                    agent_name,
                    thread_key,
                    f"Hydrated workspace from archive '{existing.workspace_archive_file_id}' (migrations={migration_count}).",
                    {"archiveFileId": existing.workspace_archive_file_id, "fromNode": existing.host_node},
                )

        ro_set = _load_readonly_set(meta_dir)
        if (created or not existed) and not hydrated and profile_cfg.get("seed_files"):
            self._apply_seed_files(workspace_dir, profile_cfg, ro_set)
            _save_readonly_set(meta_dir, ro_set)
        elif hydrated and profile_cfg.get("seed_files"):
            self._reapply_readonly_seed_markers(workspace_dir, profile_cfg, ro_set)
            _save_readonly_set(meta_dir, ro_set)

        setup_script = profile_cfg.get("setup_script")
        setup_marker = meta_dir / f"setup-{profile_hash}.done"
        if setup_script and not setup_marker.exists():
            script_path = resolve_path(str(setup_script), self._base_dir)
            if script_path.is_file():
                cmd = f'"{script_path}"' if os.name == "nt" else f'sh "{script_path}"'
                res = self._run_local_command(cmd, workspace_dir, workspace_dir, profile_cfg, timeout_sec=120)
                if res.exit_code != 0:
                    raise SandboxError("PROVIDER_ERROR", f"setup_script failed (exit={res.exit_code}): {res.stderr}")
                setup_marker.write_text(now, encoding="utf-8")

        hooks: SandboxRuntimeHooks | None = None
        hooks_minted = False
        with self._lock:
            existing_active = self._active.get((agent_name, thread_key))
        if (
            not created
            and not hydrated
            and existing_active is not None
            and existing_active._hooks is not None
            and existing_active.current_lease.profile_hash == profile_hash
            and existing_active.sandbox_id == sandbox_id
        ):
            hooks = existing_active._hooks
        elif self._attach_hooks:
            hooks = self._attach_hooks(profile_cfg, agent_name, thread_key)
            hooks_minted = hooks is not None
        try:
            lease = SandboxLeaseRef(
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
                metadata={"workspaceDir": str(workspace_dir)},
            )
            self._lease_store.save(lease)
            sbx = LocalDirSandbox(self, profile_cfg, workspace_dir, meta_dir, ro_set, lease, hooks)
            with self._lock:
                prev = self._active.get((agent_name, thread_key))
                if prev is not None and prev._hooks is not hooks:
                    prev.revoke_hooks()
                self._active[(agent_name, thread_key)] = sbx
            self._record_audit(
                "lifecycle",
                agent_name,
                thread_key,
                f"{'Created' if created else ('Hydrated' if hydrated else 'Reattached')} local_dir sandbox '{sandbox_id}'.",
                {"sandboxId": sandbox_id, "profile": profile_name, "hydrated": str(hydrated)},
            )
            return sbx, lease, created, hydrated
        except Exception:
            if hooks_minted and hooks is not None:
                try:
                    hooks.revoke()
                except Exception:
                    pass
            raise

    def _apply_seed_files(self, workspace_dir: Path, profile_cfg: dict[str, Any], ro_set: set[str]) -> None:
        vwd = str(profile_cfg.get("workdir") or "/workspace")
        root_full = workspace_dir.resolve()
        for sf in profile_cfg.get("seed_files") or []:
            if not isinstance(sf, dict):
                continue
            dest_full = resolve_jailed_path(root_full, str(sf.get("dest", "/workspace")), vwd)
            is_ro = bool(sf.get("readonly", False))
            src = sf.get("src")
            if src:
                src_path = resolve_path(str(src), self._base_dir)
                if src_path.is_dir():
                    dest_full.mkdir(parents=True, exist_ok=True)
                    for item in src_path.rglob("*"):
                        if not item.is_file():
                            continue
                        rel_sub = item.relative_to(src_path)
                        out = resolve_jailed_path(root_full, (dest_full.relative_to(root_full) / rel_sub).as_posix(), vwd)
                        out.parent.mkdir(parents=True, exist_ok=True)
                        shutil.copy2(item, out)
                        if is_ro:
                            ro_set.add(out.relative_to(root_full).as_posix())
                            try:
                                os.chmod(out, stat.S_IRUSR | stat.S_IRGRP | stat.S_IROTH)
                            except OSError:
                                pass
                elif src_path.is_file():
                    out = dest_full / src_path.name if dest_full.is_dir() else dest_full
                    out.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copy2(src_path, out)
                    if is_ro:
                        ro_set.add(out.relative_to(root_full).as_posix())
                        try:
                            os.chmod(out, stat.S_IRUSR | stat.S_IRGRP | stat.S_IROTH)
                        except OSError:
                            pass
            elif sf.get("file_store_scope") and sf.get("file_id") and self._file_store is not None:
                loaded = self._file_store.read_bytes(str(sf["file_store_scope"]), str(sf["file_id"]))
                if loaded is not None:
                    desc, data = loaded
                    out = dest_full / (desc.filename or desc.id) if dest_full.is_dir() else dest_full
                    out.parent.mkdir(parents=True, exist_ok=True)
                    out.write_bytes(data)
                    if is_ro:
                        ro_set.add(out.relative_to(root_full).as_posix())
                        try:
                            os.chmod(out, stat.S_IRUSR | stat.S_IRGRP | stat.S_IROTH)
                        except OSError:
                            pass

    def _reapply_readonly_seed_markers(self, workspace_dir: Path, profile_cfg: dict[str, Any], ro_set: set[str]) -> None:
        vwd = str(profile_cfg.get("workdir") or "/workspace")
        root_full = workspace_dir.resolve()
        for sf in profile_cfg.get("seed_files") or []:
            if not isinstance(sf, dict) or not bool(sf.get("readonly", False)):
                continue
            dest_full = resolve_jailed_path(root_full, str(sf.get("dest", "/workspace")), vwd)
            if dest_full.is_dir():
                for item in dest_full.rglob("*"):
                    if item.is_file():
                        ro_set.add(item.relative_to(root_full).as_posix())
                        try:
                            os.chmod(item, stat.S_IRUSR | stat.S_IRGRP | stat.S_IROTH)
                        except OSError:
                            pass
            elif dest_full.is_file():
                ro_set.add(dest_full.relative_to(root_full).as_posix())
                try:
                    os.chmod(dest_full, stat.S_IRUSR | stat.S_IRGRP | stat.S_IROTH)
                except OSError:
                    pass

    def _run_local_command(
        self,
        command: str,
        workspace_root: Path,
        working_dir: Path,
        profile_cfg: dict[str, Any],
        timeout_sec: int = 60,
        extra_env: dict[str, str] | None = None,
        hooks: SandboxRuntimeHooks | None = None,
        argv: list[str] | None = None,
    ) -> SandboxExecResult:
        env = dict(os.environ)
        for cred in profile_cfg.get("credentials") or []:
            if isinstance(cred, dict) and cred.get("secret_env"):
                env.pop(str(cred["secret_env"]), None)

        if bool(profile_cfg.get("persist_user_toolchains", True)):
            tc = build_workspace_toolchain_env(str(workspace_root), is_windows=(os.name == "nt"))
            path_prefix = tc.pop("AORG_TOOLS_PATH_PREFIX", "")
            env.update(tc)
            if path_prefix:
                cur_path = env.get("PATH", "")
                env["PATH"] = f"{path_prefix}{os.pathsep}{cur_path}" if cur_path else path_prefix

        for k, v in (profile_cfg.get("env") or {}).items():
            env[str(k)] = str(v)
        if hooks is not None:
            env.update(hooks.host_env)
        if extra_env:
            env.update(extra_env)

        # Scrub credential secret env vars AFTER all merges so profile.env / extra_env can never leak them.
        for cred in profile_cfg.get("credentials") or []:
            if isinstance(cred, dict) and cred.get("secret_env"):
                env.pop(str(cred["secret_env"]), None)

        direct_argv = bool(argv)
        if direct_argv:
            exec_argv = [str(a) for a in (argv or [])]
            shell_path = exec_argv[0]
        elif os.name == "nt":
            shell_path = "cmd.exe"
            exec_argv = [shell_path, "/c", command]
        else:
            shell_path = self._posix_shell
            if not os.path.isfile(shell_path):
                raise SandboxError("PROVIDER_ERROR", self._missing_shell_message(shell_path))
            exec_argv = [shell_path, "-c", command]
        t0 = time.monotonic()
        try:
            cp = subprocess.run(
                exec_argv,
                cwd=str(working_dir),
                env=env,
                capture_output=True,
                text=True,
                timeout=max(1, min(int(timeout_sec), 600)),
                shell=False,
            )
            return SandboxExecResult(cp.returncode, cp.stdout, cp.stderr, int((time.monotonic() - t0) * 1000), False)
        except FileNotFoundError as exc:
            msg = f"Failed to start local sandbox command '{shell_path}': {exc}" if direct_argv else self._missing_shell_message(shell_path)
            raise SandboxError("PROVIDER_ERROR", msg) from exc
        except subprocess.TimeoutExpired:
            return SandboxExecResult(-1, "", f"Command timed out after {timeout_sec}s.", int((time.monotonic() - t0) * 1000), True)

    @staticmethod
    def _missing_shell_message(shell_path: str) -> str:
        return (
            f"local_dir sandbox_exec is for local development only and requires '{shell_path}', "
            "which is not available in this environment (for example, inside the chiseled aorg-server container image). "
            "Use backend='docker' (with /var/run/docker.sock mounted) or backend='k8s_agent_sandbox' "
            "(or aca_sandbox/daytona/e2b) for containerized command execution; local_dir file tools remain available without a shell."
        )

    def snapshot(self, agent_name: str, thread_key: str) -> SandboxLeaseRef | None:
        with self._lock:
            sbx = self._active.get((agent_name, thread_key))
        if sbx is not None:
            return sbx.snapshot()
        lease = self._lease_store.load(agent_name, thread_key)
        if lease is None:
            return None
        ws = self._root_dir / safe_token(agent_name) / safe_token(thread_key) / "workspace"
        if not ws.is_dir():
            return lease
        if self._file_store is not None:
            tar_gz = create_tar_gz_from_dir(ws)
            scope = archive_scope(agent_name, self._org_scope)
            stored = self._file_store.put_bytes(scope, tar_gz, "application/gzip", f"{safe_token(thread_key)}.tar.gz")
            lease.workspace_archive_file_id = stored.id
            lease.workspace_archive_scope = scope
            _write_archive_gen(self._root_dir / safe_token(agent_name) / safe_token(thread_key) / ".aorg-meta", stored.id)
        lease.state = "snapshotted"
        lease.snapshot_id = f"snap_{datetime.now(timezone.utc).strftime('%Y%m%d%H%M%S')}_{uuid.uuid4().hex[:8]}"
        lease.last_active_utc = utc_now_iso()
        self._lease_store.save(lease)
        return lease

    def destroy(self, agent_name: str, thread_key: str, purge_workspace: bool = False) -> bool:
        with self._lock:
            sbx = self._active.pop((agent_name, thread_key), None)
        if sbx is not None:
            sbx.destroy(purge_workspace=purge_workspace)
            return True
        existing = self._lease_store.load(agent_name, thread_key)
        if existing is None:
            return False
        if purge_workspace:
            _force_rmtree(self._root_dir / safe_token(agent_name) / safe_token(thread_key))
            self._lease_store.delete(agent_name, thread_key)
        else:
            existing.state = "terminated"
            existing.last_active_utc = utc_now_iso()
            self._lease_store.save(existing)
        return True

    def list_leases(self, agent_name: str | None = None) -> list[SandboxLeaseRef]:
        return self._lease_store.list_leases(agent_name)

    def list_workspace_files(self, agent_name: str, thread_key: str, relative_path: str = ".") -> list[SandboxFileEntry] | None:
        with self._lock:
            sbx = self._active.get((agent_name, thread_key))
        if sbx is not None:
            return sbx.list_files(relative_path)
        inst = self._root_dir / safe_token(agent_name) / safe_token(thread_key)
        ws = inst / "workspace"
        if ws.is_dir():
            return list_directory_entries(ws, relative_path, "/workspace", _load_readonly_set(inst / ".aorg-meta"))
        lease = self._lease_store.load(agent_name, thread_key)
        if lease and lease.workspace_archive_file_id and self._file_store is not None:
            loaded = self._file_store.read_bytes(lease.workspace_archive_scope or f"__sandbox__:{agent_name}", lease.workspace_archive_file_id)
            if loaded is None:
                return None
            with tempfile.TemporaryDirectory() as td:
                extract_tar_gz_to_dir(loaded[1], Path(td))
                return list_directory_entries(Path(td), relative_path, "/workspace")
        return None

    def read_workspace_file(self, agent_name: str, thread_key: str, relative_path: str, max_bytes: int = 256 * 1024) -> tuple[bytes, str] | None:
        with self._lock:
            sbx = self._active.get((agent_name, thread_key))
        if sbx is not None:
            return sbx.read_file_bytes(relative_path, max_bytes), Path(relative_path).name
        ws = self._root_dir / safe_token(agent_name) / safe_token(thread_key) / "workspace"
        if ws.is_dir():
            target = resolve_jailed_path(ws, relative_path)
            if not target.is_file():
                return None
            if target.stat().st_size > max_bytes:
                raise SandboxError("PROVIDER_ERROR", f"File '{relative_path}' exceeds preview limit.")
            return target.read_bytes(), target.name
        lease = self._lease_store.load(agent_name, thread_key)
        if lease and lease.workspace_archive_file_id and self._file_store is not None:
            loaded = self._file_store.read_bytes(lease.workspace_archive_scope or f"__sandbox__:{agent_name}", lease.workspace_archive_file_id)
            if loaded is None:
                return None
            with tempfile.TemporaryDirectory() as td:
                extract_tar_gz_to_dir(loaded[1], Path(td))
                target = resolve_jailed_path(Path(td), relative_path)
                if not target.is_file():
                    return None
                if target.stat().st_size > max_bytes:
                    raise SandboxError("PROVIDER_ERROR", f"File '{relative_path}' exceeds preview limit.")
                return target.read_bytes(), target.name
        return None

    def get_audit_events(self, agent_name: str | None = None, thread_key: str | None = None, limit: int = 200) -> list[SandboxAuditEvent]:
        with self._lock:
            items = list(self._audit)
        filtered = [
            e for e in items
            if (not agent_name or e.agent_name == agent_name) and (not thread_key or e.thread_key == thread_key)
        ]
        return filtered[-max(1, min(limit, 1000)) :]

    def revoke_active_identity(self, agent_name: str, thread_key: str) -> bool:
        with self._lock:
            sbx = self._active.get((agent_name, thread_key))
        if sbx is None:
            return False
        sbx.revoke_hooks()
        self._record_audit("identity_revoke", agent_name, thread_key, "Revoked active proxy & cloud identity lease tokens.")
        return True

    def reap_idle(
        self,
        idle_ttl_sec: float,
        snapshot_on_idle: bool,
        is_turn_active: Callable[[str, str], bool] | None = None,
    ) -> int:
        cutoff = datetime.now(timezone.utc).timestamp() - idle_ttl_sec
        with self._lock:
            items = list(self._active.items())
        reaped = 0
        for (ag, tk), sbx in items:
            if is_turn_active is not None and is_turn_active(ag, tk):
                continue
            last_iso = sbx.current_lease.last_active_utc
            if not last_iso:
                continue
            try:
                last_ts = datetime.fromisoformat(last_iso.replace("Z", "+00:00")).timestamp()
            except ValueError:
                continue
            if last_ts < cutoff:
                if snapshot_on_idle:
                    try:
                        sbx.snapshot()
                    except Exception:
                        pass
                sbx.revoke_hooks()
                with self._lock:
                    self._active.pop((ag, tk), None)
                reaped += 1
        return reaped

    def close(self) -> None:
        with self._lock:
            for sbx in self._active.values():
                sbx.revoke_hooks()
            self._active.clear()
