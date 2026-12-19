"""Native Daytona cloud sandbox provider for Python (`backend = "daytona"`).

Uses Daytona's native control-plane API (`POST /sandbox`, `GET /sandbox/{id}`,
`POST /sandbox/{id}/start`, `GET /sandbox/{id}/toolbox-proxy-url`, `POST /sandbox/{id}/snapshot`,
`DELETE /sandbox/{id}`) and executes commands through `{toolboxProxyUrl}/{sandboxId}/process/execute`
under `/bin/sh -c`.
"""
from __future__ import annotations

from collections import deque
from contextlib import contextmanager
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import shlex
import socket
import threading
import time
from typing import Any, Callable
from urllib.error import HTTPError, URLError
from urllib.parse import quote
from urllib.request import Request, urlopen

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
    compute_profile_hash,
    compute_sandbox_id,
    resolve_jailed_posix_path,
    safe_token,
    utc_now_iso,
)
from .sandbox_cloud import (
    _BaseRemoteSandbox,
    _apply_seed_files_to_remote,
    _build_merged_remote_env,
    _validate_cloud_egress,
)
from .sandbox_proxy import (
    DAYTONA_MAX_NETWORK_ALLOW_LIST_ENTRIES,
    build_provision_proxy_ca_cmd,
    compute_network_policy_hash,
    compute_runtime_policy_hash,
    extract_provider_error_message,
    get_configured_cloud_firewall_hosts,
    has_cloud_identity,
    resolve_proxy_ipv4_cidrs_for_hosts,
)


_DEFAULT_API_URL = "https://app.daytona.io/api"
_DEFAULT_WAIT_TIMEOUT_SEC = 120
_CONTROL_PLANE_TIMEOUT_SEC = 120
_STALE_STATUS_CODES = frozenset({404, 502})
_STOPPED_EXEC_STATUS_CODES = frozenset({400, 409, 412, 503})
_TERMINAL_DEAD_STATES = frozenset({"destroyed", "destroying", "archived", "archiving", "error", "build_failed"})


def _is_stopped_sandbox_exec_error(status_code: int, detail: str | None) -> bool:
    if status_code not in _STOPPED_EXEC_STATUS_CODES or not detail:
        return False
    low = detail.lower()
    return (
        "is the sandbox started" in low
        or "no ip address found" in low
        or "failed to resolve container ip" in low
        or "sandbox is stopped" in low
        or "sandbox is not started" in low
        or "sandbox not started" in low
        or "sandbox is not running" in low
    )


def build_daytona_dockerfile(image: str, workdir: str) -> str:
    clean_image = str(image).strip()
    clean_workdir = str(workdir or "/workspace").strip() or "/workspace"
    if "\n" in clean_image or "\r" in clean_image:
        raise SandboxError("PROVIDER_ERROR", "Sandbox profile 'image' must not contain newline characters.")
    if "\n" in clean_workdir or "\r" in clean_workdir:
        raise SandboxError("PROVIDER_ERROR", "Sandbox profile 'workdir' must not contain newline characters.")
    q_dir = shlex.quote(clean_workdir)
    return f"FROM {clean_image}\nRUN mkdir -p {q_dir} && chmod 777 {q_dir}\nWORKDIR {clean_workdir}\n"


def _is_timeout_message(text: str | None) -> bool:
    if not text:
        return False
    low = text.lower()
    return (
        "timed out" in low
        or "deadline exceeded" in low
        or "execution timeout" in low
        or "command timeout" in low
    )


def _is_timeout_exception(exc: BaseException) -> bool:
    if isinstance(exc, (TimeoutError, socket.timeout)):
        return True
    if isinstance(exc, URLError) and isinstance(exc.reason, (TimeoutError, socket.timeout)):
        return True
    return _is_timeout_message(str(exc))


def _try_extract_toolbox_url(obj: Any) -> str | None:
    if not isinstance(obj, dict):
        return None
    for key in ("toolboxProxyUrl", "url"):
        val = obj.get(key)
        if isinstance(val, str) and val.strip():
            return val.strip().rstrip("/")
    return None


def _build_toolbox_exec_url(toolbox_proxy_url: str, sandbox_id: str) -> str:
    base_proxy = toolbox_proxy_url.rstrip("/")
    escaped_id = quote(sandbox_id, safe="")
    if base_proxy.endswith(f"/{sandbox_id}") or base_proxy.endswith(f"/{escaped_id}"):
        return f"{base_proxy}/process/execute"
    return f"{base_proxy}/{escaped_id}/process/execute"


def _prepare_seed_targets_writable(
    sandbox: Any,
    base_dir: Path | None,
    profile_cfg: dict[str, Any],
) -> None:
    """Temporarily make existing seed targets writable during trusted provisioning (e.g. snapshot restore)."""
    workdir = str(profile_cfg.get("workdir") or "/workspace")
    targets: set[str] = set()
    from .sandbox import resolve_path

    for sf in profile_cfg.get("seed_files") or []:
        if not isinstance(sf, dict):
            continue
        _, dest_rel = resolve_jailed_posix_path(workdir, str(sf.get("dest", "/workspace")))
        src = sf.get("src")
        if src:
            sp = resolve_path(str(src), base_dir)
            if sp.is_dir():
                for item in sp.rglob("*"):
                    if not item.is_file():
                        continue
                    sub = item.relative_to(sp).as_posix()
                    rel_out = sub if dest_rel == "." else f"{dest_rel}/{sub}"
                    targets.add(resolve_jailed_posix_path(workdir, rel_out)[0])
            elif sp.is_file():
                rel_out = sp.name if dest_rel == "." else dest_rel
                targets.add(resolve_jailed_posix_path(workdir, rel_out)[0])
        elif sf.get("file_store_scope") and sf.get("file_id") and dest_rel != ".":
            targets.add(resolve_jailed_posix_path(workdir, dest_rel)[0])
    if not targets:
        return
    quoted = " ".join(shlex.quote(p) for p in sorted(targets))
    sandbox.exec(f'for p in {quoted}; do [ -e "$p" ] && chmod u+w "$p" 2>/dev/null || true; done', timeout_sec=30)


def _enforce_readonly_seed_files(sandbox: Any, workdir: str, readonly_paths: set[str]) -> None:
    """Best-effort chmod a-w on read-only seed files inside remote sandboxes to deter accidental writes.

    Strict read-only enforcement for remote backends is guaranteed at the sandbox file-tools layer
    (write_file_bytes, edit_file, delete_file); shell commands running as the file owner can still
    change permissions or replace files in writable parent directories.
    """
    if not readonly_paths:
        return
    quoted = [
        shlex.quote(resolve_jailed_posix_path(workdir, rel)[0])
        for rel in sorted(readonly_paths)
    ]
    res = sandbox.exec(f"chmod a-w {' '.join(quoted)}", timeout_sec=30)
    if res.exit_code != 0:
        detail = res.stderr or res.stdout
        raise SandboxError("PROVIDER_ERROR", f"Failed to apply read-only permissions on seed files: {detail}")


