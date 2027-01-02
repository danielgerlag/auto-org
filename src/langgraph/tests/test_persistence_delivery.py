"""End-to-end host contracts without a live model or telemetry service."""
from concurrent.futures import ThreadPoolExecutor
from copy import deepcopy
from datetime import datetime, timezone
from pathlib import Path
import threading
from types import SimpleNamespace

import pytest

from autoorg import AgentTurnResult, AutoOrgLangGraphEngine, compute_contract_sha256
from autoorg.delivery.context import DeliverEnvelope
from autoorg_core.bindings import CheckpointerBindingEntry
from autoorg_core.actor_store import InMemoryActorStateStore, JsonDirActorStateStore, materialize_batch
from autoorg_core.kernel import ActorInstanceState, OrgEnvelope
from autoorg_core.ingress import WebhookEgressDispatcher
from autoorg_core.outbox_retry import BatchFailure, OutboxRetryPolicy
from test_actor_persistence import _make_minimal_bundle


def _seal(bundle):
    bundle["contractSha256"] = compute_contract_sha256(bundle["ir"])
    return bundle


def _config(tmp_path):
    path = tmp_path / "bindings.toml"
    path.write_text("")
    return path


def _receiver_bundle():
    bundle = _make_minimal_bundle()
    actor = bundle["ir"]["actors"][0]
    original = deepcopy(actor["handlers"][0])
    actor["handlers"][0]["body"] = [original["body"][1], original["body"][2], original["body"][-1]]
    actor["handlers"][0]["body"][-1]["targets"] = ["Receiver"]
    receiver = deepcopy(actor)
    receiver["name"] = "Receiver"
    receiver["handlers"][0]["msgType"] = "Paid"
    receiver["handlers"][0]["allowedSources"] = ["OrderActor"]
    receiver["handlers"][0]["body"] = original["body"][1:4]
    bundle["ir"]["actors"].append(receiver)
    return _seal(bundle)


def _approval_bundle(count=1):
    bundle = _make_minimal_bundle()
    actor = bundle["ir"]["actors"][0]
    actor["handlers"][0]["body"] = [
        {"$type": "assign", "targetField": "amount", "value": {"$type": "lit", "value": 7}},
        *[{"$type": "assign_role_task", "taskName": "ApproveOrder", "contextArgs": [],
           "rolesExpr": {"$type": "lit", "value": "Reviewer"},
           "payloadHashExpr": {"$type": "lit", "value": f"bound-{i}"}} for i in range(count)],
    ]
    actor["handlers"].append({"paramName": "a", "msgType": "ApproveOrder", "allowedSources": ["Reviewer"],
                              "body": [{"$type": "require", "condition": {"$type": "member", "target": {"$type": "ident", "name": "a"}, "member": "approved"}},
                                       {"$type": "assign", "targetField": "paid", "value": {"$type": "lit", "value": True}}]})
    bundle["ir"]["roles"] = [{"name": "Reviewer", "timeoutAction": "expire"}]
    bundle["ir"]["roleTasks"] = [{
        "name": "ApproveOrder", "contextParams": [], "prompt": "Approve?",
        "responseFields": [{"name": "approved", "typeName": "Bool", "optional": False, "defaultValue": None}],
        "authorizesWhen": {"$type": "ident", "name": "approved"},
    }]
    return _seal(bundle)


@pytest.mark.usefixtures("retries_without_waiting")
def test_source_ack_follows_receiver_commit_but_precedes_descendant_effect(tmp_path):
    store = InMemoryActorStateStore()
    def fail(*args):
        assert store.load_one("OrderActor", "key").pending_batches == []
        assert store.load_one("Receiver", "key").state.fields["paid"]
        raise RuntimeError("descendant fault")
    engine = AutoOrgLangGraphEngine(_receiver_bundle(), _config(tmp_path), actor_store=store, tools={"PayoutApi": fail})
    with pytest.raises(RuntimeError, match="descendant fault"):
        engine.submit_external("corr", "Client", "OrderActor", "PayOrder",
                               {"order_id": "key", "amount_usd": 3}, envelope_id="input")
    assert store.load_one("OrderActor", "key").pending_batches == []
    assert len(store.load_one("Receiver", "key").pending_batches) == 1
    recovered = []
    engine.tools["PayoutApi"] = lambda op, ctx, args: recovered.append(args)
    assert engine.recover_pending_outboxes() == 1
    assert recovered == [{"order_id": "key", "amount_usd": 3}]


@pytest.mark.usefixtures("retries_without_waiting")
def test_stateless_bridge_finishes_handoff_before_source_ack(tmp_path, monkeypatch):
    bundle = _receiver_bundle()
    source, receiver = bundle["ir"]["actors"]
    source["handlers"][0]["body"][-1]["targets"] = ["Bridge"]
    receiver["handlers"][0]["allowedSources"] = ["Bridge"]
    bridge = deepcopy(receiver)
    bridge.update(name="Bridge", isStateless=True, keyBy=None, stateFields=[])
    bridge["handlers"][0]["allowedSources"] = ["OrderActor"]
    emit = deepcopy(source["handlers"][0]["body"][-1])
    emit["targets"] = ["Receiver"]
    emit["args"][0] = {"$type": "member", "target": {"$type": "ident", "name": "p"}, "member": "order_id"}
    bridge["handlers"][0]["body"] = [emit]
    bundle["ir"]["actors"].append(bridge)
    _seal(bundle)
    store = JsonDirActorStateStore(tmp_path / "actors")
    original = store.commit
    def fail(actor, *args):
        assert actor != "Bridge"
        if actor == "Receiver":
            raise OSError("receiver persistence fault")
        original(actor, *args)
    monkeypatch.setattr(store, "commit", fail)
    with AutoOrgLangGraphEngine(bundle, _config(tmp_path), actor_store=store,
                               tools={"PayoutApi": lambda *args: None}) as engine:
        with pytest.raises(OSError, match="receiver persistence fault"):
            engine.submit_external("corr", "Client", "OrderActor", "PayOrder",
                                   {"order_id": "key", "amount_usd": 3}, envelope_id="input")
    assert len(store.load_one("OrderActor", "key").pending_batches) == 1
    monkeypatch.setattr(store, "commit", original)
    with AutoOrgLangGraphEngine(bundle, _config(tmp_path), actor_store=store,
                               tools={"PayoutApi": lambda *args: None}) as restarted:
        assert restarted.recover_pending_outboxes() == 1
    assert store.load_one("OrderActor", "key").pending_batches == []
    assert store.load_one("Bridge", "__singleton__") is None
    assert store.load_one("Receiver", "key").state.fields["paid"]


