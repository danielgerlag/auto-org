"""High-level runtime sandbox manager coordinating provider, zero-secret egress proxy, cloud identity broker,
unified audit stream, and cancellable background idle maintenance."""
from __future__ import annotations

from collections import deque
from dataclasses import replace
import os
from pathlib import Path
import shutil
import threading
from typing import Any, Callable

from .file_store import FileStore
from .sandbox import (
    SandboxAuditEvent,
    SandboxError,
    SandboxLeaseRef,
    SandboxRuntimeHooks,
    ThreadBackedSandboxLeaseStore,
    create_sandbox_provider,
    default_host_node,
    resolve_path,
    utc_now_iso,
)
from .sandbox_identity import SandboxIdentityBroker
from .sandbox_proxy import (
    CONTAINER_PROXY_CA_BUNDLE_PATH,
    CONTAINER_PROXY_CA_PATH,
    CONTAINER_PROXY_CURL_HOME_PATH,
    ProxyCertificateAuthority,
    SandboxEgressProxy,
    build_authenticated_proxy_url,
    build_gateway_url_from_base,
    has_url_userinfo,
    parse_http_proxy_url,
    parse_proxy_tls_intercept_mode,
    populate_proxy_ca_env,
    scrub_credential_secrets,
    scrub_json_line,
    write_host_ca_bundle_files,
)
from .thread_store import ThreadStore


class _SecretScrubbingProcess:
    def __init__(self, inner: Any, profile_cfg: dict[str, Any]) -> None:
        self._inner = inner
        self._profile_cfg = profile_cfg

    @property
    def has_exited(self) -> bool:
        return bool(self._inner.has_exited)

    def write_line(self, line: str, timeout_sec: float | None = None) -> None:
        self._inner.write_line(line, timeout_sec=timeout_sec)

    def read_line(self, timeout_sec: float | None = None) -> str | None:
        line = self._inner.read_line(timeout_sec=timeout_sec)
        if line is None:
            return None
        return scrub_json_line(line, self._profile_cfg)

    def kill(self) -> None:
        self._inner.kill()

    def close(self) -> None:
        self._inner.close()


