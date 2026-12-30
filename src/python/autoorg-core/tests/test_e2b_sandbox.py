from __future__ import annotations

import base64
import json
import socket
from urllib.error import HTTPError
from urllib.parse import urlparse

import pytest

from autoorg_core.sandbox import SandboxError, ThreadBackedSandboxLeaseStore, create_sandbox_provider
from autoorg_core.sandbox_e2b import E2BSandboxProvider
from autoorg_core.thread_store import InMemoryThreadStore

from autoorg_core.bindings import SandboxProfileEntry
from sandbox_tables import sandbox_binding, sandbox_profile


def _frame(payload: dict, flags: int = 0) -> bytes:
    encoded = json.dumps(payload, separators=(",", ":")).encode()
    return bytes([flags]) + len(encoded).to_bytes(4, "big") + encoded


def _start_response(*events: dict, terminal: dict | None = None) -> bytes:
    data = b"".join(_frame({"event": event}) for event in events)
    if terminal is not None:
        data += _frame(terminal, 2)
    return data


class _Response:
    def __init__(self, data: bytes = b"", *, timeout_after: int | None = None):
        self.data = data
        self.offset = 0
        self.timeout_after = timeout_after
        self.read_count = 0

    def read(self, size: int = -1) -> bytes:
        self.read_count += 1
        if self.timeout_after is not None and self.read_count > self.timeout_after:
            raise socket.timeout("mock process timeout")
        if size < 0:
            size = len(self.data) - self.offset
        end = min(self.offset + size, len(self.data))
        value = self.data[self.offset:end]
        self.offset = end
        return value

    def __enter__(self):
        return self

    def __exit__(self, *_args):
        return False


def _headers(request) -> dict[str, str]:
    return {key.lower(): value for key, value in request.header_items()}


def _payload(request) -> dict:
    return json.loads(request.data.decode())


def _provider(opener, *, config: dict | None = None) -> E2BSandboxProvider:
    return E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}, **(config or {})}),
        base_dir=None,
        lease_store=ThreadBackedSandboxLeaseStore(InMemoryThreadStore()),
        file_store=None,
        host_node="tests",
        http_open=opener,
    )


def test_e2b_create_connect_execution_pause_delete_and_daytona_routing() -> None:
    requests = []

    def opener(request, timeout=0):
        path = urlparse(request.full_url).path
        requests.append((request, timeout))
        if path == "/v2/sandboxes":
            return _Response(json.dumps({"sandboxID": "sbx-1", "envdAccessToken": "token-1", "domain": "unused"}).encode())
        if path.endswith("/connect"):
            return _Response(json.dumps({"sandboxID": "sbx-1", "envdAccessToken": "token-2"}).encode())
        if path == "/process.Process/Start":
            body = json.loads(request.data[5:].decode())
            if body["process"]["cmd"] == "/bin/mkdir":
                events = ({"start": {"pid": 20}}, {"end": {"exit_code": 0}})
            else:
                events = (
                    {"start": {"pid": 21}},
                    {"data": {"stdout": base64.b64encode(b"hello").decode(), "stderr": base64.b64encode(b"warn").decode()}},
                    {"end": {"exit_code": 7, "exited": True, "status": "exited"}},
                )
            return _Response(_start_response(*events, terminal={}))
        if path.endswith("/pause"):
            return _Response()
        if request.get_method() == "DELETE":
            return _Response()
        raise AssertionError(f"unhandled {request.get_method()} {path}")

    provider = _provider(opener, config={"api_url": "https://api.mock", "timeout_seconds": 90})
    assert isinstance(provider, E2BSandboxProvider)
    profile = {
        "image": "configured-template",
        "workdir": "/workspace/unsafe ; value",
        "egress": "proxy_only",
        "allowed_hosts": ["*.example.org", "registry.example:443"],
        "env": {"PROFILE_VALUE": "yes"},
        "persist_user_toolchains": False,
    }
    try:
        sandbox, lease, created, resumed = provider.acquire("Agent", "thread-1", "profile", sandbox_profile(profile, "profile"))
        assert created and not resumed
        assert lease.sandbox_id == "sbx-1"
        assert set(lease.metadata.keys()) == {"networkPolicyHash"}
        assert "envdAccessToken" not in str(lease.to_dict())

        create_request = requests[0][0]
        assert (create_request.get_method(), urlparse(create_request.full_url).path) == ("POST", "/v2/sandboxes")
        assert create_request.full_url == "https://api.mock/v2/sandboxes"
        assert _headers(create_request)["x-api-key"] == "test-key"
        assert _payload(create_request) == {
            "templateID": "configured-template",
            "timeout": 90,
            "envVars": {"PROFILE_VALUE": "yes"},
            "allow_internet_access": False,
            "network": {
                "allowOut": ["*.example.org", "registry.example:443"],
                "denyOut": ["0.0.0.0/0"],
            },
        }

        mkdir_request = next(req for req, _ in requests if urlparse(req.full_url).path == "/process.Process/Start")
        mkdir_body = json.loads(mkdir_request.data[5:].decode())
        assert mkdir_body == {
            "process": {
                "cmd": "/bin/mkdir",
                "args": ["-p", "/workspace/unsafe ; value"],
                "envs": {"PROFILE_VALUE": "yes"},
                "cwd": "/",
            },
            "stdin": False,
        }
        assert len(mkdir_request.data[:5]) == 5 and mkdir_request.data[0] == 0
        assert int.from_bytes(mkdir_request.data[1:5], "big") == len(mkdir_request.data[5:])
        headers = _headers(mkdir_request)
        assert headers["connect-protocol-version"] == "1"
        assert headers["content-type"] == "application/connect+json"
        assert headers["e2b-sandbox-id"] == "sbx-1"
        assert headers["e2b-sandbox-port"] == "49983"
        assert headers["x-access-token"] == "token-1"
        assert "unused" not in mkdir_request.full_url

        result = sandbox.exec("printf '%s' safe | cat", working_directory=".")
        assert (result.exit_code, result.stdout, result.stderr) == (7, "hello", "warn")
        command_body = json.loads(requests[-1][0].data[5:].decode())
        assert command_body["process"]["cmd"] == "/bin/sh"
        assert command_body["process"]["args"] == ["-c", "printf '%s' safe | cat"]
        assert command_body["process"]["cwd"] == "/workspace/unsafe ; value"

        paused = sandbox.snapshot()
        assert paused.state == "snapshotted"
        pause_request = next(req for req, _ in requests if urlparse(req.full_url).path.endswith("/pause"))
        assert pause_request.get_method() == "POST"
        assert urlparse(pause_request.full_url).path == "/sandboxes/sbx-1/pause"
        assert _payload(pause_request) == {"memory": True}
        assert _headers(pause_request)["x-api-key"] == "test-key"

        resumed_sandbox, _, created_again, _ = provider.acquire("Agent", "thread-1", "profile", sandbox_profile(profile, "profile"))
        assert not created_again
        connect_request = next(req for req, _ in requests if urlparse(req.full_url).path.endswith("/connect"))
        assert urlparse(connect_request.full_url).path == "/v2/sandboxes/sbx-1/connect"
        assert connect_request.get_method() == "POST"
        assert _headers(connect_request)["x-api-key"] == "test-key"
        resumed_sandbox.exec("true")
        assert _headers(requests[-1][0])["x-access-token"] == "token-2"

        assert provider.destroy("Agent", "thread-1", purge_workspace=True)
        delete_request = next(req for req, _ in requests if req.get_method() == "DELETE")
        assert urlparse(delete_request.full_url).path == "/sandboxes/sbx-1"
        assert _headers(delete_request)["x-api-key"] == "test-key"

        from autoorg_core.sandbox_daytona import DaytonaSandboxProvider

        daytona = create_sandbox_provider(
            sandbox_binding({"backend": "daytona"}),
            base_dir=None,
            lease_store=ThreadBackedSandboxLeaseStore(InMemoryThreadStore()),
        )
        assert isinstance(daytona, DaytonaSandboxProvider)
        assert daytona.backend_name == "daytona"
        daytona.close()
        e2b_route = create_sandbox_provider(
            sandbox_binding({"backend": "e2b", "api_key": "test-key"}),
            base_dir=None,
            lease_store=ThreadBackedSandboxLeaseStore(InMemoryThreadStore()),
        )
        assert isinstance(e2b_route, E2BSandboxProvider)
        e2b_route.close()
    finally:
        provider.close()


