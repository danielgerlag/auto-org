"""High-level runtime sandbox manager coordinating provider, zero-secret egress proxy, cloud identity broker,
unified audit stream, and cancellable background idle maintenance."""
from __future__ import annotations

from collections import deque
from dataclasses import replace
import os
from pathlib import Path
import threading
from typing import Any, Callable

from .file_store import FileStore
from .sandbox import (
    SandboxAuditEvent,
    SandboxLeaseRef,
    SandboxRuntimeHooks,
    ThreadBackedSandboxLeaseStore,
    create_sandbox_provider,
    default_host_node,
)
from .sandbox_identity import SandboxIdentityBroker
from .sandbox_proxy import SandboxEgressProxy, scrub_credential_secrets
from .thread_store import ThreadStore


class _SecretScrubbingSandbox:
    """Thin proxy that scrubs configured credential secret values from exec stdout/stderr."""

    def __init__(self, inner: Any, profile_cfg: dict[str, Any]) -> None:
        self._inner = inner
        self._profile_cfg = profile_cfg

    def exec(self, command: str, working_directory: str | None = None, timeout_sec: int = 60, extra_env: dict[str, str] | None = None) -> Any:
        res = self._inner.exec(command, working_directory=working_directory, timeout_sec=timeout_sec, extra_env=extra_env)
        stdout = scrub_credential_secrets(getattr(res, "stdout", ""), self._profile_cfg)
        stderr = scrub_credential_secrets(getattr(res, "stderr", ""), self._profile_cfg)
        if stdout == getattr(res, "stdout", "") and stderr == getattr(res, "stderr", ""):
            return res
        return replace(res, stdout=stdout, stderr=stderr)

    def __getattr__(self, name: str) -> Any:
        return getattr(self._inner, name)


