"""The MAF ToolBudgetTests use the same compiled actor fixture and prices."""
from concurrent.futures import ThreadPoolExecutor
import json
from pathlib import Path
import subprocess
from threading import Event
import time

import pytest

from autoorg import AutoOrgLangGraphEngine
from autoorg_core.budget import ToolBudgetExceededError
from autoorg_core.cluster import ClusterPeer, ForwardedToolBudgetExceededError, OrgClusterRouter
from autoorg_core.ingress import OrgHttpIngressServer
from autoorg_core.ingress_inbox import IngressSubmission
from autoorg_core.kernel import OrgEnvelope
from model_fakes import AgentTurns, activation, foundry_drivers
from autoorg_core.bindings import IngressBindingEntry
from autoorg_core.outbox_retry import BatchChange, OutboxRetryPolicy, OutboxRetryWindowError


@pytest.fixture(scope="module")
def bundles(tmp_path_factory):
    root = Path(__file__).resolve().parents[3]
    src = (root / "tests/fixtures/budget/tool-admission.aorg").read_text()
    folder = tmp_path_factory.mktemp("budget")
    source, output = folder / "tool.aorg", folder / "tool.orgir.json"
    result = {}
    for action in ("halt", "escalate(Ops)"):
        source.write_text(src.replace("on_exceeded: halt", f"on_exceeded: {action}"))
        subprocess.run(["dotnet", "run", "--no-build", "--project", str(root / "src/core/AutoOrg.Cli"),
                        "--", "build", str(source), "-o", str(output)], check=True, timeout=90)
        result[action] = json.loads(output.read_bytes())
    return result


def engine_for(tmp_path, bundles, tool, price=None, action="halt", release="handoff"):
    config = tmp_path / "bindings.toml"
    config.write_text('[actors]\nbackend = "sqlite"\npath = "state.db"\n'
                      f'[ingress]\ninbox = "on"\nlane_release = "{release}"\n'
                      '[models.tiers.tier]\ndeployment = "fake"\n'
                      '[tools.Job]\nbackend = "native"\n'
                      + ("" if price is None else f"cost_usd_per_call = {price}\n"))
    return AutoOrgLangGraphEngine(bundles[action], config, tools={"Job": tool, "Lookup": tool})


def submit(engine, message="Start", key="A", corr="run"):
    engine.submit_external(corr, "Client", "Desk", message, {"id": key}, f"e-{key}")


@pytest.mark.parametrize("price,expected,spent,action", [
    (None, [1], 0.60, "halt"),
    ("0.50", [1, 2], 1.00, "escalate(Ops)"),
    ("1.01", [], 0.00, "escalate(Ops)"),
    ("0.00", [1, 2, 3], 0.00, "halt"),
])
def test_tool_admission_before_dispatch(tmp_path, bundles, price, expected, spent, action):
    calls = []

    def tool(op, ctx, args):
        calls.append(args["index"])
        return "ok"

    with engine_for(tmp_path, bundles, tool, price, action) as engine:
        if len(expected) < 3:
            with pytest.raises(ToolBudgetExceededError, match="Projected USD cost"):
                submit(engine)
        else:
            submit(engine)
        snap = engine.budgets.get_snapshot("run")
        assert (snap.total_usd, snap.reserved_usd, snap.breached) == (spent, 0, len(expected) < 3)
        state = engine.actor_store.load_one("Desk", "A")
        assert state.state.fields["started"] is True
        if snap.breached:
            batch, = state.pending_batches
            assert batch["dead"] and batch.get("delivered_through", 0) == len(expected)
            assert "Projected USD cost" in batch["last_error"]
            assert engine.recover_pending_outboxes() == 0
        else:
            assert not state.pending_batches
        assert engine.escalations == (["Ops:run:BudgetExceeded"] if action == "escalate(Ops)" else [])
    with engine_for(tmp_path, bundles, tool, price, action) as restarted:
        assert restarted.recover_pending_outboxes() == 0
        if snap.breached:
            assert restarted.budgets.get_snapshot("run").total_usd == spent
    assert calls == expected


def test_repeat_denials_keep_every_flight_but_one_escalation_per_correlation(tmp_path, bundles):
    with engine_for(tmp_path, bundles, lambda *_: pytest.fail("denied tool ran"), "1.01", "escalate(Ops)") as engine:
        for key, corr in (("A", "z"), ("B", "a"), ("C", "z")):
            with pytest.raises(ToolBudgetExceededError, match=r"before tool 'Job\."):
                submit(engine, key=key, corr=corr)
        assert engine.escalations == ["Ops:z:BudgetExceeded", "Ops:a:BudgetExceeded"]
        assert [e["correlationId"] for e in engine.flight_log if e["eventKind"] == "BUDGET_EXCEEDED"] == ["z", "a", "z"]


