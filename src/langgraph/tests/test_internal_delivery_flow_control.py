"""Unit and load tests for non-blocking, checkpointed outbox delivery flow control (Issue #55)."""
from __future__ import annotations

import concurrent.futures
import json
from pathlib import Path
import subprocess
import threading
import time
import pytest

from autoorg_core.actor_store import InMemoryActorStateStore, PersistedActorEntry, materialize_batch, serialize_actor_entry
from autoorg_core.bindings import OrgBindingsValidationError, parse_bindings
from autoorg_core.internal_delivery import PriorityPermitGate
from autoorg_core.kernel import ActorInstanceState, OrgEnvelope
from autoorg.engine import AutoOrgLangGraphEngine

REPO_ROOT = Path(__file__).resolve().parents[3]
CLI_PROJ = REPO_ROOT / "src" / "core" / "AutoOrg.Cli" / "AutoOrg.Cli.csproj"

FAN_IN_AORG = """
org PyFanInTest version "1.0.0"
  memory AuditLog: log Internal
  group Ops { AuditLog: read | append }
  msg Trigger(src: Id, sink: Id, n: Int)
  msg Deliver(sink: Id, n: Int)
  actor Producer[src: Id] {
    memory Ops
    state { sent: Int = 0 }
    on t: Trigger from Client {
      sent = sent + 1
      append AuditLog("p")
      emit Deliver(t.sink, t.n) -> Sink
    }
  }
  actor Sink[sink: Id] {
    state { count: Int = 0 sum: Int = 0 }
    on d: Deliver from Producer {
      count = count + 1
      sum = sum + d.n
    }
  }
  verify V {
    bounds { Id: {"S1"} max_mailboxes: 4 max_agent_steps: 0 }
    input Client: Trigger -> Producer
    invariant NonNeg: forall s in Sink: s.count >= 0
  }
"""

TWO_CYCLE_FANOUT2_AORG = """
org PyCycleFanOut2 version "1.0.0"
  msg Kick(id: Id, n: Int)
  msg PingMsg(id: Id, n: Int)
  msg PongMsg(id: Id, n: Int)
  actor NodeA[id: Id] {
    state { hits: Int = 0 }
    on k: Kick from Client {
      hits = hits + 1
      emit PongMsg(k.id, k.n) -> NodeB
      emit PongMsg(k.id, k.n + 1) -> NodeB
    }
    on p: PingMsg from NodeB {
      hits = hits + 1
      emit PongMsg(p.id, p.n) -> NodeB
      emit PongMsg(p.id, p.n + 1) -> NodeB
    }
  }
  actor NodeB[id: Id] {
    state { hits: Int = 0 }
    on p: PongMsg from NodeA {
      hits = hits + 1
      emit PingMsg(p.id, p.n) -> NodeA
      emit PingMsg(p.id, p.n + 1) -> NodeA
    }
  }
  verify V {
    bounds { Id: {"K"} max_mailboxes: 4 max_agent_steps: 0 }
    invariant NonNeg: forall a in NodeA: a.hits >= 0
  }
"""


def _compile_bundle(tmp_path: Path, name: str, source: str) -> dict:
    aorg_path = tmp_path / f"{name}.aorg"
    out_path = tmp_path / f"{name}.orgir.json"
    aorg_path.write_text(source, encoding="utf-8")
    res = subprocess.run(
        ["dotnet", "run", "--no-build", "--project", str(CLI_PROJ), "--", "build", str(aorg_path), "-o", str(out_path)],
        capture_output=True, text=True, check=False,
    )
    assert res.returncode == 0, f"compile failed: {res.stdout}\n{res.stderr}"
    return json.loads(out_path.read_text(encoding="utf-8"))


def test_delivery_bindings_validation() -> None:
    parse_bindings({
        "delivery": {
            "receiver_wait_ms": 25,
            "max_waiters_per_key": 4,
            "max_hops": 6,
            "internal_concurrency": 16,
            "retry_concurrency": 8,
            "retry_backoff_ms": [10, 200],
            "targets": {"Sink": {"max_concurrency": 2}},
        }
    })
    with pytest.raises(OrgBindingsValidationError):
        parse_bindings({"delivery": {"receiver_wait_ms": -1}})
    with pytest.raises(OrgBindingsValidationError):
        parse_bindings({"delivery": {"unknown_key": 1}})
    with pytest.raises(OrgBindingsValidationError):
        parse_bindings({"delivery": {"retry_backoff_ms": [200, 10]}})
    with pytest.raises(OrgBindingsValidationError):
        parse_bindings({"delivery": {"targets": {"Sink": {"max_concurrency": -1}}}})


def test_priority_permit_gate_aging_serves_retries_before_fresh() -> None:
    gate = PriorityPermitGate(1)
    held = gate.acquire_unbounded(is_retry=False)
    order: list[str] = []

    def _fresh() -> None:
        p = gate.try_acquire(is_retry=False, wait_ms=5000)
        assert p is not None
        order.append("fresh")
        p.release()

    def _retry() -> None:
        p = gate.try_acquire(is_retry=True, wait_ms=5000)
        assert p is not None
        order.append("retry")
        p.release()

    t_fresh = threading.Thread(target=_fresh)
    t_fresh.start()
    while gate.waiter_count < 1:
        time.sleep(0.005)

    t_retry = threading.Thread(target=_retry)
    t_retry.start()
    while gate.waiter_count < 2:
        time.sleep(0.005)

    held.release()
    t_fresh.join(timeout=5.0)
    t_retry.join(timeout=5.0)
    assert order == ["retry", "fresh"]


