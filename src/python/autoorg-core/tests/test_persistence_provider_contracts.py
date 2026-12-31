"""Provider-only contracts; AUTOORG_RUN_PERSISTENCE=1 makes configuration mandatory."""
from concurrent.futures import ThreadPoolExecutor
import os
import threading
import time
import uuid

import pytest

from inbox_contract import assert_inbox_contract, assert_large_payloads, entry as inbox_entry
from test_persistence_contracts import assert_actor_contract, assert_memory_queries, assert_retry_times, batch_for
from autoorg_core.kernel import ActorInstanceState
from autoorg_core.backends.postgres import (
    PostgresActorStateStore, PostgresThreadStore, PostgresKvMemoryBackend,
    PostgresPgVectorMemoryBackend, PostgresHashLogMemoryBackend,
)
from autoorg_core.backends.azure_storage import (
    AzureBlobMemoryBackend, AzureTableActorStateStore, AzureTableMemoryBackend,
)


def configured(name):
    value = os.environ.get(name)
    if not value:
        if os.environ.get("AUTOORG_RUN_PERSISTENCE") == "1":
            pytest.fail(f"{name} must be configured when AUTOORG_RUN_PERSISTENCE=1")
        pytest.skip(f"Provider not configured: {name}")
    return value


@pytest.fixture
def postgres():
    return configured("AUTOORG_PERSISTENCE_POSTGRES_DSN")


@pytest.fixture
def azure():
    return configured("AUTOORG_PERSISTENCE_AZURE")


def document_inbox_contract(make_docs, scope):
    """The shared inbox contract across two replicas plus payloads at the 1 MiB ingress cap on one document store."""
    from autoorg_core.inbox_documents import DocumentInboxStore
    replica_a, replica_b = DocumentInboxStore(make_docs()), DocumentInboxStore(make_docs())
    assert_inbox_contract(replica_a, replica_b, scope)
    assert_large_payloads(replica_a, replica_b, scope + "-big")


def test_azure_table_inbox_store_passes_the_inbox_contract_across_replicas(azure):
    from azure.data.tables import TableServiceClient
    from autoorg_core.backends.azure_storage import AzureTableInboxDocumentStore
    table_name = "Inbox" + uuid.uuid4().hex
    try:
        document_inbox_contract(lambda: AzureTableInboxDocumentStore(azure, table_name), "contracts")
    finally:
        TableServiceClient.from_connection_string(azure).delete_table(table_name)


def test_postgres_actor_current_record_append_ack_and_per_batch_age(postgres):
    store = PostgresActorStateStore(postgres)
    actor = "PersistenceContract_" + uuid.uuid4().hex
    try:
        assert_actor_contract(store, actor, "a/b")
        assert_retry_times(store)
        batch = batch_for(actor, "a/b", "overlap")
        start = threading.Barrier(3)
        store.commit(actor, "a/b", ActorInstanceState({"count": 1}), batch)
        def append():
            start.wait()
            PostgresActorStateStore(postgres).commit(actor, "a/b", ActorInstanceState({"count": 2}),
                                                     batch_for(actor, "a/b", "new"))
        def ack():
            start.wait()
            PostgresActorStateStore(postgres).acknowledge(actor, "a/b", batch["batch_id"])
        with ThreadPoolExecutor(2) as pool:
            futures = [pool.submit(append), pool.submit(ack)]
            start.wait(timeout=10)
            for future in futures:
                future.result(timeout=15)
        current = store.load_one(actor, "a/b")
        assert current.state.fields == {"count": 2}
        assert [b["input_envelope_id"] for b in current.pending_batches] == ["new"]
    finally:
        with store._psycopg.connect(postgres) as conn:
            conn.execute("DELETE FROM autoorg_actors WHERE actor_name=%s", (actor,))


