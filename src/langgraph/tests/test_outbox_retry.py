"""How long a failed outbox delivery is repeated, and what an operator can do meanwhile. `[delivery] failure_*`."""
from copy import deepcopy
from datetime import datetime, timedelta, timezone
import http.client
from http import HTTPStatus
import json
import logging
import threading
import urllib.error
import urllib.request

import pytest

from autoorg import AutoOrgLangGraphEngine, compute_contract_sha256
from autoorg.delivery.context import Cascade, CommittedBatch, ContinueBatch, DeliveryContext
from autoorg_core.actor_store import InMemoryActorStateStore
from autoorg_core.bindings import IngressBindingEntry, load_bindings
from autoorg_core.cluster import ClusterPeer, OrgClusterRouter
from autoorg_core.ingress import OrgHttpIngressServer
from autoorg_core.outbox_retry import (
    FAILURE_FIELDS, BatchChange, FailureKind, OutboxRetryPolicy, OutboxRetryWindowError, PeerRejectedError, TemporaryFailure, kind_of,
    mark_agent_turn, parse_utc,
)
from test_actor_persistence import _make_minimal_bundle

HOUR = 3600.0
DAY = 24 * HOUR


class HttpError(Exception):
    def __init__(self, status):
        super().__init__(f"returned {status}")
        self.status_code = status


class Store(InMemoryActorStateStore):
    before_operator_claim = None
    loses_checkpoints = False

    def try_claim_batch(self, actor_name, key, batch_id, owner, lease_sec):
        if owner.startswith("operator:") and self.before_operator_claim is not None:
            self.before_operator_claim()
        return super().try_claim_batch(actor_name, key, batch_id, owner, lease_sec)

    def try_checkpoint_batch(self, *args):
        if self.loses_checkpoints:
            raise OSError("store down")
        return super().try_checkpoint_batch(*args)


class Desk:
    """An actor that pays through `PayoutApi`. `answer` decides each call: raise, or return the tool's result."""

    def __init__(self, tmp_path):
        self.bundle = _make_minimal_bundle()
        body = self.bundle["ir"]["actors"][0]["handlers"][0]["body"]
        # Paid state, the call, and an External emit after it.
        body[:] = [body[2], body[3], body[-1]]
        self.bundle["contractSha256"] = compute_contract_sha256(self.bundle["ir"])
        self.bindings = tmp_path / "bindings.toml"
        self.bindings.write_text("")
        self.start = datetime.now(timezone.utc).timestamp()
        self.elapsed = 0.0
        self.store = Store()
        self.calls = []
        self.answer = lambda: "ok"
        self.current = threading.local()
        """`key` is the idempotency key of the call that runs `answer` on this thread."""
        self._open()

    def _open(self):
        self.engine = AutoOrgLangGraphEngine(
            self.bundle, self.bindings, actor_store=self.store, tools={"PayoutApi": self._pay},
            clock=lambda: self.start + self.elapsed)

    def _pay(self, op, ctx, args):
        self.calls.append((self.elapsed, ctx["idempotency_key"]))
        self.current.key = ctx["idempotency_key"]
        return self.answer()

    def restart(self):
        self.engine.close()
        self._open()

    def pay(self, envelope_id="e1"):
        try:
            self.engine.submit_external("c1", "Client", "OrderActor", "PayOrder", {"order_id": "A", "amount_usd": 3}, envelope_id)
        except Exception:
            pass

    def recover(self):
        try:
            self.engine.recover_pending_outboxes()
        except Exception:
            pass

    def run_until(self, until, step=1.0):
        """Recovers regularly, as a server does."""
        while self.elapsed < until:
            self.elapsed += step
            self.recover()

    @property
    def batch(self):
        return self.store.load_one("OrderActor", "A").pending_batches[0]


@pytest.fixture
def desk(tmp_path):
    desk = Desk(tmp_path)
    yield desk
    desk.engine.close()


def _raise(error):
    raise error


