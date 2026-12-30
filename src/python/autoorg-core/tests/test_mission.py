from contextlib import nullcontext
import json
import os
from pathlib import Path
import time
from types import SimpleNamespace
from urllib.error import HTTPError
from urllib.request import Request, urlopen

import pytest

from autoorg_core.bindings import OrgBindingsConfig
from autoorg_core import visualizer
from autoorg_core.memory_backends import ScopedMemoryBroker


@pytest.fixture
def host():
    engine = SimpleNamespace(bundle={"ir": {}}, bindings=OrgBindingsConfig(), on_signal=None)
    with visualizer.AutoOrgVisualizerServer(engine, port=0, allow_anonymous_loopback=True) as server:
        yield server.base_url


def test_mission_discovery(host):
    before = time.process_time()
    with urlopen(host + "/mission/discovery", timeout=5) as response:
        assert response.headers.get_content_type() == "application/json"
        discovery = json.load(response)
    node = discovery.pop("node")
    assert discovery == {
        "protocolVersion": 1,
        "runtime": "Python",
        "mode": "visualizer",
        "capabilities": ["bootstrap", "roleTasks", "roleTaskQueue", "state", "flights", "dispatch", "memories", "stream"],
        "cluster": "Standalone",
    }
    assert node["id"] == str(os.getpid())
    assert node["processors"] == (os.cpu_count() or 1)
    assert before <= node["cpuSeconds"] <= time.process_time()
    with urlopen(host + "/mission/discovery", timeout=5) as response:
        assert 0 <= node["uptimeSeconds"] < json.load(response)["node"]["uptimeSeconds"]


def test_pending_approvals_match_bootstrap():
    engine = SimpleNamespace(bundle={"ir": {}}, ir={}, bindings=OrgBindingsConfig(), on_signal=None, actor_states={}, flight_log=[])
    with visualizer.AutoOrgVisualizerServer(engine, port=0, allow_anonymous_loopback=True) as server:
        def get(path):
            with urlopen(server.base_url + path, timeout=5) as response:
                return json.load(response)

        assert get("/api/role-tasks/pending") == {"pending": []}
        server._handle_result("c1", {"__interrupt__": [
            {"actor": "Desk", "role": "Manager", "task": "Approve", "bound_hash": "hash", "task_id": "gate1"}
        ]})
        pending = get("/api/bootstrap")["pendingRoleTasks"]
        assert len(pending) == 1
        assert get("/api/role-tasks/pending") == {"pending": pending}


def test_mission_assets_and_visualizer(host):
    package = Path(visualizer.__file__).parent
    mission = Path(__file__).resolve().parents[3] / "mission-control"
    if not mission.is_dir():
        mission = package / "mission"
    with urlopen(host + "/", timeout=5) as response:
        assert response.read() == (package / "viz_ui.html").read_bytes()
    for path in ("/mission", "/mission/", "/mission/index.html"):
        with urlopen(host + path, timeout=5) as response:
            assert response.headers.get_content_type() == "text/html"
            assert response.read() == (mission / "index.html").read_bytes()
    for pattern, mime in (("*.css", "text/css"), ("*.js", "text/javascript")):
        for file in mission.glob(pattern):
            with urlopen(f"{host}/mission/{file.name}?v=1", timeout=5) as response:
                assert response.headers.get_content_type() == mime
                assert response.read() == file.read_bytes()


def test_mission_rejects_non_assets(host):
    for path in ("missing.js", "nested/index.html", "../viz_ui.html", "%2e%2e/visualizer.py", "api/bootstrap"):
        with pytest.raises(HTTPError) as error:
            urlopen(f"{host}/mission/{path}", timeout=5)
        assert error.value.code == 404


