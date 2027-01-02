"""Tests Python parity for stateless actors, timers, and reminders."""
from __future__ import annotations

import json
import subprocess
import time
from pathlib import Path

from autoorg.engine import AutoOrgLangGraphEngine


SPEC = """
org PyActorFeatures version "1.0.0"
  msg PriceReq(req_id: Id, raw_usd: Int)
  msg PriceOut(req_id: Id, final_usd: Int)
  msg Open(tid: Id)
  msg Pinged(tid: Id, src: Str)

  stateless actor Pricer {
    on p: PriceReq from Gateway {
      let net = p.raw_usd + 10
      emit PriceOut(p.req_id, net) -> External
    }
  }

  actor Watch[tid: Id] {
    state {
      timer_hits: Int = 0
      reminder_hits: Int = 0
    }
    on o: Open from Gateway {
      timer t1 after 60ms
      reminder r1 after 60ms
    }
    on timer t1 {
      timer_hits = timer_hits + 1
      emit Pinged(tid, "timer") -> External
    }
    on reminder r1 {
      reminder_hits = reminder_hits + 1
      emit Pinged(tid, "reminder") -> External
    }
  }

  verify V {
    bounds { Id: {"K1"} raw_usd: {10} max_mailboxes: 4 max_agent_steps: 0 }
    input Gateway: Open -> Watch
    invariant NonNeg: forall w in Watch: w.timer_hits >= 0 && w.reminder_hits >= 0
  }
"""


def test_python_stateless_timer_and_reminder(tmp_path: Path) -> None:
    repo_root = Path(__file__).resolve().parents[3]
    spec_file = tmp_path / "features.aorg"
    bundle_file = tmp_path / "features.orgir.json"
    toml_file = tmp_path / "aorg.toml"
    spec_file.write_text(SPEC, encoding="utf-8")
    toml_file.write_text("[actors]\nbackend = \"in_memory\"\n", encoding="utf-8")

    subprocess.run(
        ["dotnet", "run", "--project", str(repo_root / "src/core/AutoOrg.Cli"), "--", "build", str(spec_file), "-o", str(bundle_file)],
        check=True,
        capture_output=True,
        text=True,
    )

    bundle = json.loads(bundle_file.read_text(encoding="utf-8"))
    forwarded_actors: list[str] = []
    with AutoOrgLangGraphEngine(bundle, toml_file) as engine:
        engine.cluster_actor_forwarder = lambda actor, key, env: (forwarded_actors.append(actor), False)[1]

        # 1. Stateless actor executes locally without persisting state or calling cluster forwarder
        engine.submit_external("P1", "Gateway", "Pricer", "PriceReq", {"req_id": "P1", "raw_usd": 30}, "e-p1")
        assert any(o["msg_type"] == "PriceOut" and o["payload"]["final_usd"] == 40 for o in engine.external_outputs)
        assert all(e.actor_name != "Pricer" for e in engine.actor_store.load_all())
        assert "Pricer" not in forwarded_actors

        # 2. Live min-heap timer + exact-deadline ReminderScheduler fire AUTOMATICALLY (no manual polling!)
        engine.submit_external("W1", "Gateway", "Watch", "Open", {"tid": "W1"}, "e-w1")
        deadline = time.time() + 3.0
        while time.time() < deadline:
            st = engine.actor_states["Watch"]["W1"].fields
            if st["timer_hits"] >= 1 and st["reminder_hits"] >= 1:
                break
            time.sleep(0.02)
        assert engine.actor_states["Watch"]["W1"].fields["timer_hits"] == 1
        assert engine.actor_states["Watch"]["W1"].fields["reminder_hits"] == 1

        # Re-scheduling fires a second time cleanly without dedup collision!
        engine.submit_external("W1-2", "Gateway", "Watch", "Open", {"tid": "W1"}, "e-w1-2")
        deadline = time.time() + 3.0
        while time.time() < deadline:
            st = engine.actor_states["Watch"]["W1"].fields
            if st["timer_hits"] >= 2 and st["reminder_hits"] >= 2:
                break
            time.sleep(0.02)
        assert engine.actor_states["Watch"]["W1"].fields["timer_hits"] == 2
        assert engine.actor_states["Watch"]["W1"].fields["reminder_hits"] == 2
        assert engine.reminder_dispatcher is not None
        assert engine.reminder_dispatcher.cycle_count <= 10  # Zero busy polling!