def test_a_call_survives_a_long_outage_and_a_restart(desk):
    desk.answer = lambda: _raise(HttpError(503)) if desk.elapsed < 3 * HOUR else "ok"
    desk.pay()
    desk.run_until(HOUR)

    times = [at for at, _ in desk.calls]
    waits = [b - a for a, b in zip(times, times[1:])]
    assert 0.8 <= waits[0] <= 2
    assert all(b > a for a, b in list(zip(waits, waits[1:]))[:8]), waits
    assert all(4 * 60 <= wait <= 5.1 * 60 for wait in waits[9:])
    retrying, = desk.engine.list_retrying_outbox_batches()
    assert retrying["effect"].startswith("PayoutApi.")
    assert parse_utc(retrying["givesUpAtUtc"]) - parse_utc(retrying["firstFailedAtUtc"]) == timedelta(hours=23)

    # A restart recovers everything at once, except what waits for its next attempt.
    desk.restart()
    desk.recover()
    assert len(desk.calls) == len(times)

    desk.run_until(3 * HOUR + 360)
    assert len({key for _, key in desk.calls}) == 1
    assert sum(at >= 3 * HOUR for at, _ in desk.calls) == 1
    assert desk.store.load_one("OrderActor", "A").pending_batches == []


def test_a_warning_comes_early_and_then_about_every_hour(desk, caplog):
    desk.answer = lambda: _raise(ConnectionRefusedError("bank is down"))
    desk.pay()

    def warnings():
        return [r for r in caplog.records if r.levelno == logging.WARNING and "is not delivered yet" in r.getMessage()]

    desk.run_until(10)
    assert not warnings()
    desk.run_until(20)
    assert "failing since" in warnings()[0].getMessage()
    desk.run_until(3 * HOUR, step=30)
    assert 3 <= len(warnings()) <= 5
    assert len(warnings()) == sum(e["eventKind"] == "OUTBOX_BATCH_RETRYING" for e in desk.engine.flight_log)


@pytest.mark.parametrize("status,attempts", [(400, 1), (404, 8)])
def test_a_refused_call_stops_early(desk, status, attempts):
    desk.answer = lambda: _raise(HttpError(status))
    desk.pay()
    desk.run_until(300)
    assert len(desk.calls) == attempts
    assert desk.engine.list_dead_outbox_batches()[0]["attempts"] == attempts


def test_temporary_failures_do_not_use_up_the_limit(desk):
    desk.answer = lambda: _raise(HttpError(502 if len(desk.calls) < 20 else 404)) if len(desk.calls) < 23 else "ok"
    desk.pay()
    desk.run_until(3 * HOUR, step=30)
    assert len(desk.calls) == 23
    assert desk.engine.list_dead_outbox_batches() == []


@pytest.mark.parametrize("host_was_down", [False, True])
def test_after_the_window_only_a_person_can_send_the_call_again(desk, host_was_down):
    desk.answer = lambda: _raise(TimeoutError("no answer"))
    desk.pay()
    if host_was_down:
        desk.restart()
        desk.elapsed = 3 * DAY
        desk.recover()
        assert len(desk.calls) == 1
    else:
        desk.run_until(DAY, step=60)
        assert 230 <= len(desk.calls) <= 360

    dead, = desk.engine.list_dead_outbox_batches()
    assert dead["needsConfirmation"]
    if host_was_down:
        assert "may have forgotten its idempotency key" in dead["lastError"]

    desk.answer = lambda: "ok"
    calls = len(desk.calls)
    assert desk.engine.requeue_dead_outbox_batch(dead["batchId"]).change is BatchChange.NEEDS_CONFIRMATION
    desk.recover()
    assert len(desk.calls) == calls
    assert desk.engine.requeue_dead_outbox_batch(dead["batchId"], confirmed=True).change is BatchChange.DONE
    desk.recover()
    assert len(desk.calls) == calls + 1
    assert desk.engine.list_dead_outbox_batches() == []