def test_lease_fenced_checkpoint_rejects_stale_owner(tmp_path: Path) -> None:
    bundle = _compile_bundle(tmp_path, "fenced", FAN_IN_AORG)
    store = InMemoryActorStateStore()
    state = ActorInstanceState(fields={"sent": 0})
    env = OrgEnvelope("e1", "c1", "Client", "Producer", "Trigger", {"src": "P1", "sink": "HOT", "n": 1})
    batch = materialize_batch(
        bundle["orgName"], "Producer", "P1", env, state,
        [
            {"kind": "append_memory", "memory": "AuditLog", "entry": "p"},
            {"kind": "emit", "target": "Sink", "msg_type": "Deliver", "payload": {"sink": "HOT", "n": 1}},
        ],
        [], bundle["lawSha256"], ["Ops"], "src",
    )
    assert batch is not None
    assert "delivered_through" not in json.dumps(serialize_actor_entry(PersistedActorEntry("Producer", "P1", state, [batch])))

    store.commit("Producer", "P1", state, batch)
    assert not store.try_checkpoint_batch("Producer", "P1", batch["batch_id"], "owner-A", 1)
    assert store.try_claim_batch("Producer", "P1", batch["batch_id"], "owner-A", 30.0)
    assert store.try_checkpoint_batch("Producer", "P1", batch["batch_id"], "owner-A", 2)
    assert not store.try_checkpoint_batch("Producer", "P1", batch["batch_id"], "owner-B", 1)
    assert store.try_checkpoint_batch("Producer", "P1", batch["batch_id"], "owner-A", 1)
    loaded = store.load_one("Producer", "P1")
    assert loaded is not None and loaded.pending_batches[0]["delivered_through"] == 2


def test_a_waiting_stateless_emit_keeps_one_resumable_approval(tmp_path: Path) -> None:
    bundle = _compile_bundle(tmp_path, "nested", """
org NestedApproval version "1.0.0"
msg Start(id: Id)
msg Check(id: Id)
msg Deliver(id: Id)
role Ops sla 1h timeout expire
task Approve() { prompt "Proceed?" response { approved: Bool } authorizes when approved }
actor Source[id: Id] {
  state { started = false }
  on s: Start from Client { started = true emit Check(id) -> Worker }
}
stateless actor Worker {
  on c: Check from Source {
    assign Approve() -> {Ops} on_hash c.id
    emit Deliver(c.id) -> Sink
  }
  on r: Approve from Ops { require r.approved }
}
actor Sink[id: Id] {
  state { count: Int = 0 }
  on d: Deliver from Worker { count = count + 1 }
}
""")
    config = tmp_path / "nested.toml"
    config.write_text("[delivery]\nreceiver_wait_ms = 0\n[delivery.targets.Sink]\nmax_concurrency = 1\n")
    with AutoOrgLangGraphEngine(bundle, proof_policy="unsafe_unverified", bindings_path=config) as engine:
        delivery = engine.internal_delivery
        # Force contention only at the nested emit, after the worker queues its approval.
        permit = delivery.acquire_target_permit_or_defer("Sink", is_internal=False, is_retry=False)
        assert permit is not None
        with concurrent.futures.ThreadPoolExecutor(1) as pool:
            submitted = pool.submit(engine.submit_external, "run", "Client", "Source", "Start", {"id": "A"}, "input")
            try:
                time.sleep(0.3)
                assert not submitted.done()
                batch, = engine.actor_store.load_one("Source", "A").pending_batches
                assert (batch.get("delivered_through") or 0) == 0
                assert engine.pending_role_task_requests("run") == []
                assert engine.actor_store.load_one("Sink", "A") is None
            finally:
                permit.release()
            submitted.result(timeout=10)

        assert delivery.deferred_count == 0
        gates = engine.pending_role_task_requests("run")
        assert len(gates) == 1
        assert gates[0]["actor"] == "Worker"
        assert engine._deliveries.gates.find_for_batch("run", batch["batch_id"]) is not None
        assert engine.recover_pending_outboxes() == 0
        engine.resume_role_task("run", {"response": {"approved": True}, "principal": "lead"})
        assert engine.pending_role_task_requests("run") == []
        assert engine.actor_store.load_one("Source", "A").pending_batches == []
        assert engine.actor_store.load_one("Sink", "A").state.fields["count"] == 1