class _SecretScrubbingSandbox:
    """Thin proxy that scrubs configured credential secret values from exec stdout/stderr."""

    def __init__(self, inner: Any, profile_cfg: dict[str, Any]) -> None:
        self._inner = inner
        self._profile_cfg = profile_cfg

    def _strip_secret_env(self, extra_env: dict[str, str] | None) -> dict[str, str] | None:
        if not extra_env:
            return extra_env
        secret_keys = {
            str(c["secret_env"])
            for c in (self._profile_cfg.get("credentials") or [])
            if isinstance(c, dict) and c.get("secret_env")
        }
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
        stdout = scrub_credential_secrets(getattr(res, "stdout", ""), self._profile_cfg)
        stderr = scrub_credential_secrets(getattr(res, "stderr", ""), self._profile_cfg)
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
        return _SecretScrubbingProcess(proc, self._profile_cfg)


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
        resolve_turn_lock_agent: Callable[[str], str] | None = None,
    ) -> None:
        self.cfg = sandboxes_cfg
        self._base_dir = base_dir
        self.host_node = host_node or default_host_node()
        self.org_scope = (org_scope or "").strip() or None
        self.lease_store = ThreadBackedSandboxLeaseStore(threads, org_scope=self.org_scope)
        self._external_on_audit = on_audit_event
        self._lock = threading.Lock()
        self._audit: deque[SandboxAuditEvent] = deque(maxlen=1000)
        self._active_turns: dict[tuple[str, str], int] = {}
        self.egress_proxy: SandboxEgressProxy | None = None
        self.identity_broker: SandboxIdentityBroker | None = None
        self._loaded_proxy_ca: ProxyCertificateAuthority | None = None
        self._host_ca_temp_dir: Path | None = None
        self._host_ca_cert_path: str | None = None
        self._host_ca_bundle_path: str | None = None
        self.provider = create_sandbox_provider(
            sandboxes_cfg,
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
        bindings: dict[str, Any] | None,
        *,
        base_dir: Path | None,
        threads: ThreadStore,
        file_store: FileStore | None = None,
        host_node: str | None = None,
        org_scope: str | None = None,
        on_audit_event: Callable[[SandboxAuditEvent], None] | None = None,
        resolve_turn_lock_agent: Callable[[str], str] | None = None,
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
        effective_profile = profile_cfg if profile_cfg.get("name") else {**profile_cfg, "name": profile_name}
        sbx, lease, created, hydrated = self.provider.acquire(agent_name, thread_key, profile_name, effective_profile)
        if effective_profile.get("credentials"):
            if callable(getattr(sbx, "start_process", None)):
                sbx = _SecretScrubbingInteractiveSandbox(sbx, effective_profile)
            else:
                sbx = _SecretScrubbingSandbox(sbx, effective_profile)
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

            raw_tls = self.cfg.get("proxy_tls", False)
            proxy_tls = bool(raw_tls) if isinstance(raw_tls, bool) else str(raw_tls).strip().lower() == "true"
            intercept_mode = parse_proxy_tls_intercept_mode(self.cfg.get("proxy_tls_intercept"))

            ca_cert_opt = str(self.cfg.get("proxy_ca_cert") or "").strip()
            ca_key_opt = str(self.cfg.get("proxy_ca_key") or "").strip()
            if bool(ca_cert_opt) != bool(ca_key_opt):
                raise SandboxError(
                    "PROVIDER_ERROR",
                    "Both [sandboxes].proxy_ca_cert and [sandboxes].proxy_ca_key must be configured together.",
                )

            ca: ProxyCertificateAuthority | None = None
            if (proxy_tls or intercept_mode != "off") and ca_cert_opt and ca_key_opt:
                cert_full = resolve_path(ca_cert_opt, self._base_dir)
                key_full = resolve_path(ca_key_opt, self._base_dir)
                ca = ProxyCertificateAuthority.load_from_pem_files(cert_full, key_full)

            extra_sans: list[str] = []
            ph = str(self.cfg.get("proxy_host") or "").strip()
            if ph:
                extra_sans.append(ph)
            ppu = str(self.cfg.get("proxy_public_url") or "").strip()
            if ppu:
                parsed_ppu = parse_http_proxy_url(ppu, "proxy_public_url")
                if parsed_ppu.hostname:
                    extra_sans.append(parsed_ppu.hostname)
            epu = str(self.cfg.get("external_proxy_url") or "").strip()
            if epu and not has_url_userinfo(epu):
                raw_p = self.cfg.get("proxy_port")
                has_port = raw_p is not None and str(raw_p).isdigit() and 1 <= int(raw_p) <= 65535
                if has_port or ph:
                    parsed_epu = parse_http_proxy_url(epu, "external_proxy_url")
                    if parsed_epu.hostname:
                        extra_sans.append(parsed_epu.hostname)
            raw_sans = str(self.cfg.get("proxy_tls_sans") or "").strip()
            if raw_sans:
                extra_sans.extend(s.strip() for s in raw_sans.split(",") if s.strip())

            try:
                self.egress_proxy = SandboxEgressProxy(
                    bind_host=bind_host,
                    port=port,
                    on_audit=self._record_audit,
                    proxy_tls=proxy_tls,
                    tls_intercept=intercept_mode,
                    certificate_authority=ca,
                    proxy_tls_sans=extra_sans,
                    signing_secret=self._resolve_proxy_signing_secret(),
                    resolve_profile=self.get_profile,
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

    def _attach_hooks(self, profile_cfg: dict[str, Any], agent_name: str, thread_key: str) -> SandboxRuntimeHooks | None:
        egress = str(profile_cfg.get("egress", "deny_all")).strip().lower()
        needs_proxy = (egress == "proxy_only") or bool(profile_cfg.get("credentials"))
        cid = profile_cfg.get("cloud_identity") if isinstance(profile_cfg.get("cloud_identity"), dict) else None
        needs_id = bool(
            cid and (cid.get("aws_role_arn") or cid.get("azure_managed_identity_client_id") or cid.get("gcp_service_account"))
        )
        if not needs_proxy and not needs_id:
            return None

        backend = str(self.cfg.get("backend", "local_dir")).strip().lower()
        is_container = backend in ("docker", "oci")
        is_cloud = backend in ("k8s_agent_sandbox", "aca_sandbox", "daytona", "e2b")
        custom_proxy_host = str(self.cfg.get("proxy_host") or "").strip()
        proxy_public_url = str(self.cfg.get("proxy_public_url") or "").strip()
        external_proxy_url = str(self.cfg.get("external_proxy_url") or "").strip()
        raw_port = self.cfg.get("proxy_port")
        proxy_port = int(raw_port) if raw_port is not None and str(raw_port).isdigit() and 1 <= int(raw_port) <= 65535 else 0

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
            creds = profile_cfg.get("credentials") or []
            start_built_in_proxy = (not use_standalone_external_proxy) or (
                bool(creds) and (not is_cloud or bool(proxy_public_url) or bool(custom_proxy_host))
            )
            if start_built_in_proxy:
                proxy = self._ensure_proxy(bind_host, proxy_port)
                proxy_tok = proxy.register_lease(agent_name, thread_key, profile_cfg)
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
                        if isinstance(rule, dict) and rule.get("name"):
                            rname = str(rule["name"])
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

        if needs_id or has_reachable_gateway:
            existing_np = str((profile_cfg.get("env") or {}).get("NO_PROXY") or (profile_cfg.get("env") or {}).get("no_proxy") or "").strip()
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