def test_a_requeue_keeps_the_age_of_the_call(desk):
    desk.answer = lambda: _raise(HttpError(400))
    desk.pay()
    desk.elapsed = 20 * HOUR
    desk.answer = lambda: _raise(HttpError(503))
    batch_id = desk.engine.list_dead_outbox_batches()[0]["batchId"]
    assert desk.engine.requeue_dead_outbox_batch(batch_id).change is BatchChange.DONE
    desk.run_until(22 * HOUR, step=60)
    assert len(desk.engine.list_retrying_outbox_batches()) == 1
    desk.run_until(23 * HOUR, step=60)
    assert desk.engine.list_dead_outbox_batches()[0]["needsConfirmation"]


@pytest.fixture
def announcing_desk(desk):
    """Emits before it pays."""
    body = desk.bundle["ir"]["actors"][0]["handlers"][0]["body"]
    body[1], body[2] = body[2], body[1]
    desk.bundle["contractSha256"] = compute_contract_sha256(desk.bundle["ir"])
    desk.restart()
    return desk


def test_progress_stored_late_does_not_restart_the_window_of_the_call_that_failed(announcing_desk):
    """Otherwise the tool could have forgotten the call's key by the end of the new window."""
    desk = announcing_desk
    desk.store.loses_checkpoints = True
    desk.answer = lambda: _raise(TimeoutError("no answer"))
    desk.pay()
    desk.run_until(20 * HOUR, step=HOUR)
    assert desk.engine.list_retrying_outbox_batches()[0]["effect"] == "PayoutApi.pay"
    desk.store.loses_checkpoints = False
    desk.run_until(22 * HOUR, step=HOUR)
    assert desk.batch["delivered_through"] == 1 and not desk.batch.get("dead")
    desk.run_until(24 * HOUR, step=HOUR)
    assert desk.engine.list_dead_outbox_batches()[0]["needsConfirmation"]


def test_a_lost_checkpoint_does_not_hide_a_call_that_may_have_happened(announcing_desk):
    desk = announcing_desk
    desk.store.loses_checkpoints = True
    desk.answer = lambda: _raise(TimeoutError("no answer"))
    desk.pay()
    assert desk.batch.get("delivered_through", 0) == 0
    desk.elapsed = 3 * DAY
    desk.recover()
    assert len(desk.calls) == 1
    assert desk.engine.list_dead_outbox_batches()[0]["needsConfirmation"]


def test_the_window_can_end_while_earlier_effects_are_repeated(desk):
    body = desk.bundle["ir"]["actors"][0]["handlers"][0]["body"]
    body[2] = body[1]  # Two calls.
    desk.bundle["contractSha256"] = compute_contract_sha256(desk.bundle["ir"])
    desk.restart()
    desk.store.loses_checkpoints = True
    desk.answer = lambda: "ok" if len(desk.calls) == 1 else _raise(TimeoutError("no answer"))
    desk.pay()
    assert len(desk.calls) == 2

    def slow():
        desk.elapsed += 2 * HOUR
        return "ok"

    desk.answer, desk.elapsed = slow, 22 * HOUR
    desk.recover()
    assert len(desk.calls) == 3 and desk.calls[2][1] == desk.calls[0][1]
    assert desk.engine.list_dead_outbox_batches()[0]["needsConfirmation"]


@pytest.mark.parametrize("confirmed", [False, True])
def test_a_parked_delivery_that_resumes_uses_the_failures_stored_meanwhile(desk, confirmed):
    """Its own copy of the batch is as old as the approval that it waited for."""
    desk.answer = lambda: _raise(TimeoutError("no answer"))
    desk.pay()
    failed = deepcopy(desk.batch)
    unfailed = {name: value for name, value in failed.items() if name not in FAILURE_FIELDS}
    desk.elapsed = 30 * HOUR
    if confirmed:
        desk.recover()
        assert desk.engine.requeue_dead_outbox_batch(failed["batch_id"], confirmed=True).change is BatchChange.DONE
    parked = ContinueBatch(CommittedBatch("OrderActor", "A", failed if confirmed else unfailed), DeliveryContext(), 0, True)
    desk.answer = lambda: "ok"
    if confirmed:
        assert desk.engine._batches.resume(parked, Cascade("thread"))
    else:
        with pytest.raises(OutboxRetryWindowError):
            desk.engine._batches.resume(parked, Cascade("thread"))
    assert len(desk.calls) == (2 if confirmed else 1)


