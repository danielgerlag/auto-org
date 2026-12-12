"""Behavioral tests for durable [actors] persistence (json_dir & sqlite) and outbox recovery in LangGraph."""
from __future__ import annotations

import json
from pathlib import Path
import pytest

from autoorg import AutoOrgLangGraphEngine, compute_contract_sha256


def _make_minimal_bundle() -> dict:
    ir = {
        "name": "PersistPyTest",
        "version": "0.1.0",
        "messages": [
            {"name": "PayOrder", "fields": [{"name": "order_id", "type": {"name": "Id"}}, {"name": "amount_usd", "type": {"name": "Int"}}]},
            {"name": "Paid", "fields": [{"name": "order_id", "type": {"name": "Id"}}, {"name": "amount_usd", "type": {"name": "Int"}}]},
        ],
        "tools": [
            {"name": "PayoutApi", "effect": "ExternalIrreversible", "opDecls": [{"name": "pay", "params": [{"name": "order_id", "type": {"name": "Id"}}, {"name": "amount_usd", "type": {"name": "Int"}}]}]},
        ],
        "memories": [],
        "memoryGroups": [],
        "roles": [],
        "judges": [],
        "decisions": [],
        "agents": [],
        "actors": [
            {
                "name": "OrderActor",
                "keyBy": {"name": "order_id", "type": {"name": "Id"}},
                "memoryGroups": [],
                "stateFields": [
                    {"name": "paid", "type": {"name": "Bool"}, "defaultValue": {"$type": "lit", "value": False}},
                        {"name": "amount", "type": {"name": "Int"}, "defaultValue": {"$type": "lit", "value": 0}},
                    ],
                    "handlers": [
                        {
                            "paramName": "p",
                            "msgType": "PayOrder",
                            "allowedSources": ["Client"],
                            "body": [
                                {"$type": "require", "condition": {"$type": "unary", "op": "!", "operand": {"$type": "ident", "name": "paid"}}},
                                {"$type": "assign", "targetField": "paid", "value": {"$type": "lit", "value": True}},
                                {"$type": "assign", "targetField": "amount", "value": {"$type": "member", "target": {"$type": "ident", "name": "p"}, "member": "amount_usd"}},
                                {
                                    "$type": "let_call",
                                    "toolName": "PayoutApi",
                                    "opName": "pay",
                                    "args": [
                                        {"$type": "ident", "name": "order_id"},
                                        {"$type": "member", "target": {"$type": "ident", "name": "p"}, "member": "amount_usd"},
                                    ],
                                },
                                {
                                    "$type": "emit",
                                    "msgType": "Paid",
                                    "targets": ["External"],
                                    "args": [
                                        {"$type": "ident", "name": "order_id"},
                                        {"$type": "member", "target": {"$type": "ident", "name": "p"}, "member": "amount_usd"},
                                    ],
                                },
                            ],
                        }
                    ],
                }
            ],
            "policies": [],
            "externFunctions": [],
            "verifications": [],
        }
    return {
        "schemaVersion": "1.0",
        "orgName": "PersistPyTest",
        "orgVersion": "0.1.0",
        "contractSha256": compute_contract_sha256(ir),
        "lawSha256": "a" * 64,
        "attestation": {"tier": "dev_bfs", "passed": True, "exploredStates": 1, "transitionsExplored": 1, "verifiedProperties": [], "verifierVersion": "test"},
        "ir": ir,
    }


@pytest.mark.parametrize("backend,rel_path", [("json_dir", "actors"), ("sqlite", "actors.db")])
def test_actor_store_persists_state_and_recovers_outbox(tmp_path: Path, backend: str, rel_path: str) -> None:
    bindings_path = tmp_path / "aorg.dev.toml"
    bindings_path.write_text(f'[actors]\nbackend = "{backend}"\npath = "{rel_path}"\n', encoding="utf-8")
    bundle = _make_minimal_bundle()

    calls_1: list[tuple[str, int]] = []
    should_crash = {"flag": True}

    def flaky_payout(op: str, ctx: dict, args: dict) -> str:
        if should_crash["flag"]:
            should_crash["flag"] = False
            raise RuntimeError("Simulated crash during Phase 2B outbox flush")
        calls_1.append((ctx["idempotency_key"], int(args["amount_usd"])))
        return "ok"

    eng1 = AutoOrgLangGraphEngine(bundle, bindings_path, tools={"PayoutApi": flaky_payout})
    with pytest.raises(RuntimeError, match="Simulated crash"):
        eng1.submit_external("O-1", "Client", "OrderActor", "PayOrder", {"order_id": "O-1", "amount_usd": 85}, envelope_id="env-py-1")
    assert calls_1 == []

    # Restart brand new engine against the same store
    calls_2: list[tuple[str, int]] = []

    def healthy_payout(op: str, ctx: dict, args: dict) -> str:
        calls_2.append((ctx["idempotency_key"], int(args["amount_usd"])))
        return "ok"

    eng2 = AutoOrgLangGraphEngine(bundle, bindings_path, tools={"PayoutApi": healthy_payout})
    snap = eng2.get_actor_state("OrderActor", "O-1")
    assert snap is not None and snap["paid"] is True and snap["amount"] == 85

    # Recover pending outbox committed before crash
    recovered = eng2.recover_pending_outboxes()
    assert recovered == 2
    assert len(calls_2) == 1
    assert calls_2[0][1] == 85
    assert "OrderActor:O-1:env-py-1" in calls_2[0][0]
    assert len(eng2.external_outputs) == 1

    # Second recovery pass is a no-op
    assert eng2.recover_pending_outboxes() == 0

    # Re-sending the exact same envelope_id is deduplicated (no double payout)
    eng2.submit_external("O-1", "Client", "OrderActor", "PayOrder", {"order_id": "O-1", "amount_usd": 85}, envelope_id="env-py-1")
    assert len(calls_2) == 1
    assert any(fl["event_kind"] == "DUPLICATE_IGNORED" for fl in eng2.flight_log)


