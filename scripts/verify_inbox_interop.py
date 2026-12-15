#!/usr/bin/env python3
"""Verify the durable ingress inbox across runtimes on one shared Postgres schema, in fresh processes: .NET admits and
Python dispatches, then Python admits and .NET dispatches. Receipt ids, entry documents, lanes, and fencing must agree."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
SCOPE = "InboxInteropOrg"


def body(envelope_id: str) -> str:
    return hashlib.sha256(f"body-{envelope_id}".encode("utf-8")).hexdigest()


def python_phase(directory: Path, dsn: str) -> None:
    from autoorg import AutoOrgLangGraphEngine
    from autoorg_core.backends.postgres import PostgresInboxStore
    from autoorg_core.ingress_inbox import IngressInbox, IngressSubmission, InboxOutcome, InboxStatus
    from autoorg_core.kernel import OrgEnvelope

    bundle = json.loads((directory / "bundle.json").read_text(encoding="utf-8"))
    dotnet = json.loads((directory / "receipts.json").read_text(encoding="utf-8"))
    store = PostgresInboxStore(dsn)
    with AutoOrgLangGraphEngine(bundle, directory / "aorg.toml") as engine:
        def admit(inbox: IngressInbox, envelope_id: str, key: str) -> str:
            env = OrgEnvelope(envelope_id, f"c-{envelope_id}", "Client", "Counter", "Ping", {"id": key, "n": 1})
            return inbox.admit(IngressSubmission(env, body(envelope_id), "python-pod")).receipt_id

        try:
            with IngressInbox(engine, store, engine.bindings.get("ingress"), pod_id="python-pod") as inbox:
                for envelope_id, receipt_id in dotnet.items():
                    entry = inbox.find_by_receipt(receipt_id)
                    assert entry is not None and entry.envelope_id == envelope_id and entry.status == InboxStatus.QUEUED, envelope_id
                assert store.lane_position(SCOPE, "D-2") == 1
                assert admit(inbox, "D-1", "K") == dotnet["D-1"], "receipt ids differ between runtimes"
                inbox.start()
                hits = []
                for envelope_id in ("D-1", "D-2", "D-3"):
                    done = inbox.wait_for_terminal(envelope_id, 30)
                    assert (done.status, done.outcome, done.outputs_complete) == (InboxStatus.COMPLETED, InboxOutcome.COMMITTED, True), done
                    hits.append(",".join(str(o.payload["hits"]) for o in inbox.outputs_for(done)))
                assert hits == ["1", "2", "1"], f".NET-admitted lanes did not drain FIFO exactly once: {hits}"

            # A second inbox whose dispatcher never starts admits entries for .NET to drain.
            with IngressInbox(engine, store, engine.bindings.get("ingress"), pod_id="python-pod") as admitter:
                python = {envelope_id: admit(admitter, envelope_id, key) for envelope_id, key in (("P-1", "M"), ("P-2", "M"), ("P-3", "N"))}
            assert store.lane_position(SCOPE, "P-2") == 1
            (directory / "python-receipts.json").write_text(json.dumps(python), encoding="utf-8")
        finally:
            store.close()
    print("Python inbox interop dispatch: drained 3 .NET-admitted entries in FIFO order and admitted 3 for .NET.", flush=True)


def python_check(dsn: str) -> None:
    from autoorg_core.backends.postgres import PostgresInboxStore
    from autoorg_core.ingress_inbox import InboxStatus

    store = PostgresInboxStore(dsn)
    try:
        for envelope_id in ("P-1", "P-2", "P-3"):
            entry = store.get(SCOPE, envelope_id)
            assert entry.status == InboxStatus.COMPLETED and entry.executed_pod == "dotnet-pod", (envelope_id, entry)
        stats = store.stats(SCOPE)
        assert (stats.depth, stats.lanes) == (0, 0), stats
    finally:
        store.close()
    print("Python inbox interop check: .NET-written entries parse and every lane was garbage-collected.", flush=True)


def reset(dsn: str) -> None:
    import psycopg
    from autoorg_core.backends.postgres import PostgresInboxStore

    PostgresInboxStore(dsn).close()
    with psycopg.connect(dsn, autocommit=True) as conn:
        for table in ("entries", "lanes", "outputs", "scopes"):
            conn.execute(f"DELETE FROM autoorg_inbox_{table} WHERE scope = %s", (SCOPE,))


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--phase", choices=("dispatch", "check"))
    parser.add_argument("--directory", type=Path)
    options = parser.parse_args()
    if not __debug__:
        parser.error("Run without -O or PYTHONOPTIMIZE so interoperability assertions execute")
    dsn = os.environ.get("AUTOORG_PERSISTENCE_POSTGRES_DSN")
    if not dsn or not os.environ.get("AUTOORG_PERSISTENCE_POSTGRES"):
        parser.error("AUTOORG_PERSISTENCE_POSTGRES and AUTOORG_PERSISTENCE_POSTGRES_DSN are required; run scripts/verify_persistence.py")
    if options.phase == "dispatch":
        python_phase(options.directory, dsn)
        return
    if options.phase == "check":
        python_check(dsn)
        return
    reset(dsn)
    env = dict(os.environ)
    env["PYTHONPATH"] = os.pathsep.join(filter(None, [str(ROOT / "src/python/autoorg-core"), str(ROOT / "src/langgraph"), env.get("PYTHONPATH")]))
    with tempfile.TemporaryDirectory(prefix="autoorg-inbox-interop-") as directory:
        dotnet = ["dotnet", "run", "--file", "scripts/verify_inbox_interop.cs", "--"]
        for command in (dotnet + ["admit", directory],
                        [sys.executable, __file__, "--phase", "dispatch", "--directory", directory],
                        dotnet + ["dispatch", directory],
                        [sys.executable, __file__, "--phase", "check"]):
            subprocess.run(command, cwd=ROOT, env=env, check=True, timeout=600)


if __name__ == "__main__":
    main()
