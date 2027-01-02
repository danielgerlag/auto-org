"""Deterministic run_recovery probes. Reopen a durable store before applying operator actions."""
from datetime import datetime, timedelta, timezone
from pathlib import Path
from tempfile import TemporaryDirectory

from autoorg_core.actor_store import JsonDirActorStateStore
from autoorg_core.kernel import ActorInstanceState
from autoorg_core.outbox_retry import BatchFailure, parse_utc
from .engine import AutoOrgLangGraphEngine


def run_recovery(params):
    mode = params["mode"]
    bundle = params["bundle"]
    with TemporaryDirectory() as tmp:
        root = Path(tmp)
        bindings = root / "bindings.toml"
        bindings.touch()
        store = JsonDirActorStateStore(root / "actors")
        effects = [dict(kind="invoke_tool", effect_id=f"e{n}", idempotency_key=f"k{n}",
                        tool_name="Bank", op_name="pay", args={"n": n}) for n in range(1, 4)]
        batch = dict(batch_id="b", input_envelope_id="input", correlation_id="C",
                     created_at_utc="1970-01-01T00:00:00Z", law_sha256=bundle["lawSha256"],
                     memory_groups=[], approval_fields={"count": 1}, effects=effects, replay_envelopes=[])
        store.commit("Desk", "A", ActorInstanceState({"count": 1}, {"input"}), batch)
        address = ("Desk", "A", "b")

        def fail(at, index, unsent, dead):
            time = datetime.fromtimestamp(at, timezone.utc)
            store.record_batch_failure(*address, BatchFailure("failure", time,
                                       None if dead else time + timedelta(seconds=1), effect=index, not_sent=unsent))

        def checkpoint():
            if not store.try_claim_batch(*address, "old", 60) or not store.try_checkpoint_batch(*address, "old", 1):
                raise RuntimeError("Checkpoint failed")
            store.release_batch_claim(*address, "old")

        if mode == "late":
            fail(100, 1, False, False)
            fail(110, 0, True, False)
            checkpoint()
            fail(120, 1, True, True)
        else:
            fail(90, 0, True, mode == "unsent")
            if mode != "unsent":
                checkpoint()
                fail(100, 1, False, True)

        keys = []

        def pay(op, context, args):
            keys.append(context["idempotency_key"])
            return "ok"

        store = JsonDirActorStateStore(root / "actors")
        with AutoOrgLangGraphEngine(bundle, bindings, actor_store=store, tools={"Bank": pay},
                                    clock=lambda: 200, proof_policy="dev_bfs") as engine:
            info, = engine.list_dead_outbox_batches()
            version = info["version"]
            eligible = info["canConfirmCall"]
            if mode == "late":
                current, = store.load_one("Desk", "A").pending_batches
                first = parse_utc(info["firstFailedAtUtc"])
                cutoff = engine.outbox_retry.window_end(current, first)
                return dict(first=int(first.timestamp()), cutoff=int(cutoff.timestamp()),
                            cursor=current["delivered_through"], attempts=info["attempts"],
                            key=current["effects"][current["delivered_through"]]["idempotency_key"] if eligible else None)
            if mode == "fence":
                if not store.try_claim_batch(*address, "peer", 60):
                    raise RuntimeError("Peer did not acquire the lease")
                advanced = store.try_checkpoint_batch(*address, "old", 2)
                acknowledged = store.acknowledge(*address, owner="old")
                competing = engine.confirm_dead_outbox_call("b").change.value
                store.release_batch_claim(*address, "peer")
                confirm = engine.confirm_dead_outbox_call("b", "stale").change.value
                discard = engine.discard_dead_outbox_batch("b", "stale").change.value
                return dict(checkpoint=advanced, acknowledged=acknowledged, competing=competing,
                            confirm=confirm, discard=discard,
                            unchanged=engine.list_dead_outbox_batches()[0]["version"] == version)
            if mode == "retry":
                result = engine.requeue_dead_outbox_batch("b", confirmed=True, version=version)
            elif mode == "discard":
                result = engine.discard_dead_outbox_batch("b", version)
            elif mode in ("unsent", "confirm"):
                result = engine.confirm_dead_outbox_call("b", version)
            else:
                raise ValueError("Unknown recovery mode")
            change = result.change.value.replace("_", "")
            if mode == "unsent":
                return dict(eligible=eligible, change=change, pending=len(store.load_one("Desk", "A").pending_batches))
            engine.recover_pending_outboxes()
            engine.recover_pending_outboxes()
            audit = [f["eventKind"] for f in engine.flight_log if f["eventKind"] in
                     ("OUTBOX_CALL_CONFIRMED", "OUTBOX_BATCH_DISCARDED", "OUTBOX_BATCH_REQUEUED")]
            return dict(eligible=eligible, change=change, keys=keys,
                        pending=len(store.load_one("Desk", "A").pending_batches), audit=audit)
