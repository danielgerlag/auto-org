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
import sys
import threading
import tempfile
import time
from urllib.parse import parse_qs, unquote, urlparse
import uuid

import pytest

from autoorg_core.sandbox import SandboxError, compute_sandbox_id
from autoorg_core.sandbox_cloud import KubernetesOptions, _KubernetesSdkClient
from autoorg_core.sandbox_local import LocalDirSandboxProvider
from autoorg_core.sandbox_manager import AgentSandboxManager
from autoorg_core.thread_store import InMemoryThreadStore

from sandbox_tables import sandbox_binding, sandbox_profile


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
    container_create_payloads: list[dict] = []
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
                container_create_payloads.append(spec)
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
                    _send_json(
                        conn,
                        200,
                        {"Name": net, "Internal": True, "IPAM": {"Config": [{"Gateway": "172.30.0.1"}]}},
                    )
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
    mgr = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=InMemoryThreadStore(), file_store=None, host_node="py-api")
    try:
        assert sock_path in mgr.provider.backend_description
        sbx, lease, created, _ = mgr.acquire("ApiCoder", "t-1", "api-test", sandbox_profile(profile, "api-test"))
        assert created
        assert "python:3.12-alpine" in pulled
        assert any(tag.startswith("aorg-sbx-profile:") for tag in committed)
        assert "aorg-sbx-internal" in created_nets
        sandbox_config = next(
            p for p in container_create_payloads
            if p.get("HostConfig", {}).get("NetworkMode") == "aorg-sbx-internal"
        )
        expected_host = (
            "host.docker.internal:172.30.0.1"
            if sys.platform == "linux"
            else "host.docker.internal:host-gateway"
        )
        assert sandbox_config["HostConfig"]["ExtraHosts"] == [expected_host]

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

        # A failed seed leaves no container or volume behind, because the retry would treat them as already seeded
        missing_seed = {**profile, "seed_files": [{"src": str(tmp_path / "nope.txt"), "dest": "/workspace/a.txt"}]}
        failed_id = compute_sandbox_id("docker", "ApiCoder", "failed-seed")
        with pytest.raises(SandboxError, match="not found"):
            mgr.acquire("ApiCoder", "failed-seed", "api-test", sandbox_profile(missing_seed, "api-test"))
        assert failed_id in deleted_containers
        assert f"aorg-ws-{failed_id[len('aorg-sbx-'):]}" in deleted_volumes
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
    mgr = AgentSandboxManager(sandbox_binding(cfg), base_dir=None, threads=InMemoryThreadStore(), file_store=None, host_node="py-k8s")
    try:
        sbx, lease, created, _ = mgr.acquire("K8sCoder", "t-k8s", "k8s-dev", sandbox_profile(profile, "k8s-dev"))
        assert created
        assert observed_warm_pools[lease.metadata["claimName"]] == "warm-tpl"
        assert lease.metadata["sandboxName"] == "warm-sbx-7"
        assert lease.metadata["podName"] == "warm-pod-7"
        assert "Bearer py-k8s-token" in observed_auth

        # Blank warm_pool falls back to default template; explicit warm_pool and per-profile k8s_warm_pool override it.
        default_mgr = AgentSandboxManager(
            sandbox_binding({
                "backend": "k8s_agent_sandbox",
                "namespace": "sbx-ns",
                "warm_pool": "   ",
                "kube_api_server": f"http://127.0.0.1:{port}",
                "kube_token": "py-k8s-token",
                "profiles": {"k8s-dev": profile},
            }),
            base_dir=None,
            threads=InMemoryThreadStore(),
            file_store=None,
            host_node="py-k8s",
        )
        try:
            _, def_lease, _, _ = default_mgr.acquire("K8sCoder", "t-default", "k8s-dev", sandbox_profile(profile, "k8s-dev"))
            assert observed_warm_pools[def_lease.metadata["claimName"]] == "aorg-agent-sandbox"
        finally:
            default_mgr.close()

        override_profile = {"egress": "allow_all", "k8s_warm_pool": "profile-pool"}
        pool_mgr = AgentSandboxManager(
            sandbox_binding({
                "backend": "k8s_agent_sandbox",
                "namespace": "sbx-ns",
                "template": "warm-tpl",
                "warm_pool": "explicit-pool",
                "kube_api_server": f"http://127.0.0.1:{port}",
                "kube_token": "py-k8s-token",
                "profiles": {"k8s-dev": profile, "k8s-override": override_profile},
            }),
            base_dir=None,
            threads=InMemoryThreadStore(),
            file_store=None,
            host_node="py-k8s",
        )
        try:
            _, exp_lease, _, _ = pool_mgr.acquire("K8sCoder", "t-explicit", "k8s-dev", sandbox_profile(profile, "k8s-dev"))
            assert observed_warm_pools[exp_lease.metadata["claimName"]] == "explicit-pool"
            _, prof_lease, _, _ = pool_mgr.acquire("K8sCoder", "t-profile", "k8s-override", sandbox_profile(override_profile, "k8s-override"))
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

        _, _, created2, _ = mgr.acquire("K8sCoder", "t-k8s", "k8s-dev", sandbox_profile(profile, "k8s-dev"))
        assert not created2 and patch_calls >= 1

        mgr.destroy("K8sCoder", "t-k8s", purge_workspace=True)
        assert delete_calls == 1
    finally:
        mgr.close()
        stop_ev.set()
        srv.close()
        t.join(timeout=2)


def test_k8s_agent_sandbox_timeout_readonly_cross_replica_and_idle_reaping(tmp_path: Path) -> None:
    pytest.importorskip("kubernetes")
    from datetime import datetime, timedelta, timezone

    claims: dict[str, int] = {}
    claim_specs: dict[str, dict] = {}
    deleted_claims: list[str] = []
    observed_exec_cmds: list[str] = []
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
        with conn:
            try:
                method, target, hdrs, body, _leftover = _read_raw_http_request(conn)
            except EOFError:
                return
            parsed = urlparse(target)
            path = parsed.path
            qs = parse_qs(parsed.query)
            claim_prefix = "/apis/extensions.agents.x-k8s.io/v1beta1/namespaces/sbx-ns/sandboxclaims"
            if method == "GET" and path.startswith(claim_prefix + "/"):
                name = unquote(path[len(claim_prefix) + 1 :])
                if name not in claims:
                    _send_json(conn, 404, {"message": "not found"})
                    return
                _send_json(
                    conn,
                    200,
                    {
                        "apiVersion": "extensions.agents.x-k8s.io/v1beta1",
                        "kind": "SandboxClaim",
                        "metadata": {"name": name, "namespace": "sbx-ns"},
                        "status": {
                            "sandbox": {"name": f"sbx-{name}"},
                            "conditions": [{"type": "Ready", "status": "True", "reason": "Bound"}],
                        },
                    },
                )
            elif method == "POST" and path == claim_prefix:
                obj = json.loads(body.decode("utf-8"))
                name = obj["metadata"]["name"]
                claim_specs[name] = obj.get("spec") or {}
                claims[name] = 1
                _send_json(conn, 201, {"metadata": {"name": name}})
            elif method == "PATCH" and path.startswith(claim_prefix + "/"):
                name = unquote(path[len(claim_prefix) + 1 :])
                obj = json.loads(body.decode("utf-8"))
                if "spec" in obj:
                    claim_specs[name] = obj["spec"]
                _send_json(conn, 200, {"metadata": {"name": name}})
            elif method == "DELETE" and path.startswith(claim_prefix + "/"):
                name = unquote(path[len(claim_prefix) + 1 :])
                claims.pop(name, None)
                deleted_claims.append(name)
                _send_json(conn, 200, {"status": "Success"})
            elif method == "GET" and path == "/api/v1/namespaces/sbx-ns/pods":
                sel = (qs.get("labelSelector") or [""])[0]
                sb_name = sel.split("=", 1)[1] if "=" in sel else "warm-sbx"
                _send_json(conn, 200, {"items": [{"metadata": {"name": f"pod-{sb_name}"}, "status": {"phase": "Running"}}]})
            elif method == "GET" and path.startswith("/api/v1/namespaces/sbx-ns/pods/") and path.endswith("/exec"):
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
                observed_exec_cmds.append(full_cmd)
                if "hang-forever" in full_cmd:
                    stop_ev.wait(5.0)
                    return
                if "in-pod-watchdog-timeout" in full_cmd:
                    idx = full_cmd.index("__aorg_k8s_timeout_")
                    end = full_cmd.index("__", idx + len("__aorg_k8s_timeout_"))
                    sentinel = full_cmd[idx : end + 2]
                    _send_ws_server_frame(conn, 0x2, b"\x02" + (sentinel + "\n").encode("utf-8"))
                    _send_ws_server_frame(
                        conn,
                        0x2,
                        b'\x03{"status":"Failure","reason":"NonZeroExitCode","details":{"causes":[{"reason":"ExitCode","message":"124"}]}}',
                    )
                elif "user-exit-124" in full_cmd:
                    _send_ws_server_frame(
                        conn,
                        0x2,
                        b'\x03{"status":"Failure","reason":"NonZeroExitCode","details":{"causes":[{"reason":"ExitCode","message":"124"}]}}',
                    )
                elif "tar -czf" in full_cmd:
                    _send_ws_server_frame(conn, 0x2, b"\x01" + base64.b64encode(b"fake-tar-gz") + b"\n")
                    _send_ws_server_frame(conn, 0x2, b'\x03{"status":"Success"}')
                else:
                    _send_ws_server_frame(conn, 0x2, b"\x01ok\n")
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

    seed_src = tmp_path / "readonly.txt"
    seed_src.write_text("immutable-seed", encoding="utf-8")
    profile = {
        "egress": "allow_all",
        "seed_files": [{"src": str(seed_src), "dest": "/workspace/seed/readonly.txt", "readonly": True}],
    }
    cfg = {
        "backend": "k8s_agent_sandbox",
        "namespace": "sbx-ns",
        "template": "warm-tpl",
        "idle_ttl_minutes": 1.0,
        "snapshot_on_idle": True,
        "kube_api_server": f"http://127.0.0.1:{port}",
        "kube_token": "py-k8s-token",
        "profiles": {"k8s-dev": profile},
    }
    shared_threads = InMemoryThreadStore()
    r1 = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=shared_threads, file_store=None, host_node="replica-1")
    r2 = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=shared_threads, file_store=None, host_node="replica-2")
    r3 = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=shared_threads, file_store=None, host_node="replica-3")
    try:
        sbx1, lease1, created1, _ = r1.acquire("K8sCoder", "t-ro", "k8s-dev", sandbox_profile(profile, "k8s-dev"))
        assert created1
        assert "lifecycle" not in claim_specs[lease1.metadata["claimName"]]

        # Readonly survives multiple cross-replica reattachments
        with pytest.raises(SandboxError) as exc1:
            sbx1.write_file_text("seed/readonly.txt", "tamper-1")
        assert exc1.value.code == "READ_ONLY_VIOLATION"

        sbx2, lease2, created2, _ = r2.acquire("K8sCoder", "t-ro", "k8s-dev", sandbox_profile(profile, "k8s-dev"))
        assert not created2
        assert "seed/readonly.txt" in lease2.metadata.get("readonlyPaths", "")
        with pytest.raises(SandboxError) as exc2:
            sbx2.write_file_text("seed/readonly.txt", "tamper-2")
        assert exc2.value.code == "READ_ONLY_VIOLATION"

        sbx3, lease3, created3, _ = r3.acquire("K8sCoder", "t-ro", "k8s-dev", sandbox_profile(profile, "k8s-dev"))
        assert not created3
        assert "seed/readonly.txt" in lease3.metadata.get("readonlyPaths", "")
        with pytest.raises(SandboxError) as exc3:
            sbx3.write_file_text("seed/readonly.txt", "tamper-3")
        assert exc3.value.code == "READ_ONLY_VIOLATION"

        # Timeout detection & in-pod watchdog wrapping
        to_res = sbx1.exec("hang-forever", timeout_sec=1)
        assert to_res.timed_out is True
        assert to_res.exit_code == -1
        assert "timed out" in to_res.stderr.lower()
        hang_cmd = next(c for c in observed_exec_cmds if "hang-forever" in c)
        assert "setsid" in hang_cmd and "trap '' TERM INT" in hang_cmd and "kill -0 -$_pid" in hang_cmd
        assert "kill -TERM -$_pid" in hang_cmd and "kill -KILL -$_pid" in hang_cmd

        wd_res = sbx1.exec("in-pod-watchdog-timeout", timeout_sec=2)
        assert wd_res.timed_out is True
        assert wd_res.exit_code == -1
        assert "timed out" in wd_res.stderr.lower()
        assert "__aorg_k8s_timeout_" not in wd_res.stderr

        u124 = sbx1.exec("user-exit-124", timeout_sec=2)
        assert u124.timed_out is False
        assert u124.exit_code == 124

        # Idle reaping respects active turns and deletes expired claims
        _, idle_lease, _, _ = r1.acquire("K8sCoder", "t-idle", "k8s-dev", sandbox_profile(profile, "k8s-dev"))
        _, active_lease, _, _ = r1.acquire("K8sCoder", "t-active", "k8s-dev", sandbox_profile(profile, "k8s-dev"))
        old_iso = (datetime.now(timezone.utc) - timedelta(minutes=10)).isoformat().replace("+00:00", "Z")
        idle_lease.last_active_utc = old_iso
        active_lease.last_active_utc = old_iso
        r1.lease_store.save(idle_lease)
        r1.lease_store.save(active_lease)
        r1.begin_turn("K8sCoder", "t-active")

        assert r1.reap_idle() == 1
        assert idle_lease.metadata["claimName"] in deleted_claims
        assert active_lease.metadata["claimName"] not in deleted_claims
        assert r1.lease_store.load("K8sCoder", "t-idle").state == "terminated"
        assert r1.lease_store.load("K8sCoder", "t-active").state == "running"
        assert r1.reap_idle() == 0

        r1.end_turn("K8sCoder", "t-active")
        assert r1.reap_idle() == 1
        assert active_lease.metadata["claimName"] in deleted_claims

        # With FileStore + snapshot_on_idle: surviving/replacement replica without a local handle snapshots, archives, deletes claim, and next acquire hydrates
        from autoorg_core.file_store import InMemoryFileStore

        fs = InMemoryFileStore()
        snap_threads = InMemoryThreadStore()
        sr1 = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=snap_threads, file_store=fs, host_node="snap-1")
        sr2 = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=snap_threads, file_store=fs, host_node="snap-2")
        try:
            _, snap_lease, _, _ = sr1.acquire("K8sCoder", "t-snap", "k8s-dev", sandbox_profile(profile, "k8s-dev"))
            snap_lease.last_active_utc = old_iso
            sr1.lease_store.save(snap_lease)
            # sr2 has no local sandbox handle (simulating sr1 crash/replacement): snapshots via pod exec, deletes claim, and marks state archived
            assert sr2.reap_idle() == 1
            assert snap_lease.metadata["claimName"] in deleted_claims
            archived = sr2.lease_store.load("K8sCoder", "t-snap")
            assert archived is not None and archived.state == "archived" and archived.workspace_archive_file_id

            re_sbx, _, _, hydrated = sr2.acquire("K8sCoder", "t-snap", "k8s-dev", sandbox_profile(profile, "k8s-dev"))
            assert hydrated is True
            assert any("tar -xzf" in c for c in observed_exec_cmds)
            with pytest.raises(SandboxError) as exc_h:
                re_sbx.write_file_text("seed/readonly.txt", "tamper-after-hydrate")
            assert exc_h.value.code == "READ_ONLY_VIOLATION"

            cp_lease = re_sbx.snapshot()
            assert cp_lease.state == "snapshotted"
            cp_lease.last_active_utc = old_iso
            sr2.lease_store.save(cp_lease)
            assert sr2.reap_idle() == 1
            assert sr2.lease_store.load("K8sCoder", "t-snap").state == "archived"

            # Orphaned lease whose SandboxClaim is already 404 is marked terminated instead of deferring forever
            _, orphan_lease, _, _ = sr1.acquire("K8sCoder", "t-orphan", "k8s-dev", sandbox_profile(profile, "k8s-dev"))
            claims.pop(orphan_lease.metadata["claimName"], None)
            orphan_lease.last_active_utc = old_iso
            orphan_lease.metadata["podName"] = ""
            sr1.lease_store.save(orphan_lease)
            assert sr2.reap_idle() == 1
            assert sr2.lease_store.load("K8sCoder", "t-orphan").state == "terminated"
        finally:
            sr1.close()
            sr2.close()
    finally:
        r1.close()
        r2.close()
        r3.close()
        stop_ev.set()
        srv.close()
        t.join(timeout=2)


