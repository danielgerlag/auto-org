"""High-level runtime sandbox manager coordinating provider, zero-secret egress proxy, cloud identity broker,
unified audit stream, and cancellable background idle maintenance."""
from __future__ import annotations

from collections import deque
from collections.abc import Iterable, Iterator
from contextlib import contextmanager
from contextvars import ContextVar
from dataclasses import replace
import os
from pathlib import Path
import shutil
import threading
from typing import Any, Callable

from .bindings import OrgBindingsConfig, SandboxBindingEntry, SandboxProfileEntry, SectionReader, resolve_path
from .file_store import FileStore
from .sandbox import (
    SandboxAuditEvent,
    SandboxError,
    SandboxLeaseRef,
    SandboxRuntimeHooks,
    ThreadBackedSandboxLeaseStore,
    create_sandbox_provider,
    default_host_node,
    utc_now_iso,
)
from .sandbox_base import credential_env_names
from .sandbox_identity import SandboxIdentityBroker
from .sandbox_proxy import (
    CONTAINER_PROXY_CA_BUNDLE_PATH,
    CONTAINER_PROXY_CA_PATH,
    CONTAINER_PROXY_CURL_HOME_PATH,
    ProxyCertificateAuthority,
    SandboxEgressProxy,
    SandboxProxyOptions,
    build_authenticated_proxy_url,
    build_gateway_url_from_base,
    has_url_userinfo,
    parse_http_proxy_url,
    populate_proxy_ca_env,
    scrub_credential_secrets,
    scrub_json_line,
    write_host_ca_bundle_files,
)
from .thread_store import ThreadStore


class _SecretScrubbingProcess:
    def __init__(self, inner: Any, profile: SandboxProfileEntry) -> None:
        self._inner = inner
        self._profile = profile

    @property
    def has_exited(self) -> bool:
        return bool(self._inner.has_exited)

    def write_line(self, line: str, timeout_sec: float | None = None) -> None:
        self._inner.write_line(line, timeout_sec=timeout_sec)

    def read_line(self, timeout_sec: float | None = None) -> str | None:
        line = self._inner.read_line(timeout_sec=timeout_sec)
        if line is None:
            return None
        return scrub_json_line(line, self._profile)

    def kill(self) -> None:
        self._inner.kill()

    def close(self) -> None:
        self._inner.close()


class _SecretScrubbingSandbox:
    """Thin proxy that scrubs configured credential secret values from exec stdout/stderr."""

    def __init__(self, inner: Any, profile: SandboxProfileEntry) -> None:
        self._inner = inner
        self._profile = profile

    def _strip_secret_env(self, extra_env: dict[str, str] | None) -> dict[str, str] | None:
        if not extra_env:
            return extra_env
        secret_keys = credential_env_names(self._profile)
        if not secret_keys:
            return extra_env
        return {k: v for k, v in extra_env.items() if k not in secret_keys}

    def exec(
        self,
        command: str,
        working_directory: str | None = None,
        timeout_sec: int = 60,
        extra_env: dict[str, str] | None = None,
        **kwargs: Any,
    ) -> Any:
        res = self._inner.exec(
            command,
            working_directory=working_directory,
            timeout_sec=timeout_sec,
            extra_env=self._strip_secret_env(extra_env),
            **kwargs,
        )
        stdout = scrub_credential_secrets(getattr(res, "stdout", ""), self._profile)
        stderr = scrub_credential_secrets(getattr(res, "stderr", ""), self._profile)
        if stdout == getattr(res, "stdout", "") and stderr == getattr(res, "stderr", ""):
            return res
        return replace(res, stdout=stdout, stderr=stderr)

    def __getattr__(self, name: str) -> Any:
        return getattr(self._inner, name)


class _SecretScrubbingInteractiveSandbox(_SecretScrubbingSandbox):
    def start_process(
        self,
        command: str,
        args: list[str] | None = None,
        *,
        working_directory: str | None = None,
        extra_env: dict[str, str] | None = None,
    ) -> Any:
        proc = self._inner.start_process(
            command,
            args=args,
            working_directory=working_directory,
            extra_env=self._strip_secret_env(extra_env),
        )
        return _SecretScrubbingProcess(proc, self._profile)