def test_bootstrap_dispatch_schema_tracks_external_routes_after_reload():
    ir = {
        "actors": [{"name": "Desk", "handlers": [
            {"msgType": "Open", "allowedSources": ["Client", "Portal", "Bot"]},
            {"msgType": "Update", "allowedSources": ["*"]},
            {"msgType": "Private", "allowedSources": ["Desk"]},
            {"msgType": "Missing", "allowedSources": ["Client"]},
        ]}],
        "agents": [{"name": "Bot", "modelTier": "small", "receives": ["Ask", "ApproveTask"]}],
        "roleTasks": [{"name": "ApproveTask", "prompt": "Approve?", "contextParams": [], "responseFields": [{"name": "approved", "typeName": "Bool", "optional": False}], "authorizesWhen": {"kind": "ident", "name": "approved"}}],
        "messages": [
            {"name": "Open", "fields": [{"name": "id", "typeName": "Id"},
                                        {"name": "priority", "type": {"name": "Priority"}}]},
            {"name": "Update"}, {"name": "Ask"}, {"name": "Private"},
        ],
        "enums": [{"name": "Priority", "values": ["Low", "High"]}],
    }
    engine = SimpleNamespace(bundle={"ir": ir}, ir=ir, bindings=OrgBindingsConfig(), on_signal=None, actor_states={}, flight_log=[])
    with visualizer.AutoOrgVisualizerServer(engine, port=0, allow_anonymous_loopback=True) as server:
        def schema():
            with urlopen(server.base_url + "/api/bootstrap", timeout=5) as response:
                return json.load(response)["dispatchSchema"]

        assert schema() == {
            "routes": [
                {"externalSender": "Client", "targetActor": "Desk", "msgType": "Open"},
                {"externalSender": "Portal", "targetActor": "Desk", "msgType": "Open"},
                {"externalSender": "*", "targetActor": "Desk", "msgType": "Update"},
                {"externalSender": "*", "targetActor": "Bot", "msgType": "Ask"},
            ],
            "messages": [
                {"name": "Open", "fields": [{"name": "id", "typeName": "Id"},
                                            {"name": "priority", "typeName": "Priority"}]},
                {"name": "Update", "fields": []}, {"name": "Ask", "fields": []},
            ],
            "enums": ir["enums"],
        }
        engine.ir = {}
        engine.bundle = {"ir": engine.ir}
        engine.on_signal("flight", "reload", {"eventKind": "BUNDLE_HOT_SWAPPED"})
        assert schema() == {"routes": [], "messages": [], "enums": []}


def test_conditional_curation_rejects_index_drift():
    ir = {"memories": [{"name": "notes", "kind": "Kv", "classification": "Internal"}]}
    bundle = {"ir": ir}
    memory = ScopedMemoryBroker(bundle)
    backend = memory.get_shared_backend("notes")
    backend.propose("first", "author")
    backend.propose("second", "author")
    backend.propose("second", "other")
    engine = SimpleNamespace(bundle=bundle, ir=ir, memory=memory, bindings=OrgBindingsConfig(), on_signal=None,
                             actor_states={}, flight_log=[])
    with visualizer.AutoOrgVisualizerServer(engine, port=0, allow_anonymous_loopback=True) as server:
        def curate(**body):
            url = server.base_url + "/api/memory/notes/curate"
            with urlopen(_json_post(url, body), timeout=5) as response:
                return json.load(response)["promoted"]

        with urlopen(server.base_url + "/api/bootstrap", timeout=5) as response:
            notes = json.load(response)["memories"]["notes"]
        expected = notes["staged"][1]
        assert curate(index=0, action="discard") == 0
        for index in (0, 1, 2):
            with pytest.raises(HTTPError) as stale:
                curate(index=index, expectedProposal=notes["staged"][index])
            assert stale.value.code == 409
        assert notes["conditionalCuration"] is True
        for index in (None, False, -1, "0"):
            with pytest.raises(HTTPError) as invalid:
                curate(index=index, expectedProposal=expected)
            assert invalid.value.code == 400
        assert backend.read_all() == []
        assert backend.peek_staged() == [("author", "second"), ("other", "second")]
        assert curate(index=0, expectedProposal=expected) == 1
        assert curate(index=0, expectedProposal=notes["staged"][2], action="discard") == 0
        assert backend.read_all() == ["second"]
        assert backend.peek_staged() == []