@pytest.mark.usefixtures("retries_without_waiting")
def test_one_recovery_at_a_time_answers_a_parked_thread_with_two_batches(tmp_path: Path) -> None:
    """The first actor's batch is answered but not acknowledged yet when the second one's question fails."""
    bundle = _compile_bundle(tmp_path, "two", """
org TwoQuestions version "1.0.0"
msg Start(id: Id)
msg Go(id: Id)
role Ops sla 1h timeout expire
task Approve() { prompt "Proceed?" response { approved: Bool } authorizes when approved }
actor Source[id: Id] {
  state { started: Bool = false }
  on s: Start from Client { started = true emit Go(id) -> Left emit Go(id) -> Right }
}
actor Left[id: Id] {
  state { answers: Int = 0 }
  on g: Go from Source { assign Approve() -> {Ops} on_hash g.id }
  on r: Approve from Ops { require r.approved answers = answers + 1 }
}
actor Right[id: Id] {
  state { answers: Int = 0 }
  on g: Go from Source { assign Approve() -> {Ops} on_hash g.id }
  on r: Approve from Ops { require r.approved answers = answers + 1 }
}
""")
    config = tmp_path / "two.toml"
    config.write_text("")
    asked = []

    def handler(request):
        asked.append(request["actor"])
        if len(asked) == 2:
            raise OSError("approvals down")
        time.sleep(0.3)
        return {"response": {"approved": True}, "principal": "lead"}

    with AutoOrgLangGraphEngine(bundle, config, proof_policy="unsafe_unverified", role_task_handler=handler) as engine:
        with pytest.raises(OSError, match="approvals down"):
            engine.submit_external("run", "Client", "Source", "Start", {"id": "A"}, "input")
        assert [entry.actor_name for entry in engine.actor_store.load_all() if entry.pending_batches] == ["Left", "Right"]
        engine.recover_stale_distributed_outboxes(0)
        assert asked == ["Left", "Right", "Right"]
        assert not any(entry.pending_batches for entry in engine.actor_store.load_all())
        assert [engine.get_actor_state(actor, "A")["answers"] for actor in ("Left", "Right")] == [1, 1]


def test_load_50_to_1_fan_in_to_one_key(tmp_path: Path) -> None:
    bundle = _compile_bundle(tmp_path, "fanin", FAN_IN_AORG)
    bpath = tmp_path / "fanin.toml"
    bpath.write_text(
        "[delivery]\nreceiver_wait_ms = 5\nmax_waiters_per_key = 2\nretry_concurrency = 16\n"
        "retry_backoff_ms = [5, 60]\n[delivery.targets.Sink]\nmax_concurrency = 2\n",
        encoding="utf-8",
    )
    fan_in = 50
    with AutoOrgLangGraphEngine(bundle, proof_policy="unsafe_unverified", bindings_path=bpath) as eng:
        with concurrent.futures.ThreadPoolExecutor(max_workers=16) as pool:
            futs = [
                pool.submit(
                    eng.submit_external,
                    f"corr-{i}", "Client", "Producer", "Trigger",
                    {"src": f"P{i}", "sink": "HOT_KEY", "n": i},
                    f"env-fanin-{i}",
                )
                for i in range(1, fan_in + 1)
            ]
            for f in futs:
                f.result(timeout=20.0)
        assert eng.internal_delivery.wait_for_deferred_deliveries(timeout_sec=20.0)
        remaining = sum(len(e.pending_batches) for e in eng.actor_store.load_all())
        assert remaining == 0
        sink = eng.get_actor_state("Sink", "HOT_KEY")
        assert sink is not None
        assert sink["count"] == fan_in
        assert sink["sum"] == fan_in * (fan_in + 1) // 2
        assert len(eng.memory.peek_canonical("AuditLog")) == fan_in


def test_load_two_cycle_with_fan_out_2(tmp_path: Path) -> None:
    bundle = _compile_bundle(tmp_path, "cycle2", TWO_CYCLE_FANOUT2_AORG)
    bpath = tmp_path / "cycle2.toml"
    bpath.write_text(
        "[delivery]\nreceiver_wait_ms = 10\nmax_waiters_per_key = 2\nmax_hops = 4\n"
        "internal_concurrency = 16\nretry_concurrency = 16\nretry_backoff_ms = [5, 60]\n"
        "[delivery.targets.NodeA]\nmax_concurrency = 1\n"
        "[delivery.targets.NodeB]\nmax_concurrency = 1\n",
        encoding="utf-8",
    )
    with AutoOrgLangGraphEngine(bundle, proof_policy="unsafe_unverified", bindings_path=bpath) as eng:
        with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
            futs = [
                pool.submit(
                    eng.submit_external,
                    f"cyc-{i}", "Client", "NodeA", "Kick",
                    {"id": "CYCLE_KEY", "n": i},
                    f"env-cyc2-{i}",
                )
                for i in range(4)
            ]
            for f in futs:
                f.result(timeout=20.0)
        assert eng.internal_delivery.wait_for_deferred_deliveries(timeout_sec=20.0)
        remaining = sum(len(e.pending_batches) for e in eng.actor_store.load_all())
        assert remaining == 0
        assert eng.internal_delivery.max_hops_exceeded_count > 0
        assert (eng.get_actor_state("NodeA", "CYCLE_KEY") or {}).get("hits", 0) > 0
        assert (eng.get_actor_state("NodeB", "CYCLE_KEY") or {}).get("hits", 0) > 0
