"""Cross-OS portable OCI container sandbox provider powered by the official `docker` Python SDK
over `/var/run/docker.sock` (Linux/macOS), Windows named pipe, or `DOCKER_HOST` — no `docker` CLI required.
Install optional extra: `pip install 'autoorg-core[docker]'` (or `'autoorg-core[sandboxes]'`)."""
from __future__ import annotations

import base64
import codecs
from contextlib import suppress
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import queue
import socket
import sys
import tempfile
import threading
import time
from typing import Any, Callable
import uuid

from .sandbox import (
    SandboxError,
    SandboxExecResult,
    SandboxLeaseRef,
    SandboxRuntimeHooks,
    build_workspace_toolchain_env,
    compute_profile_hash,
    compute_sandbox_id,
    create_tar_gz_from_dir,
    resolve_jailed_posix_path,
    resolve_path,
)
from .sandbox_base import (
    SandboxProviderBase,
    ShellSandbox,
    copy_seed_files,
    credential_env_names,
    jailed_write_cmd,
    load_readonly_paths,
    provision_proxy_ca,
    revoke_quietly,
    seed_entries,
    seed_source_not_found,
    store_readonly_paths,
)
from .sandbox_proxy import resolve_effective_external_proxy_url


def _split_repo_tag(image_ref: str) -> tuple[str, str]:
    trimmed = image_ref.strip()
    last_slash = trimmed.rfind("/")
    last_colon = trimmed.rfind(":")
    if last_colon > last_slash:
        return trimmed[:last_colon], trimmed[last_colon + 1 :]
    return trimmed, ""


class _DockerExecRawResult:
    __slots__ = ("exit_code", "stdout_bytes", "stderr", "duration_ms", "timed_out")

    def __init__(self, exit_code: int, stdout_bytes: bytes, stderr: str, duration_ms: int, timed_out: bool = False) -> None:
        self.exit_code = exit_code
        self.stdout_bytes = stdout_bytes
        self.stderr = stderr
        self.duration_ms = duration_ms
        self.timed_out = timed_out

    def to_text_result(self) -> SandboxExecResult:
        return SandboxExecResult(
            exit_code=self.exit_code,
            stdout=self.stdout_bytes.decode("utf-8", errors="replace"),
            stderr=self.stderr,
            duration_ms=self.duration_ms,
            timed_out=self.timed_out,
        )


