import json
import os
from pathlib import Path
import time
from types import SimpleNamespace
from urllib.error import HTTPError
from urllib.request import Request, urlopen

import pytest

from autoorg_core import visualizer
from autoorg_core.memory_backends import ScopedMemoryBroker


@pytest.fixture
def host():
    engine = SimpleNamespace(bundle={"ir": {}}, bindings={}, on_signal=None)
    with visualizer.AutoOrgVisualizerServer(engine, port=0, allow_anonymous_local_development=True) as server:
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
        "requiresAdminAuthorization": False,
    }
    assert node["id"] == str(os.getpid())
    assert node["processors"] == (os.cpu_count() or 1)
    assert before <= node["cpuSeconds"] <= time.process_time()
    with urlopen(host + "/mission/discovery", timeout=5) as response:
        assert 0 <= node["uptimeSeconds"] < json.load(response)["node"]["uptimeSeconds"]


def test_visualizer_defaults_to_deny_and_requires_loopback_for_anonymous_opt_in():
    engine = SimpleNamespace(bundle={"ir": {}}, ir={}, bindings={}, on_signal=None,
                             actor_states={}, flight_log=[])
    with visualizer.AutoOrgVisualizerServer(engine, port=0) as server:
        for path in ("/", "/api/bootstrap", "/api/stream", "/v1/sandboxes"):
            with pytest.raises(HTTPError) as denied:
                urlopen(server.base_url + path, timeout=5)
            assert denied.value.code == 401
        request = Request(server.base_url + "/api/role-tasks/mode", data=b'{"interactive":false}')
        with pytest.raises(HTTPError) as denied:
            urlopen(request, timeout=5)
        assert denied.value.code == 401

    with visualizer.AutoOrgVisualizerServer(
        engine, host="0.0.0.0", port=0, allow_anonymous_local_development=True
    ) as server:
        with pytest.raises(HTTPError) as denied:
            urlopen(f"http://127.0.0.1:{server.port}/api/bootstrap", timeout=5)
        assert denied.value.code == 401


def test_visualizer_authorization_callbacks_apply_to_read_write_and_sandbox_routes():
    engine = SimpleNamespace(bundle={"ir": {}}, ir={}, bindings={}, on_signal=None,
                             actor_states={}, flight_log=[])
    with visualizer.AutoOrgVisualizerServer(
        engine,
        port=0,
        authorize_read=lambda request: request.headers.get("X-Reader") == "yes",
        authorize_write=lambda request: request.headers.get("X-Writer") == "yes",
        authorize_admin=lambda request: request.headers.get("X-Admin") == "yes",
    ) as server:
        with pytest.raises(HTTPError) as denied:
            urlopen(server.base_url + "/api/bootstrap", timeout=5)
        assert denied.value.code == 401
        with urlopen(Request(server.base_url + "/api/bootstrap", headers={"X-Reader": "yes"}), timeout=5) as response:
            assert response.status == 200

        mode = Request(server.base_url + "/api/role-tasks/mode", data=b'{"interactive":false}')
        with pytest.raises(HTTPError) as denied:
            urlopen(mode, timeout=5)
        assert denied.value.code == 401
        mode.add_header("X-Writer", "yes")
        with urlopen(mode, timeout=5) as response:
            assert response.status == 200

        snapshot = Request(server.base_url + "/v1/sandboxes/lease/snapshot", data=b"{}",
                           headers={"X-Writer": "yes"})
        with pytest.raises(HTTPError) as denied:
            urlopen(snapshot, timeout=5)
        assert denied.value.code == 401
        snapshot.add_header("X-Admin", "yes")
        with pytest.raises(HTTPError) as missing:
            urlopen(snapshot, timeout=5)
        assert missing.value.code == 404


def test_pending_approvals_match_bootstrap():
    engine = SimpleNamespace(bundle={"ir": {}}, ir={}, bindings={}, on_signal=None, actor_states={}, flight_log=[])
    with visualizer.AutoOrgVisualizerServer(engine, port=0, allow_anonymous_local_development=True) as server:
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
    engine = SimpleNamespace(bundle={"ir": ir}, ir=ir, bindings={}, on_signal=None, actor_states={}, flight_log=[])
    with visualizer.AutoOrgVisualizerServer(engine, port=0, allow_anonymous_local_development=True) as server:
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
        engine.on_signal("flight", "reload", {"eventKind": "HOT_SWAP_LAW"})
        assert schema() == {"routes": [], "messages": [], "enums": []}


def test_conditional_curation_rejects_index_drift():
    ir = {"memories": [{"name": "notes", "kind": "Kv", "classification": "Internal"}]}
    bundle = {"ir": ir}
    memory = ScopedMemoryBroker(bundle)
    backend = memory.get_shared_backend("notes")
    backend.propose("first", "author")
    backend.propose("second", "author")
    backend.propose("second", "other")
    engine = SimpleNamespace(bundle=bundle, ir=ir, memory=memory, bindings={}, on_signal=None,
                             actor_states={}, flight_log=[])
    with visualizer.AutoOrgVisualizerServer(engine, port=0, allow_anonymous_local_development=True) as server:
        def curate(**body):
            url = server.base_url + "/api/memory/notes/curate"
            with urlopen(url, data=json.dumps(body).encode(), timeout=5) as response:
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
    memory = SimpleNamespace(get_shared_backend=lambda name: backend)
    engine = SimpleNamespace(bundle={"ir": ir}, ir=ir, memory=memory, bindings={}, on_signal=None,
                             actor_states={}, flight_log=[])
    with visualizer.AutoOrgVisualizerServer(engine, port=0, allow_anonymous_local_development=True) as server:
        with urlopen(server.base_url + "/api/bootstrap", timeout=5) as response:
            notes = json.load(response)["memories"]["notes"]
        assert "conditionalCuration" not in notes
        body = {"index": 0, "expectedProposal": notes["staged"][0]}
        with pytest.raises(HTTPError) as unsupported:
            urlopen(server.base_url + "/api/memory/notes/curate", data=json.dumps(body).encode(), timeout=5)
        assert unsupported.value.code == 409
