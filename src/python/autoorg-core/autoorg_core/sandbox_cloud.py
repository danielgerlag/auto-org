"""Cloud & cluster sandbox providers for Python: k8s_agent_sandbox, aca_sandbox, daytona, and e2b."""
from __future__ import annotations

import base64
from collections import deque
from contextlib import contextmanager
from datetime import datetime, timezone
import io
import json
import os
from pathlib import Path
import queue
import shlex
import socket
import subprocess
import tarfile
import threading
import time
from typing import Any, Callable
from urllib.error import HTTPError, URLError
from urllib.parse import quote, urlencode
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
from .sandbox_proxy import (
    DAYTONA_MAX_NETWORK_ALLOW_LIST_ENTRIES,
    build_provision_proxy_ca_cmd,
    compute_network_policy_hash,
    compute_runtime_policy_hash,
    extract_provider_error_message,
    get_configured_cloud_firewall_hosts,
    get_configured_cloud_proxy_host,
    has_cloud_identity,
    is_loopback_or_unspecified_host,
    parse_http_proxy_url,
    resolve_effective_external_proxy_url,
    resolve_proxy_ipv4_cidrs,
    resolve_proxy_ipv4_cidrs_for_hosts,
)


_DEFAULT_K8S_SA_DIR = "/var/run/secrets/kubernetes.io/serviceaccount"


class _KubernetesSdkClient:
    """Thin adapter around the official `kubernetes` Python SDK (`pip install 'autoorg-core[kubernetes]'`)."""

    def __init__(self, cfg: dict[str, Any]) -> None:
        self._cfg = cfg
        self._client_config: Any = None
        self._api_client: Any = None
        self.default_namespace: str | None = None
        self._init_client()

    def _init_client(self) -> None:
        try:
            from kubernetes import client as k8s_client, config as k8s_config  # type: ignore[import-not-found]
        except ImportError as exc:
            raise SandboxError(
                "PROVIDER_ERROR",
                "Kubernetes sandbox backend requires the official 'kubernetes' Python SDK. "
                "Install it with: pip install 'autoorg-core[kubernetes]' (or 'autoorg-core[sandboxes]').",
            ) from exc

        opts = self._cfg or {}
        explicit_server = str(opts.get("kube_api_server") or "").strip()
        try:
            if explicit_server:
                c = k8s_client.Configuration()
                c.host = explicit_server.rstrip("/")
                raw_insec = opts.get("kube_insecure_skip_tls_verify", False)
                insecure = bool(raw_insec) if isinstance(raw_insec, bool) else str(raw_insec).strip().lower() == "true"
                c.verify_ssl = not insecure
                ca_file = str(opts.get("kube_ca_cert_file") or "").strip()
                if ca_file:
                    c.ssl_ca_cert = ca_file
                cert_file = str(opts.get("kube_client_cert_file") or "").strip()
                key_file = str(opts.get("kube_client_key_file") or "").strip()
                if cert_file and key_file:
                    c.cert_file = cert_file
                    c.key_file = key_file
                tok_file = str(opts.get("kube_token_file") or "").strip()
                tok_val = str(opts.get("kube_token") or "").strip()
                if tok_file:
                    # Refresh file-backed tokens on every request so projected ServiceAccount token rotation never 401s.
                    c.api_key_prefix = {"authorization": "Bearer"}
                    c.api_key = {"authorization": Path(tok_file).read_text(encoding="utf-8").strip()}

                    def _refresh_token_from_file(config_obj: Any, _path: str = tok_file) -> None:
                        refreshed = Path(_path).read_text(encoding="utf-8").strip()
                        config_obj.api_key = {"authorization": refreshed}
                        config_obj.api_key_prefix = {"authorization": "Bearer"}

                    c.refresh_api_key_hook = _refresh_token_from_file
                elif tok_val:
                    c.api_key = {"authorization": tok_val}
                    c.api_key_prefix = {"authorization": "Bearer"}
                self.default_namespace = str(opts.get("namespace") or "").strip() or None
                self._client_config = c
                self._api_client = k8s_client.ApiClient(c)
                return

            kubeconfig = str(opts.get("kubeconfig") or "").strip() or None
            kube_context = str(opts.get("kube_context") or "").strip() or None
            if kubeconfig:
                c = k8s_client.Configuration()
                k8s_config.load_kube_config(config_file=kubeconfig, context=kube_context, client_configuration=c)
                self._client_config = c
                self._api_client = k8s_client.ApiClient(c)
                self.default_namespace = self._read_context_namespace(k8s_config, kubeconfig, kube_context)
                return

            if (
                os.environ.get("KUBERNETES_SERVICE_HOST")
                and os.environ.get("KUBERNETES_SERVICE_PORT")
                and os.path.isfile(os.path.join(_DEFAULT_K8S_SA_DIR, "token"))
            ):
                c = k8s_client.Configuration()
                k8s_config.load_incluster_config(client_configuration=c)
                self._client_config = c
                self._api_client = k8s_client.ApiClient(c)
                ns_path = os.path.join(_DEFAULT_K8S_SA_DIR, "namespace")
                if os.path.isfile(ns_path):
                    self.default_namespace = Path(ns_path).read_text(encoding="utf-8").strip() or None
                return

            c = k8s_client.Configuration()
            k8s_config.load_kube_config(context=kube_context, client_configuration=c)
            self._client_config = c
            self._api_client = k8s_client.ApiClient(c)
            self.default_namespace = self._read_context_namespace(k8s_config, None, kube_context)
        except SandboxError:
            raise
        except Exception as exc:
            raise SandboxError("PROVIDER_ERROR", f"Failed to initialize Kubernetes API client: {exc}") from exc

    @staticmethod
    def _is_timeout_error(exc: BaseException) -> bool:
        if isinstance(exc, TimeoutError):
            return True
        name = type(exc).__name__.lower()
        msg = str(exc).lower()
        return "timeout" in name or "timed out" in msg or "timeout" in msg

    @staticmethod
    def _read_context_namespace(k8s_config: Any, kubeconfig: str | None, context_name: str | None) -> str | None:
        try:
            contexts, active = k8s_config.list_kube_config_contexts(config_file=kubeconfig)
            chosen = active
            if context_name:
                for item in contexts:
                    if item.get("name") == context_name:
                        chosen = item
                        break
            ns = ((chosen or {}).get("context") or {}).get("namespace")
            return str(ns).strip() if ns else None
        except Exception:
            return None

    @staticmethod
    def _parse_group_version(api_version: str) -> tuple[str, str]:
        if "/" not in api_version:
            raise SandboxError("PROVIDER_ERROR", f"Invalid Kubernetes CRD apiVersion '{api_version}' (expected 'group/version').")
        group, version = api_version.split("/", 1)
        if not group or not version:
            raise SandboxError("PROVIDER_ERROR", f"Invalid Kubernetes CRD apiVersion '{api_version}' (expected 'group/version').")
        return group, version

    def apply_sandbox_claim(self, ns: str, api_version: str, claim_name: str, manifest: dict[str, Any]) -> bool:
        from kubernetes import client as k8s_client  # type: ignore[import-not-found]
        from kubernetes.client.rest import ApiException  # type: ignore[import-not-found]

        group, version = self._parse_group_version(api_version)
        custom = k8s_client.CustomObjectsApi(self._api_client)
        exists = False
        try:
            custom.get_namespaced_custom_object(group, version, ns, "sandboxclaims", claim_name, _request_timeout=20)
            exists = True
        except ApiException as exc:
            if exc.status != 404:
                raise SandboxError("PROVIDER_ERROR", f"Kubernetes API get SandboxClaim '{claim_name}' failed (HTTP {exc.status}): {exc.reason}") from exc
        except Exception as exc:
            raise SandboxError("PROVIDER_ERROR", f"Kubernetes API get SandboxClaim '{claim_name}' failed: {exc}") from exc

        if not exists:
            try:
                custom.create_namespaced_custom_object(group, version, ns, "sandboxclaims", manifest, _request_timeout=30)
                return True
            except ApiException as exc:
                if exc.status != 409:
                    raise SandboxError("PROVIDER_ERROR", f"Kubernetes API create SandboxClaim '{claim_name}' failed (HTTP {exc.status}): {exc.reason}") from exc
            except Exception as exc:
                raise SandboxError("PROVIDER_ERROR", f"Kubernetes API create SandboxClaim '{claim_name}' failed: {exc}") from exc

        try:
            # CustomObjectsApi.patch_namespaced_custom_object selects application/merge-patch+json natively across kubernetes 31+.
            custom.patch_namespaced_custom_object(group, version, ns, "sandboxclaims", claim_name, manifest, _request_timeout=30)
            return False
        except ApiException as exc:
            raise SandboxError("PROVIDER_ERROR", f"Kubernetes API patch SandboxClaim '{claim_name}' failed (HTTP {exc.status}): {exc.reason}") from exc
        except Exception as exc:
            raise SandboxError("PROVIDER_ERROR", f"Kubernetes API patch SandboxClaim '{claim_name}' failed: {exc}") from exc

    def wait_for_sandbox_claim_ready(self, ns: str, api_version: str, claim_name: str, timeout_sec: int = 60) -> dict[str, Any]:
        from kubernetes import client as k8s_client  # type: ignore[import-not-found]
        from kubernetes.client.rest import ApiException  # type: ignore[import-not-found]

        group, version = self._parse_group_version(api_version)
        custom = k8s_client.CustomObjectsApi(self._api_client)
        clamped = max(1, min(int(timeout_sec), 600))
        deadline = time.monotonic() + clamped
        last_detail: str | None = None
        attempt = 0

        def _timeout_err() -> SandboxError:
            detail = last_detail or "Ready condition not reached"
            return SandboxError(
                "PROVIDER_ERROR",
                f"Timed out waiting for SandboxClaim '{claim_name}' in namespace '{ns}' to become Ready after {clamped}s ({detail}).",
            )

        while True:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise _timeout_err()
            req_timeout = max(0.5, min(remaining, 15.0))
            try:
                obj = custom.get_namespaced_custom_object(
                    group, version, ns, "sandboxclaims", claim_name, _request_timeout=req_timeout
                )
                if isinstance(obj, dict):
                    conds = (obj.get("status") or {}).get("conditions") or []
                    for cond in conds:
                        if isinstance(cond, dict) and str(cond.get("type") or "").lower() == "ready":
                            st = cond.get("status")
                            reason = cond.get("reason")
                            msg = cond.get("message")
                            last_detail = f"status={st}, reason={reason}, message={msg}" if msg else f"status={st}, reason={reason}"
                            if str(st or "").lower() == "true":
                                return obj
            except ApiException as exc:
                if exc.status != 404:
                    raise SandboxError("PROVIDER_ERROR", f"Kubernetes API poll SandboxClaim '{claim_name}' failed (HTTP {exc.status}): {exc.reason}") from exc
            except Exception as exc:
                if self._is_timeout_error(exc):
                    if time.monotonic() >= deadline:
                        raise _timeout_err() from exc
                else:
                    raise SandboxError("PROVIDER_ERROR", f"Kubernetes API poll SandboxClaim '{claim_name}' failed: {exc}") from exc

            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise _timeout_err()
            delay = 0.2 if attempt < 5 else (0.5 if attempt < 15 else 1.0)
            attempt += 1
            time.sleep(min(delay, remaining))

    def resolve_claim_to_pod(
        self, ns: str, api_version: str, claim_name: str, ready_claim: dict[str, Any] | None = None
    ) -> tuple[str, str]:
        from kubernetes import client as k8s_client  # type: ignore[import-not-found]
        from kubernetes.client.rest import ApiException  # type: ignore[import-not-found]

        sb_obj = ((ready_claim or {}).get("status") or {}).get("sandbox") or {}
        sandbox_name = str(sb_obj.get("name") or sb_obj.get("Name") or "").strip() or claim_name
        core = k8s_client.CoreV1Api(self._api_client)
        try:
            pods = core.list_namespaced_pod(ns, label_selector=f"agents.x-k8s.io/sandbox-name={sandbox_name}", _request_timeout=20)
            items = getattr(pods, "items", None) or []
            first: str | None = None
            for pod in items:
                meta = getattr(pod, "metadata", None)
                name = str(getattr(meta, "name", "") or "").strip()
                if not name:
                    continue
                if first is None:
                    first = name
                terminating = getattr(meta, "deletion_timestamp", None) is not None
                phase = str(getattr(getattr(pod, "status", None), "phase", "") or "").lower()
                if not terminating and phase == "running":
                    return sandbox_name, name
            if first:
                return sandbox_name, first
        except ApiException:
            pass
        except Exception as exc:
            raise SandboxError("PROVIDER_ERROR", f"Kubernetes API list Pods failed: {exc}") from exc

        try:
            direct = core.read_namespaced_pod(sandbox_name, ns, _request_timeout=20)
            direct_name = str(getattr(getattr(direct, "metadata", None), "name", "") or "").strip()
            if direct_name:
                return sandbox_name, direct_name
        except ApiException as exc:
            if exc.status != 404:
                raise SandboxError("PROVIDER_ERROR", f"Kubernetes API get Pod '{sandbox_name}' failed (HTTP {exc.status}): {exc.reason}") from exc
        except Exception as exc:
            raise SandboxError("PROVIDER_ERROR", f"Kubernetes API get Pod '{sandbox_name}' failed: {exc}") from exc

        raise SandboxError(
            "PROVIDER_ERROR",
            f"Could not resolve backing Pod for SandboxClaim '{claim_name}' (sandbox='{sandbox_name}') in namespace '{ns}'.",
        )

    def get_sandbox_claim(self, ns: str, api_version: str, claim_name: str) -> dict[str, Any] | None:
        from kubernetes import client as k8s_client  # type: ignore[import-not-found]
        from kubernetes.client.rest import ApiException  # type: ignore[import-not-found]

        group, version = self._parse_group_version(api_version)
        custom = k8s_client.CustomObjectsApi(self._api_client)
        try:
            obj = custom.get_namespaced_custom_object(group, version, ns, "sandboxclaims", claim_name, _request_timeout=20)
            return obj if isinstance(obj, dict) else {}
        except ApiException as exc:
            if exc.status == 404:
                return None
            raise SandboxError("PROVIDER_ERROR", f"Kubernetes API get SandboxClaim '{claim_name}' failed (HTTP {exc.status}): {exc.reason}") from exc
        except Exception as exc:
            raise SandboxError("PROVIDER_ERROR", f"Kubernetes API get SandboxClaim '{claim_name}' failed: {exc}") from exc

    def delete_sandbox_claim(self, ns: str, api_version: str, claim_name: str) -> None:
        from kubernetes import client as k8s_client  # type: ignore[import-not-found]
        from kubernetes.client.rest import ApiException  # type: ignore[import-not-found]

        group, version = self._parse_group_version(api_version)
        custom = k8s_client.CustomObjectsApi(self._api_client)
        try:
            custom.delete_namespaced_custom_object(group, version, ns, "sandboxclaims", claim_name, _request_timeout=30)
        except ApiException as exc:
            if exc.status != 404:
                raise SandboxError("PROVIDER_ERROR", f"Kubernetes API delete SandboxClaim '{claim_name}' failed (HTTP {exc.status}): {exc.reason}") from exc
        except Exception as exc:
            raise SandboxError("PROVIDER_ERROR", f"Kubernetes API delete SandboxClaim '{claim_name}' failed: {exc}") from exc

    def exec_in_pod(
        self, ns: str, pod_name: str, command: list[str], *, container: str | None = None, timeout_sec: int = 60
    ) -> SandboxExecResult:
        from kubernetes import client as k8s_client  # type: ignore[import-not-found]
        from kubernetes.stream import stream as k8s_stream  # type: ignore[import-not-found]

        t0 = time.monotonic()
        clamped = max(1, min(int(timeout_sec), 600))
        deadline = t0 + clamped
        # kubernetes.stream.stream() mutates api_client.request for WebSocket upgrade; always use a dedicated ApiClient per exec!
        exec_api_client = k8s_client.ApiClient(self._client_config)
        core = k8s_client.CoreV1Api(exec_api_client)
        kwargs: dict[str, Any] = {
            "command": command,
            "stderr": True,
            "stdin": False,
            "stdout": True,
            "tty": False,
            "_preload_content": False,
            "_request_timeout": float(clamped),
        }
        if container:
            kwargs["container"] = container

        resp = None
        try:
            try:
                resp = k8s_stream(core.connect_get_namespaced_pod_exec, pod_name, ns, **kwargs)
            except Exception as exc:
                if self._is_timeout_error(exc):
                    return SandboxExecResult(-1, "", f"Kubernetes pod exec timed out after {clamped}s.", int((time.monotonic() - t0) * 1000), True)
                raise SandboxError("PROVIDER_ERROR", f"Kubernetes pod exec failed for pod '{pod_name}' in namespace '{ns}': {exc}") from exc

            stdout_parts: list[str] = []
            stderr_parts: list[str] = []
            timed_out = False
            try:
                while resp.is_open():
                    remaining = deadline - time.monotonic()
                    if remaining <= 0:
                        timed_out = True
                        break
                    resp.update(timeout=min(0.5, remaining))
                    if resp.peek_stdout():
                        stdout_parts.append(resp.read_stdout())
                    if resp.peek_stderr():
                        stderr_parts.append(resp.read_stderr())
                if not timed_out:
                    if resp.peek_stdout():
                        stdout_parts.append(resp.read_stdout())
                    if resp.peek_stderr():
                        stderr_parts.append(resp.read_stderr())
                rc = resp.returncode
                exit_code = -1 if timed_out else (int(rc) if rc is not None else 0)
            finally:
                try:
                    resp.close()
                except Exception:
                    pass

            if timed_out:
                return SandboxExecResult(-1, "", f"Kubernetes pod exec timed out after {clamped}s.", int((time.monotonic() - t0) * 1000), True)
            return SandboxExecResult(exit_code, "".join(stdout_parts), "".join(stderr_parts), int((time.monotonic() - t0) * 1000), False)
        finally:
            try:
                exec_api_client.close()
            except Exception:
                pass

    def close(self) -> None:
        if self._api_client is not None:
            try:
                self._api_client.close()
            except Exception:
                pass
            self._api_client = None


