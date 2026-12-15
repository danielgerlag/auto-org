"""
End-to-end tests for Python:
  1. HTTP/Webhook ingress, HMAC-signed egress, role-bound SignedApprovalVerifier, and interrupt() callback resume.
  2. LangGraph Visualizer Parity (`AutoOrgVisualizerServer`): shared SVG HTML, `/api/bootstrap`, live SSE `/api/stream`,
     `/api/dispatch`, and in-browser `/api/approvals/{id}/resolve` resuming native LangGraph `interrupt()`.
"""
from __future__ import annotations

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import threading
import time
from urllib.error import HTTPError
from urllib.request import Request, urlopen

from autoorg import (
    AutoOrgLangGraphEngine,
    AutoOrgVisualizerServer,
    OrgHttpIngressServer,
    SignedApprovalVerifier,
    WebhookEgressDispatcher,
)
import sys
sys.path.insert(0, str(Path(__file__).parent))
from test_emulator_e2e import _make_cloud_bundle


def test_python_webhook_ingress_hmac_egress_and_signed_approvals(tmp_path: Path) -> None:
    toml_path = tmp_path / "aorg.toml"
    toml_path.write_text('[actors]\nbackend = "in_memory"\n', encoding="utf-8")

    # Local webhook receiver for approval notifications and signed egress
    notifications: list[dict] = []
    egress_events: list[tuple[bytes, str | None]] = []

    class RecvHandler(BaseHTTPRequestHandler):
        def log_message(self, fmt, *args):
            return

        def do_POST(self):
            raw = self.rfile.read(int(self.headers.get("Content-Length", "0")))
            if self.path == "/notify":
                notifications.append(json.loads(raw.decode("utf-8")))
            elif self.path == "/egress":
                egress_events.append((raw, self.headers.get("X-AutoOrg-Signature")))
            self.send_response(200)
            self.end_headers()

    recv_srv = ThreadingHTTPServer(("127.0.0.1", 0), RecvHandler)
    recv_port = recv_srv.server_address[1]
    threading.Thread(target=recv_srv.serve_forever, daemon=True).start()

    try:
        paid: list[int] = []
        egress = WebhookEgressDispatcher(f"http://127.0.0.1:{recv_port}/egress", hmac_secret="egr-sec")
        engine = AutoOrgLangGraphEngine(
            _make_cloud_bundle(),
            toml_path,
            tools={"PayoutApi": lambda op, ctx, a: (paid.append(int(a["amount_usd"])), "ok")[1]},
            on_external_output=egress,
        )
        verifier = SignedApprovalVerifier("PyCloudDemo", "apr-sec", role_principals={"Manager": ["*@mgr.test"]})

        with OrgHttpIngressServer(
            engine,
            port=0,
            ingress_hmac_secret="ing-sec",
            approval_verifier=verifier,
            notify_webhook_url=f"http://127.0.0.1:{recv_port}/notify",
        ) as srv:
            raw = json.dumps({"order_id": "PY-250", "amount_usd": 250}).encode("utf-8")

            # 1. Unsigned ingress rejected with 401
            bad_req = Request(f"{srv.base_url}/ingress/OrderActor/SubmitOrder", data=raw, headers={"X-Sender": "Client"}, method="POST")
            try:
                urlopen(bad_req, timeout=5)
                assert False, "Expected 401"
            except HTTPError as e:
                assert e.code == 401

            # 1b. Spoofing Manager / ApprovalGranted on /ingress/* is rejected with 403!
            spoof_raw = json.dumps({"order_id": "PY-250", "role": "Manager", "payload_hash": "PY-250"}).encode("utf-8")
            spoof_sig = SignedApprovalVerifier.compute_ingress_signature(
                "ing-sec", "POST", "/ingress/OrderActor/ApprovalGranted", "Manager", None, None, str(int(time.time())), spoof_raw
            )
            try:
                urlopen(Request(
                    f"{srv.base_url}/ingress/OrderActor/ApprovalGranted",
                    data=spoof_raw,
                    headers={"X-Sender": "Manager", "X-AutoOrg-Signature": spoof_sig},
                    method="POST",
                ), timeout=5)
                assert False, "Expected 403 for spoofed ApprovalGranted"
            except HTTPError as e:
                assert e.code == 403

            # 1c. Timer/reminder senders and message types are internal-only, even with a valid signature
            ts = str(int(time.time()))
            for sender, msg in (("__timer__", "__timer__:x"), ("__reminder__", "SubmitOrder"), ("Client", "__reminder__:y")):
                spath = f"/ingress/OrderActor/{msg}"
                ssig = SignedApprovalVerifier.compute_ingress_signature("ing-sec", "POST", spath, sender, None, "idem-s", ts, raw)
                try:
                    urlopen(Request(f"{srv.base_url}{spath}", data=raw, method="POST", headers={
                        "X-Sender": sender, "X-Idempotency-Key": "idem-s", "X-AutoOrg-Timestamp": ts, "X-AutoOrg-Signature": ssig,
                    }), timeout=5)
                    assert False, f"Expected 403 for {sender}/{msg}"
                except HTTPError as e:
                    assert e.code == 403

            # 1d. An otherwise valid signature without X-AutoOrg-Timestamp is replayable, so it is rejected
            untimed_sig = SignedApprovalVerifier.compute_ingress_signature(
                "ing-sec", "POST", "/ingress/OrderActor/SubmitOrder", "Client", "PY-250", "idem-py-250", "", raw
            )
            try:
                urlopen(Request(f"{srv.base_url}/ingress/OrderActor/SubmitOrder", data=raw, method="POST", headers={
                    "X-Sender": "Client", "X-Correlation-Id": "PY-250", "X-Idempotency-Key": "idem-py-250",
                    "X-AutoOrg-Signature": untimed_sig,
                }), timeout=5)
                assert False, "Expected 401 without timestamp"
            except HTTPError as e:
                assert e.code == 401

            # 1f. An Int beyond int32 is the client's error (400 invalid_payload) and never reaches the kernel
            wide_raw = json.dumps({"order_id": "PY-WIDE", "amount_usd": 3_000_000_000}).encode("utf-8")
            wide_sig = SignedApprovalVerifier.compute_ingress_signature(
                "ing-sec", "POST", "/ingress/OrderActor/SubmitOrder", "Client", None, None, ts, wide_raw
            )
            try:
                urlopen(Request(f"{srv.base_url}/ingress/OrderActor/SubmitOrder", data=wide_raw, method="POST", headers={
                    "X-Sender": "Client", "X-AutoOrg-Timestamp": ts, "X-AutoOrg-Signature": wide_sig,
                }), timeout=5)
                assert False, "Expected 400 for an Int beyond int32"
            except HTTPError as e:
                assert e.code == 400
                assert "invalid_payload" in e.read().decode("utf-8")
            assert paid == []
            # 2. Signed ingress parks on Manager interrupt() & posts notification
            sig = SignedApprovalVerifier.compute_ingress_signature(
                "ing-sec", "POST", "/ingress/OrderActor/SubmitOrder", "Client", "PY-250", "idem-py-250", ts, raw
            )

            # 1e. The correlation id is signed: re-targeting a captured request to another correlation fails
            try:
                urlopen(Request(f"{srv.base_url}/ingress/OrderActor/SubmitOrder", data=raw, method="POST", headers={
                    "X-Sender": "Client", "X-Correlation-Id": "OTHER", "X-Idempotency-Key": "idem-py-250",
                    "X-AutoOrg-Timestamp": ts, "X-AutoOrg-Signature": sig,
                }), timeout=5)
                assert False, "Expected 401 for a re-targeted correlation id"
            except HTTPError as e:
                assert e.code == 401
            good_req = Request(
                f"{srv.base_url}/ingress/OrderActor/SubmitOrder",
                data=raw,
                headers={
                    "X-Sender": "Client",
                    "X-Correlation-Id": "PY-250",
                    "X-Idempotency-Key": "idem-py-250",
                    "X-AutoOrg-Timestamp": ts,
                    "X-AutoOrg-Signature": sig,
                },
                method="POST",
            )
            with urlopen(good_req, timeout=5) as resp:
                # Like .NET `OrgHttpIngressHost`: the inbox is on by default and answers 202 + receipt at once.
                assert resp.status == 202
                accepted = json.loads(resp.read())
                assert (accepted["accepted"], accepted["correlationId"]) == (True, "PY-250")
                assert accepted["receiptId"].startswith("rcpt_")
            for _ in range(250):
                if notifications:
                    break
                time.sleep(0.02)
            assert len(notifications) == 1
            assert paid == []

            # 3. Unauthorized principal (including @mgr.test and evil@x@mgr.test) rejected with 403
            for bad_principal in ("bob@intern.test", "@mgr.test", "evil@x@mgr.test"):
                wrong_sig = verifier.sign("PY-250", "OrderActor", "Manager", "PY-250", bad_principal, True)
                wrong_body = json.dumps({
                    "correlationId": "PY-250", "actorName": "OrderActor", "roleName": "Manager",
                    "boundHash": "PY-250", "principalId": bad_principal, "approved": True,
                    "reason": "nope", "signatureHex": wrong_sig,
                }).encode("utf-8")
                try:
                    urlopen(Request(f"{srv.base_url}/approvals/PY-250/decide", data=wrong_body, method="POST"), timeout=5)
                    assert False, f"Expected 403 for {bad_principal}"
                except HTTPError as e:
                    assert e.code == 403

            # 3b. Path correlation_id mismatch rejected with 400
            ok_sig = verifier.sign("PY-250", "OrderActor", "Manager", "PY-250", "alice@mgr.test", True)
            ok_body = json.dumps({
                "correlationId": "PY-250", "actorName": "OrderActor", "roleName": "Manager",
                "boundHash": "PY-250", "principalId": "alice@mgr.test", "approved": True,
                "reason": "Signed OK", "signatureHex": ok_sig,
            }).encode("utf-8")
            try:
                urlopen(Request(f"{srv.base_url}/approvals/WRONG-ID/decide", data=ok_body, method="POST"), timeout=5)
                assert False, "Expected 400 on path mismatch"
            except HTTPError as e:
                assert e.code == 400

            # 4. Valid signed Manager approval resumes interrupt() -> payout + HMAC-signed egress!
            with urlopen(Request(f"{srv.base_url}/approvals/PY-250/decide", data=ok_body, method="POST"), timeout=5) as resp:
                assert resp.status == 200

            assert paid == [250]
            assert len(egress_events) == 1
            egr_raw, egr_hdr = egress_events[0]
            assert SignedApprovalVerifier.verify_webhook_signature("egr-sec", egr_raw, egr_hdr)

            # 5. Replaying a consumed signature is refused
            try:
                urlopen(Request(f"{srv.base_url}/approvals/PY-250/decide", data=ok_body, method="POST"), timeout=5)
                assert False, "Expected 409 for a reused signature"
            except HTTPError as e:
                assert e.code == 409

            # 6. A gate-bound (v2) decision for a gate the engine no longer has parked is not acknowledged as applied
            srv._pending["gate-lost"] = {"correlation_id": "PY-250", "actor": "OrderActor", "role": "Manager",
                                         "bound_hash": "PY-250", "key": "PY-250", "request_id": "gate-lost"}
            exp = int(time.time()) + 300
            v2_body = json.dumps({
                "correlationId": "PY-250", "actorName": "OrderActor", "actorKey": "PY-250", "roleName": "Manager",
                "boundHash": "PY-250", "requestId": "gate-lost", "principalId": "alice@mgr.test", "approved": True,
                "expiresAt": exp,
                "signatureHex": verifier.sign_gate("PY-250", "OrderActor", "PY-250", "Manager", "PY-250", "gate-lost",
                                                   "alice@mgr.test", True, exp),
            }).encode("utf-8")
            try:
                urlopen(Request(f"{srv.base_url}/approvals/gate-lost/decide", data=v2_body, method="POST"), timeout=5)
                assert False, "Expected 409 for a lost gate"
            except HTTPError as e:
                assert e.code == 409
            assert paid == [250]
    finally:
        recv_srv.shutdown()
        recv_srv.server_close()


