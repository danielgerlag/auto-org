"""Tests for #49 (poison outbox batches & reaper isolation) and #52 (unknown emit targets)."""
from __future__ import annotations

from datetime import datetime, timedelta, timezone
import json
import urllib.error
import urllib.request

import pytest

from autoorg import AutoOrgLangGraphEngine, compute_contract_sha256
from autoorg_core.actor_store import (
    InMemoryActorStateStore,
    UnknownEmitTargetError,
    materialize_batch,
)
from autoorg_core.ingress import OrgHttpIngressServer
from autoorg_core.kernel import ActorInstanceState, OrgEnvelope
from autoorg_core.bindings import IngressBindingEntry
from autoorg_core.outbox_retry import OutboxRetryPolicy


def _config(tmp_path):
    path = tmp_path / "bindings.toml"
    path.write_text("", encoding="utf-8")
    return path


def _seal(bundle: dict) -> dict:
    bundle["contractSha256"] = compute_contract_sha256(bundle["ir"])
    return bundle


def _payout_bundle() -> dict:
    return {
        "schemaVersion": "1.0",
        "orgName": "PoisonOutboxOrg",
        "orgVersion": "0.1.0",
        "lawSha256": "a" * 64,
        "contractSha256": "b" * 64,
        "attestation": {"tier": "dev_bfs", "passed": True, "exploredStates": 2},
        "ir": {
            "name": "PoisonOutboxOrg",
            "version": "0.1.0",
            "messages": [
                {"name": "PayOrder", "fields": [{"name": "order_id", "type": "Id"}]},
                {"name": "Paid", "fields": [{"name": "order_id", "type": "Id"}]},
            ],
            "tools": [
                {
                    "name": "PayoutApi",
                    "effect": "external_irreversible",
                    "ops": [{"name": "pay", "params": [{"name": "order_id", "type": "Id"}], "returnType": "Str"}],
                }
            ],
            "actors": [
                {
                    "name": "OrderActor",
                    "keyBy": {"name": "order_id", "type": "Id"},
                    "stateFields": [{"name": "paid", "type": "Bool", "defaultValue": False}],
                    "memoryGroups": [],
                    "handlers": [
                        {
                            "varName": "p",
                            "msgType": "PayOrder",
                            "from": "Client",
                            "body": [
                                {"kind": "assign", "field": "paid", "expr": {"kind": "lit", "value": True}},
                                {
                                    "kind": "call_tool",
                                    "tool": "PayoutApi",
                                    "op": "pay",
                                    "args": [{"kind": "field", "name": "order_id"}],
                                },
                                {
                                    "kind": "emit",
                                    "msgType": "Paid",
                                    "target": "External",
                                    "args": [{"kind": "field", "name": "order_id"}],
                                },
                            ],
                        }
                    ],
                }
            ],
            "agents": [],
            "memories": [],
            "memoryGroups": [],
            "judges": [],
            "decisions": [],
            "budgets": [],
            "roles": [],
        },
    }


def _hotswap_bundle(include_receiver: bool) -> dict:
    actors = [
        {
            "name": "SenderActor",
            "keyBy": {"name": "item_id", "type": "Id"},
            "stateFields": [{"name": "sent", "type": "Bool", "defaultValue": False}],
            "memoryGroups": [],
            "handlers": [
                {
                    "varName": "s",
                    "msgType": "Start",
                    "from": "Client",
                    "body": [
                        {"kind": "assign", "field": "sent", "expr": {"kind": "lit", "value": True}},
                        {
                            "kind": "emit",
                            "msgType": "Forward" if include_receiver else "Done",
                            "target": "ReceiverActor" if include_receiver else "External",
                            "args": [{"kind": "field", "name": "item_id"}],
                        },
                    ],
                }
            ],
        }
    ]
    if include_receiver:
        actors.append({
            "name": "ReceiverActor",
            "keyBy": {"name": "item_id", "type": "Id"},
            "stateFields": [{"name": "received", "type": "Bool", "defaultValue": False}],
            "memoryGroups": [],
            "handlers": [
                {
                    "varName": "f",
                    "msgType": "Forward",
                    "from": "SenderActor",
                    "body": [
                        {"kind": "assign", "field": "received", "expr": {"kind": "lit", "value": True}},
                        {
                            "kind": "emit",
                            "msgType": "Done",
                            "target": "External",
                            "args": [{"kind": "field", "name": "item_id"}],
                        },
                    ],
                }
            ],
        })
    return {
        "schemaVersion": "1.0",
        "orgName": "HotSwapTargetOrg",
        "orgVersion": "0.1.0" if include_receiver else "0.2.0",
        "lawSha256": ("1" if include_receiver else "2") * 64,
        "contractSha256": "c" * 64,
        "attestation": {"tier": "dev_bfs", "passed": True, "exploredStates": 2},
        "ir": {
            "name": "HotSwapTargetOrg",
            "version": "0.1.0" if include_receiver else "0.2.0",
            "messages": [
                {"name": "Start", "fields": [{"name": "item_id", "type": "Id"}]},
                {"name": "Forward", "fields": [{"name": "item_id", "type": "Id"}]},
                {"name": "Done", "fields": [{"name": "item_id", "type": "Id"}]},
            ],
            "tools": [],
            "actors": actors,
            "agents": [],
            "memories": [],
            "memoryGroups": [],
            "judges": [],
            "decisions": [],
            "budgets": [],
            "roles": [],
        },
    }