def test_k8s_agent_sandbox_failed_acquisition_cleans_up_only_newly_created_claims() -> None:
    pytest.importorskip("kubernetes")
    from autoorg_core.sandbox import compute_sandbox_id

    claims: dict[str, bool] = {}
    deleted_claims: list[str] = []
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
        with conn:
            try:
                method, target, _hdrs, body, _leftover = _read_raw_http_request(conn)
            except EOFError:
                return
            path = urlparse(target).path
            claim_prefix = "/apis/extensions.agents.x-k8s.io/v1beta1/namespaces/sbx-ns/sandboxclaims"
            if method == "GET" and path.startswith(claim_prefix + "/"):
                name = unquote(path[len(claim_prefix) + 1 :])
                if name not in claims:
                    _send_json(conn, 404, {"message": "not found"})
                    return
                _send_json(
                    conn,
                    200,
                    {
                        "apiVersion": "extensions.agents.x-k8s.io/v1beta1",
                        "kind": "SandboxClaim",
                        "metadata": {"name": name, "namespace": "sbx-ns"},
                        "status": {
                            "conditions": [
                                {"type": "Ready", "status": "False", "reason": "DependenciesNotReady", "message": "Too many pods"}
                            ]
                        },
                    },
                )
            elif method == "POST" and path == claim_prefix:
                obj = json.loads(body.decode("utf-8"))
                name = obj["metadata"]["name"]
                claims[name] = True
                _send_json(conn, 201, {"metadata": {"name": name}})
            elif method == "PATCH" and path.startswith(claim_prefix + "/"):
                name = unquote(path[len(claim_prefix) + 1 :])
                _send_json(conn, 200, {"metadata": {"name": name}})
            elif method == "DELETE" and path.startswith(claim_prefix + "/"):
                name = unquote(path[len(claim_prefix) + 1 :])
                claims.pop(name, None)
                deleted_claims.append(name)
                _send_json(conn, 200, {"status": "Success"})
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
        "wait_timeout_sec": 1,
        "kube_api_server": f"http://127.0.0.1:{port}",
        "kube_token": "py-k8s-token",
        "profiles": {"k8s-dev": profile},
    }
    mgr = AgentSandboxManager(sandbox_binding(cfg), base_dir=None, threads=InMemoryThreadStore(), file_store=None, host_node="py-cleanup")
    try:
        # 1. Newly created claim that times out is cleaned up automatically and leaves no untracked claim or lease
        timeout_claim = compute_sandbox_id("k8s_agent_sandbox", "K8sCoder", "t-timeout").lower()
        with pytest.raises(SandboxError) as exc_to:
            mgr.acquire("K8sCoder", "t-timeout", "k8s-dev", sandbox_profile(profile, "k8s-dev"))
        assert "DependenciesNotReady" in str(exc_to.value)
        assert timeout_claim in deleted_claims
        assert timeout_claim not in claims
        assert mgr.lease_store.load("K8sCoder", "t-timeout") is None

        # 2. Pre-existing / adopted claim is NOT deleted when readiness polling times out
        adopted_claim = compute_sandbox_id("k8s_agent_sandbox", "K8sCoder", "t-adopted").lower()
        claims[adopted_claim] = True
        with pytest.raises(SandboxError):
            mgr.acquire("K8sCoder", "t-adopted", "k8s-dev", sandbox_profile(profile, "k8s-dev"))
        assert adopted_claim not in deleted_claims
        assert adopted_claim in claims
    finally:
        mgr.close()
        stop_ev.set()
        srv.close()
        t.join(timeout=2)


def test_k8s_agent_sandbox_router_explicit_creation_exec404_stale_handle_and_active_owner_lock(tmp_path: Path) -> None:
    from contextlib import contextmanager
    from datetime import datetime, timedelta, timezone
    from autoorg_core.file_store import InMemoryFileStore
    from autoorg_core.sandbox import SandboxLeaseRef, compute_sandbox_id, utc_now_iso

    class _LockingThreadStore(InMemoryThreadStore):
        def __init__(self) -> None:
            super().__init__()
            self._dist_locks: dict[tuple[str, str], threading.Lock] = {}
            self._dist_guard = threading.Lock()

        @contextmanager
        def acquire_distributed_lock(self, agent_name: str, thread_key: str):
            with self._dist_guard:
                lk = self._dist_locks.setdefault((agent_name, thread_key), threading.Lock())
            lk.acquire()
            try:
                yield
            finally:
                lk.release()

    claim_pods: dict[str, str] = {}
    deleted_claims: list[str] = []
    execed_pods: list[str] = []
    state = {"post_status": 200, "explicit_created": False, "claim_get_status": 200, "exec_timed_out": False}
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
        with conn:
            try:
                method, target, _hdrs, body, _leftover = _read_raw_http_request(conn)
            except EOFError:
                return
            path = urlparse(target).path
            if method == "POST" and path == "/sandboxes/claims":
                obj = json.loads(body.decode("utf-8"))
                cname = obj["claimName"]
                prev = claim_pods.get(cname)
                pod = f"pod-{cname}-2" if (prev and prev.endswith("-1")) else (prev or f"pod-{cname}-1")
                claim_pods[cname] = pod
                resp_obj: dict[str, object] = {"sandboxName": cname, "podName": pod}
                if state["explicit_created"] is not None:
                    resp_obj["created"] = state["explicit_created"]
                _send_json(conn, int(state["post_status"]), resp_obj)
            elif method == "GET" and path.startswith("/sandboxes/claims/"):
                cname = unquote(path[len("/sandboxes/claims/") :])
                if state["claim_get_status"] == 500:
                    _send_json(conn, 500, {"message": "internal error"})
                elif cname not in claim_pods:
                    _send_json(conn, 404, {"message": "claim not found"})
                else:
                    _send_json(conn, 200, {"claimName": cname, "podName": claim_pods[cname]})
            elif method == "DELETE" and path.startswith("/sandboxes/claims/"):
                cname = unquote(path[len("/sandboxes/claims/") :])
                existed = claim_pods.pop(cname, None) is not None
                deleted_claims.append(cname)
                _send_json(conn, 200 if existed else 404, {"status": "Success" if existed else "Failure"})
            elif method == "POST" and path.startswith("/sandboxes/") and path.endswith("/exec"):
                pod = unquote(path[len("/sandboxes/") : -len("/exec")])
                execed_pods.append(pod)
                if pod not in claim_pods.values():
                    _send_json(conn, 404, {"message": "pod not found"})
                else:
                    timed_out = bool(state["exec_timed_out"])
                    _send_json(conn, 200, {"exitCode": 0, "stdout": "" if timed_out else base64.b64encode(b"fake-tar").decode("ascii"), "stderr": "", "timedOut": timed_out})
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

    fail_profile = {"egress": "allow_all", "seed_files": [{"src": "nonexistent-seed.txt", "dest": "/workspace/missing.txt"}]}
    ok_profile = {"egress": "allow_all"}
    cfg = {
        "backend": "k8s_agent_sandbox",
        "namespace": "sbx-ns",
        "template": "warm-tpl",
        "idle_ttl_minutes": 1.0,
        "snapshot_on_idle": True,
        "api_endpoint": f"http://127.0.0.1:{port}",
        "api_token": "router-tok",
        "profiles": {"k8s-fail": fail_profile, "k8s-ok": ok_profile},
    }
    shared_threads = _LockingThreadStore()
    shared_files = InMemoryFileStore()
    r1 = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=shared_threads, file_store=shared_files, host_node="r1")
    r2 = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=shared_threads, file_store=shared_files, host_node="r2")
    try:
        old_iso = (datetime.now(timezone.utc) - timedelta(minutes=10)).isoformat().replace("+00:00", "Z")

        # 1. Router adopts existing claim (created: false, 200) -> setup failure must NOT delete claim
        state["post_status"] = 200
        state["explicit_created"] = False
        adopted_id = compute_sandbox_id("k8s_agent_sandbox", "K8sCoder", "t-router-adopted").lower()
        with pytest.raises(SandboxError):
            r1.acquire("K8sCoder", "t-router-adopted", "k8s-fail", sandbox_profile(fail_profile, "k8s-fail"))
        assert adopted_id not in deleted_claims

        # 2. Router explicitly creates claim (201, created: true) even with stale running lease -> setup failure MUST delete claim
        state["post_status"] = 201
        state["explicit_created"] = True
        created_id = compute_sandbox_id("k8s_agent_sandbox", "K8sCoder", "t-router-created").lower()
        r1.lease_store.save(
            SandboxLeaseRef(
                agent_name="K8sCoder",
                thread_key="t-router-created",
                profile_name="k8s-fail",
                profile_hash="h",
                backend="k8s_agent_sandbox",
                sandbox_id=created_id,
                host_node="old-pod",
                state="running",
                created_at_utc=utc_now_iso(),
                last_active_utc=utc_now_iso(),
            )
        )
        with pytest.raises(SandboxError):
            r1.acquire("K8sCoder", "t-router-created", "k8s-fail", sandbox_profile(fail_profile, "k8s-fail"))
        assert created_id in deleted_claims

        # 3. Stale local handle on r1 after r2 reaps and recreates on a new pod -> r1 evicts stale handle and snapshots replacement pod
        _, lease1, _, _ = r1.acquire("K8sCoder", "t-stale-handle", "k8s-ok", sandbox_profile(ok_profile, "k8s-ok"))
        stale_claim = lease1.metadata["claimName"]
        lease1.last_active_utc = old_iso
        r1.lease_store.save(lease1)
        assert r2.reap_idle() == 1
        claim_pods[stale_claim] = f"pod-{stale_claim}-1"
        _, lease2, _, _ = r2.acquire("K8sCoder", "t-stale-handle", "k8s-ok", sandbox_profile(ok_profile, "k8s-ok"))
        assert lease2.metadata["podName"] == f"pod-{stale_claim}-2"
        lease2.last_active_utc = old_iso
        r2.lease_store.save(lease2)
        assert r1.reap_idle() == 1
        assert f"pod-{stale_claim}-2" in execed_pods
        assert r1.lease_store.load("K8sCoder", "t-stale-handle").state == "archived"

        # 4. Router exec 404 on cached pod: unconfirmed GET 500 retains claim; GET 200 with replacement pod retries & archives
        _, rep_lease, _, _ = r1.acquire("K8sCoder", "t-pod-replaced", "k8s-ok", sandbox_profile(ok_profile, "k8s-ok"))
        rep_claim = rep_lease.metadata["claimName"]
        claim_pods[rep_claim] = f"pod-{rep_claim}-replaced"
        rep_lease.last_active_utc = old_iso
        r1.lease_store.save(rep_lease)
        state["claim_get_status"] = 500
        assert r2.reap_idle() == 0
        assert rep_claim in claim_pods
        state["claim_get_status"] = 200
        assert r2.reap_idle() == 1
        assert f"pod-{rep_claim}-replaced" in execed_pods
        assert r2.lease_store.load("K8sCoder", "t-pod-replaced").state == "archived"

        # 5. Two-replica active-owner regression: r2 waits on distributed thread lock held by r1's active turn and sees refreshed lease
        _, owner_lease, _, _ = r1.acquire("K8sCoder", "t-active-owner", "k8s-ok", sandbox_profile(ok_profile, "k8s-ok"))
        owner_claim = owner_lease.metadata["claimName"]
        owner_lease.last_active_utc = old_iso
        r1.lease_store.save(owner_lease)

        reap_result: list[int] = []
        reap_started = threading.Event()
        reap_done = threading.Event()

        def _run_r2_reap() -> None:
            reap_started.set()
            reap_result.append(r2.reap_idle())
            reap_done.set()

        with shared_threads.acquire_distributed_lock("K8sCoder", "t-active-owner"):
            rt = threading.Thread(target=_run_r2_reap, daemon=True)
            rt.start()
            assert reap_started.wait(timeout=2.0)
            # r2 must block on the distributed lock while r1's turn is active and must not delete the claim
            assert not reap_done.wait(timeout=0.25)
            assert owner_claim in claim_pods
            # r1 refreshes lease activity before releasing the turn lock
            owner_lease.last_active_utc = utc_now_iso()
            r1.lease_store.save(owner_lease)

        assert reap_done.wait(timeout=3.0)
        assert reap_result == [0]
        assert owner_claim in claim_pods
        assert r1.lease_store.load("K8sCoder", "t-active-owner").state == "running"

        # 6. Export command creates temp archive and checks tar exit status before base64|tr (never pipes tar directly into tr)
        from autoorg_core.sandbox_base import export_tar_gz_cmd

        export_cmd = export_tar_gz_cmd("/workspace")
        assert 'tar -czf "$_tmp"' in export_cmd
        assert '&& base64 "$_tmp" | tr -d "\\n"' in export_cmd
        assert "tar -czf -" not in export_cmd

        # 7. With workspace_archive="none", exec() and end_turn(touch_lease=True) persist last_active_utc so r2 honors idle TTL
        sbx_act, act_lease, _, _ = r1.acquire("K8sCoder", "t-exec-activity", "k8s-ok", sandbox_profile(ok_profile, "k8s-ok"))
        act_claim = act_lease.metadata["claimName"]
        act_lease.last_active_utc = old_iso
        r1.lease_store.save(act_lease)
        sbx_act.exec("echo hi")
        assert r2.reap_idle() == 0
        assert act_claim in claim_pods

        act_lease = r1.lease_store.load("K8sCoder", "t-exec-activity")
        act_lease.last_active_utc = old_iso
        r1.lease_store.save(act_lease)
        r1.begin_turn("K8sCoder", "t-exec-activity")
        r1.end_turn("K8sCoder", "t-exec-activity", touch_lease=True)
        assert r2.reap_idle() == 0
        assert act_claim in claim_pods

        # 8. Threadless-agent regression: reaper locks __agent_processed__:{agent_name} matching agent_runner.py
        tl_r1 = AgentSandboxManager(
            sandbox_binding(cfg),
            base_dir=tmp_path,
            threads=shared_threads,
            file_store=shared_files,
            host_node="tl-r1",
            resolve_turn_lock_agent=lambda name: f"__agent_processed__:{name}" if name == "ThreadlessBot" else name,
        )
        tl_r2 = AgentSandboxManager(
            sandbox_binding(cfg),
            base_dir=tmp_path,
            threads=shared_threads,
            file_store=shared_files,
            host_node="tl-r2",
        )
        try:
            _, tl_lease, _, _ = tl_r1.acquire("ThreadlessBot", "env-42", "k8s-ok", sandbox_profile(ok_profile, "k8s-ok"))
            tl_claim = tl_lease.metadata["claimName"]
            assert tl_lease.metadata.get("turnLockAgent") == "__agent_processed__:ThreadlessBot"
            tl_lease.last_active_utc = old_iso
            tl_r1.lease_store.save(tl_lease)

            tl_reap_result: list[int] = []
            tl_started = threading.Event()
            tl_done = threading.Event()

            def _run_tl_r2_reap() -> None:
                tl_started.set()
                tl_reap_result.append(tl_r2.reap_idle())
                tl_done.set()

            with shared_threads.acquire_distributed_lock("__agent_processed__:ThreadlessBot", "env-42"):
                tl_r1.begin_turn("ThreadlessBot", "env-42")
                trt = threading.Thread(target=_run_tl_r2_reap, daemon=True)
                trt.start()
                assert tl_started.wait(timeout=2.0)
                assert not tl_done.wait(timeout=0.25)
                assert tl_claim in claim_pods
                tl_r1.end_turn("ThreadlessBot", "env-42", touch_lease=True)

            assert tl_done.wait(timeout=3.0)
            assert tl_reap_result == [0]
            assert tl_claim in claim_pods
            assert tl_r1.lease_store.load("ThreadlessBot", "env-42").state == "running"

            # 9. Direct acquire() outside begin_turn coordinates via the same distributed lock as reap_idle(); inside begin_turn it does not re-enter
            _, direct_lease, _, _ = r1.acquire("K8sCoder", "t-direct-lock", "k8s-ok", sandbox_profile(ok_profile, "k8s-ok"))
            direct_claim = direct_lease.metadata["claimName"]
            direct_lease.last_active_utc = old_iso
            r1.lease_store.save(direct_lease)
            acq_started = threading.Event()
            acq_done = threading.Event()

            def _run_direct_acquire() -> None:
                acq_started.set()
                r1.acquire("K8sCoder", "t-direct-lock", "k8s-ok", sandbox_profile(ok_profile, "k8s-ok"))
                acq_done.set()

            with shared_threads.acquire_distributed_lock("K8sCoder", "t-direct-lock"):
                at = threading.Thread(target=_run_direct_acquire, daemon=True)
                at.start()
                assert acq_started.wait(timeout=2.0)
                assert not acq_done.wait(timeout=0.2)
            assert acq_done.wait(timeout=3.0)
            assert direct_claim in claim_pods

            # Inside an active turn (where runner already holds the distributed lock), acquire() does not deadlock
            with shared_threads.acquire_distributed_lock("K8sCoder", "t-direct-lock"):
                r1.begin_turn("K8sCoder", "t-direct-lock")
                try:
                    r1.acquire("K8sCoder", "t-direct-lock", "k8s-ok", sandbox_profile(ok_profile, "k8s-ok"))
                finally:
                    r1.end_turn("K8sCoder", "t-direct-lock", touch_lease=True)

            # 10. Persisted workdir is used even if profile is missing/changed; legacy lease without workdir & mismatched profile_hash retains claim
            custom_profile = {"egress": "allow_all", "workdir": "/custom/work"}
            _, custom_lease, _, _ = r1.acquire("K8sCoder", "t-workdir", "k8s-custom", sandbox_profile(custom_profile, "k8s-custom"))
            assert custom_lease.metadata.get("workdir") == "/custom/work"
            custom_lease.last_active_utc = old_iso
            r1.lease_store.save(custom_lease)
            assert r2.reap_idle() == 1
            assert r2.lease_store.load("K8sCoder", "t-workdir").state == "archived"

            _, legacy_lease, _, _ = r1.acquire("K8sCoder", "t-legacy-mismatch", "k8s-ok", sandbox_profile(ok_profile, "k8s-ok"))
            legacy_claim = legacy_lease.metadata["claimName"]
            legacy_lease.metadata.pop("workdir", None)
            legacy_lease.profile_hash = "stale-hash"
            legacy_lease.last_active_utc = old_iso
            r1.lease_store.save(legacy_lease)
            assert r2.reap_idle() == 0
            assert legacy_claim in claim_pods

            # 11. Direct exec() completing after another replica archived the lease must NOT overwrite "archived" or drop workspace_archive_file_id
            race_sbx, race_lease, _, _ = r1.acquire("K8sCoder", "t-exec-archived-race", "k8s-ok", sandbox_profile(ok_profile, "k8s-ok"))
            race_lease.state = "archived"
            race_lease.workspace_archive_file_id = "arch-123"
            r2.lease_store.save(race_lease)
            race_sbx.exec("echo late-exec")
            after_race = r2.lease_store.load("K8sCoder", "t-exec-archived-race")
            assert after_race is not None
            assert after_race.state == "archived"
            assert after_race.workspace_archive_file_id == "arch-123"

            # 12. Resolver-less replacement manager (tl_r2) direct acquire() uses persisted turnLockAgent and preserves it
            tl_acq_started = threading.Event()
            tl_acq_done = threading.Event()

            def _run_resolverless_acquire() -> None:
                tl_acq_started.set()
                tl_r2.acquire("ThreadlessBot", "env-42", "k8s-ok", sandbox_profile(ok_profile, "k8s-ok"))
                tl_acq_done.set()

            with shared_threads.acquire_distributed_lock("__agent_processed__:ThreadlessBot", "env-42"):
                tat = threading.Thread(target=_run_resolverless_acquire, daemon=True)
                tat.start()
                assert tl_acq_started.wait(timeout=2.0)
                assert not tl_acq_done.wait(timeout=0.2)
            assert tl_acq_done.wait(timeout=3.0)
            reacquired_tl = tl_r2.lease_store.load("ThreadlessBot", "env-42")
            assert reacquired_tl is not None
            assert reacquired_tl.metadata.get("turnLockAgent") == "__agent_processed__:ThreadlessBot"

            # 13. Local-handle idle reap with snapshot_on_idle must NOT deadlock on non-reentrant _LockingThreadStore
            _, local_lease, _, _ = r1.acquire("K8sCoder", "t-local-nonreentrant", "k8s-ok", sandbox_profile(ok_profile, "k8s-ok"))
            local_lease.last_active_utc = old_iso
            r1.lease_store.save(local_lease)
            local_reap_out: list[int] = []
            local_reap_done = threading.Event()

            def _run_local_reap() -> None:
                local_reap_out.append(r1.reap_idle())
                local_reap_done.set()

            lrt = threading.Thread(target=_run_local_reap, daemon=True)
            lrt.start()
            assert local_reap_done.wait(timeout=5.0), "Local-handle reap_idle deadlocked on non-reentrant distributed lock"
            assert local_reap_out == [1]
            assert r1.lease_store.load("K8sCoder", "t-local-nonreentrant").state == "archived"

            # 14. Router snapshot export reporting timedOut=True with exitCode=0 retains claim instead of archiving partial/empty output
            _, to_lease, _, _ = r1.acquire("K8sCoder", "t-router-export-timeout", "k8s-ok", sandbox_profile(ok_profile, "k8s-ok"))
            to_claim = to_lease.metadata["claimName"]
            to_lease.last_active_utc = old_iso
            r1.lease_store.save(to_lease)
            state["exec_timed_out"] = True
            try:
                assert r2.reap_idle() == 0
                assert to_claim in claim_pods
                assert r2.lease_store.load("K8sCoder", "t-router-export-timeout").state == "running"
            finally:
                state["exec_timed_out"] = False
            assert r2.reap_idle() == 1

            # 15. exec() after snapshot() transitions "snapshotted" lease back to "running" and refreshes last_active_utc
            se_sbx, se_lease, _, _ = r1.acquire("K8sCoder", "t-snap-then-exec", "k8s-ok", sandbox_profile(ok_profile, "k8s-ok"))
            se_snap = se_sbx.snapshot()
            assert se_snap.state == "snapshotted"
            se_snap.last_active_utc = old_iso
            r1.lease_store.save(se_snap)
            se_sbx.exec("echo mutate-after-snap")
            after_se = r1.lease_store.load("K8sCoder", "t-snap-then-exec")
            assert after_se is not None
            assert after_se.state == "running"
            assert after_se.last_active_utc != old_iso
            assert r2.reap_idle() == 0
            assert se_lease.metadata["claimName"] in claim_pods

            # 16. Destroying without a purge deletes the claim and leaves a terminated lease, even if the claim is already gone
            assert r1.provider.destroy("K8sCoder", "t-snap-then-exec") is True
            assert se_lease.metadata["claimName"] in deleted_claims
            assert r2.lease_store.load("K8sCoder", "t-snap-then-exec").state == "terminated"
            assert r2.provider.destroy("K8sCoder", "t-snap-then-exec") is True
        finally:
            tl_r1.close()
            tl_r2.close()
    finally:
        r1.close()
        r2.close()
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
    dev_client = _KubernetesSdkClient(KubernetesOptions(kubeconfig=str(yaml_kc)))
    try:
        assert dev_client._api_client.configuration.host.rstrip("/") == "https://dev.k8s.local:6443"
        assert dev_client.default_namespace == "dev-ns"
    finally:
        dev_client.close()

    prod_client = _KubernetesSdkClient(KubernetesOptions(kubeconfig=str(yaml_kc), kube_context="prod-ctx"))
    try:
        assert prod_client._api_client.configuration.host.rstrip("/") == "https://prod.k8s.local:6443"
        assert prod_client.default_namespace == "prod-ns"
    finally:
        prod_client.close()

    tok_file = tmp_path / "sa-token"
    tok_file.write_text("file-token-xyz\n", encoding="utf-8")
    explicit_client = _KubernetesSdkClient(KubernetesOptions(
        kube_api_server="https://custom.k8s.local:6443", kube_token_file=str(tok_file), namespace="custom-ns"))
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
    mgr = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=InMemoryThreadStore(), file_store=None)
    try:
        assert isinstance(mgr.provider, LocalDirSandboxProvider)
        mgr.provider._posix_shell = "/nonexistent/chiseled/bin/sh"

        sbx, _, _, _ = mgr.acquire("Coder", "t-chiseled", "dev", sandbox_profile(profile, "dev"))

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