def test_e2b_terminal_connect_error_is_reported() -> None:
    def opener(request, timeout=0):
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            return _Response(b'{"sandboxID":"sbx-err","envdAccessToken":"token"}')
        if path == "/process.Process/Start":
            body = json.loads(request.data[5:].decode())
            if body["process"]["cmd"] == "/bin/mkdir":
                return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exit_code": 0}}, terminal={}))
            return _Response(
                _start_response(
                    {"start": {"pid": 2}},
                    {"end": {"exit_code": 0}},
                    terminal={"error": {"code": "permission_denied", "message": "blocked"}},
                )
            )
        raise AssertionError(path)

    provider = _provider(opener)
    try:
        sandbox, _, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "template", "egress": "allow_all"}, "profile"))
        with pytest.raises(SandboxError, match="permission_denied.*blocked"):
            sandbox.exec("false")
    finally:
        provider.close()


def test_e2b_failed_new_sandbox_acquisition_deletes_remote_sandbox() -> None:
    requests = []

    def opener(request, timeout=0):
        requests.append(request)
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            return _Response(b'{"sandboxID":"sbx-cleanup","envdAccessToken":"token"}')
        if path == "/process.Process/Start":
            return _Response(_start_response(
                {"start": {"pid": 1}},
                {"end": {"exit_code": 1, "exited": True, "status": "failed"}},
            ))
        if request.get_method() == "DELETE":
            return _Response()
        raise AssertionError(f"unhandled {request.get_method()} {path}")

    provider = _provider(opener)
    try:
        with pytest.raises(SandboxError):
            provider.acquire(
                "Agent",
                "thread-cleanup",
                "profile",
                sandbox_profile({"image": "template", "workdir": "/workspace"}, "profile"),
            )
        delete = next(request for request in requests if request.get_method() == "DELETE")
        assert urlparse(delete.full_url).path == "/sandboxes/sbx-cleanup"
        assert _headers(delete)["x-api-key"] == "test-key"
    finally:
        provider.close()


def test_e2b_timeout_terminates_started_process() -> None:
    signal_requests = []

    def opener(request, timeout=0):
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            return _Response(b'{"sandboxID":"sbx-timeout","envdAccessToken":"token"}')
        if path == "/process.Process/Start":
            body = json.loads(request.data[5:].decode())
            if body["process"]["cmd"] == "/bin/mkdir":
                return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exit_code": 0}}, terminal={}))
            start = _frame({"event": {"start": {"pid": 123}}})
            return _Response(start, timeout_after=2)
        if path == "/process.Process/SendSignal":
            signal_requests.append(_payload(request))
            return _Response(b"{}")
        raise AssertionError(path)

    provider = _provider(opener)
    try:
        sandbox, _, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "template"}, "profile"))
        result = sandbox.exec("sleep 100", timeout_sec=1)
        assert result.timed_out
        assert result.exit_code == -1
        assert [item["signal"] for item in signal_requests] == ["SIGNAL_SIGTERM", "SIGNAL_SIGKILL"]
        assert all(item["process"] == {"pid": 123} for item in signal_requests)
    finally:
        provider.close()


def test_e2b_api_http_errors_propagate() -> None:
    def opener(request, timeout=0):
        raise HTTPError(request.full_url, 401, "unauthorized", None, None)

    provider = _provider(opener)
    try:
        with pytest.raises(SandboxError, match="HTTP 401"):
            provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "template"}, "profile"))
    finally:
        provider.close()


def test_e2b_deny_all_and_invalid_egress_fail_closed() -> None:
    calls = []

    def opener(request, timeout=0):
        calls.append(request)
        if urlparse(request.full_url).path == "/v2/sandboxes":
            return _Response(b'{"sandboxID":"sbx-policy","envdAccessToken":"token"}')
        return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exit_code": 0}}, terminal={}))

    provider = _provider(opener)
    try:
        provider.acquire("Agent", "deny", "profile", sandbox_profile({"image": "template", "egress": "deny_all"}, "profile"))
        create = next(req for req in calls if urlparse(req.full_url).path == "/v2/sandboxes")
        payload = _payload(create)
        assert payload["templateID"] == "template"
        assert payload["timeout"] == 300
        assert isinstance(payload["envVars"], dict)
        assert payload["allow_internet_access"] is False
        assert payload["network"] == {
            "allowOut": [],
            "denyOut": ["0.0.0.0/0"],
        }
        with pytest.raises(SandboxError, match="Unsupported E2B egress"):
            provider.acquire("Agent", "bad", "profile", SandboxProfileEntry("profile", image="template", egress="unrestricted-ish"))
        assert len([req for req in calls if urlparse(req.full_url).path == "/v2/sandboxes"]) == 1
    finally:
        provider.close()


def test_e2b_proxy_host_cidr_firewall_lease_token_and_ca_provisioning() -> None:
    from autoorg_core.sandbox import SandboxRuntimeHooks

    calls = []
    process_cmds: list[str] = []

    def opener(request, timeout=0):
        calls.append(request)
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            return _Response(b'{"sandboxID":"sbx-px","envdAccessToken":"token"}')
        if path == "/process.Process/Start":
            frame = json.loads(request.data[5:].decode("utf-8"))
            proc = frame["process"]
            process_cmds.append(f'{proc["cmd"]} {" ".join(proc.get("args") or [])}')
        return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exit_code": 0}}, terminal={}))

    hooks = SandboxRuntimeHooks(
        "aorg_px_tok123",
        {
            "HTTP_PROXY": "https://aorg:aorg_px_tok123@proxy.example.test:8888",
            "HTTPS_PROXY": "https://aorg:aorg_px_tok123@proxy.example.test:8888",
            "AORG_CRED_GATEWAY_GITHUB": "https://proxy.example.test:8888/_aorg_gateway/github",
            "SSL_CERT_FILE": "/tmp/.aorg-proxy-ca-bundle.pem",
        },
        {},
        lambda: None,
        proxy_ca_pem="-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----\n",
    )
    provider = E2BSandboxProvider(
        sandbox_binding({"api_key": "test-key", "proxy_public_url": "https://proxy.example.test:8888", "proxy_tls": True}),
        base_dir=None,
        lease_store=ThreadBackedSandboxLeaseStore(InMemoryThreadStore()),
        attach_runtime_hooks=lambda *_args: hooks,
        http_open=opener,
    )
    provider._proxy_host_resolver = lambda _h: ["198.51.100.20", "198.51.100.10", "127.0.0.1"]
    try:
        provider.acquire(
            "Agent",
            "px",
            "profile",
            sandbox_profile({
                "image": "template",
                "egress": "proxy_only",
                "allowed_hosts": ["example.com"],
                "credentials": [{"name": "github", "hosts": ["api.github.com"], "secret_env": "SECRET_ENV"}],
                "env": {"SECRET_ENV": "scrub-me"},
            }, "profile"),
        )
        create = next(req for req in calls if urlparse(req.full_url).path == "/v2/sandboxes")
        payload = _payload(create)
        assert payload["allow_internet_access"] is False
        assert payload["network"] == {
            "allowOut": ["198.51.100.10/32", "198.51.100.20/32"],
            "denyOut": ["0.0.0.0/0"],
        }
        assert payload["envVars"]["HTTP_PROXY"] == "https://aorg:aorg_px_tok123@proxy.example.test:8888"
        assert "SECRET_ENV" not in payload["envVars"]
        assert any("/tmp/.aorg-proxy-ca-bundle.pem" in c for c in process_cmds)
    finally:
        provider.close()


def test_e2b_proto3_omitted_exit_code_and_nonzero_end_error() -> None:
    calls = 0

    def opener(request, timeout=0):
        nonlocal calls
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            return _Response(b'{"sandboxID":"sbx-p3","envdAccessToken":"token"}')
        if path == "/process.Process/Start":
            calls += 1
            if calls == 1:
                return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True, "status": "exit status 0"}}, terminal={}))
            if calls == 2:
                return _Response(_start_response(
                    {"start": {"pid": 2}},
                    {"data": {"stdout": base64.b64encode(b"ok").decode()}},
                    {"end": {"exited": True, "status": "exit status 0"}},
                    terminal={},
                ))
            if calls == 3:
                return _Response(_start_response(
                    {"start": {"pid": 3}},
                    {"end": {"exitCode": 44, "exited": True, "status": "exit status 44", "error": "exit status 44"}},
                    terminal={},
                ))
            return _Response(_start_response(
                {"start": {"pid": 4}},
                {"end": {"exited": True, "error": "exit status 127"}},
                terminal={},
            ))
        raise AssertionError(path)

    provider = _provider(opener)
    try:
        sandbox, _, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "base", "egress": "allow_all"}, "profile"))
        ok = sandbox.exec("echo ok")
        assert ok.exit_code == 0
        assert ok.stdout == "ok"

        with pytest.raises(SandboxError) as exc_info:
            sandbox.read_file_bytes("missing.txt")
        assert exc_info.value.code == "NOT_FOUND"

        missing = sandbox.exec("no-such-cmd")
        assert missing.exit_code == 127
    finally:
        provider.close()


