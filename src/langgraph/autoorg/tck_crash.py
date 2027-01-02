"""Certification worker. The parent terminates the first process at an explicit barrier."""
from __future__ import annotations

import json
from pathlib import Path
from tempfile import gettempdir
from threading import Event
from typing import Any

from autoorg_core.kernel import OrgEnvelope

from .engine import AutoOrgLangGraphEngine


def run_crash(params: dict[str, Any]) -> dict[str, Any]:
    name, point = params["session"], params["point"]
    if not name.startswith("aorg-crash-") or Path(name).name != name:
        raise ValueError("Invalid crash session")
    directory = Path(gettempdir()) / name
    config = directory / "bindings.toml"
    ledger = directory / "writes.jsonl"
    events, ids = [], []
    applied = set()

    def pause(boundary):
        if point == boundary:
            (directory / "barrier").touch(exist_ok=False)
            Event().wait()

    def inspect(op, ctx, args):
        pause("precommit")
        return "OK"

    def observe(key):
        events.append("A")
        ids.append(key)
        applied.add(key)

    def write(op, ctx, args):
        key = ctx["idempotency_key"]
        if not key:
            raise ValueError("Missing operation ID")
        with ledger.open("a", encoding="utf-8") as stream:
            stream.write(json.dumps(key) + "\n")
        observe(key)
        pause("postapply")
        return "OK"

    def snapshot(*, after_recovery=False):
        entry = engine.actor_store.load_one("Desk", "K")
        hits = entry.state.fields["hits"] if entry else 0
        seen = int("A" in entry.state.processed_envelope_ids) if entry else 0
        pending = len(entry.pending_batches) if entry else 0
        state = f"{hits}:{seen}:{pending}:{len(applied)}"
        if not after_recovery:
            events.append(state)
        elif pending or not hits == seen == len(applied):
            events.append(f"unrecovered={state}")

    if point == "restart":
        if ledger.exists():
            for line in ledger.read_text(encoding="utf-8").splitlines():
                observe(json.loads(line))
        events.append("killed")
    else:
        config.write_text('[actors]\nbackend = "sqlite"\npath = "actors.db"\n', encoding="utf-8")
    envelope = OrgEnvelope("A", "corr", "Client", "Desk", "Work", {"id": "K"})
    with AutoOrgLangGraphEngine(params["bundle"], config, tools={"Gate": inspect, "Log": write}) as engine:
        if point != "restart":
            handoff = engine.submit_external_with_handoff(envelope)
            pause("postcommit")
            engine.deliver_pending(handoff)
            raise RuntimeError("Missed crash barrier")
        snapshot()
        engine.recover_pending_outboxes()
        snapshot(after_recovery=True)
        for _ in range(2):
            engine.deliver_pending(engine.submit_external_with_handoff(envelope))
            snapshot()
    return {"events": events, "ids": ids}
