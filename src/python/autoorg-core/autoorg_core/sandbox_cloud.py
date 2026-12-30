"""Kubernetes (`k8s_agent_sandbox`) and Azure Container Apps (`aca_sandbox`) providers, plus remote egress and env helpers."""
from __future__ import annotations

from collections import deque
from datetime import datetime, timezone
import io
import json
import os
from pathlib import Path
import queue
import shlex
import subprocess
import tarfile
import threading
import time
from typing import Any, Callable
from urllib.error import HTTPError
from urllib.parse import quote, urlencode
from urllib.request import Request, urlopen
import uuid

from .sandbox import (
    SandboxError,
    SandboxExecResult,
    SandboxFileEntry,
    SandboxLeaseRef,
    SandboxRuntimeHooks,
    build_workspace_toolchain_env,
    compute_profile_hash,
    compute_sandbox_id,
    safe_token,
    resolve_jailed_posix_path,
    utc_now_iso,
)
from .sandbox_base import (
    SandboxBase,
    SandboxProviderBase,
    ShellSandbox,
    apply_seed_files,
    credential_env_names,
    env_exports,
    export_tar_gz_cmd,
    load_readonly_paths,
    parse_export_result,
    provision_proxy_ca,
    revoke_quietly,
    seed_entries,
    store_readonly_paths,
)
from .sandbox_proxy import (
    get_configured_cloud_proxy_host,
    is_loopback_or_unspecified_host,
    parse_http_proxy_url,
    resolve_effective_external_proxy_url,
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
    # Scrub AFTER all merges so neither the profile env nor extra_env can expose a secret.
    for name in credential_env_names(profile_cfg):
        env.pop(name, None)
    return env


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


class KubernetesAgentSandbox(ShellSandbox):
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
        exec_dir = self._exec_dir(working_directory)
        merged_env = _build_merged_remote_env(self._profile, self._provider._cfg, self._hooks, extra_env)
        if self._provider._router_url:
            res = self._provider._router_exec(self._pod_name, command, exec_dir, timeout_sec, merged_env)
            self._record_exec_activity()
            return res
        full_cmd = f"cd {shlex.quote(exec_dir)} && {env_exports(merged_env)}{command}"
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
        self._last_exec_ts = time.time()
        if self._provider._get_active(self.agent_name, self.thread_key) is not self:
            return
        try:
            with self._provider._lock_ownership(self.agent_name, self.thread_key, self.current_lease):
                persisted = self._provider._lease_store.load(self.agent_name, self.thread_key)
                if (
                    persisted is None
                    or not self._provider._is_live_state(persisted.state)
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
        if self._provider._router_url:
            raise SandboxError(
                "PROVIDER_ERROR",
                "k8s_agent_sandbox HTTP api_endpoint does not support persistent stdio streams; "
                "use direct Kubernetes API (in-cluster/kubeconfig) or transport='http'.",
            )
        from kubernetes import client as k8s_client  # type: ignore[import-not-found]
        from kubernetes.stream import stream as k8s_stream  # type: ignore[import-not-found]

        exec_dir = self._exec_dir(working_directory)
        merged_env = _build_merged_remote_env(self._profile, self._provider._cfg, self._hooks, extra_env)
        cmd = [
            "sh",
            "-c",
            f"cd {shlex.quote(exec_dir)} && {env_exports(merged_env)}exec \"$@\"",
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
        archive_id = self._provider._store_archive(self.current_lease, self.export_workspace_tar_gz())
        self._provider._save_snapshotted(self.current_lease, archive_id)
        self._last_exec_ts = None
        return self.current_lease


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


class AcaSandbox(SandboxBase):
    def _aca_url(self, path_and_query: str) -> str:
        sep = "&" if "?" in path_and_query else "?"
        return f"{self._provider._endpoint.rstrip('/')}{path_and_query}{sep}api-version={quote(self._provider._api_version, safe='')}"

    def list_files(self, relative_path: str = ".") -> list[SandboxFileEntry]:
        _, rel = resolve_jailed_posix_path(self.workdir, relative_path)
        url = self._aca_url(self._provider._build_aca_list_path(self.sandbox_id, rel))
        data = self._provider._aca_json("GET", url)
        return _parse_aca_file_list(data, rel, self._provider._aca_is_v2025, self._readonly)

    def read_file_bytes(self, relative_path: str, max_bytes: int = 10 * 1024 * 1024) -> bytes:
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
        self._ensure_writable(relative_path)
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
        self._ensure_writable(relative_path, check_descendants=True)
        _, rel = resolve_jailed_posix_path(self.workdir, relative_path)
        if rel == ".":
            raise SandboxError("PATH_JAIL_VIOLATION", "Cannot delete workspace root.")
        url = self._aca_url(self._provider._build_aca_delete_path(self.sandbox_id, rel))
        try:
            self._provider._aca_request_bytes("DELETE", url, timeout=60)
            return True
        except HTTPError as err:
            if err.code == 404:
                return False
            raise SandboxError("PROVIDER_ERROR", f"Failed to delete '{relative_path}' (HTTP {err.code}).") from err

    def export_workspace_tar_gz(self) -> bytes:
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

    def import_workspace_tar_gz(self, data: bytes) -> None:
        with tarfile.open(fileobj=io.BytesIO(data), mode="r:gz") as tf:
            for member in tf.getmembers():
                source = tf.extractfile(member) if member.isfile() else None
                name = member.name.lstrip("/")
                if source is not None and name:
                    self.write_file_bytes(name, source.read())

    def exec(
        self,
        command: str,
        working_directory: str | None = None,
        timeout_sec: int = 60,
        extra_env: dict[str, str] | None = None,
    ) -> SandboxExecResult:
        t0 = time.monotonic()
        provider = self._provider
        merged_env = _build_merged_remote_env(self._profile, provider._cfg, self._hooks, extra_env)
        exec_dir = resolve_jailed_posix_path(self.workdir, working_directory)[0] if working_directory else None
        path = f"/executions?identifier={quote(self.sandbox_id, safe='')}"
        payload: dict[str, Any]
        if not provider._aca_is_code_pool:
            shell_dir = exec_dir or (self.workdir if self.workdir != _ACA_DEFAULT_WORKDIR else None)
            cd_prefix = f"cd {shlex.quote(shell_dir)} || exit $?; " if shell_dir else ""
            payload = {"shellCommand": f"{cd_prefix}{env_exports(merged_env)}{command}"}
        else:
            prelude: list[str] = []
            if merged_env:
                prelude.append(f"import os as _aorg_os; _aorg_os.environ.update({json.dumps(merged_env)})")
            if exec_dir:
                prelude.append(f"import os as _aorg_os; _aorg_os.chdir({json.dumps(exec_dir)})")
            payload = {"codeInputType": "inline", "executionType": "synchronous", "code": "\n".join([*prelude, command])}
            if not provider._aca_is_v2025:
                path = f"/code/execute?identifier={quote(self.sandbox_id, safe='')}"
                payload = {"properties": payload}
        response = provider._aca_json("POST", self._aca_url(path), payload)
        return _parse_aca_exec_response(response, int((time.monotonic() - t0) * 1000))

    def snapshot(self) -> SandboxLeaseRef:
        if self._provider._file_store is None:
            raise SandboxError(
                "PROVIDER_ERROR",
                "ACA sandbox snapshotting requires a configured [files] FileStore to archive session files; refusing to fabricate an unbacked snapshot ID.",
            )
        archive_id = self._provider._store_archive(self.current_lease, self.export_workspace_tar_gz())
        self._provider._save_snapshotted(self.current_lease, archive_id)
        return self.current_lease


class KubernetesAgentSandboxProvider(SandboxProviderBase):
    backend_name = "k8s_agent_sandbox"

    def __init__(self, sandboxes_cfg: dict[str, Any], **kwargs: Any) -> None:
        super().__init__(sandboxes_cfg, **kwargs)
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
        # Base URL of the HTTP sandbox router; empty when talking to the Kubernetes API directly.
        self._router_url = str(sandboxes_cfg.get("api_endpoint") or "").strip().rstrip("/")
        self._router_token = str(sandboxes_cfg.get("api_token") or os.environ.get("AORG_SANDBOX_TOKEN") or "").strip()
        self.backend_description = f"k8s_agent_sandbox ({self._resolve_k8s_namespace()})"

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

    def _router_json_with_status(
        self, method: str, path: str, payload: dict[str, Any] | None = None, timeout: int = 120
    ) -> tuple[int, dict[str, Any]]:
        headers = {"Authorization": f"Bearer {self._router_token}"} if self._router_token else {}
        return _http_json_with_status(method, f"{self._router_url}{path}", payload, headers, timeout)

    def _router_json(
        self, method: str, path: str, payload: dict[str, Any] | None = None, timeout: int = 120
    ) -> dict[str, Any]:
        return self._router_json_with_status(method, path, payload, timeout)[1]

    def _router_exec(
        self, pod_name: str, command: str, workdir: str, timeout_sec: int, env: dict[str, str]
    ) -> SandboxExecResult:
        t0 = time.monotonic()
        r = self._router_json(
            "POST",
            f"/sandboxes/{quote(pod_name, safe='')}/exec",
            {"command": command, "workdir": workdir, "timeoutSec": timeout_sec, "env": env},
        )
        return SandboxExecResult(
            int(r.get("exitCode", 0)),
            str(r.get("stdout", "")),
            str(r.get("stderr", "")),
            int((time.monotonic() - t0) * 1000),
            bool(r.get("timedOut") or r.get("timed_out")),
        )

    @staticmethod
    def _claim_name(lease: SandboxLeaseRef) -> str:
        return lease.metadata.get("claimName") or lease.sandbox_id.lower()

    def _delete_claim(self, ns: str | None, claim_name: str, *, purge: bool, timeout: int = 120) -> None:
        if self._router_url:
            try:
                self._router_json(
                    "DELETE", f"/sandboxes/claims/{quote(claim_name, safe='')}?purge={str(purge).lower()}", timeout=timeout
                )
            except HTTPError as err:
                if err.code != 404:
                    raise
            return
        k8s = self._get_or_create_k8s_client()
        k8s.delete_sandbox_claim(ns or self._resolve_k8s_namespace(k8s), self._k8s_api_version, claim_name)

    def _acquire_under_gate(
        self, agent_name: str, thread_key: str, profile_name: str, profile_cfg: dict[str, Any]
    ) -> tuple[KubernetesAgentSandbox, SandboxLeaseRef, bool, bool]:
        _validate_cloud_egress(self.backend_name, self._cfg, profile_cfg)
        existing = self._lease_store.load(agent_name, thread_key)
        profile_hash = compute_profile_hash(profile_cfg, self._base_dir)
        created = existing is None
        claim_created = created
        claim_created_by_call = False
        lease_saved = False
        sandbox_id = existing.sandbox_id if existing is not None else compute_sandbox_id(self.backend_name, agent_name, thread_key, self._org_scope)
        claim_name = sandbox_id.lower()
        resolved_namespace = self._resolve_k8s_namespace()
        tpl = str(profile_cfg.get("k8s_template") or "").strip() or self._template
        warm_pool = (
            str(profile_cfg.get("k8s_warm_pool") or "").strip()
            or str(self._cfg.get("warm_pool") or "").strip()
            or tpl
        )

        hooks: SandboxRuntimeHooks | None = None
        hooks_minted = False
        try:
            if self._router_url:
                status, resp = self._router_json_with_status("POST", "/sandboxes/claims", {
                    "claimName": claim_name, "namespace": resolved_namespace, "template": tpl, "warmPool": warm_pool,
                    "agentName": agent_name, "threadKey": thread_key,
                    "egress": profile_cfg.get("egress", "deny_all"),
                    "allowedHosts": profile_cfg.get("allowed_hosts") or [],
                })
                if existing is not None and str(existing.state or "").lower() in ("archived", "terminated"):
                    claim_created = True
                if isinstance(resp.get("created"), bool):
                    claim_created_by_call = bool(resp["created"])
                elif isinstance(resp.get("adopted"), bool):
                    claim_created_by_call = not bool(resp["adopted"])
                else:
                    claim_created_by_call = status == 201
                claim_created = claim_created or claim_created_by_call
                resolved_sandbox = str(resp.get("sandboxName") or claim_name)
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
                        "name": claim_name,
                        "namespace": resolved_namespace,
                        "labels": {
                            "autoorg.dev/agent": safe_token(agent_name),
                            "autoorg.dev/profile": safe_token(profile_name),
                        },
                    },
                    "spec": claim_spec,
                }
                claim_created = k8s.apply_sandbox_claim(resolved_namespace, self._k8s_api_version, claim_name, manifest)
                if claim_created:
                    created = True
                    claim_created_by_call = True
                ready_claim = k8s.wait_for_sandbox_claim_ready(resolved_namespace, self._k8s_api_version, claim_name, timeout_sec=self._k8s_wait_timeout)
                resolved_sandbox, resolved_pod = k8s.resolve_claim_to_pod(resolved_namespace, self._k8s_api_version, claim_name, ready_claim=ready_claim)

            hooks, hooks_minted = self._reuse_or_mint_hooks(
                profile_cfg, agent_name, thread_key, profile_hash, sandbox_id,
                still_running=not created and not claim_created,
            )
            readonly_set = set() if created else load_readonly_paths(existing)
            meta = {
                "claimName": claim_name,
                "sandboxName": str(resolved_sandbox),
                "podName": str(resolved_pod),
                "namespace": resolved_namespace,
                "workdir": str(profile_cfg.get("workdir") or "/workspace"),
            }
            lease = self._build_lease(
                agent_name, thread_key, profile_name, profile_hash, sandbox_id, existing, self._count_migrations(existing), meta
            )
            sbx = KubernetesAgentSandbox(self, profile_cfg, resolved_namespace, str(resolved_pod), readonly_set, lease, hooks)
            provision_proxy_ca(
                hooks, f"K8s sandbox pod '{resolved_pod}'", lambda cmd, timeout: sbx.exec(cmd, timeout_sec=timeout)
            )

            tar_gz = self._load_archive(existing) if created or claim_created else None
            hydrated = tar_gz is not None
            if tar_gz is not None:
                sbx.import_workspace_tar_gz(tar_gz)

            # A restored workspace keeps its own files, so only read-only seeds are written again.
            seeds = seed_entries(profile_cfg, readonly_only=hydrated) if created or claim_created else []
            if seeds:
                readonly_set.clear()
                apply_seed_files(sbx, self._base_dir, self._file_store, seeds, readonly_set)
            # Provisioning commands are not user activity.
            sbx._last_exec_ts = None
            store_readonly_paths(meta, readonly_set)

            self._lease_store.save(lease)
            lease_saved = True
            self._activate(sbx)
            self._record_audit("lifecycle", agent_name, thread_key, f"Acquired K8s Agent Sandbox claim '{claim_name}' -> pod '{resolved_pod}' in ns '{resolved_namespace}' (hydrated={hydrated}).")
            return sbx, lease, created, hydrated
        except BaseException:
            if hooks_minted:
                revoke_quietly(hooks)
            if claim_created_by_call and not lease_saved:
                self._cleanup_failed_claim(resolved_namespace, claim_name, agent_name, thread_key)
            raise

    def _cleanup_failed_claim(self, ns: str, claim_name: str, agent_name: str, thread_key: str) -> None:
        try:
            self._delete_claim(ns, claim_name, purge=False, timeout=15)
            outcome = f"Cleaned up newly created K8s SandboxClaim '{claim_name}' in ns '{ns}' after failed/cancelled acquisition."
        except Exception as exc:
            outcome = f"Failed to clean up newly created K8s SandboxClaim '{claim_name}' in ns '{ns}' after failed/cancelled acquisition: {exc}"
        self._record_audit("lifecycle", agent_name, thread_key, outcome)

    def _destroy_backend(self, lease: SandboxLeaseRef, purge_workspace: bool) -> None:
        self._delete_claim(lease.metadata.get("namespace"), self._claim_name(lease), purge=purge_workspace)

    def _snapshot_from_lease(self, lease: SandboxLeaseRef) -> bool:
        """Archive a leased sandbox without a local handle. Returns True when its claim no longer exists."""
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
        claim_name = self._claim_name(lease)
        ns = lease.metadata.get("namespace") or self._resolve_k8s_namespace()
        pod_name = str(lease.metadata.get("podName") or "").strip()
        export_cmd = export_tar_gz_cmd(workdir)

        if self._router_url:
            target_pod = str(pod_name or lease.metadata.get("sandboxName") or claim_name)
            try:
                res = self._router_exec(target_pod, export_cmd, workdir, 60, {})
            except HTTPError as err:
                if err.code != 404:
                    raise
                # A 404 on cached pod exec does not prove the SandboxClaim is missing; confirm claim status separately.
                try:
                    claim_obj = self._router_json("GET", f"/sandboxes/claims/{quote(claim_name, safe='')}")
                except HTTPError as claim_err:
                    if claim_err.code == 404:
                        return True
                    raise
                resolved_pod = str(claim_obj.get("podName") or "").strip()
                if not resolved_pod or resolved_pod == target_pod:
                    raise
                res = self._router_exec(resolved_pod, export_cmd, workdir, 60, {})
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
                    return True
                pod_name = str(resolved_pod or "")

            wrapped_export_cmd = f"cd {shlex.quote(workdir)} && {export_cmd}"
            try:
                res = k8s.exec_in_pod(ns, pod_name, ["sh", "-c", wrapped_export_cmd], container=self._k8s_container, timeout_sec=60)
            except SandboxError:
                exists, resolved_pod = _try_resolve_claim_pod()
                if not exists:
                    return True
                if resolved_pod and resolved_pod != pod_name:
                    res = k8s.exec_in_pod(ns, resolved_pod, ["sh", "-c", wrapped_export_cmd], container=self._k8s_container, timeout_sec=60)
                else:
                    raise

        self._save_snapshotted(lease, self._store_archive(lease, parse_export_result(res)))
        return False

    def _resolve_active_for_reap(self, lease: SandboxLeaseRef) -> Any:
        """Drop a handle whose claim or pod was replaced by another replica since this process acquired it."""
        active = self._get_active(lease.agent_name, lease.thread_key)
        lease_pod = str(lease.metadata.get("podName") or "").strip()
        if active is not None and (active.sandbox_id != lease.sandbox_id or (lease_pod and active._pod_name != lease_pod)):
            self._deactivate(lease.agent_name, lease.thread_key, only=active)
            active.revoke_hooks()
            return None
        return active

    def reap_idle(
        self,
        idle_ttl_sec: float,
        snapshot_on_idle: bool,
        is_turn_active: Callable[[str, str], bool] | None = None,
    ) -> int:
        def reap(lease: SandboxLeaseRef, active: Any, _cutoff: float) -> bool:
            snapshotted = str(lease.state or "").lower() == "snapshotted" and bool(lease.workspace_archive_file_id)
            if snapshot_on_idle and self._file_store is not None and not snapshotted:
                try:
                    snapshotted = not self._snapshot_from_lease(lease)
                except Exception as exc:
                    self._record_audit(
                        "lifecycle",
                        lease.agent_name,
                        lease.thread_key,
                        f"Snapshot before idle reap failed for K8s sandbox '{lease.sandbox_id}'; retaining claim: {exc}",
                    )
                    return False
                if snapshotted and active is not None:
                    active.current_lease = lease
                    active._last_exec_ts = None

            self._destroy_backend(lease, purge_workspace=False)
            removed = self._deactivate(lease.agent_name, lease.thread_key)
            if removed is not None:
                removed.revoke_hooks()
            lease.state = "archived" if snapshotted else "terminated"
            lease.last_active_utc = utc_now_iso()
            self._lease_store.save(lease)
            self._record_audit(
                "lifecycle",
                lease.agent_name,
                lease.thread_key,
                f"Reaped idle k8s_agent_sandbox sandbox '{lease.sandbox_id}' (idle_ttl_sec={idle_ttl_sec}, snapshotted={snapshotted}).",
            )
            return True

        return self._reap_idle_leases(idle_ttl_sec, is_turn_active, lambda lease: self._is_live_state(lease.state), reap)

    def close(self) -> None:
        super().close()
        with self._k8s_lock:
            if self._k8s_client is not None:
                self._k8s_client.close()
                self._k8s_client = None


class AcaSandboxProvider(SandboxProviderBase):
    backend_name = "aca_sandbox"

    def __init__(self, sandboxes_cfg: dict[str, Any], **kwargs: Any) -> None:
        super().__init__(sandboxes_cfg, **kwargs)
        self._endpoint = str(
            sandboxes_cfg.get("pool_management_endpoint")
            or sandboxes_cfg.get("endpoint")
            or sandboxes_cfg.get("api_url")
            or os.environ.get("AZURE_ACA_SANDBOX_ENDPOINT")
            or ""
        ).strip()
        self._api_key = str(sandboxes_cfg.get("api_key") or os.environ.get("AZURE_ACA_SANDBOX_KEY") or "").strip()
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
        self.backend_description = f"aca_sandbox ({self._endpoint})"

    def _resolve_aca_workdir(self, profile_cfg: dict[str, Any]) -> str:
        raw = str(profile_cfg.get("workdir") or "").strip()
        if not raw or raw == "/workspace":
            return self._aca_default_workdir
        return raw

    def _normalize_profile(self, profile_cfg: dict[str, Any]) -> dict[str, Any]:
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

    def _acquire_under_gate(
        self, agent_name: str, thread_key: str, profile_name: str, profile_cfg: dict[str, Any]
    ) -> tuple[AcaSandbox, SandboxLeaseRef, bool, bool]:
        if not self._endpoint:
            raise SandboxError("PROVIDER_ERROR", "[sandboxes] backend='aca_sandbox' requires 'pool_management_endpoint'.")
        profile_cfg = self._normalize_profile(profile_cfg)
        _validate_cloud_egress(self.backend_name, self._cfg, profile_cfg)
        existing = self._lease_store.load(agent_name, thread_key)
        created = existing is None
        sandbox_id = existing.sandbox_id if existing is not None else compute_sandbox_id(self.backend_name, agent_name, thread_key, self._org_scope)
        readonly_set = load_readonly_paths(existing)
        hooks = self._mint_hooks(profile_cfg, agent_name, thread_key)
        try:
            meta: dict[str, str] = {}
            lease = self._build_lease(
                agent_name, thread_key, profile_name, compute_profile_hash(profile_cfg, self._base_dir),
                sandbox_id, existing, self._count_migrations(existing), meta,
            )
            sbx = AcaSandbox(self, profile_cfg, readonly_set, lease, hooks)
            if created:
                apply_seed_files(sbx, self._base_dir, self._file_store, seed_entries(profile_cfg), readonly_set)
            store_readonly_paths(meta, readonly_set)
            self._lease_store.save(lease)
            self._activate(sbx)
            self._record_audit("lifecycle", agent_name, thread_key, f"Acquired ACA sandbox '{sandbox_id}' on {self._endpoint}.")
            return sbx, lease, created, False
        except BaseException:
            revoke_quietly(hooks)
            raise

    def _destroy_backend(self, lease: SandboxLeaseRef, purge_workspace: bool) -> None:
        if purge_workspace:
            self._purge_aca_session_files(lease.sandbox_id)

    def reap_idle(
        self,
        idle_ttl_sec: float,
        snapshot_on_idle: bool,
        is_turn_active: Callable[[str, str], bool] | None = None,
    ) -> int:
        """Dynamic Sessions expire on their own cooldown, so there is nothing to reap."""
        return 0
