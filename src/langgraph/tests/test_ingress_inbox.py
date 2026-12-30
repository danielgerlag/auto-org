"""Durable ingress inbox in the LangGraph engine: handoff at the durable receiver point, cluster forwarding semantics,
and the `OrgHttpIngressServer` inbox contract (mirrors .NET `IngressInboxTests`)."""
from copy import deepcopy
import json
import threading
import time
from types import SimpleNamespace
from urllib.error import HTTPError
from urllib.request import Request, urlopen

import pytest

from autoorg import AgentTurnResult, AutoOrgLangGraphEngine
from autoorg_core.actor_store import SqliteActorStateStore
from autoorg_core.inbox_stores import InMemoryInboxStore
from autoorg_core.ingress import OrgHttpIngressServer, SignedRoleTaskVerifier
from autoorg_core.ingress_inbox import IngressSubmission, InboxOutcome, InboxStatus
from autoorg_core.kernel import OrgEnvelope
from model_fakes import activation
from test_actor_persistence import _make_minimal_bundle
from test_persistence_delivery import _agent_bridge_bundle, _approval_bundle, _receiver_bundle, _seal
from autoorg_core.bindings import IngressBindingEntry


def _config(tmp_path, text=""):
    path = tmp_path / "bindings.toml"
    path.write_text(text, encoding="utf-8")
    return path


def _pay(env_id="env-k1", corr="c-1", key="K"):
    return OrgEnvelope(env_id, corr, "Client", "OrderActor", "PayOrder", {"order_id": key, "amount_usd": 3})