class _DockerSdkClient:
    """Thin adapter around the official `docker` Python SDK (`pip install 'autoorg-core[docker]'`)."""

    def __init__(self, cfg: dict[str, Any], base_dir: Path | None = None) -> None:
        self._cfg = cfg
        self._base_dir = base_dir
        self._lock = threading.Lock()
        self._timeout_tls = threading.local()
        self._client: Any = None
        endpoint, is_remote, tls_spec = self._resolve_endpoint_and_tls(cfg, base_dir)
        self._resolved_endpoint = endpoint
        self.is_remote = is_remote
        self._tls_spec = tls_spec
        self.endpoint_description = endpoint or self._default_endpoint_description()

    @staticmethod
    def _parse_bool_option(cfg: dict[str, Any], key: str, env_var: str | None = None) -> bool | None:
        raw = cfg.get(key)
        if raw is not None and raw != "":
            if isinstance(raw, bool):
                return raw
            s = str(raw).strip().lower()
            if s in ("1", "true"):
                return True
            if s in ("0", "false"):
                return False
            raise SandboxError("PROVIDER_ERROR", f"[sandboxes].{key} must be true/false or 1/0 (got '{raw}').")
        if env_var:
            env_val = os.environ.get(env_var, "").strip().lower()
            if env_val in ("1", "true"):
                return True
            if env_val in ("0", "false"):
                return False
        return None

    @staticmethod
    def _resolve_opt_path(cfg: dict[str, Any], key: str, base_dir: Path | None) -> str | None:
        val = str(cfg.get(key) or "").strip()
        return str(resolve_path(val, base_dir)) if val else None

    @staticmethod
    def _default_endpoint_description() -> str:
        if os.name == "nt":
            return "npipe:////./pipe/docker_engine"
        if not os.path.exists("/var/run/docker.sock") and sys.platform == "darwin":
            home = Path.home()
            for candidate in (home / ".docker" / "run" / "docker.sock", home / ".orbstack" / "run" / "docker.sock"):
                if candidate.exists():
                    return f"unix://{candidate}"
        return "unix:///var/run/docker.sock"

    @classmethod
    def _resolve_endpoint_and_tls(
        cls,
        cfg: dict[str, Any],
        base_dir: Path | None = None,
    ) -> tuple[str | None, bool, dict[str, Any] | None]:
        configured = ""
        for key in ("docker_host", "socket_path"):
            val = str(cfg.get(key) or "").strip()
            if val:
                configured = val
                break
        if not configured:
            configured = os.environ.get("DOCKER_HOST", "").strip()

        if not configured:
            if os.name != "nt" and not os.path.exists("/var/run/docker.sock") and sys.platform == "darwin":
                home = Path.home()
                for candidate in (home / ".docker" / "run" / "docker.sock", home / ".orbstack" / "run" / "docker.sock"):
                    if candidate.exists():
                        return f"unix://{candidate}", False, None
            return None, False, None

        if configured.startswith("/"):
            return f"unix://{configured}", False, None

        lower = configured.lower()
        if lower.startswith("unix://") or lower.startswith("http+unix://"):
            return configured, False, None
        if lower.startswith("npipe://") or lower.startswith("\\\\.\\pipe\\"):
            return configured, False, None
        if lower.startswith("ssh://"):
            return configured, True, None

        explicit_tls_verify = cls._parse_bool_option(cfg, "docker_tls_verify")
        tls_verify_opt = explicit_tls_verify if explicit_tls_verify is not None else cls._parse_bool_option(cfg, "docker_tls_verify", "DOCKER_TLS_VERIFY")
        tls_opt = cls._parse_bool_option(cfg, "docker_tls")
        has_explicit_cert_opts = any(
            bool(str(cfg.get(k) or "").strip())
            for k in ("docker_cert_path", "docker_ca_cert", "docker_client_cert", "docker_client_key")
        )

        if lower.startswith("tcp://"):
            use_tls = (
                tls_verify_opt is True
                or tls_opt is True
                or (has_explicit_cert_opts and tls_opt is not False and explicit_tls_verify is not False)
            )
            scheme = "https://" if use_tls else "http://"
            endpoint = scheme + configured[len("tcp://") :]
        elif lower.startswith("https://"):
            use_tls = True
            endpoint = configured
        elif lower.startswith("http://"):
            use_tls = False
            endpoint = configured
        else:
            use_tls = tls_verify_opt is True or tls_opt is True or has_explicit_cert_opts
            endpoint = configured

        if not use_tls:
            return endpoint, True, None

        verify_server = True if tls_verify_opt is None else tls_verify_opt

        explicit_ca = cls._resolve_opt_path(cfg, "docker_ca_cert", base_dir)
        if explicit_ca and not os.path.isfile(explicit_ca):
            raise SandboxError("PROVIDER_ERROR", f"Configured [sandboxes].docker_ca_cert file does not exist: '{explicit_ca}'.")

        explicit_cert = cls._resolve_opt_path(cfg, "docker_client_cert", base_dir)
        if explicit_cert and not os.path.isfile(explicit_cert):
            raise SandboxError("PROVIDER_ERROR", f"Configured [sandboxes].docker_client_cert file does not exist: '{explicit_cert}'.")

        explicit_key = cls._resolve_opt_path(cfg, "docker_client_key", base_dir)
        if explicit_key and not os.path.isfile(explicit_key):
            raise SandboxError("PROVIDER_ERROR", f"Configured [sandboxes].docker_client_key file does not exist: '{explicit_key}'.")

        has_explicit_cert_files = bool(explicit_ca or explicit_cert or explicit_key)

        explicit_cert_dir = cls._resolve_opt_path(cfg, "docker_cert_path", base_dir)
        if explicit_cert_dir and not os.path.isdir(explicit_cert_dir):
            raise SandboxError(
                "PROVIDER_ERROR",
                f"Configured [sandboxes].docker_cert_path directory does not exist: '{explicit_cert_dir}'.",
            )
        cert_dir_explicit = bool(explicit_cert_dir)
        cert_dir = explicit_cert_dir
        if not cert_dir and not has_explicit_cert_files:
            env_cert_dir = os.environ.get("DOCKER_CERT_PATH", "").strip()
            if env_cert_dir:
                if not os.path.isdir(env_cert_dir):
                    raise SandboxError(
                        "PROVIDER_ERROR",
                        f"Configured DOCKER_CERT_PATH directory does not exist: '{env_cert_dir}'.",
                    )
                cert_dir = env_cert_dir
                cert_dir_explicit = True
        if not cert_dir and not has_explicit_cert_files and verify_server:
            fallback = Path.home() / ".docker"
            if fallback.is_dir():
                cert_dir = str(fallback)

        ca_path = explicit_ca
        if not ca_path and cert_dir:
            cand = os.path.join(cert_dir, "ca.pem")
            if os.path.isfile(cand):
                ca_path = cand

        cert_path = explicit_cert
        if not cert_path and cert_dir:
            cand = os.path.join(cert_dir, "cert.pem")
            if os.path.isfile(cand):
                cert_path = cand

        key_path = explicit_key
        if not key_path and cert_dir:
            cand = os.path.join(cert_dir, "key.pem")
            if os.path.isfile(cand):
                key_path = cand

        if bool(cert_path) != bool(key_path):
            if cert_dir_explicit or explicit_cert or explicit_key:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    "Both docker_client_cert (cert.pem) and docker_client_key (key.pem) must be provided together for Docker mTLS.",
                )
            cert_path = None
            key_path = None

        tls_spec: dict[str, Any] = {
            "client_cert": (cert_path, key_path) if (cert_path and key_path) else None,
            "ca_cert": ca_path if verify_server else None,
            "verify": verify_server,
        }
        return endpoint, True, tls_spec

    @staticmethod
    def _resolve_base_url(cfg: dict[str, Any]) -> str | None:
        endpoint, _, _ = _DockerSdkClient._resolve_endpoint_and_tls(cfg)
        return endpoint

    @classmethod
    def _describe_endpoint(cls, cfg: dict[str, Any]) -> str:
        endpoint, _, _ = cls._resolve_endpoint_and_tls(cfg)
        return endpoint or cls._default_endpoint_description()

    def _get_client(self) -> Any:
        if self._client is not None:
            return self._client
        with self._lock:
            if self._client is not None:
                return self._client
            try:
                import docker  # type: ignore[import-not-found]
                from docker.tls import TLSConfig  # type: ignore[import-not-found]
            except ImportError as exc:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    "Docker sandbox backend requires the official 'docker' Python SDK. "
                    "Install it with: pip install 'autoorg-core[docker]' (or 'autoorg-core[sandboxes]').",
                ) from exc
            try:
                base_url = self._resolved_endpoint
                if base_url:
                    kwargs: dict[str, Any] = {"base_url": base_url, "timeout": 60}
                    if base_url.lower().startswith("ssh://"):
                        use_ssh_opt = self._parse_bool_option(self._cfg, "docker_use_ssh_client")
                        if use_ssh_opt is None:
                            try:
                                import paramiko  # type: ignore[import-not-found] # noqa: F401
                                use_ssh_opt = False
                            except ImportError:
                                use_ssh_opt = True
                        kwargs["use_ssh_client"] = use_ssh_opt
                    elif self._tls_spec is not None:
                        kwargs["tls"] = TLSConfig(
                            client_cert=self._tls_spec["client_cert"],
                            ca_cert=self._tls_spec["ca_cert"],
                            verify=self._tls_spec["verify"],
                        )
                    client = docker.DockerClient(**kwargs)
                else:
                    client = docker.from_env(timeout=60)
                # Bind per-thread request timeout on APIClient without mutating shared state across concurrent threads.
                tls = self._timeout_tls
                base_api_cls = type(client.api)

                class _ThreadLocalTimeoutApi(base_api_cls):  # type: ignore[valid-type, misc]
                    @property
                    def timeout(self) -> float:
                        override = getattr(tls, "timeout", None)
                        return float(override) if override is not None else float(self.__dict__.get("_default_timeout", 60.0))

                    @timeout.setter
                    def timeout(self, value: float) -> None:
                        self.__dict__["_default_timeout"] = value

                client.api.__dict__["_default_timeout"] = client.api.timeout
                client.api.__class__ = _ThreadLocalTimeoutApi
                self._client = client
                return self._client
            except SandboxError:
                raise
            except Exception as exc:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"Failed to connect to Docker Engine ({self.endpoint_description}): {exc}",
                ) from exc

    def _with_thread_timeout(self, timeout_sec: float):  # noqa: ANN202
        tls = self._timeout_tls

        class _TimeoutCtx:
            def __enter__(self) -> None:
                self._prev = getattr(tls, "timeout", None)
                tls.timeout = max(0.5, float(timeout_sec))

            def __exit__(self, *_: Any) -> None:
                if self._prev is None:
                    try:
                        delattr(tls, "timeout")
                    except AttributeError:
                        pass
                else:
                    tls.timeout = self._prev

        return _TimeoutCtx()

    @staticmethod
    def _is_timeout_error(exc: BaseException) -> bool:
        if isinstance(exc, (TimeoutError, socket.timeout)):
            return True
        name = type(exc).__name__.lower()
        msg = str(exc).lower()
        return "timeout" in name or "timed out" in msg

    def _is_not_found(self, exc: Exception) -> bool:
        try:
            from docker.errors import APIError, ImageNotFound, NotFound  # type: ignore[import-not-found]

            if isinstance(exc, (NotFound, ImageNotFound)):
                return True
            if isinstance(exc, APIError) and getattr(exc, "status_code", None) == 404:
                return True
        except ImportError:
            pass
        return getattr(exc, "status_code", None) == 404

    def inspect_container_running(self, container_name: str) -> tuple[bool, bool]:
        client = self._get_client()
        try:
            info = client.api.inspect_container(container_name)
            return True, bool((info.get("State") or {}).get("Running", False))
        except Exception as exc:
            if self._is_not_found(exc):
                return False, False
            raise SandboxError("PROVIDER_ERROR", f"Failed to inspect container '{container_name}': {exc}") from exc

    def start_container(self, container_name: str, timeout_sec: float = 30.0) -> tuple[bool, str]:
        client = self._get_client()
        try:
            client.api.start(container_name)
            return True, ""
        except Exception as exc:
            return False, str(exc)

    def stop_container(self, container_name: str, stop_timeout_sec: int = 5) -> None:
        client = self._get_client()
        try:
            client.api.stop(container_name, timeout=max(1, min(int(stop_timeout_sec), 60)))
        except Exception as exc:
            if not self._is_not_found(exc):
                raise SandboxError("PROVIDER_ERROR", f"Failed to stop container '{container_name}': {exc}") from exc

    def remove_container(self, container_name: str, force: bool = True) -> None:
        client = self._get_client()
        try:
            client.api.remove_container(container_name, force=force)
        except Exception as exc:
            if not self._is_not_found(exc):
                raise SandboxError("PROVIDER_ERROR", f"Failed to remove container '{container_name}': {exc}") from exc

    def volume_exists(self, volume_name: str) -> bool:
        client = self._get_client()
        try:
            client.api.inspect_volume(volume_name)
            return True
        except Exception as exc:
            if self._is_not_found(exc):
                return False
            raise SandboxError("PROVIDER_ERROR", f"Failed to inspect volume '{volume_name}': {exc}") from exc

    def create_volume(self, volume_name: str) -> None:
        client = self._get_client()
        try:
            client.api.create_volume(name=volume_name)
        except Exception as exc:
            raise SandboxError("PROVIDER_ERROR", f"Failed to create sandbox volume '{volume_name}': {exc}") from exc

    def remove_volume(self, volume_name: str, force: bool = True) -> None:
        client = self._get_client()
        try:
            client.api.remove_volume(volume_name, force=force)
        except Exception as exc:
            if not self._is_not_found(exc):
                raise SandboxError("PROVIDER_ERROR", f"Failed to remove volume '{volume_name}': {exc}") from exc

    def inspect_network(self, network_name: str) -> tuple[bool, bool, str | None]:
        client = self._get_client()
        try:
            info = client.api.inspect_network(network_name)
            configs = (info.get("IPAM") or {}).get("Config") or []
            gateway = next((str(config["Gateway"]) for config in configs if config.get("Gateway")), None)
            return True, bool(info.get("Internal", False)), gateway
        except Exception as exc:
            if self._is_not_found(exc):
                return False, False, None
            raise SandboxError("PROVIDER_ERROR", f"Failed to inspect network '{network_name}': {exc}") from exc

    def network_exists(self, network_name: str) -> bool:
        return self.inspect_network(network_name)[0]

    def create_internal_network(self, network_name: str) -> tuple[bool, str]:
        client = self._get_client()
        try:
            client.api.create_network(network_name, internal=True, check_duplicate=True)
            return True, ""
        except Exception as exc:
            return False, str(exc)

    def image_exists(self, image_ref: str) -> bool:
        client = self._get_client()
        try:
            client.api.inspect_image(image_ref)
            return True
        except Exception as exc:
            if self._is_not_found(exc):
                return False
            raise SandboxError("PROVIDER_ERROR", f"Failed to inspect image '{image_ref}': {exc}") from exc

    def pull_image(self, image_ref: str) -> None:
        client = self._get_client()
        try:
            with self._with_thread_timeout(300.0):
                if "@" in image_ref:
                    client.images.pull(image_ref)
                else:
                    repo, tag = _split_repo_tag(image_ref)
                    client.images.pull(repo, tag=tag or "latest")
        except Exception as exc:
            raise SandboxError("PROVIDER_ERROR", f"Failed to pull image '{image_ref}': {exc}") from exc

    def create_container(self, container_name: str, payload: dict[str, Any]) -> str:
        client = self._get_client()
        hc = payload.get("HostConfig") or {}
        host_config = None
        if hc:
            hc_kwargs: dict[str, Any] = {}
            if hc.get("Binds"):
                hc_kwargs["binds"] = hc["Binds"]
            if hc.get("CapDrop"):
                hc_kwargs["cap_drop"] = hc["CapDrop"]
            if hc.get("SecurityOpt"):
                hc_kwargs["security_opt"] = hc["SecurityOpt"]
            if hc.get("PidsLimit") is not None:
                hc_kwargs["pids_limit"] = hc["PidsLimit"]
            if hc.get("NanoCpus") is not None:
                hc_kwargs["nano_cpus"] = hc["NanoCpus"]
            if hc.get("Memory") is not None:
                hc_kwargs["mem_limit"] = hc["Memory"]
            if hc.get("NetworkMode"):
                hc_kwargs["network_mode"] = hc["NetworkMode"]
            if hc.get("ExtraHosts"):
                eh: dict[str, str] = {}
                for entry in hc["ExtraHosts"]:
                    if ":" in entry:
                        k, v = entry.split(":", 1)
                        eh[k] = v
                if eh:
                    hc_kwargs["extra_hosts"] = eh
            host_config = client.api.create_host_config(**hc_kwargs)

        create_kwargs: dict[str, Any] = {
            "image": payload["Image"],
            "command": payload.get("Cmd"),
            "name": container_name,
            "working_dir": payload.get("WorkingDir"),
            "environment": payload.get("Env"),
            "labels": payload.get("Labels"),
            "host_config": host_config,
        }
        try:
            res = client.api.create_container(**create_kwargs)
            return str(res.get("Id") or container_name)
        except Exception as exc:
            from docker.errors import ImageNotFound  # type: ignore[import-not-found]

            is_missing_image = isinstance(exc, ImageNotFound) or (
                self._is_not_found(exc) and "no such image" in str(exc).lower()
            )
            if not is_missing_image:
                raise SandboxError("PROVIDER_ERROR", f"Failed to create sandbox container '{container_name}': {exc}") from exc
            self.pull_image(str(payload["Image"]))
            try:
                res = client.api.create_container(**create_kwargs)
                return str(res.get("Id") or container_name)
            except Exception as retry_exc:
                raise SandboxError("PROVIDER_ERROR", f"Failed to create sandbox container '{container_name}': {retry_exc}") from retry_exc

    def wait_container(self, container_name: str, timeout_sec: float = 300.0) -> int:
        client = self._get_client()
        try:
            res = client.api.wait(container_name, timeout=timeout_sec)
            return int(res.get("StatusCode", 0))
        except Exception as exc:
            raise SandboxError("PROVIDER_ERROR", f"Failed to wait for container '{container_name}': {exc}") from exc

    def get_container_logs(self, container_name: str) -> tuple[str, str]:
        client = self._get_client()
        try:
            out = client.api.logs(container_name, stdout=True, stderr=False)
            err = client.api.logs(container_name, stdout=False, stderr=True)
            return (
                out.decode("utf-8", errors="replace") if isinstance(out, (bytes, bytearray)) else str(out),
                err.decode("utf-8", errors="replace") if isinstance(err, (bytes, bytearray)) else str(err),
            )
        except Exception as exc:
            raise SandboxError("PROVIDER_ERROR", f"Failed to read container logs '{container_name}': {exc}") from exc

    def commit_container(self, container_name: str, image_tag: str, timeout_sec: float = 60.0) -> tuple[bool, str]:
        client = self._get_client()
        repo, tag = _split_repo_tag(image_tag)
        try:
            client.api.commit(container_name, repository=repo, tag=tag or None)
            return True, ""
        except Exception as exc:
            return False, str(exc)

    def exec_raw(
        self,
        container_name: str,
        cmd: list[str],
        *,
        working_dir: str | None = None,
        env: list[str] | None = None,
        stdin_bytes: bytes | None = None,
        timeout_sec: int = 60,
    ) -> _DockerExecRawResult:
        from docker.utils.socket import frames_iter  # type: ignore[import-not-found]

        client = self._get_client()
        t0 = time.monotonic()
        clamped = max(1, min(int(timeout_sec), 600))
        deadline = t0 + clamped

        def _timeout_result() -> _DockerExecRawResult:
            return _DockerExecRawResult(-1, b"", f"Docker exec timed out after {clamped}s.", int((time.monotonic() - t0) * 1000), True)

        def _remaining() -> float:
            return deadline - time.monotonic()

        try:
            with self._with_thread_timeout(max(0.5, _remaining())):
                created = client.api.exec_create(
                    container_name,
                    cmd,
                    stdout=True,
                    stderr=True,
                    stdin=(stdin_bytes is not None),
                    tty=False,
                    workdir=working_dir,
                    environment=env,
                )
            exec_id = str(created["Id"])
        except Exception as exc:
            if self._is_timeout_error(exc) or _remaining() <= 0:
                return _timeout_result()
            raise SandboxError("PROVIDER_ERROR", f"Failed to create container exec: {exc}") from exc

        if _remaining() <= 0:
            return _timeout_result()

        stdout = bytearray()
        stderr = bytearray()
        timed_out_ev = threading.Event()
        if stdin_bytes is None:
            try:
                with self._with_thread_timeout(max(0.5, _remaining())):
                    cs = client.api.exec_start(exec_id, stream=True, demux=True)
            except Exception as exc:
                if self._is_timeout_error(exc) or _remaining() <= 0:
                    return _timeout_result()
                raise SandboxError("PROVIDER_ERROR", f"Failed to start container exec: {exc}") from exc

            resp_obj = getattr(cs, "_response", None)
            raw_obj = getattr(getattr(resp_obj, "raw", None), "_fp", None)
            raw_sock = getattr(getattr(raw_obj, "fp", None), "raw", None)
            raw_sock = getattr(raw_sock, "_sock", raw_sock)

            def _abort_stream() -> None:
                timed_out_ev.set()
                try:
                    if raw_sock is not None:
                        if hasattr(raw_sock, "shutdown"):
                            try:
                                raw_sock.shutdown(socket.SHUT_RDWR)
                            except OSError:
                                pass
                        raw_sock.close()
                except Exception:
                    pass
                try:
                    cs.close()
                except Exception:
                    pass

            rem = _remaining()
            if rem <= 0:
                _abort_stream()
                return _timeout_result()

            timer = threading.Timer(rem, _abort_stream)
            timer.daemon = True
            timer.start()
            try:
                for out_b, err_b in cs:
                    if out_b:
                        stdout.extend(out_b)
                    if err_b:
                        stderr.extend(err_b)
            except Exception as exc:
                if timed_out_ev.is_set() or self._is_timeout_error(exc):
                    return _timeout_result()
                raise SandboxError("PROVIDER_ERROR", f"Failed to run container exec: {exc}") from exc
            finally:
                timer.cancel()
                try:
                    cs.close()
                except Exception:
                    pass
            if timed_out_ev.is_set():
                return _timeout_result()
        else:
            try:
                with self._with_thread_timeout(max(0.5, _remaining())):
                    sock = client.api.exec_start(exec_id, socket=True, demux=False)
            except Exception as exc:
                if self._is_timeout_error(exc) or _remaining() <= 0:
                    return _timeout_result()
                raise SandboxError("PROVIDER_ERROR", f"Failed to start container exec: {exc}") from exc

            raw_sock = getattr(sock, "_sock", sock)

            def _abort_sock() -> None:
                timed_out_ev.set()
                try:
                    if hasattr(raw_sock, "shutdown"):
                        try:
                            raw_sock.shutdown(socket.SHUT_RDWR)
                        except OSError:
                            pass
                    sock.close()
                except Exception:
                    pass

            rem = _remaining()
            if rem <= 0:
                _abort_sock()
                return _timeout_result()

            timer = threading.Timer(rem, _abort_sock)
            timer.daemon = True
            timer.start()
            try:
                writer_err: list[BaseException] = []

                def _write_stdin() -> None:
                    try:
                        if stdin_bytes:
                            raw_sock.sendall(stdin_bytes)
                        if hasattr(raw_sock, "shutdown_write"):
                            raw_sock.shutdown_write()
                        elif hasattr(raw_sock, "shutdown"):
                            raw_sock.shutdown(socket.SHUT_WR)
                    except BaseException as exc:  # noqa: BLE001
                        writer_err.append(exc)

                writer_thread = threading.Thread(target=_write_stdin, daemon=True)
                writer_thread.start()

                for stream_type, chunk in frames_iter(sock, tty=False):
                    if stream_type == 2:
                        stderr.extend(chunk)
                    else:
                        stdout.extend(chunk)

                writer_thread.join(timeout=max(0.1, min(5.0, _remaining())))
                if timed_out_ev.is_set():
                    return _timeout_result()
                if writer_err and not stdout and not stderr:
                    raise SandboxError("PROVIDER_ERROR", f"Failed writing stdin to Docker exec: {writer_err[0]}")
            except Exception as exc:
                if timed_out_ev.is_set() or self._is_timeout_error(exc):
                    return _timeout_result()
                raise SandboxError("PROVIDER_ERROR", f"Failed to run container exec: {exc}") from exc
            finally:
                timer.cancel()
                try:
                    sock.close()
                except Exception:
                    pass

        exit_code = -1
        for attempt in range(50):
            rem = _remaining()
            if rem <= 0:
                return _timeout_result()
            try:
                with self._with_thread_timeout(max(0.5, min(rem, 15.0))):
                    info = client.api.exec_inspect(exec_id)
            except Exception as exc:
                if self._is_timeout_error(exc) or _remaining() <= 0:
                    return _timeout_result()
                raise SandboxError("PROVIDER_ERROR", f"Failed to inspect container exec: {exc}") from exc
            if not info.get("Running", False):
                ec = info.get("ExitCode")
                exit_code = int(ec) if ec is not None else 0
                break
            rem = _remaining()
            if rem <= 0:
                return _timeout_result()
            time.sleep(min(0.015 if attempt < 10 else 0.1, rem))

        return _DockerExecRawResult(
            exit_code=exit_code,
            stdout_bytes=bytes(stdout),
            stderr=stderr.decode("utf-8", errors="replace"),
            duration_ms=int((time.monotonic() - t0) * 1000),
            timed_out=False,
        )

    def close(self) -> None:
        with self._lock:
            if self._client is not None:
                try:
                    self._client.close()
                except Exception:
                    pass
                self._client = None