def test_ingress_signature_known_answer_matches_dotnet_canonical_format() -> None:
    import hashlib
    import hmac as _hmac
    from autoorg_core.ingress import ingress_canonical_bytes

    canonical = ingress_canonical_bytes("post", "/v1/ingress/Gate/Claim", "Employee", "corr-1", "idem1", "1700000000", b'{"x":1}')
    assert canonical == b'4:POST;22:/v1/ingress/Gate/Claim;8:Employee;6:corr-1;5:idem1;10:1700000000\n{"x":1}'
    sig = SignedApprovalVerifier.compute_ingress_signature(
        "s3cret", "POST", "/v1/ingress/Gate/Claim", "Employee", "corr-1", "idem1", "1700000000", b'{"x":1}'
    )
    assert sig == "sha256=" + _hmac.new(b"s3cret", canonical, hashlib.sha256).hexdigest()
    assert sig == "sha256=97537869f682d39e6f922bb53ad2d4e1b0d4e19737c903f3a75fc2306e929ac7"  # .NET ComputeIngressSignature

    now = str(int(time.time()))
    fresh = SignedApprovalVerifier.compute_ingress_signature("s3cret", "POST", "/p", "S", "c", "k", now, b"{}")
    assert SignedApprovalVerifier.verify_ingress_signature("s3cret", "POST", "/p", "S", "c", "k", now, b"{}", fresh)
    assert not SignedApprovalVerifier.verify_ingress_signature("s3cret", "POST", "/p", "S", "other", "k", now, b"{}", fresh)
    untimed = SignedApprovalVerifier.compute_ingress_signature("s3cret", "POST", "/p", "S", "c", "k", "", b"{}")
    for ts in ("", None, " " + now):
        assert not SignedApprovalVerifier.verify_ingress_signature("s3cret", "POST", "/p", "S", "c", "k", ts, b"{}", untimed if not ts else fresh)
    stale = str(int(time.time()) - 900)
    stale_sig = SignedApprovalVerifier.compute_ingress_signature("s3cret", "POST", "/p", "S", "c", "k", stale, b"{}")
    assert not SignedApprovalVerifier.verify_ingress_signature("s3cret", "POST", "/p", "S", "c", "k", stale, b"{}", stale_sig)


