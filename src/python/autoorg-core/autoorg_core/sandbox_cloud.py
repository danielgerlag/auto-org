"""Cloud & cluster sandbox providers for Python: k8s_agent_sandbox, aca_sandbox, daytona, and e2b."""
from __future__ import annotations

import base64
from collections import deque
from datetime import datetime, timezone
import io
import json
import os
from pathlib import Path
import shlex
import subprocess
import tarfile
import time
from typing import Any, Callable
from urllib.error import HTTPError
from urllib.parse import quote
from urllib.request import Request, urlopen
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
    resolve_jailed_posix_path,
    resolve_path,
    safe_token,
    utc_now_iso,
)


def _http_json(method: str, url: str, payload: dict[str, Any] | None = None, headers: dict[str, str] | None = None) -> dict[str, Any]:
    hdrs = dict(headers or {})
    data = None
    if payload is not None:
        data = json.dumps(payload).encode("utf-8")
        hdrs.setdefault("Content-Type", "application/json")
    req = Request(url, data=data, headers=hdrs, method=method)
    with urlopen(req, timeout=120) as resp:
        raw = resp.read().decode("utf-8")
        return json.loads(raw) if raw.strip().startswith("{") else {"raw": raw}


def _jailed_list_cmd(workdir: str, target: str) -> str:
    return (
        f"w=$(cd {shlex.quote(workdir)} && pwd -P); d={shlex.quote(target)}; "
        '[ -d "$d" ] || exit 44; rp=$(cd "$d" 2>/dev/null && pwd -P) || exit 45; '
        'case "$rp" in "$w"|"$w"/*) ;; *) exit 45 ;; esac; '
        'for p in "$d"/* "$d"/.[!.]* "$d"/..?*; do '
        '[ -e "$p" ] || continue; rel="${p#$w/}"; [ "$rel" = ".aorg-archive-gen" ] && continue; '
        '[ -d "$p" ] && t=d || t=f; sz=$(wc -c < "$p" 2>/dev/null || echo 0); '
        'printf "%s\\t%s\\t%s\\n" "$t" "$sz" "$rel"; done'
    )


def _parse_list_output(stdout: str, readonly_set: set[str]) -> list[SandboxFileEntry]:
    now = utc_now_iso()
    out: list[SandboxFileEntry] = []
    for line in stdout.splitlines():
        parts = line.split("\t")
        if len(parts) < 3:
            continue
        is_dir = parts[0] == "d"
        try:
            sz = int(parts[1].strip())
        except ValueError:
            sz = 0
        rel = parts[2].strip()
        if not rel or rel == ".aorg-archive-gen":
            continue
        out.append(SandboxFileEntry(rel, is_dir, 0 if is_dir else sz, now, rel in readonly_set))
    return sorted(out, key=lambda e: e.path)


def _jailed_read_cmd(workdir: str, target: str, max_bytes: int) -> str:
    return (
        f"w=$(cd {shlex.quote(workdir)} && pwd -P); f={shlex.quote(target)}; "
        '[ ! -L "$f" ] || exit 45; [ -f "$f" ] || exit 44; '
        'rp=$(readlink -f "$f" 2>/dev/null) || exit 45; '
        'case "$rp" in "$w"/*) ;; *) exit 45 ;; esac; '
        f'sz=$(wc -c < "$f"); [ "$sz" -le {int(max_bytes)} ] || exit 47; '
        'base64 "$f" | tr -d "\\n"'
    )


def _jailed_write_cmd(workdir: str, target: str, b64_payload: str) -> str:
    return (
        f"w=$(cd {shlex.quote(workdir)} && pwd -P); f={shlex.quote(target)}; "
        '[ ! -L "$f" ] || exit 45; anc=$(dirname "$f"); '
        'while [ ! -e "$anc" ] && [ "$anc" != "/" ]; do anc=$(dirname "$anc"); done; '
        '[ ! -L "$anc" ] || exit 45; rp=$(cd "$anc" 2>/dev/null && pwd -P) || exit 45; '
        'case "$rp" in "$w"|"$w"/*) ;; *) exit 45 ;; esac; '
        f'mkdir -p "$(dirname "$f")" && printf "%s" {shlex.quote(b64_payload)} | base64 -d > "$f"'
    )


def _jailed_delete_cmd(workdir: str, target: str) -> str:
    return (
        f"w=$(cd {shlex.quote(workdir)} && pwd -P); f={shlex.quote(target)}; "
        '[ -e "$f" ] || [ -L "$f" ] || exit 44; anc=$(dirname "$f"); '
        'rp=$(cd "$anc" 2>/dev/null && pwd -P) || exit 45; '
        'case "$rp" in "$w"|"$w"/*) ;; *) exit 45 ;; esac; rm -rf "$f"'
    )


