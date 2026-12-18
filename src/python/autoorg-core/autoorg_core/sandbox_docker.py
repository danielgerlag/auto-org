"""Cross-OS portable OCI container sandbox provider (Docker Desktop, Podman, OrbStack, Linux Docker Engine)."""
from __future__ import annotations

import base64
from collections import deque
from datetime import datetime, timezone
import json
from pathlib import Path
import shutil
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
    resolve_jailed_posix_path,
    resolve_path,
    safe_token,
    utc_now_iso,
)
from .sandbox_local import list_directory_entries


def _resolve_container_path(workdir: str, relative_path: str) -> str:
    return resolve_jailed_posix_path(workdir, relative_path)[0]


class DockerSandbox:
    def __init__(
        self,
        provider: DockerSandboxProvider,
        profile_cfg: dict[str, Any],
        container_name: str,
        volume_name: str,
        workdir: str,
        readonly_set: set[str],
        ro_mount_rels: set[str],
        lease: SandboxLeaseRef,
        hooks: SandboxRuntimeHooks | None,
    ) -> None:
        self._provider = provider
        self._profile = profile_cfg
        self._container = container_name
        self._volume = volume_name
        self.workdir = workdir
        self._readonly = readonly_set
        self._ro_mount_rels = ro_mount_rels
        self.current_lease = lease
        self._hooks = hooks

        self.agent_name = lease.agent_name
        self.thread_key = lease.thread_key
        self.profile_name = lease.profile_name
        self.backend = lease.backend
        self.sandbox_id = lease.sandbox_id

    def revoke_hooks(self) -> None:
        h = self._hooks
        self._hooks = None
        if h is not None:
            try:
                h.revoke()
            except Exception:
                pass

    def _check_readonly(self, relative_path: str, check_descendants: bool = False) -> None:
        _, rel = resolve_jailed_posix_path(self.workdir, relative_path)
        if rel in self._readonly:
            raise SandboxError("READ_ONLY_VIOLATION", f"Path '{relative_path}' is read-only.")
        if check_descendants:
            prefix = "" if rel == "." else rel + "/"
            if any((not prefix) or ro.startswith(prefix) for ro in self._readonly):
                raise SandboxError("READ_ONLY_VIOLATION", f"Directory '{relative_path}' contains read-only files.")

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
    ) -> SandboxExecResult:
        exec_dir = _resolve_container_path(self.workdir, working_directory) if working_directory else self.workdir
        args = ["exec", "-w", exec_dir]
        hook_keys: set[str] = set()
        if self._hooks is not None:
            for k, v in self._hooks.container_env.items():
                hook_keys.add(k.lower())
                args.extend(["-e", f"{k}={v}"])
        for k, v in (extra_env or {}).items():
            if k.lower() not in hook_keys:
                args.extend(["-e", f"{k}={v}"])
        shell_cmd = (
            f'export PATH="${{AORG_TOOLS_PATH_PREFIX}}:$PATH"; {command}'
            if bool(self._profile.get("persist_user_toolchains", True))
            else command
        )
        args.extend([self._container, "sh", "-c", shell_cmd])
        res = self._provider._run_cli(args, timeout_sec=timeout_sec)
        self._provider._record_audit(
            "exec",
            self.agent_name,
            self.thread_key,
            f"docker exec exit={res.exit_code} ({res.duration_ms}ms): {command[:120]}",
            {"exitCode": str(res.exit_code), "durationMs": str(res.duration_ms)},
        )
        self._touch()
        return res

    def list_files(self, relative_path: str = ".") -> list[SandboxFileEntry]:
        cpath = _resolve_container_path(self.workdir, relative_path)
        script = (
            'd="$1"; w=$(cd "$2" && pwd -P)\n'
            '[ -d "$d" ] || { echo "NOT_FOUND" >&2; exit 44; }\n'
            'rp=$(cd "$d" 2>/dev/null && pwd -P) || exit 45\n'
            'case "$rp" in "$w"|"$w"/*) ;; *) exit 45 ;; esac\n'
            'for p in "$d"/* "$d"/.[!.]* "$d"/..?*; do\n'
            '  [ -e "$p" ] || continue\n'
            '  rel="${p#$w/}"\n'
            '  [ -d "$p" ] && t=d || t=f\n'
            '  sz=$(wc -c < "$p" 2>/dev/null || echo 0)\n'
            '  printf "%s\\t%s\\t%s\\n" "$t" "$sz" "$rel"\n'
            'done\n'
        )
        res = self._provider._run_cli(
            ["exec", self._container, "sh", "-c", script, "_", cpath, self.workdir.rstrip("/")], timeout_sec=15
        )
        if res.exit_code == 44:
            raise SandboxError("NOT_FOUND", f"Directory '{relative_path}' not found.")
        if res.exit_code == 45:
            raise SandboxError("PATH_JAIL_VIOLATION", f"Directory '{relative_path}' escapes workspace via symlink.")
        if res.exit_code != 0:
            raise SandboxError("PROVIDER_ERROR", f"list_files failed: {res.stderr}")
        now = utc_now_iso()
        out: list[SandboxFileEntry] = []
        for line in res.stdout.splitlines():
            parts = line.split("\t")
            if len(parts) < 3:
                continue
            is_dir = parts[0] == "d"
            try:
                sz = int(parts[1].strip())
            except ValueError:
                sz = 0
            rel = parts[2].strip()
            if rel == ".aorg-archive-gen":
                continue
            out.append(SandboxFileEntry(rel, is_dir, 0 if is_dir else sz, now, rel in self._readonly))
        return sorted(out, key=lambda e: e.path)

    def read_file_bytes(self, relative_path: str, max_bytes: int = 10 * 1024 * 1024) -> bytes:
        cpath = _resolve_container_path(self.workdir, relative_path)
        script = (
            'f="$1"; w=$(cd "$2" && pwd -P); maxb="$3"\n'
            '[ ! -L "$f" ] || exit 45\n'
            '[ -f "$f" ] || exit 44\n'
            'rp=$(readlink -f "$f" 2>/dev/null) || exit 45\n'
            'case "$rp" in "$w"/*) ;; *) exit 45 ;; esac\n'
            'sz=$(wc -c < "$f")\n'
            '[ "$sz" -le "$maxb" ] || exit 47\n'
            'base64 "$f" | tr -d "\\n"\n'
        )
        res = self._provider._run_cli(
            ["exec", self._container, "sh", "-c", script, "_", cpath, self.workdir.rstrip("/"), str(max_bytes)],
            timeout_sec=30,
        )
        if res.exit_code == 44:
            raise SandboxError("NOT_FOUND", f"File '{relative_path}' not found.")
        if res.exit_code == 45:
            raise SandboxError("PATH_JAIL_VIOLATION", f"Symlink or path-jail escape denied for '{relative_path}'.")
        if res.exit_code == 47:
            raise SandboxError("PROVIDER_ERROR", f"File '{relative_path}' exceeds max {max_bytes} bytes.")
        if res.exit_code != 0:
            raise SandboxError("PROVIDER_ERROR", f"read_file failed: {res.stderr}")
        return base64.b64decode(res.stdout.strip())

    def read_file_text(self, relative_path: str, max_bytes: int = 2 * 1024 * 1024) -> str:
        return self.read_file_bytes(relative_path, max_bytes).decode("utf-8", errors="replace")

    def write_file_bytes(self, relative_path: str, data: bytes) -> None:
        self._check_readonly(relative_path)
        cpath = _resolve_container_path(self.workdir, relative_path)
        script = (
            'f="$1"; w=$(cd "$2" && pwd -P)\n'
            '[ ! -L "$f" ] || exit 45\n'
            'anc=$(dirname "$f")\n'
            'while [ ! -e "$anc" ] && [ "$anc" != "/" ]; do anc=$(dirname "$anc"); done\n'
            '[ ! -L "$anc" ] || exit 45\n'
            'rp=$(cd "$anc" 2>/dev/null && pwd -P) || exit 45\n'
            'case "$rp" in "$w"|"$w"/*) ;; *) exit 45 ;; esac\n'
            'if [ -e "$f" ] && [ ! -w "$f" ]; then exit 46; fi\n'
            'mkdir -p "$(dirname "$f")" && cat > "$f"\n'
        )
        res = self._provider._run_cli(
            ["exec", "-i", self._container, "sh", "-c", script, "_", cpath, self.workdir.rstrip("/")],
            timeout_sec=30,
            stdin_bytes=data,
        )
        if res.exit_code == 45:
            raise SandboxError("PATH_JAIL_VIOLATION", f"Symlink write denied for '{relative_path}'.")
        if res.exit_code == 46:
            raise SandboxError("READ_ONLY_VIOLATION", f"Path '{relative_path}' is read-only.")
        if res.exit_code != 0:
            raise SandboxError("PROVIDER_ERROR", f"write_file failed: {res.stderr}")
        self._touch()

    def write_file_text(self, relative_path: str, content: str) -> None:
        self.write_file_bytes(relative_path, content.encode("utf-8"))

    def edit_file(self, relative_path: str, old_text: str, new_text: str) -> bool:
        self._check_readonly(relative_path)
        text = self.read_file_text(relative_path)
        idx = text.find(old_text)
        if idx < 0:
            return False
        self.write_file_text(relative_path, text[:idx] + new_text + text[idx + len(old_text) :])
        return True

    def delete_file(self, relative_path: str) -> bool:
        self._check_readonly(relative_path, check_descendants=True)
        cpath = _resolve_container_path(self.workdir, relative_path)
        if cpath.rstrip("/") == self.workdir.rstrip("/"):
            raise SandboxError("PATH_JAIL_VIOLATION", "Cannot delete workspace root.")
        script = (
            'f="$1"; w=$(cd "$2" && pwd -P)\n'
            '[ -e "$f" ] || [ -L "$f" ] || exit 44\n'
            'anc=$(dirname "$f")\n'
            'rp=$(cd "$anc" 2>/dev/null && pwd -P) || exit 45\n'
            'case "$rp" in "$w"|"$w"/*) ;; *) exit 45 ;; esac\n'
            'rm -rf "$f"\n'
        )
        res = self._provider._run_cli(
            ["exec", self._container, "sh", "-c", script, "_", cpath, self.workdir.rstrip("/")], timeout_sec=15
        )
        if res.exit_code == 44:
            return False
        if res.exit_code == 45:
            raise SandboxError("PATH_JAIL_VIOLATION", f"Delete path '{relative_path}' escapes workspace via symlink.")
        if res.exit_code != 0:
            raise SandboxError("PROVIDER_ERROR", f"delete_file failed: {res.stderr}")
        self._touch()
        return True

    def export_workspace_tar_gz(self) -> bytes:
        return self._provider._export_tar_gz(self._container, self.workdir, self._ro_mount_rels)

    def import_workspace_tar_gz(self, data: bytes) -> None:
        self._provider._import_tar_gz(self._container, self.workdir, data)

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
            self._provider._write_archive_gen(self._container, self.workdir, archive_id)

        snap_id = self.current_lease.snapshot_id
        if bool(self._provider._cfg.get("snapshot_on_idle", True)):
            tag = f"aorg-sbx-snap:{self.sandbox_id}-{datetime.now(timezone.utc).strftime('%Y%m%d%H%M%S')}"
            commit_res = self._provider._run_cli(["commit", self._container, tag], timeout_sec=60)
            if commit_res.exit_code == 0:
                snap_id = tag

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
            f"Snapshotted Docker sandbox '{self._container}' -> image={snap_id or 'none'}, archive={archive_id or 'none'}.",
            {"snapshotId": snap_id or "", "archiveFileId": archive_id or ""},
        )
        return self.current_lease

    def destroy(self, purge_workspace: bool = False) -> None:
        self.revoke_hooks()
        self._provider._run_cli(["rm", "-f", self._container], timeout_sec=20)
        if purge_workspace:
            self._provider._run_cli(["volume", "rm", "-f", self._volume], timeout_sec=15)
            self._provider._lease_store.delete(self.agent_name, self.thread_key)
        else:
            self.current_lease.state = "terminated"
            self.current_lease.last_active_utc = utc_now_iso()
            self._provider._lease_store.save(self.current_lease)
        self._provider._record_audit(
            "lifecycle", self.agent_name, self.thread_key, f"Destroyed Docker sandbox '{self._container}' (purge={purge_workspace})."
        )