def _stale_payout_batch(bundle: dict, key: str, env_id: str, corr_id: str) -> dict:
    batch = materialize_batch(
        bundle["orgName"],
        "OrderActor",
        key,
        OrgEnvelope(env_id, corr_id, "Client", "OrderActor", "PayOrder", {"order_id": key}),
        ActorInstanceState({"paid": True}),
        [
            {"kind": "irreversible_tool", "idempotency_key": f"idem-{key}", "tool": "PayoutApi", "op": "pay", "args": {"order_id": key}},
            {"kind": "emit", "target": "External", "msg_type": "Paid", "payload": {"order_id": key}},
        ],
        [],
        bundle["lawSha256"],
        [],
        "order_id",
    )
    assert batch is not None
    batch["created_at_utc"] = (datetime.now(timezone.utc) - timedelta(minutes=5)).isoformat().replace("+00:00", "Z")
    return batch


def test_poison_batch_reaches_dead_isolated_from_other_batches_and_requeue_delivers(tmp_path):
    bundle = _seal(_payout_bundle())
    store = InMemoryActorStateStore()
    failing = {"poison-1"}
    attempts: dict[str, int] = {}
    succeeded: list[str] = []

    def pay_tool(op: str, ctx: dict, args: dict) -> str:
        key = args["order_id"]
        attempts[key] = attempts.get(key, 0) + 1
        if key in failing:
            raise RuntimeError(f"permanent failure for {key}")
        succeeded.append(key)
        return "ok"

    engine = AutoOrgLangGraphEngine(bundle, _config(tmp_path), proof_policy="dev_bfs", actor_store=store, tools={"PayoutApi": pay_tool})
    engine.outbox_retry = OutboxRetryPolicy(0.0, 0.0, max_attempts=3)
    try:
        poison = _stale_payout_batch(bundle, "poison-1", "env-p", "corr-p")
        healthy = _stale_payout_batch(bundle, "good-1", "env-g", "corr-g")
        store.commit("OrderActor", "poison-1", ActorInstanceState({"paid": True}), poison)
        store.commit("OrderActor", "good-1", ActorInstanceState({"paid": True}), healthy)

        # Tick 1: poison fails (attempt 1), healthy batch in same tick STILL delivers!
        recovered = engine.recover_stale_distributed_outboxes(min_age_seconds=1.0)
        assert recovered == 2
        assert succeeded == ["good-1"]
        assert attempts["poison-1"] == 1

        # Ticks 2 & 3: poison hits max_attempts=3 and is parked as dead.
        assert engine.recover_stale_distributed_outboxes(min_age_seconds=1.0) == 0
        assert engine.recover_stale_distributed_outboxes(min_age_seconds=1.0) == 0
        assert attempts["poison-1"] == 3

        entry = store.load_one("OrderActor", "poison-1")
        assert entry is not None and len(entry.pending_batches) == 1
        dead = entry.pending_batches[0]
        assert dead["dead"] is True
        assert dead["attempts"] == 3
        assert "permanent failure for poison-1" in dead["last_error"]
        assert any(f["eventKind"] == "OUTBOX_BATCH_DEAD" for f in engine.flight_log)

        # Tick 4: dead batch is skipped by reaper.
        assert engine.recover_stale_distributed_outboxes(min_age_seconds=1.0) == 0
        assert attempts["poison-1"] == 3

        # Admin HTTP list + requeue delivers once fixed!
        server = OrgHttpIngressServer(engine, port=0, admin_token="secret-admin", inbox_binding=IngressBindingEntry(inbox="off"))
        server.start()
        try:
            base = f"http://127.0.0.1:{server.port}"
            # Unauthenticated request rejected with 401
            with pytest.raises(urllib.error.HTTPError) as exc_info:
                urllib.request.urlopen(f"{base}/outbox/dead")
            assert exc_info.value.code == 401

            req = urllib.request.Request(f"{base}/outbox/dead", headers={"Authorization": "Bearer secret-admin"})
            with urllib.request.urlopen(req) as resp:
                listed = json.loads(resp.read().decode("utf-8"))
            assert len(listed["batches"]) == 1
            assert listed["batches"][0]["batchId"] == poison["batch_id"]

            # Fix the tool, requeue via admin endpoint, and run reaper tick.
            failing.discard("poison-1")
            rq = urllib.request.Request(
                f"{base}/outbox/dead/{poison['batch_id']}/requeue",
                data=b"{}",
                method="POST",
                headers={"Authorization": "Bearer secret-admin", "Content-Type": "application/json"},
            )
            with urllib.request.urlopen(rq) as resp:
                rq_body = json.loads(resp.read().decode("utf-8"))
            assert rq_body["ok"] is True and rq_body["status"] == "pending"
        finally:
            server.stop()

        assert engine.recover_stale_distributed_outboxes(min_age_seconds=1.0) == 2
        assert "poison-1" in succeeded
        assert store.load_one("OrderActor", "poison-1").pending_batches == []
    finally:
        engine.close()