def _validate_cloud_egress(backend: str, cfg: dict[str, Any], profile_cfg: dict[str, Any]) -> None:
    egress = str(profile_cfg.get("egress", "deny_all")).strip().lower()
    if egress == "allow_all":
        return
    raw_enforced = cfg.get("egress_enforced", False)
    enforced = bool(raw_enforced) if isinstance(raw_enforced, bool) else str(raw_enforced).strip().lower() == "true"
    has_ext_proxy = bool(str(cfg.get("external_proxy_url") or "").strip())
    if not enforced and not (egress == "proxy_only" and has_ext_proxy):
        raise SandboxError(
            "PROVIDER_ERROR",
            f"Cloud sandbox backend '{backend}' cannot enforce profile egress='{egress}' without provider-side network policy. "
            "Configure provider NetworkPolicy/egress rules and set [sandboxes].egress_enforced = true "
            "(or supply external_proxy_url for proxy_only), or use egress='allow_all'.",
        )


def _build_merged_remote_env(
    profile_cfg: dict[str, Any],
    cfg: dict[str, Any],
    hooks: SandboxRuntimeHooks | None,
    extra_env: dict[str, str] | None,
) -> dict[str, str]:
    workdir = str(profile_cfg.get("workdir") or "/workspace")
    env: dict[str, str] = {}
    if bool(profile_cfg.get("persist_user_toolchains", True)):
        env.update(build_workspace_toolchain_env(workdir, is_windows=False))
    for k, v in (profile_cfg.get("env") or {}).items():
        env[str(k)] = str(v)
    if hooks is not None:
        env.update(hooks.container_env)
    ext_proxy = str(cfg.get("external_proxy_url") or "").strip()
    if ext_proxy:
        for pk in ("HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy"):
            env[pk] = ext_proxy
    for k, v in (extra_env or {}).items():
        env[str(k)] = str(v)
    for cred in profile_cfg.get("credentials") or []:
        if isinstance(cred, dict) and cred.get("secret_env"):
            env.pop(str(cred["secret_env"]), None)
    return env


def _check_not_readonly(workdir: str, relative_path: str, readonly_set: set[str], check_descendants: bool = False) -> None:
    _, rel = resolve_jailed_posix_path(workdir, relative_path)
    if rel in readonly_set:
        raise SandboxError("READ_ONLY_VIOLATION", f"Path '{relative_path}' is read-only.")
    if check_descendants:
        prefix = "" if rel == "." else rel + "/"
        if any((not prefix) or ro.startswith(prefix) for ro in readonly_set):
            raise SandboxError("READ_ONLY_VIOLATION", f"Directory '{relative_path}' contains read-only files.")


def _apply_seed_files_to_remote(
    sandbox: Any,
    base_dir: Path | None,
    file_store: FileStore | None,
    profile_cfg: dict[str, Any],
    readonly_set: set[str],
) -> None:
    workdir = str(profile_cfg.get("workdir") or "/workspace")
    for sf in profile_cfg.get("seed_files") or []:
        if not isinstance(sf, dict):
            continue
        _, dest_rel = resolve_jailed_posix_path(workdir, str(sf.get("dest", "/workspace")))
        is_ro = bool(sf.get("readonly", False))
        src = sf.get("src")
        if src:
            sp = resolve_path(str(src), base_dir)
            if sp.is_dir():
                for item in sorted(sp.rglob("*"), key=lambda x: x.as_posix()):
                    if not item.is_file():
                        continue
                    sub = item.relative_to(sp).as_posix()
                    rel_out = sub if dest_rel == "." else f"{dest_rel}/{sub}"
                    sandbox.write_file_bytes(rel_out, item.read_bytes())
                    if is_ro:
                        readonly_set.add(rel_out)
            elif sp.is_file():
                rel_out = sp.name if dest_rel == "." else dest_rel
                sandbox.write_file_bytes(rel_out, sp.read_bytes())
                if is_ro:
                    readonly_set.add(rel_out)
            else:
                raise SandboxError("NOT_FOUND", f"Seed source path '{src}' not found.")
        elif sf.get("file_store_scope") and sf.get("file_id"):
            if file_store is None:
                raise SandboxError("PROVIDER_ERROR", "Seed file references file_store_scope but no FileStore is configured.")
            loaded = file_store.read_bytes(str(sf["file_store_scope"]), str(sf["file_id"]))
            if loaded is None:
                raise SandboxError("NOT_FOUND", f"Seed file '{sf['file_id']}' not found in scope '{sf['file_store_scope']}'.")
            desc, data = loaded
            rel_out = (desc.filename or desc.id) if dest_rel == "." else dest_rel
            sandbox.write_file_bytes(rel_out, data)
            if is_ro:
                readonly_set.add(rel_out)