def test_the_window_can_end_while_a_message_waits_for_its_receiver(desk):
    """A stateless receiver keeps nothing that shows whether it already paid."""
    actor = desk.bundle["ir"]["actors"][0]
    body = actor["handlers"][0]["body"]
    call = body.pop(1)
    call["args"] = [{"$type": "lit", "value": value} for value in ("A", 3)]  # The receiver has no fields.
    body[1]["targets"] = ["Payer"]
    desk.bundle["ir"]["actors"].append({
        "name": "Payer", "isStateless": True, "stateFields": [], "memoryGroups": [],
        "handlers": [{"paramName": "p", "msgType": "Paid", "allowedSources": [actor["name"]], "body": [call]}]})
    desk.bundle["contractSha256"] = compute_contract_sha256(desk.bundle["ir"])
    desk.restart()
    desk.answer = lambda: _raise(TimeoutError("no answer"))
    desk.pay()
    assert len(desk.calls) == 1

    def wait(corr, actor, key, msg, outcome):
        desk.elapsed = 30 * HOUR

    desk.elapsed, desk.engine.on_actor_turn_executed = 22 * HOUR, wait
    desk.recover()
    assert len(desk.calls) == 1
    assert desk.engine.list_dead_outbox_batches()[0]["needsConfirmation"]


def test_an_operator_can_retry_now_or_stop(desk):
    desk.answer = lambda: _raise(HttpError(503))
    desk.pay()
    desk.run_until(1800, step=30)
    batch_id = desk.batch["batch_id"]
    calls = len(desk.calls)
    assert desk.engine.retry_outbox_batch_now(batch_id).change is BatchChange.DONE
    desk.recover()
    assert len(desk.calls) == calls + 1

    assert desk.engine.stop_retrying_outbox_batch(batch_id).change is BatchChange.DONE
    assert desk.engine.list_dead_outbox_batches()[0]["lastError"].startswith("Stopped by an operator. Last error: returned 503")
    assert desk.engine.stop_retrying_outbox_batch(batch_id).change is BatchChange.WRONG_STATUS
    assert desk.engine.discard_dead_outbox_batch(batch_id).change is BatchChange.DONE
    assert desk.engine.retry_outbox_batch_now(batch_id).change is BatchChange.NOT_FOUND


def test_a_request_applies_only_to_the_failure_that_was_seen(desk):
    desk.answer = lambda: _raise(HttpError(503))
    desk.pay()
    batch_id = desk.batch["batch_id"]
    seen = desk.engine.list_retrying_outbox_batches()[0]["version"]
    desk.run_until(4)
    assert desk.engine.list_retrying_outbox_batches()[0]["version"] == seen, "another attempt isn't news"

    assert desk.engine.stop_retrying_outbox_batch(batch_id, version=seen).change is BatchChange.DONE
    dead = desk.engine.list_dead_outbox_batches()[0]["version"]
    assert desk.engine.requeue_dead_outbox_batch(batch_id, version=seen).change is BatchChange.CHANGED
    assert desk.engine.requeue_dead_outbox_batch(batch_id, version=dead).change is BatchChange.DONE
    desk.answer = lambda: _raise(HttpError(422))
    desk.recover()
    assert desk.engine.requeue_dead_outbox_batch(batch_id, version=dead).change is BatchChange.CHANGED

    server = OrgHttpIngressServer(desk.engine, port=0, admin_token="secret", inbox_binding=IngressBindingEntry(inbox="off"))
    server.start()
    try:
        request = urllib.request.Request(f"{server.base_url}/outbox/dead/{batch_id}/requeue?version={dead}", method="POST",
                                         headers={"Authorization": "Bearer secret"})
        with pytest.raises(urllib.error.HTTPError) as refused:
            urllib.request.urlopen(request)
        assert (refused.value.code, json.load(refused.value)["code"]) == (409, "changed")
    finally:
        server.stop()


