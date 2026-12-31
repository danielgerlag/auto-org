"""What one delivery must keep across retries, nested submissions, reentrant turns, forwards and approvals.

.NET `DeliveryInvariantTests` covers the same scenarios."""
import json
from pathlib import Path
import subprocess
import threading
from types import SimpleNamespace

import pytest

from autoorg import AgentTurnResult, AutoOrgLangGraphEngine
from autoorg_core.actor_store import InMemoryActorStateStore
from autoorg_core.ingress_inbox import InboxOutcome
from autoorg_core.kernel import OrgEnvelope
from autoorg_core.outbox_retry import BatchChange, OutboxRetryPolicy

SOURCE = """
org DeliveryInvariants version "1.0.0"
msg Start(id: Id)
msg Nested(id: Id)
msg First(id: Id)
msg Second(id: Id)
msg Ask(id: Id)
msg Reply(id: Id)
msg Slow(id: Id)
msg Fast(id: Id)
msg Done(id: Id)
msg Pass(id: Id)
readonly tool Lookup { peek(id: Id) -> Str }
irreversible tool Ledger { charge(id: Id) -> Str }
role Owner sla 1h timeout expire
task Approve(id: Id) { prompt "Approve?" response { approved: Bool } authorizes when approved }
actor Source[id: Id] {
  state { n: Int = 0 }
  on s: Start from Client {
    n = n + 1
    emit First(s.id) -> Sink
    call Ledger.charge(s.id)
    emit Ask(s.id) -> Helper
    emit Second(s.id) -> Sink
  }
  on s: Nested from Client { n = n + 1 emit First(s.id) -> Sink }
}
agent Helper {
  model "m" turns 2
  receives Ask
  emits Reply -> Sink
  escalates Owner
  "Reply."
}
actor Sink[id: Id] {
  state { n: Int = 0 }
  on m: First from Source { n = n + 1 emit Done(m.id) -> External }
  on m: Second from Source { n = n + 1 }
  on m: Reply from Helper { n = n + 1 }
}
actor Approval[id: Id] {
  state { expired: Bool = false }
  on s: Start from Client { assign Approve(s.id) -> {Owner} on_hash s.id emit Ask(s.id) -> Reporter }
  on a: Approve from Owner { require a.approved emit Done(id) -> External }
  on timeout Approve { expired = true emit Done(id) -> External }
}
agent Reporter {
  model "m" turns 2
  receives Ask
  emits Done -> External
  escalates Owner
  "Report."
}
reentrant actor Inspector[id: Id] {
  state { n: Int = 0 tags: Set<Str> = {} }
  on s: Slow from Client {
    tags += "slow"
    let seen = call Lookup.peek(s.id)
    n = n + 1
  }
  on f: Fast from Client { n = n + 10 tags += "fast" }
}
actor Waiting[id: Id] {
  state { open: Bool = false }
  on a: Ask from Client { stash_until open emit Ask(a.id) -> Reporter }
  on s: Start from Client { open = true }
}
actor Ping[id: Id] {
  state { n: Int = 0 }
  on s: Start from Client { n = n + 1 emit Ask(s.id) -> Echo }
  on r: Reply from Echo { n = n + 1 emit Ask(r.id) -> Echo }
}
agent Echo {
  model "m" turns 2
  receives Ask
  emits Reply -> Ping
  escalates Owner
  "Echo."
}
actor Entry[id: Id] {
  state { n: Int = 0 }
  on s: Start from Client { n = n + 1 emit Pass(s.id) -> Relay }
}
agent Relay {
  model "m" turns 2
  receives Pass
  emits Pass -> Mirror
  emits Done -> External
  escalates Owner
  "Pass it on."
}
agent Mirror {
  model "m" turns 2
  receives Pass
  emits Pass -> Relay
  emits Done -> External
  escalates Owner
  "Pass it back."
}
"""