class _BaseRemoteSandbox:
    def __init__(self, provider: Any, profile_cfg: dict[str, Any], readonly_set: set[str], lease: SandboxLeaseRef, hooks: SandboxRuntimeHooks | None) -> None:
        self._provider = provider
        self._profile = profile_cfg
        self._readonly = readonly_set
        self.current_lease = lease
        self._hooks = hooks
        self.agent_name = lease.agent_name
        self.thread_key = lease.thread_key
        self.profile_name = lease.profile_name
        self.backend = lease.backend
        self.sandbox_id = lease.sandbox_id
        self.workdir = str(profile_cfg.get("workdir") or "/workspace")

    def revoke_hooks(self) -> None:
        h = self._hooks
        self._hooks = None
        if h is not None:
            try:
                h.revoke()
            except Exception:
                pass

    def list_files(self, relative_path: str = ".") -> list[SandboxFileEntry]:
        target, _ = resolve_jailed_posix_path(self.workdir, relative_path)
        res = self.exec(_jailed_list_cmd(self.workdir, target))
        if res.exit_code == 44:
            raise SandboxError("NOT_FOUND", f"Directory '{relative_path}' not found.")
        if res.exit_code == 45:
            raise SandboxError("PATH_JAIL_VIOLATION", f"Directory '{relative_path}' escapes workspace.")
        if res.exit_code != 0:
            raise SandboxError("PROVIDER_ERROR", res.stderr)
        return _parse_list_output(res.stdout, self._readonly)

    def read_file_bytes(self, relative_path: str, max_bytes: int = 10 * 1024 * 1024) -> bytes:
        target, _ = resolve_jailed_posix_path(self.workdir, relative_path)
        res = self.exec(_jailed_read_cmd(self.workdir, target, max_bytes))
        if res.exit_code == 44:
            raise SandboxError("NOT_FOUND", f"File '{relative_path}' not found.")
        if res.exit_code == 45:
            raise SandboxError("PATH_JAIL_VIOLATION", f"File '{relative_path}' escapes workspace.")
        if res.exit_code == 47:
            raise SandboxError("PROVIDER_ERROR", f"File '{relative_path}' exceeds max {max_bytes} bytes.")
        if res.exit_code != 0:
            raise SandboxError("PROVIDER_ERROR", res.stderr)
        return base64.b64decode(res.stdout.strip())

    def read_file_text(self, relative_path: str, max_bytes: int = 2 * 1024 * 1024) -> str:
        return self.read_file_bytes(relative_path, max_bytes).decode("utf-8", errors="replace")

    def write_file_bytes(self, relative_path: str, data: bytes) -> None:
        _check_not_readonly(self.workdir, relative_path, self._readonly)
        target, _ = resolve_jailed_posix_path(self.workdir, relative_path)
        b64 = base64.b64encode(data).decode("ascii")
        res = self.exec(_jailed_write_cmd(self.workdir, target, b64))
        if res.exit_code == 45:
            raise SandboxError("PATH_JAIL_VIOLATION", f"Write '{relative_path}' escapes workspace.")
        if res.exit_code != 0:
            raise SandboxError("PROVIDER_ERROR", res.stderr)

    def write_file_text(self, relative_path: str, content: str) -> None:
        self.write_file_bytes(relative_path, content.encode("utf-8"))

    def edit_file(self, relative_path: str, old_text: str, new_text: str) -> bool:
        _check_not_readonly(self.workdir, relative_path, self._readonly)
        cur = self.read_file_text(relative_path)
        idx = cur.find(old_text)
        if idx < 0:
            return False
        self.write_file_text(relative_path, cur[:idx] + new_text + cur[idx + len(old_text) :])
        return True

    def delete_file(self, relative_path: str) -> bool:
        _check_not_readonly(self.workdir, relative_path, self._readonly, check_descendants=True)
        target, rel = resolve_jailed_posix_path(self.workdir, relative_path)
        if rel == ".":
            raise SandboxError("PATH_JAIL_VIOLATION", "Cannot delete workspace root.")
        res = self.exec(_jailed_delete_cmd(self.workdir, target))
        if res.exit_code == 44:
            return False
        if res.exit_code == 45:
            raise SandboxError("PATH_JAIL_VIOLATION", f"Delete '{relative_path}' escapes workspace.")
        return res.exit_code == 0

    def export_workspace_tar_gz(self) -> bytes:
        res = self.exec(f'tar -czf - -C {shlex.quote(self.workdir)} . | base64 | tr -d "\\n"')
        if res.exit_code != 0:
            raise SandboxError("PROVIDER_ERROR", f"Export failed: {res.stderr}")
        return base64.b64decode(res.stdout.strip())

    def import_workspace_tar_gz(self, data: bytes) -> None:
        b64 = base64.b64encode(data).decode("ascii")
        res = self.exec(f'printf "%s" {shlex.quote(b64)} | base64 -d | tar -xzf - -C {shlex.quote(self.workdir)}')
        if res.exit_code != 0:
            raise SandboxError("PROVIDER_ERROR", f"Import failed: {res.stderr}")