def test_unsupported_backend_does_not_offer_conditional_curation():
    ir = {"memories": [{"name": "notes", "kind": "Kv", "classification": "Internal"}]}
    backend = SimpleNamespace(read_all=lambda: [], peek_staged=lambda: [("author", "note")])
    memory = SimpleNamespace(use_shared=lambda name: nullcontext(backend))
    engine = SimpleNamespace(bundle={"ir": ir}, ir=ir, memory=memory, bindings=OrgBindingsConfig(), on_signal=None,
                             actor_states={}, flight_log=[])
    with visualizer.AutoOrgVisualizerServer(engine, port=0, allow_anonymous_loopback=True) as server:
        with urlopen(server.base_url + "/api/bootstrap", timeout=5) as response:
            notes = json.load(response)["memories"]["notes"]
        assert "conditionalCuration" not in notes
        body = {"index": 0, "expectedProposal": notes["staged"][0]}
        with pytest.raises(HTTPError) as unsupported:
            urlopen(_json_post(server.base_url + "/api/memory/notes/curate", body), timeout=5)
        assert unsupported.value.code == 409


def _json_post(url, body):
    return Request(url, data=json.dumps(body).encode(), method="POST", headers={"Content-Type": "application/json"})


def _status(url, method="GET", data=None, headers=None):
    headers = dict(headers or {})
    if data is not None:
        headers.setdefault("Content-Type", "application/json")
    try:
        with urlopen(Request(url, data=data, method=method, headers=headers), timeout=5) as response:
            return response.status
    except HTTPError as exc:
        return exc.code


_READ_ROUTES = ["/", "/api/bootstrap", "/api/role-tasks/pending", "/api/stream", "/mission/discovery", "/mission/index.html", "/v1/sandboxes"]
_WRITE_ROUTES = [("POST", "/api/role-tasks/mode"), ("POST", "/api/dispatch"), ("POST", "/v1/sandboxes/a/t/snapshot"), ("DELETE", "/v1/sandboxes/a/t")]


def test_anonymous_loopback_opt_in_allows_only_direct_same_origin_loopback():
    engine = SimpleNamespace(bundle={"ir": {}}, ir={}, bindings=OrgBindingsConfig(), on_signal=None, actor_states={}, flight_log=[])
    with visualizer.AutoOrgVisualizerServer(engine, port=0, allow_anonymous_loopback=True) as server:
        assert _status(server.base_url + "/mission/discovery") == 200
        assert _status(server.base_url + "/api/role-tasks/mode", "POST", b'{"interactive": true}') == 200
        for headers in ({"X-Forwarded-For": "203.0.113.9"}, {"Host": "attacker.example"}):
            for route in _READ_ROUTES:
                assert _status(server.base_url + route, headers=headers) == 401, (route, headers)
            for method, route in _WRITE_ROUTES:
                assert _status(server.base_url + route, method, b"{}", headers) == 401, (route, headers)
        for method, route in _WRITE_ROUTES:
            cross_site = {"Origin": "http://attacker.example"}
            assert _status(server.base_url + route, method, b"{}", cross_site) == 403, route
            assert _status(server.base_url + route, method, b"{}", {"Sec-Fetch-Site": "cross-site"}) == 403, route
        mode = server.base_url + "/api/role-tasks/mode"
        for origin in ("http://[::1", "http://127.0.0.1:99999", "not a url"):
            assert _status(mode, "POST", b"{}", {"Origin": origin}) == 403, origin
        assert _status(mode, "POST", b'{"interactive": true}', {"Content-Type": "text/plain"}) == 415
        assert _status(mode, "POST", b'{"interactive": true}', {"Origin": server.base_url}) == 200
        https_origin = server.base_url.replace("http://", "https://")
        assert _status(mode, "POST", b'{"interactive": true}', {"Origin": https_origin}) == 403