def test_gate_bound_approval_signature_known_answer_expiry_and_single_use() -> None:
    import hashlib
    import hmac as _hmac
    from autoorg_core.ingress import select_pending_gate

    now = [1_700_000_000.0]
    verifier = SignedApprovalVerifier("Org", "apr-sec", clock=lambda: now[0])
    canonical = ("19:autoorg.approval.v2;3:Org;6:corr-1;9:GateActor;2:k1;8:RiskLead;2:h1;6:gate-1;"
                 "16:lead@example.com;4:true;10:1700000300")
    sig = verifier.sign_gate("corr-1", "GateActor", "k1", "RiskLead", "h1", "gate-1", "lead@example.com", True, 1_700_000_300)
    assert sig == _hmac.new(b"apr-sec", canonical.encode(), hashlib.sha256).hexdigest()
    assert sig == "0d9140c49e9459289ec03ee09933c7dd60ee6f7e3144e90e4c03b0153fbe741e"  # .NET SignGate

    decision = {"correlationId": "corr-1", "actorName": "GateActor", "actorKey": "k1", "roleName": "RiskLead",
                "boundHash": "h1", "requestId": "gate-1", "principalId": "lead@example.com", "approved": True,
                "expiresAt": 1_700_000_300, "signatureHex": sig}
    assert verifier.verify(decision) == (True, "")
    assert not verifier.verify({**decision, "requestId": "gate-2"})[0]
    assert not verifier.verify({**decision, "actorKey": "k2"})[0]
    assert verifier.try_consume(decision) == (True, "")
    assert verifier.try_consume(decision)[0] is False
    now[0] += 301
    assert verifier.verify(decision) == (False, "Approval decision has expired.")

    legacy = {k: v for k, v in decision.items() if k not in ("expiresAt", "requestId", "actorKey")}
    legacy["signatureHex"] = verifier.sign("corr-1", "GateActor", "RiskLead", "h1", "lead@example.com", True)
    assert verifier.verify(legacy) == (True, "")
    strict = SignedApprovalVerifier("Org", "apr-sec", require_gate_bound=True)
    assert not strict.verify(legacy)[0]

    gate = {"correlation_id": "corr-1", "actor": "GateActor", "role": "RiskLead", "bound_hash": "h1"}
    pending = {"g1": {**gate, "key": "k1"}, "g2": {**gate, "key": "k2"}}
    assert select_pending_gate(pending, legacy)[2] is True
    assert select_pending_gate(pending, {**legacy, "actorKey": "k2"})[0] == "g2"
    assert select_pending_gate(pending, {**legacy, "requestId": "g1"})[0] == "g1"


