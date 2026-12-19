"""Unit tests for zero-dependency direct Docker Engine API, direct Kubernetes API (REST + WebSocket),
and local_dir missing-shell handling in autoorg-core (full parity with .NET AutoOrg.Runtime)."""
from __future__ import annotations

import base64
import hashlib
import json
import os
from pathlib import Path
import socket
import struct
import threading
import tempfile
from urllib.parse import parse_qs, unquote, urlparse
import uuid

import pytest

from autoorg_core.sandbox import SandboxError
from autoorg_core.sandbox_cloud import _KubernetesSdkClient
from autoorg_core.sandbox_local import LocalDirSandboxProvider
from autoorg_core.sandbox_manager import AgentSandboxManager
from autoorg_core.thread_store import InMemoryThreadStore


def _encode_docker_frame(stream_type: int, payload: bytes) -> bytes:
    return struct.pack(">BxxxI", stream_type, len(payload)) + payload


def _read_raw_http_request(conn: socket.socket) -> tuple[str, str, dict[str, str], bytes, bytes]:
    buf = bytearray()
    while b"\r\n\r\n" not in buf:
        chunk = conn.recv(4096)
        if not chunk:
            raise EOFError()
        buf.extend(chunk)
    idx = buf.index(b"\r\n\r\n")
    head = bytes(buf[:idx]).decode("ascii", errors="replace").split("\r\n")
    method, target, *_ = head[0].split(" ", 2)
    headers: dict[str, str] = {}
    for line in head[1:]:
        if ":" in line:
            k, v = line.split(":", 1)
            headers[k.strip().lower()] = v.strip()
    cl = int(headers.get("content-length", "0"))
    rest = bytearray(buf[idx + 4 :])
    while len(rest) < cl:
        chunk = conn.recv(4096)
        if not chunk:
            break
        rest.extend(chunk)
    return method, target, headers, bytes(rest[:cl]), bytes(rest[cl:])


def _send_ws_server_frame(conn: socket.socket, opcode: int, payload: bytes) -> None:
    hdr = bytearray([0x80 | (opcode & 0x0F)])
    n = len(payload)
    if n < 126:
        hdr.append(n)
    elif n < 65536:
        hdr.append(126)
        hdr.extend(struct.pack("!H", n))
    else:
        hdr.append(127)
        hdr.extend(struct.pack("!Q", n))
    conn.sendall(bytes(hdr) + payload)


