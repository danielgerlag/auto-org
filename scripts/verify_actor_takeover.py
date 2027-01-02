"""Postgres crash barriers for both actor engines. No provider credentials in trace files."""
import argparse
from contextlib import contextmanager
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import subprocess
import sys
import time
import uuid

import psycopg
from psycopg.conninfo import make_conninfo
from autoorg_core.backends.postgres import PostgresActorStateStore
from autoorg_core.actor_store import serialize_actor_entry
from autoorg_core.kernel import ActorInstanceState

PROJECT = Path(__file__).resolve().parents[1] / "tests/ActorTakeover"
DOTNET = ["dotnet", str(PROJECT / "bin/Debug/net10.0/ActorTakeover.dll")]
PEERS = {"maf": DOTNET, "python": [sys.executable, str(PROJECT / "worker.py")]}


def check(ok, message):
    if not ok:
        raise AssertionError(message)


@contextmanager
def isolated_store():
    schema = "handoff_" + uuid.uuid4().hex
    env = os.environ.copy()
    dsn = env["AUTOORG_PERSISTENCE_POSTGRES_DSN"]
    with psycopg.connect(dsn, autocommit=True) as connection:
        connection.execute(f"CREATE SCHEMA {schema}")
        try:
            env["AUTOORG_PERSISTENCE_POSTGRES"] += ";Search Path=" + schema
            env["AUTOORG_PERSISTENCE_POSTGRES_DSN"] = make_conninfo(dsn, options="-c search_path=" + schema)
            yield env, PostgresActorStateStore(env["AUTOORG_PERSISTENCE_POSTGRES_DSN"])
        finally:
            connection.execute(f"DROP SCHEMA {schema} CASCADE")


