"""Order irreversible calls across separate committed batches of a stateful instance."""
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
from threading import Event

import pytest

from autoorg import AutoOrgLangGraphEngine, compute_contract_sha256
from autoorg_core.actor_store import InMemoryActorStateStore
from autoorg_core.kernel import OrgEnvelope, SINGLETON_KEY
from autoorg_core.outbox_retry import BatchChange, BatchFailure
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