def _agent_bridge_bundle():
    bundle = _receiver_bundle()
    source, receiver = bundle["ir"]["actors"]
    source["handlers"][0]["body"][-1]["targets"] = ["Worker"]
    receiver["handlers"][0]["allowedSources"] = ["Worker"]
    bundle["ir"]["roles"] = [{"name": "Reviewer"}]
    bundle["ir"]["agents"] = [{"name": "Worker", "modelTier": "tier", "maxTurns": 3, "directive": "relay",
                               "receives": ["Paid"], "emits": [{"msgType": "Paid", "targets": ["Receiver"]}],
                               "tools": [], "escalatesToRole": "Reviewer"}]
    return _seal(bundle)


def test_agent_emits_reach_their_receiver_before_the_source_batch_is_acknowledged(tmp_path, monkeypatch):
    store = InMemoryActorStateStore()
    events = []
    commit, acknowledge = store.commit, store.acknowledge

    def record_commit(actor, *args, **kwargs):
        commit(actor, *args, **kwargs)
        events.append(f"commit:{actor}")

    def crash_on_source_ack(actor, *args, **kwargs):
        if actor == "OrderActor":
            raise RuntimeError("crash at acknowledgement")
        return acknowledge(actor, *args, **kwargs)

    monkeypatch.setattr(store, "commit", record_commit)
    monkeypatch.setattr(store, "acknowledge", crash_on_source_ack)
    relay = SimpleNamespace(run=lambda activation, **_: AgentTurnResult([{
        "envelope_id": f"agt-{activation.envelope_id}", "sender": activation.agent_name, "target": "Receiver",
        "msg_type": "Paid", "payload": dict(activation.payload)}]))
    with AutoOrgLangGraphEngine(_agent_bridge_bundle(), _config(tmp_path), actor_store=store,
                                tools={"PayoutApi": lambda *args: None}) as engine:
        engine.agent_runner = relay
        with pytest.raises(RuntimeError, match="crash at acknowledgement"):
            engine.submit_external("corr", "Client", "OrderActor", "PayOrder",
                                   {"order_id": "key", "amount_usd": 3}, envelope_id="input")
    assert events[:2] == ["commit:OrderActor", "commit:Receiver"]
    assert len(store.load_one("OrderActor", "key").pending_batches) == 1

    monkeypatch.setattr(store, "acknowledge", acknowledge)
    with AutoOrgLangGraphEngine(_agent_bridge_bundle(), _config(tmp_path), actor_store=store,
                                tools={"PayoutApi": lambda *args: None}) as restarted:
        restarted.agent_runner = relay
        assert restarted.recover_pending_outboxes() == 2
    assert store.load_one("OrderActor", "key").pending_batches == []
    assert store.load_one("Receiver", "key").state.fields["amount"] == 3
    assert events.count("commit:Receiver") == 1


def test_keyed_actor_without_its_key_field_uses_the_singleton_instance(tmp_path):
    store = InMemoryActorStateStore()
    with AutoOrgLangGraphEngine(_seal(_make_minimal_bundle()), _config(tmp_path), actor_store=store,
                                tools={"PayoutApi": lambda *args: None}) as engine:
        engine.submit_external("corr-without-key", "Client", "OrderActor", "PayOrder", {"amount_usd": 3}, envelope_id="input")
    assert store.load_one("OrderActor", "__singleton__").state.fields["paid"]
    assert store.load_one("OrderActor", "corr-without-key") is None


def test_recovery_replays_timer_and_reminder_batch_effects(tmp_path):
    bundle = _make_minimal_bundle()
    store = JsonDirActorStateStore(tmp_path / "actors")
    effects = [
        {"kind": "schedule_timer", "timer_name": "warm", "after_duration": "1h", "every_duration": None},
        {"kind": "cancel_timer", "timer_name": "warm"},
        {"kind": "schedule_reminder", "reminder_name": "follow", "after_duration": "1h", "every_duration": "1m"},
        {"kind": "cancel_reminder", "reminder_name": "cancelled"},
    ]
    with AutoOrgLangGraphEngine(bundle, _config(tmp_path), actor_store=store) as initial:
        state = initial.kernel.create_initial_state("OrderActor")
    batch = materialize_batch(bundle["orgName"], "OrderActor", "key",
        OrgEnvelope("schedule-input", "original-correlation", "Client", "OrderActor", "PayOrder", {}),
        state, effects, [], bundle["lawSha256"], [], "order_id")
    store.commit("OrderActor", "key", state, batch)
    with AutoOrgLangGraphEngine(bundle, _config(tmp_path), actor_store=store) as restarted:
        restarted.reminders.schedule("OrderActor", "key", "cancelled", "old-correlation", 3600.0, None)
        assert restarted.recover_pending_outboxes() == 4
        assert restarted.timers.active_count == 0
        active = restarted.reminders.list_active()
        assert len(active) == 1
        reminder = active[0]
        assert (reminder.actor_name, reminder.key, reminder.reminder_name) == ("OrderActor", "key", "follow")
        assert reminder.correlation_id == "original-correlation"
        assert reminder.period_sec == 60
        assert store.load_one("OrderActor", "key").pending_batches == []
        assert restarted.recover_pending_outboxes() == 0


@pytest.mark.usefixtures("retries_without_waiting")
def test_receiver_commit_failure_keeps_source_batch_for_restart(tmp_path, monkeypatch):
    store = JsonDirActorStateStore(tmp_path / "actors")
    bundle = _receiver_bundle()
    original = store.commit
    def fail(actor, *args):
        if actor == "Receiver":
            raise OSError("receiver persistence fault")
        original(actor, *args)
    monkeypatch.setattr(store, "commit", fail)
    engine = AutoOrgLangGraphEngine(bundle, _config(tmp_path), actor_store=store,
                                    tools={"PayoutApi": lambda *args: None})
    with pytest.raises(OSError, match="receiver persistence fault"):
        engine.submit_external("corr", "Client", "OrderActor", "PayOrder",
                               {"order_id": "key", "amount_usd": 3}, envelope_id="input")
    assert "key" not in engine.actor_states["Receiver"]
    assert len(store.load_one("OrderActor", "key").pending_batches) == 1
    calls = []
    restarted = AutoOrgLangGraphEngine(bundle, _config(tmp_path),
        actor_store=JsonDirActorStateStore(tmp_path / "actors"), tools={"PayoutApi": lambda *args: calls.append(args)})
    assert restarted.recover_pending_outboxes() == 1
    assert len(calls) == 1
    assert restarted.actor_store.load_one("OrderActor", "key").pending_batches == []