def test_local_dir_edit_preserves_bytes_reaper_skips_active_turn_and_missing_seed_fails(tmp_path: Path) -> None:
    from autoorg_core.file_store import InMemoryFileStore

    profile = {"egress": "allow_all"}
    (tmp_path / "first.md").write_text("first", encoding="utf-8")
    missing_seed = {
        **profile,
        "seed_files": [
            {"src": str(tmp_path / "first.md"), "dest": "/workspace/first.md", "readonly": True},
            {"src": str(tmp_path / "late.md"), "dest": "/workspace/late.md"},
        ],
    }
    cfg = {"backend": "local_dir", "root_dir": str(tmp_path / "r"), "idle_ttl_minutes": 1.0, "profiles": {"dev": profile}}
    mgr = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=InMemoryThreadStore(), file_store=InMemoryFileStore())
    try:
        with pytest.raises(SandboxError) as missing:
            mgr.acquire("Coder", "t-missing", "dev", sandbox_profile(missing_seed, "dev"))
        assert missing.value.code == "NOT_FOUND"
        (tmp_path / "late.md").write_text("late", encoding="utf-8")
        retried, _, _, _ = mgr.acquire("Coder", "t-missing", "dev", sandbox_profile(missing_seed, "dev"))
        assert (retried.read_file_text("first.md"), retried.read_file_text("late.md")) == ("first", "late")
        # Another replica purged this lease, so the reaper has to drop the handle that still holds tokens.
        mgr.lease_store.delete("Coder", "t-missing")
        assert mgr.reap_idle() == 1
        assert mgr.provider.revoke_active_identity("Coder", "t-missing") is False

        sbx, _, _, _ = mgr.acquire("Coder", "t-1", "dev", sandbox_profile(profile, "dev"))
        sbx.write_file_bytes("mixed.bin", b"\xef\xbb\xbfone\r\ntwo\r\n\xff\xfe")
        assert sbx.edit_file("mixed.bin", "two", "three")
        assert sbx.read_file_bytes("mixed.bin") == b"\xef\xbb\xbfone\r\nthree\r\n\xff\xfe"

        def make_idle() -> None:
            lease = mgr.lease_store.load("Coder", "t-1")
            lease.last_active_utc = "2020-01-01T00:00:00Z"
            mgr.lease_store.save(lease)

        make_idle()
        mgr.begin_turn("Coder", "t-1")
        assert mgr.reap_idle() == 0
        mgr.end_turn("Coder", "t-1")
        make_idle()
        assert mgr.reap_idle() == 1

        # workspace_archive defaults to none, so a snapshot without a live handle must not upload the workspace.
        assert mgr.provider.snapshot("Coder", "t-1").workspace_archive_file_id is None
        assert len(mgr.provider.get_audit_events(limit=0)) == 1
    finally:
        mgr.close()


def test_destroy_waits_for_ownership_lock_unless_this_process_runs_the_turn(tmp_path: Path) -> None:
    lock = threading.Lock()

    class _LockedThreadStore(InMemoryThreadStore):
        def acquire_distributed_lock(self, agent_name: str, thread_key: str):  # noqa: ANN202
            return lock

    profile = {"egress": "allow_all"}
    cfg = {"backend": "local_dir", "root_dir": str(tmp_path), "profiles": {"dev": profile}}
    mgr = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=_LockedThreadStore(), file_store=None)
    try:
        sbx, _, _, _ = mgr.acquire("Coder", "t-1", "dev", sandbox_profile(profile, "dev"))
        for destroy in (lambda: mgr.destroy("Coder", "t-1"), sbx.destroy):
            mgr.acquire("Coder", "t-1", "dev", sandbox_profile(profile, "dev"))
            with lock:
                pending = threading.Thread(target=destroy, daemon=True)
                pending.start()
                pending.join(timeout=0.1)
                assert pending.is_alive()
                assert mgr.lease_store.load("Coder", "t-1").state == "running"
            pending.join(timeout=5)
            assert mgr.lease_store.load("Coder", "t-1").state == "terminated"

        mgr.acquire("Coder", "t-1", "dev", sandbox_profile(profile, "dev"))
        with lock:
            mgr.begin_turn("Coder", "t-1")
            assert mgr.destroy("Coder", "t-1") is True
            mgr.end_turn("Coder", "t-1")
    finally:
        mgr.close()


def test_invalid_readonly_metadata_fails_closed() -> None:
    from autoorg_core.sandbox import SandboxLeaseRef
    from autoorg_core.sandbox_base import load_readonly_paths

    def lease(raw: str) -> SandboxLeaseRef:
        return SandboxLeaseRef("A", "t", "p", "h", "daytona", "id", "n", "running", metadata={"readonlyPaths": raw})

    assert load_readonly_paths(lease('["a.txt"]')) == {"a.txt"}
    for raw in ("{oops", '{"a": 1}', "[1]"):
        with pytest.raises(SandboxError, match="readonlyPaths"):
            load_readonly_paths(lease(raw))


@pytest.mark.skipif(os.name == "nt", reason="runs the shared file commands on a real POSIX shell")
def test_shell_sandbox_file_commands_run_on_real_posix_shell(tmp_path: Path) -> None:
    import subprocess

    from autoorg_core.sandbox import SandboxExecResult, SandboxLeaseRef
    from autoorg_core.sandbox_base import ShellSandbox

    class _HostShellSandbox(ShellSandbox):
        def exec(self, command, working_directory=None, timeout_sec=60, extra_env=None):  # noqa: ANN001, ANN202
            res = subprocess.run(["/bin/sh", "-c", command], capture_output=True, text=True, check=False)
            return SandboxExecResult(res.returncode, res.stdout, res.stderr, 0)

    root = tmp_path / "sh ell'"
    workdir = root / "work"
    workdir.mkdir(parents=True)
    secret = root / "secret.txt"
    secret.write_text("TOP_SECRET", encoding="utf-8")
    lease = SandboxLeaseRef("A", "t", "p", "h", "host_shell", "id", "n", "running")
    sbx = _HostShellSandbox(None, sandbox_profile({"workdir": str(workdir)}), set(), lease, None)

    def assert_code(code: str, action, *args) -> None:  # noqa: ANN001
        with pytest.raises(SandboxError) as exc:
            action(*args)
        assert exc.value.code == code

    sbx.write_file_bytes("sub dir/it's.bin", b"a\r\n\xffb")
    assert sbx.edit_file("sub dir/it's.bin", "b", "c")
    assert sbx.read_file_bytes("sub dir/it's.bin") == b"a\r\n\xffc"
    assert [e.path for e in sbx.list_files()] == ["sub dir"]
    assert [(e.path, e.size_bytes) for e in sbx.list_files("sub dir")] == [("sub dir/it's.bin", 5)]
    with pytest.raises(SandboxError, match="exceeds max 4"):
        sbx.read_file_bytes("sub dir/it's.bin", 4)
    assert_code("NOT_FOUND", sbx.read_file_bytes, "missing")

    (workdir / "file-link").symlink_to(secret)
    (workdir / "dir-link").symlink_to(root)
    assert_code("PATH_JAIL_VIOLATION", sbx.read_file_bytes, "file-link")
    assert_code("PATH_JAIL_VIOLATION", sbx.write_file_text, "file-link", "x")
    assert_code("PATH_JAIL_VIOLATION", sbx.read_file_bytes, "dir-link/secret.txt")
    assert_code("PATH_JAIL_VIOLATION", sbx.write_file_text, "dir-link/new.txt", "x")
    assert_code("PATH_JAIL_VIOLATION", sbx.delete_file, "dir-link/secret.txt")
    assert_code("PATH_JAIL_VIOLATION", sbx.list_files, "dir-link")
    assert sbx.delete_file("file-link") and sbx.delete_file("dir-link")
    assert secret.read_text(encoding="utf-8") == "TOP_SECRET"

    archive = sbx.export_workspace_tar_gz()
    assert sbx.delete_file("sub dir") is True
    assert sbx.delete_file("sub dir") is False
    sbx.import_workspace_tar_gz(archive)
    assert len(sbx.read_file_bytes("sub dir/it's.bin")) == 5
    assert_code("PROVIDER_ERROR", sbx.import_workspace_tar_gz, b"not a tar")

    sbx.workdir = str(root / "gone")
    assert_code("PROVIDER_ERROR", sbx.export_workspace_tar_gz)