@pytest.mark.parametrize("operation", ["stop_retrying_outbox_batch", "retry_outbox_batch_now"])
def test_a_running_attempt_is_left_alone(desk, operation):
    desk.answer = lambda: _raise(HttpError(503))
    desk.pay()
    batch_id, seen = desk.batch["batch_id"], []

    def answer():
        seen.append(getattr(desk.engine, operation)(batch_id).change)
        return "ok"

    desk.answer = answer
    desk.run_until(2)
    assert seen == [BatchChange.DELIVERING]
    assert desk.store.load_one("OrderActor", "A").pending_batches == []


@pytest.mark.parametrize("operation", ["stop_retrying_outbox_batch", "retry_outbox_batch_now"])
def test_a_batch_delivered_meanwhile_is_not_reported_as_changed(desk, operation):
    desk.answer = lambda: _raise(HttpError(503))
    desk.pay()
    batch_id = desk.batch["batch_id"]
    desk.store.before_operator_claim = lambda: desk.store.acknowledge("OrderActor", "A", batch_id)
    assert getattr(desk.engine, operation)(batch_id).change is BatchChange.NOT_FOUND


def test_recovery_does_not_let_one_slow_call_hold_up_the_others(desk):
    """Two actors' calls wait for each other, so they finish only when recovery makes them at the same time."""
    desk.answer = lambda: _raise(HttpError(503))
    for key in ("A", "B"):
        with pytest.raises(HttpError):
            desk.engine.submit_external("c", "Client", "OrderActor", "PayOrder", {"order_id": key, "amount_usd": 3}, f"e-{key}")
    for retrying in desk.engine.list_retrying_outbox_batches():
        assert desk.engine.retry_outbox_batch_now(retrying["batchId"]).change is BatchChange.DONE
    both, daemons = threading.Barrier(2, timeout=10), []

    def answer():
        daemons.append(threading.current_thread().daemon)
        both.wait()
        return "ok"

    desk.answer = answer
    assert desk.engine.recover_stale_distributed_outboxes(0) > 0
    assert daemons == [True, True], "a call that hangs must not keep the process from exiting"
    assert desk.engine.list_retrying_outbox_batches() == []


def test_a_call_that_hangs_does_not_stop_the_retries_of_other_actors(desk):
    desk.engine._recovery_wait_seconds = 0.5
    desk.answer = lambda: _raise(HttpError(503))
    for key in ("A", "B"):
        with pytest.raises(HttpError):
            desk.engine.submit_external("c", "Client", "OrderActor", "PayOrder", {"order_id": key, "amount_usd": 3}, f"e-{key}")
    released = threading.Event()

    def answer():
        if ":A:" in desk.current.key:
            released.wait(30)
            return "ok"
        raise HttpError(503)

    def retry(key):
        batch, = desk.store.load_one("OrderActor", key).pending_batches
        assert desk.engine.retry_outbox_batch_now(batch["batch_id"]).change is BatchChange.DONE

    desk.answer = answer
    retry("A")
    desk.engine.recover_stale_distributed_outboxes(0)
    try:
        for _ in range(2):
            calls = len(desk.calls)
            retry("B")
            desk.engine.recover_stale_distributed_outboxes(0)
            assert len(desk.calls) == calls + 1
    finally:
        released.set()


