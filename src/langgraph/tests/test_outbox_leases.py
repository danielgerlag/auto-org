"""Deterministic interleavings for persisted batch ownership."""
from asyncio import CancelledError
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from datetime import datetime, timezone
import threading
import time
from types import SimpleNamespace
from unittest.mock import Mock

import pytest

from autoorg import outbox_leases
from autoorg_core import actor_store
from autoorg_core.actor_store import InMemoryActorStateStore, SqliteActorStateStore, materialize_batch
from autoorg_core.kernel import ActorInstanceState, OrgEnvelope
from autoorg_core.outbox_retry import BatchFailure


def _commit(store, key):
    batch = materialize_batch("Org", "Worker", key, OrgEnvelope("in", "corr", "Client", "Worker", "Start", {}),
                              ActorInstanceState({}), [{"kind": "escalate", "role": "R", "reason": "x"}], [],
                              "a" * 64, [], None)
    store.commit("Worker", key, ActorInstanceState({}), batch)
    return batch


@pytest.fixture(params=["memory", "sqlite"])
def delivery(request, tmp_path):
    store = InMemoryActorStateStore() if request.param == "memory" else SqliteActorStateStore(tmp_path / "actor.db")
    batch = _commit(store, "key")
    ids = ("Worker", "key", batch["batch_id"])
    leases = outbox_leases.OutboxDeliveryLeases(
        store, Mock(), "Org", is_stateless=lambda name: name == "Transient", record_flight=Mock(), retry=Mock(),
    )
    try:
        yield store, leases, batch, ids
    finally:
        leases.close()
        store.release_batch_claim(*ids, "replacement")


@contextmanager
def _pause_store(monkeypatch, store, method, *, background=False):
    entered, resume, done = (threading.Event() for _ in range(3))
    original = getattr(store, method)

    def blocked(actor, key, *args, **kwargs):
        renewing = threading.current_thread().name == "aorg-outbox-lease"
        if key != "key" or renewing != background:
            return original(actor, key, *args, **kwargs)
        entered.set()
        assert resume.wait(10)
        try:
            return original(actor, key, *args, **kwargs)
        finally:
            done.set()

    with monkeypatch.context() as patch:
        patch.setattr(store, method, blocked)
        try:
            yield entered, resume, done
        finally:
            resume.set()


def _observe_drain(monkeypatch, leases):
    closing = threading.Event()
    original = leases._drain

    def drain(lease, acknowledge):
        if lease.key == "key":
            closing.set()
        return original(lease, acknowledge)

    monkeypatch.setattr(leases, "_drain", drain)
    return closing


@pytest.mark.parametrize("operation", ["release", "release_thread", "acknowledge", "close"])
def test_terminal_operation_drains_background_claim(delivery, monkeypatch, operation):
    store, leases, batch, ids = delivery
    leases.duration = 3
    closing = _observe_drain(monkeypatch, leases)
    args = {"close": (), "release_thread": ("t",)}.get(operation, ids)
    with ThreadPoolExecutor() as pool, _pause_store(monkeypatch, store, "try_claim_batch", background=True) as barrier:
        entered, resume, done = barrier
        assert leases.try_acquire("Worker", "key", batch, "t")
        assert entered.wait(5)
        # No network I/O under the dictionary guard. Another key can complete a turn.
        other = _commit(store, "other")
        assert leases.try_acquire("Worker", "other", other, "another")
        assert leases.owns("Worker", "other", other["batch_id"], "corr", "another", verify=True)
        leases.release_thread("another")

        terminal = pool.submit(getattr(leases, operation), *args)
        assert closing.wait(5) and not terminal.done()
        assert not leases.owns(*ids, "corr", "t")
        assert not leases.try_acquire("Worker", "key", batch, "next")
        resume.set()
        assert done.wait(5)
        result = terminal.result(timeout=5)

    assert leases._lookup(*ids) is None
    assert not store._is_batch_claimed_by(*ids, leases.owner)
    pending = store.load_one("Worker", "key").pending_batches
    if operation == "acknowledge":
        assert result and pending == []
        leases.internal_delivery.mark_acknowledged.assert_called_once_with(leases.local_id(*ids))
    else:
        assert [b["batch_id"] for b in pending] == [ids[2]]
        assert store.try_claim_batch(*ids, "replacement", 60)
        if operation == "close":
            assert not leases._lease_renewer.is_alive()