def test_concurrent_keys_share_the_balance_but_correlations_are_independent(tmp_path, bundles):
    started, release = Event(), Event()
    calls = []

    def tool(op, ctx, args):
        calls.append(ctx["caller_key"])
        if ctx["caller_key"] == "A":
            started.set()
            assert release.wait(20)
        return "ok"

    with engine_for(tmp_path, bundles, tool) as engine, ThreadPoolExecutor(max_workers=1) as pool:
        future = pool.submit(submit, engine, "Once")
        try:
            assert started.wait(10)
            assert engine.budgets.get_snapshot("run").reserved_usd == 0.60
            with pytest.raises(ToolBudgetExceededError):
                submit(engine, "Once", "B")
            submit(engine, "Once", "C", "other")
        finally:
            release.set()
        future.result(timeout=10)
        assert calls == ["A", "C"]
        assert engine.budgets.get_snapshot("run").total_usd == 0.60
        assert engine.budgets.get_snapshot("other").total_usd == 0.60


@pytest.mark.usefixtures("retries_without_waiting")
def test_lost_response_cannot_free_or_double_charge_an_effect(tmp_path, bundles):
    keys = []

    def tool(op, ctx, args):
        keys.append(ctx["idempotency_key"])
        if len(keys) == 1:
            raise OSError("lost response")
        return "ok"

    with engine_for(tmp_path, bundles, tool) as engine:
        with pytest.raises(OSError, match="lost response"):
            submit(engine, "Once")
        assert engine.budgets.get_snapshot("run").total_usd == 0.60
        assert engine.recover_pending_outboxes() == 1
        assert len(keys) == 2 and keys[0] == keys[1] and keys[0]
        snap = engine.budgets.get_snapshot("run")
        assert snap.total_usd == 0.60 and not snap.breached


@pytest.mark.parametrize("release,status,outcome", [
    ("handoff", "completed", "committed"),
    ("completed", "failed", "budget_exceeded"),
])
def test_inbox_does_not_report_complete_outputs_after_denial(tmp_path, bundles, release, status, outcome):
    calls = []
    with engine_for(tmp_path, bundles, lambda op, ctx, args: calls.append(args["index"]) or "ok", release=release) as engine:
        inbox = engine.create_ingress_inbox()
        inbox.start()
        try:
            env = OrgEnvelope("e", "run", "Client", "Desk", "Start", {"id": "A"})
            inbox.admit(IngressSubmission(env, "body", "pod"))
            entry = inbox.wait_for_terminal("e", 10)
            assert (entry.status, entry.outcome, entry.outputs_complete) == (status, outcome, False)
            assert calls == [1]
        finally:
            inbox.close()


def test_completed_lane_preserves_forwarded_tool_budget_refusal(tmp_path, bundles):
    calls = []

    def tool(op, ctx, args):
        calls.append(args["index"])
        return "ok"

    # Separate stores ensure only the owner can see the committed batch.
    owner_dir = tmp_path / "owner"
    owner_dir.mkdir()
    with (
        engine_for(owner_dir, bundles, tool) as owner,
        engine_for(tmp_path, bundles, tool, release="completed") as ingress,
        OrgHttpIngressServer(owner, cluster_secret="test-secret", inbox_binding=IngressBindingEntry(inbox="off")) as server,
        ingress.create_ingress_inbox() as inbox,
    ):
        router = OrgClusterRouter("ingress", "http://127.0.0.1:1", cluster_secret="test-secret",
                                  static_peers=[ClusterPeer("owner", server.base_url)])
        ingress.cluster_actor_forwarder = lambda actor, key, env: router.route_or_forward(actor, key, env, "ingress")[0]
        inbox.start()
        env = OrgEnvelope("remote", "run", "Client", "Desk", "Start", {"id": "A"})
        admitted = inbox.admit(IngressSubmission(env, "body", "ingress"))
        entry = inbox.wait_for_terminal(env.envelope_id, 10)
        assert (entry.status, entry.outcome, entry.outputs_complete) == ("failed", "budget_exceeded", False)
        assert inbox.receipt(entry, admitted.receipt_id)["outputsComplete"] is False
        assert inbox.terminal_status_code(entry) == 422
        assert entry.attempts == 1 and calls == [1]
        assert ingress.actor_store.load_one("Desk", "A") is None
        stored = owner.actor_store.load_one("Desk", "A")
        assert stored.state.fields["started"] is True
        batch, = stored.pending_batches
        assert batch["dead"] and batch["delivered_through"] == 1