@pytest.mark.skipif(os.name == "nt", reason="runs the shared import command on a real POSIX shell")
def test_shell_sandbox_import_leaves_workspace_root_metadata_alone(tmp_path: Path) -> None:
    import subprocess

    from autoorg_core.sandbox import SandboxExecResult, SandboxLeaseRef
    from autoorg_core.sandbox_base import ShellSandbox

    class _HostShellSandbox(ShellSandbox):
        def exec(self, command, working_directory=None, timeout_sec=60, extra_env=None):  # noqa: ANN001, ANN202
            res = subprocess.run(["/bin/sh", "-c", command], capture_output=True, text=True, check=False)
            return SandboxExecResult(res.returncode, res.stdout, res.stderr, 0)

    def sandbox(name: str, mode: int) -> tuple[Path, ShellSandbox]:
        workdir = tmp_path / name
        workdir.mkdir()
        workdir.chmod(mode)
        lease = SandboxLeaseRef("A", "t", "p", "h", "host_shell", "id", "n", "running")
        return workdir, _HostShellSandbox(None, sandbox_profile({"workdir": str(workdir)}), set(), lease, None)

    source, exporter = sandbox("source", 0o700)
    empty_archive = exporter.export_workspace_tar_gz()
    (source / "sub").mkdir()
    (source / "sub" / "run.sh").write_text("idle-k", encoding="utf-8")
    (source / "sub" / "run.sh").chmod(0o750)
    os.utime(source / "sub" / "run.sh", (1_600_000_000, 1_600_000_000))
    archive = exporter.export_workspace_tar_gz()

    # A root owned by another user, like a Kubernetes emptyDir, rejects any change to its mode or mtime.
    target, importer = sandbox("target", 0o755)
    importer.import_workspace_tar_gz(empty_archive)
    assert target.stat().st_mode & 0o777 == 0o755
    importer.import_workspace_tar_gz(archive)
    assert target.stat().st_mode & 0o777 == 0o755
    restored = target / "sub" / "run.sh"
    assert restored.read_text(encoding="utf-8") == "idle-k"
    assert restored.stat().st_mode & 0o777 == 0o750
    assert int(restored.stat().st_mtime) == 1_600_000_000


@pytest.mark.parametrize("fmt", ["GNU_FORMAT", "USTAR_FORMAT", "PAX_FORMAT"])
def test_strip_archive_root_entry_keeps_every_other_entry(fmt: str) -> None:
    import gzip
    import io
    import tarfile

    from autoorg_core.sandbox_base import strip_archive_root_entry

    def build(names: list[str], first_headers: dict[str, str] | None = None) -> bytes:
        buf = io.BytesIO()
        with tarfile.open(fileobj=buf, mode="w:gz", format=getattr(tarfile, fmt), pax_headers={"comment": "kept"}) as tf:
            for name in names:
                info = tarfile.TarInfo(name)
                info.mtime = 1_600_000_000.5
                if first_headers and name == names[0]:
                    info.pax_headers = first_headers
                if name.endswith("/"):
                    info.type = tarfile.DIRTYPE
                    tf.addfile(info)
                else:
                    info.size = 3
                    tf.addfile(info, io.BytesIO(b"abc"))
        return buf.getvalue()

    def members(data: bytes) -> list[tuple[str, float, bytes]]:
        with tarfile.open(fileobj=io.BytesIO(data), mode="r:gz") as tf:
            if fmt == "PAX_FORMAT":
                assert tf.pax_headers == {"comment": "kept"}
            return [(m.name, m.mtime, tf.extractfile(m).read() if m.isfile() else b"") for m in tf.getmembers()]

    archive = build(["./", "./sub/", "./sub/a.txt"])
    stripped = strip_archive_root_entry(archive)
    assert members(stripped) == members(archive)[1:]
    assert strip_archive_root_entry(stripped) is stripped

    if fmt == "PAX_FORMAT":
        # A pax `path` overrides the name in the header that follows it.
        assert members(strip_archive_root_entry(build(["placeholder/", "a.txt"], {"path": "./"})))[0][0] == "a.txt"
        renamed = build(["./", "a.txt"], {"path": "real/"})
        assert strip_archive_root_entry(renamed) is renamed

    for untouched in (build(["sub/", "sub/a.txt"]), build(["..data/"]), archive[:-12], gzip.compress(b"x" * 1024), b"not a tar"):
        assert strip_archive_root_entry(untouched) is untouched

def _generate_test_mtls_certs(cert_dir: Path) -> bool:
    import shutil
    import subprocess

    if not shutil.which("openssl"):
        return False
    cert_dir.mkdir(parents=True, exist_ok=True)
    ca_key = cert_dir / "ca-key.pem"
    ca_cert = cert_dir / "ca.pem"
    srv_key = cert_dir / "server-key.pem"
    srv_csr = cert_dir / "server.csr"
    srv_cert = cert_dir / "server-cert.pem"
    srv_ext = cert_dir / "server-ext.cnf"
    cli_key = cert_dir / "key.pem"
    cli_csr = cert_dir / "client.csr"
    cli_cert = cert_dir / "cert.pem"

    srv_ext.write_text("subjectAltName = IP:127.0.0.1,DNS:localhost\n", encoding="utf-8")
    cmds = [
        ["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", str(ca_key), "-out", str(ca_cert), "-days", "2", "-subj", "/CN=aorg-py-ca"],
        ["openssl", "req", "-newkey", "rsa:2048", "-nodes", "-keyout", str(srv_key), "-out", str(srv_csr), "-subj", "/CN=127.0.0.1"],
        ["openssl", "x509", "-req", "-in", str(srv_csr), "-CA", str(ca_cert), "-CAkey", str(ca_key), "-CAcreateserial", "-out", str(srv_cert), "-days", "2", "-extfile", str(srv_ext)],
        ["openssl", "req", "-newkey", "rsa:2048", "-nodes", "-keyout", str(cli_key), "-out", str(cli_csr), "-subj", "/CN=aorg-py-client"],
        ["openssl", "x509", "-req", "-in", str(cli_csr), "-CA", str(ca_cert), "-CAkey", str(ca_key), "-CAcreateserial", "-out", str(cli_cert), "-days", "2"],
    ]
    for cmd in cmds:
        r = subprocess.run(cmd, capture_output=True, text=True, check=False)
        if r.returncode != 0:
            return False
    return True


def test_docker_engine_client_remote_tcp_and_mtls_https_lifecycle(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    pytest.importorskip("docker")
    import ssl
    from autoorg_core.sandbox_docker import DockerOptions, _DockerSdkClient

    # Choose the protocol and CA from the fixture, independent of local Docker and Requests settings.
    monkeypatch.delenv("DOCKER_TLS_VERIFY", raising=False)
    monkeypatch.delenv("DOCKER_CERT_PATH", raising=False)
    monkeypatch.delenv("REQUESTS_CA_BUNDLE", raising=False)
    monkeypatch.delenv("CURL_CA_BUNDLE", raising=False)
    monkeypatch.setenv("no_proxy", "127.0.0.1")

    ro_seed_dir = tmp_path / "templates"
    ro_seed_dir.mkdir()
    (ro_seed_dir / "policy.txt").write_text("immutable-py-policy\n", encoding="utf-8")

    def _start_mock_remote_docker(ssl_ctx: ssl.SSLContext | None = None):
        create_payloads: list[dict] = []
        exec_cmd_history: list[list[str]] = []
        stdin_chunks: list[bytes] = []
        client_certs_seen: list[bool] = []
        images: set[str] = {"python:3.12-alpine"}
        containers: dict[str, bool] = {}
        volumes: set[str] = set()
        networks: dict[str, bool] = {"custom-remote-net": True, "bridge": False}
        exec_cmds: dict[str, tuple[list[str], bool]] = {}
        exec_exit: dict[str, int] = {}
        exec_seq = 0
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

        def _send_empty(conn: socket.socket, status: int) -> None:
            conn.sendall(f"HTTP/1.1 {status} No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".encode("ascii"))

        def _handle(raw_conn: socket.socket) -> None:
            nonlocal exec_seq
            conn: socket.socket = raw_conn
            try:
                if ssl_ctx is not None:
                    conn = ssl_ctx.wrap_socket(raw_conn, server_side=True)
                    client_certs_seen.append(bool(conn.getpeercert()))
                with conn:
                    method, target, _hdrs, body, leftover = _read_raw_http_request(conn)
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
                            _send_json(conn, 200, {"Id": "sha256:remote"})
                        else:
                            _send_json(conn, 404, {"message": "No such image"})
                    elif method == "GET" and path.startswith("/containers/") and path.endswith("/json"):
                        name = unquote(path[len("/containers/") : -len("/json")])
                        if name in containers:
                            _send_json(conn, 200, {"Id": name, "State": {"Running": containers[name]}})
                        else:
                            _send_json(conn, 404, {"message": "No such container"})
                    elif method == "POST" and path == "/containers/create":
                        name = qs.get("name", "c1")
                        spec = json.loads(body.decode("utf-8"))
                        create_payloads.append(spec)
                        containers[name] = False
                        _send_json(conn, 201, {"Id": name})
                    elif method == "POST" and path.startswith("/containers/") and path.endswith("/start"):
                        name = unquote(path[len("/containers/") : -len("/start")])
                        containers[name] = True
                        _send_empty(conn, 204)
                    elif method == "DELETE" and path.startswith("/containers/"):
                        name = unquote(path[len("/containers/") :])
                        containers.pop(name, None)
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
                        _send_empty(conn, 204)
                    elif method == "GET" and path.startswith("/networks/"):
                        net = unquote(path[len("/networks/") :])
                        if net in networks:
                            _send_json(conn, 200, {"Name": net, "Internal": networks[net]})
                        else:
                            _send_json(conn, 404, {"message": "No such network"})
                    elif method == "POST" and path.startswith("/containers/") and path.endswith("/exec"):
                        exec_seq += 1
                        eid = f"rexec-{exec_seq}"
                        obj = json.loads(body.decode("utf-8"))
                        cmd = list(obj["Cmd"])
                        exec_cmds[eid] = (cmd, bool(obj.get("AttachStdin", False)))
                        exec_cmd_history.append(cmd)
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
                            if len(cmd) >= 3 and "echo remote-ok" in cmd[2]:
                                frames = _encode_docker_frame(1, b"remote-py-ok\n")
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
            except Exception:
                try:
                    conn.close()
                except Exception:
                    pass

        def _serve() -> None:
            while not stop_ev.is_set():
                try:
                    c, _ = srv.accept()
                except socket.timeout:
                    continue
                except OSError:
                    break
                threading.Thread(target=_handle, args=(c,), daemon=True).start()

        t = threading.Thread(target=_serve, daemon=True)
        t.start()
        return srv, t, stop_ev, port, create_payloads, exec_cmd_history, stdin_chunks, client_certs_seen

    # 1. Plain remote TCP host: verify no host :ro bind mounts, tar-streamed readonly seed + chmod a-w, docker_network, proxy_host
    srv, t, stop_ev, port, create_payloads, exec_history, stdin_chunks, _ = _start_mock_remote_docker()
    profile = {
        "image": "python:3.12-alpine",
        "egress": "proxy_only",
        "allowed_hosts": ["pypi.org"],
        "seed_files": [{"src": str(ro_seed_dir), "dest": "/workspace/templates", "readonly": True}],
    }
    cfg = {
        "backend": "docker",
        "docker_host": f"tcp://127.0.0.1:{port}",
        "docker_network": "custom-remote-net",
        "proxy_host": "10.9.8.7",
        "snapshot_on_idle": False,
        "workspace_archive": "none",
        "profiles": {"remote-tcp": profile},
    }
    mgr = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=InMemoryThreadStore(), file_store=None, host_node="py-remote-tcp")
    try:
        assert f"http://127.0.0.1:{port}" in mgr.provider.backend_description
        sbx, _lease, _created, _ = mgr.acquire("RemotePyCoder", "t-tcp", "remote-tcp", sandbox_profile(profile, "remote-tcp"))
        sandbox_payloads = [p for p in create_payloads if any(":/workspace" in b for b in p["HostConfig"]["Binds"])]
        assert len(sandbox_payloads) == 1
        hc = sandbox_payloads[0]["HostConfig"]
        binds = hc["Binds"]
        assert len(binds) == 2
        assert all(str(ro_seed_dir) not in b for b in binds)
        assert any(b.startswith("aorg-ro-") and b.endswith(":/workspace/templates:ro") for b in binds)
        assert hc["NetworkMode"] == "custom-remote-net"
        assert not hc.get("ExtraHosts")
        assert any(e.startswith("HTTP_PROXY=") and "@10.9.8.7:" in e for e in sandbox_payloads[0]["Env"])

        # Readonly seed volume was populated via tar into helper container
        assert any(len(c) >= 2 and c[0] == "tar" and c[1] == "-xzf" for c in exec_history)
        assert stdin_chunks

        with pytest.raises(SandboxError) as ro_exc:
            sbx.write_file_text("templates/policy.txt", "overwrite")
        assert ro_exc.value.code == "READ_ONLY_VIOLATION"

        res = sbx.exec("echo remote-ok")
        assert res.exit_code == 0 and res.stdout == "remote-py-ok\n"
        mgr.destroy("RemotePyCoder", "t-tcp", purge_workspace=True)

        # Non-internal docker_network ("bridge") under proxy_only without egress_enforced must fail closed!
        br_profile = {"image": "python:3.12-alpine", "egress": "proxy_only"}
        br_cfg = {"backend": "docker", "docker_host": f"tcp://127.0.0.1:{port}", "docker_network": "bridge", "profiles": {"br": br_profile}}
        br_mgr = AgentSandboxManager(sandbox_binding(br_cfg), base_dir=tmp_path, threads=InMemoryThreadStore(), file_store=None)
        try:
            with pytest.raises(SandboxError) as br_exc:
                br_mgr.acquire("BridgePy", "t-br", "br", sandbox_profile(br_profile, "br"))
            assert br_exc.value.code == "PROVIDER_ERROR"
            assert "--internal" in str(br_exc.value)
        finally:
            br_mgr.close()

        # Single-file readonly seed on remote Docker host must fail closed
        ro_file_profile = {
            "image": "python:3.12-alpine",
            "egress": "deny_all",
            "seed_files": [{"src": str(ro_seed_dir / "policy.txt"), "dest": "/workspace/policy.txt", "readonly": True}],
        }
        with pytest.raises(SandboxError) as ro_file_exc:
            mgr.acquire("RoFilePy", "t-rofile", "ro-file", sandbox_profile(ro_file_profile, "ro-file"))
        assert ro_file_exc.value.code == "PROVIDER_ERROR"
        assert "directory" in str(ro_file_exc.value).lower()
    finally:
        mgr.close()
        stop_ev.set()
        srv.close()
        t.join(timeout=2)

    # 2. Remote HTTPS + mTLS host (tcp:// + docker_tls_verify=True + docker_cert_path)
    cert_dir = tmp_path / "certs"
    if _generate_test_mtls_certs(cert_dir):
        ssl_ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        ssl_ctx.load_cert_chain(certfile=str(cert_dir / "server-cert.pem"), keyfile=str(cert_dir / "server-key.pem"))
        ssl_ctx.load_verify_locations(cafile=str(cert_dir / "ca.pem"))
        ssl_ctx.verify_mode = ssl.CERT_REQUIRED

        srv2, t2, stop_ev2, tls_port, _cp2, _eh2, stdin2, certs_seen = _start_mock_remote_docker(ssl_ctx)
        mtls_profile = {"image": "python:3.12-alpine", "egress": "deny_all"}
        mtls_cfg = {
            "backend": "docker",
            "docker_host": f"tcp://127.0.0.1:{tls_port}",
            "docker_tls_verify": True,
            "docker_cert_path": str(cert_dir),
            "snapshot_on_idle": False,
            "workspace_archive": "none",
            "profiles": {"remote-mtls": mtls_profile},
        }
        mgr2 = AgentSandboxManager(sandbox_binding(mtls_cfg), base_dir=tmp_path, threads=InMemoryThreadStore(), file_store=None, host_node="py-mtls")
        try:
            assert f"https://127.0.0.1:{tls_port}" in mgr2.provider.backend_description
            sbx2, _, _, _ = mgr2.acquire("MtlsPyCoder", "t-mtls", "remote-mtls", sandbox_profile(mtls_profile, "remote-mtls"))
            res2 = sbx2.exec("echo remote-ok")
            assert res2.exit_code == 0 and res2.stdout == "remote-py-ok\n"
            sbx2.write_file_bytes("tls.txt", b"py-tls-stdin")
            assert b"py-tls-stdin" in stdin2
            assert certs_seen and all(certs_seen)
            mgr2.destroy("MtlsPyCoder", "t-mtls", purge_workspace=True)
        finally:
            mgr2.close()
            stop_ev2.set()
            srv2.close()
            t2.join(timeout=2)

        # 3. One-way TLS (docker_ca_cert only) + insecure TLS (docker_tls_verify=False)
        ssl_ctx_oneway = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        ssl_ctx_oneway.load_cert_chain(certfile=str(cert_dir / "server-cert.pem"), keyfile=str(cert_dir / "server-key.pem"))
        ssl_ctx_oneway.verify_mode = ssl.CERT_NONE
        srv3, t3, stop_ev3, ow_port, *_ = _start_mock_remote_docker(ssl_ctx_oneway)
        try:
            for opts in (
                {"docker_host": f"tcp://127.0.0.1:{ow_port}", "docker_ca_cert": str(cert_dir / "ca.pem")},
                {"docker_host": f"https://127.0.0.1:{ow_port}", "docker_tls_verify": False},
            ):
                ow_cfg = {"backend": "docker", **opts, "snapshot_on_idle": False, "workspace_archive": "none", "profiles": {"ow": mtls_profile}}
                mgr3 = AgentSandboxManager(sandbox_binding(ow_cfg), base_dir=tmp_path, threads=InMemoryThreadStore(), file_store=None)
                try:
                    sbx3, _, _, _ = mgr3.acquire("OwPyCoder", "t-ow", "ow", sandbox_profile(mtls_profile, "ow"))
                    assert sbx3.exec("echo remote-ok").exit_code == 0
                    mgr3.destroy("OwPyCoder", "t-ow", purge_workspace=True)
                finally:
                    mgr3.close()
        finally:
            stop_ev3.set()
            srv3.close()
            t3.join(timeout=2)

    # 4. Endpoint / TLS validation edge cases (including ssh:// remote detection)
    ep, is_rem, tls_spec = _DockerSdkClient._resolve_endpoint_and_tls(DockerOptions("ssh://ubuntu@10.0.0.5"))
    assert ep == "ssh://ubuntu@10.0.0.5" and is_rem is True and tls_spec is None

    with pytest.raises(SandboxError) as bad_dir:
        _DockerSdkClient._resolve_endpoint_and_tls(
            DockerOptions("https://docker.internal:2376", docker_cert_path=str(tmp_path / "missing-certs"))
        )
    assert bad_dir.value.code == "PROVIDER_ERROR"

    if (cert_dir / "cert.pem").is_file():
        with pytest.raises(SandboxError) as unpaired:
            _DockerSdkClient._resolve_endpoint_and_tls(
                DockerOptions("https://docker.internal:2376", docker_client_cert=str(cert_dir / "cert.pem"))
            )
        assert unpaired.value.code == "PROVIDER_ERROR"