def test_a_host_recovers_other_actors_at_startup_while_one_call_hangs(desk):
    desk.answer = lambda: _raise(HttpError(503))
    for key in ("A", "B"):
        with pytest.raises(HttpError):
            desk.engine.submit_external("c", "Client", "OrderActor", "PayOrder", {"order_id": key, "amount_usd": 3}, f"e-{key}")
    released, delivered = threading.Event(), threading.Event()

    def answer():
        if ":A:" in desk.current.key:
            released.wait(30)
        else:
            delivered.set()
        return "ok"

    desk.answer, desk.elapsed = answer, 60
    desk.restart()
    server = OrgHttpIngressServer(desk.engine, port=0)
    server.start()
    try:
        assert delivered.wait(10)
    finally:
        released.set()
        server.stop()


class StorageError(Exception):
    __module__ = "azure.core.exceptions"
    __qualname__ = "AzureError"

    def __init__(self, status):
        self.status_code = status


def _caused_by(error, cause):
    error.__cause__ = cause
    return error


@pytest.mark.parametrize("error,kind", [
    (urllib.error.URLError(OSError("unreachable")), FailureKind.TEMPORARY),
    (urllib.error.HTTPError("u", 503, "down", {}, None), FailureKind.TEMPORARY),
    (_caused_by(RuntimeError("wrapped"), ConnectionResetError()), FailureKind.TEMPORARY),
    (TimeoutError(), FailureKind.TEMPORARY),
    (http.client.IncompleteRead(b""), FailureKind.TEMPORARY),
    (TemporaryFailure("busy"), FailureKind.TEMPORARY),
    (HttpError(429), FailureKind.TEMPORARY),
    # A repeated call can meet its own first attempt.
    (HttpError(409), FailureKind.LIMITED),
    (urllib.error.HTTPError("u", 307, "moved", {}, None), FailureKind.LIMITED),
    (HttpError(422), FailureKind.PERMANENT),
    (HttpError(412), FailureKind.PERMANENT),
    (urllib.error.HTTPError("u", HTTPStatus.BAD_REQUEST, "no", {}, None), FailureKind.PERMANENT),
    (HttpError(501), FailureKind.PERMANENT),
    (StorageError(449), FailureKind.TEMPORARY),
    (StorageError(412), FailureKind.LIMITED),
    (FileNotFoundError(), FailureKind.LIMITED),
    (_caused_by(PeerRejectedError("peer"), urllib.error.HTTPError("u", 422, "no", {}, None)), FailureKind.LIMITED),
    (ValueError("bug"), FailureKind.LIMITED),
])
def test_failures_are_sorted_by_whether_they_can_pass(error, kind):
    assert kind_of(error) is kind


def test_an_agent_turn_is_limited_whatever_failed():
    error = ConnectionResetError()
    mark_agent_turn(error)
    assert kind_of(_caused_by(RuntimeError(), error)) is FailureKind.LIMITED


@pytest.mark.parametrize("error,status,kind", [
    (HttpError(502), 503, FailureKind.TEMPORARY), (KeyError("bug"), 500, FailureKind.LIMITED)])
def test_a_forwarded_delivery_keeps_what_the_peer_knows(desk, monkeypatch, error, status, kind):
    monkeypatch.setattr(desk.engine, "deliver_forwarded", lambda *_, **__: _raise(error))
    server = OrgHttpIngressServer(desk.engine, port=0, cluster_secret="secret", inbox_binding=IngressBindingEntry(inbox="off"))
    server.start()
    try:
        url = f"http://127.0.0.1:{server.port}"
        router = OrgClusterRouter("self", "http://127.0.0.1:1", static_peers=[ClusterPeer("peer", url)], cluster_secret="secret")
        monkeypatch.setattr(router, "resolve_owner", lambda *_, **__: (ClusterPeer("peer", url), False, []))
        with pytest.raises(RuntimeError, match=str(status)) as failure:
            router.route_or_forward("OrderActor", "A", {
                "envelope_id": "e", "correlation_id": "c", "sender": "Client", "target": "OrderActor", "msg_type": "PayOrder",
                "payload": {}}, "self")
        assert kind_of(failure.value) is kind
    finally:
        server.stop()


