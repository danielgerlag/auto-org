#!/usr/bin/env python3
"""Measure one more commit and store reload for an actor with a long deduplication history."""
from __future__ import annotations

import argparse
from contextlib import closing
from pathlib import Path
import sqlite3
import statistics
import sys
import tempfile
from time import perf_counter

# Use the checkout under test, even if the active environment has an installed release.
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src/python/autoorg-core"))
from autoorg_core.actor_store import create_actor_state_store
from autoorg_core.bindings import ActorStoreBindingEntry
from autoorg_core.kernel import ActorInstanceState


# Serialized byte counts from the first run (2ec2a44e), independent of host performance.
BASELINE_BYTES = {1_000: 36_177, 10_000: 360_178, 100_000: 3_600_179}


def record_size(backend: str, path: Path) -> int:
    """Measure the stored record itself, outside the timed region. Exclude SQLite pages and indexes."""
    if backend == "json_dir":
        record, = path.glob("*/*.actor.json")
        return record.stat().st_size
    with closing(sqlite3.connect(path)) as db:
        return db.execute("SELECT length(CAST(payload_json AS BLOB)) FROM actor_states").fetchone()[0]


def measure(backend: str, count: int, samples: int) -> tuple[int, float, float]:
    if min(count, samples) < 1:
        raise ValueError("History size and sample count must be positive")
    seed = ActorInstanceState({"n": count - 1}, {f"{i:032x}" for i in range(count - 1)})
    state = seed.clone()
    state.fields["n"] = count
    state.processed_envelope_ids.add(f"{count - 1:032x}")
    path = "actors.db" if backend == "sqlite" else "actors"
    binding = ActorStoreBindingEntry(backend, path)
    commits, reloads = [], []
    for _ in range(samples):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            store = create_actor_state_store(binding, root)
            store.commit("Counter", "A", seed, None)
            start = perf_counter()
            store.commit("Counter", "A", state, None)
            committed = perf_counter()
            entries = create_actor_state_store(binding, root).load_all()
            loaded = perf_counter()
            if len(entries) != 1 or entries[0].state != state:
                raise RuntimeError(f"{backend} failed to restore all {count} processed IDs")
            commits.append((committed - start) * 1000)
            reloads.append((loaded - committed) * 1000)
            size = record_size(backend, root / path)
    return size, statistics.median(commits), statistics.median(reloads)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--samples", type=int, default=5, help="Trials per store and history size (default 5)")
    args = parser.parse_args()
    if args.samples < 1:
        parser.error("--samples must be positive")
    print(f"### Actor history capacity (median, n = {args.samples})\n")
    print("| Store | Processed IDs | Record bytes | Δ bytes vs 2ec2a44e | Commit (ms) | Reopen + load (ms) |")
    print("| --- | ---: | ---: | ---: | ---: | ---: |")
    for count, baseline in BASELINE_BYTES.items():
        for backend in ("json_dir", "sqlite"):
            size, commit, reload = measure(backend, count, args.samples)
            print(f"| {backend} | {count:,} | {size:,} | {size - baseline:+,} | {commit:.2f} | {reload:.2f} |")


if __name__ == "__main__":
    main()