def test_deserialize_dotnet_pascalcase_outbox_and_unknown_thread_backend(tmp_path: Path) -> None:
    from autoorg.actor_store import _deserialize_entry

    dotnet_payload = {
        "ActorName": "OrderActor",
        "Key": "O-NET",
        "CorrelationId": "O-NET",
        "Fields": {"paid": True, "amount": 95},
        "ProcessedEnvelopeIds": ["env-net-1"],
        "StashedEnvelopes": [],
        "PendingOutbox": [
            {"Kind": "irreversible_tool", "IdempotencyKey": "net-k-1", "TargetOrTool": "PayoutApi", "OpOrDetail": "pay", "Args": {"order_id": "O-NET", "amount_usd": 95}},
            {"Kind": "emit_message", "IdempotencyKey": None, "TargetOrTool": "External", "OpOrDetail": "Paid", "Args": {"order_id": "O-NET", "amount_usd": 95}},
        ],
    }
    entry = _deserialize_entry(dotnet_payload)
    assert entry.actor_name == "OrderActor"
    assert len(entry.pending_outbox) == 2
    assert entry.pending_outbox[0] == {"kind": "irreversible_tool", "idempotency_key": "net-k-1", "tool": "PayoutApi", "op": "pay", "args": {"order_id": "O-NET", "amount_usd": 95}}
    assert entry.pending_outbox[1] == {"kind": "emit", "target": "External", "msg_type": "Paid", "payload": {"order_id": "O-NET", "amount_usd": 95}}

    bad_toml = tmp_path / "bad.toml"
    bad_toml.write_text('[threads]\nbackend = "postgress_typo"\n', encoding="utf-8")
    with pytest.raises(ValueError, match="Unsupported \\[threads\\] backend"):
        AutoOrgLangGraphEngine(_make_minimal_bundle(), bad_toml)

    from autoorg import InMemoryActorStateStore, InMemoryThreadStore, register_actor_store, register_thread_store

    register_actor_store("custom_plugin_actor", lambda cfg, base: InMemoryActorStateStore())
    register_thread_store("custom_plugin_thread", lambda cfg, base, ttl: InMemoryThreadStore(ttl_hours=ttl))
    plugin_toml = tmp_path / "plugin.toml"
    plugin_toml.write_text('[actors]\nbackend = "custom_plugin_actor"\n[threads]\nbackend = "custom_plugin_thread"\nttl_hours = 2.0\n', encoding="utf-8")
    eng = AutoOrgLangGraphEngine(_make_minimal_bundle(), plugin_toml)
    assert isinstance(eng.actor_store, InMemoryActorStateStore)
    assert isinstance(eng.threads, InMemoryThreadStore)