def test_stalled_body_times_out_before_authorization(monkeypatch):
    import socket
    monkeypatch.setattr(visualizer, "VIZ_BODY_READ_TIMEOUT_SEC", 0.5)
    engine = SimpleNamespace(bundle={"ir": {}}, ir={}, bindings=OrgBindingsConfig(), on_signal=None, actor_states={}, flight_log=[])
    with visualizer.AutoOrgVisualizerServer(engine, port=0) as server:
        for method in ("DELETE", "POST"):
            with socket.create_connection(("127.0.0.1", server.port), timeout=5) as sock:
                sock.sendall(f"{method} /v1/sandboxes/a/t HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 5\r\n\r\n".encode())
                assert sock.recv(64).startswith(b"HTTP/1.0 408"), method
        with socket.create_connection(("127.0.0.1", server.port), timeout=5) as sock:
            sock.sendall(b"POST /api/role-tasks/mode HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 50\r\n\r\n")
            started = time.monotonic()
            sock.settimeout(0.2)
            response = b""
            while not response and time.monotonic() - started < 5:
                try:
                    sock.sendall(b" ")
                    response = sock.recv(64)
                except socket.timeout:
                    continue
            assert response.startswith(b"HTTP/1.0 408")
            assert time.monotonic() - started < 2
        for method in ("DELETE", "POST"):
            with socket.create_connection(("127.0.0.1", server.port), timeout=5) as sock:
                sock.sendall(f"{method} /v1/sandboxes/a/t HTTP/1.1\r\nHost: 127.0.0.1\r\nTransfer-Encoding: chunked\r\n\r\n2\r\n{{}}\r\n0\r\n\r\n".encode())
                assert sock.recv(64).startswith(b"HTTP/1.0 411"), method


def test_missing_callbacks_deny_everything_by_default():
    engine = SimpleNamespace(bundle={"ir": {}}, ir={}, bindings=OrgBindingsConfig(), on_signal=None, actor_states={}, flight_log=[])
    with visualizer.AutoOrgVisualizerServer(engine, port=0) as server:
        for route in _READ_ROUTES:
            assert _status(server.base_url + route) == 401, route
        for method, route in _WRITE_ROUTES:
            assert _status(server.base_url + route, method, b"not json") == 401, route


def test_explicit_callbacks_override_loopback_default():
    engine = SimpleNamespace(bundle={"ir": {}}, ir={}, bindings=OrgBindingsConfig(), on_signal=None, actor_states={}, flight_log=[])
    with visualizer.AutoOrgVisualizerServer(
        engine, port=0,
        authorize_read=lambda h: h.headers.get("X-Reader") == "yes",
        authorize_write=lambda h, raw: h.headers.get("X-Writer") == "yes" and raw.startswith(b"{"),
    ) as server:
        assert _status(server.base_url + "/mission/discovery") == 401
        assert _status(server.base_url + "/mission/discovery", headers={"X-Reader": "yes", "X-Forwarded-For": "203.0.113.9"}) == 200
        mode = server.base_url + "/api/role-tasks/mode"
        assert _status(mode, "POST", b'{"interactive": true}') == 401
        assert _status(mode, "POST", b'{"interactive": true}', {"X-Writer": "yes"}) == 200
        seen = []
        server._authorize_write = lambda h, raw: seen.append(raw) or True
        _status(server.base_url + "/v1/sandboxes/a/t", "DELETE", b'{"signed": 1}')
        assert seen == [b'{"signed": 1}']


@pytest.mark.parametrize(("peer", "host", "header", "expected"), [
    ("127.0.0.1", "127.0.0.1:5179", None, True),
    ("::1", "[::1]:5179", None, True),
    ("::ffff:127.0.0.1", "localhost", None, True),
    ("10.0.0.5", "127.0.0.1:5179", None, False),
    ("127.0.0.1", "viz.example.com", None, False),
    ("127.0.0.1", None, None, False),
    ("127.0.0.1", "127.0.0.1", "Forwarded", False),
])
def test_is_direct_loopback_request(peer, host, header, expected):
    headers = {}
    if host is not None:
        headers["Host"] = host
    if header is not None:
        headers[header] = "for=203.0.113.9"
    handler = SimpleNamespace(client_address=(peer, 1234), headers=headers)
    assert visualizer.is_direct_loopback_request(handler) is expected


def test_falsey_callable_callbacks_are_not_replaced_by_anonymous_access():
    class DenyAll:
        def __bool__(self):
            return False

        def __call__(self, *args):
            return False

    engine = SimpleNamespace(bundle={"ir": {}}, ir={}, bindings=OrgBindingsConfig(), on_signal=None, actor_states={}, flight_log=[])
    with visualizer.AutoOrgVisualizerServer(engine, port=0, allow_anonymous_loopback=True,
                                            authorize_read=DenyAll(), authorize_write=DenyAll()) as server:
        assert _status(server.base_url + "/mission/discovery") == 401
        assert _status(server.base_url + "/api/role-tasks/mode", "POST", b'{"interactive": true}') == 401
