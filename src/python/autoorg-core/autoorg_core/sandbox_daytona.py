"""Native Daytona cloud sandbox provider for Python (`backend = "daytona"`).

Uses Daytona's native control-plane API (`POST /sandbox`, `GET /sandbox/{id}`,
`POST /sandbox/{id}/start`, `GET /sandbox/{id}/toolbox-proxy-url`, `POST /sandbox/{id}/snapshot`,
`DELETE /sandbox/{id}`) and executes commands through `{toolboxProxyUrl}/{sandboxId}/process/execute`
under `/bin/sh -c`.
"""
from __future__ import annotations

import json
import os
import shlex
import socket
import time
from typing import Any, Callable
from urllib.error import HTTPError, URLError
from urllib.parse import quote
from urllib.request import Request, urlopen

from .sandbox import (
    SandboxError,
    SandboxExecResult,
    SandboxLeaseRef,
    SandboxRuntimeHooks,
    compute_profile_hash,
    compute_sandbox_id,
    safe_token,
    utc_now_iso,
)
from .sandbox_base import (
    RecoverySuppression,
    SandboxProviderBase,
    ShellSandbox,
    apply_seed_files,
    enforce_readonly_seed_files,
    ensure_egress_policy_unchanged,
    error_detail,
    load_readonly_paths,
    prepare_seed_targets_writable,
    provision_proxy_ca,
    revoke_quietly,
    seed_entries,
    store_readonly_paths,
)
from .sandbox_cloud import _build_merged_remote_env, _validate_cloud_egress
from .sandbox_proxy import (
    DAYTONA_MAX_NETWORK_ALLOW_LIST_ENTRIES,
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


def _http_error_detail(err: HTTPError) -> str:
    try:
        return extract_provider_error_message(err.read().decode("utf-8", errors="replace"))
    except Exception:
        return ""


def _http_failure(action: str, err: HTTPError, note: str = "") -> SandboxError:
    detail = _http_error_detail(err)
    return SandboxError("PROVIDER_ERROR", f"{action} (HTTP {err.code}){f': {detail}' if detail else ''}{note}.")


class DaytonaSandbox(ShellSandbox):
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
        self._suppress_recovery = RecoverySuppression()

    def apply_recovered_state(
        self,
        new_lease: SandboxLeaseRef,
        new_hooks: SandboxRuntimeHooks | None,
        new_toolbox_proxy_url: str | None,
        new_readonly_set: set[str],
    ) -> None:
        self.current_lease = new_lease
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
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Could not create or write to Daytona workdir '{self.workdir}' in sandbox '{self.sandbox_id}': {error_detail(res)}. "
                "Configure profile 'image' (so Daytona builds with WORKDIR) or choose a writable 'workdir' (e.g. '/home/daytona/workspace').",
            )

    def _provision_proxy_ca(self) -> None:
        provision_proxy_ca(
            self._hooks,
            f"Daytona sandbox '{self.sandbox_id}'",
            lambda cmd, timeout: self._exec_internal(
                cmd, working_directory=None, timeout_sec=timeout, extra_env=None, cwd_override=None, allow_recovery=False
            ),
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
            allow_recovery=not self._suppress_recovery.is_active,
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
        exec_dir = cwd_override if cwd_override is not None else self._exec_dir(working_directory)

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
            detail = _http_error_detail(err)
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

    def snapshot(self) -> SandboxLeaseRef:
        with self._provider._gate(self.agent_name, self.thread_key):
            self._provider._ensure_not_replaced(self)
            return self._provider._snapshot_lease(self.current_lease)


class DaytonaSandboxProvider(SandboxProviderBase):
    backend_name = "daytona"

    def __init__(self, sandboxes_cfg: dict[str, Any], *, opener: Callable[..., Any] | None = None, **kwargs: Any) -> None:
        super().__init__(sandboxes_cfg, **kwargs)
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

    def _build_create_failure_error(self, status_code: int, detail: str, egress: str) -> SandboxError:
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
                raise _http_failure(f"Failed to poll stopping Daytona sandbox '{sandbox_id}'", err) from err
            state = resp.get("state")
            if isinstance(state, str) and state.strip() and state.strip().lower() != "stopping":
                return state.strip(), _try_extract_toolbox_url(resp)

    def _start_remote_sandbox(self, sandbox_id: str) -> str | None:
        try:
            resp = self._api_json("POST", f"/sandbox/{quote(sandbox_id, safe='')}/start", payload={})
        except HTTPError as err:
            raise _http_failure(f"Failed to start Daytona sandbox '{sandbox_id}'", err) from err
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
                raise _http_failure(f"Failed to poll Daytona sandbox '{sandbox_id}'", err) from err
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
            raise _http_failure(f"Failed to retrieve Daytona toolbox proxy URL for sandbox '{sandbox_id}'", err) from err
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
            raise _http_failure(f"Failed to destroy Daytona sandbox '{sandbox_id}'", err) from err

    def _snapshot_remote_sandbox(self, sandbox_id: str) -> str:
        try:
            resp = self._api_json("POST", f"/sandbox/{quote(sandbox_id, safe='')}/snapshot", payload={})
        except HTTPError as err:
            raise _http_failure(f"Daytona snapshot failed for sandbox '{sandbox_id}'", err, "; refusing to fabricate a snapshot ID") from err
        snap_id = resp.get("snapshotId") or resp.get("id") or resp.get("name") or resp.get("snapshot")
        if not isinstance(snap_id, str) or not snap_id.strip():
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Daytona snapshot response for sandbox '{sandbox_id}' did not return a snapshotId.",
            )
        return snap_id.strip()

    def _acquire_under_gate(
        self, agent_name: str, thread_key: str, profile_name: str, profile_cfg: dict[str, Any]
    ) -> tuple[Any, SandboxLeaseRef, bool, bool]:
        _validate_cloud_egress(self.backend_name, self._cfg, profile_cfg)
        existing = self._lease_store.load(agent_name, thread_key)
        profile_hash = compute_profile_hash(profile_cfg, self._base_dir)
        runtime_policy_hash = compute_runtime_policy_hash(profile_cfg)
        requested_egress = str(profile_cfg.get("egress", "deny_all")).strip().lower()
        network_policy_hash, firewall_cidrs = self._compute_desired_network_policy(profile_cfg)

        existing_is_live = existing is not None and self._is_live_state(existing.state)
        probed_state: str | None = None
        probed_toolbox_url: str | None = None
        restarted_on_acquire = False
        failed_start_sandbox_id: str | None = None
        if existing_is_live:
            exists, probed_state, probed_toolbox_url = self._probe_remote_sandbox(existing.sandbox_id)
            if not exists:
                stale_sbx = self._deactivate(agent_name, thread_key)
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

        if existing_is_live:
            ensure_egress_policy_unchanged(existing, profile_hash, network_policy_hash, requested_egress, "Daytona")

        is_daytona_token_bound = (
            existing_is_live
            and str(existing.metadata.get("daytonaProxyTokenBound") or "").lower() == "true"
        )
        reusable_token_bound_sbx: DaytonaSandbox | None = None
        if is_daytona_token_bound:
            active_sbx = self._get_active(agent_name, thread_key)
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
                stale_sbx = self._deactivate(agent_name, thread_key)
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
            if restarted_on_acquire:
                reusable_token_bound_sbx._provision_proxy_ca()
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
        with self._gate(sandbox.agent_name, sandbox.thread_key):
            if sandbox.sandbox_id != failed_sandbox_id:
                return
            self._replace_stale_sandbox_under_lock(sandbox, profile_cfg, failed_sandbox_id)

    def _recover_stopped_sandbox(self, sandbox: DaytonaSandbox, profile_cfg: dict[str, Any], failed_sandbox_id: str) -> None:
        with self._gate(sandbox.agent_name, sandbox.thread_key):
            if sandbox.sandbox_id != failed_sandbox_id:
                return
            self._load_recoverable_lease(sandbox, failed_sandbox_id, "Daytona")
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
                    if restarted:
                        sandbox._provision_proxy_ca()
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
        stored = self._load_recoverable_lease(sandbox, failed_sandbox_id, "Daytona")
        self._deactivate(sandbox.agent_name, sandbox.thread_key, only=sandbox)
        sandbox.revoke_hooks()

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
        sandbox_id = (
            existing.sandbox_id
            if (not needs_create and existing is not None)
            else compute_sandbox_id("daytona", agent_name, thread_key, self._org_scope)
        )
        hooks = self._mint_hooks(profile_cfg, agent_name, thread_key)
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
                    raise self._build_create_failure_error(
                        err.code, _http_error_detail(err), str(profile_cfg.get("egress", "deny_all"))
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

            readonly_set = set() if needs_create else load_readonly_paths(existing)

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

            lease = self._build_lease(
                agent_name, thread_key, profile_name, profile_hash, sandbox_id, existing, self._count_migrations(existing), meta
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

                sbx._provision_proxy_ca()

                tar_gz = self._load_archive(existing) if needs_create else None
                if tar_gz is not None:
                    sbx.import_workspace_tar_gz(tar_gz)
                    hydrated = True

                # A restored workspace keeps its own files, so only read-only seeds are written again.
                seeds = seed_entries(profile_cfg, readonly_only=hydrated) if needs_create else []
                if seeds:
                    # A snapshot can restore seeds that a previous run already made read-only.
                    prepare_seed_targets_writable(sbx, self._base_dir, seeds)
                    apply_seed_files(sbx, self._base_dir, self._file_store, seeds, readonly_set)
                    enforce_readonly_seed_files(sbx, readonly_set)
                    store_readonly_paths(meta, readonly_set)

            sbx._last_exec_ts = None
            self._lease_store.save(lease)
            self._activate(sbx)
            return sbx, lease, hydrated
        except Exception:
            revoke_quietly(hooks)
            if created_remote_id:
                try:
                    self._delete_remote_sandbox(created_remote_id)
                except Exception:
                    pass
            raise

    def snapshot(self, agent_name: str, thread_key: str) -> SandboxLeaseRef | None:
        sbx = self._get_active(agent_name, thread_key)
        if sbx is not None:
            return sbx.snapshot()
        with self._gate(agent_name, thread_key):
            existing = self._lease_store.load(agent_name, thread_key)
            return self._snapshot_lease(existing) if existing is not None else None

    def _snapshot_lease(self, lease: SandboxLeaseRef) -> SandboxLeaseRef:
        self._save_snapshotted(lease, self._snapshot_remote_sandbox(lease.sandbox_id))
        return lease

    def _destroy_backend(self, lease: SandboxLeaseRef, purge_workspace: bool) -> None:
        self._delete_remote_sandbox(lease.sandbox_id)

    def reap_idle(
        self,
        idle_ttl_sec: float,
        snapshot_on_idle: bool,
        is_turn_active: Callable[[str, str], bool] | None = None,
    ) -> int:
        def reap(lease: SandboxLeaseRef, _active: Any, _cutoff: float) -> bool:
            if snapshot_on_idle:
                try:
                    lease = self._snapshot_lease(lease)
                except Exception as exc:
                    self._record_audit(
                        "lifecycle",
                        lease.agent_name,
                        lease.thread_key,
                        f"Snapshot before idle reap failed for Daytona sandbox '{lease.sandbox_id}'; retaining sandbox: {exc}",
                    )
                    return False

            self._delete_remote_sandbox(lease.sandbox_id)
            removed = self._deactivate(lease.agent_name, lease.thread_key)
            if removed is not None:
                removed.revoke_hooks()
            lease.state = "archived" if snapshot_on_idle else "terminated"
            lease.last_active_utc = utc_now_iso()
            self._lease_store.save(lease)
            self._record_audit(
                "lifecycle",
                lease.agent_name,
                lease.thread_key,
                f"Reaped idle Daytona sandbox '{lease.sandbox_id}' (idle_ttl_sec={idle_ttl_sec}, snapshotted={snapshot_on_idle}).",
            )
            return True

        return self._reap_idle_leases(
            idle_ttl_sec, is_turn_active, lambda lease: self._is_live_state(lease.state), reap
        )
