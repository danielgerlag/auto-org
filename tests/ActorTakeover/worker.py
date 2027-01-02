"""LangGraph peer of Program.cs. stdin carries the receiver's acknowledgement."""
import json
import os
from pathlib import Path
import sys
import time

from autoorg import AutoOrgLangGraphEngine
from autoorg_core.backends.postgres import PostgresActorStateStore


def transfer(op, context, args):
    with open("requests.jsonl", "a") as log:
        print(json.dumps(dict(n=args["n"], key=context["idempotency_key"], pid=os.getpid())), file=log)
    if input() != "ok":
        raise TimeoutError("Lost response")
    return "ok"


phase, key = sys.argv[1:]
store = PostgresActorStateStore(os.environ["AUTOORG_PERSISTENCE_POSTGRES_DSN"])
with AutoOrgLangGraphEngine(json.loads(Path("desk.json").read_text()), "bindings.toml",
                            tools={"Bank": transfer}, actor_store=store, proof_policy="unsafe_unverified") as engine:
    engine.outbox_lease_sec = 3
    Path("lease-" + phase).write_text(engine.outbox_lease_owner)
    if phase == "recover":
        engine.recover_stale_distributed_outboxes(0)
    else:
        try:
            engine.submit_external(key, "Client", "Desk", "Pay", {"id": key}, "input-" + key,
                                   receiver_commit_only=phase == "commit")
        except TimeoutError:
            if phase != "partial" or not Path("failed").exists():
                raise
        if phase != "duplicate":
            Path("barrier").write_text(phase)
            time.sleep(90)
