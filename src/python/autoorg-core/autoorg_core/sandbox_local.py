"""Cross-platform `local_dir` sandbox provider (macOS, Linux, Windows; works on local disk or NFS/SMB)."""
from __future__ import annotations

from datetime import datetime, timezone
import json
import os
from pathlib import Path
import queue
import stat
import subprocess
import tempfile
import threading
import time
from typing import Any, Callable
import uuid

from .sandbox import (
    SandboxError,
    SandboxExecResult,
    SandboxFileEntry,
    SandboxLeaseRef,
    SandboxRuntimeHooks,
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
from .sandbox_base import (
    SandboxBase,
    SandboxProviderBase,
    copy_seed_files,
    credential_env_names,
    force_rmtree,
    list_directory_entries,
    read_directory_preview,
    revoke_quietly,
    seed_entries,
)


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


def _write_archive_gen(meta_dir: Path, archive_id: str) -> None:
    meta_dir.mkdir(parents=True, exist_ok=True)
    (meta_dir / "archive-gen.txt").write_text(archive_id.strip(), encoding="utf-8")


def _build_local_env(
    workspace_root: Path,
    profile_cfg: dict[str, Any],
    hooks: SandboxRuntimeHooks | None,
    extra_env: dict[str, str] | None,
) -> dict[str, str]:
    """Layer toolchain, profile, hook and per-call variables over the inherited host environment."""
    env = dict(os.environ)
    if bool(profile_cfg.get("persist_user_toolchains", True)):
        tc = build_workspace_toolchain_env(str(workspace_root), is_windows=(os.name == "nt"))
        path_prefix = tc.pop("AORG_TOOLS_PATH_PREFIX")
        env.update(tc)
        current_path = env.get("PATH", "")
        env["PATH"] = f"{path_prefix}{os.pathsep}{current_path}" if current_path else path_prefix
    for layer in (profile_cfg.get("env"), hooks.host_env if hooks is not None else None, extra_env):
        env.update({str(k): str(v) for k, v in (layer or {}).items()})
    # Scrub AFTER all merges so neither the host environment, profile env nor extra_env can expose a secret.
    for name in credential_env_names(profile_cfg):
        env.pop(name, None)
    return env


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


class LocalDirSandbox(SandboxBase):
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
        super().__init__(provider, profile_cfg, readonly_rel_paths, lease, hooks)
        self._workspace_dir = workspace_dir
        self._meta_dir = meta_dir
        self._virtual_workdir = self.workdir
        self.workdir = str(workspace_dir)

    def _resolve(self, relative_path: str) -> Path:
        return resolve_jailed_path(self._workspace_dir, relative_path, self._virtual_workdir)

    def _ensure_writable(self, relative_path: str, check_descendants: bool = False) -> None:
        target = self._resolve(relative_path)
        rel = target.resolve(strict=False).relative_to(self._workspace_dir.resolve()).as_posix().rstrip("/")
        if rel in self._readonly or (target.is_file() and not bool(target.stat().st_mode & stat.S_IWUSR)):
            raise SandboxError("READ_ONLY_VIOLATION", f"Path '{relative_path}' is read-only.")
        if check_descendants and target.is_dir():
            prefix = "" if rel in ("", ".") else rel + "/"
            if any(ro.startswith(prefix) for ro in self._readonly) or any(
                child.is_file() and not bool(child.stat().st_mode & stat.S_IWUSR) for child in target.rglob("*")
            ):
                raise SandboxError("READ_ONLY_VIOLATION", f"Directory '{relative_path}' contains read-only files.")

    def _ensure_local_exec_trusted(self, what: str) -> None:
        egress = str(self._profile.get("egress", "deny_all")).strip().lower()
        if not self._provider._trust_local_exec and egress != "allow_all":
            raise SandboxError(
                "PROVIDER_ERROR",
                f"local_dir cannot enforce OS/network isolation for {what} under egress='{egress}'. "
                "Use backend='docker' (or k8s_agent_sandbox) for isolated execution, "
                "or set [sandboxes].trust_local_exec = true for trusted local development.",
            )

    def _resolve_working_directory(self, working_directory: str | None) -> Path:
        wd = self._resolve(working_directory) if working_directory else self._workspace_dir
        if not wd.is_dir():
            raise SandboxError("NOT_FOUND", f"Working directory '{working_directory}' not found.")
        return wd

    def exec(
        self,
        command: str,
        working_directory: str | None = None,
        timeout_sec: int = 60,
        extra_env: dict[str, str] | None = None,
        argv: list[str] | None = None,
    ) -> SandboxExecResult:
        self._ensure_local_exec_trusted("shell commands")
        wd = self._resolve_working_directory(working_directory)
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
        self._touch_lease()
        return res

    def start_process(
        self,
        command: str,
        args: list[str] | None = None,
        *,
        working_directory: str | None = None,
        extra_env: dict[str, str] | None = None,
    ) -> _LocalSandboxProcess:
        self._ensure_local_exec_trusted("child processes")
        wd = self._resolve_working_directory(working_directory)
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
                env=_build_local_env(self._workspace_dir, self._profile, self._hooks, extra_env),
            )
        except OSError as exc:
            raise SandboxError("PROVIDER_ERROR", f"Failed to start local sandbox process '{command}': {exc}") from exc

        self._provider._record_audit("exec", self.agent_name, self.thread_key, f"local stdio process started: {command[:120]}")
        self._touch_lease()
        return _LocalSandboxProcess(proc)

    def list_files(self, relative_path: str = ".") -> list[SandboxFileEntry]:
        return list_directory_entries(self._workspace_dir, relative_path, self._virtual_workdir, self._readonly)

    def read_file_bytes(self, relative_path: str, max_bytes: int = 10 * 1024 * 1024) -> bytes:
        target = self._resolve(relative_path)
        if not target.is_file():
            raise SandboxError("NOT_FOUND", f"File '{relative_path}' not found.")
        sz = target.stat().st_size
        if sz > max_bytes:
            raise SandboxError("PROVIDER_ERROR", f"File '{relative_path}' ({sz} bytes) exceeds max {max_bytes}.")
        return target.read_bytes()

    def write_file_bytes(self, relative_path: str, data: bytes) -> None:
        self._ensure_writable(relative_path)
        target = self._resolve(relative_path)
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        self._touch_lease()

    def delete_file(self, relative_path: str) -> bool:
        self._ensure_writable(relative_path, check_descendants=True)
        target = self._resolve(relative_path)
        if target.resolve() == self._workspace_dir.resolve():
            raise SandboxError("PATH_JAIL_VIOLATION", "Cannot delete workspace root.")
        if target.is_file():
            target.unlink()
        elif target.is_dir():
            force_rmtree(target)
        else:
            return False
        self._touch_lease()
        return True

    def export_workspace_tar_gz(self) -> bytes:
        return create_tar_gz_from_dir(self._workspace_dir)

    def import_workspace_tar_gz(self, data: bytes) -> None:
        extract_tar_gz_to_dir(data, self._workspace_dir)

    def snapshot(self) -> SandboxLeaseRef:
        return self._provider._snapshot_workspace(self.current_lease, self._workspace_dir, self._meta_dir)