class AgentSandboxManager:
    def __init__(
        self,
        binding: SandboxBindingEntry,
        *,
        base_dir: Path | None,
        threads: ThreadStore,
        file_store: FileStore | None = None,
        host_node: str | None = None,
        org_scope: str | None = None,
        on_audit_event: Callable[[SandboxAuditEvent], None] | None = None,
        resolve_turn_lock_agent: Callable[[str], str] | None = None,
    ) -> None:
        self.binding = binding
        self.proxy_options = SandboxProxyOptions.read(SectionReader("sandboxes", binding.extra))
        self._base_dir = base_dir
        self.host_node = host_node or default_host_node()
        self.org_scope = (org_scope or "").strip() or None
        self.lease_store = ThreadBackedSandboxLeaseStore(threads, org_scope=self.org_scope)
        self._external_on_audit = on_audit_event
        self._lock = threading.Lock()
        self._audit: deque[SandboxAuditEvent] = deque(maxlen=1000)
        self._active_turns: dict[tuple[str, str], int] = {}
        self._resolve_turn_lock_agent = resolve_turn_lock_agent
        self._held_locks: ContextVar[frozenset[tuple[str, str]]] = ContextVar("held_workspace_locks", default=frozenset())
        self.egress_proxy: SandboxEgressProxy | None = None
        self.identity_broker: SandboxIdentityBroker | None = None
        self._loaded_proxy_ca: ProxyCertificateAuthority | None = None
        self._host_ca_temp_dir: Path | None = None
        self._host_ca_cert_path: str | None = None
        self._host_ca_bundle_path: str | None = None
        self.provider = create_sandbox_provider(
            binding,
            base_dir=base_dir,
            lease_store=self.lease_store,
            file_store=file_store,
            host_node=self.host_node,
            on_audit_event=self._record_audit,
            attach_runtime_hooks=self._attach_hooks,
            org_scope=self.org_scope,
            resolve_turn_lock_agent=resolve_turn_lock_agent,
            is_turn_active=self.is_turn_active,
        )
        self._try_start_egress_proxy_eagerly()
        self._stop_reaper = threading.Event()
        self._reaper_thread = threading.Thread(target=self._idle_reaper_loop, daemon=True)
        self._reaper_thread.start()

    @classmethod
    def try_create(
        cls,
        bindings: OrgBindingsConfig,
        *,
        base_dir: Path | None,
        threads: ThreadStore,
        file_store: FileStore | None = None,
        host_node: str | None = None,
        org_scope: str | None = None,
        on_audit_event: Callable[[SandboxAuditEvent], None] | None = None,
        resolve_turn_lock_agent: Callable[[str], str] | None = None,
    ) -> AgentSandboxManager | None:
        if bindings.sandboxes is None:
            return None
        return cls(
            bindings.sandboxes,
            base_dir=base_dir,
            threads=threads,
            file_store=file_store,
            host_node=host_node,
            org_scope=org_scope,
            on_audit_event=on_audit_event,
            resolve_turn_lock_agent=resolve_turn_lock_agent,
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

    @property
    def held_locks(self) -> frozenset[tuple[str, str]]:
        """The thread store locks the caller holds, as (name, key)."""
        return self._held_locks.get()

    @contextmanager
    def holding_locks(self, locks: Iterable[tuple[str, str]]) -> Iterator[None]:
        """Tells `lock_workspace` that the caller already holds these thread store locks."""
        token = self._held_locks.set(self._held_locks.get().union(locks))
        try:
            yield
        finally:
            self._held_locks.reset(token)

    @contextmanager
    def lock_workspace(self, owner: str, key: str) -> Iterator[None]:
        """Keeps other replicas out of a workspace (.NET `WithWorkspaceLockAsync`) unless the caller already does. Take it
        before `begin_turn`, after which this process no longer waits for the lock."""
        resolve = self._resolve_turn_lock_agent
        lock = ((resolve(owner) if resolve is not None else None) or owner, key)
        if lock in self.held_locks:
            yield
            return
        with self.lease_store.lock_sandbox(*lock), self.holding_locks([lock]):
            yield

    def begin_turn(self, agent_name: str, thread_key: str) -> None:
        with self._lock:
            k = (agent_name, thread_key)
            self._active_turns[k] = self._active_turns.get(k, 0) + 1

    def end_turn(self, agent_name: str, thread_key: str, *, touch_lease: bool = False) -> None:
        if touch_lease:
            try:
                lease = self.lease_store.load(agent_name, thread_key)
                if lease is not None and str(lease.state or "").lower() == "running":
                    lease.last_active_utc = utc_now_iso()
                    self.lease_store.save(lease)
            except Exception:
                pass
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
        return int(reap_fn(self.binding.idle_ttl_minutes * 60.0, self.binding.snapshot_on_idle, self.is_turn_active))

    def _idle_reaper_loop(self) -> None:
        period = max(5.0, min(self.binding.idle_ttl_minutes * 15.0, 60.0))
        while not self._stop_reaper.wait(period):
            try:
                self.reap_idle()
            except Exception:
                pass

    def acquire(self, agent_name: str, thread_key: str, profile_name: str, profile: SandboxProfileEntry) -> tuple[Any, SandboxLeaseRef, bool, bool]:
        sbx, lease, created, hydrated = self.provider.acquire(agent_name, thread_key, profile_name, profile)
        if profile.credentials:
            if callable(getattr(sbx, "start_process", None)):
                sbx = _SecretScrubbingInteractiveSandbox(sbx, profile)
            else:
                sbx = _SecretScrubbingSandbox(sbx, profile)
        return sbx, lease, created, hydrated

    def snapshot(self, agent_name: str, thread_key: str) -> SandboxLeaseRef | None:
        return self.provider.snapshot(agent_name, thread_key)

    def destroy(self, agent_name: str, thread_key: str, purge_workspace: bool = False) -> bool:
        return self.provider.destroy(agent_name, thread_key, purge_workspace=purge_workspace)

    def _resolve_proxy_signing_secret(self) -> str | None:
        return self.proxy_options.proxy_signing_secret or (os.environ.get("AORG_CLUSTER_SECRET") or "").strip() or None

    def _try_start_egress_proxy_eagerly(self) -> None:
        options, profiles = self.proxy_options, self.binding.profiles.values()
        has_credentials = any(profile.credentials for profile in profiles)
        should_start = (
            options.proxy_port > 0 and has_credentials
            if options.external_proxy_url
            else options.proxy_port > 0 or (options.proxy_host is not None and any(p.needs_proxy for p in profiles))
        )
        if should_start:
            is_container = self.binding.backend in ("docker", "oci")
            self._ensure_proxy("0.0.0.0" if is_container or options.proxy_host else "127.0.0.1", options.proxy_port)

    def _ensure_host_ca_bundle_files(self, ca_pem: str) -> tuple[str, str, str]:
        with self._lock:
            if (
                self._host_ca_cert_path
                and self._host_ca_bundle_path
                and self._host_ca_temp_dir is not None
                and Path(self._host_ca_cert_path).is_file()
                and Path(self._host_ca_bundle_path).is_file()
            ):
                return self._host_ca_cert_path, self._host_ca_bundle_path, str(self._host_ca_temp_dir)
            tmp_dir, ca_path, bundle_path, curl_home = write_host_ca_bundle_files(ca_pem)
            self._host_ca_temp_dir = tmp_dir
            self._host_ca_cert_path = ca_path
            self._host_ca_bundle_path = bundle_path
            return ca_path, bundle_path, curl_home

    def _ensure_proxy(self, bind_host: str, port: int = 0) -> SandboxEgressProxy:
        with self._lock:
            if self.egress_proxy is not None:
                return self.egress_proxy

            options = self.proxy_options
            if bool(options.proxy_ca_cert) != bool(options.proxy_ca_key):
                raise SandboxError(
                    "PROVIDER_ERROR",
                    "Both [sandboxes].proxy_ca_cert and [sandboxes].proxy_ca_key must be configured together.",
                )

            ca: ProxyCertificateAuthority | None = None
            if (options.proxy_tls or options.proxy_tls_intercept != "off") and options.proxy_ca_cert and options.proxy_ca_key:
                ca = ProxyCertificateAuthority.load_from_pem_files(
                    resolve_path(options.proxy_ca_cert, self._base_dir), resolve_path(options.proxy_ca_key, self._base_dir))

            extra_sans: list[str] = []
            if options.proxy_host:
                extra_sans.append(options.proxy_host)
            if options.proxy_public_url:
                extra_sans.append(parse_http_proxy_url(options.proxy_public_url, "proxy_public_url").hostname or "")
            if (options.external_proxy_url and not has_url_userinfo(options.external_proxy_url)
                    and (options.proxy_port or options.proxy_host)):
                extra_sans.append(parse_http_proxy_url(options.external_proxy_url, "external_proxy_url").hostname or "")
            extra_sans.extend(options.proxy_tls_sans)

            try:
                self.egress_proxy = SandboxEgressProxy(
                    bind_host=bind_host,
                    port=port,
                    on_audit=self._record_audit,
                    proxy_tls=options.proxy_tls,
                    tls_intercept=options.proxy_tls_intercept,
                    certificate_authority=ca,
                    proxy_tls_sans=extra_sans,
                    signing_secret=self._resolve_proxy_signing_secret(),
                    resolve_profile=self.binding.profiles.get,
                )
                self._loaded_proxy_ca = ca
            except Exception:
                if ca is not None:
                    ca.close()
                raise
            return self.egress_proxy

    def _ensure_identity_broker(self, bind_host: str, port: int = 0) -> SandboxIdentityBroker:
        with self._lock:
            if self.identity_broker is None:
                self.identity_broker = SandboxIdentityBroker(bind_host=bind_host, port=port, on_audit=self._record_audit)
            return self.identity_broker

    def _attach_hooks(self, profile: SandboxProfileEntry, agent_name: str, thread_key: str) -> SandboxRuntimeHooks | None:
        needs_proxy, needs_id = profile.needs_proxy, profile.needs_identity
        if not needs_proxy and not needs_id:
            return None

        backend, options = self.binding.backend, self.proxy_options
        is_container = backend in ("docker", "oci")
        is_cloud = backend in ("k8s_agent_sandbox", "aca_sandbox", "daytona", "e2b")
        custom_proxy_host = options.proxy_host or ""
        proxy_public_url = options.proxy_public_url or ""
        external_proxy_url = options.external_proxy_url or ""
        proxy_port = options.proxy_port

        has_built_in_remote_endpoint = bool(proxy_public_url or custom_proxy_host or proxy_port > 0)
        ext_proxy_has_userinfo = has_url_userinfo(external_proxy_url)
        use_standalone_external_proxy = bool(
            external_proxy_url and not proxy_public_url and (ext_proxy_has_userinfo or not has_built_in_remote_endpoint)
        )
        effective_public_proxy_base = (
            proxy_public_url
            if proxy_public_url
            else (external_proxy_url if (external_proxy_url and not use_standalone_external_proxy) else "")
        )
        effective_public_proxy_opt = "proxy_public_url" if proxy_public_url else "external_proxy_url"

        effective_proxy_host_for_bypass = custom_proxy_host
        if effective_public_proxy_base:
            effective_proxy_host_for_bypass = (
                parse_http_proxy_url(effective_public_proxy_base, effective_public_proxy_opt).hostname or ""
            ).strip("[]")

        bind_host = "0.0.0.0" if (is_container or has_built_in_remote_endpoint) else "127.0.0.1"
        container_host = custom_proxy_host or ("host.docker.internal" if is_container else "127.0.0.1")

        proxy_tok: str | None = None
        id_tok: str | None = None
        proxy_ca_pem: str | None = None
        c_env: dict[str, str] = {}
        h_env: dict[str, str] = {}
        has_reachable_gateway = False

        if needs_proxy:
            creds = profile.credentials
            start_built_in_proxy = (not use_standalone_external_proxy) or (
                bool(creds) and (not is_cloud or bool(proxy_public_url) or bool(custom_proxy_host))
            )
            if start_built_in_proxy:
                proxy = self._ensure_proxy(bind_host, proxy_port)
                proxy_tok = proxy.register_lease(agent_name, thread_key, profile)
                c_url = (
                    build_authenticated_proxy_url(effective_public_proxy_base, proxy_tok, effective_public_proxy_opt)
                    if effective_public_proxy_base
                    else proxy.build_proxy_url(proxy_tok, container_host)
                )
                h_url = proxy.build_proxy_url(proxy_tok, "127.0.0.1")
                if not use_standalone_external_proxy:
                    for k in ("HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy"):
                        c_env[k] = c_url
                        h_env[k] = h_url
                if creds:
                    has_reachable_gateway = True
                    c_env["AORG_CRED_GATEWAY_TOKEN"] = proxy_tok
                    h_env["AORG_CRED_GATEWAY_TOKEN"] = proxy_tok
                    for rule in creds:
                        rname = rule.name
                        suffix = "".join(c.upper() if c.isalnum() else "_" for c in rname)
                        c_env[f"AORG_CRED_GATEWAY_{suffix}"] = (
                            build_gateway_url_from_base(effective_public_proxy_base, rname, effective_public_proxy_opt)
                            if effective_public_proxy_base
                            else proxy.build_gateway_url(rname, container_host)
                        )
                        h_env[f"AORG_CRED_GATEWAY_{suffix}"] = proxy.build_gateway_url(rname, "127.0.0.1")
                if ((not use_standalone_external_proxy) or (has_reachable_gateway and proxy.proxy_tls_enabled)) and proxy.ca_cert_pem:
                    if backend == "aca_sandbox":
                        raise SandboxError(
                            "PROVIDER_ERROR",
                            "Cloud sandbox backend 'aca_sandbox' cannot provision host proxy CA bundles into ACA sessions. "
                            "Disable proxy_tls / proxy_tls_intercept for aca_sandbox, or terminate TLS externally via proxy_public_url with a publicly trusted certificate.",
                        )
                    proxy_ca_pem = proxy.ca_cert_pem
                    populate_proxy_ca_env(
                        c_env,
                        CONTAINER_PROXY_CA_PATH,
                        CONTAINER_PROXY_CA_BUNDLE_PATH,
                        CONTAINER_PROXY_CURL_HOME_PATH,
                    )
                    host_ca_path, host_bundle_path, host_curl_home = self._ensure_host_ca_bundle_files(proxy_ca_pem)
                    populate_proxy_ca_env(h_env, host_ca_path, host_bundle_path, host_curl_home)

        if needs_id and profile.cloud_identity is not None:
            cid = profile.cloud_identity
            broker = self._ensure_identity_broker(bind_host, options.identity_port)
            id_tok = broker.register_lease(agent_name, thread_key, cid)
            c_env.update(broker.build_sandbox_env(id_tok, cid, container_host))
            h_env.update(broker.build_sandbox_env(id_tok, cid, "127.0.0.1"))

        if needs_id or has_reachable_gateway:
            existing_np = (profile.env.get("NO_PROXY") or profile.env.get("no_proxy") or "").strip()
            default_bypass = (
                f"127.0.0.1,localhost,host.docker.internal,{effective_proxy_host_for_bypass}"
                if effective_proxy_host_for_bypass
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

        return SandboxRuntimeHooks(proxy_tok or id_tok or "", c_env, h_env, _revoke, proxy_ca_pem=proxy_ca_pem)

    def close(self) -> None:
        self._stop_reaper.set()
        self._reaper_thread.join(timeout=2.0)
        self.provider.close()
        if self.egress_proxy is not None:
            self.egress_proxy.close()
        if self._loaded_proxy_ca is not None:
            try:
                self._loaded_proxy_ca.close()
            except Exception:
                pass
        if self.identity_broker is not None:
            self.identity_broker.close()
        if self._host_ca_temp_dir is not None:
            shutil.rmtree(self._host_ca_temp_dir, ignore_errors=True)