class DockerSandboxProvider:
    backend_name = "docker"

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
        self._cli = str(sandboxes_cfg.get("container_cli") or "docker").strip()
        self.backend_description = f"docker ({self._cli})"
        self._active: dict[tuple[str, str], DockerSandbox] = {}
        self._audit: deque[SandboxAuditEvent] = deque(maxlen=1000)
        self._lock = threading.Lock()
        self._build_lock = threading.Lock()

    def _record_audit(self, kind: str, agent_name: str, thread_key: str, summary: str, attrs: dict[str, str] | None = None) -> None:
        ev = SandboxAuditEvent(utc_now_iso(), kind, agent_name, thread_key, summary, attrs or {})
        with self._lock:
            self._audit.append(ev)
        if self._on_audit_event is not None:
            self._on_audit_event(ev)

    def _run_cli(self, args: list[str], timeout_sec: int = 60, stdin_bytes: bytes | None = None) -> SandboxExecResult:
        t0 = time.monotonic()
        try:
            cp = subprocess.run(
                [self._cli, *args],
                input=stdin_bytes,
                capture_output=True,
                timeout=max(1, min(int(timeout_sec), 600)),
            )
            return SandboxExecResult(
                cp.returncode,
                cp.stdout.decode("utf-8", errors="replace"),
                cp.stderr.decode("utf-8", errors="replace"),
                int((time.monotonic() - t0) * 1000),
                False,
            )
        except subprocess.TimeoutExpired:
            return SandboxExecResult(-1, "", f"Container CLI timed out after {timeout_sec}s.", int((time.monotonic() - t0) * 1000), True)

    def _run_cli_or_raise(self, args: list[str], action: str, timeout_sec: int = 60) -> SandboxExecResult:
        r = self._run_cli(args, timeout_sec=timeout_sec)
        if r.exit_code != 0:
            raise SandboxError("PROVIDER_ERROR", f"Failed to {action} (exit={r.exit_code}): {r.stderr.strip()}")
        return r

    def _image_exists(self, tag: str) -> bool:
        return self._run_cli(["image", "inspect", tag], timeout_sec=15).exit_code == 0

    def _resolve_image_and_devcontainer(self, profile_cfg: dict[str, Any]) -> tuple[str, str | None]:
        image = profile_cfg.get("image")
        post_create = None
        dc = profile_cfg.get("devcontainer")
        if dc:
            dc_path = resolve_path(str(dc), self._base_dir)
            if dc_path.is_file():
                data = json.loads(dc_path.read_text(encoding="utf-8"))
                if not image and isinstance(data.get("image"), str):
                    image = data["image"]
                pc = data.get("postCreateCommand")
                if isinstance(pc, str):
                    post_create = pc
                elif isinstance(pc, list):
                    post_create = " ".join(str(x) for x in pc if x)
        return str(image or "python:3.12-slim").strip(), post_create

    def _ensure_profile_image(self, profile_cfg: dict[str, Any], profile_hash: str) -> str:
        base_img, post_create = self._resolve_image_and_devcontainer(profile_cfg)
        setup_script = profile_cfg.get("setup_script")
        if not setup_script and not post_create:
            return base_img
        cached_tag = f"aorg-sbx-profile:{profile_hash[:12]}"
        if self._image_exists(cached_tag):
            return cached_tag
        with self._build_lock:
            if self._image_exists(cached_tag):
                return cached_tag
            builder = f"aorg-sbx-bake-{profile_hash[:12]}-{uuid.uuid4().hex[:6]}"
            try:
                cmds: list[str] = []
                if post_create:
                    cmds.append(post_create)
                if setup_script:
                    sp = resolve_path(str(setup_script), self._base_dir)
                    cmds.append(sp.read_text(encoding="utf-8") if sp.is_file() else str(setup_script))
                b64 = base64.b64encode("\n".join(cmds).encode("utf-8")).decode("ascii")
                self._run_cli_or_raise(
                    ["run", "--name", builder, base_img, "sh", "-ec", f"echo '{b64}' | base64 -d | sh -e"],
                    "bake sandbox profile image",
                    timeout_sec=300,
                )
                self._run_cli_or_raise(["commit", builder, cached_tag], "commit sandbox profile image", timeout_sec=60)
                return cached_tag
            finally:
                self._run_cli(["rm", "-f", builder], timeout_sec=15)

    def _export_tar_gz(self, container: str, workdir: str, exclude_rels: set[str] | None = None) -> bytes:
        cmd = [self._cli, "exec", container, "tar", "-czf", "-", "--exclude=./.aorg-archive-gen"]
        for rel in sorted(exclude_rels or ()):
            cmd.append(f"--exclude=./{rel}")
        cmd.extend(["-C", workdir, "."])
        cp = subprocess.run(cmd, capture_output=True, timeout=120)
        if cp.returncode != 0:
            raise SandboxError("PROVIDER_ERROR", f"tar export failed: {cp.stderr.decode('utf-8', errors='replace')}")
        return cp.stdout

    def _import_tar_gz(self, container: str, workdir: str, data: bytes) -> None:
        cp = subprocess.run(
            [self._cli, "exec", "-i", container, "tar", "-xzf", "-", "-C", workdir],
            input=data,
            capture_output=True,
            timeout=120,
        )
        if cp.returncode != 0:
            raise SandboxError("PROVIDER_ERROR", f"tar import failed: {cp.stderr.decode('utf-8', errors='replace')}")

    def _resolve_ro_bind_mounts(self, profile_cfg: dict[str, Any], workdir: str) -> list[tuple[Path, str, str]]:
        mounts: list[tuple[Path, str, str]] = []
        for sf in profile_cfg.get("seed_files") or []:
            if not isinstance(sf, dict) or not bool(sf.get("readonly", False)) or not sf.get("src"):
                continue
            sp = resolve_path(str(sf["src"]), self._base_dir)
            if not sp.exists():
                continue
            dest_abs, dest_rel = resolve_jailed_posix_path(workdir, str(sf.get("dest", "/workspace")))
            if dest_rel == ".":
                continue
            mounts.append((sp, dest_abs, dest_rel))
        return mounts

    def _collect_ro_mount_rels(self, profile_cfg: dict[str, Any], workdir: str, readonly_set: set[str]) -> set[str]:
        rels: set[str] = set()
        for sp, _, dest_rel in self._resolve_ro_bind_mounts(profile_cfg, workdir):
            rels.add(dest_rel)
            readonly_set.add(dest_rel)
            if sp.is_dir():
                for item in sp.rglob("*"):
                    if item.is_file():
                        readonly_set.add(f"{dest_rel}/{item.relative_to(sp).as_posix()}")
        return rels

    def _read_archive_gen(self, container: str, workdir: str) -> str | None:
        r = self._run_cli(["exec", container, "sh", "-c", 'cat "$1/.aorg-archive-gen" 2>/dev/null || true', "_", workdir.rstrip("/")], timeout_sec=10)
        v = r.stdout.strip()
        return v or None

    def _write_archive_gen(self, container: str, workdir: str, archive_id: str) -> None:
        self._run_cli(["exec", container, "sh", "-c", 'printf "%s" "$2" > "$1/.aorg-archive-gen"', "_", workdir.rstrip("/"), archive_id], timeout_sec=10)

    def _clear_workspace_for_hydration(self, container: str, workdir: str, ro_mount_rels: set[str]) -> None:
        script = (
            'w="$1"; shift; for p in "$w"/* "$w"/.[!.]* "$w"/..?*; do '
            '[ -e "$p" ] || [ -L "$p" ] || continue; rel="${p#$w/}"; skip=0; '
            'for r in "$@"; do case "$rel" in "$r"|"$r"/*) skip=1 ;; esac; done; '
            '[ "$skip" -eq 0 ] && rm -rf "$p" 2>/dev/null || true; done'
        )
        self._run_cli(["exec", container, "sh", "-c", script, "_", workdir.rstrip("/"), *sorted(ro_mount_rels)], timeout_sec=30)

    def _seed_files(self, container: str, workdir: str, profile_cfg: dict[str, Any], readonly_set: set[str]) -> None:
        with tempfile.TemporaryDirectory() as td:
            staging = Path(td)
            any_copied = False
            for sf in profile_cfg.get("seed_files") or []:
                if not isinstance(sf, dict):
                    continue
                is_ro = bool(sf.get("readonly", False))
                # Host readonly seeds are kernel-enforced via `-v <src>:<dest>:ro` bind mounts.
                if is_ro and sf.get("src"):
                    continue
                dest = resolve_jailed_path(staging, str(sf.get("dest", "/workspace")), workdir)
                src = sf.get("src")
                if src:
                    sp = resolve_path(str(src), self._base_dir)
                    if sp.is_dir():
                        dest.mkdir(parents=True, exist_ok=True)
                        for item in sp.rglob("*"):
                            if not item.is_file():
                                continue
                            out = resolve_jailed_path(staging, (dest.relative_to(staging) / item.relative_to(sp)).as_posix(), workdir)
                            out.parent.mkdir(parents=True, exist_ok=True)
                            shutil.copy2(item, out)
                            any_copied = True
                    elif sp.is_file():
                        out = dest / sp.name if dest.is_dir() else dest
                        out.parent.mkdir(parents=True, exist_ok=True)
                        shutil.copy2(sp, out)
                        any_copied = True
                elif sf.get("file_store_scope") and sf.get("file_id") and self._file_store is not None:
                    loaded = self._file_store.read_bytes(str(sf["file_store_scope"]), str(sf["file_id"]))
                    if loaded is not None:
                        desc, data = loaded
                        out = dest / (desc.filename or desc.id) if dest.is_dir() else dest
                        out.parent.mkdir(parents=True, exist_ok=True)
                        out.write_bytes(data)
                        any_copied = True
                        if is_ro:
                            readonly_set.add(out.relative_to(staging).as_posix())
            if any_copied:
                self._import_tar_gz(container, workdir, create_tar_gz_from_dir(staging))

    def acquire(
        self, agent_name: str, thread_key: str, profile_name: str, profile_cfg: dict[str, Any]
    ) -> tuple[DockerSandbox, SandboxLeaseRef, bool, bool]:
        now = utc_now_iso()
        profile_hash = compute_profile_hash(profile_cfg, self._base_dir)
        existing = self._lease_store.load(agent_name, thread_key)
        sandbox_id = existing.sandbox_id if existing is not None else compute_sandbox_id(self.backend_name, agent_name, thread_key, self._org_scope)
        container = sandbox_id
        volume = f"aorg-ws-{sandbox_id[len('aorg-sbx-'):]}"
        workdir = str(profile_cfg.get("workdir") or "/workspace")

        created = existing is None
        hydrated = False
        migration_count = existing.migration_count if existing is not None else 0

        image = self._ensure_profile_image(profile_cfg, profile_hash)
        hooks = self._attach_hooks(profile_cfg, agent_name, thread_key) if self._attach_hooks else None
        try:
            inspect = self._run_cli(["inspect", "-f", "{{.State.Running}}", container], timeout_sec=15)
            exists = inspect.exit_code == 0
            running = exists and inspect.stdout.strip().lower() == "true"

            if exists and not running:
                if self._run_cli(["start", container], timeout_sec=30).exit_code != 0:
                    self._run_cli(["rm", "-f", container], timeout_sec=15)
                    exists = False

            readonly_set: set[str] = set()
            if existing and existing.metadata.get("readonlyPaths"):
                try:
                    readonly_set.update(json.loads(existing.metadata["readonlyPaths"]))
                except Exception:
                    pass
            ro_mount_rels = self._collect_ro_mount_rels(profile_cfg, workdir, readonly_set)
            vol_existed = False

            if not exists:
                vol_existed = self._run_cli(["volume", "inspect", volume], timeout_sec=15).exit_code == 0
                if not vol_existed:
                    self._run_cli_or_raise(["volume", "create", volume], "create sandbox volume", timeout_sec=15)

                run_img = (
                    existing.snapshot_id
                    if (existing and existing.snapshot_id and self._image_exists(existing.snapshot_id))
                    else image
                )
                cpu = float(profile_cfg.get("cpu", 2.0))
                mem_mb = int(profile_cfg.get("memory_mb", 2048))
                egress = str(profile_cfg.get("egress", "deny_all")).strip().lower()

                args = [
                    "run", "-d",
                    "--name", container,
                    "--label", "autoorg.sandbox=true",
                    "--label", f"autoorg.agent={agent_name}",
                    "--label", f"autoorg.thread={thread_key}",
                    "--label", f"autoorg.profile={profile_name}",
                    "--cap-drop=ALL",
                    "--security-opt=no-new-privileges",
                    "--pids-limit=256",
                    f"--cpus={cpu}",
                    f"--memory={mem_mb}m",
                    "-v", f"{volume}:{workdir}",
                    "-w", workdir,
                ]
                for host_src, dest_abs, _ in self._resolve_ro_bind_mounts(profile_cfg, workdir):
                    args.extend(["-v", f"{host_src}:{dest_abs}:ro"])

                if egress == "deny_all":
                    args.append("--network=none")
                elif egress == "proxy_only":
                    internal_net = self._ensure_internal_network_or_raise()
                    args.append(f"--network={internal_net}")
                if hooks is not None and egress != "deny_all":
                    args.append("--add-host=host.docker.internal:host-gateway")

                if bool(profile_cfg.get("persist_user_toolchains", True)):
                    for ek, ev in build_workspace_toolchain_env(workdir, is_windows=False).items():
                        args.extend(["-e", f"{ek}={ev}"])

                secret_names = {
                    str(c["secret_env"]) for c in (profile_cfg.get("credentials") or [])
                    if isinstance(c, dict) and c.get("secret_env")
                }
                for ek, ev in (profile_cfg.get("env") or {}).items():
                    if str(ek) not in secret_names:
                        args.extend(["-e", f"{ek}={ev}"])
                if hooks is not None:
                    for ek, ev in hooks.container_env.items():
                        args.extend(["-e", f"{ek}={ev}"])

                args.extend([run_img, "sh", "-c", 'mkdir -p "$PWD" && trap "exit 0" TERM INT; while :; do sleep 3600 & wait $!; done'])
                self._run_cli_or_raise(args, "start sandbox container", timeout_sec=60)

            # A -> B -> A reconciliation: compare container's archive generation against the durable lease!
            if existing and existing.workspace_archive_file_id and self._file_store is not None:
                local_gen = self._read_archive_gen(container, workdir)
                if local_gen != existing.workspace_archive_file_id:
                    scope = existing.workspace_archive_scope or archive_scope(agent_name, self._org_scope)
                    loaded = self._file_store.read_bytes(scope, existing.workspace_archive_file_id)
                    if loaded is not None:
                        self._clear_workspace_for_hydration(container, workdir, ro_mount_rels)
                        self._import_tar_gz(container, workdir, loaded[1])
                        self._write_archive_gen(container, workdir, existing.workspace_archive_file_id)
                        hydrated = True
                        if existing.host_node != self._host_node:
                            migration_count += 1
                        self._record_audit(
                            "hydrate",
                            agent_name,
                            thread_key,
                            f"Hydrated Docker sandbox '{container}' from archive '{existing.workspace_archive_file_id}' (migrations={migration_count}).",
                            {"archiveFileId": existing.workspace_archive_file_id, "fromNode": existing.host_node},
                        )

            if not exists and (created or not vol_existed) and not hydrated and profile_cfg.get("seed_files"):
                self._seed_files(container, workdir, profile_cfg, readonly_set)

            meta = {"container": container, "volume": volume, "image": image}
            if readonly_set:
                meta["readonlyPaths"] = json.dumps(sorted(readonly_set))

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
                metadata=meta,
            )
            self._lease_store.save(lease)
            sbx = DockerSandbox(self, profile_cfg, container, volume, workdir, readonly_set, ro_mount_rels, lease, hooks)
            with self._lock:
                prev = self._active.get((agent_name, thread_key))
                if prev is not None:
                    prev.revoke_hooks()
                self._active[(agent_name, thread_key)] = sbx
            self._record_audit(
                "lifecycle",
                agent_name,
                thread_key,
                f"{'Created' if created else ('Hydrated' if hydrated else 'Reattached')} Docker sandbox '{container}'.",
                {"container": container, "image": image, "hydrated": str(hydrated)},
            )
            return sbx, lease, created, hydrated
        except Exception:
            if hooks is not None:
                try:
                    hooks.revoke()
                except Exception:
                    pass
            raise

    def _ensure_internal_network_or_raise(self) -> str:
        net = "aorg-sbx-internal"
        if self._run_cli(["network", "inspect", net], timeout_sec=10).exit_code == 0:
            return net
        create = self._run_cli(["network", "create", "--internal", net], timeout_sec=15)
        if create.exit_code == 0:
            return net
        if self._run_cli(["network", "inspect", net], timeout_sec=10).exit_code == 0:
            return net
        raise SandboxError(
            "PROVIDER_ERROR",
            f"Failed to create or inspect isolated Docker internal network '{net}'; refusing to fall back to default bridge for egress='proxy_only'. Detail: {create.stderr.strip()}",
        )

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
                self._run_cli(["stop", "-t", "5", sbx.sandbox_id], timeout_sec=15)
                sbx.revoke_hooks()
                with self._lock:
                    self._active.pop((ag, tk), None)
                reaped += 1
        return reaped

    def snapshot(self, agent_name: str, thread_key: str) -> SandboxLeaseRef | None:
        with self._lock:
            sbx = self._active.get((agent_name, thread_key))
        return sbx.snapshot() if sbx is not None else self._lease_store.load(agent_name, thread_key)

    def destroy(self, agent_name: str, thread_key: str, purge_workspace: bool = False) -> bool:
        with self._lock:
            sbx = self._active.pop((agent_name, thread_key), None)
        if sbx is not None:
            sbx.destroy(purge_workspace=purge_workspace)
            return True
        existing = self._lease_store.load(agent_name, thread_key)
        if existing is None:
            return False
        self._run_cli(["rm", "-f", existing.sandbox_id], timeout_sec=20)
        if purge_workspace:
            vol = existing.metadata.get("volume") or f"aorg-ws-{existing.sandbox_id[len('aorg-sbx-'):]}"
            self._run_cli(["volume", "rm", "-f", vol], timeout_sec=15)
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

    def close(self) -> None:
        with self._lock:
            for sbx in self._active.values():
                sbx.revoke_hooks()
            self._active.clear()
