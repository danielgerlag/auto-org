"""A stateless turn stores nothing, so its side effects must not run again because a receiver is busy."""
from concurrent.futures import ThreadPoolExecutor
import json
from pathlib import Path
import subprocess
import time
from types import SimpleNamespace

import pytest

from autoorg import AgentTurnResult, AutoOrgLangGraphEngine

SOURCE = """
org StatelessDelivery version "1.0.0"
memory AuditLog: log Internal
group Ops { AuditLog: read | append }
msg Start(id: Id)
msg Ask(id: Id)
msg Loop(id: Id)
msg Review(id: Id)
msg Again(id: Id)
msg Twice(id: Id)
msg Check(id: Id)
msg Deliver(id: Id)
msg Direct(id: Id)
irreversible tool Ledger { charge(id: Id) -> Str }
role Owner sla 1h timeout expire
role Lead sla 1h timeout expire
role Clerk sla 1h timeout expire
task Confirm() { prompt "Again?" response { approved: Bool } authorizes when approved }
task Approve() { prompt "Proceed?" response { approved: Bool } authorizes when approved }
actor Source[id: Id] {
  state { n: Int = 0 }
  on s: Start from Client { n = n + 1 emit Check(s.id) -> Relay }
  on a: Ask from Client { n = n + 1 emit Ask(a.id) -> Helper }
  on r: Review from Client { n = n + 1 emit Review(r.id) -> Relay }
  on t: Twice from Client { n = n + 1 emit Twice(t.id) -> Relay emit Direct(t.id) -> Sink }
  on l: Loop from Client | Relay { n = n + 1 emit Loop(l.id) -> Relay }
  on r: Again from Client | Relay { n = n + 1 if n < 4 { emit Again(r.id) -> Relay } }
}
agent Helper {
  model "m" turns 2
  receives Ask
  emits Check -> Relay
  escalates Owner
  "Check."
}
stateless actor Relay {
  memory Ops
  on c: Check from Source | Helper {
    append AuditLog("relayed")
    call Ledger.charge(c.id)
    emit Deliver(c.id) -> Sink
  }
  on r: Review from Source { append AuditLog("relayed") assign Approve() -> {Owner} on_hash r.id }
  on t: Twice from Source { append AuditLog("relayed") assign Approve() -> {Owner, Lead} on_hash t.id }
  on l: Loop from Source { append AuditLog("relayed") emit Loop(l.id) -> Source }
  on r: Again from Source { assign Confirm() -> {Clerk} on_hash r.id }
  on c: Confirm from Clerk { emit Again("k") -> Source }
  on timeout Confirm { emit Again("k") -> Source }
  on a: Approve from Owner | Lead { append AuditLog("answered") }
}
actor Sink[id: Id] {
  state { n: Int = 0 }
  on d: Deliver from Relay { n = n + 1 }
  on d: Direct from Source { n = n + 1 }
}
"""


@pytest.fixture(scope="module")
def bundle(tmp_path_factory):
    root = Path(__file__).resolve().parents[3]
    folder = tmp_path_factory.mktemp("stateless")
    source, output = folder / "stateless.aorg", folder / "stateless.orgir.json"
    source.write_text(SOURCE, encoding="utf-8")
    subprocess.run(["dotnet", "run", "--no-build", "--project", str(root / "src/core/AutoOrg.Cli"),
                    "--", "build", str(source), "-o", str(output)], check=True, timeout=90)
    return json.loads(output.read_bytes())


@pytest.fixture
def start(bundle, tmp_path):
    engines = []

    def create(delivery):
        config = tmp_path / "bindings.toml"
        config.write_text(delivery, encoding="utf-8")
        engine = AutoOrgLangGraphEngine(
            bundle, config, proof_policy="unsafe_unverified", tools={"Ledger": lambda *_: engine.charges.append(1)})
        engine.charges = []
        engine.agent_runner = SimpleNamespace(find_conversation_lock=lambda _: None, run=lambda activation, **_: AgentTurnResult([{
            "envelope_id": f"agt-{activation.envelope_id}", "sender": "Helper", "target": "Relay", "msg_type": "Check",
            "payload": dict(activation.payload)}]))
        engines.append(engine)
        return engine

    yield create
    for engine in engines:
        engine.close()


def _submit(engine, msg_type, envelope_id="start"):
    return engine.submit_external("corr", "Client", "Source", msg_type, {"id": "k"}, envelope_id)


def _audit(engine):
    return [event["detail"] for event in engine.flight_log if event["eventKind"] == "MEMORY_APPEND"]


def _pending(engine):
    return [batch for entry in engine.actor_store.load_all() for batch in entry.pending_batches]


