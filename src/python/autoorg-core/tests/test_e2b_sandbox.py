from __future__ import annotations

import base64
import json
import socket
from urllib.error import HTTPError
from urllib.parse import urlparse

import pytest

from autoorg_core.sandbox import SandboxError, ThreadBackedSandboxLeaseStore, create_sandbox_provider
from autoorg_core.sandbox_cloud import CloudSandboxProvider
from autoorg_core.sandbox_e2b import E2BSandboxProvider
from autoorg_core.thread_store import InMemoryThreadStore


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
        {"backend": "e2b", "api_key": "test-key", "profiles": {}, **(config or {})},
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

    provider = _provider(opener, config={"api_url": "https://api.mock"})
    assert isinstance(provider, E2BSandboxProvider)
    profile = {
        "image": "configured-template",
        "workdir": "/workspace/unsafe ; value",
        "timeout": 90,
        "egress": "proxy_only",
        "allowed_hosts": ["*.example.org", "registry.example:443"],
        "env": {"PROFILE_VALUE": "yes"},
        "persist_user_toolchains": False,
    }
    try:
        sandbox, lease, created, resumed = provider.acquire("Agent", "thread-1", "profile", profile)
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
                "denyOut": ["0.0.0.0/0", "::/0"],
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

        resumed_sandbox, _, created_again, _ = provider.acquire("Agent", "thread-1", "profile", profile)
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
            {"backend": "daytona"},
            base_dir=None,
            lease_store=ThreadBackedSandboxLeaseStore(InMemoryThreadStore()),
        )
        assert isinstance(daytona, DaytonaSandboxProvider)
        assert daytona.backend_name == "daytona"
        daytona.close()
        e2b_route = create_sandbox_provider(
            {"backend": "e2b", "api_key": "test-key"},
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
        sandbox, _, _, _ = provider.acquire("Agent", "thread", "profile", {"image": "template", "egress": "allow_all"})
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
            body = json.loads(request.data[5:].decode())
            if body["process"]["cmd"] == "/bin/mkdir":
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
                {"image": "template", "workdir": "/workspace"},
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
        sandbox, _, _, _ = provider.acquire("Agent", "thread", "profile", {"image": "template"})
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
            provider.acquire("Agent", "thread", "profile", {"image": "template"})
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
        provider.acquire("Agent", "deny", "profile", {"image": "template", "egress": "deny_all"})
        create = next(req for req in calls if urlparse(req.full_url).path == "/v2/sandboxes")
        payload = _payload(create)
        assert payload["templateID"] == "template"
        assert payload["timeout"] == 300
        assert isinstance(payload["envVars"], dict)
        assert payload["allow_internet_access"] is False
        assert payload["network"] == {
            "allowOut": [],
            "denyOut": ["0.0.0.0/0", "::/0"],
        }
        with pytest.raises(SandboxError, match="Unsupported E2B egress"):
            provider.acquire("Agent", "bad", "profile", {"image": "template", "egress": "unrestricted-ish"})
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
        {"api_key": "test-key", "proxy_public_url": "https://proxy.example.test:8888", "proxy_tls": True},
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
            {
                "image": "template",
                "egress": "proxy_only",
                "allowed_hosts": ["example.com"],
                "credentials": [{"name": "github", "hosts": ["api.github.com"], "secret_env": "SECRET_ENV"}],
                "env": {"SECRET_ENV": "scrub-me"},
            },
        )
        create = next(req for req in calls if urlparse(req.full_url).path == "/v2/sandboxes")
        payload = _payload(create)
        assert payload["allow_internet_access"] is False
        assert payload["network"] == {
            "allowOut": ["198.51.100.10/32", "198.51.100.20/32"],
            "denyOut": ["0.0.0.0/0", "::/0"],
        }
        assert payload["envVars"]["HTTP_PROXY"] == "https://aorg:aorg_px_tok123@proxy.example.test:8888"
        assert "SECRET_ENV" not in payload["envVars"]
        assert any("/tmp/.aorg-proxy-ca-bundle.pem" in c for c in process_cmds)
    finally:
        provider.close()