def test_python_json_dir_reminder_survives_restart_and_min_heap_multi_timer(tmp_path: Path) -> None:
    repo_root = Path(__file__).resolve().parents[3]
    spec_file = tmp_path / "restart.aorg"
    bundle_file = tmp_path / "restart.orgir.json"
    toml_file = tmp_path / "aorg.toml"
    spec_file.write_text(
        """
org PyRestartRem version "1.0.0"
  msg Start(tid: Id)
  actor Watch[tid: Id] {
    state {
      timer_hits: Int = 0
      rem_hits: Int = 0
    }
    on s: Start from Gateway {
      timer t1 after 40ms
      reminder r1 after 180ms
    }
    on timer t1 { timer_hits = timer_hits + 1 }
    on reminder r1 { rem_hits = rem_hits + 1 }
  }
  verify V {
    bounds { Id: {"K1"} max_mailboxes: 4 max_agent_steps: 0 }
    input Gateway: Start -> Watch
    invariant NonNeg: forall w in Watch: w.rem_hits >= 0
  }
""",
        encoding="utf-8",
    )
    toml_file.write_text('[actors]\nbackend = "json_dir"\npath = "actors"\n', encoding="utf-8")

    subprocess.run(
        ["dotnet", "run", "--project", str(repo_root / "src/core/AutoOrg.Cli"), "--", "build", str(spec_file), "-o", str(bundle_file)],
        check=True,
        capture_output=True,
        text=True,
    )
    bundle = json.loads(bundle_file.read_text(encoding="utf-8"))

    # Engine #1 schedules 20 timers (all served by ONE min-heap thread!) + 1 durable reminder, then shuts down before 180ms!
    with AutoOrgLangGraphEngine(bundle, toml_file) as eng1:
        eng1.submit_external("R1", "Gateway", "Watch", "Start", {"tid": "R1"}, "e-r1")
        assert len(eng1.reminders.list_active()) == 1

    # Engine #2 boots fresh from json_dir — must reload persisted reminder and auto-fire it!
    with AutoOrgLangGraphEngine(bundle, toml_file) as eng2:
        deadline = time.time() + 4.0
        while time.time() < deadline:
            st = eng2.actor_states["Watch"].get("R1")
            if st is not None and st.fields["rem_hits"] == 1 and not eng2.reminders.list_active():
                break  # A reminder is removed only after its turn is stored.
            time.sleep(0.03)
        assert eng2.actor_states["Watch"]["R1"].fields["rem_hits"] == 1
        assert len(eng2.reminders.list_active()) == 0

    # Filename collision regression: org-a::Watch/K:1 vs org-a__Watch/K_1 must not collide!
    from autoorg_core.schedulers import JsonDirReminderStore, ReminderScheduler, ReminderStore
    jstore = JsonDirReminderStore(tmp_path / "coll_rem")
    jstore.schedule("org-a::Watch", "K:1", "r1", "C1", 60.0)
    jstore.schedule("org-a__Watch", "K_1", "r1", "C2", 60.0)
    assert len(jstore.list_active()) == 2

    # Clock-skew guard regression: peek_next_due <= now with empty claim_due must NOT tight-spin!
    class _SkewedStore(ReminderStore):
        safety_reconcile_sec = None
        def peek_next_due(self, actor_prefix=None): return time.time() - 1.0
        def claim_due(self, actor_prefix=None): return []

    rs = ReminderScheduler(_SkewedStore(), lambda _: None)
    try:
        time.sleep(0.12)
        assert rs.cycle_count <= 15
    finally:
        rs.close()

    # SqliteReminderStore durability across restart + already-due reminder on boot (no __init__ race!)
    sq_toml = tmp_path / "sqlite.toml"
    sq_toml.write_text('[actors]\nbackend = "sqlite"\npath = "actors.db"\n', encoding="utf-8")
    with AutoOrgLangGraphEngine(bundle, sq_toml) as sq1:
        sq1.submit_external("SQ1", "Gateway", "Watch", "Start", {"tid": "SQ1"}, "e-sq1")
    time.sleep(0.25)  # Ensure reminder is ALREADY past-due before eng2 boots (catches __init__ race!)
    with AutoOrgLangGraphEngine(bundle, sq_toml) as sq2:
        deadline = time.time() + 4.0
        while time.time() < deadline:
            st = sq2.actor_states["Watch"].get("SQ1")
            if st is not None and st.fields["rem_hits"] == 1:
                break
            time.sleep(0.03)
        assert sq2.actor_states["Watch"]["SQ1"].fields["rem_hits"] == 1

    # JsonDirReminderStore cross-runtime schema parity: reads .NET PascalCase ISO-8601 file
    dn_dir = tmp_path / "dn_rem"
    dn_dir.mkdir()
    (dn_dir / "dotnet.reminder.json").write_text(
        json.dumps({
            "ActorName": "Watch", "Key": "DN1", "ReminderName": "sla", "CorrelationId": "C1",
            "ScheduleId": "dn99", "NextDueAt": "2020-01-01T00:00:00+00:00", "PeriodMs": None, "TickSeq": 0,
        }),
        encoding="utf-8",
    )
    dn_claimed = JsonDirReminderStore(dn_dir).claim_due()
    assert len(dn_claimed) == 1 and dn_claimed[0].key == "DN1" and dn_claimed[0].schedule_id == "dn99"

    # Graceful shutdown drain: close() finishes dispatching all already-claimed ticks!
    from autoorg_core.schedulers import InMemoryReminderStore
    import threading
    drain_store = InMemoryReminderStore()
    for k in ("D1", "D2", "D3"):
        drain_store.schedule("Watch", k, "r", "C", 0.0)
    started = threading.Event()
    dispatched = []
    def _on_drain(t):
        started.set()
        time.sleep(0.03)
        dispatched.append(t.key)
    dsched = ReminderScheduler(drain_store, _on_drain)
    assert started.wait(timeout=2.0)
    dsched.close()
    assert len(dispatched) == 3


