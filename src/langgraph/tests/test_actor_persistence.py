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
