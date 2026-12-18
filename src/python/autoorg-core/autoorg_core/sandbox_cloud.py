"""Cloud & cluster sandbox providers for Python: k8s_agent_sandbox, aca_sandbox, daytona, and e2b."""
from __future__ import annotations

import base64
from collections import deque
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import shlex
import subprocess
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
    compute_profile_hash,
    compute_sandbox_id,
    resolve_jailed_posix_path,
    safe_token,
    utc_now_iso,
)


def _jailed_list_cmd(workdir: str, target: str) -> str:
    return (
        f"w=$(cd {shlex.quote(workdir)} && pwd -P); d={shlex.quote(target)}; "
        '[ -d "$d" ] || exit 44; rp=$(cd "$d" 2>/dev/null && pwd -P) || exit 45; '
        'case "$rp" in "$w"|"$w"/*) ;; *) exit 45 ;; esac; ls -1A "$d"'
    )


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


class _BaseRemoteSandbox:
    def __init__(self, provider: Any, profile_cfg: dict[str, Any], lease: SandboxLeaseRef, hooks: SandboxRuntimeHooks | None) -> None:
        self._provider = provider
        self._profile = profile_cfg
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
        now = utc_now_iso()
        return [SandboxFileEntry(line.strip(), False, 0, now) for line in res.stdout.splitlines() if line.strip()]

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
        cur = self.read_file_text(relative_path)
        idx = cur.find(old_text)
        if idx < 0:
            return False
        self.write_file_text(relative_path, cur[:idx] + new_text + cur[idx + len(old_text) :])
        return True

    def delete_file(self, relative_path: str) -> bool:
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
        return base64.b64decode(res.stdout.strip())

    def import_workspace_tar_gz(self, data: bytes) -> None:
        b64 = base64.b64encode(data).decode("ascii")
        self.exec(f'printf "%s" {shlex.quote(b64)} | base64 -d | tar -xzf - -C {shlex.quote(self.workdir)}')