@pytest.mark.parametrize("dead", [False, True])
@pytest.mark.usefixtures("retries_without_waiting")
def test_finalize_tool_history_requires_drained_outboxes_including_dead_letters(tmp_path, bundles, dead):
    calls = []

    def tool(op, ctx, args):
        calls.append((ctx["correlation_id"], ctx["idempotency_key"]))
        if len(calls) == 1:
            raise RuntimeError("lost response")
        return "ok"

    with engine_for(tmp_path, bundles, tool) as engine:
        engine.outbox_retry = OutboxRetryPolicy(0.0, 0.0, max_attempts=1 if dead else 2)
        with pytest.raises(RuntimeError, match="lost response"):
            submit(engine, "Once")
        batch, = engine.actor_store.load_one("Desk", "A").pending_batches
        assert bool(batch.get("dead")) is dead
        assert not engine.try_finalize_tool_history("run")

        # Acknowledgement retains replay knowledge until the host explicitly retires the ID.
        submit(engine, "Once", key="B", corr="done")
        assert engine.budgets.tool_history_stats().replay_keys == 2
        assert engine.try_finalize_tool_history("done")
        assert engine.budgets.tool_history_stats().replay_keys == 1
        with pytest.raises(RuntimeError, match="finalized"):
            submit(engine, "Read", key="C", corr="done")
        assert len(calls) == 2 and engine.actor_store.load_one("Desk", "C") is None
        assert engine.budgets.get_snapshot("done").total_usd == 0.60

        if dead:
            assert engine.requeue_dead_outbox_batch(batch["batch_id"]).change is BatchChange.DONE
            assert not engine.try_finalize_tool_history("run")
        assert engine.recover_pending_outboxes() == 1
        assert len(calls) == 3 and calls[0] == calls[2]
        assert engine.budgets.get_snapshot("run").total_usd == 0.60
        assert engine.try_finalize_tool_history("run")
        stats = engine.budgets.tool_history_stats()
        assert stats.finalized_correlations == 2 and stats.replay_keys == 0


def test_precommit_budget_denial_rolls_back_turn(tmp_path, bundles):
    calls = []
    with engine_for(tmp_path, bundles, lambda op, ctx, args: calls.append(args["index"]) or "ok") as engine:
        with pytest.raises(ToolBudgetExceededError):
            submit(engine, "Read")
        assert calls == [1]
        assert engine.budgets.get_snapshot("run").total_usd == 0.60
        assert engine.actor_store.load_one("Desk", "A") is None


def test_agent_tool_budget_is_checked_before_dispatch(tmp_path, bundles):
    from types import SimpleNamespace

    def create(**kwargs):
        functions = []
        if kwargs["messages"][-1]["role"] != "tool":
            for n in (1, 2):
                fn = SimpleNamespace(name="Lookup_read", arguments=json.dumps({"index": n}))
                functions.append(SimpleNamespace(id=str(n), function=fn))
        message = SimpleNamespace(content="done", tool_calls=functions)
        return SimpleNamespace(choices=[SimpleNamespace(message=message)], usage=None)

    agent = {"name": "Reader", "modelTier": "tier", "maxTurns": 3, "directive": "test",
             "emits": [], "tools": [{"toolName": "Lookup"}], "escalatesToRole": "Ops"}
    calls = []
    with engine_for(tmp_path, bundles, lambda op, ctx, args: calls.append(args["index"]) or "ok",
                    action="escalate(Ops)") as engine:
        engine.model_drivers["foundry"].turn_client = SimpleNamespace(chat=SimpleNamespace(completions=SimpleNamespace(create=create)))
        engine.agent_runner.run(activation(engine.bundle, agent, {"id": "A"}, corr="run", msg="Read"))
        assert calls == [1]
        assert engine.escalations == ["Ops:run:BudgetExceeded"]
        assert engine.budgets.get_snapshot("run").total_usd == 0.60


def test_settlement_observes_latency_even_with_zero_tokens():
    from types import SimpleNamespace

    now = 0.0

    def create(**kwargs):
        nonlocal now
        now = 2.0
        return SimpleNamespace(choices=[SimpleNamespace(message=SimpleNamespace(content="done", tool_calls=[]))], usage=None)

    agent = {"name": "Writer", "modelTier": "tier", "maxTurns": 3, "directive": "test", "emits": []}
    bundle = {"ir": {"messages": [], "budgetDecls": [{"name": "Cap", "maxLatencyMs": 1000,
                                                       "onExceededAction": "escalate", "escalateRole": "Ops"}]}}
    client = SimpleNamespace(chat=SimpleNamespace(completions=SimpleNamespace(create=create)))
    turns = AgentTurns(bundle, foundry_drivers(client))
    turns.budget.tracker._clock = lambda: now
    turns.run(agent, {}, corr="run")
    assert turns.escalations == ["Ops:run:BudgetExceeded"]
    assert [f[2] for f in turns.flights] == ["BUDGET_EXCEEDED", "AGENT_RUN"]
    spent = turns.budget.tracker.peek_snapshot("run")
    assert spent.total_tokens == spent.total_usd == spent.reserved_usd == 0


