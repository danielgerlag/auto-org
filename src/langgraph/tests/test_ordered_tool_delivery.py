"""Order irreversible calls across separate committed batches of a stateful instance."""
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
from threading import Event, Lock

import pytest

from autoorg import AutoOrgLangGraphEngine, compute_contract_sha256
from autoorg.delivery.context import DeliverEnvelope
from autoorg_core.actor_store import InMemoryActorStateStore
from autoorg_core.kernel import OrgEnvelope, SINGLETON_KEY
from autoorg_core.outbox_retry import BatchChange, BatchFailure
from langgraph.checkpoint.memory import MemorySaver
from test_actor_persistence import _make_minimal_bundle


def _bundle(kind):
    bundle = _make_minimal_bundle()
    actor = bundle["ir"]["actors"][0]
    body = actor["handlers"][0]["body"]
    tool = body[3]
    tool["args"][0] = {"$type": "member", "target": {"$type": "ident", "name": "p"}, "member": "order_id"}
    body[:] = [body[2], tool]
    if kind != "keyed":
        actor["keyBy"] = None
    if kind == "stateless":
        actor["isStateless"] = True
        actor["stateFields"] = []
        body[:] = [tool]
    bundle["contractSha256"] = compute_contract_sha256(bundle["ir"])
    return bundle


def _env(n, key="A"):
    return OrgEnvelope(f"e{n}", f"c{n}", "Client", "OrderActor", "PayOrder",
                       {"order_id": key, "amount_usd": n})


def _engine(tmp_path, kind, pay, store=None):
    config = tmp_path / "bindings.toml"
    config.write_text('[actors]\nbackend = "sqlite"\npath = "store.db"\n')
    return AutoOrgLangGraphEngine(_bundle(kind), config, actor_store=store, tools={"PayoutApi": pay})


def _concurrent_engine(tmp_path, pay, checkpointer=None):
    config = tmp_path / "bindings.toml"
    config.write_text('[actors]\nbackend = "json_dir"\npath = "actors"\n'
                      '[threads]\nbackend = "json_dir"\npath = "threads"\n'
                      '[delivery]\nretry_backoff_ms = [1, 5]\n')
    bundle = _make_minimal_bundle()
    body = bundle["ir"]["actors"][0]["handlers"][0]["body"]
    body.pop(0)  # The same key can take every input, with a distinct envelope id.
    body[2]["args"][0] = {"$type": "member", "target": {"$type": "ident", "name": "p"}, "member": "order_id"}
    bundle["contractSha256"] = compute_contract_sha256(bundle["ir"])
    return AutoOrgLangGraphEngine(bundle, config, tools={"PayoutApi": pay}, checkpointer=checkpointer)


@pytest.mark.parametrize("same_correlation", [True, False], ids=["same-correlation", "unique-correlations"])
def test_concurrent_submissions_deliver_every_committed_batch(tmp_path, same_correlation):
    entered, release = Event(), Event()
    applied, threads = [], []
    guard = Lock()
    count = 50

    def pay(op, ctx, args):
        n = args["amount_usd"]
        if n == 0:
            entered.set()
            assert release.wait(60)
        with guard:
            applied.append((n, ctx["idempotency_key"]))
        return "ok"

    def submit(engine, n):
        corr = "same" if same_correlation else f"corr-{n}"
        return engine.submit_external(corr, "Client", "OrderActor", "PayOrder",
                                      {"order_id": "A", "amount_usd": n}, envelope_id=f"e{n}")

    with _concurrent_engine(tmp_path, pay) as engine, ThreadPoolExecutor(16) as pool:
        start = engine._deliveries._start

        def track(correlation, thread_id, *args, **kwargs):
            if isinstance(args[0], DeliverEnvelope):
                with guard:
                    threads.append(thread_id)
            return start(correlation, thread_id, *args, **kwargs)

        engine._deliveries._start = track
        head = pool.submit(submit, engine, 0)
        try:
            assert entered.wait(30)
            rest = [pool.submit(submit, engine, n) for n in range(1, count)]
            for future in rest:
                assert "__interrupt__" not in future.result(timeout=30)
            assert len(engine.actor_store.load_one("OrderActor", "A").pending_batches) == count
        finally:
            release.set()
        assert "__interrupt__" not in head.result(timeout=30)
        assert engine.internal_delivery.wait_for_deferred_deliveries(60)
        assert sorted(n for n, _ in applied) == list(range(count))
        assert len({key for _, key in applied}) == count
        assert sorted(o["payload"]["amount_usd"] for o in engine.get_external_outputs()) == list(range(count))
        assert len({o["envelope_id"] for o in engine.get_external_outputs()}) == count
        assert len(set(threads)) == count
        assert engine.actor_store.load_one("OrderActor", "A").pending_batches == []
        assert engine.recover_pending_outboxes() == 0