class KubernetesAgentSandbox(_BaseRemoteSandbox):
    def exec(self, command: str, working_directory: str | None = None, timeout_sec: int = 60, extra_env: dict[str, str] | None = None) -> SandboxExecResult:
        t0 = time.monotonic()
        exec_dir = resolve_jailed_posix_path(self.workdir, working_directory)[0] if working_directory else self.workdir
        ep = self._provider._api_endpoint
        if ep:
            hdrs = {"Authorization": f"Bearer {self._provider._api_token}"} if self._provider._api_token else {}
            r = _http_json(
                "POST",
                f"{ep.rstrip('/')}/sandboxes/{quote(self.sandbox_id, safe='')}/exec",
                {"command": command, "workdir": exec_dir, "timeoutSec": timeout_sec, "env": extra_env or {}},
                hdrs,
            )
            return SandboxExecResult(int(r.get("exitCode", 0)), str(r.get("stdout", "")), str(r.get("stderr", "")), int((time.monotonic() - t0) * 1000))
        env_prefix = ""
        for ek, ev in (extra_env or {}).items():
            if ek and ek.isidentifier():
                env_prefix += f"export {ek}={shlex.quote(str(ev))}; "
        full_cmd = f"cd {shlex.quote(exec_dir)} && {env_prefix}{command}"
        cp = subprocess.run(
            [self._provider._kubectl, "exec", "-n", self._provider._namespace, self.sandbox_id.lower(), "--", "sh", "-c", full_cmd],
            capture_output=True, text=True, timeout=timeout_sec,
        )
        return SandboxExecResult(cp.returncode, cp.stdout, cp.stderr, int((time.monotonic() - t0) * 1000))

    def snapshot(self) -> SandboxLeaseRef:
        if self._provider._file_store is not None:
            tar = self.export_workspace_tar_gz()
            scope = f"__sandbox__:{self.agent_name}"
            stored = self._provider._file_store.put_bytes(scope, tar, "application/gzip", f"{safe_token(self.thread_key)}.tar.gz")
            self.current_lease.workspace_archive_file_id = stored.id
            self.current_lease.workspace_archive_scope = scope
        self.current_lease.state = "snapshotted"
        self.current_lease.snapshot_id = f"k8s_snap_{datetime.now(timezone.utc).strftime('%Y%m%d%H%M%S')}"
        self.current_lease.last_active_utc = utc_now_iso()
        self._provider._lease_store.save(self.current_lease)
        return self.current_lease

    def destroy(self, purge_workspace: bool = False) -> None:
        self.revoke_hooks()
        if self._provider._api_endpoint:
            hdrs = {"Authorization": f"Bearer {self._provider._api_token}"} if self._provider._api_token else {}
            _http_json("DELETE", f"{self._provider._api_endpoint.rstrip('/')}/sandboxes/claims/{quote(self.sandbox_id, safe='')}?purge={purge_workspace}", headers=hdrs)
        else:
            subprocess.run([self._provider._kubectl, "delete", "sandboxclaim", self.sandbox_id.lower(), "-n", self._provider._namespace, "--ignore-not-found=true"], capture_output=True, timeout=30)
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
            out.append(SandboxFileEntry(str(p.get("filename") or ""), False, int(p.get("size") or 0), now))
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
        _, rel = resolve_jailed_posix_path(self.workdir, relative_path)
        if rel == ".":
            raise SandboxError("PATH_JAIL_VIOLATION", "Cannot delete workspace root.")
        req = Request(self._aca_url(f"/files/{quote(rel, safe='')}?identifier={quote(self.sandbox_id, safe='')}"), headers=self._provider._headers(), method="DELETE")
        try:
            with urlopen(req, timeout=60):
                return True
        except HTTPError:
            return False

    def exec(self, command: str, working_directory: str | None = None, timeout_sec: int = 60, extra_env: dict[str, str] | None = None) -> SandboxExecResult:
        t0 = time.monotonic()
        hdrs = self._provider._headers()
        if self.backend == "aca_sandbox":
            url = f"{self._provider._endpoint.rstrip('/')}/code/execute?identifier={quote(self.sandbox_id, safe='')}&api-version={quote(self._provider._api_version, safe='')}"
            r = _http_json("POST", url, {"properties": {"codeInputType": "inline", "executionType": "synchronous", "code": command}}, hdrs)
            p = r.get("properties") if isinstance(r.get("properties"), dict) else r
            return SandboxExecResult(int(p.get("exitCode", 0)), str(p.get("stdout", "")), str(p.get("stderr", "")), int((time.monotonic() - t0) * 1000))
        url = f"{self._provider._endpoint.rstrip('/')}/sandboxes/{quote(self.sandbox_id, safe='')}/exec"
        r = _http_json("POST", url, {"command": command, "workdir": working_directory or self.workdir, "timeoutSec": timeout_sec}, hdrs)
        return SandboxExecResult(int(r.get("exitCode", 0)), str(r.get("stdout", "")), str(r.get("stderr", "")), int((time.monotonic() - t0) * 1000))

    def snapshot(self) -> SandboxLeaseRef:
        self.current_lease.state = "snapshotted"
        self.current_lease.snapshot_id = f"{self.backend}_snap_{datetime.now(timezone.utc).strftime('%Y%m%d%H%M%S')}"
        self.current_lease.last_active_utc = utc_now_iso()
        self._provider._lease_store.save(self.current_lease)
        return self.current_lease

    def destroy(self, purge_workspace: bool = False) -> None:
        self.revoke_hooks()
        if self.backend != "aca_sandbox":
            try:
                _http_json("DELETE", f"{self._provider._endpoint.rstrip('/')}/sandboxes/{quote(self.sandbox_id, safe='')}", headers=self._provider._headers())
            except Exception:
                pass
        if purge_workspace:
            self._provider._lease_store.delete(self.agent_name, self.thread_key)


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
    ) -> None:
        self.backend_name = backend_name
        self._cfg = sandboxes_cfg
        self._base_dir = base_dir
        self._lease_store = lease_store
        self._file_store = file_store
        self._host_node = host_node
        self._on_audit_event = on_audit_event
        self._attach_hooks = attach_runtime_hooks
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

    def acquire(self, agent_name: str, thread_key: str, profile_name: str, profile_cfg: dict[str, Any]) -> tuple[Any, SandboxLeaseRef, bool, bool]:
        existing = self._lease_store.load(agent_name, thread_key)
        now = utc_now_iso()
        sandbox_id = existing.sandbox_id if existing else compute_sandbox_id(self.backend_name, agent_name, thread_key)
        created = existing is None
        migrations = (existing.migration_count + 1) if (existing and existing.host_node != self._host_node) else (existing.migration_count if existing else 0)

        if self.backend_name == "k8s_agent_sandbox":
            claim = sandbox_id.lower()
            tpl = str(profile_cfg.get("k8s_template") or self._template)
            if self._api_endpoint:
                hdrs = {"Authorization": f"Bearer {self._api_token}"} if self._api_token else {}
                _http_json("POST", f"{self._api_endpoint.rstrip('/')}/sandboxes/claims", {"claimName": claim, "namespace": self._namespace, "template": tpl, "agentName": agent_name, "threadKey": thread_key}, hdrs)
            else:
                manifest = json.dumps({
                    "apiVersion": "extensions.agents.x-k8s.io/v1alpha1",
                    "kind": "SandboxClaim",
                    "metadata": {"name": claim, "namespace": self._namespace},
                    "spec": {"sandboxTemplateRef": {"name": tpl}},
                })
                subprocess.run([self._kubectl, "apply", "-f", "-"], input=manifest, text=True, check=True, capture_output=True, timeout=30)
        elif self.backend_name in ("daytona", "e2b") and created:
            secret_names = {str(c["secret_env"]) for c in (profile_cfg.get("credentials") or []) if isinstance(c, dict) and c.get("secret_env")}
            safe_env = {str(k): str(v) for k, v in (profile_cfg.get("env") or {}).items() if str(k) not in secret_names}
            resp = _http_json("POST", f"{self._endpoint.rstrip('/')}/sandboxes", {"id": sandbox_id, "image": profile_cfg.get("image") or "python:3.12-slim", "env": safe_env}, self._headers())
            if isinstance(resp.get("id"), str) and resp["id"]:
                sandbox_id = resp["id"]
        elif self.backend_name == "aca_sandbox" and not self._endpoint:
            raise SandboxError("PROVIDER_ERROR", "[sandboxes] backend='aca_sandbox' requires 'pool_management_endpoint'.")

        hooks = self._attach_hooks(profile_cfg, agent_name, thread_key) if self._attach_hooks else None
        try:
            lease = SandboxLeaseRef(
                agent_name=agent_name, thread_key=thread_key, profile_name=profile_name,
                profile_hash=compute_profile_hash(profile_cfg, self._base_dir),
                backend=self.backend_name, sandbox_id=sandbox_id, host_node=self._host_node,
                state="running", snapshot_id=existing.snapshot_id if existing else None,
                workspace_archive_file_id=existing.workspace_archive_file_id if existing else None,
                workspace_archive_scope=existing.workspace_archive_scope if existing else None,
                migration_count=migrations, created_at_utc=existing.created_at_utc if existing else now, last_active_utc=now,
            )
            self._lease_store.save(lease)
            sbx = KubernetesAgentSandbox(self, profile_cfg, lease, hooks) if self.backend_name == "k8s_agent_sandbox" else AcaOrRemoteSandbox(self, profile_cfg, lease, hooks)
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
                try:
                    _http_json("DELETE", f"{self._api_endpoint.rstrip('/')}/sandboxes/claims/{quote(existing.sandbox_id, safe='')}?purge={purge_workspace}", headers=hdrs)
                except Exception:
                    pass
            else:
                subprocess.run([self._kubectl, "delete", "sandboxclaim", existing.sandbox_id.lower(), "-n", self._namespace, "--ignore-not-found=true"], capture_output=True, timeout=30)
        elif self.backend_name in ("daytona", "e2b"):
            try:
                _http_json("DELETE", f"{self._endpoint.rstrip('/')}/sandboxes/{quote(existing.sandbox_id, safe='')}", headers=self._headers())
            except Exception:
                pass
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