def test_cluster_rendezvous_minimal_churn_and_reentrant_cross_pod_callback(tmp_path: Path) -> None:
    """Rendezvous hashing preserves pre-existing owners on scale-up, and Pod A -> Pod B -> Pod A callbacks never deadlock."""
    from autoorg import ClusterPeer, pick_owner

    ring3 = [ClusterPeer(f"10.42.0.{i}", f"http://10.42.0.{i}:8080") for i in (1, 2, 3)]
    ring5 = ring3 + [ClusterPeer(f"10.42.0.{i}", f"http://10.42.0.{i}:8080") for i in (4, 5)]
    moved_to_new = 0
    for i in range(100):
        o3 = pick_owner("OrderIntakeActor", f"ord-{i}", ring3)
        o5 = pick_owner("OrderIntakeActor", f"ord-{i}", ring5)
        if o5.peer_id != o3.peer_id:
            assert o5.peer_id in {"10.42.0.4", "10.42.0.5"}
            moved_to_new += 1
    assert 15 <= moved_to_new <= 65

    # Cross-pod Pod A -> Pod B -> Pod A callback on the same correlation_id (uses separate thread to mirror HTTP server)
    import threading

    ir = {
        "name": "RingChainOrg",
        "version": "0.1.0",
        "messages": [
            {"name": "Start", "fields": [{"name": "order_id", "type": {"name": "Id"}}]},
            {"name": "HopB", "fields": [{"name": "order_id", "type": {"name": "Id"}}]},
            {"name": "DoneA", "fields": [{"name": "order_id", "type": {"name": "Id"}}]},
        ],
        "tools": [],
        "memories": [],
        "memoryGroups": [],
        "roles": [],
        "judges": [],
        "decisions": [],
        "agents": [],
        "actors": [
            {
                "name": "ActorA",
                "keyBy": {"name": "order_id", "type": {"name": "Id"}},
                "memoryGroups": [],
                "stateFields": [{"name": "hops", "type": {"name": "Int"}, "defaultValue": {"$type": "lit", "value": 0}}],
                "handlers": [
                    {
                        "paramName": "s",
                        "msgType": "Start",
                        "allowedSources": ["Gateway"],
                        "body": [
                            {"$type": "assign", "targetField": "hops", "value": {"$type": "binary", "op": "+", "left": {"$type": "ident", "name": "hops"}, "right": {"$type": "lit", "value": 1}}},
                            {"$type": "emit", "msgType": "HopB", "targets": ["ActorB"], "args": [{"$type": "member", "target": {"$type": "ident", "name": "s"}, "member": "order_id"}]},
                        ],
                    },
                    {
                        "paramName": "d",
                        "msgType": "DoneA",
                        "allowedSources": ["ActorB"],
                        "body": [
                            {"$type": "assign", "targetField": "hops", "value": {"$type": "binary", "op": "+", "left": {"$type": "ident", "name": "hops"}, "right": {"$type": "lit", "value": 1}}},
                        ],
                    },
                ],
            },
            {
                "name": "ActorB",
                "keyBy": {"name": "order_id", "type": {"name": "Id"}},
                "memoryGroups": [],
                "stateFields": [{"name": "seen", "type": {"name": "Bool"}, "defaultValue": {"$type": "lit", "value": False}}],
                "handlers": [
                    {
                        "paramName": "h",
                        "msgType": "HopB",
                        "allowedSources": ["ActorA"],
                        "body": [
                            {"$type": "assign", "targetField": "seen", "value": {"$type": "lit", "value": True}},
                            {"$type": "emit", "msgType": "DoneA", "targets": ["ActorA"], "args": [{"$type": "member", "target": {"$type": "ident", "name": "h"}, "member": "order_id"}]},
                        ],
                    }
                ],
            },
        ],
        "policies": [],
        "externFunctions": [],
        "verifications": [],
    }
    bundle = {
        "schemaVersion": "1.0",
        "orgName": "RingChainOrg",
        "orgVersion": "0.1.0",
        "contractSha256": compute_contract_sha256(ir),
        "lawSha256": "b" * 64,
        "attestation": {"tier": "dev_bfs", "passed": True, "exploredStates": 1, "transitionsExplored": 1, "verifiedProperties": [], "verifierVersion": "test"},
        "ir": ir,
    }

    cfg = tmp_path / "aorg.toml"
    cfg.write_text("", encoding="utf-8")
    pod_a = AutoOrgLangGraphEngine(bundle, cfg)
    pod_b = AutoOrgLangGraphEngine(bundle, cfg)
    executed: list[str] = []

    def _run_on_thread(target_pod: AutoOrgLangGraphEngine, env: dict) -> None:
        err: list[BaseException] = []
        def _w() -> None:
            try:
                target_pod.submit_external(env["correlation_id"], env["sender"], env["target"], env["msg_type"], env["payload"], envelope_id=env["envelope_id"])
            except BaseException as exc:
                err.append(exc)
        t = threading.Thread(target=_w)
        t.start()
        t.join(timeout=5.0)
        assert not t.is_alive(), "Deadlocked during cross-pod re-entrant callback!"
        if err:
            raise err[0]

    def fwd_a(actor: str, key: str, env: dict) -> bool:
        if actor == "ActorB":
            _run_on_thread(pod_b, env)
            return True
        return False

    def fwd_b(actor: str, key: str, env: dict) -> bool:
        if actor == "ActorA":
            _run_on_thread(pod_a, env)
            return True
        return False

    pod_a.cluster_actor_forwarder = fwd_a
    pod_b.cluster_actor_forwarder = fwd_b
    pod_a.on_actor_turn_executed = lambda c, a, k, m, o: executed.append(f"A:{a}[{k}]:{m}")
    pod_b.on_actor_turn_executed = lambda c, a, k, m, o: executed.append(f"B:{a}[{k}]:{m}")

    pod_a.submit_external("ord-loop", "Gateway", "ActorA", "Start", {"order_id": "ord-loop"})
    assert executed == ["A:ActorA[ord-loop]:Start", "B:ActorB[ord-loop]:HopB", "A:ActorA[ord-loop]:DoneA"]
    assert pod_a.actor_states["ActorA"]["ord-loop"].fields["hops"] == 2
    assert pod_b.actor_states["ActorB"]["ord-loop"].fields["seen"] is True