@pytest.mark.parametrize("kind", ["actor", "thread"])
def test_postgres_lost_turn_cannot_overwrite_successor(postgres, kind, monkeypatch):
    import psycopg
    from autoorg_core.telemetry import delivery_metrics

    name = "turn_" + uuid.uuid4().hex
    processed = f"__agent_processed__:{name}"
    store = PostgresActorStateStore if kind == "actor" else PostgresThreadStore
    first = store(psycopg.conninfo.make_conninfo(postgres, application_name=name))
    second = store(postgres)
    timings = []
    metrics = delivery_metrics()
    monkeypatch.setattr(metrics, "record_db_lock_wait", lambda s, k: timings.append(("wait", k, s)))
    monkeypatch.setattr(metrics, "record_db_lock_hold", lambda s, k: timings.append(("hold", k, s)))
    with psycopg.connect(postgres, autocommit=True) as admin:
        try:
            with first.acquire_distributed_lock(name, "k"):
                assert admin.execute(
                    "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = %s "
                    "AND pid IN (SELECT pid FROM pg_locks WHERE locktype = 'advisory' AND granted)", (name,)
                ).fetchall() == [(True,)]
                with second.acquire_distributed_lock(name, "k"):
                    if kind == "actor":
                        second.commit(name, "k", ActorInstanceState({"count": 2}), batch_for(name, "k", "winner"))
                    else:
                        second.save(name, "k", [{"winner": True}])
                        second.save(processed, "k", [{"winner": True}])
                if kind == "actor":
                    with pytest.raises(psycopg.OperationalError):
                        first.commit(name, "k", ActorInstanceState({"count": 3}), batch_for(name, "k", "lost"))
                else:
                    for ns in (name, processed):
                        with pytest.raises(psycopg.OperationalError):
                            first.save(ns, "k", [{"winner": False}])
            if kind == "actor":
                current = first.load_one(name, "k")
                assert current.state.fields == {"count": 2}
                assert [b["input_envelope_id"] for b in current.pending_batches] == ["winner"]
            else:
                for ns in (name, processed):
                    assert first.load(ns, "k") == [{"winner": True}]
            assert [(event, k) for event, k, _ in timings] == [(event, kind) for event in ("wait", "wait", "hold", "hold")]
            assert all(seconds >= 0 for _, _, seconds in timings)
        finally:
            if kind == "actor":
                admin.execute("DELETE FROM autoorg_actors WHERE actor_name = %s", (name,))
            else:
                admin.execute("DELETE FROM autoorg_threads WHERE agent_name IN (%s, %s)", (name, processed))


def test_postgres_thread_pair_rolls_back_if_processed_write_fails(postgres):
    import psycopg

    store = PostgresThreadStore(postgres)
    agent = "pair_" + uuid.uuid4().hex
    processed = f"__agent_processed__:{agent}"
    old, new = [{"value": 1}], [{"value": 2}]
    try:
        with store.acquire_distributed_lock(agent, "key"):
            store.save_with_processed(agent, "key", old, old)
            with pytest.raises(psycopg.errors.UntranslatableCharacter):
                store.save_with_processed(agent, "key", new, [{"id": "\0"}])
            assert store.load(agent, "key") == store.load(processed, "key") == old
            store.save_with_processed(agent, "key", new, new)
        assert store.load(agent, "key") == store.load(processed, "key") == new
    finally:
        store.delete(agent, "key")
        store.delete(processed, "key")


def test_postgres_metric_failure_does_not_prevent_release(postgres, monkeypatch):
    from autoorg_core.telemetry import delivery_metrics

    def fail(*args):
        raise RuntimeError("test metric fault")

    store = PostgresActorStateStore(postgres)
    for method in ("record_db_pool_wait", "record_db_lock_wait", "record_db_lock_hold"):
        monkeypatch.setattr(delivery_metrics(), method, fail)
    name = "metrics_" + uuid.uuid4().hex
    with store.acquire_distributed_lock(name, "k"):
        assert store.load_one(name, "k") is None
    with store._psycopg.connect(postgres) as conn:
        assert conn.execute("SELECT pg_try_advisory_xact_lock(hashtext(%s))", (f"autoorg:actor:{name}:k",)).fetchone() == (True,)


