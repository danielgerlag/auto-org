"""Run model traces on isolated LangGraph engines with a real SQLite actor store."""
from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Condition, Event
from typing import Any

from autoorg_core.kernel import OrgEnvelope
from autoorg_core.outbox_retry import BatchChange

from .engine import AutoOrgLangGraphEngine


def run_model(params: dict[str, Any]) -> dict[str, Any]:
    if params.get("protocol") != "4.0":
        raise ValueError("Expected model protocol 4.0")
    actions = params["actions"]
    if not isinstance(actions, list) or not all(isinstance(a, str) for a in actions):
        raise ValueError("Expected a list of model actions")
    if params["model"] == "crash-recovery":
        from .tck_crash import run_crash
        return run_crash(params)
    with TemporaryDirectory(prefix="aorg-model-") as directory:
        config = Path(directory) / "bindings.toml"
        config.write_text('[actors]\nbackend = "sqlite"\npath = "actors.db"\n', encoding="utf-8")
        if params["model"] in ("reminder", "stash-replay"):
            from .tck_temporal import run_temporal
            return run_temporal(config, params["bundle"], params["model"], actions)
        if params["model"] in ("distributed-budget", "role-decisions"):
            from .tck_policy import run_policy
            return run_policy(config, params["bundle"], params["model"], actions)
        if params["model"] == "concurrent-turns":
            from .tck_schedule import run_schedule
            return run_schedule(config, params["bundle"], actions)
        if params["model"] == "ordered-tool-delivery":
            return _delivery(config, params["bundle"], actions)
        if params["model"] == "reentrant-upgrade":
            return _upgrade(config, params["bundle"], params["nextBundle"], actions)
        raise ValueError(f"Unknown model {params['model']!r}")


class _LostDelivery(RuntimeError):
    """A permanent destination failure so the first attempt parks immediately."""
    status_code = 400


def _delivery(config: Path, bundle: dict, actions: list[str]) -> dict:
    events, ids = [], []
    applied = {}
    failure = None

    def write(op, ctx, args):
        nonlocal failure
        label, key = args["label"], ctx["idempotency_key"]
        events.append(label)
        ids.append(key)
        fault, failure = failure, None
        if fault == "park":
            raise _LostDelivery("Write rejected")
        if applied.setdefault(key, label) != label:
            raise RuntimeError("Different writes shared one operation ID")
        if fault == "lose":
            raise _LostDelivery("Lost acknowledgement")
        return "OK"

    def start():
        return AutoOrgLangGraphEngine(bundle, config, tools={"Log": write})

    def held():
        return next((b["batchId"] for b in engine.list_dead_outbox_batches() if b["inputEnvelopeId"] == "A"), None)

    engine = start()
    try:
        for action in actions:
            if action in ("park", "lose", "queue"):
                label = "B" if action == "queue" else "A"
                failure = action if label == "A" else None
                env = OrgEnvelope(label, "corr", "Client", "Desk", "Changed", {"id": "K", "label": label})
                handoff = engine.submit_external_with_handoff(env)
                try:
                    engine.deliver_pending(handoff)
                except _LostDelivery:
                    pass  # The store, not the exception, determines the observation below.
            elif action == "recover":
                engine.close()
                engine = start()
                engine.recover_pending_outboxes()
            elif action in ("release", "retry"):
                batch_id = held()
                if batch_id is None:
                    raise ValueError(f"Cannot {action} without a dead A batch")
                change = (engine.discard_dead_outbox_batch if action == "release" else engine.requeue_dead_outbox_batch)
                if change(batch_id).change != BatchChange.DONE:
                    raise RuntimeError(f"Failed to {action} A")
                engine.recover_pending_outboxes()
            else:
                raise ValueError(f"Unknown delivery action {action!r}")
            events.append("held" if held() is not None else "clear")
    finally:
        engine.close()
    return {"events": events, "ids": ids}


def _upgrade(config: Path, before: dict, after: dict, actions: list[str]) -> dict:
    events = []
    suspended, release, boundary = Event(), Event(), Event()

    class ObservedAdmission(Condition):
        # The isolated engine uses this condition only for draining active stateful turns.
        def wait(self, timeout=None):
            boundary.set()
            return super().wait(timeout)

    def inspect(*args):
        if suspended.is_set():
            events.append("duplicate")
        suspended.set()
        if not release.wait(15):
            raise TimeoutError("Suspended tool was never released")
        return "OK"

    def submit(message):
        engine.submit_external("corr", "Client", "Desk", message, {"id": "K"}, message)

    commits = 0

    def committed(envelope, key, state, batch):
        nonlocal commits
        if envelope.envelope_id == "Work":
            commits += 1

    def snapshot(*, initial=False):
        state = engine.actor_store.load_one("Desk", "K").state
        name = "total" if "total" in state.fields else "amount"
        count = int("Work" in state.processed_envelope_ids)
        if commits != count:
            events.append(f"commits={commits}")
        return f"{name}={state.fields[name]}" + ("" if initial else f":{count}")

    work = migration = None
    with AutoOrgLangGraphEngine(before, config, tools={"SlowApi": inspect}) as engine, ThreadPoolExecutor(2) as pool:
        # Install instrumentation before any turn can hold the condition.
        engine.on_actor_committed = committed
        engine._instances._admission = ObservedAdmission()
        try:
            for action in actions:
                if action == "init":
                    submit("Init")
                    events.append(snapshot(initial=True))
                elif action == "suspend" and work is None:
                    work = pool.submit(submit, "Work")
                    if not suspended.wait(5):
                        raise TimeoutError("Work did not reach its tool")
                    events.append("suspended")
                elif action == "migrate" and migration is None:
                    migration = pool.submit(engine.upgrade_bundle, after)
                    if work is not None:
                        migration.add_done_callback(lambda _: boundary.set())
                        if not boundary.wait(5):
                            raise TimeoutError("Upgrade neither drained nor completed")
                        events.append("early" if migration.done() else "pending")
                    else:
                        migration.result(timeout=5)
                        events.append(snapshot())
                elif action == "resume" and work is not None:
                    release.set()
                    work.result(timeout=5)
                    work = None
                    if migration is not None:
                        migration.result(timeout=5)
                    events.append(snapshot())
                elif action == "replay" and work is None:
                    submit("Work")
                    events.append(snapshot())
                else:
                    raise ValueError(f"Invalid upgrade action {action!r}")
            if work is not None:
                raise ValueError("Unfinished suspended turn")
        finally:
            release.set()
    return {"events": events, "ids": []}