def test_create_file_over_budget_escalates():
    from types import SimpleNamespace

    def create(**kwargs):
        if kwargs["messages"][-1]["role"] == "tool":
            results.append(kwargs["messages"][-1]["content"])
            return SimpleNamespace(choices=[SimpleNamespace(message=SimpleNamespace(content="done", tool_calls=[]))], usage=None)
        call = SimpleNamespace(id="1", function=SimpleNamespace(
            name="create_file", arguments=json.dumps({"filename": "a.txt", "media_type": "text/plain", "content": "a"})))
        return SimpleNamespace(choices=[SimpleNamespace(message=SimpleNamespace(content="", tool_calls=[call]))],
                               usage=SimpleNamespace(prompt_tokens=20, completion_tokens=0))

    results = []
    agent = {"name": "Writer", "modelTier": "tier", "maxTurns": 3, "directive": "test",
             "emits": [{"msgType": "Report", "targets": ["Sink"]}], "escalatesToRole": "Lead"}
    bundle = {"ir": {"messages": [{"name": "Report", "fields": [{"name": "file", "typeName": "File"}]}],
                     "budgetDecls": [{"name": "Cap", "maxTokensPerCorrelation": 10, "onExceededAction": "escalate", "escalateRole": "Ops"}]}}
    client = SimpleNamespace(chat=SimpleNamespace(completions=SimpleNamespace(create=create)))
    turns = AgentTurns(bundle, foundry_drivers(client))
    turns.run(agent, {}, corr="run")
    assert results == ["BUDGET_EXCEEDED: Tokens 20 exceeded max_tokens_per_correlation 10"]
    assert turns.escalations == ["Ops:run:BudgetExceeded", "Lead:run:AgentDidNotEmit"]


def test_null_cursor_restores_no_tool_charges(tmp_path, bundles):
    calls = []

    def tool(op, ctx, args):
        calls.append(args["index"])
        return "ok"

    with engine_for(tmp_path, bundles, tool) as engine:
        engine.submit_external_with_handoff(OrgEnvelope("e", "run", "Client", "Desk", "Start", {"id": "A"}))

        def null_cursor(entry):
            entry.pending_batches[0]["delivered_through"] = None
            return entry

        engine.actor_store._mutate("Desk", "A", null_cursor)

    with engine_for(tmp_path, bundles, tool) as restarted:
        assert restarted.budgets.get_snapshot("run").total_usd == 0
        restarted.recover_pending_outboxes()
        assert calls == [1]
        assert restarted.budgets.get_snapshot("run").total_usd == 0.60


@pytest.fixture(scope="module")
def mixed_effects(tmp_path_factory):
    root = Path(__file__).resolve().parents[3]
    folder = tmp_path_factory.mktemp("budget-prefix")
    source, output = folder / "mixed.aorg", folder / "mixed.orgir.json"
    source.write_text("""
org MixedBudget version "1.0.0"
msg Ask(id: Id)
msg DoubleCheck(id: Id)
msg Send(id: Id)
msg Forwarded(id: Id)
msg ViaWorker(id: Id)
msg ViaReview(id: Id)
msg Review(id: Id)
msg Proceed(id: Id)
msg Check(id: Id)
msg Once(id: Id)
role Ops sla 1h timeout expire
task Approve() { prompt "Proceed?" response { approved: Bool } authorizes when approved }
task First() { prompt "Review?" response { approved: Bool } authorizes when approved }
budget Cap { max_usd_per_correlation: 1.00 on_exceeded: halt }
irreversible tool Job { run(index: Int) -> Str cost_usd: 0.60 }
readonly tool Lookup { read(index: Int) -> Str cost_usd: 0.60 }
actor Desk[id: Id] {
  state { started = false }
  on d: DoubleCheck from Client { assign First() -> {Ops} on_hash id }
  on f: First from Ops { require f.approved assign Approve() -> {Ops} on_hash id }
  on a: Ask from Client {
    started = true
    call Job.run(1)
    assign Approve() -> {Ops} on_hash id
    call Job.run(2)
  }
  on r: Approve from Ops { require r.approved started = true }
  on s: Send from Client {
    started = true
    call Job.run(1)
    emit Forwarded(id) -> Receiver
  }
  on w: ViaWorker from Client {
    started = true
    call Job.run(1)
    emit Check(id) -> Worker
    call Job.run(2)
  }
  on w: ViaReview from Client {
    started = true
    call Job.run(1)
    emit Review(id) -> Worker
    emit Proceed(id) -> Worker
    call Job.run(2)
  }
  on o: Once from Client { started = true call Job.run(3) }
}
stateless actor Worker {
  on c: Check from Desk { assign Approve() -> {Ops} on_hash c.id }
  on v: Review from Desk { assign First() -> {Ops} on_hash v.id }
  on p: Proceed from Desk { require true }
  on r: First from Ops { assign Approve() -> {Ops} on_hash r.hash }
  on timeout late: First { assign Approve() -> {Ops} on_hash late.hash }
  on r: Approve from Ops { require r.approved }
}
actor Receiver[id: Id] {
  state { received = false }
  on f: Forwarded from Desk { call Lookup.read(2) received = true }
}
""")
    subprocess.run(["dotnet", "run", "--no-build", "--project", str(root / "src/core/AutoOrg.Cli"),
                    "--", "build", str(source), "-o", str(output)], check=True, timeout=90)
    return {"halt": json.loads(output.read_bytes())}


