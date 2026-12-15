#!/usr/bin/env python3
"""Verify the durable ingress inbox across runtimes on one shared store (Postgres schema, Azure Table, or Cosmos DB
container), in fresh processes: .NET admits and Python dispatches, then Python admits and .NET dispatches. Receipt ids,
entry documents, lanes, and fencing must agree."""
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
BACKENDS = {
    "postgres": ("AUTOORG_PERSISTENCE_POSTGRES", "AUTOORG_PERSISTENCE_POSTGRES_DSN"),
    "azure_table": ("AUTOORG_PERSISTENCE_AZURE",),
    "cosmos": ("AUTOORG_PERSISTENCE_COSMOS",),
}
TABLE = "InboxInterop"
BIG_SCOPE = "InboxInteropBig"
COSMOS_DATABASE, COSMOS_CONTAINER = "autoorg-interop", "inbox-interop"


def open_store(backend: str):
    """The same physical inbox the .NET phase opens (`scripts/verify_inbox_interop.cs`)."""
    if backend == "postgres":
        from autoorg_core.backends.postgres import PostgresInboxStore
        return PostgresInboxStore(os.environ["AUTOORG_PERSISTENCE_POSTGRES_DSN"])
    from autoorg_core.inbox_documents import DocumentInboxStore
    if backend == "azure_table":
        from autoorg_core.backends.azure_storage import AzureTableInboxDocumentStore
        return DocumentInboxStore(AzureTableInboxDocumentStore(os.environ["AUTOORG_PERSISTENCE_AZURE"], TABLE))
    from autoorg_core.backends.cosmos import CosmosInboxDocumentStore
    return DocumentInboxStore(CosmosInboxDocumentStore({
        "connection_string": os.environ["AUTOORG_PERSISTENCE_COSMOS"], "database": COSMOS_DATABASE,
        "inbox_container": COSMOS_CONTAINER}))


def body(envelope_id: str) -> str:
    return hashlib.sha256(f"body-{envelope_id}".encode("utf-8")).hexdigest()


def big_text() -> str:
    """About 1 MiB as a request body: CJK, HTML-sensitive, quote, backslash, and emoji text (`BigText()` in .NET)."""
    return "\u6771\u4eac<&>'+\"\\\U0001F600" * 55_186


def admit_big(store, envelope_id: str) -> None:
    from autoorg_core.ingress_inbox import InboxAdmission, InboxAdmitDecision, InboxEntry, InboxLimits, hash_receipt, now_ms
    from autoorg_core.kernel import OrgEnvelope
    env = OrgEnvelope(envelope_id, f"c-{envelope_id}", "Client", "Counter", "Ping", {"text": big_text(), "n": 1})
    entry = InboxEntry(BIG_SCOPE, env, "B", 0, InboxAdmission(now_ms(), "python-pod", body(envelope_id)), hash_receipt(envelope_id))
    assert store.try_admit(entry, InboxLimits(10, 10)).decision == InboxAdmitDecision.ADMITTED
    # A 1 MiB echo of it as an output (`AdmitBig` in .NET).
    from autoorg_core.ingress_inbox import InboxOutput
    store.append_output(BIG_SCOPE, InboxOutput(f"out-{envelope_id}", f"c-{envelope_id}", "Counter", "Echoed",
                                               {"text": big_text(), "n": 1}, now_ms(), envelope_id))


def check_big(store, backend: str, envelope_id: str) -> None:
    """The other runtime's large entry reads back intact, and its payload document matches this runtime's bytes."""
    entry = store.get(BIG_SCOPE, envelope_id)
    assert entry is not None and entry.envelope.payload == {"text": big_text(), "n": 1}, envelope_id
    if backend != "postgres":
        from autoorg_core.ingress_inbox import serialize_payload, sha256_hex
        doc = store._docs.read(store.lane_pk(BIG_SCOPE, "B"), store.entry_id(envelope_id))
        assert doc.str("payloadHash") == sha256_hex(serialize_payload(entry.envelope.payload))[:32], "payload JSON differs between runtimes"
    (output,) = store.list_outputs(BIG_SCOPE, f"c-{envelope_id}", 0)
    assert (output.payload, output.root_envelope_id) == ({"text": big_text(), "n": 1}, envelope_id), f"1 MiB output of {envelope_id}"


