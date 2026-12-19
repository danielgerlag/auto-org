"""E2B sandbox provider using the platform API and envd Connect process protocol."""
from __future__ import annotations

import base64
from collections import deque
import json
import os
from pathlib import Path
import socket
import time
from typing import Any, Callable
from urllib.error import HTTPError, URLError
from urllib.parse import quote, urlsplit
from urllib.request import Request, urlopen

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
    utc_now_iso,
)
from .sandbox_cloud import (
    _BaseRemoteSandbox,
    _apply_seed_files_to_remote,
    _build_merged_remote_env,
)
from .sandbox_proxy import (
    build_provision_proxy_ca_cmd,
    compute_network_policy_hash,
    get_configured_cloud_firewall_hosts,
    resolve_proxy_ipv4_cidrs_for_hosts,
)
from .file_store import FileStore


_SANDBOX_API = "https://sandbox.e2b.app"
_SANDBOX_PORT = "49983"


def _connect_frame(payload: dict[str, Any]) -> bytes:
    encoded = json.dumps(payload, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
    return b"\x00" + len(encoded).to_bytes(4, "big") + encoded


def _read_exact(response: Any, size: int) -> bytes:
    chunks = bytearray()
    while len(chunks) < size:
        part = response.read(size - len(chunks))
        if not part:
            break
        chunks.extend(part)
    return bytes(chunks)


def _as_text(value: Any) -> str:
    if not isinstance(value, str) or not value:
        return ""
    try:
        return base64.b64decode(value, validate=True).decode("utf-8", errors="replace")
    except (ValueError, UnicodeDecodeError):
        return value


def _network_policy(
    profile_cfg: dict[str, Any],
    cfg: dict[str, Any],
    resolver: Callable[[str], list[str]] | None = None,
) -> dict[str, Any]:
    egress = str(profile_cfg.get("egress", "deny_all")).strip().lower()
    if egress not in ("deny_all", "proxy_only", "allow_all"):
        raise SandboxError("PROVIDER_ERROR", f"Unsupported E2B egress policy '{egress}'.")
    network: dict[str, Any] = {
        "allowOut": [],
        "denyOut": ["0.0.0.0/0", "::/0"] if egress != "allow_all" else [],
    }
    if egress == "proxy_only":
        firewall_hosts = get_configured_cloud_firewall_hosts(cfg, profile_cfg)
        if firewall_hosts:
            network["allowOut"] = resolve_proxy_ipv4_cidrs_for_hosts(firewall_hosts, "e2b", resolver=resolver)
        else:
            allowed: list[str] = []
            hosts = profile_cfg.get("allowed_hosts") or []
            if not isinstance(hosts, list) or not all(isinstance(host, str) and host.strip() for host in hosts):
                raise SandboxError("PROVIDER_ERROR", "E2B allowed_hosts must be an array of non-empty host strings.")
            allowed.extend(host.strip() for host in hosts)
            for credential in profile_cfg.get("credentials") or []:
                if not isinstance(credential, dict):
                    continue
                credential_hosts = credential.get("hosts") or []
                if not isinstance(credential_hosts, list) or not all(isinstance(host, str) and host.strip() for host in credential_hosts):
                    raise SandboxError("PROVIDER_ERROR", "E2B credential hosts must be an array of non-empty host strings.")
                allowed.extend(host.strip() for host in credential_hosts)
            network["allowOut"] = list(dict.fromkeys(allowed))
    return {
        "allow_internet_access": egress == "allow_all",
        "network": network,
    }


class E2BSandboxProvider:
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
        http_open: Callable[..., Any] | None = None,
    ) -> None:
        self._cfg = sandboxes_cfg
        self._base_dir = base_dir
        self._lease_store = lease_store
        self._file_store = file_store
        self._host_node = host_node
        self._on_audit_event = on_audit_event
        self._attach_hooks = attach_runtime_hooks
        self._org_scope = (org_scope or "").strip() or None
        self._endpoint = str(
            sandboxes_cfg.get("pool_management_endpoint")
            or sandboxes_cfg.get("endpoint")
            or sandboxes_cfg.get("api_url")
            or os.environ.get("E2B_API_URL")
            or "https://api.e2b.app"
        ).strip().rstrip("/")
        self._api_key = str(sandboxes_cfg.get("api_key") or os.environ.get("E2B_API_KEY") or "").strip()
        if not self._api_key:
            raise SandboxError("PROVIDER_ERROR", "E2B sandbox backend requires api_key or E2B_API_KEY.")
        self._open = http_open or urlopen
        self.backend_description = f"e2b ({self._endpoint})"
        self._active: dict[tuple[str, str], E2BSandbox] = {}
        self._audit: deque[SandboxAuditEvent] = deque(maxlen=1000)

    def _record_audit(
        self,
        kind: str,
        agent_name: str,
        thread_key: str,
        summary: str,
        attrs: dict[str, str] | None = None,
    ) -> None:
        event = SandboxAuditEvent(utc_now_iso(), kind, agent_name, thread_key, summary, attrs or {})
        self._audit.append(event)
        if self._on_audit_event is not None:
            self._on_audit_event(event)

    def _api_headers(self) -> dict[str, str]:
        return {"X-API-Key": self._api_key, "Content-Type": "application/json"}

    def _api_request(self, method: str, path: str, payload: dict[str, Any] | None = None) -> dict[str, Any]:
        body = json.dumps(payload).encode("utf-8") if payload is not None else None
        request = Request(f"{self._endpoint}{path}", data=body, headers=self._api_headers(), method=method)
        try:
            with self._open(request, timeout=120) as response:
                raw = response.read()
        except HTTPError as exc:
            try:
                detail = exc.read().decode("utf-8", errors="replace")
            except Exception:
                detail = str(exc)
            raise SandboxError("PROVIDER_ERROR", f"E2B API {method} {path} failed (HTTP {exc.code}): {detail}") from exc
        except URLError as exc:
            raise SandboxError("PROVIDER_ERROR", f"E2B API {method} {path} failed: {exc.reason}") from exc
        if not raw:
            return {}
        try:
            parsed = json.loads(raw.decode("utf-8"))
        except (UnicodeDecodeError, json.JSONDecodeError) as exc:
            raise SandboxError("PROVIDER_ERROR", f"E2B API {method} {path} returned invalid JSON.") from exc
        if not isinstance(parsed, dict):
            raise SandboxError("PROVIDER_ERROR", f"E2B API {method} {path} returned an invalid response.")
        return parsed

    def _process_headers(self, sandbox_id: str, token: str, content_type: str) -> dict[str, str]:
        return {
            "Connect-Protocol-Version": "1",
            "Content-Type": content_type,
            "E2b-Sandbox-Id": sandbox_id,
            "E2b-Sandbox-Port": _SANDBOX_PORT,
            "X-Access-Token": token,
        }

    def _send_signal(self, sandbox: E2BSandbox, pid: int, signal: str) -> None:
        body = json.dumps({"process": {"pid": pid}, "signal": signal}).encode("utf-8")
        request = Request(
            f"{_SANDBOX_API}/process.Process/SendSignal",
            data=body,
            headers=self._process_headers(sandbox.sandbox_id, sandbox._access_token, "application/json"),
            method="POST",
        )
        try:
            with self._open(request, timeout=5) as response:
                response.read()
        except HTTPError as exc:
            try:
                detail = exc.read().decode("utf-8", errors="replace")
            except Exception:
                detail = str(exc)
            if exc.code == 404:
                return
            raise SandboxError("PROVIDER_ERROR", f"E2B process signal {signal} failed (HTTP {exc.code}): {detail}") from exc

    def acquire(
        self,
        agent_name: str,
        thread_key: str,
        profile_name: str,
        profile_cfg: dict[str, Any],
    ) -> tuple[Any, SandboxLeaseRef, bool, bool]:
        network = _network_policy(profile_cfg, self._cfg, resolver=getattr(self, "_proxy_host_resolver", None))
        existing = self._lease_store.load(agent_name, thread_key)
        profile_hash = compute_profile_hash(profile_cfg, self._base_dir)
        requested_egress = str(profile_cfg.get("egress", "deny_all")).strip().lower()
        net_cfg = network.get("network") or {}
        network_policy_hash = (
            compute_network_policy_hash("e2b", requested_egress, list(net_cfg.get("allowOut") or []), list(net_cfg.get("denyOut") or []))
            if requested_egress in ("deny_all", "proxy_only")
            else None
        )
        if (
            existing is not None
            and requested_egress in ("deny_all", "proxy_only")
            and (
                existing.profile_hash != profile_hash
                or existing.metadata.get("networkPolicyHash") != network_policy_hash
            )
        ):
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Existing E2B sandbox '{existing.sandbox_id}' does not match the requested profile/network policy under egress='{requested_egress}'. "
                "Destroy the existing sandbox lease before re-acquiring with the updated egress policy.",
            )
        created = existing is None
        sandbox_id = existing.sandbox_id if existing else compute_sandbox_id("e2b", agent_name, thread_key, self._org_scope)
        now = utc_now_iso()
        readonly_set: set[str] = set()
        if existing and existing.metadata.get("readonlyPaths"):
            try:
                readonly_paths = json.loads(existing.metadata["readonlyPaths"])
            except (TypeError, ValueError) as exc:
                raise SandboxError("PROVIDER_ERROR", "E2B lease contains invalid readonlyPaths metadata.") from exc
            if not isinstance(readonly_paths, list) or not all(isinstance(path, str) for path in readonly_paths):
                raise SandboxError("PROVIDER_ERROR", "E2B lease contains invalid readonlyPaths metadata.")
            readonly_set.update(readonly_paths)
        hooks = self._attach_hooks(profile_cfg, agent_name, thread_key) if self._attach_hooks else None
        remote_created_id: str | None = None
        try:
            merged_env = _build_merged_remote_env(profile_cfg, self._cfg, hooks, None)
            if created:
                template_id = str(profile_cfg.get("image") or "").strip()
                if not template_id:
                    raise SandboxError("PROVIDER_ERROR", "E2B sandbox profiles require image to specify the E2B template ID.")
                raw_timeout = profile_cfg.get("timeout", self._cfg.get("timeout", 300))
                try:
                    timeout = int(raw_timeout)
                except (TypeError, ValueError) as exc:
                    raise SandboxError("PROVIDER_ERROR", "E2B sandbox timeout must be a positive number of seconds.") from exc
                if timeout <= 0:
                    raise SandboxError("PROVIDER_ERROR", "E2B sandbox timeout must be a positive number of seconds.")
                response = self._api_request(
                    "POST",
                    "/v2/sandboxes",
                    {
                        "templateID": template_id,
                        "timeout": timeout,
                        "envVars": merged_env,
                        **network,
                    },
                )
                response_id = response.get("sandboxID")
                if isinstance(response_id, str) and response_id.strip():
                    remote_created_id = response_id.strip()
            else:
                response = self._api_request(
                    "POST",
                    f"/v2/sandboxes/{quote(sandbox_id, safe='')}/connect",
                )
            returned_id = response.get("sandboxID")
            if isinstance(returned_id, str) and returned_id.strip():
                sandbox_id = returned_id.strip()
                if created:
                    remote_created_id = sandbox_id
            token = response.get("envdAccessToken")
            if not isinstance(token, str) or not token:
                raise SandboxError("PROVIDER_ERROR", "E2B sandbox response did not include envdAccessToken.")
            lease_meta = dict(existing.metadata) if existing and existing.metadata else {}
            if network_policy_hash:
                lease_meta["networkPolicyHash"] = network_policy_hash
            lease = SandboxLeaseRef(
                agent_name=agent_name,
                thread_key=thread_key,
                profile_name=profile_name,
                profile_hash=profile_hash,
                backend="e2b",
                sandbox_id=sandbox_id,
                host_node=self._host_node,
                state="running",
                snapshot_id=existing.snapshot_id if existing else None,
                workspace_archive_file_id=existing.workspace_archive_file_id if existing else None,
                workspace_archive_scope=existing.workspace_archive_scope if existing else None,
                migration_count=(
                    existing.migration_count + 1
                    if existing and existing.host_node != self._host_node
                    else existing.migration_count if existing else 0
                ),
                created_at_utc=existing.created_at_utc if existing else now,
                last_active_utc=now,
                metadata=lease_meta,
            )
            sandbox = E2BSandbox(self, profile_cfg, readonly_set, lease, hooks, token)
            sandbox._ensure_workdir(merged_env)
            if hooks is not None and hooks.proxy_ca_pem:
                ca_res = sandbox.exec(build_provision_proxy_ca_cmd(hooks.proxy_ca_pem), timeout_sec=30)
                if ca_res.exit_code != 0:
                    raise SandboxError(
                        "PROVIDER_ERROR",
                        f"Failed to provision proxy CA bundle in E2B sandbox '{sandbox_id}': {ca_res.stderr}",
                    )
            if created and profile_cfg.get("seed_files"):
                _apply_seed_files_to_remote(sandbox, self._base_dir, self._file_store, profile_cfg, sandbox._readonly)
            if readonly_set:
                lease.metadata["readonlyPaths"] = json.dumps(sorted(readonly_set))
            self._lease_store.save(lease)
            previous = self._active.get((agent_name, thread_key))
            if previous is not None:
                previous.revoke_hooks()
            self._active[(agent_name, thread_key)] = sandbox
            self._record_audit("lifecycle", agent_name, thread_key, f"Acquired E2B sandbox '{sandbox_id}'.")
            return sandbox, lease, created, False
        except Exception as acquisition_error:
            cleanup_errors: list[Exception] = []
            if hooks is not None:
                try:
                    hooks.revoke()
                except Exception as cleanup_error:
                    cleanup_errors.append(cleanup_error)
            if remote_created_id is not None:
                try:
                    self._api_request("DELETE", f"/sandboxes/{quote(remote_created_id, safe='')}")
                except Exception as cleanup_error:
                    cleanup_errors.append(cleanup_error)
            if cleanup_errors:
                raise ExceptionGroup(
                    "E2B acquisition failed and cleanup was incomplete.",
                    [acquisition_error, *cleanup_errors],
                )
            raise

    def snapshot(self, agent_name: str, thread_key: str) -> SandboxLeaseRef | None:
        sandbox = self._active.get((agent_name, thread_key))
        return sandbox.snapshot() if sandbox is not None else self._lease_store.load(agent_name, thread_key)

    def destroy(self, agent_name: str, thread_key: str, purge_workspace: bool = False) -> bool:
        sandbox = self._active.pop((agent_name, thread_key), None)
        if sandbox is not None:
            sandbox.destroy(purge_workspace=purge_workspace)
            return True
        lease = self._lease_store.load(agent_name, thread_key)
        if lease is None:
            return False
        self._api_request("DELETE", f"/sandboxes/{quote(lease.sandbox_id, safe='')}")
        if purge_workspace:
            self._lease_store.delete(agent_name, thread_key)
        else:
            lease.state = "terminated"
            lease.last_active_utc = utc_now_iso()
            self._lease_store.save(lease)
        return True

    def list_leases(self, agent_name: str | None = None) -> list[SandboxLeaseRef]:
        return self._lease_store.list_leases(agent_name)

    def list_workspace_files(self, agent_name: str, thread_key: str, relative_path: str = ".") -> list[SandboxFileEntry] | None:
        sandbox = self._active.get((agent_name, thread_key))
        return sandbox.list_files(relative_path) if sandbox is not None else None

    def read_workspace_file(self, agent_name: str, thread_key: str, relative_path: str, max_bytes: int = 256 * 1024) -> tuple[bytes, str] | None:
        sandbox = self._active.get((agent_name, thread_key))
        return (sandbox.read_file_bytes(relative_path, max_bytes), Path(relative_path).name) if sandbox is not None else None

    def get_audit_events(self, agent_name: str | None = None, thread_key: str | None = None, limit: int = 200) -> list[SandboxAuditEvent]:
        return [
            event for event in self._audit
            if (not agent_name or event.agent_name == agent_name) and (not thread_key or event.thread_key == thread_key)
        ][-limit:]

    def revoke_active_identity(self, agent_name: str, thread_key: str) -> bool:
        sandbox = self._active.get((agent_name, thread_key))
        if sandbox is None:
            return False
        sandbox.revoke_hooks()
        return True

    def close(self) -> None:
        for sandbox in self._active.values():
            sandbox.revoke_hooks()
        self._active.clear()