def test_hotswap_removes_target_pending_emit_recorded_and_dead_lettered(tmp_path, monkeypatch):
    v1 = _seal(_hotswap_bundle(include_receiver=True))
    v2 = _seal(_hotswap_bundle(include_receiver=False))
    store = InMemoryActorStateStore()

    metric_calls: list[dict] = []
    from autoorg_core import telemetry as tel_mod
    orig = tel_mod.delivery_metrics()
    monkeypatch.setattr(orig, "dropped_unknown_target", lambda attrs: metric_calls.append(attrs))

    engine = AutoOrgLangGraphEngine(v1, _config(tmp_path), proof_policy="dev_bfs", actor_store=store)
    try:
        batch = materialize_batch(
            v1["orgName"],
            "SenderActor",
            "I-1",
            OrgEnvelope("env-1", "corr-1", "Client", "SenderActor", "Start", {"item_id": "I-1"}),
            ActorInstanceState({"sent": True}),
            [{"kind": "emit", "target": "ReceiverActor", "msg_type": "Forward", "payload": {"item_id": "I-1"}}],
            [],
            v1["lawSha256"],
            [],
            "item_id",
        )
        assert batch is not None
        batch["created_at_utc"] = (datetime.now(timezone.utc) - timedelta(minutes=5)).isoformat().replace("+00:00", "Z")
        store.commit("SenderActor", "I-1", ActorInstanceState({"sent": True}), batch)

        # Hot-swap to v2 which removes ReceiverActor.
        engine.hot_swap_bundle(v2)

        # Reaper attempts delivery: must record EMIT_TARGET_REMOVED + metric + dead-letter visibly, NOT ack.
        assert engine.recover_stale_distributed_outboxes(min_age_seconds=1.0) == 0
        assert len(metric_calls) == 1
        assert metric_calls[0]["org.target"] == "ReceiverActor"
        assert any(f["eventKind"] == "EMIT_TARGET_REMOVED" and "ReceiverActor" in f["detail"] for f in engine.flight_log)
        assert any(f["eventKind"] == "OUTBOX_BATCH_DEAD" for f in engine.flight_log)

        entry = store.load_one("SenderActor", "I-1")
        assert entry is not None and len(entry.pending_batches) == 1
        dead = entry.pending_batches[0]
        assert dead["dead"] is True
        assert dead["attempts"] == 1
        assert "ReceiverActor" in dead["last_error"]
    finally:
        engine.close()