def test_egress_proxy_stateless_signed_lease_cross_replica_and_rejections(monkeypatch: pytest.MonkeyPatch) -> None:
    import http.server
    import time
    from urllib.error import HTTPError
    from urllib.request import ProxyHandler, Request, build_opener, proxy_bypass
    from autoorg_core.sandbox_proxy import SIGNED_TOKEN_PREFIX, SandboxEgressProxy

    received_auth: list[str] = []

    class _Upstream(http.server.BaseHTTPRequestHandler):
        def log_message(self, fmt, *args):  # noqa: ANN001, ANN202
            return

        def do_GET(self):  # noqa: N802, ANN202
            received_auth.append(self.headers.get("Authorization", ""))
            body = b'{"replica":"ok"}'
            self.send_response(200)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

    upstream = http.server.ThreadingHTTPServer(("127.0.0.1", 0), _Upstream)
    up_port = upstream.server_address[1]
    # Only the test client should use the proxy. Its worker connects directly to the mock upstream.
    client = threading.current_thread()

    def bypass(host: str) -> bool:
        if host in {f"127.0.0.1:{up_port}", "evil.invalid:80"}:
            return threading.current_thread() is not client
        return proxy_bypass(host)

    monkeypatch.setattr("urllib.request.proxy_bypass", bypass)
    up_thread = threading.Thread(target=upstream.serve_forever, daemon=True)
    up_thread.start()

    secret_env = "AORG_TEST_PY_STATELESS_SECRET"
    secret_val = "ghp_py_cross_replica_secret_555555"
    monkeypatch.setenv(secret_env, secret_val)

    profile = {
        "name": "k8s-proxy",
        "egress": "proxy_only",
        "allowed_hosts": [f"127.0.0.1:{up_port}"],
        "credentials": [
            {
                "name": "github",
                "hosts": [f"127.0.0.1:{up_port}"],
                "header": "Authorization",
                "scheme": "Bearer",
                "secret_env": secret_env,
            }
        ],
    }

    proxy_a = SandboxEgressProxy(bind_host="127.0.0.1", port=0, signing_secret="shared-py-cluster-secret")
    proxy_b = SandboxEgressProxy(bind_host="127.0.0.1", port=0, signing_secret="shared-py-cluster-secret")
    proxy_other = SandboxEgressProxy(bind_host="127.0.0.1", port=0, signing_secret="wrong-cluster-secret")
    proxy_short = SandboxEgressProxy(bind_host="127.0.0.1", port=0, signing_secret="shared-py-cluster-secret", lease_ttl_sec=1)
    try:
        assert proxy_a.uses_signed_tokens
        tok = proxy_a.register_lease("Coder", "thread-py", sandbox_profile(profile))
        assert tok.startswith(SIGNED_TOKEN_PREFIX)
        assert secret_val not in tok

        def _get_via_proxy(proxy_port: int, token: str, url: str) -> tuple[int, str]:
            opener = build_opener(ProxyHandler({"http": f"http://aorg:{token}@127.0.0.1:{proxy_port}"}))
            try:
                with opener.open(Request(url), timeout=5) as resp:
                    return resp.status, resp.read().decode("utf-8")
            except HTTPError as err:
                return err.code, err.read().decode("utf-8", errors="replace")

        # Replica B (never called register_lease) validates token, allows host, and injects secret
        status, _ = _get_via_proxy(proxy_b.port, tok, f"http://127.0.0.1:{up_port}/repos")
        assert status == 200
        assert received_auth[-1] == f"Bearer {secret_val}"

        # Disallowed host returns 403 on Replica B
        status, _ = _get_via_proxy(proxy_b.port, tok, "http://evil.invalid:80/exfil")
        assert status == 403

        # Tampered token returns 407 on Replica B
        tampered = tok[:-1] + ("B" if tok[-1] == "A" else "A")
        status, _ = _get_via_proxy(proxy_b.port, tampered, f"http://127.0.0.1:{up_port}/repos")
        assert status == 407

        # Revoking a signed token on its issuer also rejects padded/non-canonical variants (tok + "=")
        assert proxy_a.revoke_lease(tok)
        status, _ = _get_via_proxy(proxy_a.port, tok + "=", f"http://127.0.0.1:{up_port}/repos")
        assert status == 407

        # Different secret returns 407
        status, _ = _get_via_proxy(proxy_other.port, tok, f"http://127.0.0.1:{up_port}/repos")
        assert status == 407

        # Expired token returns 407 on BOTH Replica B and the issuing replica
        short_tok = proxy_short.register_lease("Coder", "thread-exp", sandbox_profile(profile))
        time.sleep(1.5)
        status, _ = _get_via_proxy(proxy_b.port, short_tok, f"http://127.0.0.1:{up_port}/repos")
        assert status == 407
        status, _ = _get_via_proxy(proxy_short.port, short_tok, f"http://127.0.0.1:{up_port}/repos")
        assert status == 407
    finally:
        proxy_a.close()
        proxy_b.close()
        proxy_other.close()
        proxy_short.close()
        upstream.shutdown()
        upstream.server_close()


def test_sandbox_manager_eager_egress_proxy_startup(tmp_path: Path) -> None:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as probe:
        probe.bind(("127.0.0.1", 0))
        free_port = probe.getsockname()[1]

    cfg = {
        "backend": "local_dir",
        "root_dir": str(tmp_path),
        "proxy_port": free_port,
        "proxy_signing_secret": "py-eager-secret",
    }
    mgr = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=InMemoryThreadStore(), file_store=None)
    try:
        assert mgr.egress_proxy is not None
        assert mgr.egress_proxy.port == free_port
        assert mgr.egress_proxy.uses_signed_tokens
        with socket.create_connection(("127.0.0.1", free_port), timeout=3):
            pass
        # The signed token names its profile
        from autoorg_core.sandbox_proxy import SandboxEgressProxy
        signed_profile = {"egress": "proxy_only", "allowed_hosts": ["example.com"]}
        _sbx, _lease, _, _ = mgr.acquire("Coder", "t-name", "toml-profile-key", sandbox_profile(signed_profile, "toml-profile-key"))
        assert mgr.egress_proxy._leases
        tok = next(iter(mgr.egress_proxy._leases.keys()))
        peer = SandboxEgressProxy(bind_host="127.0.0.1", port=0, signing_secret="py-eager-secret")
        try:
            validated = peer._try_validate_signed_token(tok)
            assert validated is not None
            assert validated.profile.name == "toml-profile-key"
        finally:
            peer.close()
    finally:
        mgr.close()

    lazy_mgr = AgentSandboxManager(sandbox_binding({"backend": "local_dir", "root_dir": str(tmp_path)}), base_dir=tmp_path, threads=InMemoryThreadStore(), file_store=None)
    try:
        assert lazy_mgr.egress_proxy is None
    finally:
        lazy_mgr.close()


def test_sandbox_exec_scrubs_configured_credential_secrets(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    import base64
    from autoorg_core.sandbox_proxy import REDACTED_PLACEHOLDER, scrub_credential_secrets

    secret_env = "AORG_TEST_PY_SCRUB_SECRET"
    bearer_secret = "ghp_py_echoed_bearer_888888"
    basic_secret = "pat_py_echoed_basic_777777"
    basic_b64 = base64.b64encode(f"x-access-token:{basic_secret}".encode("utf-8")).decode("ascii")
    monkeypatch.setenv(secret_env, bearer_secret)

    profile = {
        "name": "scrub-py",
        "egress": "allow_all",
        "credentials": [
            {"name": "api", "hosts": ["api.example.com"], "header": "Authorization", "scheme": "Bearer", "secret_env": secret_env},
            {"name": "git", "hosts": ["github.com"], "header": "Authorization", "scheme": "Basic:x-access-token", "secret_value": basic_secret},
        ],
    }

    scrubbed = scrub_credential_secrets(f"Bearer {bearer_secret} Basic {basic_b64} ok", sandbox_profile(profile))
    assert bearer_secret not in scrubbed
    assert basic_b64 not in scrubbed
    assert REDACTED_PLACEHOLDER in scrubbed
    assert "ok" in scrubbed

    cfg = {
        "backend": "local_dir",
        "root_dir": str(tmp_path),
        "trust_local_exec": True,
        "profiles": {"scrub-py": profile},
    }
    mgr = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=InMemoryThreadStore(), file_store=None)
    try:
        sbx, _, _, _ = mgr.acquire("ScrubPy", "t-scrub", "scrub-py", sandbox_profile(profile, "scrub-py"))
        cmd = (
            f"echo stdout:{bearer_secret} & echo stderr:{basic_b64} 1>&2"
            if os.name == "nt"
            else f"printf 'stdout:%s\\n' '{bearer_secret}'; printf 'stderr:%s\\n' '{basic_b64}' >&2"
        )
        res = sbx.exec(cmd)
        assert bearer_secret not in res.stdout
        assert basic_b64 not in res.stderr
        assert REDACTED_PLACEHOLDER in res.stdout
        assert REDACTED_PLACEHOLDER in res.stderr
    finally:
        mgr.close()