def test_postgres_thread_lock_fresh_load_model_tool_save_and_failure_release(postgres):
    first, second = PostgresThreadStore(postgres), PostgresThreadStore(postgres)
    agent = "ThreadContract_" + uuid.uuid4().hex
    entered, attempted, release = threading.Event(), threading.Event(), threading.Event()
    observed = []
    def turn_one():
        with first.acquire_distributed_lock(agent, "key"):
            assert first.load(agent, "key") is None
            entered.set()
            assert release.wait(5)
            first.save(agent, "key", [{"role": "user", "content": "first"}])
    def turn_two():
        assert entered.wait(5)
        attempted.set()
        with second.acquire_distributed_lock(agent, "key"):
            history = second.load(agent, "key")
            observed.extend(history)
            second.save(agent, "key", history + [{"role": "assistant", "content": "second"}])
    try:
        with ThreadPoolExecutor(2) as pool:
            one, two = pool.submit(turn_one), pool.submit(turn_two)
            assert attempted.wait(5)
            assert not two.done()
            release.set()
            one.result(timeout=10)
            two.result(timeout=10)
        assert observed == [{"role": "user", "content": "first"}]
        assert len(first.load(agent, "key")) == 2
        with pytest.raises(RuntimeError, match="model fault"):
            with first.acquire_distributed_lock(agent, "key"):
                raise RuntimeError("model fault")
        with ThreadPoolExecutor(1) as pool:
            def after_fault():
                with second.acquire_distributed_lock(agent, "key"):
                    return second.load(agent, "key")
            assert len(pool.submit(after_fault).result(timeout=5)) == 2
    finally:
        release.set()
        first.delete(agent, "key")


def test_postgres_memory_kv_vectors_curation_and_logs(postgres):
    prefix = "MemoryContract_" + uuid.uuid4().hex
    kv = PostgresKvMemoryBackend(prefix + "_kv", "Kv", postgres)
    vectors = PostgresPgVectorMemoryBackend(prefix + "_vectors", postgres, dimensions=1536)
    log = PostgresHashLogMemoryBackend(prefix + "_log", postgres)
    try:
        for store in (kv, vectors):
            assert_memory_queries(store)
            store.propose("quarantined", "author")
            assert not any("quarantined" in entry for entry in store.read_all())
            assert store.curate_staged() == 1
            assert store.peek_staged() == []
            assert store.curate_staged() == 0
            store.propose("selective", "author")
            store.propose("rejected", "author")
            assert store.curate_staged_at_index(1, False) == 0
            assert store.peek_staged() == [("author", "selective")]
            assert store.curate_staged_at_index(0, True) == 1
            store.propose("matching", "author")
            assert store.curate_matching_staged("matching", "curator") == 1
            assert store.peek_staged() == []
        kv.write_or_append("first", "replacement", "author")
        assert "replacement" in kv.query("first", 1)[0]
        for value in ("old", "middle", "last"):
            log.write_or_append(None, value, "author")
        assert log.query("old", 2) == ["middle", "last"]
        with pytest.raises(ValueError):
            log.propose("not canonical", "author")
        assert log.read_all() == ["old", "middle", "last"]
        assert log.verify_hash_chain()
        faulty = PostgresPgVectorMemoryBackend(prefix + "_faulty", postgres, embed_fn=lambda _: None, dimensions=11)
        faulty.propose("retry me", "author")
        with pytest.raises(ValueError):
            faulty.curate_staged()
        assert faulty.read_all() == []
        assert faulty.peek_staged() == [("author", "retry me")]
        rollback = PostgresPgVectorMemoryBackend(prefix + "_rollback", postgres, dimensions=11)
        rollback.propose("first accepted", "author")
        rollback.propose("fails", "author")
        def sometimes_fail(text):
            if text == "fails":
                raise RuntimeError("embedding fault")
            return [1.0] + [0.0]*10
        rollback._embed_fn = sometimes_fail
        with pytest.raises(RuntimeError, match="embedding fault"):
            rollback.curate_staged()
        assert rollback.read_all() == []
        assert rollback.peek_staged() == [("author", "first accepted"), ("author", "fails")]
    finally:
        with kv._psycopg.connect(postgres) as conn:
            for table in ("autoorg_memory_kv", "autoorg_memory_vectors", "autoorg_memory_staged", "autoorg_audit_log"):
                conn.execute(f"DELETE FROM {table} WHERE store_name LIKE %s", (prefix + "%",))