@pytest.fixture(scope="module")
def bundle(tmp_path_factory):
    root = Path(__file__).resolve().parents[3]
    folder = tmp_path_factory.mktemp("delivery")
    source, output = folder / "delivery.aorg", folder / "delivery.orgir.json"
    source.write_text(SOURCE, encoding="utf-8")
    subprocess.run(["dotnet", "run", "--no-build", "--project", str(root / "src/core/AutoOrg.Cli"),
                    "--", "build", str(source), "-o", str(output)], check=True, timeout=90)
    return json.loads(output.read_bytes())


_ANSWERS = {"Helper": [("Reply", "Sink")], "Reporter": [("Done", "External")], "Echo": [("Reply", "Ping")],
            "Relay": [("Pass", "Mirror"), ("Done", "External")], "Mirror": [("Pass", "Relay"), ("Done", "External")]}


def _answer(activation, **_):
    return AgentTurnResult([{
        "envelope_id": f"agt-{index}-{activation.envelope_id}", "sender": activation.agent_name, "target": target,
        "msg_type": msg_type, "payload": dict(activation.payload)}
        for index, (msg_type, target) in enumerate(_ANSWERS[activation.agent_name])])


@pytest.fixture
def start(bundle, tmp_path):
    engines = []

    def create(delivery="", *, lookup=lambda *_: "ok", charge=lambda *_: "ok", **options):
        config = tmp_path / f"bindings-{len(engines)}.toml"
        config.write_text(delivery, encoding="utf-8")
        engine = AutoOrgLangGraphEngine(bundle, config, proof_policy="unsafe_unverified",
                                        tools={"Lookup": lookup, "Ledger": charge}, **options)
        engine.agent_runner = SimpleNamespace(run=_answer, find_conversation_lock=lambda _: None)
        engines.append(engine)
        return engine

    yield create
    for engine in engines:
        engine.close()


def _submit(engine, target="Source", msg_type="Start", envelope_id="start", key="k", **options):
    return engine.submit_external("corr", "Client", target, msg_type, {"id": key}, envelope_id, **options)


def _envelope(target="Source", msg_type="Start", root="inbox-root"):
    return OrgEnvelope("start", "corr", "Client", target, msg_type, {"id": "k"}, root)


def _pending(engine):
    return [batch for entry in engine.actor_store.load_all() for batch in entry.pending_batches]


def _kinds(engine):
    return [event["eventKind"] for event in engine.flight_log]


class BatchLog(InMemoryActorStateStore):
    """Writes what happens to the Source actor's batches to a log shared with the turns and tools of the test."""

    def __init__(self):
        super().__init__()
        self.log = []
        self._acknowledging = False

    def _add(self, actor, entry):
        if actor == "Source":
            self.log.append(entry)

    def try_claim_batch(self, actor_name, key, batch_id, owner, lease_sec):
        claimed = super().try_claim_batch(actor_name, key, batch_id, owner, lease_sec)
        self._add(actor_name, "claim" if claimed else "claim refused")
        return claimed

    def try_checkpoint_batch(self, actor_name, key, batch_id, owner, delivered_through):
        stored = super().try_checkpoint_batch(actor_name, key, batch_id, owner, delivered_through)
        self._add(actor_name, f"checkpoint {delivered_through}" if stored else "checkpoint refused")
        return stored

    def acknowledge(self, actor_name, key, batch_id, *, owner=None):
        self._acknowledging = True
        removed = super().acknowledge(actor_name, key, batch_id, owner=owner)
        self._acknowledging = False
        self._add(actor_name, "ack" if removed else "ack refused")
        return removed

    def record_batch_failure(self, actor_name, key, batch_id, *args, **kwargs):
        failed = super().record_batch_failure(actor_name, key, batch_id, *args, **kwargs)
        self._add(actor_name, "failure refused" if failed is None else "dead" if failed.get("dead") else f"failed {failed['attempts']}")
        return failed

    def release_batch_claim(self, actor_name, key, batch_id, owner):
        if not self._acknowledging:
            self._add(actor_name, "release")
        return super().release_batch_claim(actor_name, key, batch_id, owner)


