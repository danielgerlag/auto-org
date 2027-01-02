"""Observe one-shot reminder ownership and stash replay across SQLite restarts."""
from pathlib import Path

from autoorg_core.kernel import OrgEnvelope

from .engine import AutoOrgLangGraphEngine


def run_temporal(config: Path, bundle: dict, model: str, actions: list[str]) -> dict:
    now = 1_700_000_000.0
    reminder = model == "reminder"
    events = []

    def start():
        return AutoOrgLangGraphEngine(bundle, config, clock=lambda: now)

    engine = start()
    try:
        for action in actions:
            if action == "restart" or (not reminder and action == "recover"):
                engine.close()
                engine = start()
                if action == "recover":
                    engine.recover_pending_outboxes()
            elif reminder and action in ("arm", "replace", "cancel"):
                engine.submit_external("second" if action == "replace" else "first", "Client", "Desk",
                                       "Disarm" if action == "cancel" else "Arm", {"id": "K"}, action)
            elif reminder and action == "tick":
                # Use the ordinary manual poll at a controlled instant, with no competing scheduler.
                engine.reminder_dispatcher.close()
                now += 3601
                engine.poll_due_reminders()
                events.extend(o["correlation_id"] for o in engine.get_external_outputs())
            elif not reminder and action in ("stash", "replay"):
                engine.submit_external("work", "Client", "Desk", "Work", {"id": "K"}, "work")
            elif not reminder and action == "open":
                # Deliberately lose the handoff after commit, before any replay is delivered.
                engine.submit_external_with_handoff(OrgEnvelope("open", "open", "Client", "Desk", "Open", {"id": "K"}))
            else:
                raise ValueError(f"Unknown {model} action {action!r}")

            entry = engine.actor_store.load_one("Desk", "K")
            state = entry.state
            if reminder:
                events.append("active" if engine.reminders.list_active() else "idle")
                if action == "tick":
                    events.append(f"ticks={state.fields['ticks']}")
            else:
                queued = sum(e["envelope_id"] == "work" for batch in entry.pending_batches
                             for e in batch["replay_envelopes"])
                processed = sum(i == "work" for i in state.processed_envelope_ids)
                events.append(f"stash={len(state.stashed_envelopes)}:{queued}:{state.fields['hits']}:{processed}")
    finally:
        engine.close()
    return {"events": events, "ids": []}