def test_python_langgraph_visualizer_sse_and_interactive_approval(tmp_path: Path) -> None:
    toml_path = tmp_path / "aorg.toml"
    toml_path.write_text('[actors]\nbackend = "in_memory"\n', encoding="utf-8")
    paid: list[int] = []
    engine = AutoOrgLangGraphEngine(
        _make_cloud_bundle(),
        toml_path,
        tools={"PayoutApi": lambda op, ctx, a: (paid.append(int(a["amount_usd"])), "ok")[1]},
    )

    with AutoOrgVisualizerServer(engine, port=0) as viz:
        # 1. Shared HTML UI served at /
        with urlopen(f"{viz.base_url}/", timeout=5) as r:
            html = r.read().decode("utf-8")
            assert "panel-resizer" in html and "network-svg" in html

        # 2. Bootstrap topology JSON
        with urlopen(f"{viz.base_url}/api/bootstrap", timeout=5) as r:
            boot = json.loads(r.read().decode("utf-8"))
            assert boot["topology"]["orgName"] == "PyCloudDemo"
            assert any(n["id"] == "OrderActor" for n in boot["topology"]["nodes"])

        # 3. Connect SSE stream in background thread and capture live events
        sse_events: list[dict] = []
        stop_sse = threading.Event()

        def _read_sse() -> None:
            try:
                with urlopen(f"{viz.base_url}/api/stream", timeout=10) as stream:
                    for raw_line in stream:
                        if stop_sse.is_set():
                            break
                        line = raw_line.decode("utf-8").strip()
                        if line.startswith("data: "):
                            sse_events.append(json.loads(line[6:]))
                            if any(e.get("eventType") == "run_completed" for e in sse_events):
                                break
            except Exception:
                pass

        t = threading.Thread(target=_read_sse, daemon=True)
        t.start()
        for _ in range(30):
            if any(e.get("eventType") == "connected" for e in sse_events):
                break
            time.sleep(0.05)

        # 3b. Reserved timer/reminder envelopes cannot be dispatched from the visualizer either
        for sender, msg in (("__timer__", "SubmitOrder"), ("Client", "__reminder__:nudge")):
            spoof = json.dumps({"correlationId": "VIZ-X", "externalSender": sender, "targetActor": "OrderActor",
                                "msgType": msg, "payload": {"order_id": "VIZ-X"}}).encode("utf-8")
            try:
                urlopen(Request(f"{viz.base_url}/api/dispatch", data=spoof, method="POST"), timeout=5)
                assert False, f"Expected 403 for {sender}/{msg}"
            except HTTPError as e:
                assert e.code == 403

        # 4. Dispatch $300 order -> pauses on Manager approval and emits SSE `approval_pending`
        disp_body = json.dumps({
            "correlationId": "VIZ-300",
            "externalSender": "Client",
            "targetActor": "OrderActor",
            "msgType": "SubmitOrder",
            "payload": {"order_id": "VIZ-300", "amount_usd": 300},
        }).encode("utf-8")
        with urlopen(Request(f"{viz.base_url}/api/dispatch", data=disp_body, method="POST"), timeout=5) as r:
            assert r.status == 202
            # The inbox is on by default, so the UI's dispatch is admitted like server ingress and gets a receipt.
            dispatched = json.loads(r.read())
            assert dispatched["correlationId"] == "VIZ-300" and dispatched["receiptId"].startswith("rcpt_")
        req_id = None
        for _ in range(40):
            pend = [e for e in sse_events if e.get("eventType") == "approval_pending"]
            if pend:
                req_id = pend[0]["payload"]["requestId"]
                break
            time.sleep(0.05)
        assert req_id is not None, f"Never saw approval_pending in SSE events: {sse_events}"
        assert paid == []

        # 5. Click Approve via `/api/approvals/{req_id}/resolve` -> resumes LangGraph interrupt()!
        res_body = json.dumps({"approved": True, "principal": "mgr@viz.test", "reason": "Looks good"}).encode("utf-8")
        with urlopen(Request(f"{viz.base_url}/api/approvals/{req_id}/resolve", data=res_body, method="POST"), timeout=5) as r:
            assert r.status == 200

        for _ in range(60):
            if paid and any(e.get("eventType") == "run_completed" for e in sse_events):
                break
            time.sleep(0.05)
        stop_sse.set()
        t.join(timeout=2)

        assert paid == [300]
        event_types = {e["eventType"] for e in sse_events}
        assert {"connected", "run_started", "flight", "actor_state", "approval_pending", "approval_resolved", "run_completed",
                "ingress_queue"}.issubset(event_types)
        queue_event = next(e for e in sse_events if e["eventType"] == "ingress_queue")
        assert set(queue_event["payload"]) >= {"depth", "oldestAge"}


