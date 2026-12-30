"""Phase-1 synchronous admission control: `[ingress] max_inflight` and `max_waiters_per_key`."""
from __future__ import annotations

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import threading
from urllib.error import HTTPError
from urllib.request import Request, urlopen

import pytest

from autoorg_core.bindings import IngressBindingEntry, OrgBindingsValidationError, parse_bindings
from autoorg_core.cluster import ClusterPeer, OrgClusterRouter, pick_owner
from autoorg_core.ingress import OrgHttpIngressServer
from autoorg_core.ingress_admission import (
    INGRESS_SATURATED,
    KEY_SATURATED,
    IngressAdmissionController,
    IngressBackpressureError,
    compute_retry_after_sec,
)

# These tests cover the synchronous path, which `[ingress] inbox = "off"` keeps.
SYNC_PATH = IngressBindingEntry(inbox="off")


def test_ingress_bindings_are_validated():
    parse_bindings({"ingress": {"max_inflight": 64, "max_waiters_per_key": 0}})
    parse_bindings({"ingress": {}})
    for bad in ({"max_inflight": -1}, {"max_inflight": 1.5}, {"max_inflight": "2"}, {"max_inflight": True},
                {"max_waiters_per_key": -3}, {"inbox": "maybe"}):
        with pytest.raises(OrgBindingsValidationError):
            parse_bindings({"ingress": bad})
    with pytest.raises(OrgBindingsValidationError):
        parse_bindings({"ingress": 5})


def test_retry_after_is_the_clamped_ewma_formula():
    assert compute_retry_after_sec(None) == 1
    assert compute_retry_after_sec(0.2) == 1
    assert compute_retry_after_sec(2.3) == 3
    assert compute_retry_after_sec(2.3, waiters=3) == 7
    assert compute_retry_after_sec(500) == 300


def test_admission_caps_inflight_and_key_waiters():
    admission = IngressAdmissionController.from_binding("Org", IngressBindingEntry(max_inflight=1, max_waiters_per_key=1))
    lease = admission.admit()
    with pytest.raises(IngressBackpressureError) as exc:
        admission.admit()
    assert (exc.value.code, exc.value.retry_after_sec) == (INGRESS_SATURATED, 1)
    lease.release()
    lease.release()
    assert admission.inflight == 0
    admission.admit().release()

    assert admission.enter_key_wait("Slow:k", lock_busy=False) is None
    waiter = admission.enter_key_wait("Slow:k", lock_busy=True)
    assert admission.sync_waiters == 1
    with pytest.raises(IngressBackpressureError) as exc:
        admission.enter_key_wait("Slow:k", lock_busy=True)
    assert exc.value.code == KEY_SATURATED
    admission.enter_key_wait("Slow:other", lock_busy=True).release()
    waiter.release()
    assert admission.sync_waiters == 0

    unbounded = IngressAdmissionController.from_binding("Org", IngressBindingEntry())
    leases = [unbounded.admit() for _ in range(50)]
    assert unbounded.inflight == 50
    for lease in leases:
        lease.release()


def test_ingress_metrics_use_the_shared_instrument_names(monkeypatch):
    metrics = pytest.importorskip("opentelemetry.metrics")
    from autoorg_core.telemetry import IngressMetrics

    recorded: list[tuple[str, int, dict]] = []
    gauges: dict[str, object] = {}
    histograms: dict[str, str] = {}
    samples: list[tuple[str, float, dict]] = []

    class Instrument:
        def __init__(self, name):
            self.name = name

        def add(self, value, attrs):
            recorded.append((self.name, value, dict(attrs)))

        def record(self, value, attrs):
            samples.append((self.name, value, dict(attrs)))

    class Meter:
        def create_histogram(self, name, *, unit, **_):
            histograms[name] = unit
            return Instrument(name)

        def create_counter(self, name, **_):
            return Instrument(name)

        def create_up_down_counter(self, name, **_):
            return Instrument(name)

        def create_observable_gauge(self, name, callbacks, **_):
            gauges[name] = callbacks[0]

    monkeypatch.setattr(metrics, "get_meter", lambda *args, **kwargs: Meter())
    instruments = IngressMetrics()
    admission = IngressAdmissionController("MetricsOrg", max_inflight=1)
    instruments.register(admission)
    instruments.admitted({"org.name": "MetricsOrg"})
    instruments.inflight(1, {"org.name": "MetricsOrg"})
    instruments.rejected({"org.name": "MetricsOrg", "reason": INGRESS_SATURATED})
    assert [r[0] for r in recorded] == ["aorg.ingress.admitted", "aorg.ingress.inflight", "aorg.ingress.rejected"]
    assert recorded[2][2] == {"org.name": "MetricsOrg", "reason": INGRESS_SATURATED}
    attrs = {"org.name": "MetricsOrg"}
    instruments.queue_wait(0.25, attrs)
    instruments.handoff_latency(0.5, attrs)
    instruments.end_to_end(1.25, attrs)
    assert histograms == {
        "aorg.ingress.queue_wait": "s",
        "aorg.ingress.handoff_latency": "s",
        "aorg.ingress.end_to_end": "s",
    }
    assert samples == [
        ("aorg.ingress.queue_wait", 0.25, attrs),
        ("aorg.ingress.handoff_latency", 0.5, attrs),
        ("aorg.ingress.end_to_end", 1.25, attrs),
    ]
    waiter = admission.enter_key_wait("Slow:k", lock_busy=True)
    [obs] = gauges["aorg.ingress.sync_waiters"](None)
    assert (obs.value, obs.attributes) == (1, {"org.name": "MetricsOrg"})
    waiter.release()