def _http_json_with_status(
    method: str,
    url: str,
    payload: dict[str, Any] | None = None,
    headers: dict[str, str] | None = None,
    timeout: int = 120,
) -> tuple[int, dict[str, Any]]:
    hdrs = dict(headers or {})
    data = None
    if payload is not None:
        data = json.dumps(payload).encode("utf-8")
        hdrs.setdefault("Content-Type", "application/json")
    req = Request(url, data=data, headers=hdrs, method=method)
    with urlopen(req, timeout=timeout) as resp:
        status = int(getattr(resp, "status", 200) or 200)
        raw = resp.read().decode("utf-8")
        parsed = json.loads(raw) if raw.strip().startswith("{") else {"raw": raw}
        return status, parsed


def _http_json(
    method: str,
    url: str,
    payload: dict[str, Any] | None = None,
    headers: dict[str, str] | None = None,
    timeout: int = 120,
) -> dict[str, Any]:
    _, parsed = _http_json_with_status(method, url, payload=payload, headers=headers, timeout=timeout)
    return parsed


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

    kind = backend.strip().lower()
    raw_enforced = cfg.get("egress_enforced", False)
    enforced = bool(raw_enforced) if isinstance(raw_enforced, bool) else str(raw_enforced).strip().lower() == "true"

    proxy_public_url = str(cfg.get("proxy_public_url") or "").strip()
    external_proxy_url = str(cfg.get("external_proxy_url") or "").strip()
    if proxy_public_url:
        parse_http_proxy_url(proxy_public_url, "proxy_public_url")
    if external_proxy_url:
        parse_http_proxy_url(external_proxy_url, "external_proxy_url")

    if kind in ("e2b", "daytona"):
        if egress == "deny_all":
            return
        if egress == "proxy_only":
            configured_host = get_configured_cloud_proxy_host(cfg)
            if configured_host and not is_loopback_or_unspecified_host(configured_host):
                return
            if enforced and not configured_host:
                return
            if configured_host:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"Cloud sandbox backend '{backend}' with profile egress='proxy_only' cannot route to loopback/unspecified proxy host '{configured_host}'. "
                    "Configure a routable [sandboxes].proxy_host, [sandboxes].proxy_public_url, or [sandboxes].external_proxy_url.",
                )
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Cloud sandbox backend '{backend}' with profile egress='proxy_only' requires a routable proxy endpoint so provider firewall rules can restrict egress to the proxy. "
                "Configure [sandboxes].proxy_host (with optional proxy_port), [sandboxes].proxy_public_url, or [sandboxes].external_proxy_url (or set [sandboxes].egress_enforced = true / use egress='allow_all').",
            )

    has_ext_proxy = bool(external_proxy_url)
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
    effective_proxy = resolve_effective_external_proxy_url(cfg, profile_cfg, hooks)
    if effective_proxy:
        for pk in ("HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy"):
            env[pk] = effective_proxy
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
        self._hooks_attached_monotonic = time.monotonic()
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
            raise SandboxError("PROVIDER_ERROR", res.stderr or res.stdout)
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
            raise SandboxError("PROVIDER_ERROR", res.stderr or res.stdout)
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
            raise SandboxError("PROVIDER_ERROR", res.stderr or res.stdout)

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
        res = self.exec(_build_export_tar_gz_cmd(self.workdir))
        if res.timed_out or res.exit_code != 0:
            raise SandboxError("PROVIDER_ERROR", f"Export timed out: {res.stderr}" if res.timed_out else f"Export failed: {res.stderr}")
        return base64.b64decode(res.stdout.strip())

    def import_workspace_tar_gz(self, data: bytes) -> None:
        b64 = base64.b64encode(data).decode("ascii")
        res = self.exec(f'printf "%s" {shlex.quote(b64)} | base64 -d | tar -xzf - -C {shlex.quote(self.workdir)}')
        if res.exit_code != 0:
            raise SandboxError("PROVIDER_ERROR", f"Import failed: {res.stderr}")


def _build_export_tar_gz_cmd(workdir: str) -> str:
    return (
        '_tmp=$(mktemp /tmp/.aorg-export-XXXXXX.tar.gz 2>/dev/null || printf \'/tmp/.aorg-export-%s.tar.gz\' "$$") && '
        'trap \'rm -f "$_tmp"\' EXIT && '
        f'tar -czf "$_tmp" -C {shlex.quote(workdir)} . && '
        'base64 "$_tmp" | tr -d "\\n"'
    )


def _build_timed_shell_command(full_cmd: str, timeout_sec: int, timeout_sentinel: str) -> str:
    clamped = max(1, min(int(timeout_sec), 600))
    quoted_cmd = shlex.quote(full_cmd)
    quoted_sentinel = shlex.quote(timeout_sentinel)
    return (
        f"if command -v setsid >/dev/null 2>&1; then setsid sh -c {quoted_cmd} & else sh -c {quoted_cmd} & fi; "
        "_pid=$!; "
        "("
        "_sp=''; "
        "trap 'test -n \"$_sp\" && kill $_sp 2>/dev/null; exit 0' TERM INT; "
        f"sleep {clamped} & _sp=$!; "
        "wait $_sp 2>/dev/null; "
        "trap '' TERM INT; "
        "kill -TERM -$_pid $_pid 2>/dev/null; "
        "if kill -0 -$_pid 2>/dev/null || kill -0 $_pid 2>/dev/null; then "
        "sleep 1; "
        "kill -KILL -$_pid $_pid 2>/dev/null; "
        "fi; "
        "exit 124"
        ") >/dev/null 2>&1 & "
        "_wd=$!; "
        "wait $_pid; _rc=$?; "
        "kill -TERM $_wd 2>/dev/null; "
        "wait $_wd 2>/dev/null; "
        f"if [ $? -eq 124 ]; then printf '%s\\n' {quoted_sentinel} >&2; exit 124; fi; "
        "exit $_rc"
    )


