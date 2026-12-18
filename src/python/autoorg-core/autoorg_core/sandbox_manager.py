"""High-level runtime sandbox manager coordinating provider, zero-secret egress proxy, and cloud identity broker."""
from __future__ import annotations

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
from .sandbox_proxy import SandboxEgressProxy
from .thread_store import ThreadStore


class AgentSandboxManager:
    def __init__(
        self,
        sandboxes_cfg: dict[str, Any],
        *,
        base_dir: Path | None,
        threads: ThreadStore,
        file_store: FileStore | None = None,
        host_node: str | None = None,
        on_audit_event: Callable[[SandboxAuditEvent], None] | None = None,
    ) -> None:
        self.cfg = sandboxes_cfg
        self.host_node = host_node or default_host_node()
        self.lease_store = ThreadBackedSandboxLeaseStore(threads)
        self._on_audit = on_audit_event
        self._lock = threading.Lock()
        self.egress_proxy: SandboxEgressProxy | None = None
        self.identity_broker: SandboxIdentityBroker | None = None
        self.provider = create_sandbox_provider(
            sandboxes_cfg,
            base_dir=base_dir,
            lease_store=self.lease_store,
            file_store=file_store,
            host_node=self.host_node,
            on_audit_event=on_audit_event,
            attach_runtime_hooks=self._attach_hooks,
        )

    @classmethod
    def try_create(
        cls,
        bindings: dict[str, Any] | None,
        *,
        base_dir: Path | None,
        threads: ThreadStore,
        file_store: FileStore | None = None,
        host_node: str | None = None,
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
            on_audit_event=on_audit_event,
        )

    def get_profile(self, name: str) -> dict[str, Any] | None:
        profiles = self.cfg.get("profiles") or {}
        p = profiles.get(name)
        return p if isinstance(p, dict) else None

    def acquire(self, agent_name: str, thread_key: str, profile_name: str, profile_cfg: dict[str, Any]) -> tuple[Any, SandboxLeaseRef, bool, bool]:
        return self.provider.acquire(agent_name, thread_key, profile_name, profile_cfg)

    def snapshot(self, agent_name: str, thread_key: str) -> SandboxLeaseRef | None:
        return self.provider.snapshot(agent_name, thread_key)

    def destroy(self, agent_name: str, thread_key: str, purge_workspace: bool = False) -> bool:
        return self.provider.destroy(agent_name, thread_key, purge_workspace=purge_workspace)

    def _ensure_proxy(self, bind_host: str) -> SandboxEgressProxy:
        with self._lock:
            if self.egress_proxy is None:
                self.egress_proxy = SandboxEgressProxy(bind_host=bind_host, port=0, on_audit=self._on_audit)
            return self.egress_proxy

    def _ensure_identity_broker(self, bind_host: str) -> SandboxIdentityBroker:
        with self._lock:
            if self.identity_broker is None:
                self.identity_broker = SandboxIdentityBroker(bind_host=bind_host, port=0, on_audit=self._on_audit)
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
        bind_host = "0.0.0.0" if is_container else "127.0.0.1"
        container_host = "host.docker.internal" if is_container else "127.0.0.1"

        proxy_tok: str | None = None
        id_tok: str | None = None
        c_env: dict[str, str] = {}
        h_env: dict[str, str] = {}

        if needs_proxy:
            proxy = self._ensure_proxy(bind_host)
            proxy_tok = proxy.register_lease(agent_name, thread_key, profile_cfg)
            c_url = proxy.build_proxy_url(proxy_tok, container_host)
            h_url = proxy.build_proxy_url(proxy_tok, "127.0.0.1")
            for k in ("HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy"):
                c_env[k] = c_url
                h_env[k] = h_url

        if needs_id and cid is not None:
            broker = self._ensure_identity_broker(bind_host)
            id_tok = broker.register_lease(agent_name, thread_key, cid)
            c_env.update(broker.build_sandbox_env(id_tok, cid, container_host))
            h_env.update(broker.build_sandbox_env(id_tok, cid, "127.0.0.1"))
            existing_np = str((profile_cfg.get("env") or {}).get("NO_PROXY") or (profile_cfg.get("env") or {}).get("no_proxy") or "").strip()
            bypass = f"{existing_np},127.0.0.1,localhost,host.docker.internal" if existing_np else "127.0.0.1,localhost,host.docker.internal"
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
        self.provider.close()
        if self.egress_proxy is not None:
            self.egress_proxy.close()
        if self.identity_broker is not None:
            self.identity_broker.close()