class _Engine:
    def __init__(self, raise_key_saturated: bool = False):
        self.ir = {"name": "AdmissionOrg", "actors": [{"name": "Echo"}], "agents": [], "roles": []}
        self.bundle = {"orgName": "AdmissionOrg"}
        self.calls: list[dict] = []
        self.raise_key_saturated = raise_key_saturated

    def submit_external(self, corr_id, sender, target, msg_type, payload, envelope_id=None, ingress_root=False):
        if self.raise_key_saturated:
            raise IngressBackpressureError(KEY_SATURATED, 4, "busy key")
        self.calls.append({"target": target, "ingress_root": ingress_root})
        return {}


def _post(base_url: str, target: str):
    req = Request(f"{base_url}/ingress/{target}/Ping", data=json.dumps({"id": "K1"}).encode("utf-8"),
                  headers={"X-Sender": "Client", "X-Correlation-Id": "C1"}, method="POST")
    try:
        with urlopen(req, timeout=5) as resp:
            return resp.status, dict(resp.headers), json.loads(resp.read())
    except HTTPError as exc:
        return exc.code, dict(exc.headers), json.loads(exc.read())


def test_ingress_server_429s_when_saturated_after_target_checks():
    engine = _Engine()
    engine.ingress_admission = IngressAdmissionController("AdmissionOrg", max_inflight=1)
    with OrgHttpIngressServer(engine, port=0, inbox_binding=SYNC_PATH) as srv:
        assert srv.ingress_admission is engine.ingress_admission
        lease = srv.ingress_admission.admit()
        assert _post(srv.base_url, "Nope")[0] == 404
        status, headers, body = _post(srv.base_url, "Echo")
        assert status == 429
        assert headers["Retry-After"] == "1"
        assert body == {"ok": False, "code": INGRESS_SATURATED, "error": body["error"], "correlationId": "C1"}
        assert engine.calls == []
        lease.release()
        assert _post(srv.base_url, "Echo")[0] == 202
        assert srv.ingress_admission.inflight == 0
    assert engine.calls == [{"target": "Echo", "ingress_root": True}]


def test_ingress_server_maps_key_saturation_to_429_and_defaults_are_unbounded():
    with OrgHttpIngressServer(_Engine(raise_key_saturated=True), port=0, inbox_binding=SYNC_PATH) as srv:
        assert (srv.ingress_admission.max_inflight, srv.ingress_admission.max_waiters_per_key) == (0, 0)
        status, headers, body = _post(srv.base_url, "Echo")
        assert (status, headers["Retry-After"], body["code"]) == (429, "4", KEY_SATURATED)
        assert srv.ingress_admission.inflight == 0


def test_cluster_router_surfaces_an_owner_429_as_backpressure():
    forwarded: list[dict] = []

    class Owner(BaseHTTPRequestHandler):
        def log_message(self, *args):
            return

        def do_POST(self):
            forwarded.append(json.loads(self.rfile.read(int(self.headers.get("Content-Length", "0")))))
            raw = json.dumps({"ok": False, "code": KEY_SATURATED, "error": "busy key"}).encode("utf-8")
            self.send_response(429)
            self.send_header("Retry-After", "7")
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)

    srv = ThreadingHTTPServer(("127.0.0.1", 0), Owner)
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    try:
        ring = [ClusterPeer("self", "http://127.0.0.1:1"), ClusterPeer("owner", f"http://127.0.0.1:{srv.server_address[1]}")]
        key = next(k for k in (f"k{i}" for i in range(200)) if pick_owner("Slow", k, ring).peer_id == "owner")
        router = OrgClusterRouter("self", "http://127.0.0.1:1", static_peers=ring)
        envelope = {"envelope_id": "e1", "correlation_id": "c1", "sender": "Client", "target": "Slow",
                    "msg_type": "Work", "payload": {"id": key}, "ingress_root": True}
        with pytest.raises(IngressBackpressureError) as exc:
            router.route_or_forward("Slow", key, envelope, "self")
        assert (exc.value.code, exc.value.retry_after_sec, str(exc.value)) == (KEY_SATURATED, 7, "busy key")
        assert forwarded[0]["ingressRoot"] is True
    finally:
        srv.shutdown()
        srv.server_close()