class KubernetesAgentSandbox(_BaseRemoteSandbox):
    def __init__(
        self,
        provider: Any,
        profile_cfg: dict[str, Any],
        pod_namespace: str,
        pod_name: str,
        readonly_set: set[str],
        lease: SandboxLeaseRef,
        hooks: SandboxRuntimeHooks | None,
    ) -> None:
        super().__init__(provider, profile_cfg, readonly_set, lease, hooks)
        self._pod_namespace = pod_namespace
        self._pod_name = pod_name
        self._last_exec_ts: float | None = None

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
            self._record_exec_activity()
            return SandboxExecResult(
                int(r.get("exitCode", 0)),
                str(r.get("stdout", "")),
                str(r.get("stderr", "")),
                int((time.monotonic() - t0) * 1000),
                bool(r.get("timedOut", False)),
            )
        env_prefix = ""
        for ek, ev in merged_env.items():
            if ek and ek.isidentifier():
                env_prefix += f"export {ek}={shlex.quote(str(ev))}; "
        full_cmd = f"cd {shlex.quote(exec_dir)} && {env_prefix}{command}"
        clamped = max(1, min(int(timeout_sec), 600))
        timeout_sentinel = f"__aorg_k8s_timeout_{uuid.uuid4().hex}__"
        wrapped_cmd = _build_timed_shell_command(full_cmd, clamped, timeout_sentinel)
        k8s = self._provider._get_or_create_k8s_client()
        res = k8s.exec_in_pod(
            self._pod_namespace,
            self._pod_name,
            ["sh", "-c", wrapped_cmd],
            container=self._provider._k8s_container,
            timeout_sec=clamped,
        )
        if not res.timed_out and res.exit_code == 124 and timeout_sentinel in res.stderr:
            cleaned = res.stderr.replace(timeout_sentinel, "").strip()
            msg = f"Kubernetes pod exec timed out after {clamped}s."
            res = SandboxExecResult(-1, res.stdout, f"{cleaned}\n{msg}" if cleaned else msg, res.duration_ms, True)
        self._record_exec_activity()
        self._provider._record_audit("exec", self.agent_name, self.thread_key, f"k8s exec pod={self._pod_name} exit={res.exit_code} timedOut={res.timed_out} ({res.duration_ms}ms)")
        return res

    def _record_exec_activity(self) -> None:
        self._last_exec_ts = datetime.now(timezone.utc).timestamp()
        if self._provider._active.get((self.agent_name, self.thread_key)) is not self:
            return
        try:
            skip_dist_lock = self._provider._is_turn_active is not None and self._provider._is_turn_active(self.agent_name, self.thread_key)
            lock_ctx = None
            if not skip_dist_lock and hasattr(self._provider._lease_store, "lock_sandbox"):
                lock_agent = self._provider._resolve_lock_agent(self.agent_name, self.thread_key, self.current_lease)
                lock_ctx = self._provider._lease_store.lock_sandbox(lock_agent, self.thread_key)
            if lock_ctx is not None:
                lock_ctx.__enter__()
            try:
                persisted = self._provider._lease_store.load(self.agent_name, self.thread_key)
                if (
                    persisted is None
                    or not self._provider._is_live_claim_state(persisted.state)
                    or persisted.sandbox_id != self.sandbox_id
                ):
                    return
                persisted_pod = str(persisted.metadata.get("podName") or "").strip()
                if persisted_pod and persisted_pod != self._pod_name:
                    return
                persisted.state = "running"
                persisted.last_active_utc = utc_now_iso()
                self._provider._lease_store.save(persisted)
                self.current_lease = persisted
            finally:
                if lock_ctx is not None:
                    lock_ctx.__exit__(None, None, None)
        except Exception:
            pass

    def start_process(
        self,
        command: str,
        args: list[str] | None = None,
        *,
        working_directory: str | None = None,
        extra_env: dict[str, str] | None = None,
    ) -> _K8sSandboxProcess:
        if self._provider._api_endpoint:
            raise SandboxError(
                "PROVIDER_ERROR",
                "k8s_agent_sandbox HTTP api_endpoint does not support persistent stdio streams; "
                "use direct Kubernetes API (in-cluster/kubeconfig) or transport='http'.",
            )
        from kubernetes import client as k8s_client  # type: ignore[import-not-found]
        from kubernetes.stream import stream as k8s_stream  # type: ignore[import-not-found]

        exec_dir = resolve_jailed_posix_path(self.workdir, working_directory)[0] if working_directory else self.workdir
        merged_env = _build_merged_remote_env(self._profile, self._provider._cfg, self._hooks, extra_env)
        env_prefix = "".join(
            f"export {ek}={shlex.quote(ev)}; "
            for ek, ev in merged_env.items()
            if ek and not ek[0].isdigit() and all(c.isalnum() or c == "_" for c in ek)
        )
        cmd = [
            "sh",
            "-c",
            f"cd {shlex.quote(exec_dir)} && {env_prefix}exec \"$@\"",
            "_",
            str(command),
            *[str(a) for a in (args or [])],
        ]
        k8s = self._provider._get_or_create_k8s_client()
        exec_api_client = k8s_client.ApiClient(k8s._client_config)
        core = k8s_client.CoreV1Api(exec_api_client)
        kwargs: dict[str, Any] = {
            "command": cmd,
            "stderr": True,
            "stdin": True,
            "stdout": True,
            "tty": False,
            "_preload_content": False,
        }
        if self._provider._k8s_container:
            kwargs["container"] = self._provider._k8s_container
        try:
            resp = k8s_stream(core.connect_get_namespaced_pod_exec, self._pod_name, self._pod_namespace, **kwargs)
        except Exception as exc:
            try:
                exec_api_client.close()
            except Exception:
                pass
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Kubernetes pod interactive exec failed for pod '{self._pod_name}' in namespace '{self._pod_namespace}': {exc}",
            ) from exc

        self._record_exec_activity()
        self._provider._record_audit("exec", self.agent_name, self.thread_key, f"k8s stdio process started in pod={self._pod_name}: {command[:120]}")
        return _K8sSandboxProcess(resp, exec_api_client)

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
        self._last_exec_ts = None
        return self.current_lease

    def destroy(self, purge_workspace: bool = False) -> None:
        self.revoke_hooks()
        if self._provider._api_endpoint:
            hdrs = {"Authorization": f"Bearer {self._provider._api_token}"} if self._provider._api_token else {}
            _http_json("DELETE", f"{self._provider._api_endpoint.rstrip('/')}/sandboxes/claims/{quote(self.sandbox_id, safe='')}?purge={purge_workspace}", headers=hdrs)
        else:
            k8s = self._provider._get_or_create_k8s_client()
            k8s.delete_sandbox_claim(self._pod_namespace, self._provider._k8s_api_version, self.sandbox_id.lower())
        if purge_workspace:
            self._provider._lease_store.delete(self.agent_name, self.thread_key)


_ACA_DEFAULT_SCOPE = "https://dynamicsessions.io/.default"
_ACA_DEFAULT_SHELL_API_VERSION = "2025-02-02-preview"
_ACA_DEFAULT_CODE_API_VERSION = "2024-02-02-preview"
_ACA_DEFAULT_WORKDIR = "/mnt/data"
_ACA_TOKEN_REFRESH_BUFFER_SEC = 300.0


class _K8sSandboxProcess:
    """Single-thread I/O pump over Kubernetes `WSClient` so SSL sockets are never read and written concurrently."""

    def __init__(self, resp: Any, api_client: Any) -> None:
        self._resp = resp
        self._api_client = api_client
        self._lines: queue.Queue[str | None] = queue.Queue()
        self._outgoing: queue.Queue[tuple[str, threading.Event, list[BaseException]] | None] = queue.Queue()
        self._exited = False
        self._io_thread = threading.Thread(target=self._io_loop, daemon=True)
        self._io_thread.start()

    def _io_loop(self) -> None:
        buf = ""
        try:
            while not self._exited and self._resp.is_open():
                while True:
                    try:
                        item = self._outgoing.get_nowait()
                    except queue.Empty:
                        break
                    if item is None:
                        self._exited = True
                        break
                    out_line, done, err_box = item
                    try:
                        self._resp.write_stdin(out_line)
                    except BaseException as exc:  # noqa: BLE001
                        err_box.append(exc)
                    finally:
                        done.set()
                if self._exited:
                    break
                self._resp.update(timeout=0.05)
                if self._resp.peek_stdout():
                    buf += self._resp.read_stdout()
                    while "\n" in buf:
                        line, buf = buf.split("\n", 1)
                        self._lines.put(line.rstrip("\r"))
                if self._resp.peek_stderr():
                    self._resp.read_stderr()
            if buf:
                self._lines.put(buf.rstrip("\r"))
        except Exception:
            pass
        finally:
            self._exited = True
            while True:
                try:
                    pending = self._outgoing.get_nowait()
                except queue.Empty:
                    break
                if pending is not None:
                    _, done, err_box = pending
                    err_box.append(RuntimeError("Kubernetes sandbox process has already exited."))
                    done.set()
            self._lines.put(None)
            try:
                self._resp.close()
            except Exception:
                pass
            try:
                self._api_client.close()
            except Exception:
                pass

    @property
    def has_exited(self) -> bool:
        return self._exited or not self._io_thread.is_alive()

    def write_line(self, line: str, timeout_sec: float | None = None) -> None:
        if self.has_exited:
            raise RuntimeError("Kubernetes sandbox process has already exited.")
        done = threading.Event()
        err_box: list[BaseException] = []
        self._outgoing.put((line + "\n", done, err_box))
        if not done.wait(timeout=timeout_sec):
            self.kill()
            raise TimeoutError(f"Timed out writing to Kubernetes sandbox process stdin after {timeout_sec}s.")
        if err_box:
            raise err_box[0]

    def read_line(self, timeout_sec: float | None = None) -> str | None:
        try:
            return self._lines.get(timeout=timeout_sec)
        except queue.Empty as exc:
            raise TimeoutError(f"Timed out waiting for Kubernetes sandbox process output after {timeout_sec}s.") from exc

    def kill(self) -> None:
        self._exited = True
        self._outgoing.put(None)
        if threading.current_thread() is not self._io_thread:
            self._io_thread.join(timeout=2.0)

    def close(self) -> None:
        self.kill()


def _is_aca_v2025_or_newer(api_version: str) -> bool:
    v = (api_version or "").strip()
    return len(v) >= 4 and v[:4].isdigit() and int(v[:4]) >= 2025


def _aca_scope_to_resource(scope: str) -> str:
    s = scope.strip()
    if s.lower().endswith("/.default"):
        return s[: -len("/.default")]
    return s.rstrip("/")


def _split_aca_path(rel: str) -> tuple[str | None, str]:
    idx = rel.rfind("/")
    return (None, rel) if idx < 0 else (rel[:idx], rel[idx + 1 :])


def _escape_path_segments(rel: str) -> str:
    return "/".join(quote(seg, safe="") for seg in rel.split("/"))


def _parse_oauth_token_response(payload: dict[str, Any]) -> tuple[str, float]:
    token = str(payload.get("access_token") or payload.get("accessToken") or "").strip()
    if not token:
        raise ValueError("Token response did not contain 'access_token' or 'accessToken'.")
    now = time.time()
    expires_on = now + 2700.0
    raw_exp = payload.get("expires_on") if payload.get("expires_on") is not None else payload.get("expiresOn")
    if raw_exp is not None:
        if isinstance(raw_exp, (int, float)):
            expires_on = float(raw_exp)
        elif isinstance(raw_exp, str) and raw_exp.strip():
            s = raw_exp.strip()
            try:
                expires_on = float(int(s))
            except ValueError:
                try:
                    dt = datetime.fromisoformat(s.replace("Z", "+00:00"))
                    if dt.tzinfo is None:
                        dt = dt.replace(tzinfo=timezone.utc)
                    expires_on = dt.timestamp()
                except ValueError:
                    pass
    elif payload.get("expires_in") is not None:
        try:
            expires_on = now + float(payload["expires_in"])
        except (TypeError, ValueError):
            pass
    return token, expires_on


def _try_parse_aca_exit_code(obj: Any, key: str) -> tuple[bool, int, bool]:
    if not isinstance(obj, dict) or key not in obj or obj[key] is None:
        return False, 0, False
    val = obj[key]
    if isinstance(val, bool):
        return False, 0, False
    if isinstance(val, int):
        return True, val, False
    if isinstance(val, str):
        s = val.strip()
        if not s:
            return False, 0, False
        try:
            return True, int(s), False
        except ValueError:
            pass
        low = s.lower()
        if low == "succeeded":
            return True, 0, False
        if low == "timedout":
            return True, 124, True
        if low in ("failed", "error"):
            return True, 1, False
    return False, 0, False


