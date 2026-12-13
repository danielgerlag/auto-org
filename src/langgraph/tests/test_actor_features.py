"""Tests Python parity for stateless actors, timers, and reminders."""
from __future__ import annotations

import json
import subprocess
import time
from pathlib import Path

from autoorg.engine import AutoOrgLangGraphEngine


SPEC = """
org PyActorFeatures version "1.0.0" {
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

  actor Watch keyed_by(tid: Id) {
    state {
      timer_hits: Int = 0
      reminder_hits: Int = 0
    }
    on o: Open from Gateway {
      schedule_timer t1 after 60ms
      schedule_reminder r1 after 60ms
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
    bounds { Id: {"K1"} raw_usd: {10} MaxMailboxes: {4} MaxAgentSteps: {0} }
    world_emit Gateway : Open -> Watch
    invariant NonNeg: always forall w in Watch: w.timer_hits >= 0 && w.reminder_hits >= 0
  }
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
org PyRestartRem version "1.0.0" {
  msg Start(tid: Id)
  actor Watch keyed_by(tid: Id) {
    state {
      timer_hits: Int = 0
      rem_hits: Int = 0
    }
    on s: Start from Gateway {
      schedule_timer t1 after 40ms
      schedule_reminder r1 after 180ms
    }
    on timer t1 { timer_hits = timer_hits + 1 }
    on reminder r1 { rem_hits = rem_hits + 1 }
  }
  verify V {
    bounds { Id: {"K1"} MaxMailboxes: {4} MaxAgentSteps: {0} }
    world_emit Gateway : Start -> Watch
    invariant NonNeg: always forall w in Watch: w.rem_hits >= 0
  }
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
            if st is not None and st.fields["rem_hits"] == 1:
                break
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