def test_azure_table_actor_conditional_append_ack(azure):
    from azure.data.tables import TableServiceClient
    table_name = "ActorContract" + uuid.uuid4().hex
    store = AzureTableActorStateStore(azure, table_name)
    try:
        assert_actor_contract(store)
        assert_retry_times(store)
        old = batch_for(input_id="overlap")
        store.commit("Worker", "key", ActorInstanceState({"count": 1}), old)
        start = threading.Barrier(3)
        def append():
            start.wait()
            AzureTableActorStateStore(azure, table_name).commit(
                "Worker", "key", ActorInstanceState({"count": 2}), batch_for(input_id="new"))
        def ack():
            start.wait()
            AzureTableActorStateStore(azure, table_name).acknowledge("Worker", "key", old["batch_id"])
        with ThreadPoolExecutor(2) as pool:
            futures = [pool.submit(append), pool.submit(ack)]
            start.wait(timeout=10)
            for future in futures:
                future.result(timeout=15)
        current = store.load_one("Worker", "key")
        assert current.state.fields == {"count": 2}
        assert [b["input_envelope_id"] for b in current.pending_batches] == ["new"]
    finally:
        TableServiceClient.from_connection_string(azure).delete_table(table_name)


def test_azure_blob_namespaces_quarantine_and_retry_safe_promotion(azure, monkeypatch):
    from azure.storage.blob import BlobServiceClient
    container_name = "persistence-" + uuid.uuid4().hex
    first = AzureBlobMemoryBackend("a/b", "Kv", azure, container_name)
    second = AzureBlobMemoryBackend("a_b", "Kv", azure, container_name)
    try:
        assert_memory_queries(first)
        first.write_or_append("first", "replacement", "author")
        assert len(first.read_all()) == 2
        assert "replacement" in first.query("first", 1)[0]
        second.write_or_append("key", "private", "other")
        first.propose("promote me", "author")
        second.propose("unrelated", "other")
        assert not any("promote me" in entry for entry in first.read_all())
        original = first._container.delete_blob
        def fail(*args, **kwargs):
            raise OSError("delete fault")
        monkeypatch.setattr(first._container, "delete_blob", fail)
        with pytest.raises(OSError, match="delete fault"):
            first.curate_staged()
        assert len(first.read_all()) == 3
        monkeypatch.setattr(first._container, "delete_blob", original)
        assert first.curate_staged() == 1
        assert len(first.read_all()) == 3
        assert first.peek_staged() == []
        assert second.read_all() == ["key=private"]
        assert second.peek_staged() == [("other", "unrelated")]
        first.clear_staged()
        assert second.peek_staged() == [("other", "unrelated")]
    finally:
        BlobServiceClient.from_connection_string(azure).delete_container(container_name)


def test_azure_table_memory_retry_gap_and_kv_query(azure, monkeypatch):
    from azure.data.tables import TableServiceClient
    table_name = "MemoryContract" + uuid.uuid4().hex
    store = AzureTableMemoryBackend("Store", "Kv", azure, table_name)
    try:
        assert_memory_queries(store)
        store.write_or_append("first", "replacement", "author")
        assert len(store.read_all()) == 2
        assert "replacement" in store.query("first", 1)[0]
        store.propose("promote me", "author")
        original = store._table.delete_entity
        def fail(*args, **kwargs):
            raise OSError("delete fault")
        monkeypatch.setattr(store._table, "delete_entity", fail)
        with pytest.raises(OSError, match="delete fault"):
            store.curate_staged()
        monkeypatch.setattr(store._table, "delete_entity", original)
        assert store.curate_staged() == 1
        assert len(store.read_all()) == 3
        assert store.peek_staged() == []
    finally:
        TableServiceClient.from_connection_string(azure).delete_table(table_name)