def _parse_aca_exec_response(data: dict[str, Any], fallback_duration_ms: int) -> SandboxExecResult:
    result_obj = data.get("result") if isinstance(data.get("result"), dict) else None
    props_obj = data.get("properties") if isinstance(data.get("properties"), dict) else None

    def _pick_str(key: str) -> str:
        for src in (result_obj, props_obj, data):
            if isinstance(src, dict) and isinstance(src.get(key), str):
                return src[key]
        return ""

    duration_ms = fallback_duration_ms
    for src in (result_obj, props_obj, data):
        if isinstance(src, dict) and isinstance(src.get("executionTimeInMilliseconds"), (int, float)):
            duration_ms = int(src["executionTimeInMilliseconds"])
            break

    exit_code = 0
    timed_out = False
    for src, key in (
        (result_obj, "exitCode"),
        (props_obj, "exitCode"),
        (data, "exitCode"),
        (data, "status"),
        (props_obj, "status"),
        (result_obj, "status"),
    ):
        found, code, to = _try_parse_aca_exit_code(src, key)
        if found:
            exit_code = code
            timed_out = to
            break

    return SandboxExecResult(exit_code, _pick_str("stdout"), _pick_str("stderr"), duration_ms, timed_out)


def _parse_aca_file_list(
    data: dict[str, Any],
    requested_rel: str,
    is_v2025: bool,
    readonly_set: set[str],
) -> list[SandboxFileEntry]:
    now = utc_now_iso()
    out: list[SandboxFileEntry] = []
    for item in data.get("value") or []:
        if not isinstance(item, dict):
            continue
        p = item.get("properties") if isinstance(item.get("properties"), dict) else item
        raw_name = str(p.get("filename") or p.get("name") or "").lstrip("/")
        if not raw_name:
            continue
        full_path = f"{requested_rel}/{raw_name}" if (is_v2025 and requested_rel != "." and "/" not in raw_name) else raw_name
        if not is_v2025 and requested_rel != ".":
            if full_path != requested_rel and not full_path.startswith(requested_rel + "/"):
                continue
        is_dir = str(p.get("type") or "").strip().lower() == "directory"
        raw_size = p.get("size") if p.get("size") is not None else p.get("sizeInBytes")
        size = 0 if is_dir else int(raw_size or 0)
        modified = str(p.get("lastModifiedAt") or p.get("lastModifiedTime") or now)
        out.append(SandboxFileEntry(full_path, is_dir, size, modified, full_path in readonly_set))
    return out


class _StaleRemoteSandboxError(SandboxError):
    def __init__(self, status_code: int, sandbox_id: str) -> None:
        super().__init__("PROVIDER_ERROR", f"Remote sandbox '{sandbox_id}' is no longer available (HTTP {status_code}).")


def _is_remote_timeout_message(text: str | None) -> bool:
    if not text:
        return False
    low = text.lower()
    return (
        "timed out" in low
        or "deadline exceeded" in low
        or "execution timeout" in low
        or "command timeout" in low
    )