class _DockerSandboxProcess:
    def __init__(self, sock: Any, frames_iter_fn: Any) -> None:
        self._sock = sock
        self._raw = getattr(sock, "_sock", sock)
        self._frames_iter = frames_iter_fn
        self._lines: queue.Queue[str | None] = queue.Queue()
        self._write_lock = threading.Lock()
        self._exited = False
        self._reader = threading.Thread(target=self._pump_stdout, daemon=True)
        self._reader.start()

    def _pump_stdout(self) -> None:
        decoder = codecs.getincrementaldecoder("utf-8")(errors="replace")
        buf = ""
        try:
            for stream_type, chunk in self._frames_iter(self._sock, tty=False):
                if stream_type == 2:
                    continue
                buf += decoder.decode(chunk)
                while "\n" in buf:
                    line, buf = buf.split("\n", 1)
                    self._lines.put(line.rstrip("\r"))
            buf += decoder.decode(b"", final=True)
            if buf:
                self._lines.put(buf.rstrip("\r"))
        except Exception:
            pass
        finally:
            self._exited = True
            self._lines.put(None)

    @property
    def has_exited(self) -> bool:
        return self._exited

    def write_line(self, line: str, timeout_sec: float | None = None) -> None:
        if self._exited:
            raise RuntimeError("Docker sandbox process has already exited.")
        payload = (line + "\n").encode("utf-8")
        with self._write_lock:
            prev_timeout = None
            has_timeout_api = hasattr(self._raw, "settimeout") and hasattr(self._raw, "gettimeout")
            if has_timeout_api and timeout_sec is not None:
                try:
                    prev_timeout = self._raw.gettimeout()
                    self._raw.settimeout(max(0.05, float(timeout_sec)))
                except OSError:
                    has_timeout_api = False
            try:
                self._raw.sendall(payload)
            except (TimeoutError, socket.timeout) as exc:
                self.kill()
                raise TimeoutError(f"Timed out writing to Docker sandbox process stdin after {timeout_sec}s.") from exc
            finally:
                if has_timeout_api and timeout_sec is not None and not self._exited:
                    try:
                        self._raw.settimeout(prev_timeout)
                    except OSError:
                        pass

    def read_line(self, timeout_sec: float | None = None) -> str | None:
        try:
            return self._lines.get(timeout=timeout_sec)
        except queue.Empty as exc:
            raise TimeoutError(f"Timed out waiting for Docker sandbox process output after {timeout_sec}s.") from exc

    def kill(self) -> None:
        self._exited = True
        try:
            if hasattr(self._raw, "shutdown"):
                try:
                    self._raw.shutdown(socket.SHUT_RDWR)
                except OSError:
                    pass
            self._sock.close()
        except Exception:
            pass

    def close(self) -> None:
        self.kill()