def test_e2b_ensure_workdir_falls_back_to_sudo_on_permission_denied() -> None:
    started = []

    def opener(request, timeout=0):
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            return _Response(b'{"sandboxID":"sbx-sudo","envdAccessToken":"token"}')
        if path == "/process.Process/Start":
            proc = json.loads(request.data[5:].decode())["process"]
            started.append((proc["cmd"], proc["args"]))
            if proc["cmd"] == "/bin/mkdir":
                return _Response(_start_response(
                    {"start": {"pid": 1}},
                    {"data": {"stderr": base64.b64encode(b"Permission denied").decode()}},
                    {"end": {"exitCode": 1, "exited": True, "error": "exit status 1"}},
                    terminal={},
                ))
            return _Response(_start_response({"start": {"pid": 2}}, {"end": {"exited": True, "status": "exit status 0"}}, terminal={}))
        raise AssertionError(path)

    provider = _provider(opener)
    try:
        _, lease, created, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "base", "workdir": "/workspace", "egress": "allow_all"}, "profile"))
        assert created
        assert lease.sandbox_id == "sbx-sudo"
        assert len(started) == 2
        assert started[0][0] == "/bin/mkdir"
        assert started[1][0] == "/bin/sh"
        assert "sudo -n mkdir -p" in started[1][1][1]
        assert "sudo -n chown" in started[1][1][1]
        assert started[1][1][-1] == "/workspace"
    finally:
        provider.close()


@pytest.mark.parametrize("stale_status", [404, 502])
def test_e2b_acquire_recovers_stale_lease_on_connect_404_or_502(stale_status: int) -> None:
    from autoorg_core.sandbox import SandboxLeaseRef

    paths = []

    def opener(request, timeout=0):
        path = urlparse(request.full_url).path
        paths.append(path)
        if path == "/v2/sandboxes/stale-sbx/connect":
            raise HTTPError(request.full_url, stale_status, "gone", None, None)
        if path == "/v2/sandboxes":
            return _Response(b'{"sandboxID":"fresh-sbx","envdAccessToken":"fresh-token"}')
        if path == "/process.Process/Start":
            return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True}}, terminal={}))
        raise AssertionError(path)

    lease_store = ThreadBackedSandboxLeaseStore(InMemoryThreadStore())
    lease_store.save(SandboxLeaseRef(
        agent_name="Agent",
        thread_key="thread",
        profile_name="profile",
        profile_hash="h",
        backend="e2b",
        sandbox_id="stale-sbx",
        host_node="tests",
        state="running",
    ))
    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=lease_store,
        host_node="tests",
        http_open=opener,
    )
    try:
        _, lease, created, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "base", "egress": "allow_all"}, "profile"))
        assert created
        assert lease.sandbox_id == "fresh-sbx"
        assert "/v2/sandboxes/stale-sbx/connect" in paths
        assert "/v2/sandboxes" in paths
        assert lease_store.load("Agent", "thread").sandbox_id == "fresh-sbx"
    finally:
        provider.close()


@pytest.mark.parametrize("stale_status", [404, 502])
def test_e2b_exec_recovers_stale_sandbox_on_404_or_502(stale_status: int) -> None:
    create_count = 0

    def opener(request, timeout=0):
        nonlocal create_count
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            create_count += 1
            return _Response(json.dumps({"sandboxID": f"sbx-{create_count}", "envdAccessToken": f"tok-{create_count}"}).encode())
        if path == "/process.Process/Start":
            sbx_id = _headers(request)["e2b-sandbox-id"]
            cmd = json.loads(request.data[5:].decode())["process"]["cmd"]
            if sbx_id == "sbx-1" and cmd == "/bin/sh":
                raise HTTPError(request.full_url, stale_status, "gone", None, None)
            return _Response(_start_response(
                {"start": {"pid": 5}},
                {"data": {"stdout": base64.b64encode(b"recovered").decode()}},
                {"end": {"exited": True, "status": "exit status 0"}},
                terminal={},
            ))
        raise AssertionError(path)

    provider = _provider(opener)
    try:
        sandbox, _, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "base", "egress": "allow_all"}, "profile"))
        assert sandbox.sandbox_id == "sbx-1"
        res = sandbox.exec("echo recovered")
        assert res.exit_code == 0
        assert res.stdout == "recovered"
        assert sandbox.sandbox_id == "sbx-2"
    finally:
        provider.close()


def test_e2b_reap_idle_destroys_or_pauses_and_skips_active_turns() -> None:
    from datetime import datetime, timedelta, timezone
    from autoorg_core.sandbox import SandboxLeaseRef

    deleted = []
    paused = []

    def opener(request, timeout=0):
        path = urlparse(request.full_url).path
        if request.get_method() == "DELETE" and path.startswith("/sandboxes/"):
            deleted.append(path[len("/sandboxes/"):])
            return _Response()
        if request.get_method() == "POST" and path.endswith("/pause"):
            paused.append(path[len("/sandboxes/"):-len("/pause")])
            return _Response()
        raise AssertionError(f"unhandled {request.get_method()} {path}")

    lease_store = ThreadBackedSandboxLeaseStore(InMemoryThreadStore())
    old_iso = (datetime.now(timezone.utc) - timedelta(minutes=15)).isoformat().replace("+00:00", "Z")
    fresh_iso = (datetime.now(timezone.utc) - timedelta(minutes=1)).isoformat().replace("+00:00", "Z")
    lease_store.save(SandboxLeaseRef("Agent", "idle-1", "p", "h", "e2b", "sbx-idle-1", "tests", "running", created_at_utc=old_iso, last_active_utc=old_iso))
    lease_store.save(SandboxLeaseRef("Agent", "active-turn", "p", "h", "e2b", "sbx-active", "tests", "running", created_at_utc=old_iso, last_active_utc=old_iso))
    lease_store.save(SandboxLeaseRef("Agent", "recent", "p", "h", "e2b", "sbx-recent", "tests", "running", created_at_utc=fresh_iso, last_active_utc=fresh_iso))

    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=lease_store,
        host_node="tests",
        http_open=opener,
    )
    try:
        reaped = provider.reap_idle(300.0, snapshot_on_idle=True, is_turn_active=lambda _a, t: t == "active-turn")
        assert reaped == 1
        assert paused == ["sbx-idle-1"]
        assert deleted == []
        assert lease_store.load("Agent", "idle-1").state == "snapshotted"

        assert provider.reap_idle(300.0, snapshot_on_idle=True, is_turn_active=lambda _a, t: t == "active-turn") == 0

        lease_store.save(SandboxLeaseRef("Agent", "idle-2", "p", "h", "e2b", "sbx-idle-2", "tests", "running", created_at_utc=old_iso, last_active_utc=old_iso))
        reaped2 = provider.reap_idle(300.0, snapshot_on_idle=False, is_turn_active=lambda _a, t: t == "active-turn")
        assert reaped2 == 1
        assert deleted == ["sbx-idle-2"]
        assert lease_store.load("Agent", "idle-2").state == "terminated"
        assert lease_store.load("Agent", "active-turn").state == "running"
        assert lease_store.load("Agent", "recent").state == "running"
    finally:
        provider.close()