def test_visualizer_refuses_an_undeclared_target_with_404_and_completes_the_run(tmp_path: Path) -> None:
    toml_path = tmp_path / "aorg.toml"
    toml_path.write_text('[actors]\nbackend = "in_memory"\n', encoding="utf-8")
    engine = AutoOrgLangGraphEngine(_make_cloud_bundle(), toml_path, tools={"PayoutApi": lambda op, ctx, a: "ok"})
    with AutoOrgVisualizerServer(engine, port=0) as viz:
        events: list[tuple[str, dict]] = []
        viz.broadcast = lambda event_type, payload: events.append((event_type, payload))
        body = json.dumps({"correlationId": "VIZ-404", "externalSender": "Client", "targetActor": "NoSuchActor",
                           "msgType": "SubmitOrder", "payload": {"order_id": "VIZ-404"}}).encode("utf-8")
        try:
            urlopen(Request(f"{viz.base_url}/api/dispatch", data=body, method="POST"), timeout=5)
            assert False, "Expected 404 for an undeclared target"
        except HTTPError as e:
            assert e.code == 404
            refused = json.loads(e.read())
        assert (refused["code"], refused["correlationId"]) == ("target_not_found", "VIZ-404")
        assert "NoSuchActor" in refused["error"]
        completed = [p for t, p in events if t == "run_completed"]
        assert completed and completed[-1]["ok"] is False and completed[-1]["code"] == "target_not_found"
        assert viz.inbox.store.stats(viz.inbox.scope).depth == 0


