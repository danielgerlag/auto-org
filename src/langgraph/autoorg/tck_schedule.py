"""Drive two reentrant deliveries through independently released reads."""
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from queue import Queue
from threading import Event

from .engine import AutoOrgLangGraphEngine


def run_schedule(config: Path, bundle: dict, actions: list[str]) -> dict:
    events, turns = [], {}
    entered = {name: Event() for name in ("left", "right")}
    resume = {name: Event() for name in entered}
    arrivals = Queue()

    def gate(*args):
        name = arrivals.get_nowait()
        entered[name].set()
        if not resume[name].wait(20):
            raise TimeoutError("Turn was never resumed")
        return "ok"

    with AutoOrgLangGraphEngine(bundle, config, tools={"Gate": gate}) as engine, ThreadPoolExecutor(2) as pool:
        try:
            for action in actions:
                if action in entered:
                    envelope = "left" if actions[0] == "copies" else action
                    payload = {"id": "K", "delta": 1 if envelope == "left" else 2}
                    arrivals.put(action)
                    turns[action] = pool.submit(engine.submit_external, "corr", "Client", "Desk", "Work", payload, envelope)
                    if not entered[action].wait(10):
                        raise TimeoutError("Turn did not reach the read barrier")
                elif action.startswith("finish"):
                    name = action.removeprefix("finish")
                    resume[name].set()
                    turns[name].result(timeout=10)
                    state = engine.actor_store.load_one("Desk", "K").state
                    events.append(f"hits={state.fields['hits']}:ids={len(state.processed_envelope_ids)}"
                                  f":outputs={len(engine.get_external_outputs())}")
                    continue
                elif action not in ("copies", "distinct"):
                    raise ValueError(f"Invalid schedule action {action!r}")
                events.append(f"outputs={len(engine.get_external_outputs())}")
        finally:
            for release in resume.values():
                release.set()
    return {"events": events, "ids": []}