class AgentSandboxManager:
    def __init__(
        self,
        sandboxes_cfg: dict[str, Any],
        *,
        base_dir: Path | None,
        threads: ThreadStore,
        file_store: FileStore | None = None,
        host_node: str | None = None,
        org_scope: str | None = None,
        on_audit_event: Callable[[SandboxAuditEvent], None] | None = None,
    ) -> None:
        self.cfg = sandboxes_cfg
        self.host_node = host_node or default_host_node()
        self.org_scope = (org_scope or "").strip() or None
        self.lease_store = ThreadBackedSandboxLeaseStore(threads, org_scope=self.org_scope)
        self._external_on_audit = on_audit_event
        self._lock = threading.Lock()
        self._audit: deque[SandboxAuditEvent] = deque(maxlen=1000)
        self._active_turns: dict[tuple[str, str], int] = {}
        self.egress_proxy: SandboxEgressProxy | None = None
        self.identity_broker: SandboxIdentityBroker | None = None
        self.provider = create_sandbox_provider(
            sandboxes_cfg,
            base_dir=base_dir,
            lease_store=self.lease_store,
            file_store=file_store,
            host_node=self.host_node,
            on_audit_event=self._record_audit,
            attach_runtime_hooks=self._attach_hooks,
            org_scope=self.org_scope,
        )
        self._try_start_egress_proxy_eagerly()
        self._stop_reaper = threading.Event()
        self._reaper_thread = threading.Thread(target=self._idle_reaper_loop, daemon=True)
        self._reaper_thread.start()

    @classmethod
    def try_create(
        cls,
        bindings: dict[str, Any] | None,
        *,
        base_dir: Path | None,
        threads: ThreadStore,
        file_store: FileStore | None = None,
        host_node: str | None = None,
        org_scope: str | None = None,
        on_audit_event: Callable[[SandboxAuditEvent], None] | None = None,
    ) -> AgentSandboxManager | None:
        if not isinstance(bindings, dict) or not isinstance(bindings.get("sandboxes"), dict):
            return None
        return cls(
            bindings["sandboxes"],
            base_dir=base_dir,
            threads=threads,
            file_store=file_store,
            host_node=host_node,
            org_scope=org_scope,
            on_audit_event=on_audit_event,
        )

    def _record_audit(self, ev: SandboxAuditEvent) -> None:
        with self._lock:
            self._audit.append(ev)
        if self._external_on_audit is not None:
            self._external_on_audit(ev)

    def get_audit_events(self, agent_name: str | None = None, thread_key: str | None = None, limit: int = 200) -> list[SandboxAuditEvent]:
        with self._lock:
            items = list(self._audit)
        filtered = [
            e for e in items
            if (not agent_name or e.agent_name == agent_name) and (not thread_key or e.thread_key == thread_key)
        ]
        return filtered[-max(1, min(limit, 1000)) :]

    def begin_turn(self, agent_name: str, thread_key: str) -> None:
        with self._lock:
            k = (agent_name, thread_key)
            self._active_turns[k] = self._active_turns.get(k, 0) + 1

    def end_turn(self, agent_name: str, thread_key: str) -> None:
        with self._lock:
            k = (agent_name, thread_key)
            cur = self._active_turns.get(k, 0)
            if cur <= 1:
                self._active_turns.pop(k, None)
            else:
                self._active_turns[k] = cur - 1

    def is_turn_active(self, agent_name: str, thread_key: str) -> bool:
        with self._lock:
            return self._active_turns.get((agent_name, thread_key), 0) > 0

    def reap_idle(self) -> int:
        reap_fn = getattr(self.provider, "reap_idle", None)
        if reap_fn is None:
            return 0
        ttl_sec = float(self.cfg.get("idle_ttl_minutes", 30.0)) * 60.0
        snap = bool(self.cfg.get("snapshot_on_idle", True))
        return int(reap_fn(ttl_sec, snap, self.is_turn_active))

    def _idle_reaper_loop(self) -> None:
        ttl_min = float(self.cfg.get("idle_ttl_minutes", 30.0))
        period = max(5.0, min(ttl_min * 15.0, 60.0))
        while not self._stop_reaper.wait(period):
            try:
                self.reap_idle()
            except Exception:
                pass

    def get_profile(self, name: str) -> dict[str, Any] | None:
        profiles = self.cfg.get("profiles") or {}
        p = profiles.get(name)
        return p if isinstance(p, dict) else None

    def acquire(self, agent_name: str, thread_key: str, profile_name: str, profile_cfg: dict[str, Any]) -> tuple[Any, SandboxLeaseRef, bool, bool]:
        sbx, lease, created, hydrated = self.provider.acquire(agent_name, thread_key, profile_name, profile_cfg)
        if profile_cfg.get("credentials"):
            sbx = _SecretScrubbingSandbox(sbx, profile_cfg)
        return sbx, lease, created, hydrated

    def snapshot(self, agent_name: str, thread_key: str) -> SandboxLeaseRef | None:
        return self.provider.snapshot(agent_name, thread_key)

    def destroy(self, agent_name: str, thread_key: str, purge_workspace: bool = False) -> bool:
        return self.provider.destroy(agent_name, thread_key, purge_workspace=purge_workspace)

    def _resolve_proxy_port(self) -> int:
        raw_port = self.cfg.get("proxy_port")
        if raw_port is not None and str(raw_port).isdigit() and 1 <= int(raw_port) <= 65535:
            return int(raw_port)
        return 0

    def _resolve_proxy_signing_secret(self) -> str | None:
        explicit = str(self.cfg.get("proxy_signing_secret") or "").strip()
        if explicit:
            return explicit
        cluster_secret = (os.environ.get("AORG_CLUSTER_SECRET") or "").strip()
        return cluster_secret or None

    @staticmethod
    def _profile_needs_proxy(profile_cfg: Any) -> bool:
        if not isinstance(profile_cfg, dict):
            return False
        egress = str(profile_cfg.get("egress", "deny_all")).strip().lower()
        return (egress == "proxy_only") or bool(profile_cfg.get("credentials"))

    def _try_start_egress_proxy_eagerly(self) -> None:
        has_ext_proxy = bool(str(self.cfg.get("external_proxy_url") or "").strip())
        proxy_port = self._resolve_proxy_port()
        custom_proxy_host = str(self.cfg.get("proxy_host") or "").strip()
        profiles = self.cfg.get("profiles") or {}
        profile_vals = list(profiles.values()) if isinstance(profiles, dict) else []
        any_needs_proxy = any(self._profile_needs_proxy(p) for p in profile_vals)
        any_has_creds = any(isinstance(p, dict) and bool(p.get("credentials")) for p in profile_vals)

        should_start = (
            (not has_ext_proxy and proxy_port > 0)
            or (not has_ext_proxy and bool(custom_proxy_host) and any_needs_proxy)
            or (has_ext_proxy and proxy_port > 0 and any_has_creds)
        )
        if not should_start:
            return

        is_container = str(self.cfg.get("backend", "local_dir")).strip().lower() in ("docker", "oci")
        bind_host = "0.0.0.0" if (is_container or custom_proxy_host) else "127.0.0.1"
        self._ensure_proxy(bind_host, proxy_port)

    def _ensure_proxy(self, bind_host: str, port: int = 0) -> SandboxEgressProxy:
        with self._lock:
            if self.egress_proxy is None:
                self.egress_proxy = SandboxEgressProxy(
                    bind_host=bind_host,
                    port=port,
                    on_audit=self._record_audit,
                    signing_secret=self._resolve_proxy_signing_secret(),
                    resolve_profile=self.get_profile,
                )
            return self.egress_proxy

    def _ensure_identity_broker(self, bind_host: str, port: int = 0) -> SandboxIdentityBroker:
        with self._lock:
            if self.identity_broker is None:
                self.identity_broker = SandboxIdentityBroker(bind_host=bind_host, port=port, on_audit=self._record_audit)
            return self.identity_broker

    def _attach_hooks(self, profile_cfg: dict[str, Any], agent_name: str, thread_key: str) -> SandboxRuntimeHooks | None:
        egress = str(profile_cfg.get("egress", "deny_all")).strip().lower()
        needs_proxy = (egress == "proxy_only") or bool(profile_cfg.get("credentials"))
        cid = profile_cfg.get("cloud_identity") if isinstance(profile_cfg.get("cloud_identity"), dict) else None
        needs_id = bool(
            cid and (cid.get("aws_role_arn") or cid.get("azure_managed_identity_client_id") or cid.get("gcp_service_account"))
        )
        if not needs_proxy and not needs_id:
            return None

        is_container = str(self.cfg.get("backend", "local_dir")).strip().lower() in ("docker", "oci")
        custom_proxy_host = str(self.cfg.get("proxy_host") or "").strip()
        bind_host = "0.0.0.0" if (is_container or custom_proxy_host) else "127.0.0.1"
        container_host = custom_proxy_host or ("host.docker.internal" if is_container else "127.0.0.1")

        proxy_tok: str | None = None
        id_tok: str | None = None
        c_env: dict[str, str] = {}
        h_env: dict[str, str] = {}

        if needs_proxy:
            raw_port = self.cfg.get("proxy_port")
            proxy_port = int(raw_port) if raw_port is not None and str(raw_port).isdigit() and 1 <= int(raw_port) <= 65535 else 0
            proxy = self._ensure_proxy(bind_host, proxy_port)
            proxy_tok = proxy.register_lease(agent_name, thread_key, profile_cfg)
            c_url = proxy.build_proxy_url(proxy_tok, container_host)
            h_url = proxy.build_proxy_url(proxy_tok, "127.0.0.1")
            for k in ("HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy"):
                c_env[k] = c_url
                h_env[k] = h_url
            creds = profile_cfg.get("credentials") or []
            if creds:
                c_env["AORG_CRED_GATEWAY_TOKEN"] = proxy_tok
                h_env["AORG_CRED_GATEWAY_TOKEN"] = proxy_tok
                for rule in creds:
                    if isinstance(rule, dict) and rule.get("name"):
                        rname = str(rule["name"])
                        suffix = "".join(c.upper() if c.isalnum() else "_" for c in rname)
                        c_env[f"AORG_CRED_GATEWAY_{suffix}"] = proxy.build_gateway_url(rname, container_host)
                        h_env[f"AORG_CRED_GATEWAY_{suffix}"] = proxy.build_gateway_url(rname, "127.0.0.1")

        if needs_id and cid is not None:
            raw_id_port = self.cfg.get("identity_port")
            identity_port = (
                int(raw_id_port)
                if raw_id_port is not None and str(raw_id_port).isdigit() and 1 <= int(raw_id_port) <= 65535
                else 0
            )
            broker = self._ensure_identity_broker(bind_host, identity_port)
            id_tok = broker.register_lease(agent_name, thread_key, cid)
            c_env.update(broker.build_sandbox_env(id_tok, cid, container_host))
            h_env.update(broker.build_sandbox_env(id_tok, cid, "127.0.0.1"))

        if needs_id or bool(profile_cfg.get("credentials")):
            existing_np = str((profile_cfg.get("env") or {}).get("NO_PROXY") or (profile_cfg.get("env") or {}).get("no_proxy") or "").strip()
            default_bypass = (
                f"127.0.0.1,localhost,host.docker.internal,{custom_proxy_host}"
                if custom_proxy_host
                else "127.0.0.1,localhost,host.docker.internal"
            )
            bypass = f"{existing_np},{default_bypass}" if existing_np else default_bypass
            for npk in ("NO_PROXY", "no_proxy"):
                c_env[npk] = bypass
                h_env[npk] = bypass

        def _revoke() -> None:
            if proxy_tok and self.egress_proxy is not None:
                self.egress_proxy.revoke_lease(proxy_tok)
            if id_tok and self.identity_broker is not None:
                self.identity_broker.revoke_lease(id_tok)

        return SandboxRuntimeHooks(proxy_tok or id_tok or "", c_env, h_env, _revoke)

    def close(self) -> None:
        self._stop_reaper.set()
        self._reaper_thread.join(timeout=2.0)
        self.provider.close()
        if self.egress_proxy is not None:
            self.egress_proxy.close()
        if self.identity_broker is not None:
            self.identity_broker.close()