def test_cloud_sandbox_egress_e2b_daytona_firewall_proxy_tokens_and_tier_errors(tmp_path: Path) -> None:
    from autoorg_core.sandbox_cloud import _validate_cloud_egress
    from autoorg_core.sandbox_proxy import SandboxProxyOptions

    captured: list[dict] = []
    state = {"status": 200, "error_body": None}
    stop_ev = threading.Event()

    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(("127.0.0.1", 0))
    mock_port = srv.getsockname()[1]
    srv.listen(16)
    srv.settimeout(0.2)
    mock_url = f"http://127.0.0.1:{mock_port}"

    def _handle(conn: socket.socket) -> None:
        with conn:
            try:
                method, target, _hdrs, body, _left = _read_raw_http_request(conn)
            except Exception:
                return
            if method == "POST" and target == "/sandbox":
                captured.append(json.loads(body.decode("utf-8")))
                st = int(state["status"])
                resp_str = (
                    state["error_body"]
                    if st >= 400 and state["error_body"]
                    else json.dumps({"id": "sbx-py-1", "state": "started", "toolboxProxyUrl": f"{mock_url}/toolbox"})
                )
                raw = resp_str.encode("utf-8")
                conn.sendall(
                    f"HTTP/1.1 {st} Status\r\nContent-Type: application/json\r\nContent-Length: {len(raw)}\r\nConnection: close\r\n\r\n".encode("ascii")
                    + raw
                )
            elif method == "GET" and target == "/sandbox/sbx-py-1":
                raw = json.dumps({"id": "sbx-py-1", "state": "started", "toolboxProxyUrl": f"{mock_url}/toolbox"}).encode("utf-8")
                conn.sendall(
                    f"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {len(raw)}\r\nConnection: close\r\n\r\n".encode("ascii")
                    + raw
                )
            elif method == "POST" and target.endswith("/process/execute"):
                raw = json.dumps({"exitCode": 0, "result": ""}).encode("utf-8")
                conn.sendall(
                    f"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {len(raw)}\r\nConnection: close\r\n\r\n".encode("ascii")
                    + raw
                )
            else:
                conn.sendall(b"HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")

    def _serve() -> None:
        while not stop_ev.is_set():
            try:
                c, _ = srv.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            threading.Thread(target=_handle, args=(c,), daemon=True).start()

    srv_thread = threading.Thread(target=_serve, daemon=True)
    srv_thread.start()

    try:
        proxy_profile = {
            "egress": "proxy_only",
            "allowed_hosts": ["example.com"],
            "credentials": [
                {"name": "github", "hosts": ["api.github.com"], "header": "Authorization", "scheme": "Bearer", "secret_env": "TEST_PY_E2B_GH_TOKEN"}
            ],
            "env": {"TEST_PY_E2B_GH_TOKEN": "ghp_secret_scrub_me"},
        }
        deny_profile = {"egress": "deny_all"}

        # 1. Daytona proxy_only with proxy_host (no egress_enforced): passes validation, wires networkAllowList + outboundProxyUrl, keeps lease token
        day_host_cfg = {"backend": "daytona", "api_url": mock_url, "proxy_host": "203.0.113.10", "profiles": {"p": proxy_profile}}
        mgr = AgentSandboxManager(sandbox_binding(day_host_cfg), base_dir=tmp_path, threads=InMemoryThreadStore())
        try:
            mgr.acquire("DayHostPy", "t-1", "p", sandbox_profile(proxy_profile, "p"))
            payload = captured.pop(0)
            assert payload["networkAllowList"] == "203.0.113.10/32"
            env = payload["env"]
            assert env["HTTP_PROXY"].startswith("http://aorg:aorg_px_")
            assert "@203.0.113.10:" in env["HTTP_PROXY"]
            assert payload["outboundProxyUrl"] == env["HTTP_PROXY"]
            assert env["AORG_CRED_GATEWAY_GITHUB"].startswith("http://203.0.113.10:")
            assert "203.0.113.10" in env["NO_PROXY"]
            assert "TEST_PY_E2B_GH_TOKEN" not in env
        finally:
            mgr.close()

        # 2. TLS proxy_public_url + DNS hostname resolution -> sorted IPv4 CIDRs & https:// proxy + gateway URLs
        day_tls_cfg = {"backend": "daytona", "api_url": mock_url, "proxy_public_url": "https://proxy.example.test", "profiles": {"p": proxy_profile}}
        mgr = AgentSandboxManager(sandbox_binding(day_tls_cfg), base_dir=tmp_path, threads=InMemoryThreadStore())
        try:
            mgr.provider._proxy_host_resolver = lambda _h: ["198.51.100.20", "198.51.100.10", "127.0.0.1"]
            mgr.acquire("DayPyTls", "t-2", "p", sandbox_profile(proxy_profile, "p"))
            payload = captured.pop(0)
            assert payload["networkAllowList"] == "198.51.100.10/32,198.51.100.20/32"
            env = payload["env"]
            assert env["HTTP_PROXY"].startswith("https://aorg:aorg_px_")
            assert env["HTTP_PROXY"].endswith("@proxy.example.test")
            assert payload["outboundProxyUrl"] == env["HTTP_PROXY"]
            assert env["AORG_CRED_GATEWAY_GITHUB"] == "https://proxy.example.test/_aorg_gateway/github"
            assert "proxy.example.test" in env["NO_PROXY"]
        finally:
            mgr.close()

        # 3. deny_all omits HTTP_PROXY even if external_proxy_url is configured
        day_deny_ext_cfg = {"backend": "daytona", "api_url": mock_url, "external_proxy_url": "http://203.0.113.99:3128", "profiles": {"d": deny_profile}}
        mgr = AgentSandboxManager(sandbox_binding(day_deny_ext_cfg), base_dir=tmp_path, threads=InMemoryThreadStore())
        try:
            mgr.acquire("DayPyDenyExt", "t-3", "d", sandbox_profile(deny_profile, "d"))
            payload = captured.pop(0)
            assert payload["networkBlockAll"] is True
            assert "HTTP_PROXY" not in payload["env"]
        finally:
            mgr.close()

        # 4. external_proxy_url paired with proxy_port preserves aorg:<token>@ and routes gateway to external_proxy_url
        probe = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        probe.bind(("127.0.0.1", 0))
        free_port = probe.getsockname()[1]
        probe.close()

        ext_bi_cfg = {
            "backend": "daytona",
            "api_url": mock_url,
            "proxy_port": free_port,
            "external_proxy_url": f"http://203.0.113.44:{free_port}",
            "profiles": {"p": proxy_profile},
        }
        mgr = AgentSandboxManager(sandbox_binding(ext_bi_cfg), base_dir=tmp_path, threads=InMemoryThreadStore())
        try:
            mgr.acquire("ExtBiPy", "t-4", "p", sandbox_profile(proxy_profile, "p"))
            payload = captured.pop(0)
            env = payload["env"]
            assert env["HTTP_PROXY"].startswith("http://aorg:aorg_px_")
            assert env["HTTP_PROXY"].endswith(f"@203.0.113.44:{free_port}")
            assert env["AORG_CRED_GATEWAY_GITHUB"] == f"http://203.0.113.44:{free_port}/_aorg_gateway/github"

            # Prove preserved lease token authenticates against live SandboxEgressProxy (403 egress-deny, NOT 407)
            from urllib.error import HTTPError as _HTTPError
            from urllib.parse import urlsplit as _urlsplit
            from urllib.request import ProxyHandler as _ProxyHandler, build_opener as _build_opener

            parsed_px = _urlsplit(env["HTTP_PROXY"])
            local_px = f"http://{parsed_px.username}:{parsed_px.password}@127.0.0.1:{free_port}"
            opener = _build_opener(_ProxyHandler({"http": local_px}))
            with pytest.raises(_HTTPError) as blocked_err:
                opener.open("http://blocked.invalid/", timeout=5)
            assert blocked_err.value.code == 403
        finally:
            mgr.close()

        # 4b. external_proxy_url with explicit userinfo preserves its credentials verbatim
        auth_ext_cfg = {
            "backend": "daytona",
            "api_url": mock_url,
            "external_proxy_url": "http://corp:secret@203.0.113.66:3128",
            "profiles": {"p": proxy_profile},
        }
        mgr = AgentSandboxManager(sandbox_binding(auth_ext_cfg), base_dir=tmp_path, threads=InMemoryThreadStore())
        try:
            mgr.acquire("AuthExtPy", "t-4b", "p", sandbox_profile(proxy_profile, "p"))
            payload = captured.pop(0)
            assert payload["env"]["HTTP_PROXY"] == "http://corp:secret@203.0.113.66:3128"
            assert payload["networkAllowList"] == "203.0.113.66/32"
        finally:
            mgr.close()

        # 5. Standalone external_proxy_url on Daytona keeps URL verbatim, omits unreachable 127.0.0.1 gateway, scrubs secret
        day_ext_cfg = {
            "backend": "daytona",
            "api_url": mock_url,
            "external_proxy_url": "http://203.0.113.55:3128",
            "profiles": {"p": proxy_profile},
        }
        mgr = AgentSandboxManager(sandbox_binding(day_ext_cfg), base_dir=tmp_path, threads=InMemoryThreadStore())
        try:
            mgr.acquire("DayExtPy", "t-5", "p", sandbox_profile(proxy_profile, "p"))
            payload = captured.pop(0)
            env = payload["env"]
            assert env["HTTP_PROXY"] == "http://203.0.113.55:3128"
            assert "AORG_CRED_GATEWAY_GITHUB" not in env
            assert "TEST_PY_E2B_GH_TOKEN" not in env
            assert payload["outboundProxyUrl"] == "http://203.0.113.55:3128"
            assert payload["networkAllowList"] == "203.0.113.55/32"
            assert "networkBlockAll" not in payload
        finally:
            mgr.close()

        # 6. Daytona deny_all -> networkBlockAll=True; proxy_only -> outboundProxyUrl + networkAllowList; Tier 1/2 rejection -> clear PROVIDER_ERROR
        day_deny_cfg = {"backend": "daytona", "api_url": mock_url, "profiles": {"d": deny_profile}}
        mgr = AgentSandboxManager(sandbox_binding(day_deny_cfg), base_dir=tmp_path, threads=InMemoryThreadStore())
        try:
            mgr.acquire("DayDenyPy", "t-6", "d", sandbox_profile(deny_profile, "d"))
            payload = captured.pop(0)
            assert payload["networkBlockAll"] is True
            assert "networkAllowList" not in payload
            assert "outboundProxyUrl" not in payload
        finally:
            mgr.close()

        day_px_cfg = {"backend": "daytona", "api_url": mock_url, "proxy_host": "203.0.113.77", "profiles": {"p": proxy_profile}}
        mgr = AgentSandboxManager(sandbox_binding(day_px_cfg), base_dir=tmp_path, threads=InMemoryThreadStore())
        try:
            mgr.acquire("DayPxPy", "t-7", "p", sandbox_profile(proxy_profile, "p"))
            payload = captured.pop(0)
            assert payload["networkAllowList"] == "203.0.113.77/32"
            assert payload["outboundProxyUrl"].startswith("http://aorg:aorg_px_")
            assert "@203.0.113.77:" in payload["outboundProxyUrl"]
            assert "networkBlockAll" not in payload
            assert "domainAllowList" not in payload

            # Same-thread reacquire preserves the active Daytona proxy lease token (no 407 revocation)
            _, _, created2, _ = mgr.acquire("DayPxPy", "t-7", "p", sandbox_profile(proxy_profile, "p"))
            assert created2 is False
            assert not captured
            from urllib.error import HTTPError as _HTTPError
            from urllib.parse import urlsplit as _urlsplit
            from urllib.request import ProxyHandler as _ProxyHandler, build_opener as _build_opener
            px_parts = _urlsplit(payload["outboundProxyUrl"])
            re_opener = _build_opener(_ProxyHandler({"http": f"http://{px_parts.username}:{px_parts.password}@127.0.0.1:{mgr.egress_proxy.port}"}))
            with pytest.raises(_HTTPError) as blk_err:
                re_opener.open("http://blocked.invalid/", timeout=5)
            assert blk_err.value.code == 403

            # Reacquire with changed egress/network policy or narrower allowed_hosts fails closed
            with pytest.raises(SandboxError):
                mgr.acquire("DayPxPy", "t-7", "d", sandbox_profile(deny_profile, "d"))
            with pytest.raises(SandboxError):
                mgr.acquire("DayPxPy", "t-7", "p", sandbox_profile({**proxy_profile, "allowed_hosts": []}, "p"))

            # After revoke_active_identity, reacquiring the bound Daytona sandbox must fail closed
            assert mgr.provider.revoke_active_identity("DayPxPy", "t-7") is True
            with pytest.raises(SandboxError):
                mgr.acquire("DayPxPy", "t-7", "p", sandbox_profile(proxy_profile, "p"))

            state["status"] = 403
            state["error_body"] = json.dumps({"message": "Network access is restricted and cannot be overridden at the sandbox level."})
            with pytest.raises(SandboxError) as tier_exc:
                mgr.acquire("DayPxPy", "t-7-tier", "p", sandbox_profile(proxy_profile, "p"))
            assert tier_exc.value.code == "PROVIDER_ERROR"
            assert "Network access is restricted and cannot be overridden at the sandbox level." in str(tier_exc.value)
            assert "Tier 3/4" in str(tier_exc.value)
            assert "aorg_px_" not in str(tier_exc.value)
            state["status"] = 200
            state["error_body"] = None
        finally:
            mgr.close()

        # 7. Validation checks: missing/loopback proxy_host fails for e2b/daytona proxy_only; k8s_agent_sandbox stays fail-closed
        with pytest.raises(SandboxError):
            _validate_cloud_egress("e2b", SandboxProxyOptions(), sandbox_profile(proxy_profile))
        with pytest.raises(SandboxError) as lb_exc:
            _validate_cloud_egress("daytona", SandboxProxyOptions(proxy_host="127.0.0.1"), sandbox_profile(proxy_profile))
        assert "loopback" in str(lb_exc.value).lower()
        with pytest.raises(SandboxError):
            _validate_cloud_egress("k8s_agent_sandbox", SandboxProxyOptions(proxy_host="203.0.113.10"), sandbox_profile(proxy_profile))
    finally:
        stop_ev.set()
        srv.close()
        srv_thread.join(timeout=2)