class AcaOrRemoteSandbox(_BaseRemoteSandbox):
    def __init__(self, provider: Any, profile_cfg: dict[str, Any], readonly_set: set[str], lease: SandboxLeaseRef, hooks: SandboxRuntimeHooks | None) -> None:
        super().__init__(provider, profile_cfg, readonly_set, lease, hooks)
        self._last_exec_ts: float | None = None
        self._suppress_recovery_depth = 0
        if self.backend == "aca_sandbox":
            self.workdir = provider._resolve_aca_workdir(profile_cfg)

    @contextmanager
    def _suppress_recovery(self):
        self._suppress_recovery_depth += 1
        try:
            yield
        finally:
            self._suppress_recovery_depth -= 1

    def _aca_url(self, path_and_query: str) -> str:
        sep = "&" if "?" in path_and_query else "?"
        return f"{self._provider._endpoint.rstrip('/')}{path_and_query}{sep}api-version={quote(self._provider._api_version, safe='')}"

    def list_files(self, relative_path: str = ".") -> list[SandboxFileEntry]:
        if self.backend != "aca_sandbox":
            return super().list_files(relative_path)
        _, rel = resolve_jailed_posix_path(self.workdir, relative_path)
        url = self._aca_url(self._provider._build_aca_list_path(self.sandbox_id, rel))
        data = self._provider._aca_json("GET", url)
        return _parse_aca_file_list(data, rel, self._provider._aca_is_v2025, self._readonly)

    def read_file_bytes(self, relative_path: str, max_bytes: int = 10 * 1024 * 1024) -> bytes:
        if self.backend != "aca_sandbox":
            return super().read_file_bytes(relative_path, max_bytes)
        _, rel = resolve_jailed_posix_path(self.workdir, relative_path)
        if rel == ".":
            raise SandboxError("PATH_JAIL_VIOLATION", "Cannot read workspace root as file.")
        url = self._aca_url(self._provider._build_aca_download_path(self.sandbox_id, rel))
        try:
            data = self._provider._aca_request_bytes("GET", url, max_bytes=max_bytes)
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
        upload_name = _split_aca_path(rel)[1] if self._provider._aca_is_v2025 else rel
        boundary = f"----AorgBoundary{uuid.uuid4().hex}"
        body = (
            f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="file"; filename="{upload_name}"\r\n'
            f"Content-Type: application/octet-stream\r\n\r\n"
        ).encode("utf-8") + data + f"\r\n--{boundary}--\r\n".encode("utf-8")
        url = self._aca_url(self._provider._build_aca_upload_path(self.sandbox_id, rel))
        self._provider._aca_request_bytes("POST", url, body=body, content_type=f"multipart/form-data; boundary={boundary}")

    def delete_file(self, relative_path: str) -> bool:
        if self.backend != "aca_sandbox":
            return super().delete_file(relative_path)
        _check_not_readonly(self.workdir, relative_path, self._readonly, check_descendants=True)
        _, rel = resolve_jailed_posix_path(self.workdir, relative_path)
        if rel == ".":
            raise SandboxError("PATH_JAIL_VIOLATION", "Cannot delete workspace root.")
        url = self._aca_url(self._provider._build_aca_delete_path(self.sandbox_id, rel))
        try:
            self._provider._aca_request_bytes("DELETE", url, timeout=60)
            return True
        except HTTPError:
            return False

    def export_workspace_tar_gz(self) -> bytes:
        if self.backend != "aca_sandbox":
            return super().export_workspace_tar_gz()
        entries = self._provider._list_aca_regular_files_recursive(self.sandbox_id, self._readonly)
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
        effective_profile = {**self._profile, "workdir": self.workdir}
        merged_env = _build_merged_remote_env(effective_profile, self._provider._cfg, self._hooks, extra_env)
        if self.backend == "aca_sandbox":
            if not self._provider._aca_is_code_pool:
                parts: list[str] = []
                if working_directory:
                    exec_dir = resolve_jailed_posix_path(self.workdir, working_directory)[0]
                    parts.append(f"cd {shlex.quote(exec_dir)} || exit $?; ")
                elif self.workdir != _ACA_DEFAULT_WORKDIR:
                    parts.append(f"cd {shlex.quote(self.workdir)} || exit $?; ")
                for ek, ev in merged_env.items():
                    if ek and ek.isidentifier():
                        parts.append(f"export {ek}={shlex.quote(str(ev))}; ")
                parts.append(command)
                url = self._aca_url(f"/executions?identifier={quote(self.sandbox_id, safe='')}")
                r = self._provider._aca_json("POST", url, {"shellCommand": "".join(parts)})
            else:
                prelude_lines: list[str] = []
                if merged_env:
                    prelude_lines.append(f"import os as _aorg_os; _aorg_os.environ.update({json.dumps(merged_env)})")
                if working_directory:
                    exec_dir = resolve_jailed_posix_path(self.workdir, working_directory)[0]
                    prelude_lines.append(f"import os as _aorg_os; _aorg_os.chdir({json.dumps(exec_dir)})")
                full_code = ("\n".join(prelude_lines) + "\n" + command) if prelude_lines else command
                if self._provider._aca_is_v2025:
                    url = self._aca_url(f"/executions?identifier={quote(self.sandbox_id, safe='')}")
                    r = self._provider._aca_json("POST", url, {"codeInputType": "inline", "executionType": "synchronous", "code": full_code})
                else:
                    url = self._aca_url(f"/code/execute?identifier={quote(self.sandbox_id, safe='')}")
                    r = self._provider._aca_json("POST", url, {"properties": {"codeInputType": "inline", "executionType": "synchronous", "code": full_code}})
            return _parse_aca_exec_response(r, int((time.monotonic() - t0) * 1000))
        return self._exec_remote(
            command,
            working_directory=working_directory,
            timeout_sec=timeout_sec,
            extra_env=extra_env,
            allow_recovery=(self._suppress_recovery_depth == 0),
        )

    def _exec_remote(
        self,
        command: str,
        *,
        working_directory: str | None,
        timeout_sec: int,
        extra_env: dict[str, str] | None,
        allow_recovery: bool,
    ) -> SandboxExecResult:
        t0 = time.monotonic()
        clamped = max(1, min(int(timeout_sec), 600))
        effective_profile = {**self._profile, "workdir": self.workdir}
        merged_env = _build_merged_remote_env(effective_profile, self._provider._cfg, self._hooks, extra_env)
        hdrs = self._provider._headers()
        exec_dir = resolve_jailed_posix_path(self.workdir, working_directory)[0] if working_directory else self.workdir
        current_id = self.sandbox_id
        url = f"{self._provider._endpoint.rstrip('/')}/sandboxes/{quote(current_id, safe='')}/exec"
        try:
            r = _http_json(
                "POST",
                url,
                {"command": command, "workdir": exec_dir, "timeoutSec": clamped, "env": merged_env},
                hdrs,
                timeout=clamped + 2,
            )
            self._last_exec_ts = time.time()
        except HTTPError as err:
            if err.code in (404, 502):
                if allow_recovery:
                    self._provider._recover_stale_remote_sandbox(self, self._profile, current_id)
                    return self._exec_remote(
                        command,
                        working_directory=working_directory,
                        timeout_sec=timeout_sec,
                        extra_env=extra_env,
                        allow_recovery=False,
                    )
                raise _StaleRemoteSandboxError(err.code, current_id) from err
            self._last_exec_ts = time.time()
            elapsed_ms = int((time.monotonic() - t0) * 1000)
            body_text = ""
            try:
                body_text = err.read().decode("utf-8", errors="replace")
            except Exception:
                pass
            detail = extract_provider_error_message(body_text)
            if err.code in (408, 504) or _is_remote_timeout_message(detail):
                return SandboxExecResult(-1, "", detail or f"Command timed out after {clamped}s.", elapsed_ms, timed_out=True)
            suffix = f": {detail}" if detail else ""
            raise SandboxError("PROVIDER_ERROR", f"{self.backend} exec failed for sandbox '{current_id}' (HTTP {err.code}){suffix}.") from err
        except (TimeoutError, socket.timeout, URLError) as exc:
            self._last_exec_ts = time.time()
            elapsed_ms = int((time.monotonic() - t0) * 1000)
            if isinstance(exc, (TimeoutError, socket.timeout)) or (isinstance(exc, URLError) and isinstance(exc.reason, (TimeoutError, socket.timeout))):
                return SandboxExecResult(-1, "", f"Command timed out after {clamped}s.", elapsed_ms, timed_out=True)
            raise
        exit_code = int(r.get("exitCode", 0))
        stdout = str(r.get("stdout", ""))
        stderr = str(r.get("stderr", ""))
        timed_out = bool(r.get("timedOut") or r.get("timed_out"))
        if not timed_out and exit_code == 124 and (_is_remote_timeout_message(stderr) or _is_remote_timeout_message(stdout)):
            timed_out = True
        if timed_out and exit_code == 0:
            exit_code = -1
        return SandboxExecResult(exit_code, stdout, stderr, int((time.monotonic() - t0) * 1000), timed_out=timed_out)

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
        resolve_turn_lock_agent: Callable[[str], str] | None = None,
        is_turn_active: Callable[[str, str], bool] | None = None,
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
        self._resolve_turn_lock_agent = resolve_turn_lock_agent
        self._is_turn_active = is_turn_active
        explicit_ns = str(sandboxes_cfg.get("namespace") or "").strip()
        env_ns = os.environ.get("AORG_K8S_NAMESPACE", "").strip()
        self._configured_namespace: str | None = explicit_ns or env_ns or None
        self._template = str(sandboxes_cfg.get("template") or "").strip() or "aorg-agent-sandbox"
        self._k8s_api_version = str(sandboxes_cfg.get("api_version") or "extensions.agents.x-k8s.io/v1beta1")
        self._k8s_container: str | None = str(sandboxes_cfg.get("container") or "").strip() or None
        raw_wait = sandboxes_cfg.get("wait_timeout_sec")
        try:
            self._k8s_wait_timeout = max(1, min(int(raw_wait), 600)) if raw_wait is not None else 60
        except (TypeError, ValueError):
            self._k8s_wait_timeout = 60
        self._k8s_lock = threading.Lock()
        self._k8s_client: _KubernetesSdkClient | None = None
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
        self._aca_pool_type = str(
            sandboxes_cfg.get("pool_type")
            or sandboxes_cfg.get("container_type")
            or "shell"
        ).strip().lower()
        self._aca_is_code_pool = self._aca_pool_type in ("python", "pythonlts", "code", "codeinterpreter", "code_interpreter")
        explicit_api_ver = str(sandboxes_cfg.get("api_version") or "").strip()
        self._api_version = explicit_api_ver or (_ACA_DEFAULT_CODE_API_VERSION if self._aca_is_code_pool else _ACA_DEFAULT_SHELL_API_VERSION)
        self._aca_is_v2025 = _is_aca_v2025_or_newer(self._api_version)
        self._aca_auth_scope = str(sandboxes_cfg.get("auth_scope") or _ACA_DEFAULT_SCOPE).strip()
        self._aca_mi_client_id = str(sandboxes_cfg.get("managed_identity_client_id") or os.environ.get("AZURE_CLIENT_ID") or "").strip() or None
        self._aca_default_workdir = str(sandboxes_cfg.get("workdir") or _ACA_DEFAULT_WORKDIR).strip() or _ACA_DEFAULT_WORKDIR
        self._aca_token_acquirer: Callable[[str, str | None], tuple[str, float]] | None = sandboxes_cfg.get("_token_acquirer")
        self._aca_token_lock = threading.Lock()
        self._aca_cached_token: str | None = None
        self._aca_cached_expiry: float = 0.0
        self._aca_azure_cred: Any = None
        self.backend_description = f"{backend_name} ({self._endpoint or self._resolve_k8s_namespace()})"
        self._active: dict[tuple[str, str], Any] = {}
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

    def _record_audit(self, kind: str, agent_name: str, thread_key: str, summary: str, attrs: dict[str, str] | None = None) -> None:
        ev = SandboxAuditEvent(utc_now_iso(), kind, agent_name, thread_key, summary, attrs or {})
        self._audit.append(ev)
        if self._on_audit_event is not None:
            self._on_audit_event(ev)

    def _get_or_create_k8s_client(self) -> _KubernetesSdkClient:
        if self._k8s_client is not None:
            return self._k8s_client
        with self._k8s_lock:
            if self._k8s_client is None:
                self._k8s_client = _KubernetesSdkClient(self._cfg)
            return self._k8s_client

    def _resolve_k8s_namespace(self, k8s: _KubernetesSdkClient | None = None) -> str:
        if self._configured_namespace:
            return self._configured_namespace
        if k8s is not None and k8s.default_namespace:
            return k8s.default_namespace
        sa_ns = os.path.join(_DEFAULT_K8S_SA_DIR, "namespace")
        if os.path.isfile(sa_ns):
            try:
                ns = Path(sa_ns).read_text(encoding="utf-8").strip()
                if ns:
                    return ns
            except OSError:
                pass
        return "default"

    def _headers(self) -> dict[str, str]:
        hdrs: dict[str, str] = {}
        if self._api_key:
            hdrs["Authorization"] = f"Bearer {self._api_key}"
            hdrs["x-ms-apikey"] = self._api_key
        return hdrs

    def _compute_desired_network_policy(self, profile_cfg: dict[str, Any]) -> tuple[str | None, list[str]]:
        if self.backend_name not in ("daytona", "e2b"):
            return None, []
        egress = str(profile_cfg.get("egress", "deny_all")).strip().lower()
        if egress == "allow_all":
            return None, []
        if egress == "deny_all":
            return compute_network_policy_hash(self.backend_name, egress, [], ["0.0.0.0/0"]), []
        if egress == "proxy_only":
            hosts = get_configured_cloud_firewall_hosts(self._cfg, profile_cfg)
            if hosts:
                resolver = getattr(self, "_proxy_host_resolver", None)
                max_cidrs = DAYTONA_MAX_NETWORK_ALLOW_LIST_ENTRIES if self.backend_name == "daytona" else None
                cidrs = resolve_proxy_ipv4_cidrs_for_hosts(hosts, self.backend_name, max_entries=max_cidrs, resolver=resolver)
                return compute_network_policy_hash(self.backend_name, egress, cidrs, ["0.0.0.0/0"]), cidrs
            return compute_network_policy_hash(self.backend_name, egress, [], ["0.0.0.0/0"]), []
        return None, []

    def _build_remote_create_payload(
        self,
        sandbox_id: str,
        profile_cfg: dict[str, Any],
        merged_env: dict[str, str],
        firewall_cidrs: list[str],
    ) -> tuple[dict[str, Any], bool]:
        egress = str(profile_cfg.get("egress", "deny_all")).strip().lower()
        bound_daytona_lease_token = False
        payload: dict[str, Any] = {
            "id": sandbox_id,
            "image": profile_cfg.get("image") or "python:3.12-slim",
            "egress": profile_cfg.get("egress", "deny_all"),
            "allowedHosts": profile_cfg.get("allowed_hosts") or [],
            "env": merged_env,
        }
        if self.backend_name == "e2b":
            if egress == "deny_all":
                payload["network"] = {"denyOut": ["0.0.0.0/0"]}
            elif egress == "proxy_only" and firewall_cidrs:
                payload["network"] = {"allowOut": firewall_cidrs, "denyOut": ["0.0.0.0/0"]}
        elif self.backend_name == "daytona":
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

    def _build_create_failure_error(self, status_code: int, response_body: str, egress: str) -> SandboxError:
        detail = extract_provider_error_message(response_body)
        suffix = f": {detail}" if detail else ""
        low = detail.lower()
        if (
            self.backend_name == "daytona"
            and egress.strip().lower() != "allow_all"
            and (status_code in (400, 403) or "network access is restricted" in low or "cannot be overridden" in low)
        ):
            return SandboxError(
                "PROVIDER_ERROR",
                f"Daytona rejected sandbox creation with egress='{egress}' (HTTP {status_code}){suffix}. "
                "Your Daytona organization tier may restrict sandbox-level network allow-lists or overrides (Daytona Tier 3/4 is required for custom networkAllowList/domainAllowList). "
                "Use a Daytona tier that permits sandbox network overrides, or configure egress='allow_all'.",
            )
        return SandboxError(
            "PROVIDER_ERROR",
            f"Failed to create {self.backend_name} sandbox (HTTP {status_code}){suffix}",
        )

    def _resolve_aca_workdir(self, profile_cfg: dict[str, Any]) -> str:
        raw = str(profile_cfg.get("workdir") or "").strip()
        if not raw or raw == "/workspace":
            return self._aca_default_workdir
        return raw

    def _normalize_aca_profile(self, profile_cfg: dict[str, Any]) -> dict[str, Any]:
        raw = str(profile_cfg.get("workdir") or "").strip()
        effective_workdir = self._resolve_aca_workdir(profile_cfg)
        normalized = {**profile_cfg, "workdir": effective_workdir}
        if (not raw or raw == "/workspace") and profile_cfg.get("seed_files"):
            remapped = []
            for sf in profile_cfg.get("seed_files") or []:
                if not isinstance(sf, dict):
                    remapped.append(sf)
                    continue
                dest = str(sf.get("dest") or "/workspace").replace("\\", "/").strip()
                if dest == "/workspace":
                    remapped.append({**sf, "dest": effective_workdir})
                elif dest.startswith("/workspace/"):
                    remapped.append({**sf, "dest": f"{effective_workdir}/{dest[len('/workspace/'):]}"})
                else:
                    remapped.append(sf)
            normalized["seed_files"] = remapped
        return normalized

    def _build_aca_list_path(self, sandbox_id: str, rel: str) -> str:
        id_esc = quote(sandbox_id, safe="")
        if self._aca_is_v2025 and rel != ".":
            return f"/files?identifier={id_esc}&path={quote(rel, safe='')}"
        return f"/files?identifier={id_esc}"

    def _build_aca_upload_path(self, sandbox_id: str, rel: str) -> str:
        id_esc = quote(sandbox_id, safe="")
        if not self._aca_is_v2025:
            return f"/files/upload?identifier={id_esc}"
        parent, _ = _split_aca_path(rel)
        return f"/files?identifier={id_esc}&path={quote(parent, safe='')}" if parent else f"/files?identifier={id_esc}"

    def _build_aca_download_path(self, sandbox_id: str, rel: str) -> str:
        id_esc = quote(sandbox_id, safe="")
        if not self._aca_is_v2025:
            return f"/files/content/{_escape_path_segments(rel)}?identifier={id_esc}"
        parent, name = _split_aca_path(rel)
        if parent:
            return f"/files/{quote(name, safe='')}/content?identifier={id_esc}&path={quote(parent, safe='')}"
        return f"/files/{quote(name, safe='')}/content?identifier={id_esc}"

    def _build_aca_delete_path(self, sandbox_id: str, rel: str) -> str:
        id_esc = quote(sandbox_id, safe="")
        if not self._aca_is_v2025:
            return f"/files/{_escape_path_segments(rel)}?identifier={id_esc}"
        parent, name = _split_aca_path(rel)
        if parent:
            return f"/files/{quote(name, safe='')}/?identifier={id_esc}&path={quote(parent, safe='')}".replace("/?", "?")
        return f"/files/{quote(name, safe='')}?identifier={id_esc}"

    def _acquire_aca_entra_token(self) -> tuple[str, float]:
        if self._aca_token_acquirer is not None:
            return self._aca_token_acquirer(self._aca_auth_scope, self._aca_mi_client_id)

        errors: list[str] = []
        resource = _aca_scope_to_resource(self._aca_auth_scope)

        # 1. Optional azure.identity.DefaultAzureCredential
        try:
            from azure.identity import DefaultAzureCredential  # type: ignore[import-not-found]
            if self._aca_azure_cred is None:
                kwargs = {"managed_identity_client_id": self._aca_mi_client_id} if self._aca_mi_client_id else {}
                self._aca_azure_cred = DefaultAzureCredential(**kwargs)
            tok = self._aca_azure_cred.get_token(self._aca_auth_scope)
            return str(tok.token), float(tok.expires_on)
        except ImportError:
            pass
        except Exception as exc:
            errors.append(f"DefaultAzureCredential: {exc}")

        # 2. ACA / App Service Managed Identity (IDENTITY_ENDPOINT + IDENTITY_HEADER)
        id_ep = os.environ.get("IDENTITY_ENDPOINT", "").strip()
        id_hdr = os.environ.get("IDENTITY_HEADER", "").strip()
        if id_ep and id_hdr:
            try:
                sep = "&" if "?" in id_ep else "?"
                url = f"{id_ep}{sep}api-version=2019-08-01&resource={quote(resource, safe='')}"
                if self._aca_mi_client_id:
                    url += f"&client_id={quote(self._aca_mi_client_id, safe='')}"
                req = Request(url, headers={"X-IDENTITY-HEADER": id_hdr}, method="GET")
                with urlopen(req, timeout=15) as resp:
                    return _parse_oauth_token_response(json.loads(resp.read().decode("utf-8")))
            except Exception as exc:
                errors.append(f"IDENTITY_ENDPOINT: {exc}")

        # 3. Service Principal (AZURE_TENANT_ID + AZURE_CLIENT_ID + AZURE_CLIENT_SECRET)
        tenant_id = os.environ.get("AZURE_TENANT_ID", "").strip()
        client_id = os.environ.get("AZURE_CLIENT_ID", "").strip()
        client_secret = os.environ.get("AZURE_CLIENT_SECRET", "").strip()
        authority = os.environ.get("AZURE_AUTHORITY_HOST", "https://login.microsoftonline.com").strip().rstrip("/")
        if tenant_id and client_id and client_secret:
            try:
                form = urlencode({
                    "grant_type": "client_credentials",
                    "client_id": client_id,
                    "client_secret": client_secret,
                    "scope": self._aca_auth_scope,
                }).encode("utf-8")
                req = Request(
                    f"{authority}/{quote(tenant_id, safe='')}/oauth2/v2.0/token",
                    data=form,
                    headers={"Content-Type": "application/x-www-form-urlencoded"},
                    method="POST",
                )
                with urlopen(req, timeout=15) as resp:
                    return _parse_oauth_token_response(json.loads(resp.read().decode("utf-8")))
            except Exception as exc:
                errors.append(f"ServicePrincipal: {exc}")

        # 4. Azure Workload Identity (AZURE_FEDERATED_TOKEN_FILE + AZURE_TENANT_ID + AZURE_CLIENT_ID)
        fed_file = os.environ.get("AZURE_FEDERATED_TOKEN_FILE", "").strip()
        if fed_file and tenant_id and client_id and os.path.isfile(fed_file):
            try:
                assertion = Path(fed_file).read_text(encoding="utf-8").strip()
                form = urlencode({
                    "grant_type": "client_credentials",
                    "client_id": client_id,
                    "client_assertion_type": "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                    "client_assertion": assertion,
                    "scope": self._aca_auth_scope,
                }).encode("utf-8")
                req = Request(
                    f"{authority}/{quote(tenant_id, safe='')}/oauth2/v2.0/token",
                    data=form,
                    headers={"Content-Type": "application/x-www-form-urlencoded"},
                    method="POST",
                )
                with urlopen(req, timeout=15) as resp:
                    return _parse_oauth_token_response(json.loads(resp.read().decode("utf-8")))
            except Exception as exc:
                errors.append(f"WorkloadIdentity: {exc}")

        # 5. Azure VM IMDS
        try:
            imds_url = f"http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource={quote(resource, safe='')}"
            if self._aca_mi_client_id:
                imds_url += f"&client_id={quote(self._aca_mi_client_id, safe='')}"
            req = Request(imds_url, headers={"Metadata": "true"}, method="GET")
            with urlopen(req, timeout=2) as resp:
                return _parse_oauth_token_response(json.loads(resp.read().decode("utf-8")))
        except Exception as exc:
            errors.append(f"IMDS: {exc}")

        # 5. Azure CLI local-dev fallback
        try:
            proc = subprocess.run(
                ["az", "account", "get-access-token", "--resource", resource, "--output", "json"],
                capture_output=True,
                text=True,
                timeout=15,
                check=False,
            )
            if proc.returncode == 0 and proc.stdout.strip():
                return _parse_oauth_token_response(json.loads(proc.stdout))
            errors.append(f"az CLI (exit {proc.returncode}): {proc.stderr.strip()}")
        except Exception as exc:
            errors.append(f"az CLI: {exc}")

        raise SandboxError(
            "PROVIDER_ERROR",
            f"Failed to acquire Entra ID token for ACA Dynamic Sessions scope '{self._aca_auth_scope}'. "
            "Configure Managed Identity, Service Principal env vars, Azure CLI ('az login'), install 'azure-identity', "
            f"or set [sandboxes].api_key / AZURE_ACA_SANDBOX_KEY. Attempts: {'; '.join(errors)}",
        )

    def _get_aca_auth_headers(self, force_refresh: bool = False) -> dict[str, str]:
        if self._api_key:
            return {"Authorization": f"Bearer {self._api_key}", "x-ms-apikey": self._api_key}
        now = time.time()
        if not force_refresh and self._aca_cached_token and now < self._aca_cached_expiry - _ACA_TOKEN_REFRESH_BUFFER_SEC:
            return {"Authorization": f"Bearer {self._aca_cached_token}"}
        with self._aca_token_lock:
            now = time.time()
            if not force_refresh and self._aca_cached_token and now < self._aca_cached_expiry - _ACA_TOKEN_REFRESH_BUFFER_SEC:
                return {"Authorization": f"Bearer {self._aca_cached_token}"}
            if force_refresh:
                self._aca_cached_token = None
                self._aca_cached_expiry = 0.0
            token, expires_on = self._acquire_aca_entra_token()
            if not token:
                raise SandboxError("PROVIDER_ERROR", f"Entra ID token acquirer returned an empty access token for scope '{self._aca_auth_scope}'.")
            self._aca_cached_token = token
            self._aca_cached_expiry = expires_on
            return {"Authorization": f"Bearer {token}"}

    def _aca_request_bytes(
        self,
        method: str,
        url: str,
        *,
        body: bytes | None = None,
        content_type: str | None = None,
        timeout: int = 120,
        max_bytes: int | None = None,
    ) -> bytes:
        for attempt in range(2):
            hdrs = self._get_aca_auth_headers(force_refresh=(attempt == 1))
            if content_type:
                hdrs["Content-Type"] = content_type
            req = Request(url, data=body, headers=hdrs, method=method)
            try:
                with urlopen(req, timeout=timeout) as resp:
                    return resp.read(max_bytes + 1) if max_bytes is not None else resp.read()
            except HTTPError as err:
                if err.code == 401 and attempt == 0 and not self._api_key:
                    continue
                raise
        raise SandboxError("PROVIDER_ERROR", f"ACA request failed for {method} {url}")

    def _aca_json(self, method: str, url: str, body: dict[str, Any] | None = None, timeout: int = 120) -> dict[str, Any]:
        raw_body = json.dumps(body).encode("utf-8") if body is not None else None
        raw = self._aca_request_bytes(
            method,
            url,
            body=raw_body,
            content_type="application/json" if raw_body is not None else None,
            timeout=timeout,
        ).decode("utf-8")
        return json.loads(raw) if raw.strip() else {}

    def _list_aca_regular_files_recursive(self, sandbox_id: str, readonly_set: set[str]) -> list[SandboxFileEntry]:
        files: list[SandboxFileEntry] = []
        queue: deque[str] = deque(["."])
        visited: set[str] = {"."}
        while queue:
            cur_dir = queue.popleft()
            list_path = self._build_aca_list_path(sandbox_id, cur_dir)
            sep = "&" if "?" in list_path else "?"
            list_url = f"{self._endpoint.rstrip('/')}{list_path}{sep}api-version={quote(self._api_version, safe='')}"
            data = self._aca_json("GET", list_url)
            for entry in _parse_aca_file_list(data, cur_dir, self._aca_is_v2025, readonly_set):
                if not entry.path:
                    continue
                if entry.is_directory:
                    if self._aca_is_v2025 and entry.path not in visited:
                        visited.add(entry.path)
                        queue.append(entry.path)
                else:
                    files.append(entry)
        return files

    def _purge_aca_session_files(self, sandbox_id: str) -> None:
        for entry in self._list_aca_regular_files_recursive(sandbox_id, set()):
            del_path = self._build_aca_delete_path(sandbox_id, entry.path)
            del_sep = "&" if "?" in del_path else "?"
            del_url = f"{self._endpoint.rstrip('/')}{del_path}{del_sep}api-version={quote(self._api_version, safe='')}"
            try:
                self._aca_request_bytes("DELETE", del_url, timeout=60)
            except HTTPError as err:
                if err.code != 404:
                    raise SandboxError("PROVIDER_ERROR", f"Failed to purge ACA session file '{entry.path}' (HTTP {err.code}).") from err

    def _resolve_lock_agent(self, agent_name: str, thread_key: str, lease: SandboxLeaseRef | None = None) -> str:
        persisted_lock = str(lease.metadata.get("turnLockAgent") or "").strip() if lease is not None else ""
        if persisted_lock:
            return persisted_lock
        if self._resolve_turn_lock_agent is not None:
            resolved = str(self._resolve_turn_lock_agent(agent_name) or "").strip()
            if resolved:
                return resolved
        if lease is None:
            existing = self._lease_store.load(agent_name, thread_key)
            if existing is not None:
                existing_lock = str(existing.metadata.get("turnLockAgent") or "").strip()
                if existing_lock:
                    return existing_lock
        return agent_name

    def acquire(self, agent_name: str, thread_key: str, profile_name: str, profile_cfg: dict[str, Any]) -> tuple[Any, SandboxLeaseRef, bool, bool]:
        skip_dist_lock = self._is_turn_active is not None and self._is_turn_active(agent_name, thread_key)
        lock_ctx = None
        if not skip_dist_lock and hasattr(self._lease_store, "lock_sandbox"):
            lock_agent = self._resolve_lock_agent(agent_name, thread_key)
            lock_ctx = self._lease_store.lock_sandbox(lock_agent, thread_key)
        if lock_ctx is not None:
            lock_ctx.__enter__()
        try:
            with self._get_sandbox_lock(agent_name, thread_key):
                return self._acquire_locked(agent_name, thread_key, profile_name, profile_cfg)
        finally:
            if lock_ctx is not None:
                lock_ctx.__exit__(None, None, None)

    def _acquire_locked(
        self,
        agent_name: str,
        thread_key: str,
        profile_name: str,
        profile_cfg: dict[str, Any],
        *,
        force_recreate: bool = False,
    ) -> tuple[Any, SandboxLeaseRef, bool, bool]:
        if self.backend_name == "aca_sandbox":
            profile_cfg = self._normalize_aca_profile(profile_cfg)
        _validate_cloud_egress(self.backend_name, self._cfg, profile_cfg)
        existing = self._lease_store.load(agent_name, thread_key)
        profile_hash = compute_profile_hash(profile_cfg, self._base_dir)
        runtime_policy_hash = compute_runtime_policy_hash(profile_cfg)
        requested_egress = str(profile_cfg.get("egress", "deny_all")).strip().lower()
        network_policy_hash, firewall_cidrs = self._compute_desired_network_policy(profile_cfg)
        if (
            self.backend_name in ("daytona", "e2b")
            and existing is not None
            and requested_egress in ("deny_all", "proxy_only")
            and (
                existing.profile_hash != profile_hash
                or existing.metadata.get("networkPolicyHash") != network_policy_hash
            )
        ):
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Existing {self.backend_name} sandbox '{existing.sandbox_id}' does not match the requested profile/network policy under egress='{requested_egress}'. "
                "Destroy the existing sandbox lease before re-acquiring with the updated egress policy.",
            )

        is_daytona_token_bound = (
            self.backend_name == "daytona"
            and existing is not None
            and str(existing.metadata.get("daytonaProxyTokenBound") or "").lower() == "true"
        )
        if is_daytona_token_bound:
            assert existing is not None
            active_sbx = self._active.get((agent_name, thread_key))
            if (
                active_sbx is not None
                and active_sbx._hooks is not None
                and active_sbx.sandbox_id == existing.sandbox_id
                and active_sbx.current_lease.profile_hash == profile_hash
                and active_sbx.current_lease.metadata.get("networkPolicyHash") == network_policy_hash
                and active_sbx.current_lease.metadata.get("runtimePolicyHash") == runtime_policy_hash
            ):
                needs_id = has_cloud_identity(profile_cfg)
                id_fresh = not needs_id
                if needs_id:
                    cid = profile_cfg.get("cloud_identity") or {}
                    ttl_sec = max(60, int(cid.get("token_ttl_sec") or 600))
                    max_reuse_sec = max(10, ttl_sec - 60)
                    id_fresh = (time.monotonic() - active_sbx._hooks_attached_monotonic) < max_reuse_sec
                if id_fresh:
                    active_sbx.current_lease.last_active_utc = utc_now_iso()
                    self._lease_store.save(active_sbx.current_lease)
                    return active_sbx, active_sbx.current_lease, False, False
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Existing Daytona sandbox '{existing.sandbox_id}' was created with an immutable outboundProxyUrl lease token whose runtime policy, live hook state, or identity TTL can no longer be reused safely. "
                "Destroy and recreate the sandbox lease so Daytona receives a fresh outboundProxyUrl.",
            )

        now = utc_now_iso()
        is_remote_api = self.backend_name in ("daytona", "e2b")
        existing_is_live = existing is not None and (
            (not force_recreate and self._is_live_claim_state(existing.state))
            if is_remote_api
            else True
        )
        created = (not existing_is_live) if is_remote_api else (existing is None)
        sandbox_id = (
            existing.sandbox_id
            if (existing is not None and (not is_remote_api or existing_is_live))
            else compute_sandbox_id(self.backend_name, agent_name, thread_key, self._org_scope)
        )
        claim_created = created
        k8s_claim_created_by_call = False
        k8s_claim_name: str | None = None
        k8s_claim_namespace: str | None = None
        lease_saved = False
        migrations = (existing.migration_count + 1) if (existing and existing.host_node != self._host_node) else (existing.migration_count if existing else 0)
        resolved_sandbox = existing.metadata.get("sandboxName") if existing else sandbox_id.lower()
        resolved_pod = existing.metadata.get("podName") if existing else resolved_sandbox

        hooks: SandboxRuntimeHooks | None = None
        hooks_minted = False
        existing_active = self._active.get((agent_name, thread_key))
        if (
            self.backend_name == "k8s_agent_sandbox"
            and not created
            and not claim_created
            and existing_active is not None
            and existing_active._hooks is not None
            and existing_active.current_lease.profile_hash == profile_hash
            and existing_active.sandbox_id == sandbox_id
        ):
            hooks = existing_active._hooks
        elif self._attach_hooks:
            hooks = self._attach_hooks(profile_cfg, agent_name, thread_key)
            hooks_minted = hooks is not None
        try:
            merged_env = _build_merged_remote_env(profile_cfg, self._cfg, hooks, None)
            resolved_namespace = self._resolve_k8s_namespace()
            bound_daytona_lease_token = False
            if self.backend_name == "k8s_agent_sandbox":
                claim = sandbox_id.lower()
                tpl = str(profile_cfg.get("k8s_template") or "").strip() or self._template
                warm_pool = (
                    str(profile_cfg.get("k8s_warm_pool") or "").strip()
                    or str(self._cfg.get("warm_pool") or "").strip()
                    or tpl
                )
                if self._api_endpoint:
                    hdrs = {"Authorization": f"Bearer {self._api_token}"} if self._api_token else {}
                    resp_status, resp = _http_json_with_status("POST", f"{self._api_endpoint.rstrip('/')}/sandboxes/claims", {
                        "claimName": claim, "namespace": resolved_namespace, "template": tpl, "warmPool": warm_pool,
                        "agentName": agent_name, "threadKey": thread_key,
                        "egress": profile_cfg.get("egress", "deny_all"),
                        "allowedHosts": profile_cfg.get("allowed_hosts") or [],
                    }, hdrs)
                    if existing is not None and str(existing.state or "").lower() in ("archived", "terminated"):
                        claim_created = True
                    router_explicit_created: bool | None = None
                    if isinstance(resp.get("created"), bool):
                        router_explicit_created = bool(resp["created"])
                    elif isinstance(resp.get("adopted"), bool):
                        router_explicit_created = not bool(resp["adopted"])
                    k8s_claim_created_by_call = router_explicit_created if router_explicit_created is not None else (resp_status == 201)
                    if k8s_claim_created_by_call:
                        claim_created = True
                        k8s_claim_name = claim
                        k8s_claim_namespace = resolved_namespace
                    resolved_sandbox = str(resp.get("sandboxName") or claim)
                    resolved_pod = str(resp.get("podName") or resolved_sandbox)
                else:
                    k8s = self._get_or_create_k8s_client()
                    resolved_namespace = self._resolve_k8s_namespace(k8s)
                    claim_spec: dict[str, Any] = (
                        {"sandboxTemplateRef": {"name": tpl}}
                        if self._k8s_api_version.lower().endswith("/v1alpha1")
                        else {"warmPoolRef": {"name": warm_pool}}
                    )
                    manifest = {
                        "apiVersion": self._k8s_api_version,
                        "kind": "SandboxClaim",
                        "metadata": {
                            "name": claim,
                            "namespace": resolved_namespace,
                            "labels": {
                                "autoorg.dev/agent": safe_token(agent_name),
                                "autoorg.dev/profile": safe_token(profile_name),
                            },
                        },
                        "spec": claim_spec,
                    }
                    claim_created = k8s.apply_sandbox_claim(resolved_namespace, self._k8s_api_version, claim, manifest)
                    if claim_created:
                        created = True
                        k8s_claim_created_by_call = True
                        k8s_claim_name = claim
                        k8s_claim_namespace = resolved_namespace
                    ready_claim = k8s.wait_for_sandbox_claim_ready(resolved_namespace, self._k8s_api_version, claim, timeout_sec=self._k8s_wait_timeout)
                    resolved_sandbox, resolved_pod = k8s.resolve_claim_to_pod(resolved_namespace, self._k8s_api_version, claim, ready_claim=ready_claim)
            elif is_remote_api and created:
                create_payload, bound_daytona_lease_token = self._build_remote_create_payload(sandbox_id, profile_cfg, merged_env, firewall_cidrs)
                if existing is not None and existing.snapshot_id:
                    create_payload["snapshotId"] = existing.snapshot_id
                try:
                    resp = _http_json("POST", f"{self._endpoint.rstrip('/')}/sandboxes", create_payload, self._headers())
                except HTTPError as err:
                    body_text = ""
                    try:
                        body_text = err.read().decode("utf-8", errors="replace")
                    except Exception:
                        pass
                    raise self._build_create_failure_error(err.code, body_text, str(profile_cfg.get("egress", "deny_all"))) from err
                if isinstance(resp.get("id"), str) and resp["id"]:
                    sandbox_id = resp["id"]
            elif self.backend_name == "aca_sandbox" and not self._endpoint:
                raise SandboxError("PROVIDER_ERROR", "[sandboxes] backend='aca_sandbox' requires 'pool_management_endpoint'.")

            readonly_set: set[str] = set()
            if existing and not created and existing.metadata.get("readonlyPaths"):
                try:
                    readonly_set.update(json.loads(existing.metadata["readonlyPaths"]))
                except Exception:
                    pass
            meta: dict[str, str] = dict(existing.metadata) if (existing and not created and existing.metadata) else {}
            if self.backend_name == "k8s_agent_sandbox":
                meta.update({
                    "claimName": sandbox_id.lower(),
                    "sandboxName": str(resolved_sandbox),
                    "podName": str(resolved_pod),
                    "namespace": resolved_namespace,
                    "workdir": str(profile_cfg.get("workdir") or "/workspace"),
                })
            if self._resolve_turn_lock_agent is not None:
                resolved_lock_agent = self._resolve_turn_lock_agent(agent_name)
                if resolved_lock_agent and resolved_lock_agent != agent_name:
                    meta["turnLockAgent"] = resolved_lock_agent
            elif existing is not None and existing.metadata.get("turnLockAgent"):
                meta["turnLockAgent"] = existing.metadata["turnLockAgent"]
            if network_policy_hash:
                meta["networkPolicyHash"] = network_policy_hash
            meta["runtimePolicyHash"] = runtime_policy_hash
            if bound_daytona_lease_token:
                meta["daytonaProxyTokenBound"] = "true"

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
                KubernetesAgentSandbox(self, profile_cfg, resolved_namespace, str(resolved_pod), readonly_set, lease, hooks)
                if self.backend_name == "k8s_agent_sandbox"
                else AcaOrRemoteSandbox(self, profile_cfg, readonly_set, lease, hooks)
            )
            ran_internal_setup = False
            hydrated = False
            suppress_ctx = sbx._suppress_recovery() if isinstance(sbx, AcaOrRemoteSandbox) else None
            if suppress_ctx is not None:
                suppress_ctx.__enter__()
            try:
                if hooks is not None and hooks.proxy_ca_pem and self.backend_name in ("k8s_agent_sandbox", "daytona", "e2b"):
                    ca_res = sbx.exec(build_provision_proxy_ca_cmd(hooks.proxy_ca_pem), timeout_sec=30)
                    if ca_res.exit_code != 0:
                        raise SandboxError(
                            "PROVIDER_ERROR",
                            f"Failed to provision proxy CA bundle in {self.backend_name} sandbox: {ca_res.stderr or ca_res.stdout}",
                        )
                    ran_internal_setup = True
                if (
                    (self.backend_name == "k8s_agent_sandbox" or is_remote_api)
                    and (created or claim_created)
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

                if (created or claim_created) and profile_cfg.get("seed_files"):
                    if hydrated:
                        ro_seeds = [sf for sf in (profile_cfg.get("seed_files") or []) if isinstance(sf, dict) and sf.get("readonly")]
                        if ro_seeds:
                            readonly_set.clear()
                            _apply_seed_files_to_remote(sbx, self._base_dir, self._file_store, {**profile_cfg, "seed_files": ro_seeds}, readonly_set)
                    else:
                        readonly_set.clear()
                        _apply_seed_files_to_remote(sbx, self._base_dir, self._file_store, profile_cfg, readonly_set)
            finally:
                if suppress_ctx is not None:
                    suppress_ctx.__exit__(None, None, None)
            if (ran_internal_setup or hydrated or created or claim_created) and hasattr(sbx, "_last_exec_ts"):
                sbx._last_exec_ts = None
            if readonly_set:
                meta["readonlyPaths"] = json.dumps(sorted(readonly_set))
                lease.metadata = meta

            self._lease_store.save(lease)
            lease_saved = True
            prev = self._active.get((agent_name, thread_key))
            if prev is not None and prev._hooks is not hooks:
                prev.revoke_hooks()
            self._active[(agent_name, thread_key)] = sbx
            if self.backend_name == "k8s_agent_sandbox":
                self._record_audit("lifecycle", agent_name, thread_key, f"Acquired K8s Agent Sandbox claim '{sandbox_id.lower()}' -> pod '{resolved_pod}' in ns '{resolved_namespace}' (hydrated={hydrated}).")
            return sbx, lease, created, hydrated
        except _StaleRemoteSandboxError:
            if hooks_minted and hooks is not None:
                try:
                    hooks.revoke()
                except Exception:
                    pass
            if is_remote_api and not created and not force_recreate:
                self._active.pop((agent_name, thread_key), None)
                return self._acquire_locked(agent_name, thread_key, profile_name, profile_cfg, force_recreate=True)
            raise
        except BaseException:
            if hooks_minted and hooks is not None:
                try:
                    hooks.revoke()
                except Exception:
                    pass
            if k8s_claim_created_by_call and not lease_saved and k8s_claim_name:
                self._cleanup_failed_k8s_claim(k8s_claim_namespace or self._resolve_k8s_namespace(), k8s_claim_name, agent_name, thread_key)
            raise

    def _cleanup_failed_k8s_claim(self, ns: str, claim_name: str, agent_name: str, thread_key: str) -> None:
        try:
            if self._api_endpoint:
                hdrs = {"Authorization": f"Bearer {self._api_token}"} if self._api_token else {}
                try:
                    _http_json(
                        "DELETE",
                        f"{self._api_endpoint.rstrip('/')}/sandboxes/claims/{quote(claim_name, safe='')}?purge=false",
                        headers=hdrs,
                        timeout=15,
                    )
                except HTTPError as err:
                    if err.code != 404:
                        raise
            else:
                k8s = self._get_or_create_k8s_client()
                k8s.delete_sandbox_claim(ns, self._k8s_api_version, claim_name)
            self._record_audit(
                "lifecycle",
                agent_name,
                thread_key,
                f"Cleaned up newly created K8s SandboxClaim '{claim_name}' in ns '{ns}' after failed/cancelled acquisition.",
            )
        except Exception as cleanup_exc:
            self._record_audit(
                "lifecycle",
                agent_name,
                thread_key,
                f"Failed to clean up newly created K8s SandboxClaim '{claim_name}' in ns '{ns}' after failed/cancelled acquisition: {cleanup_exc}",
            )

    def _recover_stale_remote_sandbox(self, sandbox: AcaOrRemoteSandbox, profile_cfg: dict[str, Any], failed_sandbox_id: str) -> None:
        lock = self._get_sandbox_lock(sandbox.agent_name, sandbox.thread_key)
        with lock:
            if sandbox.sandbox_id != failed_sandbox_id:
                return
            self._active.pop((sandbox.agent_name, sandbox.thread_key), None)
            sandbox.revoke_hooks()
            fresh_sbx, fresh_lease, _, _ = self._acquire_locked(
                sandbox.agent_name, sandbox.thread_key, sandbox.profile_name, profile_cfg, force_recreate=True
            )
            sandbox.current_lease = fresh_lease
            sandbox.sandbox_id = fresh_lease.sandbox_id
            sandbox._hooks = fresh_sbx._hooks
            sandbox._hooks_attached_monotonic = time.monotonic()
            sandbox._readonly = fresh_sbx._readonly
            self._active[(sandbox.agent_name, sandbox.thread_key)] = sandbox
            self._record_audit(
                "lifecycle",
                sandbox.agent_name,
                sandbox.thread_key,
                f"Recovered stale {self.backend_name} sandbox '{failed_sandbox_id}' -> '{fresh_lease.sandbox_id}'.",
            )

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
                k8s = self._get_or_create_k8s_client()
                ns = existing.metadata.get("namespace") or self._resolve_k8s_namespace(k8s)
                k8s.delete_sandbox_claim(ns, self._k8s_api_version, existing.sandbox_id.lower())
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

    @staticmethod
    def _is_live_claim_state(state: str | None) -> bool:
        return str(state or "").lower() in ("running", "snapshotted")

    def _snapshot_k8s_from_lease(self, lease: SandboxLeaseRef) -> tuple[SandboxLeaseRef | None, bool]:
        if self._file_store is None:
            raise SandboxError("PROVIDER_ERROR", "K8s sandbox snapshot requires a configured [files] FileStore to archive workspace bytes.")

        persisted_workdir = str(lease.metadata.get("workdir") or "").strip()
        if persisted_workdir:
            workdir = persisted_workdir
        else:
            profiles = self._cfg.get("profiles") or {}
            profile_cfg = profiles.get(lease.profile_name) if isinstance(profiles, dict) else None
            if (
                isinstance(profile_cfg, dict)
                and compute_profile_hash(profile_cfg, self._base_dir) == lease.profile_hash
            ):
                workdir = str(profile_cfg.get("workdir") or "/workspace")
            else:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"Cannot safely snapshot K8s sandbox '{lease.sandbox_id}': lease has no persisted workdir and profile '{lease.profile_name}' is missing or does not match profile_hash.",
                )
        claim_name = lease.metadata.get("claimName") or lease.sandbox_id.lower()
        ns = lease.metadata.get("namespace") or self._resolve_k8s_namespace()
        pod_name = str(lease.metadata.get("podName") or "").strip()
        export_cmd = _build_export_tar_gz_cmd(workdir)

        if self._api_endpoint:
            target_pod = pod_name or lease.metadata.get("sandboxName") or claim_name
            hdrs = {"Authorization": f"Bearer {self._api_token}"} if self._api_token else {}
            ep = self._api_endpoint.rstrip("/")
            exec_payload = {"command": export_cmd, "workdir": workdir, "timeoutSec": 60, "env": {}}
            try:
                r = _http_json("POST", f"{ep}/sandboxes/{quote(str(target_pod), safe='')}/exec", exec_payload, hdrs)
            except HTTPError as err:
                if err.code != 404:
                    raise
                # A 404 on cached pod exec does not prove the SandboxClaim is missing; confirm claim status separately.
                try:
                    claim_obj = _http_json("GET", f"{ep}/sandboxes/claims/{quote(claim_name, safe='')}", headers=hdrs)
                except HTTPError as claim_err:
                    if claim_err.code == 404:
                        return None, True
                    raise
                resolved_pod = str(claim_obj.get("podName") or "").strip()
                if resolved_pod and resolved_pod != str(target_pod):
                    r = _http_json("POST", f"{ep}/sandboxes/{quote(resolved_pod, safe='')}/exec", exec_payload, hdrs)
                else:
                    raise
            timed_out = bool(r.get("timedOut", False) or r.get("timed_out", False))
            if timed_out or int(r.get("exitCode", 0)) != 0:
                msg = f"Export timed out: {r.get('stderr', '')}" if timed_out else f"Export failed: {r.get('stderr', '')}"
                raise SandboxError("PROVIDER_ERROR", msg)
            tar_bytes = base64.b64decode(str(r.get("stdout", "")).strip())
        else:
            k8s = self._get_or_create_k8s_client()
            ns = lease.metadata.get("namespace") or self._resolve_k8s_namespace(k8s)

            def _try_resolve_claim_pod() -> tuple[bool, str | None]:
                claim_obj = k8s.get_sandbox_claim(ns, self._k8s_api_version, claim_name)
                if claim_obj is None:
                    return False, None
                _, resolved_pod = k8s.resolve_claim_to_pod(ns, self._k8s_api_version, claim_name, ready_claim=claim_obj)
                return True, resolved_pod

            if not pod_name:
                exists, resolved_pod = _try_resolve_claim_pod()
                if not exists:
                    return None, True
                pod_name = str(resolved_pod or "")

            wrapped_export_cmd = f"cd {shlex.quote(workdir)} && {export_cmd}"
            try:
                res = k8s.exec_in_pod(ns, pod_name, ["sh", "-c", wrapped_export_cmd], container=self._k8s_container, timeout_sec=60)
            except SandboxError:
                exists, resolved_pod = _try_resolve_claim_pod()
                if not exists:
                    return None, True
                if resolved_pod and resolved_pod != pod_name:
                    res = k8s.exec_in_pod(ns, resolved_pod, ["sh", "-c", wrapped_export_cmd], container=self._k8s_container, timeout_sec=60)
                else:
                    raise
            if res.timed_out or res.exit_code != 0:
                raise SandboxError("PROVIDER_ERROR", f"Export failed: {res.stderr}")
            tar_bytes = base64.b64decode(res.stdout.strip())

        scope = archive_scope(lease.agent_name, self._org_scope)
        stored = self._file_store.put_bytes(scope, tar_bytes, "application/gzip", f"{safe_token(lease.thread_key)}.tar.gz")
        lease.workspace_archive_file_id = stored.id
        lease.workspace_archive_scope = scope
        lease.state = "snapshotted"
        lease.snapshot_id = stored.id
        lease.last_active_utc = utc_now_iso()
        self._lease_store.save(lease)
        return lease, False

    def reap_idle(
        self,
        idle_ttl_sec: float,
        snapshot_on_idle: bool,
        is_turn_active: Callable[[str, str], bool] | None = None,
    ) -> int:
        if self.backend_name not in ("k8s_agent_sandbox", "daytona", "e2b"):
            return 0
        cutoff = datetime.now(timezone.utc).timestamp() - idle_ttl_sec
        reaped = 0
        for candidate in self._lease_store.list_leases(None):
            if candidate.backend != self.backend_name:
                continue
            if not self._is_live_claim_state(candidate.state):
                continue
            if is_turn_active is not None and is_turn_active(candidate.agent_name, candidate.thread_key):
                continue

            lock_agent = self._resolve_lock_agent(candidate.agent_name, candidate.thread_key, candidate)
            lock_ctx = (
                self._lease_store.lock_sandbox(lock_agent, candidate.thread_key)
                if hasattr(self._lease_store, "lock_sandbox")
                else None
            )
            if lock_ctx is not None:
                lock_ctx.__enter__()
            try:
                lock = self._get_sandbox_lock(candidate.agent_name, candidate.thread_key)
                if not lock.acquire(blocking=False):
                    continue
                try:
                    if is_turn_active is not None and is_turn_active(candidate.agent_name, candidate.thread_key):
                        continue

                    lease = self._lease_store.load(candidate.agent_name, candidate.thread_key)
                    if lease is None or lease.backend != self.backend_name or not self._is_live_claim_state(lease.state):
                        continue

                    is_k8s = self.backend_name == "k8s_agent_sandbox"
                    active_sbx = self._active.get((lease.agent_name, lease.thread_key))
                    if is_k8s and active_sbx is not None:
                        lease_pod = str(lease.metadata.get("podName") or "").strip()
                        active_pod = str(getattr(active_sbx, "_pod_name", "") or "").strip()
                        if active_sbx.sandbox_id != lease.sandbox_id or (lease_pod and active_pod != lease_pod):
                            stale = self._active.pop((lease.agent_name, lease.thread_key), None)
                            if stale is not None:
                                stale.revoke_hooks()
                            active_sbx = None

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

                    snapshotted = (
                        (str(lease.state or "").lower() == "snapshotted" and bool(lease.workspace_archive_file_id))
                        if is_k8s
                        else False
                    )
                    latest_lease = lease
                    if snapshot_on_idle and not snapshotted:
                        if is_k8s and self._file_store is not None:
                            try:
                                reaped_lease, claim_missing = self._snapshot_k8s_from_lease(lease)
                                if claim_missing:
                                    snapshotted = False
                                else:
                                    assert reaped_lease is not None
                                    latest_lease = reaped_lease
                                    snapshotted = bool(latest_lease.workspace_archive_file_id)
                                    if not snapshotted:
                                        continue
                                    if active_sbx is not None:
                                        active_sbx.current_lease = latest_lease
                                        active_sbx._last_exec_ts = None
                            except Exception as exc:
                                self._record_audit(
                                    "lifecycle",
                                    lease.agent_name,
                                    lease.thread_key,
                                    f"Snapshot before idle reap failed for K8s sandbox '{lease.sandbox_id}'; retaining claim: {exc}",
                                )
                                continue
                        elif not is_k8s:
                            try:
                                if active_sbx is not None:
                                    latest_lease = active_sbx.snapshot()
                                else:
                                    resp = _http_json(
                                        "POST",
                                        f"{self._endpoint.rstrip('/')}/sandboxes/{quote(lease.sandbox_id, safe='')}/snapshot",
                                        {},
                                        self._headers(),
                                    )
                                    snap_id = resp.get("snapshotId") or resp.get("id")
                                    if not isinstance(snap_id, str) or not snap_id.strip():
                                        continue
                                    lease.snapshot_id = snap_id.strip()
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
                                    f"Snapshot before idle reap failed for {self.backend_name} sandbox '{lease.sandbox_id}'; retaining sandbox: {exc}",
                                )
                                continue

                    if is_k8s:
                        claim_name = latest_lease.metadata.get("claimName") or latest_lease.sandbox_id.lower()
                        if self._api_endpoint:
                            hdrs = {"Authorization": f"Bearer {self._api_token}"} if self._api_token else {}
                            try:
                                _http_json(
                                    "DELETE",
                                    f"{self._api_endpoint.rstrip('/')}/sandboxes/claims/{quote(claim_name, safe='')}?purge=false",
                                    headers=hdrs,
                                )
                            except HTTPError as err:
                                if err.code != 404:
                                    raise
                        else:
                            k8s = self._get_or_create_k8s_client()
                            ns = latest_lease.metadata.get("namespace") or self._resolve_k8s_namespace(k8s)
                            k8s.delete_sandbox_claim(ns, self._k8s_api_version, claim_name)
                    else:
                        try:
                            _http_json(
                                "DELETE",
                                f"{self._endpoint.rstrip('/')}/sandboxes/{quote(latest_lease.sandbox_id, safe='')}",
                                headers=self._headers(),
                            )
                        except HTTPError as err:
                            if err.code != 404:
                                raise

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
                        f"Reaped idle {self.backend_name} sandbox '{latest_lease.sandbox_id}' (idle_ttl_sec={idle_ttl_sec}, snapshotted={snapshotted}).",
                    )
                    reaped += 1
                finally:
                    lock.release()
            finally:
                if lock_ctx is not None:
                    lock_ctx.__exit__(None, None, None)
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
        with self._k8s_lock:
            if self._k8s_client is not None:
                self._k8s_client.close()
                self._k8s_client = None


def create_cloud_sandbox_provider(backend_name: str, sandboxes_cfg: dict[str, Any], **kwargs: Any) -> CloudSandboxProvider:
    return CloudSandboxProvider(backend_name, sandboxes_cfg, **kwargs)