class DockerSandbox(ShellSandbox):
    def __init__(
        self,
        provider: DockerSandboxProvider,
        profile_cfg: dict[str, Any],
        container_name: str,
        readonly_set: set[str],
        ro_mount_rels: set[str],
        lease: SandboxLeaseRef,
        hooks: SandboxRuntimeHooks | None,
    ) -> None:
        super().__init__(provider, profile_cfg, readonly_set, lease, hooks)
        self._container = container_name
        self._ro_mount_rels = ro_mount_rels

    def _run_file_command(self, command: str) -> SandboxExecResult:
        return self._provider._exec_text(self._container, ["sh", "-c", command], timeout_sec=30)

    def _run_write_command(self, target: str, data: bytes) -> SandboxExecResult:
        # Docker streams the content over stdin, so a write is not limited by the maximum argument length.
        return self._provider._exec_text(
            self._container, ["sh", "-c", jailed_write_cmd(self.workdir, target, "cat")], timeout_sec=30, stdin_bytes=data
        )

    def _on_workspace_changed(self) -> None:
        self._touch_lease()

    def _build_exec_env(self, extra_env: dict[str, str] | None) -> list[str]:
        """Build per-exec variables.

        The container already carries the profile environment; callers cannot override hook variables or pass a
        credential secret through.
        """
        hooks = self._hooks
        env: dict[str, str] = dict(hooks.container_env) if hooks is not None else {}
        effective_proxy = resolve_effective_external_proxy_url(self._provider._cfg, self._profile, hooks)
        if effective_proxy:
            for name in ("HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy"):
                env[name] = effective_proxy
        hook_keys = {name.lower() for name in env}
        env.update({k: v for k, v in (extra_env or {}).items() if k.lower() not in hook_keys})
        for name in credential_env_names(self._profile):
            env.pop(name, None)
        return [f"{k}={v}" for k, v in env.items()]

    def exec(
        self,
        command: str,
        working_directory: str | None = None,
        timeout_sec: int = 60,
        extra_env: dict[str, str] | None = None,
    ) -> SandboxExecResult:
        shell_cmd = (
            f'export PATH="${{AORG_TOOLS_PATH_PREFIX}}:$PATH"; {command}'
            if bool(self._profile.get("persist_user_toolchains", True))
            else command
        )
        res = self._provider._exec_text(
            self._container,
            ["sh", "-c", shell_cmd],
            working_dir=self._exec_dir(working_directory),
            env=self._build_exec_env(extra_env),
            timeout_sec=timeout_sec,
        )
        self._provider._record_audit(
            "exec",
            self.agent_name,
            self.thread_key,
            f"docker exec exit={res.exit_code} ({res.duration_ms}ms): {command[:120]}",
            {"exitCode": str(res.exit_code), "durationMs": str(res.duration_ms)},
        )
        self._touch_lease()
        return res

    def start_process(
        self,
        command: str,
        args: list[str] | None = None,
        *,
        working_directory: str | None = None,
        extra_env: dict[str, str] | None = None,
    ) -> _DockerSandboxProcess:
        from docker.utils.socket import frames_iter  # type: ignore[import-not-found]

        cmd: list[str] = []
        if bool(self._profile.get("persist_user_toolchains", True)):
            cmd.extend(["sh", "-c", 'export PATH="${AORG_TOOLS_PATH_PREFIX}:$PATH"; exec "$@"', "_"])
        cmd.append(str(command))
        if args:
            cmd.extend(str(a) for a in args)

        exec_dir = self._exec_dir(working_directory)
        client = self._provider._docker._get_client()
        try:
            created = client.api.exec_create(
                self._container,
                cmd,
                stdout=True,
                stderr=True,
                stdin=True,
                tty=False,
                workdir=exec_dir,
                environment=self._build_exec_env(extra_env) or None,
            )
            exec_id = created["Id"]
            sock = client.api.exec_start(exec_id, socket=True, demux=False)
        except Exception as exc:
            raise SandboxError("PROVIDER_ERROR", f"Failed to start interactive Docker sandbox process: {exc}") from exc

        self._provider._record_audit("exec", self.agent_name, self.thread_key, f"docker stdio process started: {command[:120]}")
        self._touch_lease()
        return _DockerSandboxProcess(sock, frames_iter)

    def export_workspace_tar_gz(self) -> bytes:
        # The mounted read-only seeds and the archive marker stay out of the archive.
        return self._provider._export_tar_gz(self._container, self.workdir, self._ro_mount_rels)

    def import_workspace_tar_gz(self, data: bytes) -> None:
        self._provider._import_tar_gz(self._container, self.workdir, data)

    def snapshot(self) -> SandboxLeaseRef:
        provider, lease = self._provider, self.current_lease
        if provider._archives_to_file_store:
            provider._write_archive_gen(self._container, self.workdir, provider._store_archive(lease, self.export_workspace_tar_gz()))

        snap_id = lease.snapshot_id
        if bool(provider._cfg.get("snapshot_on_idle", True)):
            tag = f"aorg-sbx-snap:{self.sandbox_id}-{datetime.now(timezone.utc).strftime('%Y%m%d%H%M%S')}"
            committed, _ = provider._docker.commit_container(self._container, tag, timeout_sec=60)
            if committed:
                snap_id = tag

        provider._save_snapshotted(lease, snap_id)
        archive_id = lease.workspace_archive_file_id
        provider._record_audit(
            "snapshot",
            self.agent_name,
            self.thread_key,
            f"Snapshotted Docker sandbox '{self._container}' -> image={snap_id or 'none'}, archive={archive_id or 'none'}.",
            {"snapshotId": snap_id or "", "archiveFileId": archive_id or ""},
        )
        return lease