def test_identical_emits_have_distinct_stable_ids_and_original_correlation(tmp_path):
    bundle = _make_minimal_bundle()
    body = bundle["ir"]["actors"][0]["handlers"][0]["body"]
    emit = deepcopy(body[-1])
    body[:] = [emit, deepcopy(emit)]
    store = InMemoryActorStateStore()
    engine = AutoOrgLangGraphEngine(_seal(bundle), _config(tmp_path), actor_store=store)
    engine.submit_external("first-corr", "Client", "OrderActor", "PayOrder",
                           {"order_id": "key", "amount_usd": 3}, envelope_id="first")
    engine.submit_external("second-corr", "Client", "OrderActor", "PayOrder",
                           {"order_id": "key", "amount_usd": 3}, envelope_id="second")
    assert len({event["envelope_id"] for event in engine.external_outputs}) == 4
    assert [event["correlation_id"] for event in engine.external_outputs] == ["first-corr"]*2 + ["second-corr"]*2


@pytest.mark.parametrize("recover", [False, True])
def test_approval_suspension_retains_batch_and_original_fields_after_newer_state(tmp_path, recover):
    bundle = _approval_bundle()
    store = InMemoryActorStateStore()
    engine = AutoOrgLangGraphEngine(_seal(bundle), _config(tmp_path), actor_store=store)
    engine.cluster_actor_forwarder = lambda *args: False
    result = engine.submit_external("original-corr", "Client", "OrderActor", "PayOrder",
                                    {"order_id": "key", "amount_usd": 7}, envelope_id="original")
    request = result["__interrupt__"][0].value
    assert request["actor_state"]["amount"] == 7
    original_batch = store.load_one("OrderActor", "key").pending_batches[0]
    current = store.load_one("OrderActor", "key").state
    current.fields["amount"] = 99
    store.save_state("OrderActor", "key", current)
    seen = []
    if recover:
        engine.close()  # the original deliverer stops, dropping its outbox lease
        restarted = AutoOrgLangGraphEngine(bundle, _config(tmp_path), actor_store=store,
            role_task_handler=lambda request: (seen.append(request), {"response": {"approved": True}})[1])
        assert restarted.recover_pending_outboxes() == 1
        assert seen[0]["actor_state"]["amount"] == 7
        assert seen[0]["correlation_id"] == "original-corr"
        assert seen[0]["response_envelope"] == original_batch["effects"][0]["response_envelope"]
    else:
        engine.resume_role_task("original-corr", {"response": {"approved": True}})
    assert store.load_one("OrderActor", "key").state.fields["amount"] == 99
    assert store.load_one("OrderActor", "key").pending_batches == []
    assert store.load_one("OrderActor", "key").state.fields["paid"]


@pytest.mark.parametrize("recover,decisions", [
    (True, [True]), (True, [False, True]),
    (False, [True, True]), (False, [True, False]),
])
def test_approval_batch_survives_until_every_decision_is_handled(tmp_path, recover, decisions):
    bundle = _approval_bundle(len(decisions))
    bindings = _config(tmp_path)
    store = JsonDirActorStateStore(tmp_path / "actors")
    engine = AutoOrgLangGraphEngine(bundle, bindings, actor_store=store)
    paused = engine.submit_external("corr", "Client", "OrderActor", "PayOrder",
                                   {"order_id": "key", "amount_usd": 7}, envelope_id="input")
    assert "__interrupt__" in paused
    batch = store.load_one("OrderActor", "key").pending_batches[0]
    if recover:
        for _ in range(2):
            engine.close()
            engine = AutoOrgLangGraphEngine(bundle, bindings,
                actor_store=JsonDirActorStateStore(tmp_path / "actors"))
            assert engine.recover_pending_outboxes() == 0
            assert len(store.load_one("OrderActor", "key").pending_batches) == 1
    try:
        for index, approved in enumerate(decisions):
            result = engine.resume_role_task("corr", {"response": {"approved": approved}})
            row = store.load_one("OrderActor", "key")
            remaining = index < len(decisions) - 1
            assert bool(row.pending_batches) == remaining
            assert ("__interrupt__" in result) == remaining
            envelope_id = batch["effects"][index]["response_envelope"]["envelope_id"]
            assert (envelope_id in row.state.processed_envelope_ids) == approved
    finally:
        engine.close()


@pytest.mark.usefixtures("retries_without_waiting")
def test_unstash_survives_crash_with_original_envelope_and_correlation(tmp_path, monkeypatch):
    bundle = _make_minimal_bundle()
    actor = bundle["ir"]["actors"][0]
    actor["handlers"][0]["body"] = [
        {"$type": "stash_until", "condition": {"$type": "ident", "name": "paid"}},
        deepcopy(actor["handlers"][0]["body"][-1]),
    ]
    actor["handlers"].append({"paramName": "wake", "msgType": "Wake", "allowedSources": ["Client"],
                             "body": [{"$type": "assign", "targetField": "paid", "value": {"$type": "lit", "value": True}}]})
    bundle["ir"]["messages"].append({"name": "Wake", "fields": [{"name": "order_id", "type": {"name": "Id"}}]})
    bundle = _seal(bundle)
    store = JsonDirActorStateStore(tmp_path / "actors")
    engine = AutoOrgLangGraphEngine(bundle, _config(tmp_path), actor_store=store)
    engine.submit_external("stashed-corr", "Client", "OrderActor", "PayOrder",
                           {"order_id": "key", "amount_usd": 3}, envelope_id="stashed-id")
    def fail(*args, **kwargs):
        raise RuntimeError("crash before replay")
    monkeypatch.setattr(engine._deliveries._dispatcher, "dispatch", fail)
    with pytest.raises(RuntimeError, match="crash before replay"):
        engine.submit_external("wake-corr", "Client", "OrderActor", "Wake", {"order_id": "key"}, envelope_id="wake-id")
    row = store.load_one("OrderActor", "key")
    assert row.state.stashed_envelopes == []
    assert row.pending_batches[0]["effects"] == []
    assert row.pending_batches[0]["replay_envelopes"][0]["envelope_id"] == "stashed-id"
    restarted = AutoOrgLangGraphEngine(bundle, _config(tmp_path), actor_store=JsonDirActorStateStore(tmp_path / "actors"))
    assert restarted.recover_pending_outboxes() == 1
    assert restarted.external_outputs[0]["correlation_id"] == "stashed-corr"
    assert "stashed-id" in restarted.actor_store.load_one("OrderActor", "key").state.processed_envelope_ids
    assert restarted.actor_store.load_one("OrderActor", "key").pending_batches == []