class E2BSandbox(_BaseRemoteSandbox):
    def __init__(
        self,
        provider: E2BSandboxProvider,
        profile_cfg: dict[str, Any],
        readonly_set: set[str],
        lease: SandboxLeaseRef,
        hooks: SandboxRuntimeHooks | None,
        access_token: str,
    ) -> None:
        super().__init__(provider, profile_cfg, readonly_set, lease, hooks)
        self._access_token = access_token

    def _request_timeout(self, response: Any, deadline: float) -> None:
        remaining = max(0.01, deadline - time.monotonic())
        try:
            response.fp.raw._sock.settimeout(remaining)
        except (AttributeError, OSError):
            pass

    def _ensure_workdir(self, env: dict[str, str]) -> None:
        result = self._run_process("/bin/mkdir", ["-p", self.workdir], env, "/", 60)
        if result.exit_code != 0:
            raise SandboxError("PROVIDER_ERROR", f"Could not create E2B sandbox workdir '{self.workdir}': {result.stderr}")

    def exec(
        self,
        command: str,
        working_directory: str | None = None,
        timeout_sec: int = 60,
        extra_env: dict[str, str] | None = None,
    ) -> SandboxExecResult:
        exec_dir = self.workdir
        if working_directory:
            from .sandbox import resolve_jailed_posix_path

            exec_dir = resolve_jailed_posix_path(self.workdir, working_directory)[0]
        env = _build_merged_remote_env(self._profile, self._provider._cfg, self._hooks, extra_env)
        result = self._run_process("/bin/sh", ["-c", command], env, exec_dir, timeout_sec)
        self.current_lease.last_active_utc = utc_now_iso()
        self._provider._lease_store.save(self.current_lease)
        self._provider._record_audit(
            "exec",
            self.agent_name,
            self.thread_key,
            f"E2B process exit={result.exit_code} ({result.duration_ms}ms)",
        )
        return result

    def _run_process(
        self,
        cmd: str,
        args: list[str],
        env: dict[str, str],
        cwd: str,
        timeout_sec: int,
    ) -> SandboxExecResult:
        timeout = max(1, int(timeout_sec))
        started = time.monotonic()
        deadline = started + timeout
        request = Request(
            f"{_SANDBOX_API}/process.Process/Start",
            data=_connect_frame(
                {
                    "process": {"cmd": cmd, "args": args, "envs": env, "cwd": cwd},
                    "stdin": False,
                }
            ),
            headers=self._provider._process_headers(self.sandbox_id, self._access_token, "application/connect+json"),
            method="POST",
        )
        stdout = bytearray()
        stderr = bytearray()
        pid: int | None = None
        exit_code: int | None = None
        try:
            with self._provider._open(request, timeout=timeout) as response:
                while True:
                    self._request_timeout(response, deadline)
                    header = _read_exact(response, 5)
                    if not header:
                        break
                    if len(header) != 5:
                        raise SandboxError("PROVIDER_ERROR", "E2B returned a truncated Connect frame header.")
                    flags = header[0]
                    length = int.from_bytes(header[1:], "big")
                    payload = _read_exact(response, length)
                    if len(payload) != length:
                        raise SandboxError("PROVIDER_ERROR", "E2B returned a truncated Connect frame payload.")
                    try:
                        event = json.loads(payload.decode("utf-8"))
                    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
                        raise SandboxError("PROVIDER_ERROR", "E2B returned an invalid process event.") from exc
                    if flags == 2:
                        error = event.get("error") if isinstance(event, dict) else None
                        if isinstance(error, dict) or isinstance(event, dict) and event.get("code"):
                            err = error if isinstance(error, dict) else event
                            raise SandboxError(
                                "PROVIDER_ERROR",
                                f"E2B process RPC failed ({err.get('code', 'unknown')}): {err.get('message', '')}",
                            )
                        break
                    if flags != 0 or not isinstance(event, dict):
                        raise SandboxError("PROVIDER_ERROR", "E2B returned an unsupported Connect process frame.")
                    event_data = event.get("event")
                    if not isinstance(event_data, dict):
                        continue
                    start_event = event_data.get("start")
                    if isinstance(start_event, dict) and start_event.get("pid") is not None:
                        pid = int(start_event["pid"])
                    data_event = event_data.get("data")
                    if isinstance(data_event, dict):
                        stdout.extend(_as_text(data_event.get("stdout")).encode("utf-8"))
                        stderr.extend(_as_text(data_event.get("stderr")).encode("utf-8"))
                    end_event = event_data.get("end")
                    if isinstance(end_event, dict):
                        raw_code = end_event.get("exit_code", end_event.get("exitCode"))
                        exit_code = int(raw_code) if raw_code is not None else -1
                        if end_event.get("error") and not stderr:
                            stderr.extend(str(end_event["error"]).encode("utf-8"))
        except (TimeoutError, socket.timeout) as exc:
            if pid is None:
                raise SandboxError("PROVIDER_ERROR", "E2B process timed out before its PID was returned; it could not be stopped safely.") from exc
            try:
                self._provider._send_signal(self, pid, "SIGNAL_SIGTERM")
                time.sleep(0.1)
            except Exception as signal_exc:
                term_error = signal_exc
            else:
                term_error = None
            try:
                self._provider._send_signal(self, pid, "SIGNAL_SIGKILL")
            except Exception as signal_exc:
                if term_error is None:
                    term_error = signal_exc
            if term_error is not None:
                raise SandboxError("PROVIDER_ERROR", f"E2B process timed out and could not be stopped (pid {pid}): {term_error}") from term_error
            return SandboxExecResult(
                -1,
                stdout.decode("utf-8", errors="replace"),
                stderr.decode("utf-8", errors="replace") or f"Command timed out after {timeout_sec}s.",
                int((time.monotonic() - started) * 1000),
                True,
            )
        except HTTPError as exc:
            try:
                detail = exc.read().decode("utf-8", errors="replace")
            except Exception:
                detail = str(exc)
            raise SandboxError("PROVIDER_ERROR", f"E2B process start failed (HTTP {exc.code}): {detail}") from exc
        except URLError as exc:
            raise SandboxError("PROVIDER_ERROR", f"E2B process start failed: {exc.reason}") from exc
        if exit_code is None:
            raise SandboxError("PROVIDER_ERROR", "E2B process stream ended without a terminal event.")
        return SandboxExecResult(
            exit_code,
            stdout.decode("utf-8", errors="replace"),
            stderr.decode("utf-8", errors="replace"),
            int((time.monotonic() - started) * 1000),
        )

    def snapshot(self) -> SandboxLeaseRef:
        self._provider._api_request(
            "POST",
            f"/sandboxes/{quote(self.sandbox_id, safe='')}/pause",
            {"memory": True},
        )
        self.current_lease.state = "snapshotted"
        self.current_lease.last_active_utc = utc_now_iso()
        self._provider._lease_store.save(self.current_lease)
        self._provider._record_audit("lifecycle", self.agent_name, self.thread_key, f"Paused E2B sandbox '{self.sandbox_id}'.")
        return self.current_lease

    def destroy(self, purge_workspace: bool = False) -> None:
        self.revoke_hooks()
        self._provider._api_request("DELETE", f"/sandboxes/{quote(self.sandbox_id, safe='')}")
        if purge_workspace:
            self._provider._lease_store.delete(self.agent_name, self.thread_key)
        else:
            self.current_lease.state = "terminated"
            self.current_lease.last_active_utc = utc_now_iso()
            self._provider._lease_store.save(self.current_lease)
        self._provider._record_audit("lifecycle", self.agent_name, self.thread_key, f"Deleted E2B sandbox '{self.sandbox_id}'.")


def create_e2b_sandbox_provider(sandboxes_cfg: dict[str, Any], **kwargs: Any) -> E2BSandboxProvider:
    return E2BSandboxProvider(sandboxes_cfg, **kwargs)