def test_busy_checkpoint_does_not_delay_renewal_of_another_parked_key(delivery, monkeypatch):
    store, leases, batch, ids = delivery
    leases.duration = 3
    now = time.time()
    clock = SimpleNamespace(time=lambda: now, monotonic=time.monotonic)
    monkeypatch.setattr(actor_store, "time", clock)
    monkeypatch.setattr(outbox_leases, "time", clock)
    tick, verifying, renewed = (threading.Event() for _ in range(3))
    original = leases._renew

    def observe(lease, *, verify=False):
        if verify:
            verifying.set()
        elif lease.key == "key":
            assert tick.wait(10)  # The first key must already be busy when the renewer visits it.
        kept = original(lease, verify=verify)
        if lease.key == "other" and kept:
            renewed.set()
        return kept

    monkeypatch.setattr(leases, "_renew", observe)
    assert leases.try_acquire("Worker", "key", batch, "t")
    other = _commit(store, "other")
    assert leases.try_acquire("Worker", "other", other, "parked")
    with ThreadPoolExecutor() as pool, _pause_store(monkeypatch, store, "try_checkpoint_batch") as barrier:
        entered, resume, _ = barrier
        checkpoint = pool.submit(leases.checkpoint, *ids, 1)
        assert entered.wait(5)
        verify = pool.submit(leases.owns, *ids, "corr", "t", verify=True)
        assert verifying.wait(5)
        now += 2
        tick.set()
        assert renewed.wait(5)
        assert not checkpoint.done() and not verify.done()
        resume.set()
        assert checkpoint.result(timeout=5) and verify.result(timeout=5)

    now += 2  # Past the original lease but within the renewal window.
    assert not store.try_claim_batch("Worker", "other", other["batch_id"], "replacement", 60)
    leases._record_flight.assert_not_called()


@pytest.mark.parametrize("verify", [False, True])
def test_shutdown_during_initial_claim_or_parked_verification(delivery, monkeypatch, verify):
    store, leases, batch, ids = delivery
    closing = _observe_drain(monkeypatch, leases)
    if verify:
        assert leases.try_acquire("Worker", "key", batch, "parked")
    with ThreadPoolExecutor() as pool, _pause_store(monkeypatch, store, "try_claim_batch") as barrier:
        entered, resume, done = barrier
        if verify:
            result = pool.submit(leases.owns, *ids, "corr", "parked", verify=True)
        else:
            result = pool.submit(leases.try_acquire, "Worker", "key", batch, "parked")
        assert entered.wait(5)
        assert leases.owns(*ids, "corr", "parked") is verify
        shutdown = pool.submit(leases.close)
        assert closing.wait(5) and not shutdown.done()
        resume.set()
        assert done.wait(5)
        assert not result.result(timeout=5)
        shutdown.result(timeout=5)
    assert not leases.owns(*ids, "corr", "parked", verify=True)
    assert not store._is_batch_claimed_by(*ids, leases.owner)
    assert store.try_claim_batch(*ids, "replacement", 60)