def test_local_postcommit_tool_can_reenter_actor_on_another_thread(tmp_path):
    bundle = _make_minimal_bundle()
    actor = bundle["ir"]["actors"][0]
    actor["handlers"].append({"paramName": "ping", "msgType": "Ping", "allowedSources": ["Client"],
                             "body": [{"$type": "assign", "targetField": "amount", "value": {"$type": "lit", "value": 99}}]})
    bundle["ir"]["messages"].append({"name": "Ping", "fields": [{"name": "order_id", "type": {"name": "Id"}}]})
    errors = []
    engine = None
    def callback(*args):
        def reenter():
            try:
                engine.submit_external("callback", "Client", "OrderActor", "Ping", {"order_id": "key"}, envelope_id="callback")
            except BaseException as error:
                errors.append(error)
        thread = threading.Thread(target=reenter, daemon=True)
        thread.start()
        thread.join(3)
        assert not thread.is_alive(), "Postcommit delivery still holds source actor lock"
        assert not errors
    engine = AutoOrgLangGraphEngine(_seal(bundle), _config(tmp_path), tools={"PayoutApi": callback})
    engine.submit_external("first", "Client", "OrderActor", "PayOrder",
                           {"order_id": "key", "amount_usd": 3}, envelope_id="first")
    assert engine.actor_store.load_one("OrderActor", "key").state.fields["amount"] == 99
    assert engine.actor_store.load_one("OrderActor", "key").pending_batches == []


def test_remote_receiver_commit_only_returns_before_descendants_and_stale_scan_drains(tmp_path):
    bundle = _receiver_bundle()
    source = AutoOrgLangGraphEngine(bundle, _config(tmp_path))
    calls = []
    receiver = AutoOrgLangGraphEngine(bundle, _config(tmp_path), tools={"PayoutApi": lambda *args: calls.append(args)})
    def forward(actor, key, envelope):
        if actor != "Receiver":
            return False
        assert envelope["receiver_commit_only"]
        receiver.submit_external(envelope["correlation_id"], envelope["sender"], envelope["target"],
                                 envelope["msg_type"], envelope["payload"], envelope_id=envelope["envelope_id"],
                                 receiver_commit_only=envelope["receiver_commit_only"])
        assert receiver.actor_store.load_one(actor, key).pending_batches
        assert calls == []
        return True
    source.cluster_actor_forwarder = forward
    source.submit_external("corr", "Client", "OrderActor", "PayOrder", {"order_id": "key", "amount_usd": 3}, envelope_id="input")
    assert source.actor_store.load_one("OrderActor", "key").pending_batches == []
    assert receiver.recover_stale_distributed_outboxes(0) == 1
    assert len(calls) == 1


@pytest.mark.usefixtures("retries_without_waiting")
def test_wired_webhook_must_complete_before_source_ack(tmp_path, monkeypatch):
    bundle = _make_minimal_bundle()
    body = bundle["ir"]["actors"][0]["handlers"][0]["body"]
    body[:] = [deepcopy(body[-1])]
    engine = AutoOrgLangGraphEngine(_seal(bundle), _config(tmp_path))
    dispatcher = WebhookEgressDispatcher("https://unused.invalid", engine=engine)
    delivered = []
    def fail(self, event):
        assert engine.actor_store.load_one("OrderActor", "key").pending_batches
        raise OSError("egress fault")
    monkeypatch.setattr(WebhookEgressDispatcher, "__call__", fail)
    with pytest.raises(OSError, match="egress fault"):
        engine.submit_external("corr", "Client", "OrderActor", "PayOrder",
                               {"order_id": "key", "amount_usd": 3}, envelope_id="input")
    assert len(dispatcher.errors) == 1
    assert engine.actor_store.load_one("OrderActor", "key").pending_batches
    monkeypatch.setattr(WebhookEgressDispatcher, "__call__", lambda self, event: delivered.append(event))
    assert engine.recover_pending_outboxes() == 1
    assert len(delivered) == 1
    assert engine.actor_store.load_one("OrderActor", "key").pending_batches == []


@pytest.fixture(params=["memory", "sqlite"])
def approval_engine(tmp_path, request):
    bindings = _config(tmp_path)
    if request.param == "sqlite":
        pytest.importorskip("langgraph.checkpoint.sqlite")
        bindings.write_text('[checkpointer]\nbackend = "sqlite"\npath = "checkpoints.db"\n')
    with AutoOrgLangGraphEngine(_approval_bundle(), bindings) as engine:
        engine.submit_external("corr", "Client", "OrderActor", "PayOrder", {"order_id": "key", "amount_usd": 7})
        yield engine


def test_invalid_resume_leaves_approval_gate_retryable(approval_engine):
    engine = approval_engine
    requests = engine.pending_role_task_requests("corr")
    assert len(requests) == 1
    with pytest.raises(ValueError, match="approved.*Bool"):
        engine.resume_role_task("corr", {"response": {"approved": "NOT_A_BOOL"}})
    assert engine.pending_role_task_requests("corr") == requests
    assert not engine.get_actor_state("OrderActor", "key")["paid"]
    engine.resume_role_task("corr", {"response": {"approved": True}})
    assert engine.get_actor_state("OrderActor", "key")["paid"]
    assert not engine.pending_role_task_requests("corr")


def test_closed_engine_rejects_submit_and_resume_before_delivery(approval_engine):
    engine = approval_engine
    engine.close()
    engine.close()
    before = list(engine.flight_log)
    with pytest.raises(RuntimeError, match="closed"):
        engine.submit_external("new", "Client", "OrderActor", "PayOrder", {"order_id": "other", "amount_usd": 1})
    with pytest.raises(RuntimeError, match="closed"):
        engine.resume_role_task("corr", {"response": {"approved": True}})
    assert engine.flight_log == before
    assert engine.get_actor_state("OrderActor", "other") is None
    assert not engine.get_actor_state("OrderActor", "key")["paid"]