def test_e2b_seed_write_stale_404_during_provisioning_does_not_deadlock_and_cleans_up(tmp_path) -> None:
    from autoorg_core.sandbox import SandboxRuntimeHooks

    seed_file = tmp_path / "seed.txt"
    seed_file.write_text("seed-content", encoding="utf-8")
    deleted = []
    revoked = {"called": False}

    def opener(request, timeout=0):
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            return _Response(b'{"sandboxID":"sbx-seed-fail","envdAccessToken":"token"}')
        if path == "/process.Process/Start":
            cmd = json.loads(request.data[5:].decode())["process"]["cmd"]
            if cmd == "/bin/mkdir":
                return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True}}, terminal={}))
            raise HTTPError(request.full_url, 404, "gone", None, None)
        if request.get_method() == "DELETE" and path.startswith("/sandboxes/"):
            deleted.append(path[len("/sandboxes/"):])
            return _Response()
        raise AssertionError(f"unhandled {request.get_method()} {path}")

    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=ThreadBackedSandboxLeaseStore(InMemoryThreadStore()),
        host_node="tests",
        attach_runtime_hooks=lambda *_a: SandboxRuntimeHooks("lease", {}, {}, lambda: revoked.__setitem__("called", True)),
        http_open=opener,
    )
    try:
        with pytest.raises(SandboxError, match="HTTP 404"):
            provider.acquire(
                "Agent",
                "thread",
                "profile",
                sandbox_profile({
                    "image": "base",
                    "egress": "allow_all",
                    "seed_files": [{"src": str(seed_file), "dest": "/workspace/seed.txt", "readonly": False}],
                }, "profile"),
            )
        assert revoked["called"] is True
        assert deleted == ["sbx-seed-fail"]
    finally:
        provider.close()


def test_e2b_lease_save_failure_after_create_deletes_remote_sandbox_and_revokes_hooks() -> None:
    from autoorg_core.sandbox import SandboxRuntimeHooks

    deleted = []
    revoked = {"called": False}

    def opener(request, timeout=0):
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            return _Response(b'{"sandboxID":"sbx-save-fail","envdAccessToken":"token"}')
        if path == "/process.Process/Start":
            return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True}}, terminal={}))
        if request.get_method() == "DELETE" and path.startswith("/sandboxes/"):
            deleted.append(path[len("/sandboxes/"):])
            return _Response()
        raise AssertionError(f"unhandled {request.get_method()} {path}")

    class _FailingSaveLeaseStore(ThreadBackedSandboxLeaseStore):
        def save(self, lease) -> None:
            raise RuntimeError("lease save failed")

    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=_FailingSaveLeaseStore(InMemoryThreadStore()),
        host_node="tests",
        attach_runtime_hooks=lambda *_a: SandboxRuntimeHooks("lease", {}, {}, lambda: revoked.__setitem__("called", True)),
        http_open=opener,
    )
    try:
        with pytest.raises(RuntimeError, match="lease save failed"):
            provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "base", "egress": "allow_all"}, "profile"))
        assert revoked["called"] is True
        assert deleted == ["sbx-save-fail"]
    finally:
        provider.close()


def test_e2b_reap_idle_skips_other_host_nodes_inflight_commands_and_recent_timeouts() -> None:
    import threading
    from datetime import datetime, timedelta, timezone
    from autoorg_core.sandbox import SandboxLeaseRef

    deleted = []
    exec_started = threading.Event()
    release_exec = threading.Event()

    def opener(request, timeout=0):
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            return _Response(b'{"sandboxID":"sbx-inflight","envdAccessToken":"token"}')
        if path == "/process.Process/Start":
            proc = json.loads(request.data[5:].decode())["process"]
            if proc["cmd"] == "/bin/mkdir":
                return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True}}, terminal={}))
            if proc["args"][1] == "hold":
                exec_started.set()
                release_exec.wait(timeout=5.0)
                return _Response(_start_response({"start": {"pid": 2}}, {"end": {"exited": True}}, terminal={}))
            if proc["args"][1] == "timeout-me":
                start = _frame({"event": {"start": {"pid": 3}}})
                return _Response(start, timeout_after=2)
        if path == "/process.Process/SendSignal":
            return _Response(b"{}")
        if request.get_method() == "DELETE" and path.startswith("/sandboxes/"):
            deleted.append(path[len("/sandboxes/"):])
            return _Response()
        raise AssertionError(f"unhandled {request.get_method()} {path}")

    lease_store = ThreadBackedSandboxLeaseStore(InMemoryThreadStore())
    old_iso = (datetime.now(timezone.utc) - timedelta(minutes=30)).isoformat().replace("+00:00", "Z")
    lease_store.save(SandboxLeaseRef("Agent", "remote-node", "p", "h", "e2b", "sbx-other-node",
                                     "other-node", "running", created_at_utc=old_iso, last_active_utc=old_iso))

    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=lease_store,
        host_node="node-a",
        http_open=opener,
    )
    try:
        sandbox, lease, _, _ = provider.acquire("Agent", "local-thread", "profile", sandbox_profile({"image": "base", "egress": "allow_all"}, "profile"))
        lease.created_at_utc = old_iso
        lease.last_active_utc = old_iso
        lease_store.save(lease)

        results = []
        worker = threading.Thread(target=lambda: results.append(sandbox.exec("hold", timeout_sec=10)))
        worker.start()
        assert exec_started.wait(timeout=5.0)
        assert provider.reap_idle(0.0, snapshot_on_idle=False) == 0
        assert deleted == []
        release_exec.set()
        worker.join(timeout=5.0)
        assert len(results) == 1 and results[0].exit_code == 0

        lease.created_at_utc = old_iso
        lease.last_active_utc = old_iso
        lease_store.save(lease)
        timed_out = sandbox.exec("timeout-me", timeout_sec=1)
        assert timed_out.timed_out is True
        assert provider.reap_idle(300.0, snapshot_on_idle=False) == 0
        assert deleted == []
        assert lease_store.load("Agent", "remote-node").state == "running"
    finally:
        provider.close()


def test_e2b_obsolete_handle_receiving_404_is_rejected_without_replacing_active_sandbox() -> None:
    from autoorg_core.sandbox import SandboxRuntimeHooks

    create_count = 0
    revoked: list[str] = []
    hook_seq = 0

    def opener(request, timeout=0):
        nonlocal create_count
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            create_count += 1
            return _Response(json.dumps({"sandboxID": f"sbx-{create_count}", "envdAccessToken": f"tok-{create_count}"}).encode())
        if path == "/v2/sandboxes/sbx-1/connect":
            raise HTTPError(request.full_url, 404, "gone", None, None)
        if path == "/process.Process/Start":
            sbx_id = _headers(request)["e2b-sandbox-id"]
            cmd = json.loads(request.data[5:].decode())["process"]["cmd"]
            if sbx_id == "sbx-1" and cmd == "/bin/sh":
                raise HTTPError(request.full_url, 404, "gone", None, None)
            return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True}}, terminal={}))
        raise AssertionError(path)

    def make_hooks(*_args):
        nonlocal hook_seq
        hook_seq += 1
        hid = f"hook-{hook_seq}"
        return SandboxRuntimeHooks(hid, {}, {}, lambda hid=hid: revoked.append(hid))

    lease_store = ThreadBackedSandboxLeaseStore(InMemoryThreadStore())
    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=lease_store,
        host_node="tests",
        attach_runtime_hooks=make_hooks,
        http_open=opener,
    )
    try:
        profile = {"image": "base", "egress": "allow_all"}
        old_sbx, _, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile(profile, "profile"))
        assert old_sbx.sandbox_id == "sbx-1"

        new_sbx, _, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile(profile, "profile"))
        assert new_sbx.sandbox_id == "sbx-2"

        with pytest.raises(SandboxError, match="obsolete"):
            old_sbx.exec("echo stale")
        assert create_count == 2
        assert lease_store.load("Agent", "thread").sandbox_id == "sbx-2"
        assert "hook-2" not in revoked
    finally:
        provider.close()


def test_e2b_retained_handle_after_idle_pause_reconnects_snapshotted_sandbox() -> None:
    from datetime import datetime, timedelta, timezone

    create_count = 0
    connect_count = 0

    def opener(request, timeout=0):
        nonlocal create_count, connect_count
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            create_count += 1
            return _Response(json.dumps({"sandboxID": f"sbx-paused-{create_count}", "envdAccessToken": "tok-init"}).encode())
        if path == "/sandboxes/sbx-paused-1/pause":
            return _Response()
        if path == "/v2/sandboxes/sbx-paused-1/connect":
            connect_count += 1
            return _Response(b'{"sandboxID":"sbx-paused-1","envdAccessToken":"tok-resumed"}')
        if path == "/process.Process/Start":
            return _Response(_start_response(
                {"start": {"pid": 1}},
                {"data": {"stdout": base64.b64encode(b"resumed").decode()}},
                {"end": {"exited": True, "status": "exit status 0"}},
                terminal={},
            ))
        raise AssertionError(path)

    lease_store = ThreadBackedSandboxLeaseStore(InMemoryThreadStore())
    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=lease_store,
        host_node="tests",
        http_open=opener,
    )
    try:
        sbx, lease, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "base", "egress": "allow_all"}, "profile"))
        old_iso = (datetime.now(timezone.utc) - timedelta(minutes=30)).isoformat().replace("+00:00", "Z")
        lease.created_at_utc = old_iso
        lease.last_active_utc = old_iso
        lease_store.save(lease)

        assert provider.reap_idle(300.0, snapshot_on_idle=True) == 1
        assert lease_store.load("Agent", "thread").state == "snapshotted"

        res = sbx.exec("echo resumed")
        assert res.exit_code == 0
        assert res.stdout == "resumed"
        assert create_count == 1
        assert connect_count == 1
        assert sbx.sandbox_id == "sbx-paused-1"
        assert lease_store.load("Agent", "thread").state == "running"
    finally:
        provider.close()


