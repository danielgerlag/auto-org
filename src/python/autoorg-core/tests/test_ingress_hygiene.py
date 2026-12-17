"""Phase-0 ingress hygiene: target checks, keyless signed envelope ids, key fallback, cluster hop parity."""
from __future__ import annotations

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import socket
import threading
import time
from urllib.error import HTTPError
from urllib.request import Request, urlopen

import pytest

from autoorg_core.bindings import OrgBindingsValidationError, server_timeout_sec, validate_bindings_config
from autoorg_core.cluster import ClusterPeer, OrgClusterRouter, pick_owner
from autoorg_core.ingress import (
    OrgHttpIngressServer,
    SignedRoleTaskVerifier,
    derive_ingress_envelope_id,
    validate_external_ingress_target,
)
from autoorg_core.kernel import SINGLETON_KEY, actor_instance_key

# The server tests below cover the synchronous path, which `[ingress] inbox = "off"` keeps.
SYNC_PATH = {"inbox": "off"}


def test_derive_ingress_envelope_id_matches_the_shared_golden_vectors():
    assert derive_ingress_envelope_id(
        "Acme", "post", "/v1/ingress/Intake/Submit", "Partner", None, "1700000000", b'{"payload":{"id":"k-1"}}',
    ) == "ing_b8e858a28ee8651c04ef96f7114270bd"
    assert derive_ingress_envelope_id(
        "org-\u00fcber", "POST", "/v1/orgs/org-\u00fcber/ingress/Intake/Submit", "Gr\u00fc\u00dfe", "corr-7", "1700000123",
        '{"payload":{"note":"h\u00e9"}}'.encode("utf-8"),
    ) == "ing_d0d87270be62f1d7a59baa16d8337b2b"


def test_validate_external_ingress_target_rejects_external_and_unknown_targets():
    ir = {"actors": [{"name": "Echo"}], "agents": [{"name": "Helper"}]}
    assert validate_external_ingress_target(ir, "Echo") is None
    assert validate_external_ingress_target(ir, "Helper") is None
    assert "External" in validate_external_ingress_target(ir, "External")
    assert "Nope" in validate_external_ingress_target(ir, "Nope")


def test_actor_instance_key_falls_back_to_the_singleton_like_dotnet():
    keyed = {"keyBy": {"name": "id"}}
    assert actor_instance_key(keyed, {"id": "k"}) == "k"
    assert actor_instance_key(keyed, {"id": 7}) == "7"
    assert actor_instance_key(keyed, {"id": True}) == "true"
    assert actor_instance_key(keyed, {"id": False}) == "false"
    assert actor_instance_key(keyed, {"id": 1.0}) == "1"
    assert actor_instance_key(keyed, {"id": 1.5}) == "1.5"
    assert actor_instance_key(keyed, {"id": 1e20}) == "1E+20"
    assert actor_instance_key(keyed, {}) == SINGLETON_KEY
    assert actor_instance_key(keyed, {"id": None}) == SINGLETON_KEY
    assert actor_instance_key({"keyBy": None}, {"id": "k"}) == SINGLETON_KEY


def test_server_timeouts_are_validated_and_default_when_absent():
    bindings = {"server": {"cluster_forward_timeout_sec": 2.5, "orleans_response_timeout_sec": "45"}}
    validate_bindings_config(bindings)
    assert server_timeout_sec(bindings, "cluster_forward_timeout_sec") == 2.5
    assert server_timeout_sec(bindings, "orleans_response_timeout_sec") == 45.0
    assert server_timeout_sec({}, "cluster_forward_timeout_sec", 15.0) == 15.0
    for bad in (0, -1, "soon", True):
        for key in ("cluster_forward_timeout_sec", "orleans_response_timeout_sec"):
            with pytest.raises(OrgBindingsValidationError):
                validate_bindings_config({"server": {key: bad}})