def test_old_callbacks_cannot_touch_same_engine_successor(delivery, monkeypatch):
    store, leases, batch, ids = delivery
    assert leases.try_acquire("Worker", "key", batch, "first")
    snapshot = leases._lookup(*ids)
    with ThreadPoolExecutor() as pool, _pause_store(monkeypatch, store, "release_batch_claim") as barrier:
        entered, resume, done = barrier
        release = pool.submit(leases.release_thread, "first")
        assert entered.wait(5)
        assert not leases.try_acquire("Worker", "key", batch, "second")
        resume.set()
        assert done.wait(5)
        release.result(timeout=5)

    assert leases.try_acquire("Worker", "key", batch, "second")
    with monkeypatch.context() as patch:
        claim = Mock(wraps=store.try_claim_batch)
        patch.setattr(store, "try_claim_batch", claim)
        assert not leases._renew(snapshot)
        leases._finish(snapshot)
        claim.assert_not_called()
    assert store._is_batch_claimed_by(*ids, leases.owner)
    assert not leases.owns(*ids, "corr", "first", verify=True)
    assert leases.owns(*ids, "corr", "second", verify=True)


@pytest.mark.parametrize("completed", [False, True])
def test_expired_lease_cannot_displace_or_reclaim_after_successor(delivery, monkeypatch, completed):
    store, leases, batch, ids = delivery
    now = time.time()
    clock = SimpleNamespace(time=lambda: now, monotonic=time.monotonic)
    monkeypatch.setattr(actor_store, "time", clock)
    monkeypatch.setattr(outbox_leases, "time", clock)
    assert leases.try_acquire("Worker", "key", batch, "parked")
    snapshot = leases._lookup(*ids)
    now += leases.duration + 1
    assert store.try_claim_batch(*ids, "replacement", 60)
    if completed:
        assert store.acknowledge(*ids, owner="replacement")
    else:
        assert not leases.checkpoint(*ids, 1)
        assert leases.record_failure(*ids, BatchFailure("late", datetime.now(timezone.utc), None)) is None
    assert not leases._renew(snapshot)
    assert not leases.acknowledge(*ids)
    leases.release_thread("parked")
    assert not store._is_batch_claimed_by(*ids, leases.owner)
    assert store._is_batch_claimed_by(*ids, "replacement") is not completed
    assert len(store.load_one("Worker", "key").pending_batches) == (0 if completed else 1)
    leases._record_flight.assert_called_once()


def test_cancelled_acquisition_releases_even_if_store_already_claimed(delivery, monkeypatch):
    store, leases, batch, ids = delivery
    original = store.try_claim_batch

    def cancel(*args):
        assert original(*args)
        raise CancelledError

    monkeypatch.setattr(store, "try_claim_batch", cancel)
    assert leases.try_acquire("Transient", "key", batch, "t")
    assert leases.owns("Transient", "key", ids[2], "corr", "t", verify=True)
    with pytest.raises(CancelledError):
        leases.try_acquire("Worker", "key", batch, "t")
    assert leases._lookup(*ids) is None
    assert not store._is_batch_claimed_by(*ids, leases.owner)
    assert original(*ids, "replacement", 60)


def test_dead_letter_retires_snapshot_with_its_store_claim(delivery):
    store, leases, batch, ids = delivery
    assert leases.try_acquire("Worker", "key", batch, "t")
    snapshot = leases._lookup(*ids)
    assert leases.record_failure(*ids, BatchFailure("permanent", datetime.now(timezone.utc), None))["dead"]
    assert not leases._renew(snapshot)
    assert not store._is_batch_claimed_by(*ids, leases.owner)
    assert store.load_one("Worker", "key").pending_batches[0]["dead"]


def test_acknowledgement_error_keeps_batch_available_for_recovery(delivery, monkeypatch):
    store, leases, batch, ids = delivery
    assert leases.try_acquire("Worker", "key", batch, "t")
    monkeypatch.setattr(store, "acknowledge", Mock(side_effect=OSError("disconnected")))
    with pytest.raises(OSError, match="disconnected"):
        leases.acknowledge(*ids)
    assert leases._lookup(*ids) is None
    leases.internal_delivery.mark_acknowledged.assert_not_called()
    assert store.try_claim_batch(*ids, "replacement", 60)