@pytest.mark.skipif(os.name == "nt", reason="Unix domain socket mock server runs on POSIX")
def test_docker_engine_client_unix_socket_full_lifecycle(tmp_path: Path) -> None:
    pytest.importorskip("docker")
    sock_path = os.path.join(tempfile.gettempdir(), f"aorg-py-d-{uuid.uuid4().hex[:8]}.sock")
    setup_script = tmp_path / "setup.sh"
    setup_script.write_text("echo bake-ok\n", encoding="utf-8")

    pulled: list[str] = []
    committed: list[str] = []
    stdin_chunks: list[bytes] = []
    created_nets: list[str] = []
    deleted_containers: list[str] = []
    deleted_volumes: list[str] = []
    images: set[str] = set()
    containers: dict[str, bool] = {}
    volumes: set[str] = set()
    networks: set[str] = set()
    exec_cmds: dict[str, tuple[list[str], bool]] = {}
    exec_exit: dict[str, int] = {}
    exec_seq = 0
    stop_ev = threading.Event()

    srv = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    if os.path.exists(sock_path):
        os.unlink(sock_path)
    srv.bind(sock_path)
    srv.listen(32)
    srv.settimeout(0.2)

    def _send_json(conn: socket.socket, status: int, obj: object) -> None:
        raw = json.dumps(obj).encode("utf-8")
        conn.sendall(
            f"HTTP/1.1 {status} OK\r\nContent-Type: application/json\r\nContent-Length: {len(raw)}\r\nConnection: close\r\n\r\n".encode("ascii")
            + raw
        )

    def _send_empty(conn: socket.socket, status: int) -> None:
        conn.sendall(f"HTTP/1.1 {status} No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".encode("ascii"))

    def _handle(conn: socket.socket) -> None:
        nonlocal exec_seq
        with conn:
            try:
                method, target, _hdrs, body, leftover = _read_raw_http_request(conn)
            except EOFError:
                return
            parsed = urlparse(target)
            path = parsed.path
            if path.startswith("/v") and len(path) > 3 and path[2].isdigit():
                slash = path.find("/", 2)
                if slash > 0:
                    path = path[slash:]
            qs = {k: v[0] for k, v in parse_qs(parsed.query).items()}

            if method == "GET" and path == "/version":
                _send_json(conn, 200, {"Version": "27.0.0", "ApiVersion": "1.45"})
            elif method == "GET" and path.startswith("/images/") and path.endswith("/json"):
                img = unquote(path[len("/images/") : -len("/json")])
                if img in images:
                    _send_json(conn, 200, {"Id": "sha256:abc"})
                else:
                    _send_json(conn, 404, {"message": "No such image"})
            elif method == "POST" and path == "/images/create":
                full = f"{qs['fromImage']}:{qs['tag']}" if "tag" in qs else qs["fromImage"]
                pulled.append(full)
                images.add(full)
                raw = b'{"status":"Pull complete"}\n'
                conn.sendall(f"HTTP/1.1 200 OK\r\nContent-Length: {len(raw)}\r\nConnection: close\r\n\r\n".encode("ascii") + raw)
            elif method == "GET" and path.startswith("/containers/") and path.endswith("/json"):
                name = unquote(path[len("/containers/") : -len("/json")])
                if name in containers:
                    _send_json(conn, 200, {"Id": name, "State": {"Running": containers[name]}})
                else:
                    _send_json(conn, 404, {"message": "No such container"})
            elif method == "POST" and path == "/containers/create":
                name = qs.get("name", "c1")
                spec = json.loads(body.decode("utf-8"))
                if spec["Image"] not in images:
                    _send_json(conn, 404, {"message": "No such image"})
                    return
                containers[name] = False
                _send_json(conn, 201, {"Id": name})
            elif method == "POST" and path.startswith("/containers/") and path.endswith("/start"):
                name = unquote(path[len("/containers/") : -len("/start")])
                containers[name] = True
                _send_empty(conn, 204)
            elif method == "POST" and path.startswith("/containers/") and path.endswith("/wait"):
                _send_json(conn, 200, {"StatusCode": 0})
            elif method == "POST" and path.startswith("/containers/") and path.endswith("/stop"):
                name = unquote(path[len("/containers/") : -len("/stop")])
                containers[name] = False
                _send_empty(conn, 204)
            elif method == "DELETE" and path.startswith("/containers/"):
                name = unquote(path[len("/containers/") :])
                containers.pop(name, None)
                deleted_containers.append(name)
                _send_empty(conn, 204)
            elif method == "GET" and path.startswith("/volumes/"):
                vol = unquote(path[len("/volumes/") :])
                if vol in volumes:
                    _send_json(conn, 200, {"Name": vol})
                else:
                    _send_json(conn, 404, {"message": "No such volume"})
            elif method == "POST" and path == "/volumes/create":
                vol = json.loads(body.decode("utf-8"))["Name"]
                volumes.add(vol)
                _send_json(conn, 201, {"Name": vol})
            elif method == "DELETE" and path.startswith("/volumes/"):
                vol = unquote(path[len("/volumes/") :])
                volumes.discard(vol)
                deleted_volumes.append(vol)
                _send_empty(conn, 204)
            elif method == "GET" and path.startswith("/networks/"):
                net = unquote(path[len("/networks/") :])
                if net in networks:
                    _send_json(conn, 200, {"Name": net})
                else:
                    _send_json(conn, 404, {"message": "No such network"})
            elif method == "POST" and path == "/networks/create":
                obj = json.loads(body.decode("utf-8"))
                assert obj["Internal"] is True
                networks.add(obj["Name"])
                created_nets.append(obj["Name"])
                _send_json(conn, 201, {"Id": "net-1"})
            elif method == "POST" and path == "/commit":
                tag = f"{qs['repo']}:{qs['tag']}"
                images.add(tag)
                committed.append(tag)
                _send_json(conn, 201, {"Id": "sha256:committed"})
            elif method == "POST" and path.startswith("/containers/") and path.endswith("/exec"):
                exec_seq += 1
                eid = f"exec-{exec_seq}"
                obj = json.loads(body.decode("utf-8"))
                exec_cmds[eid] = (list(obj["Cmd"]), bool(obj.get("AttachStdin", False)))
                _send_json(conn, 201, {"Id": eid})
            elif method == "POST" and path.startswith("/exec/") and path.endswith("/start"):
                eid = unquote(path[len("/exec/") : -len("/start")])
                cmd, attach_stdin = exec_cmds[eid]
                if attach_stdin:
                    conn.sendall(
                        b"HTTP/1.1 101 UPGRADED\r\nContent-Type: application/vnd.docker.raw-stream\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n"
                    )
                    in_data = bytearray(leftover)
                    while True:
                        c = conn.recv(4096)
                        if not c:
                            break
                        in_data.extend(c)
                    stdin_chunks.append(bytes(in_data))
                    exec_exit[eid] = 0
                else:
                    frames = b""
                    if len(cmd) >= 3 and "echo hello" in cmd[2]:
                        frames = _encode_docker_frame(1, b"hello-from-py-api\n") + _encode_docker_frame(2, b"warn-py\n")
                        exec_exit[eid] = 0
                    elif len(cmd) >= 3 and "fail-cmd" in cmd[2]:
                        frames = _encode_docker_frame(2, b"boom-py\n")
                        exec_exit[eid] = 7
                    else:
                        exec_exit[eid] = 0
                    conn.sendall(
                        b"HTTP/1.1 101 UPGRADED\r\nContent-Type: application/vnd.docker.multiplexed-stream\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n"
                    )
                    if frames:
                        import time as _t
                        _t.sleep(0.02)
                        conn.sendall(frames)
            elif method == "GET" and path.startswith("/exec/") and path.endswith("/json"):
                eid = unquote(path[len("/exec/") : -len("/json")])
                _send_json(conn, 200, {"Running": False, "ExitCode": exec_exit.get(eid, 0)})
            else:
                _send_json(conn, 404, {"message": f"unhandled {method} {path}"})

    def _serve() -> None:
        while not stop_ev.is_set():
            try:
                conn, _ = srv.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            threading.Thread(target=_handle, args=(conn,), daemon=True).start()

    t = threading.Thread(target=_serve, daemon=True)
    t.start()

    profile = {
        "image": "python:3.12-alpine",
        "setup_script": str(setup_script),
        "egress": "proxy_only",
        "allowed_hosts": ["pypi.org"],
    }
    cfg = {
        "backend": "docker",
        "docker_host": f"unix://{sock_path}",
        "snapshot_on_idle": True,
        "workspace_archive": "none",
        "profiles": {"api-test": profile},
    }
    mgr = AgentSandboxManager(cfg, base_dir=tmp_path, threads=InMemoryThreadStore(), file_store=None, host_node="py-api")
    try:
        assert sock_path in mgr.provider.backend_description
        sbx, lease, created, _ = mgr.acquire("ApiCoder", "t-1", "api-test", profile)
        assert created
        assert "python:3.12-alpine" in pulled
        assert any(tag.startswith("aorg-sbx-profile:") for tag in committed)
        assert "aorg-sbx-internal" in created_nets

        ok = sbx.exec("echo hello")
        assert ok.exit_code == 0 and ok.stdout == "hello-from-py-api\n" and ok.stderr == "warn-py\n"

        fail = sbx.exec("fail-cmd")
        assert fail.exit_code == 7 and fail.stderr == "boom-py\n"

        payload = b"written-over-py-unix-socket-hijack"
        sbx.write_file_bytes("note.txt", payload)
        assert payload in stdin_chunks

        snap = sbx.snapshot()
        assert snap.snapshot_id and snap.snapshot_id.startswith("aorg-sbx-snap:")

        mgr.destroy("ApiCoder", "t-1", purge_workspace=True)
        assert lease.sandbox_id in deleted_containers
        assert lease.metadata["volume"] in deleted_volumes
    finally:
        mgr.close()
        stop_ev.set()
        srv.close()
        t.join(timeout=2)
        if os.path.exists(sock_path):
            os.unlink(sock_path)