def test_new_input_on_parked_correlation_keeps_gate_and_unknown_gate_is_not_resumed(tmp_path):
    from autoorg.engine import RoleTaskNotFoundError

    store = InMemoryActorStateStore()
    engine = AutoOrgLangGraphEngine(_approval_bundle(), _config(tmp_path), actor_store=store)
    with pytest.raises(RoleTaskNotFoundError):
        engine.resume_role_task("corr", {"response": {"approved": True}})
    assert "__interrupt__" in engine.submit_external("corr", "Client", "OrderActor", "PayOrder",
                                                     {"order_id": "key", "amount_usd": 7}, envelope_id="first")
    assert engine.recover_pending_outboxes() == 0
    assert len(engine.pending_role_task_requests("corr")) == 1

    assert "__interrupt__" in engine.submit_external("corr", "Client", "OrderActor", "PayOrder",
                                                     {"order_id": "other", "amount_usd": 7}, envelope_id="second")
    assert sorted(r["key"] for r in engine.pending_role_task_requests("corr")) == ["key", "other"]

    engine.resume_role_task("corr", {"response": {"approved": True}}, match={"key": "key"})
    assert store.load_one("OrderActor", "key").state.fields["paid"]
    assert not store.load_one("OrderActor", "other").state.fields["paid"]
    engine.resume_role_task("corr", {"response": {"approved": True}})
    assert store.load_one("OrderActor", "other").state.fields["paid"]
    assert store.load_one("OrderActor", "key").pending_batches == []
    with pytest.raises(RoleTaskNotFoundError):
        engine.resume_role_task("corr", {"response": {"approved": True}})


def test_a_thread_parked_during_selection_is_not_reused(tmp_path, monkeypatch):
    first_in_request, release_first = threading.Event(), threading.Event()
    second_checked, release_second, first_tracking = threading.Event(), threading.Event(), threading.Event()
    first_thread = None
    store = InMemoryActorStateStore()

    with AutoOrgLangGraphEngine(_approval_bundle(), _config(tmp_path), actor_store=store) as engine, ThreadPoolExecutor(2) as pool:
        gates = engine._deliveries.gates
        dispatcher = engine._deliveries._dispatcher
        find, track, request = gates._find_parked, gates.track, dispatcher._request_role_task

        def pause_first(committed, effect):
            nonlocal first_thread
            if committed.key == "A":
                first_thread = threading.get_ident()
                first_in_request.set()
                assert release_first.wait(10)
            return request(committed, effect)

        def pause_second(thread_id):
            snapshot = find(thread_id)
            if (thread_id == "corr" and first_in_request.is_set() and
                    threading.get_ident() != first_thread and not second_checked.is_set()):
                second_checked.set()
                assert release_second.wait(10)
            return snapshot

        def tracking(correlation, thread_id, parked):
            if correlation == thread_id == "corr" and parked and threading.get_ident() == first_thread:
                first_tracking.set()
            return track(correlation, thread_id, parked)

        monkeypatch.setattr(dispatcher, "_request_role_task", pause_first)
        monkeypatch.setattr(gates, "_find_parked", pause_second)
        monkeypatch.setattr(gates, "track", tracking)

        def submit(key):
            return engine.submit_external("corr", "Client", "OrderActor", "PayOrder",
                                          {"order_id": key, "amount_usd": 7}, envelope_id=key)

        first = pool.submit(submit, "A")
        try:
            assert first_in_request.wait(10)
            second = pool.submit(submit, "B")
            assert second_checked.wait(10)
            release_first.set()
            assert first_tracking.wait(10)
            # A stale read outside the reservation lock lets the first call finish before the second claims the root.
            if not gates._threads.lock.locked():
                assert "__interrupt__" in first.result(timeout=10)
        finally:
            release_first.set()
            release_second.set()
        assert "__interrupt__" in first.result(timeout=10)
        assert "__interrupt__" in second.result(timeout=10)
        assert sorted(r["key"] for r in engine.pending_role_task_requests("corr")) == ["A", "B"]
        for key in ("A", "B"):
            engine.resume_role_task("corr", {"response": {"approved": True}}, match={"key": key})
        assert all(store.load_one("OrderActor", key).state.fields["paid"] for key in ("A", "B"))


def test_a_parked_side_thread_is_checked_when_the_primary_thread_is_active(tmp_path):
    store = InMemoryActorStateStore()
    with AutoOrgLangGraphEngine(_approval_bundle(), _config(tmp_path), actor_store=store) as engine:
        def submit(key, envelope_id):
            return engine.submit_external("corr", "Client", "OrderActor", "PayOrder",
                                          {"order_id": key, "amount_usd": 7}, envelope_id=envelope_id)

        assert "__interrupt__" in submit("A", "first")
        assert "__interrupt__" in submit("B", "side")
        engine.resume_role_task("corr", {"response": {"approved": True}}, match={"key": "A"})
        with engine._deliveries.gates.select_thread("corr", "hold") as held:
            assert held == "corr"
            assert "__interrupt__" in submit("C", "side")
        assert sorted(r["key"] for r in engine.pending_role_task_requests("corr")) == ["B", "C"]
        for key in ("B", "C"):
            engine.resume_role_task("corr", {"response": {"approved": True}}, match={"key": key})
        assert all(store.load_one("OrderActor", key).state.fields["paid"] for key in ("A", "B", "C"))


@pytest.mark.parametrize("recovery", [False, True], ids=["manual-resume", "parked-recovery"])
def test_a_submission_cannot_reuse_a_thread_while_its_approval_cascade_resumes(tmp_path, monkeypatch, recovery):
    resumed, release = threading.Event(), threading.Event()
    store = InMemoryActorStateStore()
    with AutoOrgLangGraphEngine(_approval_bundle(), _config(tmp_path), actor_store=store) as engine, ThreadPoolExecutor(2) as pool:
        def submit(key):
            return engine.submit_external("corr", "Client", "OrderActor", "PayOrder",
                                          {"order_id": key, "amount_usd": 7}, envelope_id=key)

        assert "__interrupt__" in submit("A")
        drain = engine._deliveries._drain

        def pause(cascade):
            if cascade.queue:
                item = cascade.queue[0]
                if (isinstance(item, DeliverEnvelope) and item.envelope.msg_type == "ApproveOrder"
                        and item.envelope.payload["order_id"] == "A"):
                    resumed.set()
                    assert release.wait(10)
            return drain(cascade)

        monkeypatch.setattr(engine._deliveries, "_drain", pause)
        if recovery:
            batch = store.load_one("OrderActor", "A").pending_batches[0]
            engine._leases.release("OrderActor", "A", batch["batch_id"])
            engine.role_task_handler = lambda _: {"response": {"approved": True}}
            continuing = pool.submit(engine.recover_pending_outboxes)
        else:
            continuing = pool.submit(engine.resume_role_task, "corr", {"response": {"approved": True}})
        try:
            assert resumed.wait(10)
            assert engine._deliveries.gates._find_parked("corr") is None
            engine.role_task_handler = None
            assert "__interrupt__" in pool.submit(submit, "B").result(timeout=10)
        finally:
            release.set()
        continuing.result(timeout=10)
        assert store.load_one("OrderActor", "A").state.fields["paid"]
        assert sorted(r["key"] for r in engine.pending_role_task_requests("corr")) == ["B"]
        engine.role_task_handler = None
        engine.resume_role_task("corr", {"response": {"approved": True}}, match={"key": "B"})
        assert store.load_one("OrderActor", "B").state.fields["paid"]