def test_e2b_concurrent_commands_after_idle_pause_reuse_single_reconnect() -> None:
    import threading
    from datetime import datetime, timedelta, timezone
    from autoorg_core.sandbox import SandboxRuntimeHooks

    create_count = 0
    connect_count = 0
    connect_entered = threading.Event()
    release_connect = threading.Event()
    revoked: list[str] = []
    hook_seq = 0
    counter_lock = threading.Lock()

    def opener(request, timeout=0):
        nonlocal create_count, connect_count
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            with counter_lock:
                create_count += 1
                cid = create_count
            return _Response(json.dumps({"sandboxID": f"sbx-paused-{cid}", "envdAccessToken": "tok-init"}).encode())
        if path == "/sandboxes/sbx-paused-1/pause":
            return _Response()
        if path == "/v2/sandboxes/sbx-paused-1/connect":
            with counter_lock:
                connect_count += 1
            connect_entered.set()
            assert release_connect.wait(timeout=5.0)
            return _Response(b'{"sandboxID":"sbx-paused-1","envdAccessToken":"tok-resumed"}')
        if path == "/process.Process/Start":
            return _Response(_start_response(
                {"start": {"pid": 1}},
                {"data": {"stdout": base64.b64encode(b"ok").decode()}},
                {"end": {"exited": True, "status": "exit status 0"}},
                terminal={},
            ))
        raise AssertionError(path)

    def make_hooks(*_args):
        nonlocal hook_seq
        with counter_lock:
            hook_seq += 1
            hid = f"hook-{hook_seq}"
        return SandboxRuntimeHooks(hid, {}, {}, lambda hid=hid: revoked.append(hid))

    lease_store = ThreadBackedSandboxLeaseStore(InMemoryThreadStore())
    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=lease_store,
        host_node="tests",
        attach_runtime_hooks=make_hooks,
        http_open=opener,
    )
    try:
        sbx, lease, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "base", "egress": "allow_all"}, "profile"))
        old_iso = (datetime.now(timezone.utc) - timedelta(minutes=30)).isoformat().replace("+00:00", "Z")
        lease.created_at_utc = old_iso
        lease.last_active_utc = old_iso
        lease_store.save(lease)

        assert provider.reap_idle(300.0, snapshot_on_idle=True) == 1

        results: list = []
        errors: list[BaseException] = []

        def run_cmd(cmd: str) -> None:
            try:
                results.append(sbx.exec(cmd))
            except BaseException as exc:
                errors.append(exc)

        t1 = threading.Thread(target=run_cmd, args=("echo one",))
        t2 = threading.Thread(target=run_cmd, args=("echo two",))
        t1.start()
        assert connect_entered.wait(timeout=5.0)
        t2.start()
        threading.Event().wait(0.05)
        release_connect.set()
        t1.join(timeout=5.0)
        t2.join(timeout=5.0)

        assert errors == []
        assert len(results) == 2
        assert all(r.exit_code == 0 and r.stdout == "ok" for r in results)
        assert create_count == 1
        assert connect_count == 1
        assert sbx.sandbox_id == "sbx-paused-1"
        assert lease_store.load("Agent", "thread").state == "running"
        assert "hook-2" not in revoked
    finally:
        provider.close()


def test_e2b_concurrent_command_during_recovery_workdir_setup_waits_until_commit() -> None:
    import threading
    from datetime import datetime, timedelta, timezone

    mkdir_entered = threading.Event()
    release_mkdir = threading.Event()
    state = {"setup_phase": False, "executed_during_setup": False}

    def opener(request, timeout=0):
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            return _Response(b'{"sandboxID":"sbx-gated","envdAccessToken":"tok-1"}')
        if path == "/sandboxes/sbx-gated/pause":
            return _Response()
        if path == "/v2/sandboxes/sbx-gated/connect":
            state["setup_phase"] = True
            return _Response(b'{"sandboxID":"sbx-gated","envdAccessToken":"tok-2"}')
        if path == "/process.Process/Start":
            cmd = json.loads(request.data[5:].decode())["process"]["cmd"]
            if cmd == "/bin/mkdir" and state["setup_phase"]:
                mkdir_entered.set()
                assert release_mkdir.wait(timeout=5.0)
                state["setup_phase"] = False
            elif cmd == "/bin/sh" and state["setup_phase"]:
                state["executed_during_setup"] = True
            return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True}}, terminal={}))
        raise AssertionError(path)

    lease_store = ThreadBackedSandboxLeaseStore(InMemoryThreadStore())
    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=lease_store,
        host_node="tests",
        http_open=opener,
    )
    try:
        sbx, lease, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "base", "egress": "allow_all"}, "profile"))
        old_iso = (datetime.now(timezone.utc) - timedelta(minutes=30)).isoformat().replace("+00:00", "Z")
        lease.created_at_utc = old_iso
        lease.last_active_utc = old_iso
        lease_store.save(lease)
        assert provider.reap_idle(300.0, snapshot_on_idle=True) == 1

        results: list = []
        errors: list[BaseException] = []

        def run_cmd(cmd: str) -> None:
            try:
                results.append(sbx.exec(cmd))
            except BaseException as exc:
                errors.append(exc)

        t1 = threading.Thread(target=run_cmd, args=("echo one",))
        t2 = threading.Thread(target=run_cmd, args=("echo two",))
        t1.start()
        assert mkdir_entered.wait(timeout=5.0)
        t2.start()
        threading.Event().wait(0.05)
        assert state["executed_during_setup"] is False
        release_mkdir.set()
        t1.join(timeout=5.0)
        t2.join(timeout=5.0)

        assert errors == []
        assert len(results) == 2 and all(r.exit_code == 0 for r in results)
        assert state["executed_during_setup"] is False
    finally:
        provider.close()


def test_e2b_recovery_rejects_purged_lease_on_late_404_without_recreating() -> None:
    create_count = 0

    def opener(request, timeout=0):
        nonlocal create_count
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            create_count += 1
            return _Response(b'{"sandboxID":"sbx-purged","envdAccessToken":"tok-1"}')
        if path == "/process.Process/Start":
            cmd = json.loads(request.data[5:].decode())["process"]["cmd"]
            if cmd == "/bin/mkdir":
                return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True}}, terminal={}))
            raise HTTPError(request.full_url, 404, "purged", None, None)
        raise AssertionError(path)

    lease_store = ThreadBackedSandboxLeaseStore(InMemoryThreadStore())
    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=lease_store,
        host_node="tests",
        http_open=opener,
    )
    try:
        sbx, _, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "base", "egress": "allow_all"}, "profile"))
        lease_store.delete("Agent", "thread")
        with pytest.raises(SandboxError, match="removed"):
            sbx.exec("echo late")
        assert create_count == 1
        assert lease_store.load("Agent", "thread") is None
    finally:
        provider.close()