@pytest.fixture
def start_logged(start):
    """Starts an engine whose turns and tool calls go to the store's log, next to its batch operations."""
    def create(store, charge=lambda *_: "ok", **options):
        engine = start(actor_store=store, charge=lambda *args: (store.log.append("charge"), charge(*args))[1], **options)
        engine.on_actor_turn_executed = lambda corr, actor, key, msg, outcome: store.log.append(
            f"{actor}:{msg}" + (" ignored" if outcome == "duplicate" else ""))
        return engine
    return create


def _take_over(store, owner="other"):
    """The lease expires and another deliverer claims the batch."""
    batch, = store.load_one("Source", "k").pending_batches
    store._batch_lease_table()._leases.clear()
    assert InMemoryActorStateStore.try_claim_batch(store, "Source", "k", batch["batch_id"], owner, 60.0)
    return batch["batch_id"]


def test_effects_and_agent_emits_reach_their_receivers_in_order(start_logged):
    store = BatchLog()
    engine = start_logged(store)
    _submit(engine)
    # The agent's reply commits before the batch moves on, so a later failure can't rerun the agent.
    assert store.log == ["Source:Start", "claim", "Sink:First", "charge", "Sink:Reply", "Sink:Second", "claim", "ack"]
    assert not _pending(engine)


def test_deferred_batch_resumes_at_its_cursor_with_the_same_inbox_root(start):
    charges = []
    engine = start("[delivery]\nreceiver_wait_ms = 1\nretry_backoff_ms = [1, 5]\n[delivery.targets.Helper]\nmax_concurrency = 1\n",
                   charge=lambda *_: charges.append(1))
    permit = engine.internal_delivery.acquire_target_permit_or_defer("Helper", False, False)
    handoff = engine.submit_external_with_handoff(_envelope())
    engine.deliver_pending(handoff)
    assert handoff.incomplete
    assert any(e["eventKind"] == "OUTBOX_DEFERRED" and "delivered_through=2" in e["detail"] for e in engine.flight_log)
    permit.release()
    assert engine.internal_delivery.wait_for_deferred_deliveries(timeout_sec=10)

    assert len(charges) == 1
    assert engine.get_actor_state("Sink", "k")["n"] == 3
    assert [o["root_envelope_id"] for o in engine.external_outputs] == ["inbox-root"]
    assert not _pending(engine)


def test_a_tool_can_submit_while_its_batch_holds_the_only_internal_slot(start):
    nested = []

    def charge(*_):
        _submit(engine, msg_type="Nested", envelope_id="nested", key="other")
        # The nested cascade is finished when the call returns, not left for the caller's.
        nested.append((engine.get_actor_state("Sink", "other")["n"], [o["payload"]["id"] for o in engine.external_outputs].count("other")))
        return "ok"

    engine = start("[delivery]\ninternal_concurrency = 1\n", charge=charge)
    submitted = threading.Thread(target=_submit, args=(engine,), daemon=True)
    submitted.start()
    submitted.join(10)
    assert not submitted.is_alive()
    assert nested == [(1, 1)]
    assert engine.get_actor_state("Sink", "k")["n"] == 3
    assert not _pending(engine)


class SharedStore(InMemoryActorStateStore):
    """Makes the engine lock and version every turn, as a shared database does."""
    is_distributed = True

    def __init__(self):
        super().__init__()
        self.open_turns = 0

    def acquire_distributed_lock(self, actor_name, key):
        store = self

        class Turn:
            def __enter__(self):
                store.open_turns += 1

            def __exit__(self, *_):
                store.open_turns -= 1

        return Turn()