def test_visualizer_resolves_the_exact_gate_when_parked_gates_share_actor_role_and_hash(tmp_path: Path) -> None:
    from test_persistence_delivery import _approval_bundle, _config

    engine = AutoOrgLangGraphEngine(_approval_bundle(), _config(tmp_path))
    with AutoOrgVisualizerServer(engine, port=0) as viz:
        for key in ("key", "other"):
            viz._handle_result("corr", engine.submit_external(
                "corr", "Client", "OrderActor", "PayOrder", {"order_id": key, "amount_usd": 7}, envelope_id=key))
        by_gate = {r["request_id"]: r["key"] for r in engine.pending_approval_requests("corr")}
        pending = list(viz._pending_approvals.values())
        assert len(pending) == 2 and len({(p["actorName"], p["roleName"], p["boundHash"]) for p in pending}) == 1
        chosen = next(p for p in pending if by_gate[p["gateRequestId"]] == "other")
        body = json.dumps({"approved": True}).encode("utf-8")
        with urlopen(Request(f"{viz.base_url}/api/approvals/{chosen['requestId']}/resolve", data=body, method="POST"), timeout=5) as r:
            assert r.status == 200
        for _ in range(100):
            if engine.actor_store.load_one("OrderActor", "other").state.fields.get("paid"):
                break
            time.sleep(0.05)
        assert engine.actor_store.load_one("OrderActor", "other").state.fields.get("paid")
        assert not engine.actor_store.load_one("OrderActor", "key").state.fields.get("paid")
        assert [r["key"] for r in engine.pending_approval_requests("corr")] == ["key"]