class KubernetesAgentSandbox(_BaseRemoteSandbox):
    def __init__(self, provider: Any, profile_cfg: dict[str, Any], pod_name: str, readonly_set: set[str], lease: SandboxLeaseRef, hooks: SandboxRuntimeHooks | None) -> None:
        super().__init__(provider, profile_cfg, readonly_set, lease, hooks)
        self._pod_name = pod_name

    def exec(self, command: str, working_directory: str | None = None, timeout_sec: int = 60, extra_env: dict[str, str] | None = None) -> SandboxExecResult:
        t0 = time.monotonic()
        exec_dir = resolve_jailed_posix_path(self.workdir, working_directory)[0] if working_directory else self.workdir
        merged_env = _build_merged_remote_env(self._profile, self._provider._cfg, self._hooks, extra_env)
        ep = self._provider._api_endpoint
        if ep:
            hdrs = {"Authorization": f"Bearer {self._provider._api_token}"} if self._provider._api_token else {}
            r = _http_json(
                "POST",
                f"{ep.rstrip('/')}/sandboxes/{quote(self._pod_name, safe='')}/exec",
                {"command": command, "workdir": exec_dir, "timeoutSec": timeout_sec, "env": merged_env},
                hdrs,
            )
            return SandboxExecResult(int(r.get("exitCode", 0)), str(r.get("stdout", "")), str(r.get("stderr", "")), int((time.monotonic() - t0) * 1000))
        env_prefix = ""
        for ek, ev in merged_env.items():
            if ek and ek.isidentifier():
                env_prefix += f"export {ek}={shlex.quote(str(ev))}; "
        full_cmd = f"cd {shlex.quote(exec_dir)} && {env_prefix}{command}"
        cp = subprocess.run(
            [self._provider._kubectl, "exec", "-n", self._provider._namespace, self._pod_name, "--", "sh", "-c", full_cmd],
            capture_output=True, text=True, timeout=timeout_sec,
        )
        return SandboxExecResult(cp.returncode, cp.stdout, cp.stderr, int((time.monotonic() - t0) * 1000))

    def snapshot(self) -> SandboxLeaseRef:
        if self._provider._file_store is None:
            raise SandboxError("PROVIDER_ERROR", "K8s sandbox snapshot requires a configured [files] FileStore to archive workspace bytes.")
        tar = self.export_workspace_tar_gz()
        scope = archive_scope(self.agent_name, self._provider._org_scope)
        stored = self._provider._file_store.put_bytes(scope, tar, "application/gzip", f"{safe_token(self.thread_key)}.tar.gz")
        self.current_lease.workspace_archive_file_id = stored.id
        self.current_lease.workspace_archive_scope = scope
        self.current_lease.state = "snapshotted"
        self.current_lease.snapshot_id = stored.id
        self.current_lease.last_active_utc = utc_now_iso()
        self._provider._lease_store.save(self.current_lease)
        return self.current_lease

    def destroy(self, purge_workspace: bool = False) -> None:
        self.revoke_hooks()
        if self._provider._api_endpoint:
            hdrs = {"Authorization": f"Bearer {self._provider._api_token}"} if self._provider._api_token else {}
            _http_json("DELETE", f"{self._provider._api_endpoint.rstrip('/')}/sandboxes/claims/{quote(self.sandbox_id, safe='')}?purge={purge_workspace}", headers=hdrs)
        else:
            cp = subprocess.run(
                [self._provider._kubectl, "delete", "sandboxclaim", self.sandbox_id.lower(), "-n", self._provider._namespace, "--ignore-not-found=true"],
                capture_output=True, text=True, timeout=30,
            )
            if cp.returncode != 0:
                raise SandboxError("PROVIDER_ERROR", f"kubectl delete sandboxclaim failed: {cp.stderr.strip()}")
        if purge_workspace:
            self._provider._lease_store.delete(self.agent_name, self.thread_key)