def test_a_reentrant_turn_releases_the_shared_store_and_rebases_onto_the_interleaved_commit(start):
    store, entered, release = SharedStore(), threading.Event(), threading.Event()

    def lookup(*_):
        entered.set()
        assert release.wait(10)
        return "ok"

    engine = start(actor_store=store, lookup=lookup)
    slow = threading.Thread(target=_submit, args=(engine, "Inspector", "Slow", "slow"), daemon=True)
    slow.start()
    assert entered.wait(10)
    assert store.open_turns == 0
    _submit(engine, "Inspector", "Fast", "fast")
    release.set()
    slow.join(10)

    saved = store.load_one("Inspector", "k").state
    assert saved.fields["n"] == 11
    assert set(saved.fields["tags"]) == {"fast", "slow"}
    assert saved.processed_envelope_ids == {"fast", "slow"}
    assert store.open_turns == 0


def test_a_failed_precommit_effect_leaves_the_reentrant_actor_free(start):
    def lookup(*_):
        raise OSError("lookup down")

    store = SharedStore()
    engine = start(actor_store=store, lookup=lookup)
    with pytest.raises(OSError, match="lookup down"):
        _submit(engine, "Inspector", "Slow", "slow")
    assert store.open_turns == 0
    _submit(engine, "Inspector", "Fast", "fast")
    assert store.load_one("Inspector", "k").state.processed_envelope_ids == {"fast"}


def test_a_restart_resumes_a_crashed_delivery_at_its_stored_cursor(start, start_logged):
    store = BatchLog()
    start(actor_store=store).submit_external_with_handoff(_envelope())
    # The process died after it stored the first two effects as delivered. Its lease has expired since.
    batch_id = _take_over(store, "crashed")
    assert store.try_checkpoint_batch("Source", "k", batch_id, "crashed", 2)
    store.release_batch_claim("Source", "k", batch_id, "crashed")
    store.log.clear()

    restarted = start_logged(store)
    assert restarted.recover_pending_outboxes() > 0
    assert store.log == ["claim", "Sink:Reply", "Sink:Second", "claim", "ack"]
    assert not _pending(restarted)


def test_a_failed_effect_is_retried_from_its_cursor_then_dead_lettered_and_requeued(start_logged):
    store, down = BatchLog(), True

    def charge(*_):
        if down:
            raise RuntimeError("ledger down")

    engine = start_logged(store, charge)
    engine.outbox_retry = OutboxRetryPolicy(0.0, 0.0, max_attempts=2)
    with pytest.raises(RuntimeError, match="ledger down"):
        _submit(engine)
    assert store.log == ["Source:Start", "claim", "Sink:First", "charge", "checkpoint 1", "failed 1", "release"]

    store.log.clear()
    engine.recover_stale_distributed_outboxes(0)
    assert store.log == ["claim", "charge", "dead"]
    dead, = _pending(engine)
    assert (dead["dead"], dead["delivered_through"]) == (True, 1)

    store.log.clear()
    down = False
    engine.recover_stale_distributed_outboxes(0)
    assert store.log == []
    assert engine.requeue_dead_outbox_batch(dead["batch_id"]).change is BatchChange.DONE
    store.log.clear()
    engine.recover_stale_distributed_outboxes(0)
    assert store.log == ["claim", "charge", "Sink:Reply", "Sink:Second", "claim", "ack"]
    assert engine.get_actor_state("Sink", "k")["n"] == 3
    assert not _pending(engine)


def test_an_interrupted_delivery_is_not_a_failure_and_is_delivered_again(start_logged):
    store, stopping = BatchLog(), True

    def charge(*_):
        if stopping:
            raise KeyboardInterrupt

    engine = start_logged(store, charge)
    with pytest.raises(KeyboardInterrupt):
        _submit(engine)
    assert store.log == ["Source:Start", "claim", "Sink:First", "charge", "release"]
    assert not _pending(engine)[0].get("attempts")

    store.log.clear()
    stopping = False
    engine.recover_stale_distributed_outboxes(0)
    # Delivery is at least once: nothing recorded that the first emit had arrived, so the receiver ignores it.
    assert store.log == ["claim", "Sink:First ignored", "charge", "Sink:Reply", "Sink:Second", "claim", "ack"]
    assert not _pending(engine)