def test_k8s_agent_sandbox_direct_api_and_websocket_exec() -> None:
    pytest.importorskip("kubernetes")
    claims: dict[str, int] = {}
    observed_warm_pools: dict[str, str] = {}
    patch_calls = 0
    delete_calls = 0
    observed_auth: list[str] = []
    stop_ev = threading.Event()

    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(("127.0.0.1", 0))
    port = srv.getsockname()[1]
    srv.listen(32)
    srv.settimeout(0.2)

    def _send_json(conn: socket.socket, status: int, obj: object) -> None:
        raw = json.dumps(obj).encode("utf-8")
        conn.sendall(
            f"HTTP/1.1 {status} OK\r\nContent-Type: application/json\r\nContent-Length: {len(raw)}\r\nConnection: close\r\n\r\n".encode("ascii")
            + raw
        )

    def _handle(conn: socket.socket) -> None:
        nonlocal patch_calls, delete_calls
        with conn:
            try:
                method, target, hdrs, body, _leftover = _read_raw_http_request(conn)
            except EOFError:
                return
            observed_auth.append(hdrs.get("authorization", ""))
            parsed = urlparse(target)
            path = parsed.path
            qs = parse_qs(parsed.query)

            claim_prefix = "/apis/extensions.agents.x-k8s.io/v1beta1/namespaces/sbx-ns/sandboxclaims"
            if method == "GET" and path.startswith(claim_prefix + "/"):
                name = unquote(path[len(claim_prefix) + 1 :])
                if name not in claims:
                    _send_json(conn, 404, {"message": "not found"})
                    return
                claims[name] += 1
                ready = claims[name] >= 2
                _send_json(
                    conn,
                    200,
                    {
                        "apiVersion": "extensions.agents.x-k8s.io/v1beta1",
                        "kind": "SandboxClaim",
                        "metadata": {"name": name, "namespace": "sbx-ns"},
                        "status": {
                            "sandbox": {"name": "warm-sbx-7"} if ready else None,
                            "conditions": [{"type": "Ready", "status": "True" if ready else "False", "reason": "Bound" if ready else "Provisioning"}],
                        },
                    },
                )
            elif method == "POST" and path == claim_prefix:
                obj = json.loads(body.decode("utf-8"))
                name = obj["metadata"]["name"]
                wp = ((obj.get("spec") or {}).get("warmPoolRef") or {}).get("name")
                if isinstance(wp, str):
                    observed_warm_pools[name] = wp
                claims[name] = 0
                _send_json(conn, 201, {"metadata": {"name": name}})
            elif method == "PATCH" and path.startswith(claim_prefix + "/"):
                assert "application/merge-patch+json" in hdrs.get("content-type", "")
                patch_calls += 1
                _send_json(conn, 200, {"metadata": {"name": unquote(path[len(claim_prefix) + 1 :])}})
            elif method == "DELETE" and path.startswith(claim_prefix + "/"):
                delete_calls += 1
                claims.pop(unquote(path[len(claim_prefix) + 1 :]), None)
                _send_json(conn, 200, {"status": "Success"})
            elif method == "GET" and path == "/api/v1/namespaces/sbx-ns/pods":
                assert qs.get("labelSelector") == ["agents.x-k8s.io/sandbox-name=warm-sbx-7"]
                _send_json(conn, 200, {"items": [{"metadata": {"name": "warm-pod-7"}, "status": {"phase": "Running"}}]})
            elif method == "GET" and path == "/api/v1/namespaces/sbx-ns/pods/warm-pod-7/exec":
                assert hdrs.get("authorization") == "Bearer py-k8s-token"
                assert "v4.channel.k8s.io" in hdrs.get("sec-websocket-protocol", "")
                key = hdrs["sec-websocket-key"]
                accept = base64.b64encode(hashlib.sha1((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode("ascii")).digest()).decode("ascii")
                conn.sendall(
                    (
                        "HTTP/1.1 101 Switching Protocols\r\n"
                        "Upgrade: websocket\r\n"
                        "Connection: Upgrade\r\n"
                        f"Sec-WebSocket-Accept: {accept}\r\n"
                        "Sec-WebSocket-Protocol: v4.channel.k8s.io\r\n\r\n"
                    ).encode("ascii")
                )
                cmds = qs.get("command", [])
                full_cmd = cmds[-1] if cmds else ""
                if "exit42" in full_cmd:
                    _send_ws_server_frame(conn, 0x2, b"\x02err-from-py-pod\n")
                    _send_ws_server_frame(
                        conn,
                        0x2,
                        b'\x03{"status":"Failure","reason":"NonZeroExitCode","details":{"causes":[{"reason":"ExitCode","message":"42"}]}}',
                    )
                else:
                    _send_ws_server_frame(conn, 0x2, b"\x01hello-from-py-k8s-ws\n")
                    _send_ws_server_frame(conn, 0x2, b'\x03{"status":"Success"}')
                _send_ws_server_frame(conn, 0x8, struct.pack("!H", 1000))
            else:
                _send_json(conn, 404, {"message": f"unhandled {method} {path}"})

    def _serve() -> None:
        while not stop_ev.is_set():
            try:
                conn, _ = srv.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            threading.Thread(target=_handle, args=(conn,), daemon=True).start()

    t = threading.Thread(target=_serve, daemon=True)
    t.start()

    profile = {"egress": "allow_all"}
    cfg = {
        "backend": "k8s_agent_sandbox",
        "namespace": "sbx-ns",
        "template": "warm-tpl",
        "kube_api_server": f"http://127.0.0.1:{port}",
        "kube_token": "py-k8s-token",
        "profiles": {"k8s-dev": profile},
    }
    mgr = AgentSandboxManager(cfg, base_dir=None, threads=InMemoryThreadStore(), file_store=None, host_node="py-k8s")
    try:
        sbx, lease, created, _ = mgr.acquire("K8sCoder", "t-k8s", "k8s-dev", profile)
        assert created
        assert observed_warm_pools[lease.metadata["claimName"]] == "warm-tpl"
        assert lease.metadata["sandboxName"] == "warm-sbx-7"
        assert lease.metadata["podName"] == "warm-pod-7"
        assert "Bearer py-k8s-token" in observed_auth

        # Blank warm_pool falls back to default template; explicit warm_pool and per-profile k8s_warm_pool override it.
        default_mgr = AgentSandboxManager(
            {
                "backend": "k8s_agent_sandbox",
                "namespace": "sbx-ns",
                "warm_pool": "   ",
                "kube_api_server": f"http://127.0.0.1:{port}",
                "kube_token": "py-k8s-token",
                "profiles": {"k8s-dev": profile},
            },
            base_dir=None,
            threads=InMemoryThreadStore(),
            file_store=None,
            host_node="py-k8s",
        )
        try:
            _, def_lease, _, _ = default_mgr.acquire("K8sCoder", "t-default", "k8s-dev", profile)
            assert observed_warm_pools[def_lease.metadata["claimName"]] == "aorg-agent-sandbox"
        finally:
            default_mgr.close()

        override_profile = {"egress": "allow_all", "k8s_warm_pool": "profile-pool"}
        pool_mgr = AgentSandboxManager(
            {
                "backend": "k8s_agent_sandbox",
                "namespace": "sbx-ns",
                "template": "warm-tpl",
                "warm_pool": "explicit-pool",
                "kube_api_server": f"http://127.0.0.1:{port}",
                "kube_token": "py-k8s-token",
                "profiles": {"k8s-dev": profile, "k8s-override": override_profile},
            },
            base_dir=None,
            threads=InMemoryThreadStore(),
            file_store=None,
            host_node="py-k8s",
        )
        try:
            _, exp_lease, _, _ = pool_mgr.acquire("K8sCoder", "t-explicit", "k8s-dev", profile)
            assert observed_warm_pools[exp_lease.metadata["claimName"]] == "explicit-pool"
            _, prof_lease, _, _ = pool_mgr.acquire("K8sCoder", "t-profile", "k8s-override", override_profile)
            assert observed_warm_pools[prof_lease.metadata["claimName"]] == "profile-pool"
        finally:
            pool_mgr.close()

        ok = sbx.exec("echo hi")
        assert ok.exit_code == 0 and ok.stdout == "hello-from-py-k8s-ws\n"

        fail = sbx.exec("exit42")
        assert fail.exit_code == 42 and fail.stderr == "err-from-py-pod\n"

        # Verify concurrent exec calls do not corrupt the shared REST ApiClient
        results: list[int] = []
        errs: list[BaseException] = []

        def _worker(cmd: str) -> None:
            try:
                results.append(sbx.exec(cmd).exit_code)
            except BaseException as exc:  # noqa: BLE001
                errs.append(exc)

        workers = [threading.Thread(target=_worker, args=("echo hi" if i % 2 == 0 else "exit42",)) for i in range(4)]
        for w in workers:
            w.start()
        for w in workers:
            w.join(timeout=10)
        assert not errs, errs
        assert sorted(results) == [0, 0, 42, 42]

        _, _, created2, _ = mgr.acquire("K8sCoder", "t-k8s", "k8s-dev", profile)
        assert not created2 and patch_calls >= 1

        mgr.destroy("K8sCoder", "t-k8s", purge_workspace=True)
        assert delete_calls == 1
    finally:
        mgr.close()
        stop_ev.set()
        srv.close()
        t.join(timeout=2)


def test_k8s_config_resolution_kubeconfig_and_explicit_server(tmp_path: Path) -> None:
    pytest.importorskip("kubernetes")
    yaml_kc = tmp_path / "kubeconfig.yaml"
    yaml_kc.write_text(
        """
apiVersion: v1
kind: Config
current-context: dev-ctx
clusters:
- cluster:
    server: https://dev.k8s.local:6443
    insecure-skip-tls-verify: true
  name: dev-cluster
- name: prod-cluster
  cluster:
    server: https://prod.k8s.local:6443
contexts:
- context:
    cluster: dev-cluster
    user: dev-user
    namespace: dev-ns
  name: dev-ctx
- name: prod-ctx
  context:
    cluster: prod-cluster
    user: prod-user
    namespace: prod-ns
users:
- user:
    token: yaml-dev-token
  name: dev-user
- name: prod-user
  user:
    token: yaml-prod-token
""",
        encoding="utf-8",
    )
    dev_client = _KubernetesSdkClient({"kubeconfig": str(yaml_kc)})
    try:
        assert dev_client._api_client.configuration.host.rstrip("/") == "https://dev.k8s.local:6443"
        assert dev_client.default_namespace == "dev-ns"
    finally:
        dev_client.close()

    prod_client = _KubernetesSdkClient({"kubeconfig": str(yaml_kc), "kube_context": "prod-ctx"})
    try:
        assert prod_client._api_client.configuration.host.rstrip("/") == "https://prod.k8s.local:6443"
        assert prod_client.default_namespace == "prod-ns"
    finally:
        prod_client.close()

    tok_file = tmp_path / "sa-token"
    tok_file.write_text("file-token-xyz\n", encoding="utf-8")
    explicit_client = _KubernetesSdkClient(
        {
            "kube_api_server": "https://custom.k8s.local:6443",
            "kube_token_file": str(tok_file),
            "namespace": "custom-ns",
        }
    )
    try:
        assert explicit_client._api_client.configuration.host.rstrip("/") == "https://custom.k8s.local:6443"
        assert explicit_client.default_namespace == "custom-ns"
        assert explicit_client._api_client.configuration.get_api_key_with_prefix("authorization") == "Bearer file-token-xyz"
        # Rotate token file and confirm refresh_api_key_hook picks up the rotated token
        tok_file.write_text("rotated-token-abc\n", encoding="utf-8")
        assert explicit_client._api_client.configuration.get_api_key_with_prefix("authorization") == "Bearer rotated-token-abc"
    finally:
        explicit_client.close()


@pytest.mark.skipif(os.name == "nt", reason="POSIX /bin/sh check runs on Unix")
def test_local_dir_missing_posix_shell_explicit_error_while_file_tools_work(tmp_path: Path) -> None:
    profile = {"egress": "allow_all"}
    cfg = {"backend": "local_dir", "root_dir": str(tmp_path), "profiles": {"dev": profile}}
    mgr = AgentSandboxManager(cfg, base_dir=tmp_path, threads=InMemoryThreadStore(), file_store=None)
    try:
        assert isinstance(mgr.provider, LocalDirSandboxProvider)
        mgr.provider._posix_shell = "/nonexistent/chiseled/bin/sh"

        sbx, _, _, _ = mgr.acquire("Coder", "t-chiseled", "dev", profile)

        # File tools remain fully functional without a shell
        sbx.write_file_text("hello.txt", "world")
        assert sbx.read_file_text("hello.txt") == "world"
        assert any(e.path == "hello.txt" for e in sbx.list_files("."))
        assert sbx.edit_file("hello.txt", "world", "chiseled")
        assert sbx.read_file_text("hello.txt") == "chiseled"

        # sandbox_exec raises explicit PROVIDER_ERROR
        with pytest.raises(SandboxError) as exc:
            sbx.exec("echo hi")
        assert exc.value.code == "PROVIDER_ERROR"
        msg = str(exc.value).lower()
        assert "/nonexistent/chiseled/bin/sh" in msg
        assert "local development only" in msg
        assert "docker" in msg and "k8s_agent_sandbox" in msg
    finally:
        mgr.close()