@pytest.mark.parametrize("recovery", [False, True], ids=["side-thread", "recovery-thread"])
@pytest.mark.parametrize("invalid", [False, True], ids=["handler-error", "invalid-answer"])
def test_automatic_approval_failure_keeps_the_interrupted_memory_thread_indexed(tmp_path, recovery, invalid):
    store = InMemoryActorStateStore()

    def answer(request):
        if invalid:
            return {"response": {"approved": "not-a-bool"}}
        raise RuntimeError("approval offline")

    with AutoOrgLangGraphEngine(_approval_bundle(), _config(tmp_path), actor_store=store) as engine:
        def submit(key):
            return engine.submit_external("corr", "Client", "OrderActor", "PayOrder",
                                          {"order_id": key, "amount_usd": 7}, envelope_id=key)

        if recovery:
            handoff = engine.submit_external_with_handoff(OrgEnvelope(
                "B", "corr", "Client", "OrderActor", "PayOrder", {"order_id": "B", "amount_usd": 7}))
            assert len(handoff.pending) == 1
        else:
            assert "__interrupt__" in submit("A")
        engine.role_task_handler = answer
        if invalid:
            with pytest.raises(ValueError, match="approved.*Bool"):
                engine.recover_pending_outboxes() if recovery else submit("B")
        else:
            with pytest.raises(RuntimeError, match="approval offline"):
                engine.recover_pending_outboxes() if recovery else submit("B")
        assert "B" in [r["key"] for r in engine.pending_role_task_requests("corr")]
        batch = store.load_one("OrderActor", "B").pending_batches[0]
        assert engine._deliveries.gates.find_for_batch("corr", batch["batch_id"]) is not None
        engine.role_task_handler = None
        assert engine.recover_pending_outboxes() == 0
        engine.resume_role_task("corr", {"response": {"approved": True}}, match={"key": "B"})
        assert store.load_one("OrderActor", "B").state.fields["paid"]
        if not recovery:
            assert [r["key"] for r in engine.pending_role_task_requests("corr")] == ["A"]


def test_invalid_arguments_and_scalar_fields_fail_before_delivery(tmp_path):
    from autoorg_core.value_types import OrgValueTypeError, coerce_return_value

    bundle = _make_minimal_bundle()
    bundle["ir"]["enums"] = [{"name": "Priority", "values": ["Low", "High"]}]
    fields = bundle["ir"]["messages"][0]["fields"]
    fields.extend({"name": k, "type": {"name": t}} for k, t in
                  [("priority", "Priority"), ("score", "Float"), ("flag", "Bool"),
                   ("note", "Str"), ("opt", "Priority?")])
    bundle["ir"]["actors"][0]["handlers"][0]["body"] = bundle["ir"]["actors"][0]["handlers"][0]["body"][:3]
    payload = dict(order_id="K", amount_usd=1, priority="Low", score=1, flag=True, note="ok", opt=None)
    store = InMemoryActorStateStore()
    with AutoOrgLangGraphEngine(_seal(bundle), _config(tmp_path), actor_store=store) as engine:
        def submit(corr, data):
            return engine.submit_external(corr, "Client", "OrderActor", "PayOrder", data)

        for corr in [None, "", " "]:
            with pytest.raises(ValueError, match="correlation_id"):
                submit(corr, payload)
        with pytest.raises(TypeError, match="payload must be a mapping"):
            submit("c", None)
        for field, value in [("order_id", None), ("order_id", ""), ("priority", "low"), ("priority", None),
                             ("priority", "Bogus"), ("score", True), ("score", float("inf")), ("flag", 1),
                             ("flag", "true"), ("note", 1), ("opt", "Wrong")]:
            with pytest.raises(OrgValueTypeError, match=field):
                submit("c", {**payload, field: value})
        assert store.load_one("OrderActor", "K") is None
        submit("c", payload)
        assert store.load_one("OrderActor", "K").state.fields["paid"] is True
        assert coerce_return_value("calc", "Option<Int>", None) is None


def test_external_outputs_coerce_declared_field_types(tmp_path):
    bundle = _make_minimal_bundle()
    # Change Paid.amount_usd to Float while the actor emits the Int expression p.amount_usd.
    for m in bundle["ir"]["messages"]:
        if m["name"] == "Paid":
            for f in m["fields"]:
                if f["name"] == "amount_usd":
                    f["type"] = {"name": "Float"}
    bundle["ir"]["actors"][0]["handlers"][0]["body"] = [deepcopy(bundle["ir"]["actors"][0]["handlers"][0]["body"][-1])]
    engine = AutoOrgLangGraphEngine(_seal(bundle), _config(tmp_path))
    engine.submit_external("corr", "Client", "OrderActor", "PayOrder",
                           {"order_id": "key", "amount_usd": 4}, envelope_id="e1")
    assert len(engine.external_outputs) == 1
    assert engine.external_outputs[0]["payload"]["amount_usd"] == 4.0
    assert isinstance(engine.external_outputs[0]["payload"]["amount_usd"], float)


def test_stashed_envelope_with_out_of_range_int_fails_replay_and_remains_pending(tmp_path):
    from autoorg_core.kernel import ActorInstanceState, OrgEnvelope
    from autoorg_core.value_types import OrgValueTypeError

    bundle = _make_minimal_bundle()
    actor = bundle["ir"]["actors"][0]
    actor["handlers"][0]["body"] = [
        {"$type": "stash_until", "condition": {"$type": "ident", "name": "paid"}},
        {"$type": "assign", "targetField": "amount", "value": {"$type": "lit", "value": 1}},
    ]
    actor["handlers"].append({
        "paramName": "wake", "msgType": "Wake", "allowedSources": ["Client"],
        "body": [{"$type": "assign", "targetField": "paid", "value": {"$type": "lit", "value": True}}],
    })
    bundle["ir"]["messages"].append({"name": "Wake", "fields": [{"name": "order_id", "type": {"name": "Id"}}]})
    bundle = _seal(bundle)

    store = InMemoryActorStateStore()
    invalid = OrgEnvelope("env_invalid", "pay-corr", "Client", "OrderActor", "PayOrder",
                          {"order_id": "key", "amount_usd": 3_000_000_000})
    store.save_state("OrderActor", "key", ActorInstanceState(
        fields={"paid": False, "amount": 0}, processed_envelope_ids=set(), stashed_envelopes=[invalid]))

    engine = AutoOrgLangGraphEngine(bundle, _config(tmp_path), actor_store=store)
    with pytest.raises(OrgValueTypeError, match="amount_usd"):
        engine.submit_external("wake-corr", "Client", "OrderActor", "Wake", {"order_id": "key"}, envelope_id="wake-1")

    row = store.load_one("OrderActor", "key")
    assert row.state.fields["paid"] is True
    assert row.state.fields["amount"] == 0
    assert row.pending_batches[0]["replay_envelopes"][0]["envelope_id"] == invalid.envelope_id