class AcaOrRemoteSandbox(_BaseRemoteSandbox):
    def _aca_url(self, path_and_query: str) -> str:
        sep = "&" if "?" in path_and_query else "?"
        return f"{self._provider._endpoint.rstrip('/')}{path_and_query}{sep}api-version={quote(self._provider._api_version, safe='')}"

    def list_files(self, relative_path: str = ".") -> list[SandboxFileEntry]:
        if self.backend != "aca_sandbox":
            return super().list_files(relative_path)
        resolve_jailed_posix_path(self.workdir, relative_path)
        data = _http_json("GET", self._aca_url(f"/files?identifier={quote(self.sandbox_id, safe='')}"), headers=self._provider._headers())
        now = utc_now_iso()
        out: list[SandboxFileEntry] = []
        for item in data.get("value") or []:
            p = item.get("properties") if isinstance(item.get("properties"), dict) else item
            fn = str(p.get("filename") or "")
            out.append(SandboxFileEntry(fn, False, int(p.get("size") or 0), now, fn in self._readonly))
        return out

    def read_file_bytes(self, relative_path: str, max_bytes: int = 10 * 1024 * 1024) -> bytes:
        if self.backend != "aca_sandbox":
            return super().read_file_bytes(relative_path, max_bytes)
        _, rel = resolve_jailed_posix_path(self.workdir, relative_path)
        if rel == ".":
            raise SandboxError("PATH_JAIL_VIOLATION", "Cannot read workspace root as file.")
        req = Request(self._aca_url(f"/files/content/{quote(rel, safe='')}?identifier={quote(self.sandbox_id, safe='')}"), headers=self._provider._headers(), method="GET")
        try:
            with urlopen(req, timeout=120) as resp:
                data = resp.read(max_bytes + 1)
                if len(data) > max_bytes:
                    raise SandboxError("PROVIDER_ERROR", f"File '{relative_path}' exceeds max {max_bytes} bytes.")
                return data
        except HTTPError as err:
            if err.code == 404:
                raise SandboxError("NOT_FOUND", f"File '{relative_path}' not found.") from err
            raise

    def write_file_bytes(self, relative_path: str, data: bytes) -> None:
        if self.backend != "aca_sandbox":
            return super().write_file_bytes(relative_path, data)
        _check_not_readonly(self.workdir, relative_path, self._readonly)
        _, rel = resolve_jailed_posix_path(self.workdir, relative_path)
        if rel == ".":
            raise SandboxError("PATH_JAIL_VIOLATION", "Cannot write workspace root as file.")
        boundary = f"----AorgBoundary{uuid.uuid4().hex}"
        body = (
            f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="file"; filename="{rel}"\r\n'
            f"Content-Type: application/octet-stream\r\n\r\n"
        ).encode("utf-8") + data + f"\r\n--{boundary}--\r\n".encode("utf-8")
        hdrs = {**self._provider._headers(), "Content-Type": f"multipart/form-data; boundary={boundary}"}
        req = Request(self._aca_url(f"/files?identifier={quote(self.sandbox_id, safe='')}"), data=body, headers=hdrs, method="POST")
        with urlopen(req, timeout=120):
            pass

    def delete_file(self, relative_path: str) -> bool:
        if self.backend != "aca_sandbox":
            return super().delete_file(relative_path)
        _check_not_readonly(self.workdir, relative_path, self._readonly, check_descendants=True)
        _, rel = resolve_jailed_posix_path(self.workdir, relative_path)
        if rel == ".":
            raise SandboxError("PATH_JAIL_VIOLATION", "Cannot delete workspace root.")
        req = Request(self._aca_url(f"/files/{quote(rel, safe='')}?identifier={quote(self.sandbox_id, safe='')}"), headers=self._provider._headers(), method="DELETE")
        try:
            with urlopen(req, timeout=60):
                return True
        except HTTPError:
            return False

    def export_workspace_tar_gz(self) -> bytes:
        if self.backend != "aca_sandbox":
            return super().export_workspace_tar_gz()
        entries = self.list_files(".")
        buf = io.BytesIO()
        with tarfile.open(fileobj=buf, mode="w:gz") as tf:
            for e in entries:
                if e.is_directory or not e.path:
                    continue
                data = self.read_file_bytes(e.path)
                ti = tarfile.TarInfo(name=e.path)
                ti.size = len(data)
                tf.addfile(ti, io.BytesIO(data))
        return buf.getvalue()

    def exec(self, command: str, working_directory: str | None = None, timeout_sec: int = 60, extra_env: dict[str, str] | None = None) -> SandboxExecResult:
        t0 = time.monotonic()
        hdrs = self._provider._headers()
        merged_env = _build_merged_remote_env(self._profile, self._provider._cfg, self._hooks, extra_env)
        if self.backend == "aca_sandbox":
            url = self._aca_url(f"/code/execute?identifier={quote(self.sandbox_id, safe='')}")
            r = _http_json("POST", url, {"properties": {"codeInputType": "inline", "executionType": "synchronous", "code": command, "environment": merged_env}}, hdrs)
            p = r.get("properties") if isinstance(r.get("properties"), dict) else r
            return SandboxExecResult(int(p.get("exitCode", 0)), str(p.get("stdout", "")), str(p.get("stderr", "")), int((time.monotonic() - t0) * 1000))
        exec_dir = resolve_jailed_posix_path(self.workdir, working_directory)[0] if working_directory else self.workdir
        url = f"{self._provider._endpoint.rstrip('/')}/sandboxes/{quote(self.sandbox_id, safe='')}/exec"
        r = _http_json("POST", url, {"command": command, "workdir": exec_dir, "timeoutSec": timeout_sec, "env": merged_env}, hdrs)
        return SandboxExecResult(int(r.get("exitCode", 0)), str(r.get("stdout", "")), str(r.get("stderr", "")), int((time.monotonic() - t0) * 1000))

    def snapshot(self) -> SandboxLeaseRef:
        if self.backend == "aca_sandbox":
            if self._provider._file_store is None:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    "ACA sandbox snapshotting requires a configured [files] FileStore to archive session files; refusing to fabricate an unbacked snapshot ID.",
                )
            tar_gz = self.export_workspace_tar_gz()
            scope = archive_scope(self.agent_name, self._provider._org_scope)
            stored = self._provider._file_store.put_bytes(scope, tar_gz, "application/gzip", f"{safe_token(self.thread_key)}.tar.gz")
            self.current_lease.workspace_archive_file_id = stored.id
            self.current_lease.workspace_archive_scope = scope
            self.current_lease.snapshot_id = stored.id
        else:
            url = f"{self._provider._endpoint.rstrip('/')}/sandboxes/{quote(self.sandbox_id, safe='')}/snapshot"
            resp = _http_json("POST", url, {}, self._provider._headers())
            snap_id = resp.get("snapshotId") or resp.get("id")
            if not isinstance(snap_id, str) or not snap_id.strip():
                raise SandboxError("PROVIDER_ERROR", f"{self.backend} snapshot response did not return a snapshotId.")
            self.current_lease.snapshot_id = snap_id.strip()

        self.current_lease.state = "snapshotted"
        self.current_lease.last_active_utc = utc_now_iso()
        self._provider._lease_store.save(self.current_lease)
        return self.current_lease

    def destroy(self, purge_workspace: bool = False) -> None:
        self.revoke_hooks()
        if self.backend == "aca_sandbox":
            if purge_workspace:
                self._provider._purge_aca_session_files(self.sandbox_id)
                self._provider._lease_store.delete(self.agent_name, self.thread_key)
            else:
                self.current_lease.state = "terminated"
                self.current_lease.last_active_utc = utc_now_iso()
                self._provider._lease_store.save(self.current_lease)
            return

        _http_json("DELETE", f"{self._provider._endpoint.rstrip('/')}/sandboxes/{quote(self.sandbox_id, safe='')}", headers=self._provider._headers())
        if purge_workspace:
            self._provider._lease_store.delete(self.agent_name, self.thread_key)
        else:
            self.current_lease.state = "terminated"
            self.current_lease.last_active_utc = utc_now_iso()
            self._provider._lease_store.save(self.current_lease)