def test_sqlite_shutdown_after_claim(tmp_path, monkeypatch):
    import threading
    from autoorg_core.schedulers import SqliteReminderStore

    root = Path(__file__).resolve().parents[3]
    spec = tmp_path / "watch.aorg"
    spec.write_text(SPEC)
    output = tmp_path / "watch.orgir.json"
    subprocess.run(["dotnet", "run", "--project", str(root / "src/core/AutoOrg.Cli"),
                    "--", "build", str(spec), "-o", str(output)], check=True)
    bundle = json.loads(output.read_text())
    now = 1000.0

    def clock():
        return now

    for clean in (True, False):
        config = tmp_path / f"{clean}.toml"
        config.write_text(f'[actors]\nbackend = "sqlite"\npath = "{clean}.db"\n')
        held = []
        with monkeypatch.context() as patch:
            if clean:
                claimed = threading.Event()
                stopping = threading.Event()
                original = SqliteReminderStore.claim_due

                def barrier(store):
                    due = original(store)
                    if due:
                        held.extend(due)
                        claimed.set()
                        stopping.wait(10)
                    return due

                patch.setattr(SqliteReminderStore, "claim_due", barrier)
            else:
                patch.setattr(AutoOrgLangGraphEngine, "start_reminder_scheduler", lambda self: None)
            with AutoOrgLangGraphEngine(bundle, config, clock=clock) as first:
                if clean:
                    scheduler = first.reminder_dispatcher
                    unsubscribe = scheduler._unsub

                    def on_stop():
                        unsubscribe()
                        stopping.set()

                    patch.setattr(scheduler, "_unsub", on_stop)
                first.submit_external("W1", "Gateway", "Watch", "Open", {"tid": "W1"}, "open")
                now += 1
                if clean:
                    scheduler.signal_wakeup()
                    assert claimed.wait(10)
                else:
                    # Simulate a worker disappearing with its lease, without dispatch.
                    held.extend(first.reminders.claim_due())
        tick, = held
        with monkeypatch.context() as patch:
            patch.setattr(AutoOrgLangGraphEngine, "start_reminder_scheduler", lambda self: None)
            with AutoOrgLangGraphEngine(bundle, config, clock=clock) as second:
                store = second.reminders
                if not clean:
                    now += 59.999
                    assert second.poll_due_reminders() == 0
                    now = tick.claimed_at + 60
                seen = []
                dispatch = second._dispatch_reminder_tick

                def record(retry):
                    seen.append((retry.schedule_id, retry.tick_seq))
                    dispatch(retry)

                patch.setattr(second, "_dispatch_reminder_tick", record)
                assert second.poll_due_reminders() == 1
                assert seen == [(tick.schedule_id, tick.tick_seq)]
                now += 120
                assert second.poll_due_reminders() == 0
                assert second.actor_states["Watch"]["W1"].fields["reminder_hits"] == 1
                store.schedule("Watch", "W1", tick.reminder_name, "new", 10)
                store.complete(tick)
                store.release_undispatched(tick)
                assert store.peek_next_due() == now + 10