def test_postgres_inbox_store_passes_the_inbox_contract_across_replicas(postgres):
    import psycopg
    from autoorg_core.backends.postgres import PostgresInboxStore
    from autoorg_core.ingress_inbox import InboxLimits

    scope = "contracts_" + uuid.uuid4().hex
    replica_a, replica_b = PostgresInboxStore(postgres), PostgresInboxStore(postgres)
    try:
        assert_inbox_contract(replica_a, replica_b, scope)
        woken = threading.Event()
        replica_b.start_wakeup_listener(lambda s: woken.set() if s == scope + "-wake" else None)
        time.sleep(0.5)
        replica_a.try_admit(inbox_entry(scope + "-wake", "w1", "W"), InboxLimits(10, 10))
        assert woken.wait(10)
    finally:
        replica_a.close()
        replica_b.close()
        with psycopg.connect(postgres, autocommit=True) as conn:
            for table in ("entries", "lanes", "outputs", "scopes"):
                conn.execute(f"DELETE FROM autoorg_inbox_{table} WHERE scope LIKE %s", (scope + "%",))


def test_postgres_reminder_store_leases_until_complete_and_redelivers_after_crash(postgres):
    import psycopg
    from autoorg_core.backends.postgres import PostgresReminderStore

    actor = "ReminderContract_" + uuid.uuid4().hex
    replica_a, replica_b = PostgresReminderStore(postgres), PostgresReminderStore(postgres)
    replica_a.lease_sec = 0.6
    replica_b.lease_sec = 0.6
    try:
        replica_a.schedule(actor, "k1", "once", "corr-1", 0.0)
        replica_a.schedule(actor, "k1", "tick", "corr-1", 0.0, every_sec=0.4)

        # Crash between claim and dispatch: replica A claims and dies without calling complete().
        first = sorted(replica_a.claim_due(actor), key=lambda t: t.reminder_name)
        assert [(t.reminder_name, t.tick_seq) for t in first] == [("once", 1), ("tick", 1)]
        assert replica_b.claim_due(actor) == []
        assert len(replica_b.list_active(actor)) == 2

        # After lease expiry, replica B recovers the same tick_seq and schedule_id.
        time.sleep(0.75)
        recovered = sorted(replica_b.claim_due(actor), key=lambda t: t.reminder_name)
        assert [(t.reminder_name, t.tick_seq, t.schedule_id) for t in recovered] == [
            (t.reminder_name, t.tick_seq, t.schedule_id) for t in first
        ]

        for tick in recovered:
            replica_b.complete(tick)
        # Re-completing a stale tick is a fenced no-op.
        replica_a.complete(first[0])
        replica_a.complete(first[1])

        active = replica_b.list_active(actor)
        assert [r.reminder_name for r in active] == ["tick"]
        assert active[0].tick_seq == 1

        time.sleep(0.5)
        next_ticks = replica_b.claim_due(actor)
        assert [(t.reminder_name, t.tick_seq) for t in next_ticks] == [("tick", 2)]
        replica_b.complete(next_ticks[0])
    finally:
        replica_a.close()
        replica_b.close()
        with psycopg.connect(postgres, autocommit=True) as conn:
            conn.execute("DELETE FROM autoorg_reminders WHERE actor_name = %s", (actor,))


def test_postgres_owner_fenced_ack_keeps_the_new_holders_claim(postgres):
    store = PostgresActorStateStore(postgres)
    actor = "PersistenceContract_" + uuid.uuid4().hex
    batch = batch_for(actor, "key", "fenced")
    store.commit(actor, "key", ActorInstanceState({"count": 1}), batch)
    assert store.try_claim_batch(actor, "key", batch["batch_id"], "new-holder", 60)
    store.acknowledge(actor, "key", batch["batch_id"], owner="old-holder")
    assert [b["batch_id"] for b in store.load_one(actor, "key").pending_batches] == [batch["batch_id"]]
    assert not store.try_claim_batch(actor, "key", batch["batch_id"], "third", 60)
    store.acknowledge(actor, "key", batch["batch_id"], owner="new-holder")
    assert store.try_claim_batch(actor, "key", batch["batch_id"], "third", 60)
    store.acknowledge(actor, "key", batch["batch_id"])