def test_restart_recovers_all_pending_batches_sharing_a_correlation(tmp_path):
    applied = []

    def pay(op, ctx, args):
        applied.append((args["amount_usd"], ctx["idempotency_key"]))
        return "ok"

    with _concurrent_engine(tmp_path, pay) as first:
        for n in range(12):
            handoff = first.submit_external_with_handoff(OrgEnvelope(
                f"e{n}", "same", "Client", "OrderActor", "PayOrder", {"order_id": "A", "amount_usd": n}))
            assert len(handoff.pending) == 1
        assert not applied
        assert len(first.actor_store.load_one("OrderActor", "A").pending_batches) == 12

    with _concurrent_engine(tmp_path, pay) as restarted:
        assert restarted.recover_pending_outboxes() == 24
        assert sorted(n for n, _ in applied) == list(range(12))
        assert len({key for _, key in applied}) == 12
        assert sorted(o["payload"]["amount_usd"] for o in restarted.get_external_outputs("same")) == list(range(12))
        assert restarted.actor_store.load_one("OrderActor", "A").pending_batches == []
        assert restarted.recover_pending_outboxes() == 0


def test_recovery_while_new_threads_are_checkpointed_does_not_scan_memory_saver(tmp_path, monkeypatch):
    noise_started, release_noise = Event(), Event()
    applied = []

    def pay(op, ctx, args):
        if args["order_id"] == "B":
            noise_started.set()
            assert release_noise.wait(10)
        applied.append(args["amount_usd"])
        return "ok"

    saver = MemorySaver()
    with _concurrent_engine(tmp_path, pay, saver) as engine, ThreadPoolExecutor(2) as pool:
        for n in range(3):
            handoff = engine.submit_external_with_handoff(
                OrgEnvelope(f"e{n}", "recover", "Client", "OrderActor", "PayOrder", {"order_id": "A", "amount_usd": n}))
            assert len(handoff.pending) == 1
        assert len(engine.actor_store.load_one("OrderActor", "A").pending_batches) == 3

        def unstable_list(*args, **kwargs):
            # MemorySaver mutates its defaultdict even on a lookup for an unknown thread.
            saver.get_tuple({"configurable": {"thread_id": "another-thread"}})
            raise RuntimeError("dictionary changed size during iteration")

        monkeypatch.setattr(saver, "list", unstable_list)
        noise = pool.submit(engine.submit_external, "noise", "Client", "OrderActor", "PayOrder",
                            {"order_id": "B", "amount_usd": 99}, "noise")
        try:
            assert noise_started.wait(10)
            assert pool.submit(engine.recover_pending_outboxes).result(timeout=10) == 6
            assert sorted(applied) == [0, 1, 2]
            assert engine.recover_pending_outboxes() == 0
        finally:
            release_noise.set()
        noise.result(timeout=10)
        assert sorted(applied) == [0, 1, 2, 99]
        assert sorted(o["payload"]["amount_usd"] for o in engine.get_external_outputs()) == [0, 1, 2, 99]
        assert engine.actor_store.load_one("OrderActor", "A").pending_batches == []


def test_memory_approval_index_is_shared_by_engines_using_the_same_saver(tmp_path, monkeypatch):
    from test_persistence_delivery import _approval_bundle

    saver, store = MemorySaver(), InMemoryActorStateStore()
    config = tmp_path / "bindings.toml"
    config.write_text("")

    def submit(engine, key):
        return engine.submit_external("corr", "Client", "OrderActor", "PayOrder",
                                      {"order_id": key, "amount_usd": 7}, envelope_id=key)

    with (AutoOrgLangGraphEngine(_approval_bundle(), config, actor_store=store, checkpointer=saver) as first,
          AutoOrgLangGraphEngine(_approval_bundle(), config, actor_store=store, checkpointer=saver) as second):
        monkeypatch.setattr(saver, "list", lambda *args, **kwargs: pytest.fail("memory saver was scanned"))
        assert "__interrupt__" in submit(first, "A")
        assert "__interrupt__" in submit(first, "B")
        assert sorted(r["key"] for r in second.pending_role_task_requests("corr")) == ["A", "B"]
        assert second.recover_pending_outboxes() == 0
        first.resume_role_task("corr", {"response": {"approved": True}}, match={"key": "B"})
        assert [r["key"] for r in second.pending_role_task_requests("corr")] == ["A"]
        assert store.load_one("OrderActor", "B").state.fields["paid"]
        assert not store.load_one("OrderActor", "A").state.fields["paid"]
        first.resume_role_task("corr", {"response": {"approved": True}})
        assert not second.pending_role_task_requests("corr")