class DaytonaSandbox(_BaseRemoteSandbox):
    def __init__(
        self,
        provider: DaytonaSandboxProvider,
        profile_cfg: dict[str, Any],
        readonly_set: set[str],
        lease: SandboxLeaseRef,
        hooks: SandboxRuntimeHooks | None,
        toolbox_proxy_url: str | None,
    ) -> None:
        super().__init__(provider, profile_cfg, readonly_set, lease, hooks)
        self._toolbox_proxy_url = toolbox_proxy_url
        self._last_exec_ts: float | None = None
        self._suppress_recovery_depth = 0

    @contextmanager
    def _suppress_recovery(self):
        self._suppress_recovery_depth += 1
        try:
            yield
        finally:
            self._suppress_recovery_depth -= 1

    def apply_recovered_state(
        self,
        new_lease: SandboxLeaseRef,
        new_hooks: SandboxRuntimeHooks | None,
        new_toolbox_proxy_url: str | None,
        new_readonly_set: set[str],
    ) -> None:
        self.current_lease = new_lease
        self.sandbox_id = new_lease.sandbox_id
        self._hooks = new_hooks
        self._hooks_attached_monotonic = time.monotonic()
        self._toolbox_proxy_url = new_toolbox_proxy_url
        self._readonly = new_readonly_set

    def _ensure_workdir(self) -> None:
        q_dir = shlex.quote(self.workdir)
        cmd = (
            f"mkdir -p {q_dir} 2>/dev/null || "
            f"(command -v sudo >/dev/null 2>&1 && sudo -n mkdir -p {q_dir} && sudo -n chmod 777 {q_dir}); "
            f"[ -d {q_dir} ] && [ -w {q_dir} ]"
        )
        res = self._exec_internal(cmd, working_directory=None, timeout_sec=30, extra_env=None, cwd_override="/", allow_recovery=False)
        if res.exit_code != 0:
            detail = res.stderr or res.stdout
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Could not create or write to Daytona workdir '{self.workdir}' in sandbox '{self.sandbox_id}': {detail}. "
                "Configure profile 'image' (so Daytona builds with WORKDIR) or choose a writable 'workdir' (e.g. '/home/daytona/workspace').",
            )

    def exec(
        self,
        command: str,
        working_directory: str | None = None,
        timeout_sec: int = 60,
        extra_env: dict[str, str] | None = None,
    ) -> SandboxExecResult:
        return self._exec_internal(
            command,
            working_directory=working_directory,
            timeout_sec=timeout_sec,
            extra_env=extra_env,
            cwd_override=None,
            allow_recovery=(self._suppress_recovery_depth == 0),
        )

    def _exec_internal(
        self,
        command: str,
        *,
        working_directory: str | None,
        timeout_sec: int,
        extra_env: dict[str, str] | None,
        cwd_override: str | None,
        allow_recovery: bool,
    ) -> SandboxExecResult:
        t0 = time.monotonic()
        clamped = max(1, min(int(timeout_sec), 600))
        effective_profile = {**self._profile, "workdir": self.workdir}
        merged_env = _build_merged_remote_env(effective_profile, self._provider._cfg, self._hooks, extra_env)
        if cwd_override is not None:
            exec_dir = cwd_override
        elif working_directory:
            exec_dir = resolve_jailed_posix_path(self.workdir, working_directory)[0]
        else:
            exec_dir = self.workdir

        current_sandbox_id = self.sandbox_id
        proxy_url = self._toolbox_proxy_url
        if not proxy_url:
            proxy_url = self._provider._fetch_toolbox_proxy_url(current_sandbox_id)
            self._toolbox_proxy_url = proxy_url

        # Always wrap commands in /bin/sh -c so POSIX globs and scripts work regardless of Daytona's zsh shell.
        sh_wrapped = f"/bin/sh -c {shlex.quote(command)}"
        exec_url = _build_toolbox_exec_url(proxy_url, current_sandbox_id)
        payload = {
            "command": sh_wrapped,
            "cwd": exec_dir,
            "envs": merged_env,
            "timeout": clamped,
        }

        try:
            raw_text = self._provider._raw_http_request(
                "POST", exec_url, payload=payload, timeout=clamped + 2
            )
            self._last_exec_ts = time.time()
            elapsed_ms = int((time.monotonic() - t0) * 1000)
        except HTTPError as err:
            if err.code in _STALE_STATUS_CODES and allow_recovery:
                self._provider._recover_stale_sandbox(self, self._profile, current_sandbox_id)
                return self._exec_internal(
                    command,
                    working_directory=working_directory,
                    timeout_sec=timeout_sec,
                    extra_env=extra_env,
                    cwd_override=cwd_override,
                    allow_recovery=False,
                )
            body_text = ""
            try:
                body_text = err.read().decode("utf-8", errors="replace")
            except Exception:
                pass
            detail = extract_provider_error_message(body_text)
            if allow_recovery and _is_stopped_sandbox_exec_error(err.code, detail):
                self._provider._recover_stopped_sandbox(self, self._profile, current_sandbox_id)
                return self._exec_internal(
                    command,
                    working_directory=working_directory,
                    timeout_sec=timeout_sec,
                    extra_env=extra_env,
                    cwd_override=cwd_override,
                    allow_recovery=False,
                )
            self._last_exec_ts = time.time()
            elapsed_ms = int((time.monotonic() - t0) * 1000)
            if err.code in (408, 504) or _is_timeout_message(detail):
                return SandboxExecResult(
                    -1,
                    "",
                    detail or f"Command timed out after {clamped}s.",
                    elapsed_ms,
                    timed_out=True,
                )
            suffix = f": {detail}" if detail else ""
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Daytona exec failed for sandbox '{current_sandbox_id}' (HTTP {err.code}){suffix}.",
            ) from err
        except Exception as exc:
            self._last_exec_ts = time.time()
            elapsed_ms = int((time.monotonic() - t0) * 1000)
            if _is_timeout_exception(exc):
                return SandboxExecResult(
                    -1,
                    "",
                    f"Command timed out after {clamped}s.",
                    elapsed_ms,
                    timed_out=True,
                )
            raise

        if not raw_text.lstrip().startswith("{"):
            return SandboxExecResult(0, raw_text, "", elapsed_ms, timed_out=False)

        data = json.loads(raw_text)
        exit_code = int(data.get("exitCode", 0))
        if "stdout" in data and data["stdout"] is not None:
            stdout = str(data["stdout"])
        elif "result" in data and data["result"] is not None:
            stdout = str(data["result"])
        else:
            stdout = ""
        stderr = str(data.get("stderr") or "")
        timed_out = bool(data.get("timedOut") or data.get("timed_out"))
        if not timed_out and exit_code == 124 and (_is_timeout_message(stderr) or _is_timeout_message(stdout)):
            timed_out = True
        if timed_out and exit_code == 0:
            exit_code = -1
        return SandboxExecResult(exit_code, stdout, stderr, elapsed_ms, timed_out=timed_out)

    def list_files(self, relative_path: str = ".") -> list[SandboxFileEntry]:
        try:
            return super().list_files(relative_path)
        except SandboxError as exc:
            if exc.code == "PROVIDER_ERROR" and not str(exc).strip():
                raise SandboxError("PROVIDER_ERROR", f"Failed to list files at '{relative_path}'.") from exc
            raise

    def snapshot(self) -> SandboxLeaseRef:
        snap_id = self._provider._snapshot_remote_sandbox(self.sandbox_id)
        self.current_lease.snapshot_id = snap_id
        self.current_lease.state = "snapshotted"
        self.current_lease.last_active_utc = utc_now_iso()
        self._provider._lease_store.save(self.current_lease)
        return self.current_lease

    def destroy(self, purge_workspace: bool = False) -> None:
        self.revoke_hooks()
        self._provider._delete_remote_sandbox(self.sandbox_id)
        if purge_workspace:
            self._provider._lease_store.delete(self.agent_name, self.thread_key)
        else:
            self.current_lease.state = "terminated"
            self.current_lease.last_active_utc = utc_now_iso()
            self._provider._lease_store.save(self.current_lease)