def run_case(directory, writer, reader, phase, env, store):
    directory.mkdir(parents=True)
    (directory / "bindings.toml").touch()
    subprocess.run(DOTNET + ["bundle"], check=True, cwd=directory, timeout=30)
    key = writer + "-" + phase
    store.save_state("Desk", key, ActorInstanceState({"count": 0}, effect_ledger={"prior-operation"}, actor_version="1.0"))
    attempts = []
    applied = {}

    def trace(**data):
        with (directory / "trace.jsonl").open("a") as log:
            print(json.dumps(data), file=log)

    def snapshot(stage):
        entry = serialize_actor_entry(store.load_one("Desk", key))
        trace(stage=stage, entry=entry)
        check(entry["state"]["fields"]["count"] == 1 and entry["state"]["processed_ids"] == ["input-" + key],
              "Lost processed identity or duplicate transition")
        check(entry["state"].get("effect_ledger") == ["prior-operation"], "Lost effect ledger")
        return entry

    def run(runtime, mode):
        with (directory / (runtime + "-" + mode + ".log")).open("a") as log:
            proc = subprocess.Popen(PEERS[runtime] + [mode, key], env=env, cwd=directory,
                                    stdin=subprocess.PIPE, stdout=log, stderr=subprocess.STDOUT)
            deadline = time.monotonic() + 90
            try:
                while proc.poll() is None:
                    if time.monotonic() > deadline:
                        raise TimeoutError(f"{key} at {mode}")
                    if mode == phase and (directory / "barrier").exists():
                        check(phase != "lost", "Expected an in-flight call")
                        break
                    requests = directory / "requests.jsonl"
                    records = requests.read_text().splitlines(True) if requests.exists() else []
                    if len(records) <= len(attempts) or not records[len(attempts)].endswith("\n"):
                        time.sleep(.03)
                        continue
                    req = json.loads(records[len(attempts)])
                    check(req["pid"] == proc.pid and req["key"], "Unexpected caller or missing key")
                    n = req["n"]
                    attempts.append(n)
                    check(applied.setdefault(req["key"], n) == n, "Idempotency key reused for another effect")
                    trace(stage=mode, request=req, applied=applied.copy())
                    if mode == "lost":
                        break  # Receiver applied the call. Kill before acknowledging.
                    if mode == "recover" and phase == "lost" and n == 1:
                        batch = snapshot("claimed")["pending_batches"][0]
                        old = (directory / "lease-lost").read_text()
                        check(not store.try_checkpoint_batch("Desk", key, batch["batch_id"], old, 2),
                              "Stale owner advanced the successor's cursor")
                    fail = phase == "partial" and n == 2 and attempts.count(2) <= 2
                    if fail:
                        (directory / "failed").touch()
                    proc.stdin.write(b"fail\n" if fail else b"ok\n")
                    proc.stdin.flush()
                if mode == phase:
                    check(proc.poll() is None, f"Owner missed {phase} barrier. See {log.name}")
                    proc.kill()
                    proc.wait(timeout=10)
                else:
                    check(proc.returncode == 0, f"Peer failed. See {log.name}")
            finally:
                if proc.poll() is None:
                    proc.kill()
                    proc.wait(timeout=10)
                proc.stdin.close()

    run(writer, phase)
    initial = snapshot("after kill")
    batch, = initial["pending_batches"]
    effects = batch["effects"]
    def validate(entry):
        pending, = entry["pending_batches"]
        check(entry["state"]["processed_ids"] == ["input-" + key], "Missing processed ID")
        check(pending["input_envelope_id"] == "input-" + key and pending["correlation_id"] == key,
              "Lost input correlation")
        check(pending["effects"] == effects and len({e["effect_id"] for e in effects}) == 3,
              "Effect identity changed")
        check(pending.get("delivered_through", 0) == int(phase == "partial"), "Wrong committed prefix")
        check(pending["effects"][2]["envelope"]["root_envelope_id"] == "input-" + key, "Lost root ID")
        if phase == "partial":
            check(not pending.get("never_sent") and
                  datetime.fromisoformat(pending["first_failed_at_utc"]) ==
                  datetime.fromisoformat(batch["first_failed_at_utc"]), "Lost ambiguous failure age")

    validate(initial)
    for field in ("processed_ids", "delivered_through"):
        broken = json.loads(json.dumps(initial))
        if field == "processed_ids":
            broken["state"][field] = []
        else:
            broken["pending_batches"][0][field] = 2
        try:
            validate(broken)
        except AssertionError:
            continue
        raise AssertionError(f"Undetected corruption of {field}")

    pending = batch
    for recovery in range(2 if phase == "partial" else 1):
        deadline = time.monotonic() + 30
        while not any(row.key == key for row in store.load_stale_pending_outboxes(0)):
            check(time.monotonic() < deadline, "Orphaned work never became recoverable")
            time.sleep(.1)
        if phase == "partial":
            check(datetime.now(timezone.utc) >= datetime.fromisoformat(pending["next_attempt_at_utc"]),
                  "Premature retry")
        run(reader, "recover")
        if phase == "partial" and recovery == 0:
            retry = snapshot("peer lost response")
            validate(retry)
            pending, = retry["pending_batches"]
            check(pending["attempts"] == 2, "Lost retry count")
    after = snapshot("after takeover")
    check(not after["pending_batches"] and initial["state"] == after["state"], "Incomplete or destructive recovery")
    run(writer, "duplicate")
    check(snapshot("duplicate") == after, "Duplicate changed durable state")
    check(attempts == {"commit": [1, 2], "lost": [1, 1, 2], "partial": [1, 2, 2, 2]}[phase], "Wrong retry order")
    check(applied == {e["idempotency_key"]: e["args"]["n"] for e in effects[:2]}, "Changed operation identity")
    print(f"PASS {writer} -> {reader} -> {writer} at {phase}", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--report-dir", type=Path, required=True)
    args = parser.parse_args()
    subprocess.run(["dotnet", "build", str(PROJECT)], check=True)
    with isolated_store() as (env, store):
        completed = 0
        for writer, reader in [("maf", "python"), ("python", "maf")]:
            for phase in ("commit", "lost", "partial"):
                run_case(args.report_dir.resolve() / f"{writer}-{phase}", writer, reader, phase, env, store)
                completed += 1
        check(completed == 6, "Missing takeover cases")


if __name__ == "__main__":
    main()