@pytest.mark.parametrize("message,pending_kind,forward", [
    ("Ask", "assign_role_task", False), ("Send", "emit", False), ("Send", "emit", True),
])
def test_restart_remembers_paid_prefix_before_pending_approval_or_failed_emit(
        tmp_path, mixed_effects, message, pending_kind, forward):
    calls = []

    def tool(op, ctx, args):
        calls.append(args["index"])
        return "ok"

    def refuse_receiver(actor, key, envelope):
        if actor == "Receiver":
            raise ForwardedToolBudgetExceededError("owner refused lookup")
        return False

    with engine_for(tmp_path, mixed_effects, tool) as engine:
        if forward:
            engine.cluster_actor_forwarder = refuse_receiver
        with pytest.raises(ForwardedToolBudgetExceededError if forward else ToolBudgetExceededError):
            submit(engine, message)
        batch, = engine.actor_store.load_one("Desk", "A").pending_batches
        assert batch["dead"] and batch["attempts"] == 1
        assert batch.get("delivered_through", 0) == 1
        assert batch["effects"][1]["kind"] == pending_kind
        assert engine.actor_store.load_one("Receiver", "A") is None
    with engine_for(tmp_path, mixed_effects, tool) as restarted:
        assert restarted.budgets.get_snapshot("run").total_usd == 0.60
        with pytest.raises(ToolBudgetExceededError):
            submit(restarted, "Once", "B")
    assert calls == [1]


@pytest.mark.parametrize("mode", ["fresh", "recovery", "deferred", "restart"])
@pytest.mark.usefixtures("retries_without_waiting")
def test_retry_keeps_the_successful_prefix_after_an_ambiguous_second_call(tmp_path, bundles, mode):
    """Same fixture, failure point and trace as ToolBudgetTests.CompletedPrefixSurvivesAdapterFailure."""
    calls = []
    applied = {}

    def tool(op, ctx, args):
        key, index = ctx["idempotency_key"], args["index"]
        calls.append((index, key))
        assert applied.setdefault(key, index) == index
        if len(calls) == 2:
            raise OSError("second reply lost")
        return "ok"

    def recover(engine):
        assert engine.recover_pending_outboxes() == 3
        assert not engine.actor_store.load_one("Desk", "A").pending_batches
        assert [i for i, _ in calls] == [1, 2, 2, 3]
        assert calls[1] == calls[2]
        assert list(applied.values()) == [1, 2, 3]
        snap = engine.budgets.get_snapshot("run")
        assert (snap.total_usd, snap.reserved_usd, snap.breached) == (0.75, 0, False)

    with engine_for(tmp_path, bundles, tool, "0.25") as engine:
        envelope = OrgEnvelope("e-A", "run", "Client", "Desk", "Start", {"id": "A"})
        handoff = engine.submit_external_with_handoff(envelope)
        with pytest.raises(OSError, match="second reply lost"):
            if mode == "recovery":
                engine.recover_pending_outboxes()
            elif mode == "deferred":
                engine._deliveries.retry("Desk", "A", handoff.pending[0][2]["batch_id"], "run")
            else:
                engine.deliver_pending(handoff)
        batch, = engine.actor_store.load_one("Desk", "A").pending_batches
        assert (batch.get("delivered_through"), batch["attempts"], batch.get("dead", False)) == (1, 1, False)
        assert engine.submit_external_with_handoff(envelope).incomplete
        assert engine.budgets.get_snapshot("run").total_usd == 0.50
        if mode != "restart":
            recover(engine)
            return
    with engine_for(tmp_path, bundles, tool, "0.25") as restarted:
        # Restore the confirmed prefix only. The ambiguous call is reserved again with the same key.
        assert restarted.budgets.get_snapshot("run").total_usd == 0.25
        recover(restarted)


@pytest.mark.parametrize("message,kind", [("Ask", "assign_role_task"), ("Send", "emit")])
def test_adapter_failure_does_not_checkpoint_past_pending_work(tmp_path, mixed_effects, message, kind):
    def tool(op, ctx, args):
        if args["index"] == 2:
            raise OSError("offline")
        return "ok"

    with engine_for(tmp_path, mixed_effects, tool, "0.25") as engine:
        with pytest.raises(OSError, match="offline"):
            submit(engine, message)
        batch, = engine.actor_store.load_one("Desk", "A").pending_batches
        assert batch["attempts"] == 1 and not batch.get("dead")
        assert batch["delivered_through"] == 1
        assert batch["effects"][1]["kind"] == kind