def test_azure_table_batch_claims_lock_ids_and_lease_fenced_commit(azure):
    import time
    from azure.data.tables import TableServiceClient
    from autoorg_core.actor_store import ActorLeaseLostError
    table_name = "ActorClaims" + uuid.uuid4().hex
    one, two = AzureTableActorStateStore(azure, table_name), AzureTableActorStateStore(azure, table_name)
    try:
        batch = batch_for(input_id="claimed")
        one.commit("Worker", "key", ActorInstanceState({"count": 1}), batch)
        bid = batch["batch_id"]
        assert one.try_claim_batch("Worker", "key", bid, "a", 60)
        assert not two.try_claim_batch("Worker", "key", bid, "b", 60)
        assert two.try_claim_batch("Worker", "key", bid, "a", 60)
        assert two.load_stale_pending_outboxes(0) == []
        two.release_batch_claim("Worker", "key", bid, "b")
        assert not two.try_claim_batch("Worker", "key", bid, "b", 60)
        one.release_batch_claim("Worker", "key", bid, "a")
        assert two.try_claim_batch("Worker", "key", bid, "b", 1)
        time.sleep(1.1)
        assert [e.key for e in one.load_stale_pending_outboxes(0)] == ["key"]
        assert one.try_claim_batch("Worker", "key", bid, "a", 60)
        two.acknowledge("Worker", "key", bid, owner="b")
        assert not two.try_claim_batch("Worker", "key", bid, "b", 60)
        assert [b["batch_id"] for b in one.load_one("Worker", "key").pending_batches] == [bid]
        one.acknowledge("Worker", "key", bid, owner="a")
        assert one.load_one("Worker", "key").pending_batches == []

        tricky = ["\x1flock\x1fk", "k~actor-lock", "k~outbox-claim~b"]
        with one.acquire_distributed_lock("Worker", "k"):
            one.try_claim_batch("Worker", "k", "b", "owner", 60)
            for key in tricky:
                one.commit("Worker", key, ActorInstanceState({"key": key}), None)
            assert sorted(e.key for e in one.load_all() if e.key != "key") == sorted(tricky)

        one.lock_ttl_sec = 0.6
        stale = one.acquire_distributed_lock("Worker", "k")
        stale.__enter__()
        try:
            one.commit("Worker", "k", ActorInstanceState({"count": 1}), None)
            stale._stop.set()  # the holder stalls and its lease lapses
            stale._heartbeat.join()
            time.sleep(0.7)
            with two.acquire_distributed_lock("Worker", "k"):
                two.commit("Worker", "k", ActorInstanceState({"count": 2}), None)
                with pytest.raises(ActorLeaseLostError):
                    one.commit("Worker", "k", ActorInstanceState({"count": 99}), None)
        finally:
            stale.__exit__(None, None, None)
        assert one.load_one("Worker", "k").state.fields == {"count": 2}
    finally:
        TableServiceClient.from_connection_string(azure).delete_table(table_name)


def test_azure_table_threads_keep_documents_larger_than_one_property(azure):
    from azure.data.tables import TableServiceClient
    from autoorg_core.backends.azure_storage import AzureTableThreadStore
    table_name = "Threads" + uuid.uuid4().hex
    store = AzureTableThreadStore(azure, table_name)
    try:
        for history in ([{"content": "a\U0001F600" * 40_000}], [{"content": "short"}]):
            store.save("Agent", "k", history)
            assert AzureTableThreadStore(azure, table_name).load("Agent", "k") == history
    finally:
        TableServiceClient.from_connection_string(azure).delete_table(table_name)