def test_e2b_recovery_on_502_gates_concurrent_commands_uses_fresh_hooks_and_signals_captured_identity() -> None:
    import threading
    from autoorg_core.sandbox import SandboxRuntimeHooks

    create_count = 0
    hook_seq = 0
    counter_lock = threading.Lock()
    second_create_entered = threading.Event()
    release_second_create = threading.Event()
    slow_started = threading.Event()
    release_slow_timeout = threading.Event()
    concurrent_sandbox_ids: list[str] = []
    concurrent_hook_envs: list[str | None] = []
    signal_headers: list[tuple[str, str]] = []

    class _GatedTimeoutResponse(_Response):
        def read(self, size: int = -1) -> bytes:
            if self.offset >= len(self.data):
                slow_started.set()
                release_slow_timeout.wait(timeout=5.0)
                raise socket.timeout("mock timeout")
            return super().read(size)

    def opener(request, timeout=0):
        nonlocal create_count
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            with counter_lock:
                create_count += 1
                cid = create_count
            if cid == 2:
                second_create_entered.set()
                assert release_second_create.wait(timeout=5.0)
            return _Response(json.dumps({"sandboxID": f"sbx-{cid}", "envdAccessToken": f"tok-{cid}"}).encode())
        if path == "/process.Process/Start":
            hdrs = _headers(request)
            sbx_id = hdrs["e2b-sandbox-id"]
            proc = json.loads(request.data[5:].decode())["process"]
            if proc["cmd"] == "/bin/mkdir":
                return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True}}, terminal={}))
            shell_cmd = proc["args"][1]
            if shell_cmd == "slow-cmd":
                return _GatedTimeoutResponse(_frame({"event": {"start": {"pid": 77}}}))
            if shell_cmd == "trigger-502" and sbx_id == "sbx-1":
                raise HTTPError(request.full_url, 502, "bad gateway", None, None)
            if shell_cmd == "concurrent-cmd":
                with counter_lock:
                    concurrent_sandbox_ids.append(sbx_id)
                    concurrent_hook_envs.append((proc.get("envs") or {}).get("HOOK_CRED"))
            return _Response(_start_response({"start": {"pid": 2}}, {"end": {"exited": True}}, terminal={}))
        if path == "/process.Process/SendSignal":
            hdrs = _headers(request)
            with counter_lock:
                signal_headers.append((hdrs["e2b-sandbox-id"], hdrs["x-access-token"]))
            return _Response(b"{}")
        raise AssertionError(path)

    def make_hooks(*_args):
        nonlocal hook_seq
        with counter_lock:
            hook_seq += 1
            seq = hook_seq
        return SandboxRuntimeHooks(f"lease-{seq}", {"HOOK_CRED": f"cred-{seq}"}, {}, lambda: None)

    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=ThreadBackedSandboxLeaseStore(InMemoryThreadStore()),
        host_node="tests",
        attach_runtime_hooks=make_hooks,
        http_open=opener,
    )
    try:
        sbx, _, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "base", "egress": "allow_all"}, "profile"))

        slow_res: list = []
        t_slow = threading.Thread(target=lambda: slow_res.append(sbx.exec("slow-cmd", timeout_sec=5)))
        t_slow.start()
        assert slow_started.wait(timeout=5.0)

        trigger_res: list = []
        t_trigger = threading.Thread(target=lambda: trigger_res.append(sbx.exec("trigger-502")))
        t_trigger.start()
        assert second_create_entered.wait(timeout=5.0)

        concurrent_res: list = []
        t_concurrent = threading.Thread(target=lambda: concurrent_res.append(sbx.exec("concurrent-cmd")))
        t_concurrent.start()
        threading.Event().wait(0.05)
        assert concurrent_sandbox_ids == []

        release_second_create.set()
        t_trigger.join(timeout=5.0)
        t_concurrent.join(timeout=5.0)
        assert trigger_res[0].exit_code == 0
        assert concurrent_res[0].exit_code == 0
        assert concurrent_sandbox_ids == ["sbx-2"]
        assert concurrent_hook_envs == ["cred-2"]

        release_slow_timeout.set()
        t_slow.join(timeout=5.0)
        assert slow_res[0].timed_out is True
        assert len(signal_headers) == 2
        assert all(h == ("sbx-1", "tok-1") for h in signal_headers)
    finally:
        provider.close()


def test_e2b_inflight_command_spanning_reacquire_blocks_reap_idle() -> None:
    import threading
    from datetime import datetime, timedelta, timezone

    deleted: list[str] = []
    exec_started = threading.Event()
    release_exec = threading.Event()

    def opener(request, timeout=0):
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            return _Response(b'{"sandboxID":"sbx-span","envdAccessToken":"tok-1"}')
        if path == "/v2/sandboxes/sbx-span/connect":
            return _Response(b'{"sandboxID":"sbx-span","envdAccessToken":"tok-2"}')
        if path == "/process.Process/Start":
            proc = json.loads(request.data[5:].decode())["process"]
            if proc["cmd"] == "/bin/mkdir":
                return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True}}, terminal={}))
            if proc["args"][1] == "span-cmd":
                exec_started.set()
                assert release_exec.wait(timeout=5.0)
                return _Response(_start_response({"start": {"pid": 2}}, {"end": {"exited": True}}, terminal={}))
        if request.get_method() == "DELETE" and path.startswith("/sandboxes/"):
            deleted.append(path[len("/sandboxes/"):])
            return _Response()
        raise AssertionError(path)

    lease_store = ThreadBackedSandboxLeaseStore(InMemoryThreadStore())
    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=lease_store,
        host_node="tests",
        http_open=opener,
    )
    try:
        profile = {"image": "base", "egress": "allow_all"}
        first_sbx, _, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile(profile, "profile"))
        results: list = []
        worker = threading.Thread(target=lambda: results.append(first_sbx.exec("span-cmd", timeout_sec=10)))
        worker.start()
        assert exec_started.wait(timeout=5.0)

        second_sbx, second_lease, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile(profile, "profile"))
        assert second_sbx is first_sbx

        old_iso = (datetime.now(timezone.utc) - timedelta(minutes=30)).isoformat().replace("+00:00", "Z")
        second_lease.created_at_utc = old_iso
        second_lease.last_active_utc = old_iso
        lease_store.save(second_lease)

        assert provider.reap_idle(0.0, snapshot_on_idle=False) == 0
        assert deleted == []

        release_exec.set()
        worker.join(timeout=5.0)
        assert len(results) == 1 and results[0].exit_code == 0
    finally:
        provider.close()


def test_e2b_delayed_command_completion_does_not_overwrite_recovered_lease() -> None:
    import threading

    create_count = 0
    counter_lock = threading.Lock()
    slow_started = threading.Event()
    release_slow = threading.Event()
    saved_ids: list[str] = []

    class _TrackingLeaseStore(ThreadBackedSandboxLeaseStore):
        def save(self, lease) -> None:
            saved_ids.append(lease.sandbox_id)
            super().save(lease)

    def opener(request, timeout=0):
        nonlocal create_count
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            with counter_lock:
                create_count += 1
                cid = create_count
            return _Response(json.dumps({"sandboxID": f"sbx-{cid}", "envdAccessToken": f"tok-{cid}"}).encode())
        if path == "/process.Process/Start":
            sbx_id = _headers(request)["e2b-sandbox-id"]
            proc = json.loads(request.data[5:].decode())["process"]
            if proc["cmd"] == "/bin/mkdir":
                return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True}}, terminal={}))
            shell_cmd = proc["args"][1]
            if shell_cmd == "slow-ok":
                slow_started.set()
                assert release_slow.wait(timeout=5.0)
                return _Response(_start_response({"start": {"pid": 10}}, {"end": {"exited": True}}, terminal={}))
            if shell_cmd == "trigger-502" and sbx_id == "sbx-1":
                raise HTTPError(request.full_url, 502, "bad gateway", None, None)
            return _Response(_start_response({"start": {"pid": 11}}, {"end": {"exited": True}}, terminal={}))
        raise AssertionError(path)

    lease_store = _TrackingLeaseStore(InMemoryThreadStore())
    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=lease_store,
        host_node="tests",
        http_open=opener,
    )
    try:
        sbx, _, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "base", "egress": "allow_all"}, "profile"))
        slow_res: list = []
        t_slow = threading.Thread(target=lambda: slow_res.append(sbx.exec("slow-ok", timeout_sec=10)))
        t_slow.start()
        assert slow_started.wait(timeout=5.0)

        rec_res = sbx.exec("trigger-502")
        assert rec_res.exit_code == 0
        assert lease_store.load("Agent", "thread").sandbox_id == "sbx-2"
        saves_after_recovery = len(saved_ids)

        release_slow.set()
        t_slow.join(timeout=5.0)
        assert slow_res[0].exit_code == 0
        assert lease_store.load("Agent", "thread").sandbox_id == "sbx-2"
        assert saved_ids[saves_after_recovery:] == []
    finally:
        provider.close()