@pytest.mark.parametrize("busy", ["key", "target"])
@pytest.mark.parametrize("msg_type", ["Start", "Ask"], ids=["from an actor", "from an agent"])
def test_a_stateless_turn_waits_for_a_busy_receiver(start, busy, msg_type):
    engine = start("[delivery]\nreceiver_wait_ms = 1\nmax_waiters_per_key = 1\nretry_backoff_ms = [1, 5]\n"
                   "[delivery.targets.Sink]\nmax_concurrency = 1\n")
    flow = engine.internal_delivery
    held = (flow.get_key_lock("Sink:k").acquire_unbounded() if busy == "key"
            else flow.acquire_target_permit_or_defer("Sink", False, False))
    with ThreadPoolExecutor(1) as pool:
        submitted = pool.submit(_submit, engine, msg_type)
        try:
            time.sleep(0.3)
            assert not submitted.done()
            assert (_audit(engine), engine.charges) == (["relayed"], [1])
        finally:
            held.release()
        submitted.result(timeout=10)
    assert flow.wait_for_deferred_deliveries(10)
    assert (_audit(engine), engine.charges, flow.deferred_count) == (["relayed"], [1], 0)
    assert engine.get_actor_state("Sink", "k")["n"] == 1
    assert not _pending(engine)


def test_a_busy_stateless_actor_defers_the_message_before_its_turn(start):
    engine = start("[delivery]\nreceiver_wait_ms = 1\nretry_backoff_ms = [1, 5]\n[delivery.targets.Relay]\nmax_concurrency = 1\n")
    held = engine.internal_delivery.acquire_target_permit_or_defer("Relay", False, False)
    _submit(engine, "Start")
    assert engine.internal_delivery.deferred_count >= 1
    assert _audit(engine) == []
    held.release()
    assert engine.internal_delivery.wait_for_deferred_deliveries(10)
    assert (_audit(engine), engine.charges) == (["relayed"], [1])
    assert not _pending(engine)


def test_a_role_answer_waits_for_the_busy_stateless_actor_that_asked(start):
    engine = start("[delivery]\nreceiver_wait_ms = 1\nretry_backoff_ms = [1, 5]\n[delivery.targets.Relay]\nmax_concurrency = 1\n")
    _submit(engine, "Review")
    held = engine.internal_delivery.acquire_target_permit_or_defer("Relay", False, False)
    with ThreadPoolExecutor(1) as pool:
        answered = pool.submit(engine.resume_role_task, "corr", {"response": {"approved": True}})
        try:
            time.sleep(0.3)
            assert not answered.done()
        finally:
            held.release()
        answered.result(timeout=10)
    assert engine.internal_delivery.wait_for_deferred_deliveries(10)
    assert engine.pending_role_task_requests("corr") == []
    assert _audit(engine) == ["relayed", "answered"]
    assert not _pending(engine)


def test_a_deferred_message_does_not_repeat_questions_that_are_still_open(start):
    engine = start("[delivery]\nreceiver_wait_ms = 1\nretry_backoff_ms = [1, 5]\n[delivery.targets.Sink]\nmax_concurrency = 1\n")
    _submit(engine, "Twice")
    held = engine.internal_delivery.acquire_target_permit_or_defer("Sink", False, False)
    roles = []
    for _ in range(2):
        request, = engine.pending_role_task_requests("corr")
        roles.append(request["role"])
        engine.resume_role_task("corr", {"response": {"approved": True}})
    assert engine.internal_delivery.deferred_count >= 1
    held.release()
    assert engine.internal_delivery.wait_for_deferred_deliveries(10)
    assert sorted(roles) == ["Lead", "Owner"]
    assert engine.pending_role_task_requests("corr") == []
    assert _audit(engine) == ["relayed", "answered", "answered"]
    assert engine.get_actor_state("Sink", "k")["n"] == 1
    assert not _pending(engine)


def test_a_contended_cycle_through_a_stateless_actor_finishes_with_the_smallest_limits(start):
    engine = start("[delivery]\nreceiver_wait_ms = 1\nmax_waiters_per_key = 1\nmax_hops = 6\ninternal_concurrency = 1\n"
                   "retry_concurrency = 1\nretry_backoff_ms = [1, 5]\n"
                   "[delivery.targets.Source]\nmax_concurrency = 1\n[delivery.targets.Relay]\nmax_concurrency = 1\n")
    # A slow commit keeps the actor busy, so its messages really contend.
    commit = engine.actor_store.commit
    engine.actor_store.commit = lambda *args: (time.sleep(0.005), commit(*args))[1]
    runs = 12
    pool = ThreadPoolExecutor(runs)
    try:
        for submitted in [pool.submit(engine.submit_external, f"c{n}", "Client", "Source", "Loop", {"id": "k"}, f"e{n}")
                          for n in range(runs)]:
            submitted.result(timeout=30)
        assert engine.internal_delivery.wait_for_deferred_deliveries(30)
    finally:
        pool.shutdown(wait=False, cancel_futures=True)
    # Hops 0, 2, 4 and 6 reach Source, and 1, 3 and 5 reach Relay.
    assert engine.get_actor_state("Source", "k")["n"] == 4 * runs
    assert len(_audit(engine)) == 3 * runs
    assert not _pending(engine)


@pytest.mark.parametrize("answer", [{"response": {"approved": True}}, {"timed_out": True}])
def test_a_role_answer_starts_a_new_count_of_hops(start, answer):
    # Each round trip takes two hops, so only a new count at every answer gets past the first one.
    engine = start("[delivery]\nmax_hops = 2\n")
    _submit(engine, "Again")
    for _ in range(3):
        engine.resume_role_task("corr", answer)
    assert engine.get_actor_state("Source", "k")["n"] == 4
    assert engine.internal_delivery.max_hops_exceeded_count == 0
    assert engine.pending_role_task_requests("corr") == []
    assert not _pending(engine)