@pytest.mark.parametrize("takeover", [False, True])
def test_checkpoint_failure_preserves_original_error_and_successor(tmp_path, bundles, monkeypatch, takeover):
    def tool(op, ctx, args):
        if args["index"] == 2:
            raise OSError("adapter offline")
        return "ok"

    with engine_for(tmp_path, bundles, tool, "0.25") as engine:
        store = engine.actor_store
        def checkpoint(actor, key, batch_id, owner, cursor):
            assert cursor == 1
            if not takeover:
                raise RuntimeError("checkpoint unavailable")
            store.release_batch_claim(actor, key, batch_id, owner)
            assert store.try_claim_batch(actor, key, batch_id, "successor", 60)
            return False

        monkeypatch.setattr(store, "try_checkpoint_batch", checkpoint)
        with pytest.raises(OSError, match="adapter offline"):
            submit(engine)
        batch, = store.load_one("Desk", "A").pending_batches
        assert not batch.get("delivered_through")
        if takeover:
            assert not batch.get("attempts")
            assert not store.try_claim_batch("Desk", "A", batch["batch_id"], "third", 60)
        else:
            assert batch["attempts"] == 1 and "adapter offline" in batch["last_error"]


@pytest.mark.parametrize("failed_call", [1, 2])
def test_late_failure_cannot_write_to_same_engine_successor(tmp_path, bundles, failed_call):
    entered, finish = Event(), Event()
    error = OSError("late adapter failure")
    calls = []

    def tool(op, ctx, args):
        calls.append(args["index"])
        if args["index"] == failed_call:
            entered.set()
            assert finish.wait(15)
            raise error
        return "ok"

    with engine_for(tmp_path, bundles, tool, "0.25") as engine, ThreadPoolExecutor(max_workers=1) as pool:
        store, leases = engine.actor_store, engine._leases
        delivery = pool.submit(submit, engine)
        try:
            assert entered.wait(10)
            batch, = store.load_one("Desk", "A").pending_batches
            ids = ("Desk", "A", batch["batch_id"])
            original = leases._lookup(*ids)
            assert original is not None and original.thread_id != "successor"
            # Force a takeover and let verification retire the old acquisition while its adapter waits.
            store.release_batch_claim(*ids, leases.owner)
            assert store.try_claim_batch(*ids, "interim", 60)
            assert not leases.owns(*ids, "run", original.thread_id, verify=True)
            assert leases._lookup(*ids) is None
            store.release_batch_claim(*ids, "interim")

            # A fresh delivery thread in this engine reuses the very same store owner.
            assert leases.try_acquire("Desk", "A", batch, "successor")
            successor = leases._lookup(*ids)
            assert successor is not None and successor is not original
            assert successor.owner == original.owner
        finally:
            finish.set()
        with pytest.raises(OSError, match="late adapter failure") as raised:
            delivery.result(timeout=10)
        assert raised.value is error
        assert calls == list(range(1, failed_call + 1))
        assert leases._lookup(*ids) is successor
        assert leases.owns(*ids, "run", "successor")
        assert store._is_batch_claimed_by(*ids, leases.owner)
        current, = store.load_one("Desk", "A").pending_batches
        assert (current.get("delivered_through") or 0, current.get("attempts") or 0) == (0, 0)
        assert not current.get("last_error") and not current.get("dead")


@pytest.mark.parametrize("mode", ["fresh", "recovery"])
@pytest.mark.parametrize("fails", [True, False])
def test_retired_approval_handler_cannot_release_or_resume_same_parked_thread(tmp_path, mixed_effects, mode, fails):
    with engine_for(tmp_path, mixed_effects, lambda *args: "ok", "0.25") as engine:
        leases = engine._leases
        if mode == "recovery":
            submit(engine, "Ask")
            parked, = engine.pending_role_task_requests("run")
            leases.release("Desk", "A", parked["batch_id"])
        successor = gate = None

        def late_handler(request):
            nonlocal successor, gate
            gate = request
            ids = ("Desk", "A", gate["batch_id"])
            original = leases._lookup(*ids)
            assert original is not None
            # Retire and recover the same parked gate before the handler returns.
            leases.release(*ids)
            engine.role_task_handler = None
            assert engine.recover_pending_outboxes() == 0
            successor = leases._lookup(*ids)
            assert successor is not None and successor is not original
            assert successor.thread_id == original.thread_id
            if fails:
                raise OSError("late handler failure")
            return {"response": {"approved": True}, "principal": "old"}

        def deliver():
            if mode == "fresh":
                submit(engine, "Ask")
            else:
                assert engine.recover_pending_outboxes() == 0

        engine.role_task_handler = late_handler
        if fails:
            with pytest.raises(OSError, match="late handler failure"):
                deliver()
        else:
            deliver()
        assert gate is not None
        ids = ("Desk", "A", gate["batch_id"])
        assert leases._lookup(*ids) is successor
        assert engine.pending_role_task_requests("run") == [gate]
        batch, = engine.actor_store.load_one("Desk", "A").pending_batches
        assert not batch.get("attempts")
        engine.resume_role_task("run", {"response": {"approved": True}, "principal": "new"})
        assert engine.actor_store.load_one("Desk", "A").pending_batches == []