def _remote_key(ring: list[ClusterPeer], owner: str) -> str:
    return next(k for k in (f"k{i}" for i in range(200)) if pick_owner("Echo", k, ring).peer_id == owner)


_ENVELOPE = {"envelope_id": "e1", "correlation_id": "c1", "sender": "Client", "target": "Echo",
             "msg_type": "Ping", "payload": {}}


def test_cluster_router_sends_the_cluster_secret_to_the_owner():
    seen: list[str | None] = []

    class Peer(BaseHTTPRequestHandler):
        def log_message(self, *args):
            return

        def do_POST(self):
            self.rfile.read(int(self.headers.get("Content-Length", "0")))
            seen.append(self.headers.get("X-AutoOrg-Cluster-Secret"))
            self.send_response(200)
            self.send_header("Content-Length", "0")
            self.end_headers()

    srv = ThreadingHTTPServer(("127.0.0.1", 0), Peer)
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    try:
        ring = [ClusterPeer("self", "http://127.0.0.1:1"), ClusterPeer("peer", f"http://127.0.0.1:{srv.server_address[1]}")]
        key = _remote_key(ring, "peer")
        for secret in ("hop-secret", None):
            router = OrgClusterRouter("self", "http://127.0.0.1:1", static_peers=ring, cluster_secret=secret)
            assert router.route_or_forward("Echo", key, dict(_ENVELOPE), "self")[0]
        assert seen == ["hop-secret", None]
    finally:
        srv.shutdown()
        srv.server_close()


def test_cluster_router_uses_the_configured_forward_timeout():
    silent = socket.socket()
    silent.bind(("127.0.0.1", 0))
    silent.listen(16)
    try:
        ring = [ClusterPeer("self", "http://127.0.0.1:1"), ClusterPeer("silent", f"http://127.0.0.1:{silent.getsockname()[1]}")]
        router = OrgClusterRouter("self", "http://127.0.0.1:1", static_peers=ring, forward_timeout_sec=0.3)
        started = time.monotonic()
        with pytest.raises(RuntimeError):
            router.route_or_forward("Echo", _remote_key(ring, "silent"), dict(_ENVELOPE), "self")
        assert time.monotonic() - started < 10
    finally:
        silent.close()


class _RecordingEngine:
    def __init__(self):
        self.ir = {"name": "HygieneOrg", "actors": [{"name": "Echo"}], "agents": [], "roles": []}
        self.bundle = {"orgName": "HygieneOrg"}
        self.calls: list[dict] = []

    def submit_external(self, corr_id, sender, target, msg_type, payload, envelope_id=None, ingress_root=False):
        self.calls.append({"target": target, "envelope_id": envelope_id})
        return {}


def _post(base_url: str, path: str, raw: bytes, secret: str | None, ts: str) -> int:
    headers = {"X-Sender": "Client"}
    if secret is not None:
        headers["X-AutoOrg-Timestamp"] = ts
        headers["X-AutoOrg-Signature"] = SignedRoleTaskVerifier.compute_ingress_signature(
            secret, "POST", path, "Client", None, None, ts, raw)
    try:
        with urlopen(Request(f"{base_url}{path}", data=raw, headers=headers, method="POST"), timeout=5) as resp:
            return resp.status
    except HTTPError as exc:
        return exc.code