def _eventually(condition, what, timeout=10.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if condition():
            return
        time.sleep(0.02)
    assert condition(), f"timed out waiting for {what}"


# ==================== engine handoff ====================

def test_handoff_returns_at_the_receiver_commit_while_the_descendant_is_still_pending(tmp_path):
    calls = []
    with AutoOrgLangGraphEngine(_receiver_bundle(), _config(tmp_path), tools={"PayoutApi": lambda *a: calls.append(a)}) as engine:
        handoff = engine.submit_external_with_handoff(_pay())
        assert handoff.outcome == InboxOutcome.COMMITTED and not handoff.cascade_on_owner
        assert engine.get_actor_state("OrderActor", "K")["paid"] is True
        (pending,) = handoff.pending
        assert pending[:2] == ("OrderActor", "K")
        assert calls == [] and engine.get_actor_state("Receiver", "K") is None

        assert engine.deliver_pending(handoff) == [{"correlation_id": "c-1", "queue": [], "pending_role_tasks": [],
                                                     "receiver_commit_only": False}]
        assert len(calls) == 1 and engine.get_actor_state("Receiver", "K")["paid"] is True
        assert engine.actor_store.load_one("OrderActor", "K").pending_batches == []

        redelivered = engine.submit_external_with_handoff(_pay())
        assert (redelivered.outcome, redelivered.pending) == (InboxOutcome.DUPLICATE_IGNORED, [])
        assert len(calls) == 1


def test_handoff_crash_before_the_cascade_is_recovered_from_the_durable_batch(tmp_path):
    db = tmp_path / "actors.db"
    with AutoOrgLangGraphEngine(_receiver_bundle(), _config(tmp_path), actor_store=SqliteActorStateStore(db),
                                tools={"PayoutApi": lambda *a: None}) as first:
        assert len(first.submit_external_with_handoff(_pay("env-c1", "c-crash")).pending) == 1
    with AutoOrgLangGraphEngine(_receiver_bundle(), _config(tmp_path), actor_store=SqliteActorStateStore(db),
                                tools={"PayoutApi": lambda *a: None}) as second:
        assert second.get_actor_state("Receiver", "K") is None
        assert second.recover_pending_outboxes() > 0
        assert second.get_actor_state("Receiver", "K")["paid"] is True


def test_handoff_for_agents_and_stateless_actors_waits_for_the_local_drain(tmp_path):
    bundle = _receiver_bundle()
    source = bundle["ir"]["actors"][0]
    source.update(isStateless=True, keyBy=None, stateFields=[])
    source["handlers"][0]["body"] = [deepcopy(source["handlers"][0]["body"][-1])]
    source["handlers"][0]["body"][0]["args"][0] = {"$type": "member", "target": {"$type": "ident", "name": "p"}, "member": "order_id"}
    _seal(bundle)
    calls = []
    with AutoOrgLangGraphEngine(bundle, _config(tmp_path), tools={"PayoutApi": lambda *a: calls.append(a)}) as engine:
        handoff = engine.submit_external_with_handoff(_pay("env-s1", "c-s", "S"))
        assert (handoff.outcome, handoff.pending, len(calls)) == (InboxOutcome.STATELESS_COMPLETED, [], 1)
        assert engine.get_actor_state("Receiver", "S")["paid"] is True

    calls.clear()
    with AutoOrgLangGraphEngine(_agent_bridge_bundle(), _config(tmp_path), tools={"PayoutApi": lambda *a: calls.append(a)}) as agents:
        agents.agent_runner = SimpleNamespace(run=lambda activation, **_: AgentTurnResult([{
            "envelope_id": f"agt-{activation.envelope_id}", "sender": activation.agent_name, "target": "Receiver",
            "msg_type": "Paid", "payload": dict(activation.payload)}]))
        env = OrgEnvelope("env-a1", "c-a", "Client", "Worker", "Paid", {"order_id": "A", "amount_usd": 1})
        handoff = agents.submit_external_with_handoff(env)
        assert (handoff.outcome, handoff.pending, len(calls)) == (InboxOutcome.AGENT_COMPLETED, [], 1)


def test_handoff_forwarded_root_answers_at_the_owners_commit_unless_the_cascade_is_awaited(tmp_path):
    with AutoOrgLangGraphEngine(_receiver_bundle(), _config(tmp_path), tools={"PayoutApi": lambda *a: None}) as engine:
        calls = []

        def forward_order(actor, key, env):
            calls.append((actor, env["receiver_commit_only"], env["inbox_root"], env["await_cascade"]))
            if actor == "OrderActor":
                engine.report_forwarded_outcome(env["envelope_id"], InboxOutcome.DUPLICATE_IGNORED, "owner-pod")
                return True
            return False

        engine.cluster_actor_forwarder = forward_order
        at_commit = engine.submit_external_with_handoff(_pay("env-f1", "c-f1"))
        assert (at_commit.cascade_on_owner, at_commit.pending, at_commit.executed_pod) == (True, [], "owner-pod")
        assert at_commit.outcome == InboxOutcome.DUPLICATE_IGNORED
        assert calls == [("OrderActor", True, True, False)]

        calls.clear()
        awaited = engine.submit_external_with_handoff(_pay("env-f2", "c-f2"), await_forwarded_cascade=True)
        assert (awaited.cascade_on_owner, awaited.outcome) == (False, InboxOutcome.DUPLICATE_IGNORED)
        assert calls == [("OrderActor", False, False, True)]

        calls.clear()
        engine.cluster_actor_forwarder = lambda actor, key, env: (
            calls.append((actor, env["receiver_commit_only"], env["inbox_root"], env["await_cascade"])), actor == "Receiver")[1]
        local = engine.submit_external_with_handoff(_pay("env-f3", "c-f3", "L"))
        assert not local.cascade_on_owner and len(local.pending) == 1
        calls.clear()
        engine.deliver_pending(local, await_forwarded_cascade=True)
        assert calls == [("Receiver", False, False, True)]


class SharedMemoryInboxStore(InMemoryInboxStore):
    capabilities = "durable;multi-writer;push-wakeup;fifo:strict"


@pytest.mark.parametrize("lane_release", ["handoff", "completed"])
def test_rendezvous_forwarded_inbox_root_completes_only_after_the_owners_cascade(tmp_path, lane_release):
    release = threading.Event()
    calls = []

    def slow_payout(*args):
        calls.append(args)
        assert release.wait(10)

    store = SharedMemoryInboxStore()
    cfg = _config(tmp_path, f'[ingress]\ninbox = "on"\nlane_release = "{lane_release}"\n')
    with AutoOrgLangGraphEngine(_receiver_bundle(), cfg) as ingress_pod, \
            AutoOrgLangGraphEngine(_receiver_bundle(), cfg, tools={"PayoutApi": slow_payout}) as owner_pod:
        owner_inbox = owner_pod.create_ingress_inbox(store, pod_id="owner-pod")
        inbox = ingress_pod.create_ingress_inbox(store, pod_id="ingress-pod")
        forwarded = []

        def forward(actor, key, env):
            if actor != "OrderActor":
                return False
            forwarded.append(dict(env))
            outcome = owner_pod.deliver_forwarded(env, inbox=owner_inbox)
            ingress_pod.report_forwarded_outcome(env["envelope_id"], outcome, "owner-pod")
            return True

        ingress_pod.cluster_actor_forwarder = forward
        try:
            inbox.start()
            admitted = inbox.admit(IngressSubmission(_pay("env-r1", "c-r1"), "body", "ingress-pod"))
            assert admitted.lane_position == 0
            _eventually(lambda: len(calls) == 1, "the owner's descendant to start")
            time.sleep(0.2)
            assert not InboxStatus.is_terminal(store.get(inbox.scope, "env-r1").status)
            if lane_release == "handoff":
                assert store.get(inbox.scope, "env-r1").status == InboxStatus.HANDED_OFF
            release.set()
            done = inbox.wait_for_terminal("env-r1", 10)
            assert (done.status, done.outputs_complete, done.executed_pod) == (InboxStatus.COMPLETED, True, "owner-pod")
            assert owner_pod.get_actor_state("Receiver", "K")["paid"] is True
            expected = (True, True, False) if lane_release == "handoff" else (False, False, True)
            assert (forwarded[0]["receiver_commit_only"], forwarded[0]["inbox_root"], forwarded[0]["await_cascade"]) == expected
        finally:
            release.set()
            inbox.close()
            owner_inbox.close()


# ==================== HTTP contract ====================

def test_agent_thread_keys_treat_zero_and_false_as_keys_like_the_lane():
    bundle, agent = {"ir": {}}, {"name": "Helper", "threadByField": "t"}
    keys = [activation(bundle, agent, {"t": v}).thread_key for v in (0, False, 0.0, None, "", "  ", "x")]
    assert keys == ["0", "False", "0.0", "corr", "corr", "corr", "x"]
    assert activation(bundle, {"name": "Free"}, {"t": 1}).thread_key is None


def _http(method, url, body=None, headers=None):
    data = json.dumps(body).encode("utf-8") if body is not None else (b"" if method == "POST" else None)
    req = Request(url, data=data, method=method, headers={"Content-Type": "application/json", "X-Sender": "Client", **(headers or {})})
    try:
        with urlopen(req, timeout=15) as resp:
            return resp.status, dict(resp.headers), json.loads(resp.read() or b"{}")
    except HTTPError as exc:
        return exc.code, dict(exc.headers), json.loads(exc.read() or b"{}")


INBOX_ON = '[ingress]\ninbox = "on"\n'


def test_http_sync_response_is_the_terminal_result_plus_receipt_fields_and_inbox_off_is_unchanged(tmp_path):
    with AutoOrgLangGraphEngine(_make_minimal_bundle(), _config(tmp_path, INBOX_ON), tools={"PayoutApi": lambda *a: "ok"}) as engine:
        with OrgHttpIngressServer(engine) as srv:
            status, headers, body = _http("POST", f"{srv.base_url}/ingress/OrderActor/PayOrder", {"order_id": "o1", "amount_usd": 5},
                                          {"X-Idempotency-Key": "idem-1", "X-Correlation-Id": "corr-1", "Prefer": "wait=10"})
            assert status == 200, body
            assert (body["ok"], body["status"], body["outcome"], body["envelopeId"], body["correlationId"]) == \
                (True, "completed", "committed", "idem-1", "corr-1")
            assert body["receiptId"].startswith("rcpt_") and body["ingressPod"] == srv.inbox.pod_id
            assert body["externalOutputs"] == [{"sender": "OrderActor", "msgType": "Paid", "payload": {"order_id": "o1", "amount_usd": 5}}]
            assert (headers["X-AutoOrg-Ingress-Pod"], headers["Preference-Applied"]) == (srv.inbox.pod_id, "wait=10")

            again_status, again_headers, again = _http("POST", f"{srv.base_url}/ingress/OrderActor/PayOrder",
                                                       {"order_id": "o1", "amount_usd": 5}, {"X-Idempotency-Key": "idem-1"})
            assert (again_status, again["receiptId"], again_headers["X-AutoOrg-Idempotent-Replay"]) == (200, body["receiptId"], "true")
            conflict, retry_headers, err = _http("POST", f"{srv.base_url}/ingress/OrderActor/PayOrder",
                                                 {"order_id": "o1", "amount_usd": 6}, {"X-Idempotency-Key": "idem-1"})
            assert (conflict, err["code"]) == (409, "idempotency_conflict") and "Retry-After" not in retry_headers
            denied, _, err = _http("POST", f"{srv.base_url}/ingress/OrderActor/PayOrder", {"order_id": "o2"}, {"X-Sender": "Stranger"})
            assert denied == 422 and "ACL Deny" in err["error"]
            assert _http("POST", f"{srv.base_url}/ingress/Nope/PayOrder", {})[0] == 404
            health = _http("GET", f"{srv.base_url}/health")[2]
            assert health["ingress"]["inbox"]["enabled"] is True

    with AutoOrgLangGraphEngine(_make_minimal_bundle(), _config(tmp_path, '[ingress]\ninbox = "off"\n'), tools={"PayoutApi": lambda *a: "ok"}) as engine:
        with OrgHttpIngressServer(engine) as srv:
            assert srv.inbox is None
            status, _, body = _http("POST", f"{srv.base_url}/ingress/OrderActor/PayOrder", {"order_id": "o1", "amount_usd": 5},
                                    {"X-Correlation-Id": "corr-off"})
            assert (status, body) == (202, {"accepted": True, "correlationId": "corr-off", "actor": "OrderActor", "msgType": "PayOrder"})
            assert "ingress" not in _http("GET", f"{srv.base_url}/health")[2]


def test_http_respond_async_prefer_wait_and_lane_limits(tmp_path):
    release = threading.Event()
    cfg = INBOX_ON + 'max_lane_depth = 2\nlane_release = "completed"\n'
    with AutoOrgLangGraphEngine(_make_minimal_bundle(), _config(tmp_path, cfg), tools={"PayoutApi": lambda *a: release.wait(10)}) as engine:
        with OrgHttpIngressServer(engine) as srv:
            url = f"{srv.base_url}/ingress/OrderActor/PayOrder"
            status, headers, accepted = _http("POST", url, {"order_id": "k", "amount_usd": 1},
                                              {"Prefer": "respond-async", "X-Idempotency-Key": "a1"})
            assert status == 202 and headers["Preference-Applied"] == "respond-async"
            assert headers["Location"] == f"/inbox/{accepted['receiptId']}" and int(headers["Retry-After"]) >= 1
            assert (accepted["accepted"], accepted["envelopeId"]) == (True, "a1")

            status, headers, waited = _http("POST", url, {"order_id": "k", "amount_usd": 2}, {"Prefer": "wait=0.3", "X-Idempotency-Key": "a2"})
            assert (status, headers["Preference-Applied"], waited["status"], waited["lanePosition"]) == (202, "wait=0.3", "queued", 1)
            full, full_headers, err = _http("POST", url, {"order_id": "k", "amount_usd": 3}, {"Prefer": "respond-async"})
            assert (full, err["code"]) == (429, "lane_full") and int(full_headers["Retry-After"]) >= 1

            receipt_status, receipt_headers, receipt = _http("GET", f"{srv.base_url}{headers['Location']}")
            assert (receipt_status, receipt["status"], receipt["lanePosition"]) == (200, "queued", 1) and "Retry-After" in receipt_headers
            release.set()
            _, _, done = _http("GET", f"{srv.base_url}/inbox/{accepted['receiptId']}", headers={"Prefer": "wait=10"})
            assert (done["status"], done["outcome"], done["outputsComplete"]) == ("completed", "committed", True)
            assert done["externalOutputs"][0]["msgType"] == "Paid"
            assert _http("GET", f"{srv.base_url}/inbox/rcpt_unknown")[0] == 404


def test_http_receipt_authorization_and_admin_endpoints(tmp_path):
    secret = "ingress-secret"
    with AutoOrgLangGraphEngine(_make_minimal_bundle(), _config(tmp_path, INBOX_ON + 'on_poison = "block_lane"\n'),
                                tools={"PayoutApi": lambda *a: "ok"}) as engine:
        with OrgHttpIngressServer(engine, ingress_hmac_secret=secret, admin_token="admin-t") as srv:
            raw = json.dumps({"order_id": "z", "amount_usd": 1}).encode("utf-8")
            ts = str(int(time.time()))
            sig = SignedRoleTaskVerifier.compute_ingress_signature(secret, "POST", "/ingress/OrderActor/PayOrder", "Client", None, "h1", ts, raw)
            req = Request(f"{srv.base_url}/ingress/OrderActor/PayOrder", data=raw, method="POST", headers={
                "X-Sender": "Client", "X-Idempotency-Key": "h1", "X-AutoOrg-Timestamp": ts, "X-AutoOrg-Signature": sig,
                "Prefer": "wait=10"})
            with urlopen(req, timeout=15) as resp:
                receipt_id = json.loads(resp.read())["receiptId"]
            path = f"/inbox/{receipt_id}"
            assert _http("GET", srv.base_url + path)[0] == 401
            get_sig = SignedRoleTaskVerifier.compute_ingress_signature(secret, "GET", path, "Client", None, None, ts, b"")
            signed = _http("GET", srv.base_url + path, headers={"X-AutoOrg-Timestamp": ts, "X-AutoOrg-Signature": get_sig})
            assert signed[0] == 200 and signed[2]["status"] == "completed"
            admin = {"Authorization": "Bearer admin-t"}
            assert _http("GET", srv.base_url + path, headers=admin)[0] == 200

            for method, admin_path in (("GET", "/inbox"), ("GET", "/inbox/stats"), ("POST", "/inbox/h1/requeue"),
                                       ("POST", "/inbox/h1/cancel"), ("DELETE", "/inbox/h1")):
                assert _http(method, srv.base_url + admin_path)[0] == 401
                assert _http(method, srv.base_url + admin_path, headers={"Authorization": "Bearer wrong"})[0] == 401
            listed = _http("GET", f"{srv.base_url}/inbox?status=completed&limit=5", headers=admin)[2]
            assert [e["envelopeId"] for e in listed["entries"]] == ["h1"] and listed["nextCursor"] is None
            assert _http("GET", f"{srv.base_url}/inbox?status=bogus", headers=admin)[0] == 400
            stats = _http("GET", f"{srv.base_url}/inbox/stats", headers=admin)[2]
            assert (stats["depth"], stats["dispatcherRunning"], stats["capabilities"]) == (0, True, "single-process;push-wakeup;fifo:strict")
            assert _http("POST", f"{srv.base_url}/inbox/h1/requeue", headers=admin)[:1] == (409,)
            assert _http("POST", f"{srv.base_url}/inbox/nope/cancel", headers=admin)[0] == 404
            assert _http("DELETE", f"{srv.base_url}/inbox/h1", headers=admin)[2] == {"ok": True, "envelopeId": "h1", "deleted": True}
            assert _http("GET", srv.base_url + path, headers=admin)[0] == 404


def test_an_http_inbox_binding_keeps_the_store_that_follows_actors(tmp_path):
    from autoorg_core.inbox_stores import JsonDirInboxStore
    actors = '[actors]\nbackend = "json_dir"\npath = "data/actors"\n'
    with AutoOrgLangGraphEngine(_make_minimal_bundle(), _config(tmp_path, actors), tools={"PayoutApi": lambda *a: "ok"}) as engine:
        with OrgHttpIngressServer(engine, inbox_binding=IngressBindingEntry(inbox="on", max_lane_depth=7)) as srv:
            assert isinstance(srv.inbox.store, JsonDirInboxStore)
            assert srv.inbox.options.max_lane_depth == 7


def test_http_server_and_visualizer_share_one_inbox_and_both_see_parked_gates(tmp_path):
    from autoorg_core.visualizer import AutoOrgVisualizerServer
    actors = '[actors]\nbackend = "sqlite"\npath = "data/actors.db"\n'
    with AutoOrgLangGraphEngine(_approval_bundle(), _config(tmp_path, actors + INBOX_ON)) as engine:
        with OrgHttpIngressServer(engine) as srv, AutoOrgVisualizerServer(engine, port=0, allow_anonymous_loopback=True) as viz:
            assert viz.inbox is srv.inbox
            events = []
            viz.broadcast = lambda event_type, payload: events.append(event_type)
            status, _, body = _http("POST", f"{srv.base_url}/ingress/OrderActor/PayOrder", {"order_id": "g", "amount_usd": 1},
                                    {"X-Correlation-Id": "corr-gate", "Prefer": "wait=10"})
            assert status == 200 and body["status"] == "completed", body
            pending = _http("GET", f"{srv.base_url}/role-tasks/pending")[2]["pending"]
            assert [(p["correlation_id"], p["role"]) for p in pending] == [("corr-gate", "Reviewer")]
            assert "role_task_pending" in events
            shared = srv.inbox
        assert shared._closed


def test_handoff_reports_skipped_batches_and_duplicate_replays_whose_first_delivery_is_pending(tmp_path):
    with AutoOrgLangGraphEngine(_receiver_bundle(), _config(tmp_path), tools={"PayoutApi": lambda *a: None}) as engine:
        handoff = engine.submit_external_with_handoff(_pay("env-skip", "c-skip"))
        assert (handoff.root_envelope_id, handoff.incomplete) == ("env-skip", False)
        ((_, _, batch),) = handoff.pending
        assert engine.actor_store.try_claim_batch("OrderActor", "K", batch["batch_id"], "other-deliverer", 60)
        engine.deliver_pending(handoff)
        assert handoff.incomplete

        replay = engine.submit_external_with_handoff(_pay("env-skip", "c-skip"))
        assert (replay.outcome, replay.incomplete) == (InboxOutcome.DUPLICATE_IGNORED, True)

        engine.actor_store.release_batch_claim("OrderActor", "K", batch["batch_id"], "other-deliverer")
        retry = engine.submit_external_with_handoff(_pay("env-skip", "c-skip"))
        engine.deliver_pending(handoff)
        assert engine.get_actor_state("Receiver", "K")["paid"] is True
        assert not engine.submit_external_with_handoff(_pay("env-skip", "c-skip")).incomplete
        assert retry.outcome == InboxOutcome.DUPLICATE_IGNORED


def test_http_receipts_return_only_the_entrys_own_outputs_when_another_client_reuses_its_correlation_id(tmp_path):
    with AutoOrgLangGraphEngine(_make_minimal_bundle(), _config(tmp_path, INBOX_ON), tools={"PayoutApi": lambda *a: "ok"}) as engine:
        with OrgHttpIngressServer(engine) as srv:
            url = f"{srv.base_url}/ingress/OrderActor/PayOrder"
            bodies = []
            for order in ("mine", "theirs"):
                status, _, body = _http("POST", url, {"order_id": order, "amount_usd": 5},
                                        {"X-Idempotency-Key": f"k-{order}", "X-Correlation-Id": "shared", "Prefer": "wait=10"})
                assert status == 200, body
                assert [o["payload"]["order_id"] for o in body["externalOutputs"]] == [order]
                bodies.append(body)
            for order, body in zip(("mine", "theirs"), bodies):
                receipt = _http("GET", f"{srv.base_url}/inbox/{body['receiptId']}")[2]
                assert [o["payload"]["order_id"] for o in receipt["externalOutputs"]] == [order]
                assert receipt["outputsComplete"] is True

            # An output delivered without an inbox root (the reaper) belongs to no receipt, and none can claim them all.
            from autoorg_core.ingress_inbox import InboxOutput
            srv.inbox.store.append_output(srv.inbox.scope, InboxOutput("reaped", "shared", "OrderActor", "Paid", {"order_id": "mine"},
                                                                       srv.inbox.clock() * 1000 // 1))
            receipt = _http("GET", f"{srv.base_url}/inbox/{bodies[0]['receiptId']}")[2]
            assert [o["payload"]["order_id"] for o in receipt["externalOutputs"]] == ["mine"]
            assert receipt["outputsComplete"] is False


def test_http_inbox_recovers_a_cascade_whose_delivery_failed_after_the_handoff(tmp_path):
    calls = []

    def payout(*args):
        calls.append(args)
        if len(calls) == 1:
            raise RuntimeError("transient payout outage")
        return "ok"

    with AutoOrgLangGraphEngine(_receiver_bundle(), _config(tmp_path, INBOX_ON), tools={"PayoutApi": payout}) as engine:
        with OrgHttpIngressServer(engine) as srv:
            status, _, body = _http("POST", f"{srv.base_url}/ingress/OrderActor/PayOrder", {"order_id": "K", "amount_usd": 3},
                                    {"X-Idempotency-Key": "rec-1", "Prefer": "respond-async"})
            assert status == 202, body
            # The receiver committed before its payout failed; the payout stays pending until the reaper retries it.
            _eventually(lambda: len(calls) == 2, "the inbox's reaper to redeliver the failed payout", timeout=20)
            _eventually(lambda: engine.actor_store.load_one("Receiver", "K").pending_batches == [], "the batch acknowledgement")


def test_http_inbox_registers_parked_approval_gates_from_the_dispatcher(tmp_path):
    with AutoOrgLangGraphEngine(_approval_bundle(), _config(tmp_path, INBOX_ON)) as engine:
        with OrgHttpIngressServer(engine) as srv:
            status, _, body = _http("POST", f"{srv.base_url}/ingress/OrderActor/PayOrder", {"order_id": "g", "amount_usd": 1},
                                    {"X-Correlation-Id": "corr-gate", "Prefer": "wait=10"})
            assert status == 200 and body["status"] == "completed"
            pending = _http("GET", f"{srv.base_url}/role-tasks/pending")[2]["pending"]
            assert [(p["correlation_id"], p["role"]) for p in pending] == [("corr-gate", "Reviewer")]


def test_http_standalone_answers_202_with_a_receipt_unless_the_client_asks_to_wait_like_dotnet(tmp_path):
    """.NET `StandaloneHost_InboxMode_Answers202WithAReceipt_AndHonorsPreferWait`: `mode`/`sync_wait_sec` belong to
    `aorg-server`; a standalone host answers `202` at once and waits only on `Prefer: wait=N`."""
    with AutoOrgLangGraphEngine(_make_minimal_bundle(), _config(tmp_path), tools={"PayoutApi": lambda *a: "ok"}) as engine:
        with OrgHttpIngressServer(engine) as srv:
            url = f"{srv.base_url}/ingress/OrderActor/PayOrder"
            status, headers, body = _http("POST", url, {"order_id": "d1", "amount_usd": 1}, {"X-Idempotency-Key": "d1"})
            assert status == 202, body
            assert (body["accepted"], body["envelopeId"], headers["Location"]) == (True, "d1", f"/inbox/{body['receiptId']}")
            assert "Preference-Applied" not in headers and int(headers["Retry-After"]) >= 1
            receipt = body["receiptId"]
            status, headers, _ = _http("POST", url, {"order_id": "d2", "amount_usd": 1}, {"Prefer": "respond-async"})
            assert (status, headers["Preference-Applied"]) == (202, "respond-async")
            status, headers, body = _http("POST", url, {"order_id": "d3", "amount_usd": 1}, {"Prefer": "wait=10"})
            assert (status, headers["Preference-Applied"], body["status"]) == (200, "wait=10", "completed")
            assert _http("GET", f"{srv.base_url}/inbox/{receipt}", headers={"Prefer": "wait=10"})[2]["status"] == "completed"


def test_http_store_failure_answers_a_fixed_message_without_the_exception_text(tmp_path):
    from autoorg_core.inbox_documents import DocumentInboxStore, InMemoryInboxDocumentStore

    class FailingDocs(InMemoryInboxDocumentStore):
        def read(self, pk, doc_id):
            if doc_id == "env":
                raise RuntimeError("connect failed: AccountKey=hunter2")
            return super().read(pk, doc_id)

    with AutoOrgLangGraphEngine(_make_minimal_bundle(), _config(tmp_path), tools={"PayoutApi": lambda *a: "ok"}) as engine:
        with OrgHttpIngressServer(engine, inbox_store=DocumentInboxStore(FailingDocs()), inbox_binding=IngressBindingEntry(inbox="on")) as srv:
            status, headers, body = _http("POST", f"{srv.base_url}/ingress/OrderActor/PayOrder", {"order_id": "f", "amount_usd": 1})
            assert (status, body["code"], body["error"]) == (503, "inbox_unavailable", "The inbox store is unavailable.")
            assert "hunter2" not in json.dumps(body)