class CloudSandboxProvider:
    def __init__(
        self,
        backend_name: str,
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
        self.backend_name = backend_name
        self._cfg = sandboxes_cfg
        self._base_dir = base_dir
        self._lease_store = lease_store
        self._file_store = file_store
        self._host_node = host_node
        self._on_audit_event = on_audit_event
        self._attach_hooks = attach_runtime_hooks
        self._org_scope = (org_scope or "").strip() or None
        self._namespace = str(sandboxes_cfg.get("namespace") or os.environ.get("AORG_K8S_NAMESPACE") or "default")
        self._template = str(sandboxes_cfg.get("template") or "aorg-agent-sandbox")
        self._kubectl = str(sandboxes_cfg.get("kubectl") or "kubectl")
        self._api_endpoint = str(sandboxes_cfg.get("api_endpoint") or "").strip()
        self._api_token = str(sandboxes_cfg.get("api_token") or os.environ.get("AORG_SANDBOX_TOKEN") or "").strip()
        env_prefix = backend_name.upper()
        self._endpoint = str(
            sandboxes_cfg.get("pool_management_endpoint")
            or sandboxes_cfg.get("endpoint")
            or sandboxes_cfg.get("api_url")
            or os.environ.get("AZURE_ACA_SANDBOX_ENDPOINT" if backend_name == "aca_sandbox" else f"{env_prefix}_API_URL")
            or ("https://app.daytona.io/api" if backend_name == "daytona" else "https://api.e2b.dev" if backend_name == "e2b" else "")
        ).strip()
        self._api_key = str(
            sandboxes_cfg.get("api_key")
            or os.environ.get("AZURE_ACA_SANDBOX_KEY" if backend_name == "aca_sandbox" else f"{env_prefix}_API_KEY")
            or ""
        ).strip()
        self._api_version = str(sandboxes_cfg.get("api_version") or "2024-02-02-preview")
        self.backend_description = f"{backend_name} ({self._endpoint or self._namespace})"
        self._active: dict[tuple[str, str], Any] = {}
        self._audit: deque[SandboxAuditEvent] = deque(maxlen=1000)

    def _headers(self) -> dict[str, str]:
        hdrs: dict[str, str] = {}
        if self._api_key:
            hdrs["Authorization"] = f"Bearer {self._api_key}"
            hdrs["x-ms-apikey"] = self._api_key
        return hdrs

    def _resolve_claim_to_pod(self, claim_name: str) -> tuple[str, str]:
        sb = subprocess.run(
            [self._kubectl, "get", "sandboxclaim", claim_name, "-n", self._namespace, "-o", "jsonpath={.status.sandbox.name}"],
            capture_output=True, text=True, timeout=15,
        )
        sandbox_name = sb.stdout.strip() if (sb.returncode == 0 and sb.stdout.strip()) else ""
        if not sandbox_name:
            legacy = subprocess.run(
                [self._kubectl, "get", "sandboxclaim", claim_name, "-n", self._namespace, "-o", "jsonpath={.status.sandbox.Name}"],
                capture_output=True, text=True, timeout=15,
            )
            sandbox_name = legacy.stdout.strip() if (legacy.returncode == 0 and legacy.stdout.strip()) else claim_name
        pod = subprocess.run(
            [self._kubectl, "get", "pods", "-n", self._namespace, "-l", f"agents.x-k8s.io/sandbox-name={sandbox_name}", "-o", "jsonpath={.items[0].metadata.name}"],
            capture_output=True, text=True, timeout=15,
        )
        if pod.returncode == 0 and pod.stdout.strip():
            return sandbox_name, pod.stdout.strip()
        direct = subprocess.run(
            [self._kubectl, "get", "pod", sandbox_name, "-n", self._namespace, "-o", "jsonpath={.metadata.name}"],
            capture_output=True, text=True, timeout=15,
        )
        if direct.returncode == 0 and direct.stdout.strip():
            return sandbox_name, direct.stdout.strip()
        raise SandboxError("PROVIDER_ERROR", f"Could not resolve backing Pod for SandboxClaim '{claim_name}' (sandbox='{sandbox_name}').")

    def _purge_aca_session_files(self, sandbox_id: str) -> None:
        sep = "&" if "?" in f"/files?identifier={quote(sandbox_id, safe='')}" else "?"
        list_url = f"{self._endpoint.rstrip('/')}/files?identifier={quote(sandbox_id, safe='')}{sep}api-version={quote(self._api_version, safe='')}"
        data = _http_json("GET", list_url, headers=self._headers())
        for item in data.get("value") or []:
            p = item.get("properties") if isinstance(item.get("properties"), dict) else item
            fname = str(p.get("filename") or "").strip()
            if not fname:
                continue
            del_url = f"{self._endpoint.rstrip('/')}/files/{quote(fname, safe='')}?identifier={quote(sandbox_id, safe='')}&api-version={quote(self._api_version, safe='')}"
            req = Request(del_url, headers=self._headers(), method="DELETE")
            try:
                with urlopen(req, timeout=60):
                    pass
            except HTTPError as err:
                if err.code != 404:
                    raise SandboxError("PROVIDER_ERROR", f"Failed to purge ACA session file '{fname}' (HTTP {err.code}).") from err

    def acquire(self, agent_name: str, thread_key: str, profile_name: str, profile_cfg: dict[str, Any]) -> tuple[Any, SandboxLeaseRef, bool, bool]:
        _validate_cloud_egress(self.backend_name, self._cfg, profile_cfg)
        existing = self._lease_store.load(agent_name, thread_key)
        now = utc_now_iso()
        sandbox_id = existing.sandbox_id if existing else compute_sandbox_id(self.backend_name, agent_name, thread_key, self._org_scope)
        created = existing is None
        migrations = (existing.migration_count + 1) if (existing and existing.host_node != self._host_node) else (existing.migration_count if existing else 0)
        resolved_sandbox = existing.metadata.get("sandboxName") if existing else sandbox_id.lower()
        resolved_pod = existing.metadata.get("podName") if existing else resolved_sandbox

        hooks = self._attach_hooks(profile_cfg, agent_name, thread_key) if self._attach_hooks else None
        try:
            merged_env = _build_merged_remote_env(profile_cfg, self._cfg, hooks, None)
            if self.backend_name == "k8s_agent_sandbox":
                claim = sandbox_id.lower()
                tpl = str(profile_cfg.get("k8s_template") or self._template)
                if self._api_endpoint:
                    hdrs = {"Authorization": f"Bearer {self._api_token}"} if self._api_token else {}
                    resp = _http_json("POST", f"{self._api_endpoint.rstrip('/')}/sandboxes/claims", {
                        "claimName": claim, "namespace": self._namespace, "template": tpl,
                        "agentName": agent_name, "threadKey": thread_key,
                        "egress": profile_cfg.get("egress", "deny_all"),
                        "allowedHosts": profile_cfg.get("allowed_hosts") or [],
                    }, hdrs)
                    resolved_sandbox = str(resp.get("sandboxName") or claim)
                    resolved_pod = str(resp.get("podName") or resolved_sandbox)
                else:
                    k8s_api_version = str(self._cfg.get("api_version") or "extensions.agents.x-k8s.io/v1beta1")
                    warm_pool = str(self._cfg.get("warm_pool") or tpl)
                    claim_spec = (
                        {"sandboxTemplateRef": {"name": tpl}}
                        if k8s_api_version.lower().endswith("/v1alpha1")
                        else {"warmPoolRef": {"name": warm_pool}}
                    )
                    manifest = json.dumps({
                        "apiVersion": k8s_api_version,
                        "kind": "SandboxClaim",
                        "metadata": {"name": claim, "namespace": self._namespace},
                        "spec": claim_spec,
                    })
                    ap = subprocess.run([self._kubectl, "apply", "-f", "-"], input=manifest, text=True, capture_output=True, timeout=30)
                    if ap.returncode != 0:
                        raise SandboxError("PROVIDER_ERROR", f"kubectl apply SandboxClaim failed: {ap.stderr.strip()}")
                    wt = subprocess.run([self._kubectl, "wait", f"sandboxclaim/{claim}", "-n", self._namespace, "--for=condition=Ready", "--timeout=60s"], text=True, capture_output=True, timeout=65)
                    if wt.returncode != 0:
                        raise SandboxError("PROVIDER_ERROR", f"kubectl wait SandboxClaim failed: {wt.stderr.strip()}")
                    resolved_sandbox, resolved_pod = self._resolve_claim_to_pod(claim)
            elif self.backend_name in ("daytona", "e2b") and created:
                resp = _http_json("POST", f"{self._endpoint.rstrip('/')}/sandboxes", {
                    "id": sandbox_id,
                    "image": profile_cfg.get("image") or "python:3.12-slim",
                    "egress": profile_cfg.get("egress", "deny_all"),
                    "allowedHosts": profile_cfg.get("allowed_hosts") or [],
                    "env": merged_env,
                }, self._headers())
                if isinstance(resp.get("id"), str) and resp["id"]:
                    sandbox_id = resp["id"]
            elif self.backend_name == "aca_sandbox" and not self._endpoint:
                raise SandboxError("PROVIDER_ERROR", "[sandboxes] backend='aca_sandbox' requires 'pool_management_endpoint'.")

            readonly_set: set[str] = set()
            if existing and existing.metadata.get("readonlyPaths"):
                try:
                    readonly_set.update(json.loads(existing.metadata["readonlyPaths"]))
                except Exception:
                    pass
            meta: dict[str, str] = {}
            if self.backend_name == "k8s_agent_sandbox":
                meta.update({"claimName": sandbox_id.lower(), "sandboxName": str(resolved_sandbox), "podName": str(resolved_pod), "namespace": self._namespace})

            lease = SandboxLeaseRef(
                agent_name=agent_name, thread_key=thread_key, profile_name=profile_name,
                profile_hash=compute_profile_hash(profile_cfg, self._base_dir),
                backend=self.backend_name, sandbox_id=sandbox_id, host_node=self._host_node,
                state="running", snapshot_id=existing.snapshot_id if existing else None,
                workspace_archive_file_id=existing.workspace_archive_file_id if existing else None,
                workspace_archive_scope=existing.workspace_archive_scope if existing else None,
                migration_count=migrations, created_at_utc=existing.created_at_utc if existing else now, last_active_utc=now,
                metadata=meta,
            )
            sbx = (
                KubernetesAgentSandbox(self, profile_cfg, str(resolved_pod), readonly_set, lease, hooks)
                if self.backend_name == "k8s_agent_sandbox"
                else AcaOrRemoteSandbox(self, profile_cfg, readonly_set, lease, hooks)
            )
            if created and profile_cfg.get("seed_files"):
                _apply_seed_files_to_remote(sbx, self._base_dir, self._file_store, profile_cfg, readonly_set)
                if readonly_set:
                    meta["readonlyPaths"] = json.dumps(sorted(readonly_set))
                    lease.metadata = meta

            self._lease_store.save(lease)
            prev = self._active.get((agent_name, thread_key))
            if prev is not None:
                prev.revoke_hooks()
            self._active[(agent_name, thread_key)] = sbx
            return sbx, lease, created, False
        except Exception:
            if hooks is not None:
                try:
                    hooks.revoke()
                except Exception:
                    pass
            raise

    def snapshot(self, agent_name: str, thread_key: str) -> SandboxLeaseRef | None:
        sbx = self._active.get((agent_name, thread_key))
        return sbx.snapshot() if sbx is not None else self._lease_store.load(agent_name, thread_key)

    def destroy(self, agent_name: str, thread_key: str, purge_workspace: bool = False) -> bool:
        sbx = self._active.pop((agent_name, thread_key), None)
        if sbx is not None:
            sbx.destroy(purge_workspace=purge_workspace)
            return True
        existing = self._lease_store.load(agent_name, thread_key)
        if existing is None:
            return False
        if self.backend_name == "k8s_agent_sandbox":
            if self._api_endpoint:
                hdrs = {"Authorization": f"Bearer {self._api_token}"} if self._api_token else {}
                _http_json("DELETE", f"{self._api_endpoint.rstrip('/')}/sandboxes/claims/{quote(existing.sandbox_id, safe='')}?purge={purge_workspace}", headers=hdrs)
            else:
                cp = subprocess.run([self._kubectl, "delete", "sandboxclaim", existing.sandbox_id.lower(), "-n", self._namespace, "--ignore-not-found=true"], capture_output=True, text=True, timeout=30)
                if cp.returncode != 0:
                    raise SandboxError("PROVIDER_ERROR", f"kubectl delete sandboxclaim failed: {cp.stderr.strip()}")
        elif self.backend_name == "aca_sandbox":
            if purge_workspace:
                self._purge_aca_session_files(existing.sandbox_id)
        elif self.backend_name in ("daytona", "e2b"):
            _http_json("DELETE", f"{self._endpoint.rstrip('/')}/sandboxes/{quote(existing.sandbox_id, safe='')}", headers=self._headers())
        if purge_workspace:
            self._lease_store.delete(agent_name, thread_key)
        else:
            existing.state = "terminated"
            existing.last_active_utc = utc_now_iso()
            self._lease_store.save(existing)
        return True

    def list_leases(self, agent_name: str | None = None) -> list[SandboxLeaseRef]:
        return self._lease_store.list_leases(agent_name)

    def list_workspace_files(self, agent_name: str, thread_key: str, relative_path: str = ".") -> list[SandboxFileEntry] | None:
        sbx = self._active.get((agent_name, thread_key))
        return sbx.list_files(relative_path) if sbx is not None else None

    def read_workspace_file(self, agent_name: str, thread_key: str, relative_path: str, max_bytes: int = 256 * 1024) -> tuple[bytes, str] | None:
        sbx = self._active.get((agent_name, thread_key))
        return (sbx.read_file_bytes(relative_path, max_bytes), Path(relative_path).name) if sbx is not None else None

    def get_audit_events(self, agent_name: str | None = None, thread_key: str | None = None, limit: int = 200) -> list[SandboxAuditEvent]:
        return [e for e in self._audit if (not agent_name or e.agent_name == agent_name) and (not thread_key or e.thread_key == thread_key)][-limit:]

    def revoke_active_identity(self, agent_name: str, thread_key: str) -> bool:
        sbx = self._active.get((agent_name, thread_key))
        if sbx is None:
            return False
        sbx.revoke_hooks()
        return True

    def close(self) -> None:
        for sbx in self._active.values():
            sbx.revoke_hooks()
        self._active.clear()


def create_cloud_sandbox_provider(backend_name: str, sandboxes_cfg: dict[str, Any], **kwargs: Any) -> CloudSandboxProvider:
    return CloudSandboxProvider(backend_name, sandboxes_cfg, **kwargs)
