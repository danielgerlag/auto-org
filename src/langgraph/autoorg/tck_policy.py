"""Read policy observations at the engine's actual tool and actor commit boundaries."""
from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from threading import Event

from autoorg_core.budget import ToolBudgetExceededError
from autoorg_core.kernel import OrgEnvelope

from .engine import AutoOrgLangGraphEngine


def run_policy(config: Path, bundle: dict, model: str, actions: list[str]) -> dict:
    if model == "distributed-budget":
        return {"events": _budget(config, bundle, actions), "ids": []}
    if model == "role-decisions":
        return {"events": _roles(config, bundle, actions), "ids": []}
    raise ValueError(f"Unknown policy model {model}")


def _budget(config: Path, bundle: dict, actions: list[str]) -> list[str]:
    with config.open("a", encoding="utf-8") as f:
        f.write('\n[tools.Ledger]\nbackend = "native"\ncost_usd_per_call = 0.60\n')
    entered, release = Event(), Event()
    events = []

    def charge(op, ctx, args):
        events.append(f"call={args['id']}")
        if args["id"] == "first":
            entered.set()
            if not release.wait(15):
                raise TimeoutError("First charge never released")
        return "ok"

    def submit(key, correlation):
        engine.submit_external(correlation, "Client", "Desk", "Charge", {"id": key}, key)

    with AutoOrgLangGraphEngine(bundle, config, tools={"Ledger": charge}) as engine, ThreadPoolExecutor(1) as pool:
        first = None
        try:
            for action in actions:
                if action == "reserve":
                    first = pool.submit(submit, "first", "shared")
                    if not entered.wait(5):
                        raise TimeoutError("First charge never reached the tool")
                    events.append(f"reserved={engine.budgets.get_snapshot('shared').reserved_usd * 100:.17g}")
                elif action == "compete":
                    try:
                        submit("second", "shared")
                    except ToolBudgetExceededError:
                        pass
                    events.append("denied" if engine.budgets.get_snapshot("shared").breached else "allowed")
                    batches = engine.actor_store.load_one("Desk", "second").pending_batches
                    dead = any(b.get("dead") and b["input_envelope_id"] == "second" for b in batches)
                    events.append("dead" if dead else "live")
                elif action == "control":
                    submit("third", "other")
                    events.append(f"independent={engine.budgets.get_snapshot('other').total_usd * 100:.17g}")
                elif action == "settle" and first is not None:
                    release.set()
                    first.result(timeout=10)
                    snapshot = engine.budgets.get_snapshot("shared")
                    events.extend([f"spent={snapshot.total_usd * 100:.17g}", f"reserved={snapshot.reserved_usd * 100:.17g}"])
                else:
                    raise ValueError(f"Invalid budget action {action}")
        finally:
            release.set()
    return events


def _roles(config: Path, bundle: dict, actions: list[str]) -> list[str]:
    events = []
    with AutoOrgLangGraphEngine(bundle, config) as engine:
        for action in actions:
            n = {"midpoint": 5, "equal": 6, "above": 7}[action]
            envelope = OrgEnvelope(action, action, "Client", "Desk", "Start", {"id": action, "n": n})
            engine.submit_external_with_handoff(envelope)
            entry = engine.actor_store.load_one("Desk", action)
            fields = entry.state.fields
            events.extend([f"score={fields['score'] * 1_000_000:.17g}", "ready" if fields["ready"] else "waiting"])
            batch, = entry.pending_batches
            events.extend(effect["role_name"] for effect in batch["effects"])
    return events