def test_egress_proxy_proxy_hop_tls_and_ca_tls_intercept_sni_host_and_shared_ca(tmp_path: Path) -> None:
    import ssl
    from urllib.request import Request, urlopen
    from autoorg_core.sandbox_proxy import ProxyCertificateAuthority, SandboxEgressProxy

    secret_env = "AORG_PY_TEST_TLS_MITM_SECRET"
    os.environ[secret_env] = "tok_py_secret_tls_99"
    audit_events: list = []
    observed: list[tuple[str, str, str | None, bytes]] = []

    class _FakeResp:
        def __init__(self, body: bytes) -> None:
            self.status = 200
            self.reason = "OK"
            self.headers = {"Content-Type": "text/plain"}
            self._body = body
            self._pos = 0

        def read(self, amt: int = -1) -> bytes:
            if self._pos >= len(self._body):
                return b""
            if amt is None or amt < 0:
                chunk = self._body[self._pos :]
                self._pos = len(self._body)
                return chunk
            chunk = self._body[self._pos : self._pos + amt]
            self._pos += len(chunk)
            return chunk

        def __enter__(self):
            return self

        def __exit__(self, *args):
            return False

    class _FakeOpener:
        def open(self, req: Request, timeout: int = 30):
            data = req.data if isinstance(req.data, (bytes, bytearray)) else b""
            auth = req.get_header("Authorization")
            observed.append((req.get_method(), req.full_url, auth, bytes(data)))
            return _FakeResp(f"ok:{req.get_method()}:{urlparse(req.full_url).path}:{data.decode('utf-8')}".encode("utf-8"))

    profile = {
        "egress": "proxy_only",
        "allowed_hosts": ["api.upstream.test", "plain.upstream.test"],
        "credentials": [
            {"name": "upstream_api", "hosts": ["api.upstream.test"], "header": "Authorization", "scheme": "Bearer", "secret_env": secret_env}
        ],
    }

    try:
        proxy = SandboxEgressProxy(
            bind_host="127.0.0.1",
            port=0,
            on_audit=audit_events.append,
            proxy_tls=True,
            tls_intercept="credentials",
        )
        proxy._opener = _FakeOpener()  # type: ignore[assignment]
        try:
            assert proxy.proxy_tls_enabled is True
            assert proxy.tls_intercept_mode == "credentials"
            assert proxy.ca_cert_pem is not None

            tok = proxy.register_lease("PyTlsAgent", "t-tls", sandbox_profile(profile))
            assert proxy.build_proxy_url(tok, "127.0.0.1").startswith("https://aorg:")
            assert proxy.build_gateway_url("upstream_api", "127.0.0.1").startswith("https://127.0.0.1:")

            ca_file = tmp_path / "proxy-ca.pem"
            ca_file.write_text(proxy.ca_cert_pem, encoding="utf-8")
            client_ctx = ssl.create_default_context(cafile=str(ca_file))

            # 1a. Proxy-hop TLS: HTTPS Credential Gateway request verified strictly against proxy CA
            gw_req = Request(
                proxy.build_gateway_url("upstream_api", "127.0.0.1") + "/v1/me",
                headers={"X-Aorg-Proxy-Token": tok},
                method="GET",
            )
            with urlopen(gw_req, context=client_ctx, timeout=10) as resp:
                assert resp.status == 200
                assert resp.read().decode("utf-8") == "ok:GET:/v1/me:"
            m, u, auth, _ = observed.pop(0)
            assert m == "GET" and u == "https://api.upstream.test/v1/me" and auth == "Bearer tok_py_secret_tls_99"

            # 1b. Nested TLS-in-TLS: HTTPS proxy -> CONNECT api.upstream.test:443 -> inner TLS -> chunked POST
            basic = base64.b64encode(f"aorg:{tok}".encode("utf-8")).decode("ascii")
            with socket.create_connection(("127.0.0.1", proxy.port), timeout=10) as raw_sock:
                with client_ctx.wrap_socket(raw_sock, server_hostname="127.0.0.1") as outer_tls:
                    outer_tls.sendall(
                        f"CONNECT api.upstream.test:443 HTTP/1.1\r\nHost: api.upstream.test:443\r\nProxy-Authorization: Basic {basic}\r\n\r\n".encode("ascii")
                    )
                    head = outer_tls.recv(512).decode("ascii")
                    assert head.startswith("HTTP/1.1 200")

                    in_bio = ssl.MemoryBIO()
                    out_bio = ssl.MemoryBIO()
                    inner_obj = client_ctx.wrap_bio(in_bio, out_bio, server_side=False, server_hostname="api.upstream.test")

                    def _pump_handshake() -> None:
                        while True:
                            try:
                                inner_obj.do_handshake()
                                d = out_bio.read()
                                if d:
                                    outer_tls.sendall(d)
                                return
                            except ssl.SSLWantReadError:
                                d = out_bio.read()
                                if d:
                                    outer_tls.sendall(d)
                                chunk = outer_tls.recv(16384)
                                if not chunk:
                                    raise EOFError()
                                in_bio.write(chunk)
                            except ssl.SSLWantWriteError:
                                d = out_bio.read()
                                if d:
                                    outer_tls.sendall(d)

                    _pump_handshake()
                    inner_req = b"POST /v1/chunked HTTP/1.1\r\nHost: api.upstream.test\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n6\r\n-world\r\n0\r\n\r\n"
                    inner_obj.write(inner_req)
                    d = out_bio.read()
                    if d:
                        outer_tls.sendall(d)

                    resp_bytes = bytearray()
                    while True:
                        try:
                            part = inner_obj.read(4096)
                            if not part:
                                break
                            resp_bytes.extend(part)
                        except ssl.SSLWantReadError:
                            chunk = outer_tls.recv(16384)
                            if not chunk:
                                break
                            in_bio.write(chunk)
                        except ssl.SSLZeroReturnError:
                            break

                    raw_resp = resp_bytes.decode("utf-8")
                    assert raw_resp.startswith("HTTP/1.1 200")
                    assert "ok:POST:/v1/chunked:hello-world" in raw_resp

            m, u, auth, body = observed.pop(0)
            assert m == "POST" and u == "https://api.upstream.test/v1/chunked"
            assert auth == "Bearer tok_py_secret_tls_99" and body == b"hello-world"
            assert any(e.kind == "egress_allow" and e.attributes.get("tls_intercept") == "true" and e.attributes.get("credential") == "upstream_api" for e in audit_events)

            # 1c. SNI mismatch inside intercepted CONNECT must abort TLS handshake and emit egress_deny
            with socket.create_connection(("127.0.0.1", proxy.port), timeout=10) as raw_sock:
                with client_ctx.wrap_socket(raw_sock, server_hostname="127.0.0.1") as outer_tls:
                    outer_tls.sendall(
                        f"CONNECT api.upstream.test:443 HTTP/1.1\r\nHost: api.upstream.test:443\r\nProxy-Authorization: Basic {basic}\r\n\r\n".encode("ascii")
                    )
                    _ = outer_tls.recv(512)
                    no_verify_ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
                    no_verify_ctx.check_hostname = False
                    no_verify_ctx.verify_mode = ssl.CERT_NONE
                    in_bio = ssl.MemoryBIO()
                    out_bio = ssl.MemoryBIO()
                    inner_bad = no_verify_ctx.wrap_bio(in_bio, out_bio, server_side=False, server_hostname="evil.attacker.test")
                    with pytest.raises((ssl.SSLError, EOFError, OSError)):
                        while True:
                            try:
                                inner_bad.do_handshake()
                                break
                            except ssl.SSLWantReadError:
                                d = out_bio.read()
                                if d:
                                    outer_tls.sendall(d)
                                chunk = outer_tls.recv(16384)
                                if not chunk:
                                    raise EOFError()
                                in_bio.write(chunk)
                            except ssl.SSLWantWriteError:
                                d = out_bio.read()
                                if d:
                                    outer_tls.sendall(d)
            # The proxy records the event after it sends the alert that ends the handshake.
            deadline = time.monotonic() + 5
            while not any("sni mismatch" in e.summary.lower() for e in audit_events) and time.monotonic() < deadline:
                time.sleep(0.01)
            assert any(e.kind == "egress_deny" and "sni mismatch" in e.summary.lower() for e in audit_events)

            # 1d. Host header mismatch inside intercepted CONNECT must return 403 and emit egress_deny
            with socket.create_connection(("127.0.0.1", proxy.port), timeout=10) as raw_sock:
                with client_ctx.wrap_socket(raw_sock, server_hostname="127.0.0.1") as outer_tls:
                    outer_tls.sendall(
                        f"CONNECT api.upstream.test:443 HTTP/1.1\r\nHost: api.upstream.test:443\r\nProxy-Authorization: Basic {basic}\r\n\r\n".encode("ascii")
                    )
                    _ = outer_tls.recv(512)
                    in_bio = ssl.MemoryBIO()
                    out_bio = ssl.MemoryBIO()
                    inner_obj = client_ctx.wrap_bio(in_bio, out_bio, server_side=False, server_hostname="api.upstream.test")
                    while True:
                        try:
                            inner_obj.do_handshake()
                            d = out_bio.read()
                            if d:
                                outer_tls.sendall(d)
                            break
                        except ssl.SSLWantReadError:
                            d = out_bio.read()
                            if d:
                                outer_tls.sendall(d)
                            chunk = outer_tls.recv(16384)
                            if not chunk:
                                raise EOFError()
                            in_bio.write(chunk)
                        except ssl.SSLWantWriteError:
                            d = out_bio.read()
                            if d:
                                outer_tls.sendall(d)
                    inner_obj.write(b"GET /steal HTTP/1.1\r\nHost: evil.attacker.test\r\n\r\n")
                    d = out_bio.read()
                    if d:
                        outer_tls.sendall(d)
                    resp_bytes = bytearray()
                    while True:
                        try:
                            part = inner_obj.read(4096)
                            if not part:
                                break
                            resp_bytes.extend(part)
                        except ssl.SSLWantReadError:
                            chunk = outer_tls.recv(16384)
                            if not chunk:
                                break
                            in_bio.write(chunk)
                        except ssl.SSLZeroReturnError:
                            break
                    assert resp_bytes.decode("utf-8").startswith("HTTP/1.1 403")
            assert any(e.kind == "egress_deny" and "host header mismatch" in e.summary.lower() for e in audit_events)

            # 1e. Plaintext http:// downgrade, port mismatch, and lowercase authorization replacement inside intercepted CONNECT
            from autoorg_core.sandbox_proxy import SandboxProxyOptions, parse_connect_authority, resolve_effective_external_proxy_url
            assert parse_connect_authority("a.com,DNS:victim.com:443") is None

            for bad_req in (
                b"GET http://api.upstream.test/v1/downgrade HTTP/1.1\r\nHost: api.upstream.test\r\n\r\n",
                b"GET https://api.upstream.test:8443/v1/port HTTP/1.1\r\nHost: api.upstream.test\r\n\r\n",
                b"GET /v1/hostport HTTP/1.1\r\nHost: api.upstream.test:8443\r\n\r\n",
            ):
                with socket.create_connection(("127.0.0.1", proxy.port), timeout=10) as raw_sock:
                    with client_ctx.wrap_socket(raw_sock, server_hostname="127.0.0.1") as outer_tls:
                        outer_tls.sendall(
                            f"CONNECT api.upstream.test:443 HTTP/1.1\r\nHost: api.upstream.test:443\r\nProxy-Authorization: Basic {basic}\r\n\r\n".encode("ascii")
                        )
                        _ = outer_tls.recv(512)
                        in_bio, out_bio = ssl.MemoryBIO(), ssl.MemoryBIO()
                        inner_obj = client_ctx.wrap_bio(in_bio, out_bio, server_side=False, server_hostname="api.upstream.test")
                        while True:
                            try:
                                inner_obj.do_handshake()
                                d = out_bio.read()
                                if d:
                                    outer_tls.sendall(d)
                                break
                            except ssl.SSLWantReadError:
                                d = out_bio.read()
                                if d:
                                    outer_tls.sendall(d)
                                chunk = outer_tls.recv(16384)
                                if not chunk:
                                    raise EOFError()
                                in_bio.write(chunk)
                            except ssl.SSLWantWriteError:
                                d = out_bio.read()
                                if d:
                                    outer_tls.sendall(d)
                        inner_obj.write(bad_req)
                        d = out_bio.read()
                        if d:
                            outer_tls.sendall(d)
                        resp_bytes = bytearray()
                        while True:
                            try:
                                part = inner_obj.read(4096)
                                if not part:
                                    break
                                resp_bytes.extend(part)
                            except ssl.SSLWantReadError:
                                chunk = outer_tls.recv(16384)
                                if not chunk:
                                    break
                                in_bio.write(chunk)
                            except ssl.SSLZeroReturnError:
                                break
                        assert resp_bytes.decode("utf-8").startswith("HTTP/1.1 403")

            # Lowercase authorization header must be replaced (not duplicated)
            with socket.create_connection(("127.0.0.1", proxy.port), timeout=10) as raw_sock:
                with client_ctx.wrap_socket(raw_sock, server_hostname="127.0.0.1") as outer_tls:
                    outer_tls.sendall(
                        f"CONNECT api.upstream.test:443 HTTP/1.1\r\nHost: api.upstream.test:443\r\nProxy-Authorization: Basic {basic}\r\n\r\n".encode("ascii")
                    )
                    _ = outer_tls.recv(512)
                    in_bio, out_bio = ssl.MemoryBIO(), ssl.MemoryBIO()
                    inner_obj = client_ctx.wrap_bio(in_bio, out_bio, server_side=False, server_hostname="api.upstream.test")
                    while True:
                        try:
                            inner_obj.do_handshake()
                            d = out_bio.read()
                            if d:
                                outer_tls.sendall(d)
                            break
                        except ssl.SSLWantReadError:
                            d = out_bio.read()
                            if d:
                                outer_tls.sendall(d)
                            chunk = outer_tls.recv(16384)
                            if not chunk:
                                raise EOFError()
                            in_bio.write(chunk)
                        except ssl.SSLWantWriteError:
                            d = out_bio.read()
                            if d:
                                outer_tls.sendall(d)
                    inner_obj.write(b"GET /v1/case HTTP/1.1\r\nHost: api.upstream.test\r\nauthorization: Bearer spoofed\r\n\r\n")
                    d = out_bio.read()
                    if d:
                        outer_tls.sendall(d)
                    while True:
                        try:
                            if not inner_obj.read(4096):
                                break
                        except ssl.SSLWantReadError:
                            chunk = outer_tls.recv(16384)
                            if not chunk:
                                break
                            in_bio.write(chunk)
                        except ssl.SSLZeroReturnError:
                            break
            _, _, auth_hdr, _ = observed.pop(0)
            assert auth_hdr == "Bearer tok_py_secret_tls_99"

            # proxy_public_url must not inject unauthenticated HTTP_PROXY into allow_all non-credentialed profiles; aca_sandbox + proxy_tls fails closed
            assert resolve_effective_external_proxy_url(
                SandboxProxyOptions(proxy_public_url="https://proxy.example.test"), sandbox_profile({"egress": "allow_all"}), None) is None
            aca_tls_mgr = AgentSandboxManager(
                sandbox_binding({"backend": "aca_sandbox", "endpoint": "http://127.0.0.1:9", "egress_enforced": True, "proxy_tls": True, "profiles": {"tls-mitm": profile}}),
                base_dir=tmp_path, threads=InMemoryThreadStore(), host_node="py-aca-tls",
            )
            try:
                with pytest.raises(SandboxError) as aca_exc:
                    aca_tls_mgr.acquire("AcaTlsPy", "t-aca", "tls-mitm", sandbox_profile(profile, "tls-mitm"))
                assert aca_exc.value.code == "PROVIDER_ERROR"
                assert "aca_sandbox" in str(aca_exc.value).lower()
            finally:
                aca_tls_mgr.close()
        finally:
            proxy.close()

        # 2. Shared pre-provisioned CA loaded via proxy_ca_cert + proxy_ca_key across two managers, and unpaired/non-CA fails closed
        shared_ca = ProxyCertificateAuthority.create_ephemeral("Shared Py Egress CA")
        try:
            ca_cert_p = tmp_path / "shared-ca.pem"
            ca_key_p = tmp_path / "shared-ca-key.pem"
            ca_cert_p.write_text(shared_ca.ca_cert_pem, encoding="utf-8")
            if shared_ca._ca_key_path is not None:
                ca_key_p.write_text(shared_ca._ca_key_path.read_text(encoding="utf-8"), encoding="utf-8")
            else:
                from cryptography.hazmat.primitives import serialization  # type: ignore[import-not-found]
                ca_key_p.write_bytes(
                    shared_ca._crypto_ca_key.private_bytes(
                        serialization.Encoding.PEM,
                        serialization.PrivateFormat.PKCS8,
                        serialization.NoEncryption(),
                    )
                )
            # Non-CA leaf cert must be rejected by load_from_pem_files
            leaf_c, leaf_k, _ = shared_ca.get_or_create_leaf_files("not-a-ca.test")
            with pytest.raises(SandboxError) as non_ca_exc:
                ProxyCertificateAuthority.load_from_pem_files(leaf_c, leaf_k)
            assert non_ca_exc.value.code == "PROVIDER_ERROR"
        finally:
            shared_ca.close()

        shared_cfg = {
            "backend": "local_dir",
            "root_dir": str(tmp_path / "sbx"),
            "trust_local_exec": True,
            "proxy_tls": True,
            "proxy_tls_intercept": "credentials",
            "proxy_ca_cert": str(ca_cert_p),
            "proxy_ca_key": str(ca_key_p),
            "profiles": {"tls-mitm": profile},
        }
        mgr1 = AgentSandboxManager(sandbox_binding(shared_cfg), base_dir=tmp_path, threads=InMemoryThreadStore(), host_node="py-node-1")
        mgr2 = AgentSandboxManager(sandbox_binding(shared_cfg), base_dir=tmp_path, threads=InMemoryThreadStore(), host_node="py-node-2")
        try:
            mgr1.acquire("A", "t1", "tls-mitm", sandbox_profile(profile, "tls-mitm"))
            mgr2.acquire("A", "t2", "tls-mitm", sandbox_profile(profile, "tls-mitm"))
            assert mgr1.egress_proxy is not None and mgr2.egress_proxy is not None
            assert mgr1.egress_proxy.ca_cert_pem == mgr2.egress_proxy.ca_cert_pem
        finally:
            mgr1.close()
            mgr2.close()

        bad_cfg = {
            "backend": "local_dir",
            "root_dir": str(tmp_path / "sbx-bad"),
            "trust_local_exec": True,
            "proxy_tls": True,
            "proxy_ca_cert": str(ca_cert_p),
            "profiles": {"tls-mitm": profile},
        }
        bad_mgr = AgentSandboxManager(sandbox_binding(bad_cfg), base_dir=tmp_path, threads=InMemoryThreadStore(), host_node="py-bad")
        try:
            with pytest.raises(SandboxError) as exc:
                bad_mgr.acquire("A", "t-bad", "tls-mitm", sandbox_profile(profile, "tls-mitm"))
            assert exc.value.code == "PROVIDER_ERROR"
            assert "proxy_ca_key" in str(exc.value)
        finally:
            bad_mgr.close()
    finally:
        os.environ.pop(secret_env, None)


def test_daytona_native_api_create_poll_exec_delete_snapshot_zsh_safe_workdir_and_readonly_seeds(tmp_path: Path) -> None:
    from autoorg_core.sandbox import safe_token
    from autoorg_core.sandbox_daytona import DaytonaSandboxProvider

    requests_log: list[tuple[str, str, str]] = []
    exec_payloads: list[dict] = []
    poll_count = {"n": 0}
    stop_ev = threading.Event()

    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(("127.0.0.1", 0))
    port = srv.getsockname()[1]
    srv.listen(16)
    srv.settimeout(0.2)
    base_url = f"http://127.0.0.1:{port}"

    def _handle(conn: socket.socket) -> None:
        with conn:
            try:
                method, target, _hdrs, body, _left = _read_raw_http_request(conn)
            except Exception:
                return
            body_text = body.decode("utf-8", errors="replace")
            requests_log.append((method, target, body_text))
            status = 200
            resp_obj: dict = {}

            if method == "POST" and target == "/sandbox":
                resp_obj = {"id": "daytona-py-42", "state": "creating"}
            elif method == "GET" and target == "/sandbox/daytona-py-42":
                poll_count["n"] += 1
                resp_obj = (
                    {"id": "daytona-py-42", "state": "starting"}
                    if poll_count["n"] < 2
                    else {"id": "daytona-py-42", "state": "started"}
                )
            elif method == "GET" and target == "/sandbox/daytona-py-42/toolbox-proxy-url":
                resp_obj = {"url": f"{base_url}/toolbox"}
            elif method == "POST" and target == "/toolbox/daytona-py-42/process/execute":
                doc = json.loads(body_text)
                exec_payloads.append(doc)
                cmd = str(doc.get("command") or "")
                if "wc -c" in cmd and "printf" in cmd:
                    resp_obj = {"exitCode": 0, "result": "f\t12\treadme.txt\nf\t5\tsecret.ro\n"}
                elif "echo hello-daytona" in cmd:
                    resp_obj = {"exitCode": 0, "result": "hello-daytona\n"}
                else:
                    resp_obj = {"exitCode": 0, "result": ""}
            elif method == "POST" and target == "/sandbox/daytona-py-42/snapshot":
                resp_obj = {"snapshotId": "snap-daytona-py-99"}
            elif method == "DELETE" and target == "/sandbox/daytona-py-42":
                resp_obj = {}
            else:
                status = 404
                resp_obj = {"message": "not found"}

            raw = json.dumps(resp_obj).encode("utf-8")
            conn.sendall(
                f"HTTP/1.1 {status} Status\r\nContent-Type: application/json\r\nContent-Length: {len(raw)}\r\nConnection: close\r\n\r\n".encode("ascii")
                + raw
            )

    def _serve() -> None:
        while not stop_ev.is_set():
            try:
                c, _ = srv.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            threading.Thread(target=_handle, args=(c,), daemon=True).start()

    srv_thread = threading.Thread(target=_serve, daemon=True)
    srv_thread.start()

    ro_seed = tmp_path / "secret.ro"
    ro_seed.write_text("readonly-data", encoding="utf-8")

    try:
        profile = {
            "image": "python:3.12-slim",
            "workdir": "/workspace",
            "egress": "allow_all",
            "seed_files": [{"src": str(ro_seed), "dest": "secret.ro", "readonly": True}],
        }
        cfg = {
            "backend": "daytona",
            "api_url": base_url,
            "api_key": "day-py-key",
            "target": "eu",
            "profiles": {"dev": profile},
        }
        mgr = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=InMemoryThreadStore())
        try:
            assert isinstance(mgr.provider, DaytonaSandboxProvider)
            sbx, lease, created, _ = mgr.acquire("Worker", "th-1", "dev", sandbox_profile(profile, "dev"))
            assert created is True
            assert lease.sandbox_id == "daytona-py-42"
            assert poll_count["n"] >= 2

            create_body = next(json.loads(b) for m, t, b in requests_log if m == "POST" and t == "/sandbox")
            assert create_body["target"] == "eu"
            dockerfile = create_body["buildInfo"]["dockerfileContent"]
            assert "FROM python:3.12-slim" in dockerfile
            assert "WORKDIR /workspace" in dockerfile
            assert create_body["labels"]["autoorg.dev/agent"] == safe_token("Worker")
            assert any(m == "GET" and t == "/sandbox/daytona-py-42/toolbox-proxy-url" for m, t, _ in requests_log)

            res = sbx.exec("echo hello-daytona", timeout_sec=15)
            assert res.exit_code == 0
            assert res.stdout == "hello-daytona\n"
            assert res.timed_out is False

            files = sbx.list_files(".")
            assert len(files) == 2
            assert any(f.path == "secret.ro" and f.readonly for f in files)

            assert len(exec_payloads) >= 5
            assert all(str(p["command"]).startswith("/bin/sh -c ") for p in exec_payloads)
            assert any(p.get("cwd") == "/" and "mkdir -p" in str(p["command"]) for p in exec_payloads)
            assert any("chmod a-w" in str(p["command"]) and "/workspace/secret.ro" in str(p["command"]) for p in exec_payloads)

            with pytest.raises(SandboxError) as ro_exc:
                sbx.write_file_text("secret.ro", "mutated")
            assert ro_exc.value.code == "READ_ONLY_VIOLATION"

            snap_lease = mgr.snapshot("Worker", "th-1")
            assert snap_lease is not None and snap_lease.snapshot_id == "snap-daytona-py-99"
            assert any(m == "POST" and t == "/sandbox/daytona-py-42/snapshot" for m, t, _ in requests_log)

            assert mgr.destroy("Worker", "th-1", purge_workspace=True) is True
            assert any(m == "DELETE" and t == "/sandbox/daytona-py-42" for m, t, _ in requests_log)
        finally:
            mgr.close()
    finally:
        stop_ev.set()
        srv.close()
        srv_thread.join(timeout=2)