def _volume_name(sandbox_id: str) -> str:
    return f"aorg-ws-{sandbox_id[len('aorg-sbx-'):]}"


class DockerSandboxProvider(SandboxProviderBase):
    backend_name = "docker"

    def __init__(self, sandboxes_cfg: dict[str, Any], **kwargs: Any) -> None:
        super().__init__(sandboxes_cfg, **kwargs)
        self._docker = _DockerSdkClient(sandboxes_cfg, base_dir=self._base_dir)
        self._is_remote_host = self._docker.is_remote
        self.backend_description = f"docker ({self._docker.endpoint_description})"
        self._build_lock = threading.Lock()

    def _exec_text(
        self,
        container_name: str,
        cmd: list[str],
        *,
        working_dir: str | None = None,
        env: list[str] | None = None,
        timeout_sec: int = 60,
        stdin_bytes: bytes | None = None,
    ) -> SandboxExecResult:
        return self._docker.exec_raw(
            container_name,
            cmd,
            working_dir=working_dir,
            env=env,
            stdin_bytes=stdin_bytes,
            timeout_sec=timeout_sec,
        ).to_text_result()

    def _image_exists(self, tag: str) -> bool:
        return self._docker.image_exists(tag)

    def _resolve_image_and_devcontainer(self, profile_cfg: dict[str, Any]) -> tuple[str, str | None]:
        image = profile_cfg.get("image")
        post_create = None
        dc = profile_cfg.get("devcontainer")
        if dc:
            dc_path = resolve_path(str(dc), self._base_dir)
            if dc_path.is_file():
                data = json.loads(dc_path.read_text(encoding="utf-8"))
                if not image and isinstance(data.get("image"), str):
                    image = data["image"]
                pc = data.get("postCreateCommand")
                if isinstance(pc, str):
                    post_create = pc
                elif isinstance(pc, list):
                    post_create = " ".join(str(x) for x in pc if x)
        return str(image or "python:3.12-slim").strip(), post_create

    def _ensure_profile_image(self, profile_cfg: dict[str, Any], profile_hash: str) -> str:
        base_img, post_create = self._resolve_image_and_devcontainer(profile_cfg)
        setup_script = profile_cfg.get("setup_script")
        if not setup_script and not post_create:
            return base_img
        cached_tag = f"aorg-sbx-profile:{profile_hash[:12]}"
        if self._image_exists(cached_tag):
            return cached_tag
        with self._build_lock:
            if self._image_exists(cached_tag):
                return cached_tag
            builder = f"aorg-sbx-bake-{profile_hash[:12]}-{uuid.uuid4().hex[:6]}"
            try:
                cmds: list[str] = []
                if post_create:
                    cmds.append(post_create)
                if setup_script:
                    sp = resolve_path(str(setup_script), self._base_dir)
                    cmds.append(sp.read_text(encoding="utf-8") if sp.is_file() else str(setup_script))
                b64 = base64.b64encode("\n".join(cmds).encode("utf-8")).decode("ascii")
                self._docker.create_container(
                    builder,
                    {"Image": base_img, "Cmd": ["sh", "-ec", f"echo '{b64}' | base64 -d | sh -e"]},
                )
                started, start_err = self._docker.start_container(builder, timeout_sec=30)
                if not started:
                    raise SandboxError("PROVIDER_ERROR", f"Failed to start sandbox profile builder container: {start_err}")
                status_code = self._docker.wait_container(builder, timeout_sec=300)
                if status_code != 0:
                    _, stderr = self._docker.get_container_logs(builder)
                    raise SandboxError("PROVIDER_ERROR", f"Failed to bake sandbox profile image (exit={status_code}): {stderr.strip()}")
                committed, commit_err = self._docker.commit_container(builder, cached_tag, timeout_sec=60)
                if not committed:
                    raise SandboxError("PROVIDER_ERROR", f"Failed to commit sandbox profile image: {commit_err}")
                return cached_tag
            finally:
                try:
                    self._docker.remove_container(builder, force=True)
                except Exception:
                    pass

    def _export_tar_gz(self, container: str, workdir: str, exclude_rels: set[str] | None = None) -> bytes:
        cmd = ["tar", "-czf", "-", "--exclude=./.aorg-archive-gen"]
        for rel in sorted(exclude_rels or ()):
            cmd.append(f"--exclude=./{rel}")
        cmd.extend(["-C", workdir, "."])
        res = self._docker.exec_raw(container, cmd, timeout_sec=120)
        if res.timed_out:
            raise SandboxError("EXEC_TIMEOUT", "tar export timed out.")
        if res.exit_code != 0:
            raise SandboxError("PROVIDER_ERROR", f"tar export failed: {res.stderr}")
        return res.stdout_bytes

    def _import_tar_gz(self, container: str, workdir: str, data: bytes) -> None:
        res = self._docker.exec_raw(container, ["tar", "-xzf", "-", "-C", workdir], stdin_bytes=data, timeout_sec=120)
        if res.timed_out:
            raise SandboxError("EXEC_TIMEOUT", "tar import timed out.")
        if res.exit_code != 0:
            raise SandboxError("PROVIDER_ERROR", f"tar import failed: {res.stderr}")

    @staticmethod
    def _load_ro_volumes_from_lease(lease: SandboxLeaseRef | None) -> set[str]:
        out: set[str] = set()
        if lease and lease.metadata.get("roVolumes"):
            try:
                out.update(json.loads(lease.metadata["roVolumes"]))
            except Exception:
                pass
        return out

    def _ensure_remote_ro_seed_volume(self, volume_name: str, host_dir: Path, image: str) -> None:
        if self._docker.volume_exists(volume_name):
            return
        self._docker.create_volume(volume_name)
        helper = f"aorg-sbx-roseed-{uuid.uuid4().hex[:10]}"
        try:
            self._docker.create_container(
                helper,
                {
                    "Image": image,
                    "Cmd": ["sh", "-c", 'trap "exit 0" TERM INT; while :; do sleep 3600 & wait $!; done'],
                    "HostConfig": {
                        "CapDrop": ["ALL"],
                        "SecurityOpt": ["no-new-privileges"],
                        "NetworkMode": "none",
                        "Binds": [f"{volume_name}:/aorg-seed"],
                    },
                },
            )
            started, err = self._docker.start_container(helper, timeout_sec=30)
            if not started:
                raise SandboxError("PROVIDER_ERROR", f"Failed to start readonly seed helper container: {err}")
            self._import_tar_gz(helper, "/aorg-seed", create_tar_gz_from_dir(host_dir))
        except Exception:
            try:
                self._docker.remove_volume(volume_name, force=True)
            except Exception:
                pass
            raise
        finally:
            try:
                self._docker.remove_container(helper, force=True)
            except Exception:
                pass

    def _resolve_ro_bind_mounts(
        self, profile_cfg: dict[str, Any], workdir: str, *, require_sources: bool = False
    ) -> list[tuple[Path, str, str]]:
        mounts: list[tuple[Path, str, str]] = []
        for sf in seed_entries(profile_cfg, readonly_only=True):
            if not sf.get("src"):
                continue
            sp = resolve_path(str(sf["src"]), self._base_dir)
            if not sp.exists():
                if require_sources:
                    raise seed_source_not_found(sf)
                continue
            dest_abs, dest_rel = resolve_jailed_posix_path(workdir, str(sf.get("dest", "/workspace")))
            if dest_rel == ".":
                continue
            mounts.append((sp, dest_abs, dest_rel))
        return mounts

    def _collect_ro_mount_rels(self, profile_cfg: dict[str, Any], workdir: str, readonly_set: set[str]) -> set[str]:
        rels: set[str] = set()
        for sp, _, dest_rel in self._resolve_ro_bind_mounts(profile_cfg, workdir):
            rels.add(dest_rel)
            readonly_set.add(dest_rel)
            if sp.is_dir():
                for item in sp.rglob("*"):
                    if item.is_file():
                        readonly_set.add(f"{dest_rel}/{item.relative_to(sp).as_posix()}")
        return rels

    def _read_archive_gen(self, container: str, workdir: str) -> str | None:
        r = self._exec_text(container, ["sh", "-c", 'cat "$1/.aorg-archive-gen" 2>/dev/null || true', "_", workdir.rstrip("/")], timeout_sec=10)
        v = r.stdout.strip()
        return v or None

    def _write_archive_gen(self, container: str, workdir: str, archive_id: str) -> None:
        self._exec_text(container, ["sh", "-c", 'printf "%s" "$2" > "$1/.aorg-archive-gen"', "_", workdir.rstrip("/"), archive_id], timeout_sec=10)

    def _clear_workspace_for_hydration(self, container: str, workdir: str, ro_mount_rels: set[str]) -> None:
        script = (
            'w="$1"; shift; for p in "$w"/* "$w"/.[!.]* "$w"/..?*; do '
            '[ -e "$p" ] || [ -L "$p" ] || continue; rel="${p#$w/}"; skip=0; '
            'for r in "$@"; do case "$rel" in "$r"|"$r"/*) skip=1 ;; esac; done; '
            '[ "$skip" -eq 0 ] && rm -rf "$p" 2>/dev/null || true; done'
        )
        self._exec_text(container, ["sh", "-c", script, "_", workdir.rstrip("/"), *sorted(ro_mount_rels)], timeout_sec=30)

    def _seed_files(self, container: str, workdir: str, profile_cfg: dict[str, Any], readonly_set: set[str]) -> None:
        with tempfile.TemporaryDirectory() as td:
            staging = Path(td).resolve()
            any_copied = False

            def on_copied(out: Path, seed: dict[str, Any]) -> None:
                nonlocal any_copied
                any_copied = True
                if seed.get("readonly", False):
                    readonly_set.add(out.relative_to(staging).as_posix())

            # Host readonly seeds are kernel-enforced via `:ro` mounts (bind mount locally, daemon-side named volume on remote hosts).
            staged = [sf for sf in seed_entries(profile_cfg) if not (sf.get("readonly", False) and sf.get("src"))]
            copy_seed_files(staged, workdir, staging, self._base_dir, self._file_store, on_copied)
            if any_copied:
                self._import_tar_gz(container, workdir, create_tar_gz_from_dir(staging))

    def _acquire_under_gate(
        self, agent_name: str, thread_key: str, profile_name: str, profile_cfg: dict[str, Any]
    ) -> tuple[DockerSandbox, SandboxLeaseRef, bool, bool]:
        profile_hash = compute_profile_hash(profile_cfg, self._base_dir)
        existing = self._lease_store.load(agent_name, thread_key)
        sandbox_id = existing.sandbox_id if existing is not None else compute_sandbox_id(self.backend_name, agent_name, thread_key, self._org_scope)
        container = sandbox_id
        volume = _volume_name(sandbox_id)
        workdir = str(profile_cfg.get("workdir") or "/workspace")

        created = existing is None
        hydrated = False
        migration_count = existing.migration_count if existing is not None else 0

        image = self._ensure_profile_image(profile_cfg, profile_hash)
        exists, running = self._docker.inspect_container_running(container)
        hooks, hooks_minted = self._reuse_or_mint_hooks(
            profile_cfg, agent_name, thread_key, profile_hash, sandbox_id, still_running=not created and exists and running
        )
        created_container = created_volume = False
        try:
            if exists and not running:
                started, _ = self._docker.start_container(container, timeout_sec=30)
                if not started:
                    self._docker.remove_container(container, force=True)
                    exists = False

            readonly_set = load_readonly_paths(existing)
            ro_mount_rels = self._collect_ro_mount_rels(profile_cfg, workdir, readonly_set)
            ro_volume_names = self._load_ro_volumes_from_lease(existing)
            vol_existed = False

            if not exists:
                vol_existed = self._docker.volume_exists(volume)
                if not vol_existed:
                    self._docker.create_volume(volume)
                    created_volume = True

                run_img = (
                    existing.snapshot_id
                    if (existing and existing.snapshot_id and self._image_exists(existing.snapshot_id))
                    else image
                )
                cpu = float(profile_cfg.get("cpu", 2.0))
                mem_mb = int(profile_cfg.get("memory_mb", 2048))
                egress = str(profile_cfg.get("egress", "deny_all")).strip().lower()

                binds = [f"{volume}:{workdir}"]
                ro_mounts = self._resolve_ro_bind_mounts(profile_cfg, workdir, require_sources=True)
                if not self._is_remote_host:
                    for host_src, dest_abs, _ in ro_mounts:
                        binds.append(f"{host_src}:{dest_abs}:ro")
                elif ro_mounts:
                    short_id = sandbox_id[len("aorg-sbx-") :]
                    for idx, (host_src, dest_abs, _) in enumerate(ro_mounts):
                        if not host_src.is_dir():
                            raise SandboxError(
                                "PROVIDER_ERROR",
                                f"Remote Docker hosts enforce readonly seed_files via daemon-side ':ro' named volumes, "
                                f"which require directory mount targets (got file '{host_src}' -> '{dest_abs}'). "
                                "Place readonly files inside a directory and mount that directory.",
                            )
                        seed_vol = f"aorg-ro-{short_id}-{idx}"
                        self._ensure_remote_ro_seed_volume(seed_vol, host_src, run_img)
                        ro_volume_names.add(seed_vol)
                        binds.append(f"{seed_vol}:{dest_abs}:ro")

                custom_network = str(self._cfg.get("docker_network") or "").strip()
                external_proxy_url = str(self._cfg.get("external_proxy_url") or "").strip()
                proxy_public_url = str(self._cfg.get("proxy_public_url") or "").strip()
                custom_proxy_host = str(self._cfg.get("proxy_host") or "").strip()
                has_custom_proxy_endpoint = bool(custom_proxy_host or proxy_public_url)
                egress_enforced = _DockerSdkClient._parse_bool_option(self._cfg, "egress_enforced") is True

                internal_network_gateway: str | None = None
                host_config: dict[str, Any] = {
                    "CapDrop": ["ALL"],
                    "SecurityOpt": ["no-new-privileges"],
                    "PidsLimit": 256,
                    "NanoCpus": int(round(cpu * 1_000_000_000)),
                    "Memory": int(mem_mb) * 1024 * 1024,
                    "Binds": binds,
                }
                if egress == "deny_all":
                    host_config["NetworkMode"] = "none"
                elif egress == "proxy_only":
                    if custom_network:
                        net_exists, net_internal, net_gateway = self._docker.inspect_network(custom_network)
                        if not net_exists:
                            raise SandboxError(
                                "PROVIDER_ERROR",
                                f"Configured [sandboxes].docker_network '{custom_network}' does not exist on Docker host ({self._docker.endpoint_description}).",
                            )
                        if not net_internal and not egress_enforced:
                            raise SandboxError(
                                "PROVIDER_ERROR",
                                f"Configured [sandboxes].docker_network '{custom_network}' is not an '--internal' Docker network and cannot enforce egress='proxy_only' without external network policy. "
                                "Use an internal network ('docker network create --internal ...'), or set [sandboxes].egress_enforced = true if external firewall/network policy enforces egress.",
                            )
                        host_config["NetworkMode"] = custom_network
                        if self._uses_local_linux_docker_host_gateway(hooks, custom_proxy_host) and net_internal:
                            internal_network_gateway = self._require_internal_network_gateway(custom_network, net_gateway)
                    elif self._is_remote_host and (external_proxy_url or (has_custom_proxy_endpoint and egress_enforced)):
                        # Remote Docker host routing to external_proxy_url or an operator-enforced proxy_host/proxy_public_url cannot use an --internal bridge.
                        pass
                    elif self._is_remote_host and has_custom_proxy_endpoint:
                        raise SandboxError(
                            "PROVIDER_ERROR",
                            f"Remote Docker host ({self._docker.endpoint_description}) with egress='proxy_only' and proxy_host/proxy_public_url='{custom_proxy_host or proxy_public_url}' cannot reach the proxy from an '--internal' bridge network. "
                            "Configure [sandboxes].docker_network with a route to the proxy, set [sandboxes].egress_enforced = true (when host firewall rules enforce egress), supply [sandboxes].external_proxy_url, or use egress='allow_all'.",
                        )
                    else:
                        network_name, network_gateway = self._ensure_internal_network_or_raise()
                        host_config["NetworkMode"] = network_name
                        if self._uses_local_linux_docker_host_gateway(hooks, custom_proxy_host):
                            internal_network_gateway = self._require_internal_network_gateway(network_name, network_gateway)
                elif custom_network:
                    net_exists, _, _ = self._docker.inspect_network(custom_network)
                    if not net_exists:
                        raise SandboxError(
                            "PROVIDER_ERROR",
                            f"Configured [sandboxes].docker_network '{custom_network}' does not exist on Docker host ({self._docker.endpoint_description}).",
                        )
                    host_config["NetworkMode"] = custom_network

                if hooks is not None and not custom_proxy_host and egress != "deny_all":
                    host_config["ExtraHosts"] = [
                        f"host.docker.internal:{internal_network_gateway}"
                        if internal_network_gateway is not None
                        else "host.docker.internal:host-gateway"
                    ]

                env_map: dict[str, str] = {}
                if bool(profile_cfg.get("persist_user_toolchains", True)):
                    for ek, ev in build_workspace_toolchain_env(workdir, is_windows=False).items():
                        env_map[ek] = ev

                secret_names = credential_env_names(profile_cfg)
                for ek, ev in (profile_cfg.get("env") or {}).items():
                    if str(ek) not in secret_names:
                        env_map[str(ek)] = str(ev)
                if hooks is not None:
                    for ek, ev in hooks.container_env.items():
                        env_map[ek] = ev
                effective_proxy = resolve_effective_external_proxy_url(self._cfg, profile_cfg, hooks)
                if effective_proxy:
                    for pk in ("HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy"):
                        env_map[pk] = effective_proxy

                env_list = [f"{ek}={ev}" for ek, ev in env_map.items()]

                create_payload = {
                    "Image": run_img,
                    "Cmd": ["sh", "-c", 'mkdir -p "$PWD" && trap "exit 0" TERM INT; while :; do sleep 3600 & wait $!; done'],
                    "WorkingDir": workdir,
                    "Env": env_list,
                    "Labels": {
                        "autoorg.sandbox": "true",
                        "autoorg.agent": agent_name,
                        "autoorg.thread": thread_key,
                        "autoorg.profile": profile_name,
                    },
                    "HostConfig": host_config,
                }
                self._docker.create_container(container, create_payload)
                created_container = True
                started_ok, start_err = self._docker.start_container(container, timeout_sec=60)
                if not started_ok:
                    raise SandboxError("PROVIDER_ERROR", f"Failed to start sandbox container: {start_err}")

            # A -> B -> A reconciliation: compare container's archive generation against the durable lease!
            archive_id = existing.workspace_archive_file_id if existing is not None and self._file_store is not None else None
            if existing is not None and archive_id and self._read_archive_gen(container, workdir) != archive_id:
                tar_gz = self._load_archive(existing)
                if tar_gz is not None:
                    self._clear_workspace_for_hydration(container, workdir, ro_mount_rels)
                    self._import_tar_gz(container, workdir, tar_gz)
                    self._write_archive_gen(container, workdir, archive_id)
                    hydrated = True
                    migration_count = self._count_migrations(existing)
                    self._record_audit(
                        "hydrate",
                        agent_name,
                        thread_key,
                        f"Hydrated Docker sandbox '{container}' from archive '{archive_id}' (migrations={migration_count}).",
                        {"archiveFileId": archive_id, "fromNode": existing.host_node},
                    )

            if not exists and (created or not vol_existed) and not hydrated and profile_cfg.get("seed_files"):
                self._seed_files(container, workdir, profile_cfg, readonly_set)

            provision_proxy_ca(
                hooks,
                f"Docker sandbox '{container}'",
                lambda cmd, timeout: self._exec_text(container, ["sh", "-c", cmd], working_dir=workdir, timeout_sec=timeout),
            )

            meta = {"container": container, "volume": volume, "image": image}
            store_readonly_paths(meta, readonly_set)
            if ro_volume_names:
                meta["roVolumes"] = json.dumps(sorted(ro_volume_names))

            lease = self._build_lease(
                agent_name, thread_key, profile_name, profile_hash, sandbox_id, existing, migration_count, meta
            )
            self._lease_store.save(lease)
            sbx = DockerSandbox(self, profile_cfg, container, readonly_set, ro_mount_rels, lease, hooks)
            self._activate(sbx)
            self._record_audit(
                "lifecycle",
                agent_name,
                thread_key,
                f"{'Created' if created else ('Hydrated' if hydrated else 'Reattached')} Docker sandbox '{container}'.",
                {"container": container, "image": image, "hydrated": str(hydrated)},
            )
            return sbx, lease, created, hydrated
        except Exception:
            if hooks_minted:
                revoke_quietly(hooks)
            # Seeding only runs for a new container or volume, so a leftover one would make the next acquire skip it.
            with suppress(Exception):
                if created_container:
                    self._docker.remove_container(container, force=True)
            with suppress(Exception):
                if created_volume:
                    self._docker.remove_volume(volume, force=True)
            raise

    def _uses_local_linux_docker_host_gateway(self, hooks: SandboxRuntimeHooks | None, custom_proxy_host: str) -> bool:
        return sys.platform == "linux" and not self._is_remote_host and hooks is not None and not custom_proxy_host

    @staticmethod
    def _require_internal_network_gateway(network_name: str, gateway: str | None) -> str:
        if gateway:
            return gateway
        raise SandboxError(
            "PROVIDER_ERROR",
            f"Docker internal network '{network_name}' has no gateway address; cannot route sandbox requests to the host proxy or identity broker.",
        )

    def _ensure_internal_network_or_raise(self) -> tuple[str, str | None]:
        net = "aorg-sbx-internal"
        exists, is_internal, gateway = self._docker.inspect_network(net)
        if exists:
            if not is_internal:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"Docker network '{net}' exists but is not internal; refusing to use it for egress='proxy_only'.",
                )
            return net, gateway
        _, err = self._docker.create_internal_network(net)
        exists, is_internal, gateway = self._docker.inspect_network(net)
        if exists:
            if not is_internal:
                raise SandboxError(
                    "PROVIDER_ERROR",
                    f"Docker network '{net}' exists but is not internal; refusing to use it for egress='proxy_only'.",
                )
            return net, gateway
        raise SandboxError(
            "PROVIDER_ERROR",
            f"Failed to create or inspect isolated Docker internal network '{net}'; refusing to fall back to default bridge for egress='proxy_only'. Detail: {err}",
        )

    def _destroy_backend(self, lease: SandboxLeaseRef, purge_workspace: bool) -> None:
        self._docker.remove_container(lease.sandbox_id, force=True)
        if purge_workspace:
            self._docker.remove_volume(lease.metadata.get("volume") or _volume_name(lease.sandbox_id), force=True)
            for ro_vol in self._load_ro_volumes_from_lease(lease):
                self._docker.remove_volume(ro_vol, force=True)

    def reap_idle(
        self,
        idle_ttl_sec: float,
        snapshot_on_idle: bool,
        is_turn_active: Callable[[str, str], bool] | None = None,
    ) -> int:
        return self._reap_local_handles(
            idle_ttl_sec,
            snapshot_on_idle,
            is_turn_active,
            lambda active: self._docker.stop_container(active.sandbox_id, stop_timeout_sec=5),
        )

    def close(self) -> None:
        super().close()
        self._docker.close()