@pytest.mark.parametrize("mode", ["fresh", "recovery"])
def test_late_handler_cannot_release_follow_up_batch_on_same_thread(tmp_path, mixed_effects, mode):
    entered, finish = Event(), Event()

    def late_handler(request):
        entered.set()
        assert finish.wait(15)
        raise OSError("late handler failure")

    with engine_for(tmp_path, mixed_effects, lambda *args: "ok") as engine, ThreadPoolExecutor(max_workers=1) as pool:
        leases, store = engine._leases, engine.actor_store
        if mode == "recovery":
            submit(engine, "DoubleCheck")
            parked, = engine.pending_role_task_requests("run")
            leases.release("Desk", "A", parked["batch_id"])
        engine.role_task_handler = late_handler
        delivery = (pool.submit(submit, engine, "DoubleCheck") if mode == "fresh"
                    else pool.submit(engine.recover_pending_outboxes))
        try:
            assert entered.wait(10)
            first, = engine.pending_role_task_requests("run")
            assert first["task"] == "First"
            first_ids = ("Desk", "A", first["batch_id"])
            original = leases._lookup(*first_ids)
            leases.release(*first_ids)

            # A successor recovers the first gate and approves it while the old handler is blocked.
            engine.role_task_handler = None
            assert engine.recover_pending_outboxes() == 0
            engine.resume_role_task("run", {"response": {"approved": True}, "principal": "reviewer"})
            second, = engine.pending_role_task_requests("run")
            assert second["task"] == "Approve" and second["batch_id"] != first["batch_id"]
            batch, = store.load_one("Desk", "A").pending_batches
            assert batch["batch_id"] == second["batch_id"] and leases._lookup(*first_ids) is None
            second_ids = ("Desk", "A", second["batch_id"])
            successor = leases._lookup(*second_ids)
            assert successor.thread_id == original.thread_id
        finally:
            finish.set()

        with pytest.raises(OSError, match="late handler failure"):
            delivery.result(timeout=10)
        assert leases._lookup(*second_ids) is successor
        assert not store.try_claim_batch(*second_ids, "competitor", 60)
        engine.resume_role_task("run", {"response": {"approved": True}, "principal": "lead"})
        assert engine.pending_role_task_requests("run") == []
        assert store.load_one("Desk", "A").pending_batches == []
        assert store.load_one("Desk", "A").state.fields["started"]


@pytest.mark.usefixtures("retries_without_waiting")
def test_restart_replays_transient_approval_before_failed_tool(tmp_path, mixed_effects):
    calls = []

    def tool(op, ctx, args):
        calls.append(args["index"])
        if len(calls) == 2:
            raise OSError("lost reply after transient gate")
        return "ok"

    with engine_for(tmp_path, mixed_effects, tool, "0.25") as engine:
        with pytest.raises(OSError, match="lost reply"):
            submit(engine, "ViaWorker")
        batch, = engine.actor_store.load_one("Desk", "A").pending_batches
        assert batch["delivered_through"] == 1
        assert batch["effects"][1]["kind"] == "emit"

    with engine_for(tmp_path, mixed_effects, tool, "0.25") as restarted:
        assert restarted.recover_pending_outboxes() == 0
        gate, = restarted.pending_role_task_requests("run")
        assert gate["actor"] == "Worker"
        assert not any(key.startswith("__") for key in gate)
        restarted.resume_role_task("run", {"response": {"approved": True}, "principal": "lead"})
        assert restarted.actor_store.load_one("Desk", "A").pending_batches == []
        assert calls == [1, 2, 2]


def test_an_answer_is_accepted_while_the_batch_waits_for_its_next_attempt(tmp_path, mixed_effects):
    def refuse(_):
        raise OSError("approvals down")

    calls = []
    with engine_for(tmp_path, mixed_effects, lambda op, ctx, args: calls.append(args["index"]) or "ok", "0.25") as engine:
        engine.role_task_handler = refuse
        with pytest.raises(OSError, match="approvals down"):
            submit(engine, "ViaWorker")
        engine.outbox_retry = OutboxRetryPolicy(3600.0, 3600.0)
        with pytest.raises(OSError, match="approvals down"):
            time.sleep(1.1)
            engine.recover_pending_outboxes()
        assert engine.recover_pending_outboxes() == 0
        engine.role_task_handler = None
        engine.resume_role_task("run", {"response": {"approved": True}, "principal": "lead"})
        assert not engine.actor_store.load_one("Desk", "A").pending_batches
        assert 2 in calls


