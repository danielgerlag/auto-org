"""E2B sandbox provider using the platform API and envd Connect process protocol."""
from __future__ import annotations

import base64
from collections import deque
from contextlib import contextmanager
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import socket
import threading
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
_STALE_STATUS_CODES = frozenset({404, 502})


class _E2BStaleSandboxError(SandboxError):
    def __init__(self, status_code: int, message: str) -> None:
        super().__init__("PROVIDER_ERROR", message)
        self.status_code = status_code


def _parse_exit_status_from_error(error_text: str) -> int | None:
    trimmed = error_text.strip()
    prefix = "exit status "
    if trimmed.lower().startswith(prefix):
        try:
            return int(trimmed[len(prefix):].strip())
        except ValueError:
            return None
    return None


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
        "denyOut": ["0.0.0.0/0"] if egress != "allow_all" else [],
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
    backend_name = "e2b"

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
        self._sandbox_locks_guard = threading.Lock()
        self._sandbox_locks: dict[tuple[str, str], threading.Lock] = {}
        self._audit: deque[SandboxAuditEvent] = deque(maxlen=1000)

    def _get_sandbox_lock(self, agent_name: str, thread_key: str) -> threading.Lock:
        key = (agent_name, thread_key)
        with self._sandbox_locks_guard:
            lock = self._sandbox_locks.get(key)
            if lock is None:
                lock = threading.Lock()
                self._sandbox_locks[key] = lock
            return lock

    @staticmethod
    def _is_live_lease_state(state: str | None) -> bool:
        return str(state or "").lower() in ("running", "snapshotted")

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
            message = f"E2B API {method} {path} failed (HTTP {exc.code}): {detail}"
            if exc.code in _STALE_STATUS_CODES:
                raise _E2BStaleSandboxError(exc.code, message) from exc
            raise SandboxError("PROVIDER_ERROR", message) from exc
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

    def _delete_remote(self, sandbox_id: str) -> None:
        try:
            self._api_request("DELETE", f"/sandboxes/{quote(sandbox_id, safe='')}")
        except _E2BStaleSandboxError as exc:
            if exc.status_code == 404:
                return
            raise

    def _pause_remote(self, sandbox_id: str) -> bool:
        try:
            self._api_request("POST", f"/sandboxes/{quote(sandbox_id, safe='')}/pause", {"memory": True})
            return True
        except _E2BStaleSandboxError as exc:
            if exc.status_code == 404:
                return False
            raise

    def _process_headers(self, sandbox_id: str, token: str, content_type: str) -> dict[str, str]:
        return {
            "Connect-Protocol-Version": "1",
            "Content-Type": content_type,
            "E2b-Sandbox-Id": sandbox_id,
            "E2b-Sandbox-Port": _SANDBOX_PORT,
            "X-Access-Token": token,
        }

    def _send_signal(self, sandbox_id: str, access_token: str, pid: int, signal: str) -> None:
        body = json.dumps({"process": {"pid": pid}, "signal": signal}).encode("utf-8")
        request = Request(
            f"{_SANDBOX_API}/process.Process/SendSignal",
            data=body,
            headers=self._process_headers(sandbox_id, access_token, "application/json"),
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
        existing_is_live = existing is not None and self._is_live_lease_state(existing.state)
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
                f"Existing E2B sandbox '{existing.sandbox_id}' does not match the requested profile/network policy under egress='{requested_egress}'. "
                "Destroy the existing sandbox lease before re-acquiring with the updated egress policy.",
            )

        provisional, lease, created = self._provision_sandbox(
            agent_name,
            thread_key,
            profile_name,
            profile_cfg,
            network,
            profile_hash,
            network_policy_hash,
            existing if existing_is_live else None,
            needs_create=not existing_is_live,
        )
        active_key = (agent_name, thread_key)
        previous = self._active.get(active_key)
        if not created and previous is not None and previous.sandbox_id == lease.sandbox_id:
            previous._apply_recovered_state(provisional)
            sandbox = previous
        else:
            sandbox = provisional
            if previous is not None and previous is not sandbox:
                previous.revoke_hooks()
            self._active[active_key] = sandbox
        self._record_audit("lifecycle", agent_name, thread_key, f"Acquired E2B sandbox '{lease.sandbox_id}' (created={created}).")
        return sandbox, lease, created, False

    def _recover_stale_sandbox(
        self,
        sandbox: E2BSandbox,
        profile_cfg: dict[str, Any],
        failed_sandbox_id: str,
        expected_recovery_generation: int,
    ) -> None:
        lock = self._get_sandbox_lock(sandbox.agent_name, sandbox.thread_key)
        with lock:
            if sandbox._is_destroyed():
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"E2B sandbox '{failed_sandbox_id}' has been destroyed and cannot be recovered.",
                )
            if sandbox._get_recovery_generation() != expected_recovery_generation or sandbox.sandbox_id != failed_sandbox_id:
                return
            active_key = (sandbox.agent_name, sandbox.thread_key)
            current_active = self._active.get(active_key)
            if current_active is not None and (current_active is not sandbox or current_active.sandbox_id != failed_sandbox_id):
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"E2B sandbox handle for '{failed_sandbox_id}' is obsolete; active sandbox is '{current_active.sandbox_id}'.",
                )

            stored = self._lease_store.load(sandbox.agent_name, sandbox.thread_key)
            if stored is None:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"E2B sandbox lease for '{failed_sandbox_id}' was removed and cannot be recovered.",
                )
            if str(stored.metadata.get("explicitlyDestroyed") or "").lower() == "true":
                sandbox._mark_destroyed()
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"E2B sandbox '{failed_sandbox_id}' has been destroyed and cannot be recovered.",
                )
            if stored.sandbox_id != failed_sandbox_id:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"E2B sandbox handle for '{failed_sandbox_id}' is obsolete; persisted lease references '{stored.sandbox_id}'.",
                )

            reconnect_snapshotted = str(stored.state or "").lower() == "snapshotted" or sandbox._is_paused()

            sandbox._begin_recovery()
            try:
                if current_active is sandbox:
                    self._active.pop(active_key, None)
                sandbox.revoke_hooks()

                network = _network_policy(profile_cfg, self._cfg, resolver=getattr(self, "_proxy_host_resolver", None))
                profile_hash = compute_profile_hash(profile_cfg, self._base_dir)
                requested_egress = str(profile_cfg.get("egress", "deny_all")).strip().lower()
                net_cfg = network.get("network") or {}
                network_policy_hash = (
                    compute_network_policy_hash("e2b", requested_egress, list(net_cfg.get("allowOut") or []), list(net_cfg.get("denyOut") or []))
                    if requested_egress in ("deny_all", "proxy_only")
                    else None
                )

                provisional, new_lease, created = self._provision_sandbox(
                    sandbox.agent_name,
                    sandbox.thread_key,
                    sandbox.profile_name,
                    profile_cfg,
                    network,
                    profile_hash,
                    network_policy_hash,
                    existing=stored if reconnect_snapshotted else None,
                    needs_create=not reconnect_snapshotted,
                )
                sandbox._apply_recovered_state(provisional)
                self._active[active_key] = sandbox
                self._record_audit(
                    "lifecycle",
                    sandbox.agent_name,
                    sandbox.thread_key,
                    f"Reconnected paused E2B sandbox '{new_lease.sandbox_id}'."
                    if (not created and reconnect_snapshotted)
                    else f"Recovered stale E2B sandbox '{failed_sandbox_id}' -> '{new_lease.sandbox_id}'.",
                )
            except Exception:
                sandbox._abort_recovery()
                raise

    def _provision_sandbox(
        self,
        agent_name: str,
        thread_key: str,
        profile_name: str,
        profile_cfg: dict[str, Any],
        network: dict[str, Any],
        profile_hash: str,
        network_policy_hash: str | None,
        existing: SandboxLeaseRef | None,
        *,
        needs_create: bool,
    ) -> tuple[E2BSandbox, SandboxLeaseRef, bool]:
        created = needs_create or existing is None
        sandbox_id = (
            compute_sandbox_id("e2b", agent_name, thread_key, self._org_scope)
            if created
            else existing.sandbox_id
        )
        now = utc_now_iso()
        hooks = self._attach_hooks(profile_cfg, agent_name, thread_key) if self._attach_hooks else None
        remote_created_id: str | None = None
        gated_stale: E2BSandbox | None = None
        try:
            merged_env = _build_merged_remote_env(profile_cfg, self._cfg, hooks, None)
            response: dict[str, Any] = {}
            if not created:
                try:
                    response = self._api_request(
                        "POST",
                        f"/v2/sandboxes/{quote(sandbox_id, safe='')}/connect",
                    )
                except _E2BStaleSandboxError as stale_exc:
                    stale_sbx = self._active.pop((agent_name, thread_key), None)
                    if stale_sbx is not None:
                        stale_sbx._begin_recovery()
                        gated_stale = stale_sbx
                        stale_sbx.revoke_hooks()
                    self._record_audit(
                        "lifecycle",
                        agent_name,
                        thread_key,
                        f"Detected stale E2B sandbox '{sandbox_id}' during connect (HTTP {stale_exc.status_code}); provisioning replacement.",
                    )
                    created = True
                    existing = None
                    sandbox_id = compute_sandbox_id("e2b", agent_name, thread_key, self._org_scope)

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

            returned_id = response.get("sandboxID")
            if isinstance(returned_id, str) and returned_id.strip():
                sandbox_id = returned_id.strip()
                if created:
                    remote_created_id = sandbox_id
            token = response.get("envdAccessToken")
            if not isinstance(token, str) or not token:
                raise SandboxError("PROVIDER_ERROR", "E2B sandbox response did not include envdAccessToken.")

            readonly_set: set[str] = set()
            if not created and existing and existing.metadata.get("readonlyPaths"):
                try:
                    readonly_paths = json.loads(existing.metadata["readonlyPaths"])
                except (TypeError, ValueError) as exc:
                    raise SandboxError("PROVIDER_ERROR", "E2B lease contains invalid readonlyPaths metadata.") from exc
                if not isinstance(readonly_paths, list) or not all(isinstance(path, str) for path in readonly_paths):
                    raise SandboxError("PROVIDER_ERROR", "E2B lease contains invalid readonlyPaths metadata.")
                readonly_set.update(readonly_paths)

            lease_meta = dict(existing.metadata) if (not created and existing and existing.metadata) else {}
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
                snapshot_id=None if created else (existing.snapshot_id if existing else None),
                workspace_archive_file_id=None if created else (existing.workspace_archive_file_id if existing else None),
                workspace_archive_scope=None if created else (existing.workspace_archive_scope if existing else None),
                migration_count=(
                    0
                    if created
                    else (
                        existing.migration_count + 1
                        if existing and existing.host_node != self._host_node
                        else existing.migration_count if existing else 0
                    )
                ),
                created_at_utc=now if created else (existing.created_at_utc if existing else now),
                last_active_utc=now,
                metadata=lease_meta,
            )
            sandbox = E2BSandbox(self, profile_cfg, readonly_set, lease, hooks, token)

            with sandbox._suppress_recovery():
                try:
                    sandbox._ensure_workdir(merged_env)
                except _E2BStaleSandboxError as stale_exc:
                    if created:
                        raise
                    if hooks is not None:
                        try:
                            hooks.revoke()
                        except Exception:
                            pass
                        hooks = None
                    stale_sbx = self._active.pop((agent_name, thread_key), None)
                    if stale_sbx is not None:
                        stale_sbx._begin_recovery()
                        gated_stale = stale_sbx
                        stale_sbx.revoke_hooks()
                    self._record_audit(
                        "lifecycle",
                        agent_name,
                        thread_key,
                        f"Detected stale E2B sandbox '{sandbox_id}' during setup (HTTP {stale_exc.status_code}); provisioning replacement.",
                    )
                    return self._provision_sandbox(
                        agent_name,
                        thread_key,
                        profile_name,
                        profile_cfg,
                        network,
                        profile_hash,
                        network_policy_hash,
                        existing=None,
                        needs_create=True,
                    )

                if hooks is not None and hooks.proxy_ca_pem:
                    ca_res = sandbox._exec_internal(build_provision_proxy_ca_cmd(hooks.proxy_ca_pem), timeout_sec=30, allow_recovery=False)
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
            return sandbox, lease, created
        except Exception as acquisition_error:
            cleanup_errors: list[Exception] = []
            if hooks is not None:
                try:
                    hooks.revoke()
                except Exception as cleanup_error:
                    cleanup_errors.append(cleanup_error)
            if remote_created_id is not None:
                try:
                    self._delete_remote(remote_created_id)
                except Exception as cleanup_error:
                    cleanup_errors.append(cleanup_error)
            if cleanup_errors:
                raise ExceptionGroup(
                    "E2B acquisition failed and cleanup was incomplete.",
                    [acquisition_error, *cleanup_errors],
                )
            raise
        finally:
            if gated_stale is not None:
                gated_stale._abort_recovery()

    def snapshot(self, agent_name: str, thread_key: str) -> SandboxLeaseRef | None:
        sandbox = self._active.get((agent_name, thread_key))
        return sandbox.snapshot() if sandbox is not None else self._lease_store.load(agent_name, thread_key)

    def destroy(self, agent_name: str, thread_key: str, purge_workspace: bool = False) -> bool:
        lock = self._get_sandbox_lock(agent_name, thread_key)
        with lock:
            sandbox = self._active.pop((agent_name, thread_key), None)
            if sandbox is not None:
                sandbox._destroy_under_lock(purge_workspace=purge_workspace)
                return True
            lease = self._lease_store.load(agent_name, thread_key)
            if lease is None:
                return False
            self._delete_remote(lease.sandbox_id)
            if purge_workspace:
                self._lease_store.delete(agent_name, thread_key)
            else:
                lease.state = "terminated"
                lease.last_active_utc = utc_now_iso()
                lease.metadata["explicitlyDestroyed"] = "true"
                self._lease_store.save(lease)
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
            if str(candidate.backend or "").lower() != self.backend_name:
                continue
            if candidate.host_node and candidate.host_node != self._host_node:
                continue
            if snapshot_on_idle:
                if str(candidate.state or "").lower() != "running":
                    continue
            elif not self._is_live_lease_state(candidate.state):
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
                if lease is None or str(lease.backend or "").lower() != self.backend_name:
                    continue
                if lease.host_node and lease.host_node != self._host_node:
                    continue
                if snapshot_on_idle:
                    if str(lease.state or "").lower() != "running":
                        continue
                elif not self._is_live_lease_state(lease.state):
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

                if active_sbx is not None and not active_sbx._try_begin_reap(cutoff):
                    continue

                if snapshot_on_idle:
                    remote_paused = False
                    try:
                        paused = self._pause_remote(lease.sandbox_id)
                        remote_paused = True
                        if paused and active_sbx is not None:
                            active_sbx._mark_paused()
                        removed = self._active.pop((lease.agent_name, lease.thread_key), None)
                        if removed is not None:
                            removed.revoke_hooks()
                        lease.state = "snapshotted" if paused else "terminated"
                        lease.last_active_utc = utc_now_iso()
                        self._lease_store.save(lease)
                        reaped += 1
                        self._record_audit(
                            "lifecycle",
                            lease.agent_name,
                            lease.thread_key,
                            f"Paused idle E2B sandbox '{lease.sandbox_id}' (idle_ttl_sec={idle_ttl_sec})."
                            if paused
                            else f"Reaped already-missing idle E2B sandbox '{lease.sandbox_id}' (idle_ttl_sec={idle_ttl_sec}).",
                        )
                    except Exception as exc:
                        if not remote_paused and active_sbx is not None:
                            active_sbx._cancel_reap()
                        self._record_audit(
                            "lifecycle",
                            lease.agent_name,
                            lease.thread_key,
                            f"Pause before idle reap failed for E2B sandbox '{lease.sandbox_id}'; retaining sandbox: {exc}",
                        )
                else:
                    remote_deleted = False
                    try:
                        self._delete_remote(lease.sandbox_id)
                        remote_deleted = True
                        removed = self._active.pop((lease.agent_name, lease.thread_key), None)
                        if removed is not None:
                            removed.revoke_hooks()
                        lease.state = "terminated"
                        lease.last_active_utc = utc_now_iso()
                        self._lease_store.save(lease)
                        reaped += 1
                        self._record_audit(
                            "lifecycle",
                            lease.agent_name,
                            lease.thread_key,
                            f"Reaped idle E2B sandbox '{lease.sandbox_id}' (idle_ttl_sec={idle_ttl_sec}).",
                        )
                    except Exception as exc:
                        if not remote_deleted and active_sbx is not None:
                            active_sbx._cancel_reap()
                        self._record_audit(
                            "lifecycle",
                            lease.agent_name,
                            lease.thread_key,
                            f"Delete during idle reap failed for E2B sandbox '{lease.sandbox_id}'; retaining sandbox: {exc}",
                        )
            finally:
                lock.release()
        return reaped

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
        self._last_exec_ts: float | None = None
        self._suppress_recovery_depth = 0
        self._activity_lock = threading.Lock()
        self._in_flight_execs = 0
        self._reaped = False
        self._paused = False
        self._recovering = False
        self._destroyed = False
        self._recovery_generation = 0

    def _is_paused(self) -> bool:
        with self._activity_lock:
            return self._paused

    def _mark_paused(self) -> None:
        with self._activity_lock:
            self._paused = True

    def _is_destroyed(self) -> bool:
        with self._activity_lock:
            return self._destroyed

    def _mark_destroyed(self) -> None:
        with self._activity_lock:
            self._destroyed = True
            self._reaped = True

    def _get_recovery_generation(self) -> int:
        with self._activity_lock:
            return self._recovery_generation

    def _begin_recovery(self) -> None:
        with self._activity_lock:
            self._recovering = True

    def _abort_recovery(self) -> None:
        with self._activity_lock:
            self._recovering = False
            self._reaped = True

    def _try_begin_reap(self, cutoff: float) -> bool:
        with self._activity_lock:
            if self._in_flight_execs > 0 or self._reaped or self._recovering:
                return False
            if self._last_exec_ts is not None and self._last_exec_ts >= cutoff:
                return False
            self._reaped = True
            return True

    def _cancel_reap(self) -> None:
        with self._activity_lock:
            self._reaped = False
            self._recovery_generation += 1

    @contextmanager
    def _suppress_recovery(self):
        self._suppress_recovery_depth += 1
        try:
            yield
        finally:
            self._suppress_recovery_depth -= 1

    def _apply_recovered_state(self, provisional: E2BSandbox) -> None:
        with self._activity_lock:
            previous_hooks = self._hooks
            transferred_hooks = provisional._hooks
            provisional._hooks = None
            self.current_lease = provisional.current_lease
            self.sandbox_id = provisional.sandbox_id
            self._profile = provisional._profile
            self.workdir = provisional.workdir
            self.profile_name = provisional.profile_name
            self._hooks = transferred_hooks
            self._hooks_attached_monotonic = provisional._hooks_attached_monotonic
            self._access_token = provisional._access_token
            self._readonly = provisional._readonly
            self._reaped = False
            self._paused = False
            self._recovering = False
            self._recovery_generation += 1
        if previous_hooks is not None and previous_hooks is not transferred_hooks:
            try:
                previous_hooks.revoke()
            except Exception:
                pass

    def _request_timeout(self, response: Any, deadline: float) -> None:
        remaining = max(0.01, deadline - time.monotonic())
        try:
            response.fp.raw._sock.settimeout(remaining)
        except (AttributeError, OSError):
            pass

    def _ensure_workdir(self, env: dict[str, str]) -> None:
        result = self._run_process("/bin/mkdir", ["-p", self.workdir], env, "/", 60)
        if result.exit_code == 0:
            return
        sudo_result = self._run_process(
            "/bin/sh",
            ["-c", 'sudo -n mkdir -p -- "$1" && sudo -n chown "$(id -u):$(id -g)" -- "$1"', "--", self.workdir],
            env,
            "/",
            60,
        )
        if sudo_result.exit_code != 0:
            suffix = f" (sudo fallback: {sudo_result.stderr})" if sudo_result.stderr.strip() else ""
            raise SandboxError("PROVIDER_ERROR", f"Could not create E2B sandbox workdir '{self.workdir}': {result.stderr}{suffix}")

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
            allow_recovery=(self._suppress_recovery_depth == 0),
        )

    def _exec_internal(
        self,
        command: str,
        *,
        working_directory: str | None = None,
        timeout_sec: int = 60,
        extra_env: dict[str, str] | None = None,
        allow_recovery: bool = True,
    ) -> SandboxExecResult:
        entered = False
        with self._activity_lock:
            current_sandbox_id = self.sandbox_id
            captured_token = self._access_token
            captured_hooks = self._hooks
            captured_profile = self._profile
            captured_workdir = self.workdir
            recovery_generation = self._recovery_generation
            is_destroyed = self._destroyed
            if not self._destroyed and not self._reaped and not self._recovering:
                self._in_flight_execs += 1
                entered = True
        if is_destroyed:
            raise SandboxError("PROVIDER_ERROR", f"E2B sandbox '{current_sandbox_id}' has been destroyed.")
        if not entered:
            if allow_recovery:
                self._provider._recover_stale_sandbox(self, captured_profile, current_sandbox_id, recovery_generation)
                return self._exec_internal(
                    command,
                    working_directory=working_directory,
                    timeout_sec=timeout_sec,
                    extra_env=extra_env,
                    allow_recovery=False,
                )
            raise SandboxError("PROVIDER_ERROR", f"E2B sandbox '{current_sandbox_id}' is no longer active.")

        def _exit_exec() -> None:
            nonlocal entered
            if not entered:
                return
            entered = False
            with self._activity_lock:
                self._last_exec_ts = time.time()
                self._in_flight_execs -= 1

        self._last_exec_ts = time.time()
        try:
            exec_dir = captured_workdir
            if working_directory:
                from .sandbox import resolve_jailed_posix_path

                exec_dir = resolve_jailed_posix_path(captured_workdir, working_directory)[0]
            env = _build_merged_remote_env(captured_profile, self._provider._cfg, captured_hooks, extra_env)
            result = self._run_process(
                "/bin/sh",
                ["-c", command],
                env,
                exec_dir,
                timeout_sec,
                sandbox_id=current_sandbox_id,
                access_token=captured_token,
            )
            if self._suppress_recovery_depth == 0:
                lock = self._provider._get_sandbox_lock(self.agent_name, self.thread_key)
                with lock:
                    with self._activity_lock:
                        same_gen = (
                            not self._destroyed
                            and not self._reaped
                            and not self._recovering
                            and self._recovery_generation == recovery_generation
                            and self.sandbox_id == current_sandbox_id
                            and self.current_lease.state == "running"
                            and self._provider._active.get((self.agent_name, self.thread_key)) is self
                        )
                    if same_gen:
                        self.current_lease.last_active_utc = utc_now_iso()
                        self._provider._lease_store.save(self.current_lease)
        except _E2BStaleSandboxError:
            _exit_exec()
            if not allow_recovery:
                raise
            self._provider._recover_stale_sandbox(self, captured_profile, current_sandbox_id, recovery_generation)
            return self._exec_internal(
                command,
                working_directory=working_directory,
                timeout_sec=timeout_sec,
                extra_env=extra_env,
                allow_recovery=False,
            )
        finally:
            _exit_exec()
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
        *,
        sandbox_id: str | None = None,
        access_token: str | None = None,
    ) -> SandboxExecResult:
        target_sandbox_id = sandbox_id if sandbox_id is not None else self.sandbox_id
        target_token = access_token if access_token is not None else self._access_token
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
            headers=self._provider._process_headers(target_sandbox_id, target_token, "application/connect+json"),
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
                        err_val = end_event.get("error")
                        has_error = err_val is not None and not (isinstance(err_val, str) and not err_val.strip())
                        if raw_code is not None:
                            exit_code = int(raw_code)
                            if has_error and not stderr and isinstance(err_val, str):
                                stderr.extend(err_val.encode("utf-8"))
                        elif end_event.get("exited") is True:
                            if not has_error:
                                exit_code = 0
                            elif isinstance(err_val, str):
                                parsed_err_code = _parse_exit_status_from_error(err_val)
                                exit_code = parsed_err_code if parsed_err_code is not None else -1
                                if not stderr:
                                    stderr.extend(err_val.encode("utf-8"))
                            else:
                                code_str = err_val.get("code", "unknown") if isinstance(err_val, dict) else "unknown"
                                msg_str = err_val.get("message", str(err_val)) if isinstance(err_val, dict) else str(err_val)
                                raise SandboxError("PROVIDER_ERROR", f"E2B process RPC failed ({code_str}): {msg_str}")
                        elif has_error:
                            code_str = err_val.get("code", "unknown") if isinstance(err_val, dict) else "unknown"
                            msg_str = err_val.get("message", str(err_val)) if isinstance(err_val, dict) else str(err_val)
                            raise SandboxError("PROVIDER_ERROR", f"E2B process RPC failed ({code_str}): {msg_str}")
        except (TimeoutError, socket.timeout) as exc:
            if pid is None:
                raise SandboxError("PROVIDER_ERROR", "E2B process timed out before its PID was returned; it could not be stopped safely.") from exc
            try:
                self._provider._send_signal(target_sandbox_id, target_token, pid, "SIGNAL_SIGTERM")
                time.sleep(0.1)
            except Exception as signal_exc:
                term_error = signal_exc
            else:
                term_error = None
            try:
                self._provider._send_signal(target_sandbox_id, target_token, pid, "SIGNAL_SIGKILL")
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
            message = f"E2B process start failed (HTTP {exc.code}): {detail}"
            if exc.code in _STALE_STATUS_CODES:
                raise _E2BStaleSandboxError(exc.code, message) from exc
            raise SandboxError("PROVIDER_ERROR", message) from exc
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
        lock = self._provider._get_sandbox_lock(self.agent_name, self.thread_key)
        with lock:
            with self._activity_lock:
                target_sandbox_id = self.sandbox_id
                target_lease = self.current_lease
                is_destroyed = self._destroyed
            if is_destroyed:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"E2B sandbox '{target_sandbox_id}' has been destroyed and cannot be snapshotted.",
                )
            active_key = (self.agent_name, self.thread_key)
            current_active = self._provider._active.get(active_key)
            if current_active is not None and current_active is not self:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"E2B sandbox handle for '{target_sandbox_id}' is obsolete; active sandbox is '{current_active.sandbox_id}'.",
                )
            stored = self._provider._lease_store.load(self.agent_name, self.thread_key)
            if stored is not None and stored.sandbox_id != target_sandbox_id:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"E2B sandbox handle for '{target_sandbox_id}' is obsolete; persisted lease references '{stored.sandbox_id}'.",
                )

            self._provider._api_request(
                "POST",
                f"/sandboxes/{quote(target_sandbox_id, safe='')}/pause",
                {"memory": True},
            )
            with self._activity_lock:
                target_lease.state = "snapshotted"
                target_lease.last_active_utc = utc_now_iso()
                self._paused = True
            self._provider._lease_store.save(target_lease)
            self._provider._record_audit("lifecycle", self.agent_name, self.thread_key, f"Paused E2B sandbox '{target_sandbox_id}'.")
            return target_lease

    def destroy(self, purge_workspace: bool = False) -> None:
        lock = self._provider._get_sandbox_lock(self.agent_name, self.thread_key)
        with lock:
            self._destroy_under_lock(purge_workspace=purge_workspace)

    def _destroy_under_lock(self, purge_workspace: bool = False) -> None:
        with self._activity_lock:
            target_sandbox_id = self.sandbox_id
            self._destroyed = True
            self._reaped = True
        active_key = (self.agent_name, self.thread_key)
        current_active = self._provider._active.get(active_key)
        if current_active is not None and current_active is not self:
            self.revoke_hooks()
            return
        stored = self._provider._lease_store.load(self.agent_name, self.thread_key)
        if stored is not None and stored.sandbox_id != target_sandbox_id:
            self.revoke_hooks()
            return
        if current_active is self:
            self._provider._active.pop(active_key, None)
        self.revoke_hooks()
        self._provider._delete_remote(target_sandbox_id)
        if purge_workspace:
            self._provider._lease_store.delete(self.agent_name, self.thread_key)
        else:
            self.current_lease.state = "terminated"
            self.current_lease.last_active_utc = utc_now_iso()
            self.current_lease.metadata["explicitlyDestroyed"] = "true"
            self._provider._lease_store.save(self.current_lease)
        self._provider._record_audit("lifecycle", self.agent_name, self.thread_key, f"Deleted E2B sandbox '{target_sandbox_id}'.")


def create_e2b_sandbox_provider(sandboxes_cfg: dict[str, Any], **kwargs: Any) -> E2BSandboxProvider:
    return E2BSandboxProvider(sandboxes_cfg, **kwargs)