def test_daytona_stale_lease_recovery_reap_idle_and_timed_out(tmp_path: Path) -> None:
    from datetime import datetime, timedelta, timezone

    counters = {"day": 0}
    dead_day: dict[str, int] = {}
    deleted_day: list[str] = []
    snapshotted_day: list[str] = []
    stop_ev = threading.Event()

    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(("127.0.0.1", 0))
    port = srv.getsockname()[1]
    srv.listen(16)
    srv.settimeout(0.2)
    base_url = f"http://127.0.0.1:{port}"

    def _handle(conn: socket.socket) -> None:
        with conn:
            try:
                method, target, _hdrs, body, _left = _read_raw_http_request(conn)
            except Exception:
                return
            body_text = body.decode("utf-8", errors="replace")
            status = 200
            resp_obj: dict = {}

            if method == "POST" and target == "/sandbox":
                counters["day"] += 1
                sid = f"day-{counters['day']}"
                resp_obj = {"id": sid, "state": "started", "toolboxProxyUrl": f"{base_url}/toolbox"}
            elif method == "POST" and target.startswith("/toolbox/") and target.endswith("/process/execute"):
                sid = target.split("/")[2]
                if sid in dead_day:
                    status = dead_day[sid]
                    resp_obj = {"message": "The sandbox was not found"}
                else:
                    doc = json.loads(body_text)
                    cmd = str(doc.get("command") or "")
                    if "HANG_CLIENT" in cmd:
                        stop_ev.wait(timeout=6.0)
                        return
                    if "SERVER_TIMEOUT_JSON" in cmd:
                        resp_obj = {"exitCode": 124, "result": "command timed out", "timedOut": True}
                    elif "SERVER_TIMEOUT_504" in cmd:
                        status = 504
                        resp_obj = {"message": "Gateway Timeout"}
                    else:
                        resp_obj = {"exitCode": 0, "result": f"ok:{sid}"}
            elif method == "POST" and target.startswith("/sandbox/") and target.endswith("/snapshot"):
                sid = target.split("/")[2]
                snapshotted_day.append(sid)
                resp_obj = {"snapshotId": f"snap-{sid}"}
            elif method == "DELETE" and target.startswith("/sandbox/"):
                sid = target.split("/")[2]
                deleted_day.append(sid)
                resp_obj = {}

            raw = json.dumps(resp_obj).encode("utf-8")
            conn.sendall(
                f"HTTP/1.1 {status} Status\r\nContent-Type: application/json\r\nContent-Length: {len(raw)}\r\nConnection: close\r\n\r\n".encode("ascii")
                + raw
            )

    def _serve() -> None:
        while not stop_ev.is_set():
            try:
                c, _ = srv.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            threading.Thread(target=_handle, args=(c,), daemon=True).start()

    srv_thread = threading.Thread(target=_serve, daemon=True)
    srv_thread.start()

    try:
        profile = {"image": "python:3.12-slim", "egress": "allow_all"}
        day_cfg = {
            "backend": "daytona",
            "api_url": base_url,
            "idle_ttl_minutes": 10,
            "snapshot_on_idle": True,
            "profiles": {"p": profile},
        }
        mgr = AgentSandboxManager(sandbox_binding(day_cfg), base_dir=tmp_path, threads=InMemoryThreadStore())
        try:
            sbx, _, _, _ = mgr.acquire("Worker", "th-rec", "p", sandbox_profile(profile, "p"))
            assert sbx.sandbox_id == "day-1"
            assert sbx.exec("echo hi").stdout == "ok:day-1"

            # Stale-lease 404 recovery
            dead_day["day-1"] = 404
            rec = sbx.exec("echo recovered")
            assert rec.exit_code == 0
            assert rec.stdout == "ok:day-2"
            assert sbx.sandbox_id == "day-2"
            assert mgr.lease_store.load("Worker", "th-rec").sandbox_id == "day-2"

            # timed_out propagation: JSON, HTTP 504, and client timeout
            to_json = sbx.exec("SERVER_TIMEOUT_JSON", timeout_sec=2)
            assert to_json.timed_out is True and to_json.exit_code != 0

            to_504 = sbx.exec("SERVER_TIMEOUT_504", timeout_sec=2)
            assert to_504.timed_out is True and to_504.exit_code != 0

            to_client = sbx.exec("HANG_CLIENT", timeout_sec=1)
            assert to_client.timed_out is True and to_client.exit_code != 0

            # reap_idle respects active turns and snapshots before deleting
            sbx_idle, idle_lease, _, _ = mgr.acquire("Worker", "th-idle", "p", sandbox_profile(profile, "p"))
            assert sbx_idle.sandbox_id == "day-3"
            idle_lease.last_active_utc = (datetime.now(timezone.utc) - timedelta(hours=2)).isoformat().replace("+00:00", "Z")
            mgr.lease_store.save(idle_lease)

            mgr.begin_turn("Worker", "th-idle")
            assert mgr.reap_idle() == 0
            mgr.end_turn("Worker", "th-idle")

            assert mgr.reap_idle() == 1
            assert "day-3" in snapshotted_day
            assert "day-3" in deleted_day
            archived = mgr.lease_store.load("Worker", "th-idle")
            assert archived is not None and archived.state == "archived" and archived.snapshot_id == "snap-day-3"

            # A 502 from the toolbox proxy also means the sandbox is gone
            dead_day["day-2"] = 502
            assert sbx.exec("echo after-502").stdout == "ok:day-4"

            # A handle kept after an explicit destroy must not bring the sandbox back
            assert mgr.destroy("Worker", "th-rec") is True
            dead_day["day-4"] = 404
            with pytest.raises(SandboxError, match="has been destroyed"):
                sbx.exec("echo zombie")
            assert counters["day"] == 4

            # Nor may it replace the sandbox that a later acquire created
            new_sbx, _, _, _ = mgr.acquire("Worker", "th-rec", "p", sandbox_profile(profile, "p"))
            assert new_sbx.sandbox_id == "day-5"
            with pytest.raises(SandboxError, match="obsolete"):
                sbx.exec("echo zombie")
            with pytest.raises(SandboxError, match="obsolete"):
                sbx.snapshot()
            sbx.destroy(purge_workspace=True)
            assert new_sbx.exec("echo hi").stdout == "ok:day-5"
            assert mgr.lease_store.load("Worker", "th-rec").sandbox_id == "day-5"
        finally:
            mgr.close()
    finally:
        stop_ev.set()
        srv.close()
        srv_thread.join(timeout=2)


def test_daytona_stopped_sandbox_restarts_or_replaces_on_acquire_and_exec(tmp_path: Path) -> None:
    counters = {"seq": 0}
    states: dict[str, str] = {}
    fail_start_ids: set[str] = set()
    omit_toolbox_url_ids: set[str] = set()
    toolbox_prefixes: dict[str, str] = {}
    start_calls: list[str] = []
    deleted_ids: list[str] = []
    toolbox_fetch_calls: list[str] = []
    exec_targets: list[str] = []
    starting_polls: dict[str, int] = {}
    stopping_polls: dict[str, int] = {}
    stop_ev = threading.Event()

    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(("127.0.0.1", 0))
    port = srv.getsockname()[1]
    srv.listen(16)
    srv.settimeout(0.2)
    base_url = f"http://127.0.0.1:{port}"

    def _handle(conn: socket.socket) -> None:
        with conn:
            try:
                method, target, _hdrs, _body, _left = _read_raw_http_request(conn)
            except Exception:
                return
            status = 200
            resp_obj: dict = {}

            if method == "POST" and target == "/sandbox":
                counters["seq"] += 1
                sid = f"day-stop-{counters['seq']}"
                states[sid] = "started"
                toolbox_prefixes[sid] = "/toolbox"
                resp_obj = {"id": sid, "state": "started", "toolboxProxyUrl": f"{base_url}/toolbox"}
            elif method == "GET" and target.startswith("/sandbox/") and target.endswith("/toolbox-proxy-url"):
                sid = target.split("/")[2]
                toolbox_fetch_calls.append(sid)
                prefix = toolbox_prefixes.get(sid, "/toolbox")
                resp_obj = {"url": f"{base_url}{prefix}"}
            elif method == "GET" and target.startswith("/sandbox/"):
                sid = target.split("/")[2]
                st = states.get(sid)
                if st is None:
                    status = 404
                    resp_obj = {"message": "not found"}
                else:
                    if st == "starting":
                        starting_polls[sid] = starting_polls.get(sid, 0) + 1
                        if starting_polls[sid] >= 2:
                            st = "started"
                            states[sid] = st
                    elif st == "stopping":
                        stopping_polls[sid] = stopping_polls.get(sid, 0) + 1
                        if stopping_polls[sid] >= 2:
                            st = "stopped"
                            states[sid] = st
                    resp_obj = {"id": sid, "state": st}
                    if sid not in omit_toolbox_url_ids:
                        prefix = toolbox_prefixes.get(sid, "/toolbox")
                        resp_obj["toolboxProxyUrl"] = f"{base_url}{prefix}"
            elif method == "POST" and target.startswith("/sandbox/") and target.endswith("/start"):
                sid = target.split("/")[2]
                start_calls.append(sid)
                if sid in fail_start_ids:
                    status = 500
                    resp_obj = {"message": "cannot start stopped sandbox"}
                else:
                    starting_polls[sid] = 0
                    states[sid] = "starting"
                    resp_obj = {"id": sid, "state": "starting"}
                    if sid not in omit_toolbox_url_ids:
                        prefix = toolbox_prefixes.get(sid, "/toolbox")
                        resp_obj["toolboxProxyUrl"] = f"{base_url}{prefix}"
            elif method == "DELETE" and target.startswith("/sandbox/"):
                sid = target.split("/")[2]
                deleted_ids.append(sid)
                states.pop(sid, None)
                resp_obj = {}
            elif method == "POST" and target.endswith("/process/execute"):
                exec_targets.append(target)
                sid = target.split("/")[2]
                if states.get(sid) != "started":
                    status = 400
                    resp_obj = {
                        "message": "bad request: failed to resolve container IP after 3 attempts: no IP address found. Is the Sandbox started?"
                    }
                else:
                    resp_obj = {"exitCode": 0, "result": f"ok:{sid}"}

            raw = json.dumps(resp_obj).encode("utf-8")
            conn.sendall(
                f"HTTP/1.1 {status} Status\r\nContent-Type: application/json\r\nContent-Length: {len(raw)}\r\nConnection: close\r\n\r\n".encode("ascii")
                + raw
            )

    def _serve() -> None:
        while not stop_ev.is_set():
            try:
                c, _ = srv.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            threading.Thread(target=_handle, args=(c,), daemon=True).start()

    srv_thread = threading.Thread(target=_serve, daemon=True)
    srv_thread.start()

    try:
        profile = {"image": "python:3.12-slim", "egress": "allow_all"}
        deny_profile = {"image": "python:3.12-slim", "egress": "deny_all"}
        cfg = {
            "backend": "daytona",
            "api_url": base_url,
            "profiles": {"p": profile},
        }
        mgr = AgentSandboxManager(sandbox_binding(cfg), base_dir=tmp_path, threads=InMemoryThreadStore())
        try:
            # 1. Initial acquire creates day-stop-1
            sbx1, _, created1, _ = mgr.acquire("Worker", "th-stop", "p", sandbox_profile(profile, "p"))
            assert created1 is True
            assert sbx1.sandbox_id == "day-stop-1"
            assert sbx1.exec("echo 1").stdout == "ok:day-stop-1"

            # 2. Policy mismatch on a stopped sandbox rejects BEFORE calling POST /sandbox/{id}/start
            states["day-stop-1"] = "stopped"
            with pytest.raises(SandboxError):
                mgr.acquire("Worker", "th-stop", "p", sandbox_profile(deny_profile, "p"))
            assert "day-stop-1" not in start_calls
            assert states["day-stop-1"] == "stopped"

            # 3. Sandbox stops externally and start/poll omit toolboxProxyUrl -> restarts via POST /sandbox/{id}/start and refreshes URL via /toolbox-proxy-url
            omit_toolbox_url_ids.add("day-stop-1")
            toolbox_prefixes["day-stop-1"] = "/toolbox-v2"
            sbx2, _, created2, _ = mgr.acquire("Worker", "th-stop", "p", sandbox_profile(profile, "p"))
            assert created2 is False
            assert sbx2.sandbox_id == "day-stop-1"
            assert "day-stop-1" in start_calls
            assert "day-stop-1" in toolbox_fetch_calls
            assert states["day-stop-1"] == "started"
            assert sbx2.exec("echo 2").stdout == "ok:day-stop-1"
            assert "/toolbox-v2/day-stop-1/process/execute" in exec_targets

            # 4. Already-starting sandbox whose poll omits toolboxProxyUrl also refreshes via /toolbox-proxy-url
            starting_polls["day-stop-1"] = 0
            states["day-stop-1"] = "starting"
            toolbox_prefixes["day-stop-1"] = "/toolbox-v3"
            sbx_starting, _, created_starting, _ = mgr.acquire("Worker", "th-stop", "p", sandbox_profile(profile, "p"))
            assert created_starting is False
            assert sbx_starting.exec("echo 2b").stdout == "ok:day-stop-1"
            assert "/toolbox-v3/day-stop-1/process/execute" in exec_targets

            # 5. Sandbox stops and cannot be started -> acquire replaces with day-stop-2 and deletes old day-stop-1
            states["day-stop-1"] = "stopped"
            fail_start_ids.add("day-stop-1")
            sbx3, _, created3, _ = mgr.acquire("Worker", "th-stop", "p", sandbox_profile(profile, "p"))
            assert created3 is True
            assert sbx3.sandbox_id == "day-stop-2"
            assert mgr.lease_store.load("Worker", "th-stop").sandbox_id == "day-stop-2"
            assert "day-stop-1" in deleted_ids
            assert sbx3.exec("echo 3").stdout == "ok:day-stop-2"

            # 6. Sandbox stops mid-turn -> exec hits HTTP 400 "Is the Sandbox started?", restarts day-stop-2, and retries on same sandbox
            states["day-stop-2"] = "stopped"
            res_restarted = sbx3.exec("echo 4")
            assert res_restarted.exit_code == 0
            assert res_restarted.stdout == "ok:day-stop-2"
            assert sbx3.sandbox_id == "day-stop-2"
            assert "day-stop-2" in start_calls

            # 7. Sandbox stops mid-turn and start fails -> exec replaces with day-stop-3, deletes old day-stop-2, and retries
            states["day-stop-2"] = "stopped"
            fail_start_ids.add("day-stop-2")
            res_replaced = sbx3.exec("echo 5")
            assert res_replaced.exit_code == 0
            assert res_replaced.stdout == "ok:day-stop-3"
            assert sbx3.sandbox_id == "day-stop-3"
            assert mgr.lease_store.load("Worker", "th-stop").sandbox_id == "day-stop-3"
            assert "day-stop-2" in deleted_ids

            # 8. Sandbox in transitional "stopping" state during acquire waits until stopped, then starts day-stop-3
            stopping_polls["day-stop-3"] = 0
            states["day-stop-3"] = "stopping"
            sbx4, _, created4, _ = mgr.acquire("Worker", "th-stop", "p", sandbox_profile(profile, "p"))
            assert created4 is False
            assert sbx4.sandbox_id == "day-stop-3"
            assert states["day-stop-3"] == "started"
            assert sbx4.exec("echo 6").stdout == "ok:day-stop-3"

            # 9. A handle kept after a destroy does not restart the sandbox, even while the backend still reports it as stopped
            assert mgr.destroy("Worker", "th-stop") is True
            states["day-stop-3"] = "stopped"
            starts_before = len(start_calls)
            with pytest.raises(SandboxError, match="has been destroyed"):
                sbx4.exec("echo 7")
            assert len(start_calls) == starts_before
            assert mgr.lease_store.load("Worker", "th-stop").state == "terminated"
        finally:
            mgr.close()
    finally:
        stop_ev.set()
        srv.close()
        srv_thread.join(timeout=2)

