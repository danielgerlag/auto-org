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

        # 2. Live timer + durable reminder fire cleanly AND re-scheduling fires a second time without dedup collision!
        engine.submit_external("W1", "Gateway", "Watch", "Open", {"tid": "W1"}, "e-w1")
        time.sleep(0.15)
        assert engine.poll_due_reminders() == 1
        assert engine.actor_states["Watch"]["W1"].fields["timer_hits"] == 1
        assert engine.actor_states["Watch"]["W1"].fields["reminder_hits"] == 1

        engine.submit_external("W1-2", "Gateway", "Watch", "Open", {"tid": "W1"}, "e-w1-2")
        time.sleep(0.15)
        assert engine.poll_due_reminders() == 1
        assert engine.actor_states["Watch"]["W1"].fields["timer_hits"] == 2
        assert engine.actor_states["Watch"]["W1"].fields["reminder_hits"] == 2