def test_e2b_explicit_destroy_without_purge_rejects_late_404_and_allows_fresh_acquire() -> None:
    import threading

    create_count = 0
    counter_lock = threading.Lock()
    exec_started = threading.Event()
    release_404 = threading.Event()

    def opener(request, timeout=0):
        nonlocal create_count
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            with counter_lock:
                create_count += 1
                cid = create_count
            return _Response(json.dumps({"sandboxID": f"sbx-{cid}", "envdAccessToken": f"tok-{cid}"}).encode())
        if request.get_method() == "DELETE" and path == "/sandboxes/sbx-1":
            return _Response()
        if path == "/process.Process/Start":
            proc = json.loads(request.data[5:].decode())["process"]
            if proc["cmd"] == "/bin/mkdir":
                return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True}}, terminal={}))
            if proc["args"][1] == "late-404":
                exec_started.set()
                assert release_404.wait(timeout=5.0)
                raise HTTPError(request.full_url, 404, "destroyed", None, None)
            return _Response(_start_response({"start": {"pid": 2}}, {"end": {"exited": True}}, terminal={}))
        raise AssertionError(path)

    lease_store = ThreadBackedSandboxLeaseStore(InMemoryThreadStore())
    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=lease_store,
        host_node="tests",
        http_open=opener,
    )
    try:
        profile = {"image": "base", "egress": "allow_all"}
        sbx, _, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile(profile, "profile"))

        errors: list[BaseException] = []

        def run_late():
            try:
                sbx.exec("late-404")
            except BaseException as exc:
                errors.append(exc)

        worker = threading.Thread(target=run_late)
        worker.start()
        assert exec_started.wait(timeout=5.0)

        assert provider.destroy("Agent", "thread", purge_workspace=False) is True
        assert lease_store.load("Agent", "thread").state == "terminated"

        release_404.set()
        worker.join(timeout=5.0)
        assert len(errors) == 1 and isinstance(errors[0], SandboxError)
        assert "destroyed" in str(errors[0]).lower()
        assert create_count == 1
        assert lease_store.load("Agent", "thread").state == "terminated"

        fresh_sbx, _, created, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile(profile, "profile"))
        assert created is True
        assert fresh_sbx.sandbox_id == "sbx-2"
    finally:
        provider.close()


def test_e2b_reacquire_allow_all_with_updated_profile_updates_reused_handle_workdir_and_env() -> None:
    observed: dict[str, str | None] = {"cwd": None, "ver": None}

    def opener(request, timeout=0):
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            return _Response(b'{"sandboxID":"sbx-reuse","envdAccessToken":"tok-1"}')
        if path == "/v2/sandboxes/sbx-reuse/connect":
            return _Response(b'{"sandboxID":"sbx-reuse","envdAccessToken":"tok-2"}')
        if path == "/process.Process/Start":
            proc = json.loads(request.data[5:].decode())["process"]
            if proc["cmd"] == "/bin/sh":
                observed["cwd"] = proc["cwd"]
                observed["ver"] = (proc.get("envs") or {}).get("VER")
            return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True}}, terminal={}))
        raise AssertionError(path)

    provider = _provider(opener)
    try:
        p1 = {"image": "base", "workdir": "/workspace/v1", "egress": "allow_all", "env": {"VER": "1"}}
        p2 = {"image": "base", "workdir": "/workspace/v2", "egress": "allow_all", "env": {"VER": "2"}}

        first_sbx, _, _, _ = provider.acquire("Agent", "thread", "profile-v1", sandbox_profile(p1, "profile-v1"))
        second_sbx, _, _, _ = provider.acquire("Agent", "thread", "profile-v2", sandbox_profile(p2, "profile-v2"))
        assert second_sbx is first_sbx
        assert second_sbx.workdir == "/workspace/v2"
        assert second_sbx.profile_name == "profile-v2"

        res = second_sbx.exec("echo hi")
        assert res.exit_code == 0
        assert observed == {"cwd": "/workspace/v2", "ver": "2"}
    finally:
        provider.close()


def test_e2b_pause_then_destroy_without_purge_rejects_retained_handle_execution() -> None:
    from datetime import datetime, timedelta, timezone

    create_count = 0

    def opener(request, timeout=0):
        nonlocal create_count
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            create_count += 1
            return _Response(json.dumps({"sandboxID": f"sbx-pd-{create_count}", "envdAccessToken": f"tok-{create_count}"}).encode())
        if path == "/sandboxes/sbx-pd-1/pause":
            return _Response()
        if request.get_method() == "DELETE" and path == "/sandboxes/sbx-pd-1":
            return _Response()
        if path == "/process.Process/Start":
            return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True}}, terminal={}))
        raise AssertionError(path)

    lease_store = ThreadBackedSandboxLeaseStore(InMemoryThreadStore())
    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=lease_store,
        host_node="tests",
        http_open=opener,
    )
    try:
        profile = {"image": "base", "egress": "allow_all"}
        sbx, lease, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile(profile, "profile"))
        old_iso = (datetime.now(timezone.utc) - timedelta(minutes=30)).isoformat().replace("+00:00", "Z")
        lease.created_at_utc = old_iso
        lease.last_active_utc = old_iso
        lease_store.save(lease)

        assert provider.reap_idle(300.0, snapshot_on_idle=True) == 1
        assert lease_store.load("Agent", "thread").state == "snapshotted"

        assert provider.destroy("Agent", "thread", purge_workspace=False) is True
        assert lease_store.load("Agent", "thread").state == "terminated"

        with pytest.raises(SandboxError, match="destroyed"):
            sbx.exec("echo nope")
        assert create_count == 1
        assert lease_store.load("Agent", "thread").state == "terminated"

        fresh_sbx, _, created, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile(profile, "profile"))
        assert created is True
        assert fresh_sbx.sandbox_id == "sbx-pd-2"
    finally:
        provider.close()


def test_e2b_connect_502_replacement_gates_old_handle_and_obsolete_destroy_preserves_lease() -> None:
    import threading

    create_count = 0
    counter_lock = threading.Lock()
    second_create_entered = threading.Event()
    release_second_create = threading.Event()
    state = {"executed_on_old": False}
    deleted_ids: list[str] = []

    def opener(request, timeout=0):
        nonlocal create_count
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            with counter_lock:
                create_count += 1
                cid = create_count
            if cid == 2:
                second_create_entered.set()
                assert release_second_create.wait(timeout=5.0)
            return _Response(json.dumps({"sandboxID": f"sbx-{cid}", "envdAccessToken": f"tok-{cid}"}).encode())
        if path == "/v2/sandboxes/sbx-1/connect":
            raise HTTPError(request.full_url, 502, "bad gateway", None, None)
        if path == "/process.Process/Start":
            sbx_id = _headers(request)["e2b-sandbox-id"]
            proc = json.loads(request.data[5:].decode())["process"]
            if sbx_id == "sbx-1" and proc["cmd"] == "/bin/sh":
                state["executed_on_old"] = True
            return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True}}, terminal={}))
        if request.get_method() == "DELETE" and path.startswith("/sandboxes/"):
            deleted_ids.append(path[len("/sandboxes/"):])
            return _Response()
        raise AssertionError(path)

    lease_store = ThreadBackedSandboxLeaseStore(InMemoryThreadStore())
    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=lease_store,
        host_node="tests",
        http_open=opener,
    )
    try:
        profile = {"image": "base", "egress": "allow_all"}
        first_sbx, _, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile(profile, "profile"))
        assert first_sbx.sandbox_id == "sbx-1"

        reacquire_res: list = []
        t_reacquire = threading.Thread(target=lambda: reacquire_res.append(provider.acquire("Agent", "thread", "profile", sandbox_profile(profile, "profile"))))
        t_reacquire.start()
        assert second_create_entered.wait(timeout=5.0)

        old_errors: list[BaseException] = []

        def run_old():
            try:
                first_sbx.exec("echo write-old")
            except BaseException as exc:
                old_errors.append(exc)

        t_old = threading.Thread(target=run_old)
        t_old.start()
        threading.Event().wait(0.05)
        assert state["executed_on_old"] is False

        release_second_create.set()
        t_reacquire.join(timeout=5.0)
        t_old.join(timeout=5.0)

        assert reacquire_res[0][0].sandbox_id == "sbx-2"
        assert len(old_errors) == 1 and isinstance(old_errors[0], SandboxError)
        assert "obsolete" in str(old_errors[0]).lower()
        assert state["executed_on_old"] is False

        # Destroying the retained obsolete handle must NOT delete or overwrite sbx-2's lease.
        first_sbx.destroy(purge_workspace=True)
        first_sbx.destroy(purge_workspace=False)
        persisted = lease_store.load("Agent", "thread")
        assert persisted is not None
        assert persisted.sandbox_id == "sbx-2"
        assert persisted.state == "running"
        assert deleted_ids == []
    finally:
        provider.close()