def test_admin_endpoints_list_retry_stop_and_confirm(desk):
    desk.answer = lambda: _raise(HttpError(503))
    desk.pay()
    batch_id = desk.batch["batch_id"]
    server = OrgHttpIngressServer(desk.engine, port=0, admin_token="secret", inbox_binding=IngressBindingEntry(inbox="off"))
    server.start()

    def call(method, path, token="secret"):
        request = urllib.request.Request(f"http://127.0.0.1:{server.port}/outbox/{path}", method=method,
                                         data=b"{}" if method == "POST" else None, headers={"Authorization": f"Bearer {token}"})
        try:
            with urllib.request.urlopen(request) as response:
                return response.status, json.loads(response.read())
        except urllib.error.HTTPError as error:
            return error.code, json.loads(error.read())

    try:
        assert call("GET", "retrying", token="wrong")[0] == 401
        assert call("POST", f"retrying/{batch_id}/stop", token="wrong")[0] == 401
        listed, = call("GET", "retrying")[1]["batches"]
        assert (listed["batchId"], listed["attempts"], listed["nextAttemptAtUtc"]) == (
            batch_id, 1, desk.batch["next_attempt_at_utc"])
        assert call("POST", f"dead/{batch_id}/requeue")[1]["code"] == "invalid_status"
        assert call("POST", "retrying/none/retry")[0] == 404
        assert call("POST", f"retrying/{batch_id}/retry")[1]["status"] == "pending"
        assert call("POST", f"retrying/{batch_id}/stop")[1]["status"] == "dead"
        desk.elapsed = 2 * DAY
        status, body = call("POST", f"dead/{batch_id}/requeue")
        assert (status, body["code"]) == (409, "confirmation_required")
        assert call("POST", f"dead/{batch_id}/confirm-call", token="wrong")[0] == 401
        assert call("DELETE", f"dead/{batch_id}?version=old")[1]["code"] == "changed"
        assert call("POST", f"dead/{batch_id}/confirm-call?version=old")[1]["code"] == "changed"
        assert call("POST", f"dead/{batch_id}/requeue?confirm=true")[0] == 200
        desk.recover()
        assert desk.calls[0][1] == desk.calls[1][1]
        assert call("POST", f"retrying/{batch_id}/stop")[0] == 200
        current, = call("GET", "dead")[1]["batches"]
        assert call("POST", f"dead/{batch_id}/confirm-call?version={current['version']}")[0] == 200
        desk.recover()
        assert len(desk.calls) == 2 and len(desk.engine.external_outputs) == 1
    finally:
        server.stop()


def test_settings(tmp_path):
    path = tmp_path / "bindings.toml"
    path.write_text("[delivery]\nfailure_backoff_sec = [2, 60]\nfailure_window_hours = 1.5\nfailure_max_attempts = 3\n")
    assert OutboxRetryPolicy.from_binding(load_bindings(path).delivery) == OutboxRetryPolicy(2.0, 60.0, 5400.0, 3)
    for bad in ("orleans_hold_dead_tools = false", "failure_backoff_sec = [9, 1]", "failure_backoff_sec = [1, 90000]", "failure_window_hours = -1",
                "failure_window_hours = nan", "failure_max_attempts = 0"):
        path.write_text(f"[delivery]\n{bad}\n")
        with pytest.raises(ValueError, match=bad.split(" ")[0]):
            load_bindings(path)


def test_dispatch_flag_tracks_the_adapter_boundary(desk, monkeypatch):
    from autoorg.delivery import outbox_dispatcher

    with monkeypatch.context() as patch:
        patch.setattr(outbox_dispatcher, "coerce_tool_args", lambda *args: _raise(TimeoutError("preparation")))
        desk.pay()
    assert not desk.calls and desk.batch["never_sent"]
    desk.answer = lambda: _raise(TimeoutError("response lost"))
    desk.run_until(5)
    assert desk.calls and "never_sent" not in desk.batch


