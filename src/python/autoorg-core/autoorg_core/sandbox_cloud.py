"""Cloud & cluster sandbox providers for Python: k8s_agent_sandbox, aca_sandbox, daytona, and e2b."""
from __future__ import annotations

import base64
from collections import deque
from datetime import datetime, timezone
import io
import json
import os
from pathlib import Path
import shlex
import tarfile
import threading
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
    extract_provider_error_message,
    get_configured_cloud_proxy_host,
    is_loopback_or_unspecified_host,
    parse_http_proxy_url,
    resolve_effective_external_proxy_url,
    resolve_proxy_ipv4_cidrs,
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

    def apply_sandbox_claim(self, ns: str, api_version: str, claim_name: str, manifest: dict[str, Any]) -> None:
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
                return
            except ApiException as exc:
                if exc.status != 409:
                    raise SandboxError("PROVIDER_ERROR", f"Kubernetes API create SandboxClaim '{claim_name}' failed (HTTP {exc.status}): {exc.reason}") from exc
            except Exception as exc:
                raise SandboxError("PROVIDER_ERROR", f"Kubernetes API create SandboxClaim '{claim_name}' failed: {exc}") from exc

        try:
            # CustomObjectsApi.patch_namespaced_custom_object selects application/merge-patch+json natively across kubernetes 31+.
            custom.patch_namespaced_custom_object(group, version, ns, "sandboxclaims", claim_name, manifest, _request_timeout=30)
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
            raise SandboxError("PROVIDER_ERROR", res.stderr)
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
            raise SandboxError("PROVIDER_ERROR", res.stderr)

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
        res = self.exec(f'tar -czf - -C {shlex.quote(self.workdir)} . | base64 | tr -d "\\n"')
        if res.exit_code != 0:
            raise SandboxError("PROVIDER_ERROR", f"Export failed: {res.stderr}")
        return base64.b64decode(res.stdout.strip())

    def import_workspace_tar_gz(self, data: bytes) -> None:
        b64 = base64.b64encode(data).decode("ascii")
        res = self.exec(f'printf "%s" {shlex.quote(b64)} | base64 -d | tar -xzf - -C {shlex.quote(self.workdir)}')
        if res.exit_code != 0:
            raise SandboxError("PROVIDER_ERROR", f"Import failed: {res.stderr}")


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
            return SandboxExecResult(int(r.get("exitCode", 0)), str(r.get("stdout", "")), str(r.get("stderr", "")), int((time.monotonic() - t0) * 1000))
        env_prefix = ""
        for ek, ev in merged_env.items():
            if ek and ek.isidentifier():
                env_prefix += f"export {ek}={shlex.quote(str(ev))}; "
        full_cmd = f"cd {shlex.quote(exec_dir)} && {env_prefix}{command}"
        k8s = self._provider._get_or_create_k8s_client()
        res = k8s.exec_in_pod(
            self._pod_namespace,
            self._pod_name,
            ["sh", "-c", full_cmd],
            container=self._provider._k8s_container,
            timeout_sec=timeout_sec,
        )
        self._provider._record_audit("exec", self.agent_name, self.thread_key, f"k8s exec pod={self._pod_name} exit={res.exit_code} ({res.duration_ms}ms)")
        return res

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
            fn = str(p.get("filename") or "")
            out.append(SandboxFileEntry(fn, False, int(p.get("size") or 0), now, fn in self._readonly))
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
        _check_not_readonly(self.workdir, relative_path, self._readonly)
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
        _check_not_readonly(self.workdir, relative_path, self._readonly, check_descendants=True)
        _, rel = resolve_jailed_posix_path(self.workdir, relative_path)
        if rel == ".":
            raise SandboxError("PATH_JAIL_VIOLATION", "Cannot delete workspace root.")
        req = Request(self._aca_url(f"/files/{quote(rel, safe='')}?identifier={quote(self.sandbox_id, safe='')}"), headers=self._provider._headers(), method="DELETE")
        try:
            with urlopen(req, timeout=60):
                return True
        except HTTPError:
            return False

    def export_workspace_tar_gz(self) -> bytes:
        if self.backend != "aca_sandbox":
            return super().export_workspace_tar_gz()
        entries = self.list_files(".")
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
        hdrs = self._provider._headers()
        merged_env = _build_merged_remote_env(self._profile, self._provider._cfg, self._hooks, extra_env)
        if self.backend == "aca_sandbox":
            url = self._aca_url(f"/code/execute?identifier={quote(self.sandbox_id, safe='')}")
            r = _http_json("POST", url, {"properties": {"codeInputType": "inline", "executionType": "synchronous", "code": command, "environment": merged_env}}, hdrs)
            p = r.get("properties") if isinstance(r.get("properties"), dict) else r
            return SandboxExecResult(int(p.get("exitCode", 0)), str(p.get("stdout", "")), str(p.get("stderr", "")), int((time.monotonic() - t0) * 1000))
        exec_dir = resolve_jailed_posix_path(self.workdir, working_directory)[0] if working_directory else self.workdir
        url = f"{self._provider._endpoint.rstrip('/')}/sandboxes/{quote(self.sandbox_id, safe='')}/exec"
        r = _http_json("POST", url, {"command": command, "workdir": exec_dir, "timeoutSec": timeout_sec, "env": merged_env}, hdrs)
        return SandboxExecResult(int(r.get("exitCode", 0)), str(r.get("stdout", "")), str(r.get("stderr", "")), int((time.monotonic() - t0) * 1000))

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
        explicit_ns = str(sandboxes_cfg.get("namespace") or "").strip()
        env_ns = os.environ.get("AORG_K8S_NAMESPACE", "").strip()
        self._configured_namespace: str | None = explicit_ns or env_ns or None
        self._template = str(sandboxes_cfg.get("template") or "aorg-agent-sandbox")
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
        self._api_version = str(sandboxes_cfg.get("api_version") or "2024-02-02-preview")
        self.backend_description = f"{backend_name} ({self._endpoint or self._resolve_k8s_namespace()})"
        self._active: dict[tuple[str, str], Any] = {}
        self._audit: deque[SandboxAuditEvent] = deque(maxlen=1000)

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

    def _build_remote_create_payload(
        self,
        sandbox_id: str,
        profile_cfg: dict[str, Any],
        merged_env: dict[str, str],
    ) -> dict[str, Any]:
        egress = str(profile_cfg.get("egress", "deny_all")).strip().lower()
        payload: dict[str, Any] = {
            "id": sandbox_id,
            "image": profile_cfg.get("image") or "python:3.12-slim",
            "egress": profile_cfg.get("egress", "deny_all"),
            "allowedHosts": profile_cfg.get("allowed_hosts") or [],
            "env": merged_env,
        }
        resolver = getattr(self, "_proxy_host_resolver", None)
        if self.backend_name == "e2b":
            if egress == "deny_all":
                payload["network"] = {"denyOut": ["0.0.0.0/0"]}
            elif egress == "proxy_only":
                proxy_host = get_configured_cloud_proxy_host(self._cfg)
                if proxy_host:
                    allow_out = resolve_proxy_ipv4_cidrs(proxy_host, self.backend_name, resolver=resolver)
                    payload["network"] = {"allowOut": allow_out, "denyOut": ["0.0.0.0/0"]}
        elif self.backend_name == "daytona":
            if egress == "deny_all":
                payload["networkBlockAll"] = True
            elif egress == "proxy_only":
                proxy_host = get_configured_cloud_proxy_host(self._cfg)
                if proxy_host:
                    cidrs = resolve_proxy_ipv4_cidrs(
                        proxy_host,
                        self.backend_name,
                        max_entries=DAYTONA_MAX_NETWORK_ALLOW_LIST_ENTRIES,
                        resolver=resolver,
                    )
                    payload["networkAllowList"] = ",".join(cidrs)
                    outbound_proxy = merged_env.get("HTTP_PROXY")
                    if outbound_proxy:
                        has_ext_or_pub = bool(str(self._cfg.get("proxy_public_url") or "").strip()) or bool(
                            str(self._cfg.get("external_proxy_url") or "").strip()
                        )
                        if not outbound_proxy.lower().startswith("https://") or has_ext_or_pub:
                            payload["outboundProxyUrl"] = outbound_proxy
        return payload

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

    def _purge_aca_session_files(self, sandbox_id: str) -> None:
        sep = "&" if "?" in f"/files?identifier={quote(sandbox_id, safe='')}" else "?"
        list_url = f"{self._endpoint.rstrip('/')}/files?identifier={quote(sandbox_id, safe='')}{sep}api-version={quote(self._api_version, safe='')}"
        data = _http_json("GET", list_url, headers=self._headers())
        for item in data.get("value") or []:
            p = item.get("properties") if isinstance(item.get("properties"), dict) else item
            fname = str(p.get("filename") or "").strip()
            if not fname:
                continue
            del_url = f"{self._endpoint.rstrip('/')}/files/{quote(fname, safe='')}?identifier={quote(sandbox_id, safe='')}&api-version={quote(self._api_version, safe='')}"
            req = Request(del_url, headers=self._headers(), method="DELETE")
            try:
                with urlopen(req, timeout=60):
                    pass
            except HTTPError as err:
                if err.code != 404:
                    raise SandboxError("PROVIDER_ERROR", f"Failed to purge ACA session file '{fname}' (HTTP {err.code}).") from err

    def acquire(self, agent_name: str, thread_key: str, profile_name: str, profile_cfg: dict[str, Any]) -> tuple[Any, SandboxLeaseRef, bool, bool]:
        _validate_cloud_egress(self.backend_name, self._cfg, profile_cfg)
        existing = self._lease_store.load(agent_name, thread_key)
        now = utc_now_iso()
        sandbox_id = existing.sandbox_id if existing else compute_sandbox_id(self.backend_name, agent_name, thread_key, self._org_scope)
        created = existing is None
        migrations = (existing.migration_count + 1) if (existing and existing.host_node != self._host_node) else (existing.migration_count if existing else 0)
        resolved_sandbox = existing.metadata.get("sandboxName") if existing else sandbox_id.lower()
        resolved_pod = existing.metadata.get("podName") if existing else resolved_sandbox

        hooks = self._attach_hooks(profile_cfg, agent_name, thread_key) if self._attach_hooks else None
        try:
            merged_env = _build_merged_remote_env(profile_cfg, self._cfg, hooks, None)
            resolved_namespace = self._resolve_k8s_namespace()
            if self.backend_name == "k8s_agent_sandbox":
                claim = sandbox_id.lower()
                tpl = str(profile_cfg.get("k8s_template") or self._template)
                if self._api_endpoint:
                    hdrs = {"Authorization": f"Bearer {self._api_token}"} if self._api_token else {}
                    resp = _http_json("POST", f"{self._api_endpoint.rstrip('/')}/sandboxes/claims", {
                        "claimName": claim, "namespace": resolved_namespace, "template": tpl,
                        "agentName": agent_name, "threadKey": thread_key,
                        "egress": profile_cfg.get("egress", "deny_all"),
                        "allowedHosts": profile_cfg.get("allowed_hosts") or [],
                    }, hdrs)
                    resolved_sandbox = str(resp.get("sandboxName") or claim)
                    resolved_pod = str(resp.get("podName") or resolved_sandbox)
                else:
                    k8s = self._get_or_create_k8s_client()
                    resolved_namespace = self._resolve_k8s_namespace(k8s)
                    warm_pool = str(self._cfg.get("warm_pool") or tpl)
                    claim_spec = (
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
                    k8s.apply_sandbox_claim(resolved_namespace, self._k8s_api_version, claim, manifest)
                    ready_claim = k8s.wait_for_sandbox_claim_ready(resolved_namespace, self._k8s_api_version, claim, timeout_sec=self._k8s_wait_timeout)
                    resolved_sandbox, resolved_pod = k8s.resolve_claim_to_pod(resolved_namespace, self._k8s_api_version, claim, ready_claim=ready_claim)
            elif self.backend_name in ("daytona", "e2b") and created:
                create_payload = self._build_remote_create_payload(sandbox_id, profile_cfg, merged_env)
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
            if existing and existing.metadata.get("readonlyPaths"):
                try:
                    readonly_set.update(json.loads(existing.metadata["readonlyPaths"]))
                except Exception:
                    pass
            meta: dict[str, str] = {}
            if self.backend_name == "k8s_agent_sandbox":
                meta.update({"claimName": sandbox_id.lower(), "sandboxName": str(resolved_sandbox), "podName": str(resolved_pod), "namespace": resolved_namespace})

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
            if hooks is not None and hooks.proxy_ca_pem and self.backend_name in ("k8s_agent_sandbox", "daytona", "e2b"):
                ca_res = sbx.exec(build_provision_proxy_ca_cmd(hooks.proxy_ca_pem), timeout_sec=30)
                if ca_res.exit_code != 0:
                    raise SandboxError(
                        "PROVIDER_ERROR",
                        f"Failed to provision proxy CA bundle in {self.backend_name} sandbox: {ca_res.stderr}",
                    )
            if created and profile_cfg.get("seed_files"):
                _apply_seed_files_to_remote(sbx, self._base_dir, self._file_store, profile_cfg, readonly_set)
                if readonly_set:
                    meta["readonlyPaths"] = json.dumps(sorted(readonly_set))
                    lease.metadata = meta

            self._lease_store.save(lease)
            prev = self._active.get((agent_name, thread_key))
            if prev is not None:
                prev.revoke_hooks()
            self._active[(agent_name, thread_key)] = sbx
            if self.backend_name == "k8s_agent_sandbox":
                self._record_audit("lifecycle", agent_name, thread_key, f"Acquired K8s Agent Sandbox claim '{sandbox_id.lower()}' -> pod '{resolved_pod}' in ns '{resolved_namespace}'.")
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