def test_e2b_post_pause_lease_save_failure_reconnects_paused_sandbox() -> None:
    from datetime import datetime, timedelta, timezone

    create_count = 0
    connect_count = 0
    fail_flag = {"snap": True}

    class _ConditionalFailLeaseStore(ThreadBackedSandboxLeaseStore):
        def save(self, lease) -> None:
            if fail_flag["snap"] and lease.state == "snapshotted":
                raise RuntimeError("save failed")
            super().save(lease)

    def opener(request, timeout=0):
        nonlocal create_count, connect_count
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            create_count += 1
            return _Response(json.dumps({"sandboxID": f"sbx-pf-{create_count}", "envdAccessToken": "tok-init"}).encode())
        if path == "/sandboxes/sbx-pf-1/pause":
            return _Response()
        if path == "/v2/sandboxes/sbx-pf-1/connect":
            connect_count += 1
            return _Response(b'{"sandboxID":"sbx-pf-1","envdAccessToken":"tok-reconnected"}')
        if path == "/process.Process/Start":
            return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True}}, terminal={}))
        raise AssertionError(path)

    lease_store = _ConditionalFailLeaseStore(InMemoryThreadStore())
    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=lease_store,
        host_node="tests",
        http_open=opener,
    )
    try:
        sbx, lease, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "base", "egress": "allow_all"}, "profile"))
        old_iso = (datetime.now(timezone.utc) - timedelta(minutes=30)).isoformat().replace("+00:00", "Z")
        lease.created_at_utc = old_iso
        lease.last_active_utc = old_iso
        lease_store.save(lease)

        assert provider.reap_idle(300.0, snapshot_on_idle=True) == 0
        assert lease_store.load("Agent", "thread").state == "running"

        fail_flag["snap"] = False
        res = sbx.exec("echo ok")
        assert res.exit_code == 0
        assert create_count == 1
        assert connect_count == 1
        assert sbx.sandbox_id == "sbx-pf-1"
    finally:
        provider.close()


def test_e2b_queued_command_during_failed_idle_pause_reuses_original_sandbox() -> None:
    import threading
    from datetime import datetime, timedelta, timezone

    create_count = 0
    connect_count = 0
    pause_entered = threading.Event()
    release_pause = threading.Event()

    def opener(request, timeout=0):
        nonlocal create_count, connect_count
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            create_count += 1
            return _Response(json.dumps({"sandboxID": f"sbx-cf-{create_count}", "envdAccessToken": f"tok-{create_count}"}).encode())
        if path == "/sandboxes/sbx-cf-1/pause":
            pause_entered.set()
            assert release_pause.wait(timeout=5.0)
            raise HTTPError(request.full_url, 500, "pause failed", None, None)
        if path == "/v2/sandboxes/sbx-cf-1/connect":
            connect_count += 1
            return _Response(b'{"sandboxID":"sbx-cf-1","envdAccessToken":"tok-connect"}')
        if path == "/process.Process/Start":
            return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True}}, terminal={}))
        raise AssertionError(path)

    lease_store = ThreadBackedSandboxLeaseStore(InMemoryThreadStore())
    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=lease_store,
        host_node="tests",
        http_open=opener,
    )
    try:
        sbx, lease, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "base", "egress": "allow_all"}, "profile"))
        old_iso = (datetime.now(timezone.utc) - timedelta(minutes=30)).isoformat().replace("+00:00", "Z")
        lease.created_at_utc = old_iso
        lease.last_active_utc = old_iso
        lease_store.save(lease)

        reap_res: list[int] = []
        t_reap = threading.Thread(target=lambda: reap_res.append(provider.reap_idle(300.0, snapshot_on_idle=True)))
        t_reap.start()
        assert pause_entered.wait(timeout=5.0)

        cmd_res: list = []
        t_cmd = threading.Thread(target=lambda: cmd_res.append(sbx.exec("echo still-alive")))
        t_cmd.start()
        threading.Event().wait(0.05)
        release_pause.set()

        t_reap.join(timeout=5.0)
        t_cmd.join(timeout=5.0)
        assert reap_res == [0]
        assert len(cmd_res) == 1 and cmd_res[0].exit_code == 0
        assert create_count == 1
        assert connect_count == 0
        assert sbx.sandbox_id == "sbx-cf-1"
    finally:
        provider.close()


def test_e2b_snapshot_serializes_with_recovery_and_rejects_obsolete_handle() -> None:
    import threading

    create_count = 0
    counter_lock = threading.Lock()
    pause_entered = threading.Event()
    release_pause = threading.Event()
    paused_ids: list[str] = []

    def opener(request, timeout=0):
        nonlocal create_count
        path = urlparse(request.full_url).path
        if path == "/v2/sandboxes":
            with counter_lock:
                create_count += 1
                cid = create_count
            return _Response(json.dumps({"sandboxID": f"sbx-{cid}", "envdAccessToken": f"tok-{cid}"}).encode())
        if path.endswith("/pause"):
            sbx_id = path[len("/sandboxes/"):-len("/pause")]
            with counter_lock:
                paused_ids.append(sbx_id)
            if sbx_id == "sbx-1":
                pause_entered.set()
                assert release_pause.wait(timeout=5.0)
            return _Response()
        if path == "/v2/sandboxes/sbx-1/connect":
            raise HTTPError(request.full_url, 404, "gone", None, None)
        if path == "/v2/sandboxes/sbx-2/connect":
            return _Response(b'{"sandboxID":"sbx-2","envdAccessToken":"tok-2"}')
        if path == "/process.Process/Start":
            sbx_id = _headers(request)["e2b-sandbox-id"]
            proc = json.loads(request.data[5:].decode())["process"]
            if sbx_id == "sbx-1" and proc["cmd"] == "/bin/sh":
                raise HTTPError(request.full_url, 502, "bad gateway", None, None)
            return _Response(_start_response({"start": {"pid": 1}}, {"end": {"exited": True}}, terminal={}))
        raise AssertionError(path)

    lease_store = ThreadBackedSandboxLeaseStore(InMemoryThreadStore())
    provider = E2BSandboxProvider(
        sandbox_binding({"backend": "e2b", "api_key": "test-key", "profiles": {}}),
        base_dir=None,
        lease_store=lease_store,
        host_node="tests",
        http_open=opener,
    )
    try:
        sbx, _, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "base", "egress": "allow_all"}, "profile"))

        snap_res: list = []
        t_snap = threading.Thread(target=lambda: snap_res.append(sbx.snapshot()))
        t_snap.start()
        assert pause_entered.wait(timeout=5.0)

        exec_res: list = []
        t_exec = threading.Thread(target=lambda: exec_res.append(sbx.exec("echo recover")))
        t_exec.start()
        threading.Event().wait(0.05)
        release_pause.set()

        t_snap.join(timeout=5.0)
        t_exec.join(timeout=5.0)
        assert snap_res[0].sandbox_id == "sbx-1"
        assert snap_res[0].state == "snapshotted"
        assert exec_res[0].exit_code == 0
        assert sbx.sandbox_id == "sbx-2"
        persisted = lease_store.load("Agent", "thread")
        assert persisted.sandbox_id == "sbx-2"
        assert persisted.state == "running"

        persisted.sandbox_id = "sbx-3"
        lease_store.save(persisted)
        with pytest.raises(SandboxError, match="obsolete"):
            sbx.snapshot()
        assert paused_ids == ["sbx-1"]

        # Reaping and reconnecting the same sandbox publishes a new handle; the old one would save outdated lease data.
        persisted.sandbox_id = "sbx-2"
        persisted.last_active_utc = "2020-01-01T00:00:00Z"
        lease_store.save(persisted)
        threading.Event().wait(0.02)
        assert provider.reap_idle(0, True) == 1
        reconnected, _, _, _ = provider.acquire("Agent", "thread", "profile", sandbox_profile({"image": "base", "egress": "allow_all"}, "profile"))
        assert reconnected.sandbox_id == "sbx-2" and reconnected is not sbx
        with pytest.raises(SandboxError, match="obsolete"):
            sbx.snapshot()
        assert lease_store.load("Agent", "thread").state == "running"
    finally:
        provider.close()