class LocalDirSandboxProvider(SandboxProviderBase):
    backend_name = "local_dir"

    def __init__(self, sandboxes_cfg: dict[str, Any], **kwargs: Any) -> None:
        super().__init__(sandboxes_cfg, **kwargs)
        raw_trust = sandboxes_cfg.get("trust_local_exec", False)
        self._trust_local_exec = bool(raw_trust) if isinstance(raw_trust, bool) else str(raw_trust).strip().lower() == "true"
        raw_root = sandboxes_cfg.get("root_dir") or sandboxes_cfg.get("path")
        base_root = (
            resolve_path(str(raw_root), self._base_dir)
            if raw_root
            else Path(tempfile.gettempdir()) / "autoorg-sandboxes"
        )
        self._root_dir = (base_root / safe_token(self._org_scope)) if self._org_scope else base_root
        self._root_dir.mkdir(parents=True, exist_ok=True)
        self.backend_description = f"local_dir ({self._root_dir})"
        self._posix_shell = "/bin/sh"

    def _instance_dirs(self, agent_name: str, thread_key: str) -> tuple[Path, Path]:
        """Return the instance's workspace and metadata directories."""
        instance = self._root_dir / safe_token(agent_name) / safe_token(thread_key)
        return instance / "workspace", instance / ".aorg-meta"

    def _acquire_under_gate(
        self, agent_name: str, thread_key: str, profile_name: str, profile_cfg: dict[str, Any]
    ) -> tuple[LocalDirSandbox, SandboxLeaseRef, bool, bool]:
        profile_hash = compute_profile_hash(profile_cfg, self._base_dir)
        existing = self._lease_store.load(agent_name, thread_key)
        sandbox_id = existing.sandbox_id if existing is not None else compute_sandbox_id(self.backend_name, agent_name, thread_key, self._org_scope)

        workspace_dir, meta_dir = self._instance_dirs(agent_name, thread_key)
        existed = workspace_dir.is_dir() and any(workspace_dir.iterdir())
        created = existing is None
        hydrated = False
        migration_count = existing.migration_count if existing is not None else 0

        workspace_dir.mkdir(parents=True, exist_ok=True)
        meta_dir.mkdir(parents=True, exist_ok=True)

        # Node A -> Node B -> Node A reconciliation: compare the local archive generation against the durable lease.
        if existing is not None and (not existed or _read_archive_gen(meta_dir) != existing.workspace_archive_file_id):
            tar_gz = self._load_archive(existing)
            if tar_gz is not None:
                archive_id = str(existing.workspace_archive_file_id)
                force_rmtree(workspace_dir)
                extract_tar_gz_to_dir(tar_gz, workspace_dir)
                _write_archive_gen(meta_dir, archive_id)
                hydrated = True
                migration_count = self._count_migrations(existing)
                self._record_audit(
                    "hydrate",
                    agent_name,
                    thread_key,
                    f"Hydrated workspace from archive '{archive_id}' (migrations={migration_count}).",
                    {"archiveFileId": archive_id, "fromNode": existing.host_node},
                )

        ro_set = _load_readonly_set(meta_dir)
        seeds = seed_entries(profile_cfg)
        if seeds and (hydrated or created or not existed):
            root = workspace_dir.resolve()

            def mark_readonly(path: Path) -> None:
                ro_set.add(path.relative_to(root).as_posix())
                try:
                    os.chmod(path, stat.S_IRUSR | stat.S_IRGRP | stat.S_IROTH)
                except OSError:
                    pass

            vwd = str(profile_cfg.get("workdir") or "/workspace")
            try:
                if hydrated:
                    self._reapply_readonly_seed_markers(root, seed_entries(profile_cfg, readonly_only=True), vwd, mark_readonly)
                else:
                    copy_seed_files(
                        seeds, vwd, root, self._base_dir, self._file_store,
                        lambda out, seed: mark_readonly(out) if seed.get("readonly", False) else None,
                    )
                _save_readonly_set(meta_dir, ro_set)
            except Exception:
                if not existed:
                    # A half-seeded workspace would look initialized to the next acquire.
                    force_rmtree(workspace_dir)
                raise

        setup_script = profile_cfg.get("setup_script")
        setup_marker = meta_dir / f"setup-{profile_hash}.done"
        if setup_script and not setup_marker.exists():
            script_path = resolve_path(str(setup_script), self._base_dir)
            if script_path.is_file():
                cmd = f'"{script_path}"' if os.name == "nt" else f'sh "{script_path}"'
                res = self._run_local_command(cmd, workspace_dir, workspace_dir, profile_cfg, timeout_sec=120)
                if res.exit_code != 0:
                    raise SandboxError("PROVIDER_ERROR", f"setup_script failed (exit={res.exit_code}): {res.stderr}")
                setup_marker.write_text(utc_now_iso(), encoding="utf-8")

        hooks, hooks_minted = self._reuse_or_mint_hooks(
            profile_cfg, agent_name, thread_key, profile_hash, sandbox_id, still_running=not created and not hydrated
        )
        try:
            lease = self._build_lease(
                agent_name, thread_key, profile_name, profile_hash, sandbox_id, existing, migration_count,
                {"workspaceDir": str(workspace_dir)},
            )
            self._lease_store.save(lease)
            sbx = LocalDirSandbox(self, profile_cfg, workspace_dir, meta_dir, ro_set, lease, hooks)
            self._activate(sbx)
            self._record_audit(
                "lifecycle",
                agent_name,
                thread_key,
                f"{'Created' if created else ('Hydrated' if hydrated else 'Reattached')} local_dir sandbox '{sandbox_id}'.",
                {"sandboxId": sandbox_id, "profile": profile_name, "hydrated": str(hydrated)},
            )
            return sbx, lease, created, hydrated
        except Exception:
            if hooks_minted:
                revoke_quietly(hooks)
            raise

    @staticmethod
    def _reapply_readonly_seed_markers(
        root: Path, readonly_seeds: list[dict[str, Any]], virtual_workdir: str, mark_readonly: Callable[[Path], None]
    ) -> None:
        for seed in readonly_seeds:
            dest = resolve_jailed_path(root, str(seed.get("dest", "/workspace")), virtual_workdir)
            for item in dest.rglob("*") if dest.is_dir() else [dest]:
                if item.is_file():
                    mark_readonly(item)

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
        env = _build_local_env(workspace_root, profile_cfg, hooks, extra_env)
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
        sbx = self._get_active(agent_name, thread_key)
        if sbx is not None:
            return sbx.snapshot()
        lease = self._lease_store.load(agent_name, thread_key)
        workspace_dir, meta_dir = self._instance_dirs(agent_name, thread_key)
        if lease is None or not workspace_dir.is_dir():
            return lease
        return self._snapshot_workspace(lease, workspace_dir, meta_dir)

    def _snapshot_workspace(self, lease: SandboxLeaseRef, workspace_dir: Path, meta_dir: Path) -> SandboxLeaseRef:
        if self._archives_to_file_store:
            _write_archive_gen(meta_dir, self._store_archive(lease, create_tar_gz_from_dir(workspace_dir)))
        snap_id = f"snap_{datetime.now(timezone.utc).strftime('%Y%m%d%H%M%S')}_{uuid.uuid4().hex[:8]}"
        self._save_snapshotted(lease, snap_id)
        archive_id = lease.workspace_archive_file_id
        self._record_audit(
            "snapshot",
            lease.agent_name,
            lease.thread_key,
            f"Snapshotted sandbox '{lease.sandbox_id}' -> snapshot={snap_id}, archive={archive_id or 'none'}.",
            {"snapshotId": snap_id, "archiveFileId": archive_id or ""},
        )
        return lease

    def _destroy_backend(self, lease: SandboxLeaseRef, purge_workspace: bool) -> None:
        if purge_workspace:
            force_rmtree(self._instance_dirs(lease.agent_name, lease.thread_key)[0].parent)

    def reap_idle(
        self,
        idle_ttl_sec: float,
        snapshot_on_idle: bool,
        is_turn_active: Callable[[str, str], bool] | None = None,
    ) -> int:
        return self._reap_local_handles(idle_ttl_sec, snapshot_on_idle, is_turn_active, lambda _active: None)

    def list_workspace_files(self, agent_name: str, thread_key: str, relative_path: str = ".") -> list[SandboxFileEntry] | None:
        workspace_dir, meta_dir = self._instance_dirs(agent_name, thread_key)
        if self._get_active(agent_name, thread_key) is None and workspace_dir.is_dir():
            return list_directory_entries(workspace_dir, relative_path, readonly_rel_paths=_load_readonly_set(meta_dir))
        return super().list_workspace_files(agent_name, thread_key, relative_path)

    def read_workspace_file(
        self, agent_name: str, thread_key: str, relative_path: str, max_bytes: int = 256 * 1024
    ) -> tuple[bytes, str] | None:
        workspace_dir, _ = self._instance_dirs(agent_name, thread_key)
        if self._get_active(agent_name, thread_key) is None and workspace_dir.is_dir():
            return read_directory_preview(workspace_dir, relative_path, max_bytes)
        return super().read_workspace_file(agent_name, thread_key, relative_path, max_bytes)