@pytest.mark.parametrize("fails", [False, True])
def test_a_deliverer_that_lost_its_lease_records_nothing(start_logged, fails):
    store, taken = BatchLog(), []

    def charge(*_):
        if not taken:
            taken.append(_take_over(store))
            if fails:
                raise OSError("ledger down")

    engine = start_logged(store, charge)
    if fails:
        with pytest.raises(OSError, match="ledger down"):
            _submit(engine)
        assert store.log == ["Source:Start", "claim", "Sink:First", "charge", "checkpoint refused", "release"]
    else:
        _submit(engine)
        assert store.log == ["Source:Start", "claim", "Sink:First", "charge", "Sink:Reply", "Sink:Second", "claim refused"]
    batch, = store.load_one("Source", "k").pending_batches
    assert not batch.get("attempts") and not batch.get("delivered_through")

    # The new holder still owns the batch. Once it lets go, the batch is delivered.
    engine.recover_stale_distributed_outboxes(0)
    assert store.load_one("Source", "k").pending_batches
    store.release_batch_claim("Source", "k", taken[0], "other")
    engine.recover_stale_distributed_outboxes(0)
    assert not _pending(engine)
    assert engine.get_actor_state("Sink", "k")["n"] == 3


@pytest.mark.parametrize("answer", [{"response": {"approved": True}}, {"timed_out": True}])
def test_outputs_keep_their_root_without_the_original_cascade(start, answer):
    store = InMemoryActorStateStore()
    start(actor_store=store).submit_external_with_handoff(_envelope("Approval"))

    restarted = start(actor_store=store, role_task_handler=lambda _: answer)
    restarted.recover_pending_outboxes()
    assert [(o["sender"], o["root_envelope_id"]) for o in restarted.external_outputs] == [
        ("Reporter", "inbox-root"), ("Approval", "inbox-root")]


def test_a_parked_delivery_is_plain_data_and_finishes_from_its_checkpoint(start):
    engine = start()
    result = _submit(engine, "Approval")
    # Only plain data survives a checkpoint in another process, so a lease or a live handoff must never be in it.
    state = {name: value for name, value in result.items() if name != "__interrupt__"}
    assert json.loads(json.dumps(state)) == state
    assert result["__interrupt__"][0].value["actor"] == "Approval"
    assert len(_pending(engine)) == 1

    engine.resume_role_task("corr", {"response": {"approved": True}})
    assert [o["sender"] for o in engine.external_outputs] == ["Reporter", "Approval"]
    assert not _pending(engine)


def test_the_forwarder_receives_the_delivery_it_continues(start):
    hops = []
    engine = start()

    def forward(actor, key, hop):
        hops.append((hop["msg_type"], hop["hop_count"], hop["inbox_root_envelope_id"], hop["receiver_commit_only"], hop["inbox_root"]))
        return actor == "Sink"

    engine.cluster_actor_forwarder = forward
    handoff = engine.submit_external_with_handoff(_envelope(), hop_count=3)
    engine.deliver_pending(handoff)
    # `Reply` is an agent's message to an actor, which doesn't count as a hop.
    assert hops == [("Start", 3, "inbox-root", True, True), ("First", 4, "inbox-root", True, False),
                    ("Reply", 4, "inbox-root", True, False), ("Second", 4, "inbox-root", True, False)]