@pytest.mark.parametrize("restarted", [False, True])
@pytest.mark.usefixtures("retries_without_waiting")
def test_a_failed_approval_handler_is_recorded_for_the_effect_that_asked(tmp_path, mixed_effects, restarted):
    """Otherwise storing the progress before it would make the failure look like that of an effect that got through."""
    def refuse(_):
        raise OSError("approvals down")

    def start():
        engine = engine_for(tmp_path, mixed_effects, lambda *_: "ok", "0.25")
        engine.role_task_handler = refuse
        return engine

    engine = start()
    try:
        with pytest.raises(OSError, match="approvals down"):
            submit(engine, "ViaWorker")
        batch, = engine.actor_store.load_one("Desk", "A").pending_batches
        assert (batch["attempts"], batch["failed_effect"]) == (1, 1)
        if restarted:  # The graph thread that is parked on the question is gone.
            engine.close()
            engine = start()
        with pytest.raises(OSError, match="approvals down"):
            engine.recover_pending_outboxes()
        batch, = engine.actor_store.load_one("Desk", "A").pending_batches
        assert batch["effects"][1]["kind"] == "emit"
        assert (batch["attempts"], batch["failed_effect"]) == (2, 1)
    finally:
        engine.close()


@pytest.mark.usefixtures("retries_without_waiting")
def test_a_role_that_answers_after_the_retry_window_still_finishes_the_batch(tmp_path, mixed_effects):
    calls = []

    def tool(op, ctx, args):
        calls.append(args["index"])
        if len(calls) == 2:
            raise OSError("lost reply")
        return "ok"

    with engine_for(tmp_path, mixed_effects, tool, "0.25") as engine:
        with pytest.raises(OSError, match="lost reply"):
            submit(engine, "ViaWorker")
        engine.recover_pending_outboxes()
        assert calls == [1, 2, 2]
        engine.outbox_retry = OutboxRetryPolicy(0.0, 0.0, window_seconds=0.0)
        engine.resume_role_task("run", {"response": {"approved": True}, "principal": "lead"})
        assert not engine.actor_store.load_one("Desk", "A").pending_batches


@pytest.mark.usefixtures("retries_without_waiting")
def test_a_message_that_waited_for_an_answer_is_not_repeated_after_the_retry_window(tmp_path, mixed_effects, monkeypatch):
    """Its receiver is stateless, so nothing shows whether its tools were called before."""
    calls, turns = [], []

    def tool(op, ctx, args):
        calls.append(args["index"])
        if args["index"] == 2:
            raise OSError("lost reply")
        return "ok"

    def lost(*_):
        raise OSError("store down")

    answer = {"response": {"approved": True}, "principal": "lead"}
    with engine_for(tmp_path, mixed_effects, tool, "0.25") as engine:
        engine.on_actor_turn_executed = lambda corr, actor, key, msg, outcome: turns.append(msg)
        monkeypatch.setattr(engine.actor_store, "try_checkpoint_batch", lost)
        submit(engine, "ViaReview")
        engine.resume_role_task("run", answer)
        with pytest.raises(OSError, match="lost reply"):
            engine.resume_role_task("run", answer)
        assert (calls, turns.count("Proceed")) == ([1, 2], 1)

        engine.recover_pending_outboxes()
        engine.resume_role_task("run", answer)
        engine.outbox_retry = OutboxRetryPolicy(0.0, 0.0, window_seconds=0.0)
        with pytest.raises(OutboxRetryWindowError):
            engine.resume_role_task("run", answer)
        assert (calls, turns.count("Proceed")) == ([1, 2, 1], 1)
        assert engine.list_dead_outbox_batches()[0]["needsConfirmation"]


@pytest.mark.parametrize("timed_out", [False, True])
@pytest.mark.usefixtures("retries_without_waiting")
def test_a_failed_tool_does_not_repeat_the_answered_questions_of_a_stateless_actor(tmp_path, mixed_effects, timed_out):
    calls = []

    def tool(op, ctx, args):
        calls.append(args["index"])
        if len(calls) == 2:
            raise OSError("lost reply after follow-up")
        return "ok"

    answer = {"response": {"approved": True}, "principal": "lead"}
    first = {"timed_out": True} if timed_out else answer
    with engine_for(tmp_path, mixed_effects, tool, "0.25") as engine:
        submit(engine, "ViaReview")
        gate, = engine.pending_role_task_requests("run")
        assert gate["task"] == "First"
        engine.resume_role_task("run", first)
        # The batch's later effects wait for the follow-up too, so their failure can't lose the open question.
        gate, = engine.pending_role_task_requests("run")
        assert gate["task"] == "Approve" and not any(key.startswith("__") for key in gate)
        assert calls == [1]
        with pytest.raises(OSError, match="lost reply after follow-up"):
            engine.resume_role_task("run", answer)
        batch, = engine.actor_store.load_one("Desk", "A").pending_batches
        assert batch["delivered_through"] == 3

    with engine_for(tmp_path, mixed_effects, tool, "0.25") as restarted:
        restarted.recover_pending_outboxes()
        assert restarted.pending_role_task_requests("run") == []
        assert restarted.actor_store.load_one("Desk", "A").pending_batches == []
        assert calls == [1, 2, 2]