def test_ingress_server_404s_bad_targets_and_derives_keyless_signed_envelope_ids():
    raw = json.dumps({"id": "K1"}).encode("utf-8")
    engine = _RecordingEngine()
    with OrgHttpIngressServer(engine, port=0, ingress_hmac_secret="ing-sec", inbox_bindings=SYNC_PATH) as srv:
        for target in ("Nope", "External"):
            assert _post(srv.base_url, f"/ingress/{target}/Ping", raw, "ing-sec", str(int(time.time()))) == 404
        assert engine.calls == []

        ts = str(int(time.time()))
        assert _post(srv.base_url, "/ingress/Echo/Ping", raw, "ing-sec", ts) == 202
        assert _post(srv.base_url, "/ingress/Echo/Ping", raw, "ing-sec", ts) == 202
    expected = derive_ingress_envelope_id("HygieneOrg", "POST", "/ingress/Echo/Ping", "Client", None, ts, raw)
    assert [c["envelope_id"] for c in engine.calls] == [expected, expected]

    unsigned = _RecordingEngine()
    with OrgHttpIngressServer(unsigned, port=0, inbox_bindings=SYNC_PATH) as srv:
        assert _post(srv.base_url, "/ingress/External/Ping", raw, None, "") == 404
        assert _post(srv.base_url, "/ingress/Echo/Ping", raw, None, "") == 202
    assert [c["envelope_id"] for c in unsigned.calls] == [None]


def test_webhook_broker_lists_a_gate_only_once_its_approver_was_notified():
    """.NET `WebhookBroker_ListsAGateOnlyOnceItsApproverWasNotified`."""
    from autoorg_core.ingress import WebhookRoleTaskBroker
    received, release = threading.Event(), threading.Event()

    class Notify(BaseHTTPRequestHandler):
        def do_POST(self):
            self.rfile.read(int(self.headers.get("Content-Length") or 0))
            received.set()
            release.wait(10)
            self.send_response(200)
            self.end_headers()

        def log_message(self, *args):
            pass

    server = ThreadingHTTPServer(("127.0.0.1", 0), Notify)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    try:
        broker = WebhookRoleTaskBroker(SignedRoleTaskVerifier("Org", "secret"),
                                       f"http://127.0.0.1:{server.server_address[1]}/notify", timeout_sec=1.0)
        gate = {"correlation_id": "corr", "actor": "Gate", "actor_key": "a", "role": "Lead", "task": "Approve",
                "bound_hash": "hash", "task_id": "effect_a"}
        waiter = threading.Thread(target=broker.assign_role_task, args=(gate,))
        waiter.start()
        assert received.wait(10)
        assert broker.list_pending() == []
        release.set()
        deadline = time.monotonic() + 5
        while not broker.list_pending() and time.monotonic() < deadline:
            time.sleep(0.01)
        assert [g["task_id"] for g in broker.list_pending()] == ["effect_a"]
        waiter.join(10)
        assert broker.list_pending() == []
    finally:
        server.shutdown()


def test_webhook_role_task_broker_fails_closed_without_ir():
    from autoorg_core.ingress import SignedRoleTaskVerifier, WebhookRoleTaskBroker
    verifier = SignedRoleTaskVerifier("Org", "secret")
    broker = WebhookRoleTaskBroker(verifier, timeout_sec=2.0)
    gate = {
        "correlation_id": "corr-1",
        "actor": "Gate",
        "key": "k1",
        "role": "Lead",
        "task": "Approve",
        "bound_hash": "h1",
        "task_id": "rt_fail_closed",
    }
    waiter = threading.Thread(target=broker.assign_role_task, args=(gate,))
    waiter.start()
    try:
        deadline = time.monotonic() + 2
        while not broker.list_pending() and time.monotonic() < deadline:
            time.sleep(0.01)
        assert broker.list_pending()
        exp = int(time.time()) + 300
        fake_sha = "a" * 64
        sig = verifier.sign("corr-1", "Gate", "k1", "Lead", "Approve", "h1", "rt_fail_closed", "lead@corp", fake_sha, exp)
        ok, err, conflict = broker.try_submit_signed_response({
            "correlationId": "corr-1",
            "actorName": "Gate",
            "actorKey": "k1",
            "roleName": "Lead",
            "taskName": "Approve",
            "boundHash": "h1",
            "taskId": "rt_fail_closed",
            "principalId": "lead@corp",
            "response": {"approved": True},
            "responseSha256": fake_sha,
            "expiresAt": exp,
            "signatureHex": sig,
        })
        assert not ok and not conflict
        assert "unavailable" in err.lower()
    finally:
        waiter.join(5)