def test_a_resumed_cascade_keeps_its_root_but_no_longer_waits_for_owners(start):
    hops = []
    engine = start()
    engine.cluster_actor_forwarder = lambda actor, key, hop: hops.append(
        (hop["msg_type"], hop["await_cascade"], hop["inbox_root_envelope_id"]))
    handoff = engine.submit_external_with_handoff(_envelope("Approval"), await_forwarded_cascade=True)
    engine.deliver_pending(handoff, await_forwarded_cascade=True)
    engine.resume_role_task("corr", {"response": {"approved": True}})
    # The call that waited for the cascade returned when the approval parked it.
    assert hops == [("Start", True, "inbox-root"), ("Approve", False, "inbox-root")]


def test_max_hops_counts_the_actors_emits_in_an_actor_agent_cycle(start):
    engine = start("[delivery]\nmax_hops = 3\n")
    _submit(engine, "Ping")
    assert engine.get_actor_state("Ping", "k")["n"] == 4
    dropped, = [e for e in engine.flight_log if e["eventKind"] == "DELIVERY_MAX_HOPS_EXCEEDED"]
    assert (dropped["principal"], dropped["detail"]) == ("Ping[k]", "dropped emit Ask -> Echo at hop 4 (max_hops=3)")
    assert not _pending(engine)


def _record_agent_turns(engine, limit=10):
    turns = []

    def run(activation, **_):
        # A turn past the limit means that nothing stopped the agents.
        assert len(turns) < limit
        turns.append(activation.agent_name)
        return _answer(activation)

    engine.agent_runner.run = run
    return turns


def _dropped(engine):
    return [f"{e['principal']} {e['detail']}" for e in engine.flight_log if e["eventKind"] == "DELIVERY_MAX_HOPS_EXCEEDED"]


def test_max_hops_stops_agents_that_only_message_each_other(start):
    engine = start("[delivery]\nmax_hops = 2\n")
    turns = _record_agent_turns(engine)
    _submit(engine, "Relay", "Pass")
    assert turns == ["Relay", "Mirror", "Relay"]
    assert _dropped(engine) == ["Agent:Relay dropped emit Pass -> Mirror at hop 3 (max_hops=2)"]
    assert engine.internal_delivery.max_hops_exceeded_count == 1
    # The last turn's other message is still delivered.
    assert sorted(o["sender"] for o in engine.external_outputs) == ["Mirror", "Relay", "Relay"]


def test_a_deferred_delivery_to_an_agent_counts_its_hop_once(start):
    engine = start("[delivery]\nmax_hops = 3\nreceiver_wait_ms = 1\nretry_backoff_ms = [1, 5]\n"
                   "[delivery.targets.Relay]\nmax_concurrency = 1\n")
    turns = _record_agent_turns(engine)
    permit = engine.internal_delivery.acquire_target_permit_or_defer("Relay", False, False)
    _submit(engine, "Entry")
    assert "OUTBOX_DEFERRED" in _kinds(engine)
    permit.release()
    assert engine.internal_delivery.wait_for_deferred_deliveries(timeout_sec=10)
    # The actor's emit is hop 1, and the agents' messages are hops 2 and 3.
    assert turns == ["Relay", "Mirror", "Relay"]
    assert _dropped(engine) == ["Agent:Relay dropped emit Pass -> Mirror at hop 4 (max_hops=3)"]
    assert not _pending(engine)


def test_a_handoff_reports_a_redelivered_agent_message_as_ignored(start):
    engine = start()
    engine.agent_runner.run = lambda *_, **__: AgentTurnResult(outcome=InboxOutcome.DUPLICATE_IGNORED)
    assert engine.submit_external_with_handoff(_envelope("Helper", "Ask")).outcome == InboxOutcome.DUPLICATE_IGNORED


def test_an_agents_messages_keep_the_correlation_of_the_message_that_reached_it(start):
    engine = start()
    engine.submit_external("asked", "Client", "Waiting", "Ask", {"id": "k"}, "ask")
    engine.submit_external("opened", "Client", "Waiting", "Start", {"id": "k"}, "open")
    assert [(o["sender"], o["correlation_id"]) for o in engine.external_outputs] == [("Reporter", "asked")]