def python_phase(directory: Path, backend: str) -> None:
    from autoorg import AutoOrgLangGraphEngine
    from autoorg_core.ingress_inbox import IngressInbox, IngressSubmission, InboxOutcome, InboxStatus
    from autoorg_core.kernel import OrgEnvelope

    bundle = json.loads((directory / "bundle.json").read_text(encoding="utf-8"))
    dotnet = json.loads((directory / "receipts.json").read_text(encoding="utf-8"))
    store = open_store(backend)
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
            check_big(store, backend, "big-dotnet")
            admit_big(store, "big-python")
        finally:
            store.close()
    print(f"Python inbox interop dispatch ({backend}): drained 3 .NET-admitted entries in FIFO order, read a 1 MiB .NET entry and output, "
          "and admitted 3 entries plus a 1 MiB one (and output) for .NET.", flush=True)


def python_check(backend: str) -> None:
    from autoorg_core.ingress_inbox import InboxStatus

    store = open_store(backend)
    try:
        for envelope_id in ("P-1", "P-2", "P-3"):
            entry = store.get(SCOPE, envelope_id)
            assert entry.status == InboxStatus.COMPLETED and entry.executed_pod == "dotnet-pod", (envelope_id, entry)
        stats = store.stats(SCOPE)
        assert (stats.depth, stats.lanes) == (0, 0), stats
        if backend != "postgres":  # Postgres rows are cleared by the next run's reset
            assert store.delete_scope(BIG_SCOPE) == 2
    finally:
        store.close()
    print(f"Python inbox interop check ({backend}): .NET-written entries parse and every lane was garbage-collected.", flush=True)


def reset(backend: str) -> None:
    if backend == "postgres":
        import psycopg
        dsn = os.environ["AUTOORG_PERSISTENCE_POSTGRES_DSN"]
        open_store(backend).close()
        with psycopg.connect(dsn, autocommit=True) as conn:
            for table in ("entries", "lanes", "outputs", "scopes"):
                conn.execute(f"DELETE FROM autoorg_inbox_{table} WHERE scope = ANY(%s)", ([SCOPE, BIG_SCOPE],))
    else:
        store = open_store(backend)
        store.delete_scope(SCOPE)
        store.delete_scope(BIG_SCOPE)
        store.purge_expired(0, 10_000)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--phase", choices=("dispatch", "check"))
    parser.add_argument("--directory", type=Path)
    parser.add_argument("--backend", choices=tuple(BACKENDS), default="postgres")
    options = parser.parse_args()
    if not __debug__:
        parser.error("Run without -O or PYTHONOPTIMIZE so interoperability assertions execute")
    missing = [name for name in BACKENDS[options.backend] if not os.environ.get(name)]
    if missing:
        parser.error(f"{', '.join(missing)} required for --backend {options.backend}; run scripts/verify_persistence.py")
    if options.phase == "dispatch":
        python_phase(options.directory, options.backend)
        return
    if options.phase == "check":
        python_check(options.backend)
        return
    reset(options.backend)
    env = dict(os.environ)
    env["PYTHONPATH"] = os.pathsep.join(filter(None, [str(ROOT / "src/python/autoorg-core"), str(ROOT / "src/langgraph"), env.get("PYTHONPATH")]))
    with tempfile.TemporaryDirectory(prefix="autoorg-inbox-interop-") as directory:
        dotnet = ["dotnet", "run", "--file", "scripts/verify_inbox_interop.cs", "--"]
        backend = ["--backend", options.backend]
        for command in (dotnet + ["admit", directory, options.backend],
                        [sys.executable, __file__, "--phase", "dispatch", "--directory", directory, *backend],
                        dotnet + ["dispatch", directory, options.backend],
                        [sys.executable, __file__, "--phase", "check", *backend]):
            subprocess.run(command, cwd=ROOT, env=env, check=True, timeout=600)


if __name__ == "__main__":
    main()