def test_confirm_success_preserves_the_suffix_across_restart(desk):
    desk.answer = lambda: _raise(TimeoutError("lost response"))
    desk.pay()
    batch = desk.batch
    batch_id = batch["batch_id"]
    assert desk.engine.confirm_dead_outbox_call(batch_id).change is BatchChange.WRONG_STATUS
    desk.engine.stop_retrying_outbox_batch(batch_id)
    listed, = desk.engine.list_dead_outbox_batches()
    assert listed["canConfirmCall"]
    version = listed["version"]
    for action in (desk.engine.confirm_dead_outbox_call, desk.engine.discard_dead_outbox_batch):
        assert action(batch_id, "stale").change is BatchChange.CHANGED
        assert desk.store.try_claim_batch("OrderActor", "A", batch_id, "competing", 60)
        assert action(batch_id, version).change is BatchChange.DELIVERING
        desk.store.release_batch_claim("OrderActor", "A", batch_id, "competing")
    assert desk.engine.confirm_dead_outbox_call(batch_id, version, "reviewer").change is BatchChange.DONE
    assert desk.engine.confirm_dead_outbox_call(batch_id, version).change is BatchChange.WRONG_STATUS
    assert desk.batch["delivered_through"] == 1 and "first_failed_at_utc" not in desk.batch
    flight, = [f for f in desk.engine.flight_log if f["eventKind"] == "OUTBOX_CALL_CONFIRMED"]
    assert "by=reviewer" in flight["detail"] and desk.calls[0][1] in flight["detail"]
    desk.restart()
    desk.recover()
    desk.recover()
    assert len(desk.calls) == 1
    assert len(desk.engine.external_outputs) == 1
    assert not desk.store.load_one("OrderActor", "A").pending_batches


@pytest.mark.parametrize("case", ["unsent", "emit", "legacy"])
def test_only_a_possible_tool_dispatch_can_be_confirmed(desk, case):
    desk.answer = lambda: _raise(HttpError(400))
    desk.pay()
    def edit(entry):
        batch = entry.pending_batches[0]
        batch["dead"] = True
        if case == "unsent":
            batch["never_sent"] = True
        elif case == "emit":
            batch["delivered_through"] = 1
        else:
            batch.pop("first_failed_at_utc")
        return entry
    desk.store._mutate("OrderActor", "A", edit)
    batch = desk.batch
    assert desk.engine.confirm_dead_outbox_call(batch["batch_id"]).change is BatchChange.NO_FAILED_CALL
    assert desk.batch == batch
    assert desk.engine.discard_dead_outbox_batch(batch["batch_id"], decided_by="reviewer").change is BatchChange.DONE
    flight, = [f for f in desk.engine.flight_log if f["eventKind"] == "OUTBOX_BATCH_DISCARDED"]
    assert "by=reviewer" in flight["detail"] and batch["effects"][-1]["effect_id"] in flight["detail"]


def test_confirm_after_lost_checkpoint_and_lost_operator_write(announcing_desk, monkeypatch):
    desk = announcing_desk
    desk.store.loses_checkpoints = True
    desk.answer = lambda: _raise(TimeoutError("no answer"))
    desk.pay()
    batch_id = desk.batch["batch_id"]
    desk.engine.stop_retrying_outbox_batch(batch_id)
    before = desk.batch
    assert before.get("delivered_through", 0) == 0 and before["failed_effect"] == 1
    with monkeypatch.context() as patch:
        patch.setattr(desk.store, "requeue_batch", lambda *args, **kwargs: False)
        assert desk.engine.confirm_dead_outbox_call(batch_id).change is BatchChange.DELIVERING
    assert desk.batch == before
    assert not any(f["eventKind"] == "OUTBOX_CALL_CONFIRMED" for f in desk.engine.flight_log)
    assert desk.engine.confirm_dead_outbox_call(batch_id).change is BatchChange.DONE
    assert desk.batch["delivered_through"] == 2
    desk.store.loses_checkpoints = False
    desk.recover()
    assert len(desk.calls) == len(desk.engine.external_outputs) == 1
    assert not desk.store.load_one("OrderActor", "A").pending_batches