def test_webhook_egress_serializes_coerced_set_external_outputs(tmp_path, monkeypatch):
    import json
    from autoorg_core import ingress as ingress_mod

    bundle = _make_minimal_bundle()
    for m in bundle["ir"]["messages"]:
        if m["name"] == "Paid":
            m["fields"].append({"name": "tags", "type": {"name": "Set<Str>"}})
    emit_stmt = deepcopy(bundle["ir"]["actors"][0]["handlers"][0]["body"][-1])
    emit_stmt["args"].append({"$type": "set", "elements": [{"$type": "lit", "value": "b"}, {"$type": "lit", "value": "a"}]})
    bundle["ir"]["actors"][0]["handlers"][0]["body"] = [emit_stmt]

    sent = []

    class _FakeResp:
        status = 200
        def __enter__(self): return self
        def __exit__(self, *args): return False

    def _fake_open(req, timeout=15):
        sent.append(json.loads(req.data.decode("utf-8")))
        return _FakeResp()

    monkeypatch.setattr(ingress_mod, "open_no_redirect", _fake_open)
    engine = AutoOrgLangGraphEngine(_seal(bundle), _config(tmp_path))
    WebhookEgressDispatcher("https://example.invalid/hook", engine=engine)
    engine.submit_external("corr", "Client", "OrderActor", "PayOrder",
                           {"order_id": "key", "amount_usd": 4}, envelope_id="e1")
    assert isinstance(engine.external_outputs[0]["payload"]["tags"], set)
    assert len(sent) == 1
    assert sent[0]["payload"]["tags"] == ["a", "b"]


def test_stashed_envelope_recovered_on_non_owner_pod_replays_on_owner(tmp_path):
    from autoorg_core.actor_store import materialize_batch
    from autoorg_core.kernel import ActorInstanceState, OrgEnvelope

    bundle = _make_minimal_bundle()
    actor = bundle["ir"]["actors"][0]
    actor["handlers"][0]["body"] = [
        {"$type": "stash_until", "condition": {"$type": "ident", "name": "paid"}},
        {"$type": "assign", "targetField": "amount", "value": {"$type": "lit", "value": 1}},
    ]
    bundle = _seal(bundle)

    shared_store = InMemoryActorStateStore()
    payment = OrgEnvelope("env_payment", "pay-corr", "Client", "OrderActor", "PayOrder",
                          {"order_id": "key", "amount_usd": 42})
    unlocked = ActorInstanceState(fields={"paid": True, "amount": 0}, processed_envelope_ids={"wake-1"}, stashed_envelopes=[])
    wake_env = OrgEnvelope("wake-1", "wake-corr", "Client", "OrderActor", "Wake", {"order_id": "key"})
    batch = materialize_batch("MiniOrder", "OrderActor", "key", wake_env, unlocked, [], [payment], bundle["lawSha256"], [], "order_id")
    shared_store.commit("OrderActor", "key", unlocked, batch)

    owner = AutoOrgLangGraphEngine(bundle, _config(tmp_path), actor_store=shared_store)
    non_owner = AutoOrgLangGraphEngine(bundle, _config(tmp_path), actor_store=shared_store)

    forwarded = []

    def _forward(actor_name, key, env):
        forwarded.append((actor_name, key, env["envelope_id"], env["correlation_id"]))
        owner.deliver_forwarded(env)
        return True

    non_owner.cluster_actor_forwarder = _forward
    assert non_owner.recover_pending_outboxes() == 1
    assert forwarded == [("OrderActor", "key", payment.envelope_id, payment.correlation_id)]
    row = shared_store.load_one("OrderActor", "key")
    assert row.state.fields["amount"] == 1
    assert row.pending_batches == []


def test_reaper_skips_batches_leased_by_a_live_deliverer_and_rechecks_after_claim(tmp_path):
    bundle = _approval_bundle()
    store = InMemoryActorStateStore()
    first = AutoOrgLangGraphEngine(bundle, _config(tmp_path), actor_store=store)
    assert "__interrupt__" in first.submit_external("corr", "Client", "OrderActor", "PayOrder",
                                                    {"order_id": "key", "amount_usd": 7}, envelope_id="in")
    seen = []
    second = AutoOrgLangGraphEngine(bundle, _config(tmp_path), actor_store=store,
                                    role_task_handler=lambda req: (seen.append(req), {"response": {"approved": True}})[1])
    assert second.recover_stale_distributed_outboxes(0) == 0
    assert seen == [] and store.load_one("OrderActor", "key").pending_batches

    # A batch acknowledged after the reaper loaded it is never flushed again.
    stale_entries = store.load_all()
    first.resume_role_task("corr", {"response": {"approved": True}})
    assert store.load_one("OrderActor", "key").pending_batches == []
    assert second._recover_entries(stale_entries) == 0 and seen == []

    # A deliverer that stops renewing loses the batch to the reaper.
    third = AutoOrgLangGraphEngine(bundle, _config(tmp_path), actor_store=store)
    third.submit_external("corr2", "Client", "OrderActor", "PayOrder",
                          {"order_id": "key2", "amount_usd": 7}, envelope_id="in2")
    third.close()
    assert second.recover_stale_distributed_outboxes(0) == 1
    assert [r["key"] for r in seen] == ["key2"]
    assert store.load_one("OrderActor", "key2").state.fields["paid"]


def test_deliverer_that_lost_its_lease_neither_resumes_nor_acknowledges_the_batch(tmp_path):
    bundle = _approval_bundle()
    store = InMemoryActorStateStore()
    first = AutoOrgLangGraphEngine(bundle, _config(tmp_path), actor_store=store)
    assert "__interrupt__" in first.submit_external("corr", "Client", "OrderActor", "PayOrder",
                                                    {"order_id": "key", "amount_usd": 7}, envelope_id="in")
    batch_id = store.load_one("OrderActor", "key").pending_batches[0]["batch_id"]
    # The first deliverer's lease lapses and another deliverer takes the batch over.
    store.release_batch_claim("OrderActor", "key", batch_id, first.outbox_lease_owner)
    assert store.try_claim_batch("OrderActor", "key", batch_id, "replacement", 60)

    first.resume_role_task("corr", {"response": {"approved": True}})
    kinds = [e["eventKind"] for e in first.flight_log]
    assert "ROLE_TASK_ABANDONED" in kinds and "ROLE_TASK_RESPONDED" not in kinds
    assert not store.load_one("OrderActor", "key").state.fields.get("paid")
    assert [b["batch_id"] for b in store.load_one("OrderActor", "key").pending_batches] == [batch_id]
    assert not store.try_claim_batch("OrderActor", "key", batch_id, "third", 60)
    assert first.pending_role_task_requests("corr") == []
    first.close()