class DaytonaSandboxProvider:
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
        opener: Callable[..., Any] | None = None,
    ) -> None:
        self.backend_name = "daytona"
        self._cfg = sandboxes_cfg
        self._base_dir = base_dir
        self._lease_store = lease_store
        self._file_store = file_store
        self._host_node = host_node
        self._on_audit_event = on_audit_event
        self._attach_hooks = attach_runtime_hooks
        self._org_scope = (org_scope or "").strip() or None
        self._opener = opener or urlopen
        self._endpoint = str(
            sandboxes_cfg.get("api_url")
            or sandboxes_cfg.get("endpoint")
            or os.environ.get("DAYTONA_API_URL")
            or _DEFAULT_API_URL
        ).strip().rstrip("/")
        self._api_key = str(
            sandboxes_cfg.get("api_key")
            or os.environ.get("DAYTONA_API_KEY")
            or ""
        ).strip()
        raw_wait = sandboxes_cfg.get("wait_timeout_sec")
        try:
            self._wait_timeout_sec = max(1, min(int(raw_wait), 600)) if raw_wait is not None else _DEFAULT_WAIT_TIMEOUT_SEC
        except (TypeError, ValueError):
            self._wait_timeout_sec = _DEFAULT_WAIT_TIMEOUT_SEC
        self.backend_description = f"daytona ({self._endpoint})"
        self._active: dict[tuple[str, str], DaytonaSandbox] = {}
        self._locks_guard = threading.Lock()
        self._sandbox_locks: dict[tuple[str, str], threading.Lock] = {}
        self._audit: deque[SandboxAuditEvent] = deque(maxlen=1000)

    def _get_sandbox_lock(self, agent_name: str, thread_key: str) -> threading.Lock:
        key = (agent_name, thread_key)
        with self._locks_guard:
            lock = self._sandbox_locks.get(key)
            if lock is None:
                lock = threading.Lock()
                self._sandbox_locks[key] = lock
            return lock

    def _record_audit(
        self,
        kind: str,
        agent_name: str,
        thread_key: str,
        summary: str,
        attrs: dict[str, str] | None = None,
    ) -> None:
        ev = SandboxAuditEvent(utc_now_iso(), kind, agent_name, thread_key, summary, attrs or {})
        self._audit.append(ev)
        if self._on_audit_event is not None:
            self._on_audit_event(ev)

    def _headers(self) -> dict[str, str]:
        hdrs: dict[str, str] = {}
        if self._api_key:
            hdrs["Authorization"] = f"Bearer {self._api_key}"
        return hdrs

    def _raw_http_request(
        self,
        method: str,
        url: str,
        *,
        payload: dict[str, Any] | None = None,
        timeout: int = _CONTROL_PLANE_TIMEOUT_SEC,
    ) -> str:
        hdrs = self._headers()
        data = None
        if payload is not None:
            data = json.dumps(payload).encode("utf-8")
            hdrs.setdefault("Content-Type", "application/json")
        req = Request(url, data=data, headers=hdrs, method=method)
        with self._opener(req, timeout=timeout) as resp:
            return resp.read().decode("utf-8")

    def _api_json(
        self,
        method: str,
        path: str,
        *,
        payload: dict[str, Any] | None = None,
        timeout: int = _CONTROL_PLANE_TIMEOUT_SEC,
    ) -> dict[str, Any]:
        raw = self._raw_http_request(method, f"{self._endpoint}{path}", payload=payload, timeout=timeout)
        return json.loads(raw) if raw.lstrip().startswith("{") else {"raw": raw}

    def _compute_desired_network_policy(self, profile_cfg: dict[str, Any]) -> tuple[str | None, list[str]]:
        egress = str(profile_cfg.get("egress", "deny_all")).strip().lower()
        if egress == "allow_all":
            return None, []
        if egress == "deny_all":
            return compute_network_policy_hash("daytona", egress, [], ["0.0.0.0/0"]), []
        if egress == "proxy_only":
            hosts = get_configured_cloud_firewall_hosts(self._cfg, profile_cfg)
            if hosts:
                resolver = getattr(self, "_proxy_host_resolver", None)
                cidrs = resolve_proxy_ipv4_cidrs_for_hosts(
                    hosts,
                    "daytona",
                    max_entries=DAYTONA_MAX_NETWORK_ALLOW_LIST_ENTRIES,
                    resolver=resolver,
                )
                return compute_network_policy_hash("daytona", egress, cidrs, ["0.0.0.0/0"]), cidrs
            return compute_network_policy_hash("daytona", egress, [], ["0.0.0.0/0"]), []
        return None, []

    def _build_create_payload(
        self,
        agent_name: str,
        thread_key: str,
        profile_name: str,
        explicit_snapshot: str | None,
        profile_cfg: dict[str, Any],
        merged_env: dict[str, str],
        firewall_cidrs: list[str],
    ) -> tuple[dict[str, Any], bool]:
        bound_daytona_lease_token = False
        payload: dict[str, Any] = {
            "env": merged_env,
            "labels": {
                "autoorg.dev/agent": safe_token(agent_name),
                "autoorg.dev/thread": safe_token(thread_key),
                "autoorg.dev/profile": safe_token(profile_name),
            },
        }
        if explicit_snapshot:
            payload["snapshot"] = explicit_snapshot
        elif profile_cfg.get("image"):
            workdir = str(profile_cfg.get("workdir") or "/workspace")
            payload["buildInfo"] = {
                "dockerfileContent": build_daytona_dockerfile(str(profile_cfg["image"]), workdir),
            }

        target = str(self._cfg.get("target") or "").strip()
        if target:
            payload["target"] = target

        egress = str(profile_cfg.get("egress", "deny_all")).strip().lower()
        if egress == "deny_all":
            payload["networkBlockAll"] = True
        elif egress == "proxy_only" and firewall_cidrs:
            payload["networkAllowList"] = ",".join(firewall_cidrs)
            outbound_proxy = merged_env.get("HTTP_PROXY")
            if outbound_proxy:
                has_ext_or_pub = bool(str(self._cfg.get("proxy_public_url") or "").strip()) or bool(
                    str(self._cfg.get("external_proxy_url") or "").strip()
                )
                if not outbound_proxy.lower().startswith("https://") or has_ext_or_pub:
                    payload["outboundProxyUrl"] = outbound_proxy
                    if "://aorg:aorg_px_" in outbound_proxy:
                        bound_daytona_lease_token = True

        return payload, bound_daytona_lease_token

    def _build_create_failure_error(self, status_code: int, body_text: str, egress: str) -> SandboxError:
        detail = extract_provider_error_message(body_text)
        suffix = f": {detail}" if detail else ""
        if (
            egress.strip().lower() != "allow_all"
            and (
                status_code in (400, 403)
                or "network access is restricted" in detail.lower()
                or "cannot be overridden" in detail.lower()
            )
        ):
            return SandboxError(
                "PROVIDER_ERROR",
                f"Daytona rejected sandbox creation with egress='{egress}' (HTTP {status_code}){suffix}. "
                "Your Daytona organization tier may restrict sandbox-level network allow-lists or overrides (Daytona Tier 3/4 is required for custom networkAllowList/domainAllowList). "
                "Use a Daytona tier that permits sandbox network overrides, or configure egress='allow_all'.",
            )
        return SandboxError("PROVIDER_ERROR", f"Failed to create Daytona sandbox (HTTP {status_code}){suffix}")

    def _probe_remote_sandbox(self, sandbox_id: str) -> tuple[bool, str | None, str | None]:
        try:
            resp = self._api_json("GET", f"/sandbox/{quote(sandbox_id, safe='')}")
        except HTTPError as err:
            if err.code in _STALE_STATUS_CODES:
                return False, None, None
            return True, None, None
        except Exception:
            return True, None, None
        raw_state = resp.get("state")
        state = raw_state.strip() if isinstance(raw_state, str) and raw_state.strip() else None
        if state is not None and state.lower() in _TERMINAL_DEAD_STATES:
            return False, state, None
        return True, state, _try_extract_toolbox_url(resp)

    def _try_ensure_remote_sandbox_started(
        self,
        sandbox_id: str,
        initial_state: str,
        initial_toolbox_url: str | None,
    ) -> tuple[bool, str | None, bool, str | None]:
        try:
            state = initial_state.strip()
            low = state.lower()
            if low == "started":
                return True, initial_toolbox_url, False, None
            if low in _TERMINAL_DEAD_STATES:
                return False, None, False, f"sandbox is in terminal state '{state}'"

            if low == "stopping":
                settled_state, settled_url = self._wait_while_stopping(sandbox_id)
                if not settled_state or settled_state.lower() in _TERMINAL_DEAD_STATES:
                    return False, None, False, f"sandbox entered terminal state '{settled_state or 'unknown'}'"
                if settled_state.lower() == "started":
                    resolved_url = settled_url or self._fetch_toolbox_proxy_url(sandbox_id)
                    return True, resolved_url, False, None
                state = settled_state
                low = state.lower()

            if low == "stopped":
                started_url = self._start_remote_sandbox(sandbox_id)
                return True, started_url, True, None

            ready_url = self._wait_for_sandbox_started(sandbox_id, state)
            if not ready_url:
                ready_url = self._fetch_toolbox_proxy_url(sandbox_id)
            return True, ready_url, False, None
        except Exception as exc:
            return False, None, False, str(exc)

    def _wait_while_stopping(self, sandbox_id: str) -> tuple[str | None, str | None]:
        deadline = time.monotonic() + self._wait_timeout_sec
        attempt = 0
        while True:
            if time.monotonic() >= deadline:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"Timed out waiting for Daytona sandbox '{sandbox_id}' to finish stopping after {self._wait_timeout_sec}s.",
                )
            delay = 0.2 if attempt < 5 else (0.5 if attempt < 15 else 1.0)
            attempt += 1
            remaining = deadline - time.monotonic()
            if remaining > 0:
                time.sleep(min(delay, remaining))
            try:
                resp = self._api_json("GET", f"/sandbox/{quote(sandbox_id, safe='')}")
            except HTTPError as err:
                body_text = ""
                try:
                    body_text = err.read().decode("utf-8", errors="replace")
                except Exception:
                    pass
                detail = extract_provider_error_message(body_text)
                suffix = f": {detail}" if detail else ""
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"Failed to poll stopping Daytona sandbox '{sandbox_id}' (HTTP {err.code}){suffix}.",
                ) from err
            state = resp.get("state")
            if isinstance(state, str) and state.strip() and state.strip().lower() != "stopping":
                return state.strip(), _try_extract_toolbox_url(resp)

    def _start_remote_sandbox(self, sandbox_id: str) -> str | None:
        try:
            resp = self._api_json("POST", f"/sandbox/{quote(sandbox_id, safe='')}/start", payload={})
        except HTTPError as err:
            body_text = ""
            try:
                body_text = err.read().decode("utf-8", errors="replace")
            except Exception:
                pass
            detail = extract_provider_error_message(body_text)
            suffix = f": {detail}" if detail else ""
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Failed to start Daytona sandbox '{sandbox_id}' (HTTP {err.code}){suffix}.",
            ) from err
        toolbox_proxy_url = _try_extract_toolbox_url(resp)
        state = resp.get("state")
        if isinstance(state, str) and state.strip().lower() == "started":
            return toolbox_proxy_url or self._fetch_toolbox_proxy_url(sandbox_id)
        initial_state = state.strip() if isinstance(state, str) and state.strip() else "starting"
        ready_url = self._wait_for_sandbox_started(sandbox_id, initial_state)
        return ready_url or toolbox_proxy_url or self._fetch_toolbox_proxy_url(sandbox_id)

    def _wait_for_sandbox_started(self, sandbox_id: str, initial_state: str) -> str | None:
        if initial_state.lower() in _TERMINAL_DEAD_STATES:
            raise SandboxError("PROVIDER_ERROR", f"Daytona sandbox '{sandbox_id}' entered terminal state '{initial_state}'.")
        deadline = time.monotonic() + self._wait_timeout_sec
        attempt = 0
        last_state = initial_state
        while True:
            if time.monotonic() >= deadline:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"Timed out waiting for Daytona sandbox '{sandbox_id}' to reach 'started' state after {self._wait_timeout_sec}s (last state: '{last_state}').",
                )
            delay = 0.2 if attempt < 5 else (0.5 if attempt < 15 else 1.0)
            attempt += 1
            remaining = deadline - time.monotonic()
            if remaining > 0:
                time.sleep(min(delay, remaining))
            try:
                resp = self._api_json("GET", f"/sandbox/{quote(sandbox_id, safe='')}")
            except HTTPError as err:
                body_text = ""
                try:
                    body_text = err.read().decode("utf-8", errors="replace")
                except Exception:
                    pass
                detail = extract_provider_error_message(body_text)
                suffix = f": {detail}" if detail else ""
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"Failed to poll Daytona sandbox '{sandbox_id}' (HTTP {err.code}){suffix}.",
                ) from err
            state = resp.get("state")
            if isinstance(state, str) and state.strip():
                last_state = state.strip()
                low = last_state.lower()
                if low == "started":
                    return _try_extract_toolbox_url(resp)
                if low in _TERMINAL_DEAD_STATES:
                    reason = str(resp.get("errorReason") or "").strip()
                    suffix = f": {reason}" if reason else ""
                    raise SandboxError(
                        "PROVIDER_ERROR",
                        f"Daytona sandbox '{sandbox_id}' failed to start (state='{last_state}'{suffix}).",
                    )

    def _fetch_toolbox_proxy_url(self, sandbox_id: str) -> str:
        try:
            resp = self._api_json("GET", f"/sandbox/{quote(sandbox_id, safe='')}/toolbox-proxy-url")
        except HTTPError as err:
            body_text = ""
            try:
                body_text = err.read().decode("utf-8", errors="replace")
            except Exception:
                pass
            detail = extract_provider_error_message(body_text)
            suffix = f": {detail}" if detail else ""
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Failed to retrieve Daytona toolbox proxy URL for sandbox '{sandbox_id}' (HTTP {err.code}){suffix}.",
            ) from err
        url = _try_extract_toolbox_url(resp)
        if not url:
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Daytona toolbox-proxy-url response for sandbox '{sandbox_id}' did not include a 'url' field.",
            )
        return url

    def _delete_remote_sandbox(self, sandbox_id: str) -> None:
        try:
            self._api_json("DELETE", f"/sandbox/{quote(sandbox_id, safe='')}")
        except HTTPError as err:
            if err.code == 404:
                return
            body_text = ""
            try:
                body_text = err.read().decode("utf-8", errors="replace")
            except Exception:
                pass
            detail = extract_provider_error_message(body_text)
            suffix = f": {detail}" if detail else ""
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Failed to destroy Daytona sandbox '{sandbox_id}' (HTTP {err.code}){suffix}.",
            ) from err

    def _snapshot_remote_sandbox(self, sandbox_id: str) -> str:
        try:
            resp = self._api_json("POST", f"/sandbox/{quote(sandbox_id, safe='')}/snapshot", payload={})
        except HTTPError as err:
            body_text = ""
            try:
                body_text = err.read().decode("utf-8", errors="replace")
            except Exception:
                pass
            detail = extract_provider_error_message(body_text)
            suffix = f": {detail}" if detail else ""
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Daytona snapshot failed for sandbox '{sandbox_id}' (HTTP {err.code}){suffix}; refusing to fabricate a snapshot ID.",
            ) from err
        snap_id = resp.get("snapshotId") or resp.get("id") or resp.get("name") or resp.get("snapshot")
        if not isinstance(snap_id, str) or not snap_id.strip():
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Daytona snapshot response for sandbox '{sandbox_id}' did not return a snapshotId.",
            )
        return snap_id.strip()

    @staticmethod
    def _is_live_lease_state(state: str | None) -> bool:
        return str(state or "").lower() in ("running", "snapshotted")

    def acquire(
        self,
        agent_name: str,
        thread_key: str,
        profile_name: str,
        profile_cfg: dict[str, Any],
    ) -> tuple[Any, SandboxLeaseRef, bool, bool]:
        _validate_cloud_egress("daytona", self._cfg, profile_cfg)
        lock = self._get_sandbox_lock(agent_name, thread_key)
        with lock:
            return self._acquire_under_lock(agent_name, thread_key, profile_name, profile_cfg)

    def _acquire_under_lock(
        self,
        agent_name: str,
        thread_key: str,
        profile_name: str,
        profile_cfg: dict[str, Any],
    ) -> tuple[Any, SandboxLeaseRef, bool, bool]:
        existing = self._lease_store.load(agent_name, thread_key)
        profile_hash = compute_profile_hash(profile_cfg, self._base_dir)
        runtime_policy_hash = compute_runtime_policy_hash(profile_cfg)
        requested_egress = str(profile_cfg.get("egress", "deny_all")).strip().lower()
        network_policy_hash, firewall_cidrs = self._compute_desired_network_policy(profile_cfg)

        existing_is_live = existing is not None and self._is_live_lease_state(existing.state)
        probed_state: str | None = None
        probed_toolbox_url: str | None = None
        restarted_on_acquire = False
        failed_start_sandbox_id: str | None = None
        if existing_is_live:
            exists, probed_state, probed_toolbox_url = self._probe_remote_sandbox(existing.sandbox_id)
            if not exists:
                stale_sbx = self._active.pop((agent_name, thread_key), None)
                if stale_sbx is not None:
                    stale_sbx.revoke_hooks()
                self._record_audit(
                    "lifecycle",
                    agent_name,
                    thread_key,
                    f"Detected stale Daytona sandbox '{existing.sandbox_id}' during acquire; provisioning replacement.",
                )
                existing_is_live = False
                existing.state = "terminated"

        if (
            existing_is_live
            and requested_egress in ("deny_all", "proxy_only")
            and (
                existing.profile_hash != profile_hash
                or existing.metadata.get("networkPolicyHash") != network_policy_hash
            )
        ):
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Existing Daytona sandbox '{existing.sandbox_id}' does not match the requested profile/network policy under egress='{requested_egress}'. "
                "Destroy the existing sandbox lease before re-acquiring with the updated egress policy.",
            )

        is_daytona_token_bound = (
            existing_is_live
            and str(existing.metadata.get("daytonaProxyTokenBound") or "").lower() == "true"
        )
        reusable_token_bound_sbx: DaytonaSandbox | None = None
        if is_daytona_token_bound:
            active_sbx = self._active.get((agent_name, thread_key))
            if (
                active_sbx is not None
                and active_sbx._hooks is not None
                and active_sbx.sandbox_id == existing.sandbox_id
                and active_sbx.current_lease.profile_hash == profile_hash
                and active_sbx.current_lease.metadata.get("networkPolicyHash") == network_policy_hash
                and active_sbx.current_lease.metadata.get("runtimePolicyHash") == runtime_policy_hash
            ):
                identity_still_fresh = not has_cloud_identity(profile_cfg)
                if has_cloud_identity(profile_cfg):
                    cid = profile_cfg.get("cloud_identity") or {}
                    ttl_sec = max(60, int(cid.get("token_ttl_sec") or cid.get("token_ttl_seconds") or 600))
                    max_reuse_sec = max(10, ttl_sec - 60)
                    identity_still_fresh = (time.monotonic() - active_sbx._hooks_attached_monotonic) < max_reuse_sec
                if identity_still_fresh:
                    reusable_token_bound_sbx = active_sbx

            if reusable_token_bound_sbx is None:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"Existing Daytona sandbox '{existing.sandbox_id}' was created with an immutable outboundProxyUrl lease token whose runtime policy, live hook state, or identity TTL can no longer be reused safely. "
                    "Destroy and recreate the sandbox lease so Daytona receives a fresh outboundProxyUrl.",
                )

        if existing_is_live and probed_state and probed_state.lower() != "started":
            started, started_url, restarted, start_error = self._try_ensure_remote_sandbox_started(
                existing.sandbox_id, probed_state, probed_toolbox_url
            )
            if started:
                probed_toolbox_url = started_url or probed_toolbox_url
                restarted_on_acquire = restarted
                if restarted:
                    self._record_audit(
                        "lifecycle",
                        agent_name,
                        thread_key,
                        f"Restarted stopped Daytona sandbox '{existing.sandbox_id}' during acquire.",
                    )
            else:
                failed_start_sandbox_id = existing.sandbox_id
                stale_sbx = self._active.pop((agent_name, thread_key), None)
                if stale_sbx is not None:
                    stale_sbx.revoke_hooks()
                self._record_audit(
                    "lifecycle",
                    agent_name,
                    thread_key,
                    f"Failed to start stopped Daytona sandbox '{existing.sandbox_id}' during acquire ({start_error or 'unknown error'}); provisioning replacement.",
                )
                existing_is_live = False
                is_daytona_token_bound = False
                reusable_token_bound_sbx = None
                existing.state = "terminated"

        if is_daytona_token_bound and reusable_token_bound_sbx is not None:
            if probed_toolbox_url:
                reusable_token_bound_sbx._toolbox_proxy_url = probed_toolbox_url
                reusable_token_bound_sbx.current_lease.metadata["toolboxProxyUrl"] = probed_toolbox_url
            if (
                restarted_on_acquire
                and reusable_token_bound_sbx._hooks is not None
                and reusable_token_bound_sbx._hooks.proxy_ca_pem
            ):
                with reusable_token_bound_sbx._suppress_recovery():
                    ca_res = reusable_token_bound_sbx._exec_internal(
                        build_provision_proxy_ca_cmd(reusable_token_bound_sbx._hooks.proxy_ca_pem),
                        working_directory=None,
                        timeout_sec=30,
                        extra_env=None,
                        cwd_override=None,
                        allow_recovery=False,
                    )
                    if ca_res.exit_code != 0:
                        detail = ca_res.stderr or ca_res.stdout
                        raise SandboxError(
                            "PROVIDER_ERROR",
                            f"Failed to provision proxy CA bundle in Daytona sandbox '{reusable_token_bound_sbx.sandbox_id}': {detail}",
                        )
            reusable_token_bound_sbx.current_lease.state = "running"
            reusable_token_bound_sbx.current_lease.last_active_utc = utc_now_iso()
            self._lease_store.save(reusable_token_bound_sbx.current_lease)
            return reusable_token_bound_sbx, reusable_token_bound_sbx.current_lease, False, False

        needs_create = not existing_is_live
        sbx, lease, hydrated = self._provision_sandbox(
            agent_name,
            thread_key,
            profile_name,
            profile_cfg,
            existing,
            needs_create,
            profile_hash,
            runtime_policy_hash,
            network_policy_hash,
            firewall_cidrs,
            override_toolbox_proxy_url=probed_toolbox_url,
            target_sandbox=None,
        )
        if failed_start_sandbox_id and failed_start_sandbox_id != lease.sandbox_id:
            self._try_delete_replaced_sandbox(failed_start_sandbox_id, agent_name, thread_key)
        return sbx, lease, needs_create, hydrated

    def _recover_stale_sandbox(self, sandbox: DaytonaSandbox, profile_cfg: dict[str, Any], failed_sandbox_id: str) -> None:
        lock = self._get_sandbox_lock(sandbox.agent_name, sandbox.thread_key)
        with lock:
            if sandbox.sandbox_id != failed_sandbox_id:
                return
            self._replace_stale_sandbox_under_lock(sandbox, profile_cfg, failed_sandbox_id)

    def _recover_stopped_sandbox(self, sandbox: DaytonaSandbox, profile_cfg: dict[str, Any], failed_sandbox_id: str) -> None:
        lock = self._get_sandbox_lock(sandbox.agent_name, sandbox.thread_key)
        with lock:
            if sandbox.sandbox_id != failed_sandbox_id:
                return
            should_delete_old = False
            exists, probed_state, probed_toolbox_url = self._probe_remote_sandbox(failed_sandbox_id)
            if exists:
                if probed_state and probed_state.lower() == "started":
                    if probed_toolbox_url:
                        sandbox._toolbox_proxy_url = probed_toolbox_url
                    return
                start_state = probed_state or "stopped"
                started, started_url, restarted, start_error = self._try_ensure_remote_sandbox_started(
                    failed_sandbox_id, start_state, probed_toolbox_url
                )
                if started:
                    if started_url:
                        sandbox._toolbox_proxy_url = started_url
                        sandbox.current_lease.metadata["toolboxProxyUrl"] = started_url
                    sandbox.current_lease.state = "running"
                    sandbox.current_lease.last_active_utc = utc_now_iso()
                    self._lease_store.save(sandbox.current_lease)
                    if restarted and sandbox._hooks is not None and sandbox._hooks.proxy_ca_pem:
                        with sandbox._suppress_recovery():
                            ca_res = sandbox._exec_internal(
                                build_provision_proxy_ca_cmd(sandbox._hooks.proxy_ca_pem),
                                working_directory=None,
                                timeout_sec=30,
                                extra_env=None,
                                cwd_override=None,
                                allow_recovery=False,
                            )
                            if ca_res.exit_code != 0:
                                detail = ca_res.stderr or ca_res.stdout
                                raise SandboxError(
                                    "PROVIDER_ERROR",
                                    f"Failed to provision proxy CA bundle in Daytona sandbox '{failed_sandbox_id}': {detail}",
                                )
                    self._record_audit(
                        "lifecycle",
                        sandbox.agent_name,
                        sandbox.thread_key,
                        f"Restarted stopped Daytona sandbox '{failed_sandbox_id}' during exec.",
                    )
                    return
                should_delete_old = True
                self._record_audit(
                    "lifecycle",
                    sandbox.agent_name,
                    sandbox.thread_key,
                    f"Failed to start stopped Daytona sandbox '{failed_sandbox_id}' during exec ({start_error or 'unknown error'}); provisioning replacement.",
                )
            self._replace_stale_sandbox_under_lock(sandbox, profile_cfg, failed_sandbox_id)
            if should_delete_old and sandbox.sandbox_id != failed_sandbox_id:
                self._try_delete_replaced_sandbox(failed_sandbox_id, sandbox.agent_name, sandbox.thread_key)

    def _try_delete_replaced_sandbox(self, old_sandbox_id: str, agent_name: str, thread_key: str) -> None:
        try:
            self._delete_remote_sandbox(old_sandbox_id)
        except Exception as exc:
            self._record_audit(
                "lifecycle",
                agent_name,
                thread_key,
                f"Best-effort cleanup of replaced Daytona sandbox '{old_sandbox_id}' failed: {exc}",
            )

    def _replace_stale_sandbox_under_lock(self, sandbox: DaytonaSandbox, profile_cfg: dict[str, Any], failed_sandbox_id: str) -> None:
        self._active.pop((sandbox.agent_name, sandbox.thread_key), None)
        sandbox.revoke_hooks()

        stored = self._lease_store.load(sandbox.agent_name, sandbox.thread_key) or sandbox.current_lease
        stored.state = "terminated"
        profile_hash = compute_profile_hash(profile_cfg, self._base_dir)
        runtime_policy_hash = compute_runtime_policy_hash(profile_cfg)
        network_policy_hash, firewall_cidrs = self._compute_desired_network_policy(profile_cfg)

        _, new_lease, hydrated = self._provision_sandbox(
            sandbox.agent_name,
            sandbox.thread_key,
            sandbox.profile_name,
            profile_cfg,
            stored,
            True,
            profile_hash,
            runtime_policy_hash,
            network_policy_hash,
            firewall_cidrs,
            override_toolbox_proxy_url=None,
            target_sandbox=sandbox,
        )
        self._record_audit(
            "lifecycle",
            sandbox.agent_name,
            sandbox.thread_key,
            f"Recovered stale Daytona sandbox '{failed_sandbox_id}' -> '{new_lease.sandbox_id}' (hydrated={hydrated}).",
        )

    def _provision_sandbox(
        self,
        agent_name: str,
        thread_key: str,
        profile_name: str,
        profile_cfg: dict[str, Any],
        existing: SandboxLeaseRef | None,
        needs_create: bool,
        profile_hash: str,
        runtime_policy_hash: str,
        network_policy_hash: str | None,
        firewall_cidrs: list[str],
        override_toolbox_proxy_url: str | None,
        target_sandbox: DaytonaSandbox | None,
    ) -> tuple[DaytonaSandbox, SandboxLeaseRef, bool]:
        now = utc_now_iso()
        sandbox_id = (
            existing.sandbox_id
            if (not needs_create and existing is not None)
            else compute_sandbox_id("daytona", agent_name, thread_key, self._org_scope)
        )
        migrations = (
            (existing.migration_count + 1)
            if (existing and existing.host_node != self._host_node)
            else (existing.migration_count if existing else 0)
        )
        hooks = self._attach_hooks(profile_cfg, agent_name, thread_key) if self._attach_hooks else None
        created_remote_id: str | None = None
        try:
            merged_env = _build_merged_remote_env(profile_cfg, self._cfg, hooks, None)
            bound_daytona_lease_token = False
            toolbox_proxy_url = (
                None
                if needs_create
                else (
                    override_toolbox_proxy_url
                    or (existing.metadata.get("toolboxProxyUrl") if existing and existing.metadata else None)
                )
            )

            if needs_create:
                explicit_snapshot = (
                    (existing.snapshot_id if existing else None)
                    or str(self._cfg.get("snapshot") or "").strip()
                    or None
                )
                create_payload, bound_daytona_lease_token = self._build_create_payload(
                    agent_name,
                    thread_key,
                    profile_name,
                    explicit_snapshot,
                    profile_cfg,
                    merged_env,
                    firewall_cidrs,
                )
                try:
                    resp = self._api_json("POST", "/sandbox", payload=create_payload)
                except HTTPError as err:
                    body_text = ""
                    try:
                        body_text = err.read().decode("utf-8", errors="replace")
                    except Exception:
                        pass
                    raise self._build_create_failure_error(
                        err.code, body_text, str(profile_cfg.get("egress", "deny_all"))
                    ) from err

                if isinstance(resp.get("id"), str) and resp["id"].strip():
                    sandbox_id = resp["id"].strip()
                created_remote_id = sandbox_id
                toolbox_proxy_url = _try_extract_toolbox_url(resp) or toolbox_proxy_url
                state = resp.get("state")
                if isinstance(state, str) and state.strip() and state.strip().lower() != "started":
                    ready_url = self._wait_for_sandbox_started(sandbox_id, state.strip())
                    toolbox_proxy_url = ready_url or toolbox_proxy_url

            if not toolbox_proxy_url:
                toolbox_proxy_url = self._fetch_toolbox_proxy_url(sandbox_id)

            readonly_set: set[str] = set()
            if not needs_create and existing and existing.metadata.get("readonlyPaths"):
                try:
                    readonly_set.update(json.loads(existing.metadata["readonlyPaths"]))
                except Exception:
                    pass

            meta: dict[str, str] = dict(existing.metadata) if (not needs_create and existing and existing.metadata) else {}
            if network_policy_hash:
                meta["networkPolicyHash"] = network_policy_hash
            else:
                meta.pop("networkPolicyHash", None)
            meta["runtimePolicyHash"] = runtime_policy_hash
            if bound_daytona_lease_token:
                meta["daytonaProxyTokenBound"] = "true"
            elif needs_create:
                meta.pop("daytonaProxyTokenBound", None)
            if toolbox_proxy_url:
                meta["toolboxProxyUrl"] = toolbox_proxy_url

            lease = SandboxLeaseRef(
                agent_name=agent_name,
                thread_key=thread_key,
                profile_name=profile_name,
                profile_hash=profile_hash,
                backend="daytona",
                sandbox_id=sandbox_id,
                host_node=self._host_node,
                state="running",
                snapshot_id=existing.snapshot_id if existing else None,
                workspace_archive_file_id=existing.workspace_archive_file_id if existing else None,
                workspace_archive_scope=existing.workspace_archive_scope if existing else None,
                migration_count=migrations,
                created_at_utc=existing.created_at_utc if existing else now,
                last_active_utc=now,
                metadata=meta,
            )

            if target_sandbox is not None:
                target_sandbox.apply_recovered_state(lease, hooks, toolbox_proxy_url, readonly_set)
                sbx = target_sandbox
            else:
                sbx = DaytonaSandbox(self, profile_cfg, readonly_set, lease, hooks, toolbox_proxy_url)

            hydrated = False
            with sbx._suppress_recovery():
                if needs_create:
                    sbx._ensure_workdir()

                if hooks is not None and hooks.proxy_ca_pem:
                    ca_res = sbx._exec_internal(
                        build_provision_proxy_ca_cmd(hooks.proxy_ca_pem),
                        working_directory=None,
                        timeout_sec=30,
                        extra_env=None,
                        cwd_override=None,
                        allow_recovery=False,
                    )
                    if ca_res.exit_code != 0:
                        detail = ca_res.stderr or ca_res.stdout
                        raise SandboxError(
                            "PROVIDER_ERROR",
                            f"Failed to provision proxy CA bundle in Daytona sandbox '{sandbox_id}': {detail}",
                        )

                if (
                    needs_create
                    and existing is not None
                    and existing.workspace_archive_file_id
                    and self._file_store is not None
                ):
                    scope = existing.workspace_archive_scope or archive_scope(agent_name, self._org_scope)
                    loaded = self._file_store.read_bytes(scope, existing.workspace_archive_file_id)
                    if loaded is not None:
                        _, tar_bytes = loaded
                        sbx.import_workspace_tar_gz(tar_bytes)
                        hydrated = True

                if needs_create and profile_cfg.get("seed_files"):
                    if hydrated:
                        ro_seeds = [sf for sf in (profile_cfg.get("seed_files") or []) if isinstance(sf, dict) and sf.get("readonly")]
                        seed_cfg = {**profile_cfg, "seed_files": ro_seeds} if ro_seeds else None
                    else:
                        seed_cfg = profile_cfg

                    if seed_cfg is not None:
                        _prepare_seed_targets_writable(sbx, self._base_dir, seed_cfg)
                        readonly_set.clear()
                        _apply_seed_files_to_remote(sbx, self._base_dir, self._file_store, seed_cfg, readonly_set)

                    if readonly_set:
                        _enforce_readonly_seed_files(sbx, sbx.workdir, readonly_set)
                        meta["readonlyPaths"] = json.dumps(sorted(readonly_set))
                        lease.metadata = meta

            sbx._last_exec_ts = None
            self._lease_store.save(lease)
            prev = self._active.get((agent_name, thread_key))
            if prev is not None and prev is not sbx:
                prev.revoke_hooks()
            self._active[(agent_name, thread_key)] = sbx
            return sbx, lease, hydrated
        except Exception:
            if hooks is not None:
                try:
                    hooks.revoke()
                except Exception:
                    pass
            if created_remote_id:
                try:
                    self._delete_remote_sandbox(created_remote_id)
                except Exception:
                    pass
            raise

    def snapshot(self, agent_name: str, thread_key: str) -> SandboxLeaseRef | None:
        sbx = self._active.get((agent_name, thread_key))
        if sbx is not None:
            return sbx.snapshot()
        existing = self._lease_store.load(agent_name, thread_key)
        if existing is None:
            return None
        snap_id = self._snapshot_remote_sandbox(existing.sandbox_id)
        existing.snapshot_id = snap_id
        existing.state = "snapshotted"
        existing.last_active_utc = utc_now_iso()
        self._lease_store.save(existing)
        return existing

    def destroy(self, agent_name: str, thread_key: str, purge_workspace: bool = False) -> bool:
        lock = self._get_sandbox_lock(agent_name, thread_key)
        with lock:
            sbx = self._active.pop((agent_name, thread_key), None)
            if sbx is not None:
                sbx.destroy(purge_workspace=purge_workspace)
                return True
            existing = self._lease_store.load(agent_name, thread_key)
            if existing is None:
                return False
            self._delete_remote_sandbox(existing.sandbox_id)
            if purge_workspace:
                self._lease_store.delete(agent_name, thread_key)
            else:
                existing.state = "terminated"
                existing.last_active_utc = utc_now_iso()
                self._lease_store.save(existing)
            return True

    def reap_idle(
        self,
        idle_ttl_sec: float,
        snapshot_on_idle: bool,
        is_turn_active: Callable[[str, str], bool] | None = None,
    ) -> int:
        cutoff = datetime.now(timezone.utc).timestamp() - idle_ttl_sec
        reaped = 0
        for candidate in self._lease_store.list_leases(None):
            if candidate.backend != self.backend_name:
                continue
            if not self._is_live_lease_state(candidate.state):
                continue
            if is_turn_active is not None and is_turn_active(candidate.agent_name, candidate.thread_key):
                continue

            lock = self._get_sandbox_lock(candidate.agent_name, candidate.thread_key)
            if not lock.acquire(blocking=False):
                continue
            try:
                if is_turn_active is not None and is_turn_active(candidate.agent_name, candidate.thread_key):
                    continue

                lease = self._lease_store.load(candidate.agent_name, candidate.thread_key)
                if lease is None or lease.backend != self.backend_name or not self._is_live_lease_state(lease.state):
                    continue

                active_sbx = self._active.get((lease.agent_name, lease.thread_key))
                stored_ts: float | None = None
                last_iso = lease.last_active_utc or lease.created_at_utc
                if last_iso:
                    try:
                        stored_ts = datetime.fromisoformat(last_iso.replace("Z", "+00:00")).timestamp()
                    except ValueError:
                        stored_ts = None
                exec_ts = getattr(active_sbx, "_last_exec_ts", None) if active_sbx is not None else None
                last_ts = exec_ts if (exec_ts is not None and (stored_ts is None or exec_ts > stored_ts)) else stored_ts
                if last_ts is None or last_ts >= cutoff:
                    continue

                snapshotted = False
                latest_lease = lease
                if snapshot_on_idle:
                    try:
                        if active_sbx is not None:
                            latest_lease = active_sbx.snapshot()
                        else:
                            snap_id = self._snapshot_remote_sandbox(lease.sandbox_id)
                            lease.snapshot_id = snap_id
                            lease.state = "snapshotted"
                            lease.last_active_utc = utc_now_iso()
                            self._lease_store.save(lease)
                            latest_lease = lease
                        snapshotted = bool(latest_lease.snapshot_id)
                        if not snapshotted:
                            continue
                    except Exception as exc:
                        self._record_audit(
                            "lifecycle",
                            lease.agent_name,
                            lease.thread_key,
                            f"Snapshot before idle reap failed for Daytona sandbox '{lease.sandbox_id}'; retaining sandbox: {exc}",
                        )
                        continue

                self._delete_remote_sandbox(latest_lease.sandbox_id)
                removed = self._active.pop((latest_lease.agent_name, latest_lease.thread_key), None)
                if removed is not None:
                    removed.revoke_hooks()

                latest_lease.state = "archived" if snapshotted else "terminated"
                latest_lease.last_active_utc = utc_now_iso()
                self._lease_store.save(latest_lease)
                self._record_audit(
                    "lifecycle",
                    latest_lease.agent_name,
                    latest_lease.thread_key,
                    f"Reaped idle Daytona sandbox '{latest_lease.sandbox_id}' (idle_ttl_sec={idle_ttl_sec}, snapshotted={snapshotted}).",
                )
                reaped += 1
            finally:
                lock.release()
        return reaped

    def list_leases(self, agent_name: str | None = None) -> list[SandboxLeaseRef]:
        return self._lease_store.list_leases(agent_name)

    def list_workspace_files(self, agent_name: str, thread_key: str, relative_path: str = ".") -> list[SandboxFileEntry] | None:
        sbx = self._active.get((agent_name, thread_key))
        return sbx.list_files(relative_path) if sbx is not None else None

    def read_workspace_file(self, agent_name: str, thread_key: str, relative_path: str, max_bytes: int = 256 * 1024) -> tuple[bytes, str] | None:
        sbx = self._active.get((agent_name, thread_key))
        return (sbx.read_file_bytes(relative_path, max_bytes), Path(relative_path).name) if sbx is not None else None

    def get_audit_events(self, agent_name: str | None = None, thread_key: str | None = None, limit: int = 200) -> list[SandboxAuditEvent]:
        return [
            e
            for e in self._audit
            if (not agent_name or e.agent_name == agent_name) and (not thread_key or e.thread_key == thread_key)
        ][-limit:]

    def revoke_active_identity(self, agent_name: str, thread_key: str) -> bool:
        sbx = self._active.get((agent_name, thread_key))
        if sbx is None:
            return False
        sbx.revoke_hooks()
        self._record_audit("identity_revoke", agent_name, thread_key, "Revoked active Daytona sandbox identity hooks.")
        return True

    def close(self) -> None:
        for sbx in self._active.values():
            sbx.revoke_hooks()
        self._active.clear()


def create_daytona_sandbox_provider(sandboxes_cfg: dict[str, Any], **kwargs: Any) -> DaytonaSandboxProvider:
    return DaytonaSandboxProvider(sandboxes_cfg, **kwargs)