@pytest.mark.parametrize("kind", ["keyed", "singleton", "stateless"])
def test_slow_write_does_not_block_turns_or_other_keys(tmp_path, kind):
    entered, release = Event(), Event()
    applied = []

    def pay(op, ctx, args):
        n = args["amount_usd"]
        if n == 1:
            entered.set()
            assert release.wait(10)
        applied.append(n)
        return "ok"

    with _engine(tmp_path, kind, pay) as engine, ThreadPoolExecutor(2) as workers:
        def submit(n, key="A"):
            handoff = engine.submit_external_with_handoff(_env(n, key))
            engine.deliver_pending(handoff)
            return handoff

        first = workers.submit(submit, 1)
        try:
            assert entered.wait(10)
            second = workers.submit(submit, 2).result(timeout=5)
            if kind == "stateless":
                assert applied == [2]
                assert not engine.actor_store.load_all()
            else:
                assert second.incomplete and applied == []
                key = SINGLETON_KEY if kind == "singleton" else "A"
                assert engine.get_actor_state("OrderActor", key)["amount"] == 2
                if kind == "keyed":
                    submit(3, "B")
                    assert applied == [3]
        finally:
            release.set()
        first.result(timeout=10)
        # Fresh delivery must make progress even when no background reaper was started.
        assert engine.internal_delivery.wait_for_deferred_deliveries(10)
        assert applied == {"keyed": [3, 1, 2], "singleton": [1, 2], "stateless": [2, 1]}[kind]


@pytest.mark.parametrize("kind", ["keyed", "singleton"])
@pytest.mark.parametrize("lost_response", [False, True])
@pytest.mark.usefixtures("retries_without_waiting")
def test_restart_after_failure_retries_head_before_next_write(tmp_path, kind, lost_response):
    attempts, applied, seen = [], [], set()

    def pay(op, ctx, args):
        n, token = args["amount_usd"], ctx["idempotency_key"]
        attempts.append((n, token))
        if len(attempts) == 1 and not lost_response:
            raise RuntimeError("offline")
        if token not in seen:
            seen.add(token)
            applied.append(n)
        if len(attempts) == 1:
            raise RuntimeError("lost response")
        return "ok"

    with _engine(tmp_path, kind, pay) as engine:
        first = engine.submit_external_with_handoff(_env(1))
        with pytest.raises(RuntimeError, match="offline|lost response"):
            engine.deliver_pending(first)
        duplicate = engine.submit_external_with_handoff(_env(1))
        assert duplicate.incomplete
        second = engine.submit_external_with_handoff(_env(2))
        engine.deliver_pending(second)
        assert second.incomplete and len(attempts) == 1
    with _engine(tmp_path, kind, pay) as restarted:
        assert restarted.recover_pending_outboxes() == 2
        assert [n for n, _ in attempts] == [1, 1, 2]
        assert attempts[0] == attempts[1]
        assert applied == [1, 2]
        assert restarted.recover_pending_outboxes() == 0


@pytest.mark.parametrize("discard", [False, True])
def test_reaper_cannot_skip_a_leased_or_dead_head(tmp_path, discard):
    store = InMemoryActorStateStore()
    applied = []

    def pay(op, ctx, args):
        applied.append(args["amount_usd"])
        return "ok"

    with _engine(tmp_path, "keyed", pay, store) as engine:
        engine.submit_external_with_handoff(_env(1))
        engine.submit_external_with_handoff(_env(2))
        head = store.load_one("OrderActor", "A").pending_batches[0]["batch_id"]
        assert store.try_claim_batch("OrderActor", "A", head, "another", 60)
        assert engine.recover_pending_outboxes() == 0
        store.record_batch_failure("OrderActor", "A", head, BatchFailure("poison", datetime.now(timezone.utc), None))
        assert engine.recover_stale_distributed_outboxes(0) == 0
        assert applied == []
        if discard:
            assert store.discard_dead_batch("OrderActor", "A", head)
        else:
            assert engine.requeue_dead_outbox_batch(head).change is BatchChange.DONE
        engine.recover_pending_outboxes()
        assert applied == ([2] if discard else [1, 2])


@pytest.mark.parametrize("kind", ["keyed", "stateless"])
def test_only_persisted_batches_survive_an_interrupted_dispatch(tmp_path, kind):
    def crash(*_):
        raise RuntimeError("interrupted before write")

    with _engine(tmp_path, kind, crash) as owner:
        if kind == "keyed":
            # Stop at commit, before the delivery pool receives the batch.
            assert owner.submit_external_with_handoff(_env(1)).pending
        else:
            # A stateless handoff runs the transient batch inline.
            with pytest.raises(RuntimeError, match="interrupted before write"):
                owner.submit_external_with_handoff(_env(1))
    calls = []
    with _engine(tmp_path, kind, lambda *args: calls.append(args)) as replica:
        replica.recover_pending_outboxes()
        assert len(calls) == (1 if kind == "keyed" else 0)