def test_owner_fenced_acknowledgement_keeps_the_new_holders_lease():
    store = InMemoryActorStateStore()
    batch = materialize_batch("Org", "Worker", "key", OrgEnvelope("in", "corr", "Client", "Worker", "Start", {}),
                              ActorInstanceState({}), [{"kind": "escalate", "role": "R", "reason": "x"}], [],
                              "a" * 64, [], None)
    store.commit("Worker", "key", ActorInstanceState({}), batch)
    assert store.try_claim_batch("Worker", "key", batch["batch_id"], "new-holder", 60)
    assert store.record_batch_failure(
        "Worker", "key", batch["batch_id"], BatchFailure("late", datetime.now(timezone.utc), None), owner="old-holder",
    ) is None
    assert not store.acknowledge("Worker", "key", batch["batch_id"], owner="old-holder")
    assert not store.try_claim_batch("Worker", "key", batch["batch_id"], "third", 60)
    assert [b["batch_id"] for b in store.load_one("Worker", "key").pending_batches] == [batch["batch_id"]]
    assert store.acknowledge("Worker", "key", batch["batch_id"], owner="new-holder")
    assert store.load_one("Worker", "key").pending_batches == []
    assert store.try_claim_batch("Worker", "key", batch["batch_id"], "third", 60)


def test_restart_takes_over_a_gate_parked_by_a_dead_deliverer_once_its_lease_expires(tmp_path):
    import time
    from autoorg.checkpointer import create_checkpointer
    from autoorg_core.actor_store import SqliteActorStateStore
    pytest.importorskip("langgraph.checkpoint.sqlite")
    bundle = _approval_bundle()
    checkpoints = CheckpointerBindingEntry("sqlite", path=str(tmp_path / "checkpoints.db"))
    saver, close_first = create_checkpointer(checkpoints, tmp_path)
    first = AutoOrgLangGraphEngine(bundle, _config(tmp_path), checkpointer=saver,
                                   actor_store=SqliteActorStateStore(tmp_path / "actors.db"))
    first.outbox_lease_sec = 1.0
    assert "__interrupt__" in first.submit_external("corr", "Client", "OrderActor", "PayOrder",
                                                    {"order_id": "key", "amount_usd": 7}, envelope_id="in")
    first._leases._lease_stop.set()  # the deliverer dies without releasing its lease

    seen = []
    saver2, close_second = create_checkpointer(checkpoints, tmp_path)
    store = SqliteActorStateStore(tmp_path / "actors.db")
    second = AutoOrgLangGraphEngine(bundle, _config(tmp_path), checkpointer=saver2, actor_store=store,
                                    role_task_handler=lambda req: (seen.append(req), {"response": {"approved": True}})[1])
    try:
        assert second.recover_pending_outboxes() == 0 and seen == []  # the parked gate's lease is still live
        time.sleep(1.2)
        assert second.recover_pending_outboxes() == 1
        assert [r["key"] for r in seen] == ["key"]
        assert store.load_one("OrderActor", "key").state.fields["paid"]
        assert store.load_one("OrderActor", "key").pending_batches == []
        assert second.pending_role_task_requests("corr") == []
        from autoorg.engine import RoleTaskNotFoundError
        with pytest.raises(RoleTaskNotFoundError):  # the shared checkpoint no longer parks the gate
            first.resume_role_task("corr", {"response": {"approved": True}})
    finally:
        second.close()
        first.close()
        close_second()
        close_first()


def test_fenced_acknowledgement_rejection_marks_handoff_incomplete(tmp_path, monkeypatch):
    store = InMemoryActorStateStore()
    acknowledge = store.acknowledge

    def take_over(actor, key, batch_id, owner):
        # Lose the claim after the final ownership check, before the fenced write.
        store.release_batch_claim(actor, key, batch_id, owner)
        assert store.try_claim_batch(actor, key, batch_id, "replacement", 60)
        return acknowledge(actor, key, batch_id, owner=owner)

    monkeypatch.setattr(store, "acknowledge", take_over)
    with AutoOrgLangGraphEngine(_receiver_bundle(), _config(tmp_path), actor_store=store,
                                tools={"PayoutApi": lambda *args: None}) as engine:
        acknowledged = []
        monkeypatch.setattr(engine.internal_delivery, "mark_acknowledged", acknowledged.append)
        handoff = engine.submit_external_with_handoff(OrgEnvelope(
            "in", "corr", "Client", "OrderActor", "PayOrder", {"order_id": "key", "amount_usd": 3},
        ))
        engine.deliver_pending(handoff)
        assert handoff.incomplete and not acknowledged
        assert any(e["eventKind"] == "OUTBOX_DELIVERY_ABANDONED" for e in engine.flight_log)
        pending = store.load_one("OrderActor", "key").pending_batches
        assert len(pending) == 1
        assert not store.try_claim_batch("OrderActor", "key", pending[0]["batch_id"], "third", 60)


def test_recovered_role_handler_failure_counts_once_before_lease_release(tmp_path):
    store = InMemoryActorStateStore()
    calls = []

    def fail(request):
        calls.append(request)
        raise RuntimeError("approval offline")

    with AutoOrgLangGraphEngine(_approval_bundle(), _config(tmp_path), actor_store=store,
                                role_task_handler=fail) as engine:
        engine.outbox_retry = OutboxRetryPolicy(0.0, 0.0, max_attempts=2)
        engine.submit_external_with_handoff(OrgEnvelope(
            "in", "corr", "Client", "OrderActor", "PayOrder", {"order_id": "key", "amount_usd": 3},
        ))
        # First recovery creates the interrupt. The next one resumes that same parked gate.
        with pytest.raises(RuntimeError, match="approval offline"):
            engine.recover_pending_outboxes()
        pending = store.load_one("OrderActor", "key").pending_batches[0]
        assert pending["attempts"] == 1 and not pending.get("dead")
        assert engine.recover_stale_distributed_outboxes(0) == 0
        dead, = engine.list_dead_outbox_batches()
        assert dead["attempts"] == 2 and dead["lastError"] == "approval offline"
        assert engine.recover_pending_outboxes() == 0
        assert len(calls) == 2
