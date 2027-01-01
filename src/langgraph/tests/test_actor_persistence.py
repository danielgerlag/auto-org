"""Behavioral tests for durable [actors] persistence (json_dir & sqlite) and outbox recovery in LangGraph."""
from __future__ import annotations

import json
from pathlib import Path
import pytest

from autoorg import AutoOrgLangGraphEngine, compute_contract_sha256
from autoorg_core.kernel import OrgContractViolationError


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
@pytest.mark.usefixtures("retries_without_waiting")
def test_actor_store_persists_state_and_recovers_outbox(tmp_path: Path, backend: str, rel_path: str) -> None:
    bindings_path = tmp_path / "aorg.dev.toml"
    bindings_path.write_text(f'[actors]\nbackend = "{backend}"\npath = "{rel_path}"\n', encoding="utf-8")
    bundle = _make_minimal_bundle()
    bundle["ir"]["actors"][0]["handlers"][0]["body"].pop(0)  # No application guard against a second payment.
    bundle["ir"]["verifications"] = [{"name": "Payments", "effects": [{
        "name": "PayOnce", "toolName": "PayoutApi", "opName": "pay", "actorName": "OrderActor",
        "arguments": ["order_id", "amount_usd"], "keyArgument": "order_id",
    }]}]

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
    assert any(fl["eventKind"] == "ACTOR_DEDUP" for fl in eng2.flight_log)

    with pytest.raises(OrgContractViolationError, match="EFFECT_VIOLATION.*PayOnce"):
        eng2.submit_external("O-1", "Client", "OrderActor", "PayOrder", {"order_id": "O-1", "amount_usd": 90}, envelope_id="new")
    assert eng2.get_actor_state("OrderActor", "O-1")["amount"] == 85
    assert len(calls_2) == 1


def test_unknown_thread_backend_and_registered_stores(tmp_path: Path) -> None:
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


def _type_fidelity_bundle() -> dict:
    """IR for: Source re-emits a Seed(id, note, tags: Set<Str>, amount: Float) to Sink, which uses the set and the Float."""
    def f(name: str, type_name: str) -> dict:
        return {"name": name, "typeName": type_name}

    def ident(name: str) -> dict:
        return {"$type": "ident", "name": name}

    def member(target: str, name: str) -> dict:
        return {"$type": "member", "target": ident(target), "member": name}

    def lit(value) -> dict:
        return {"$type": "lit", "value": value}

    def binary(op: str, left: dict, right: dict) -> dict:
        return {"$type": "binary", "op": op, "left": left, "right": right}

    def assign(target: str, value: dict, set_add: bool = False) -> dict:
        return {"$type": "assign", "targetField": target, "value": value, "setAdd": set_add}

    def state(name: str, type_name: str, default: dict) -> dict:
        return {"name": name, "typeName": type_name, "defaultValue": default}

    fields = [f("id", "Id"), f("note", "Str"), f("tags", "Set<Str>"), f("amount", "Float")]
    tags = member("r", "tags")
    matched = binary("&&", binary("&&", binary("&&",
        binary("in", lit("red"), tags),
        binary("==", {"$type": "call", "funcName": "size", "args": [tags]}, lit(2))),
        binary("subset_of", {"$type": "set", "elements": [lit("red")]}, tags)),
        binary("==", tags, {"$type": "set", "elements": [lit("red"), lit("blue")]}))
    ir = {
        "name": "TypeFidelity", "version": "0.1.0", "enums": [],
        "messages": [{"name": "Seed", "fields": fields}, {"name": "Relay", "fields": fields}],
        "tools": [], "memories": [], "memoryGroups": [], "roles": [], "judges": [], "decisions": [], "agents": [],
        "actors": [
            {"name": "Source", "keyBy": f("id", "Id"), "memoryGroups": [],
             "stateFields": [state("sent", "Int", lit(0))],
             "handlers": [{"paramName": "s", "msgType": "Seed", "allowedSources": ["Client"], "body": [
                 assign("sent", binary("+", ident("sent"), lit(1))),
                 {"$type": "emit", "msgType": "Relay", "targets": ["Sink"],
                  "args": [member("s", "id"), member("s", "note"), member("s", "tags"), member("s", "amount")]},
             ]}]},
            {"name": "Sink", "keyBy": f("id", "Id"), "memoryGroups": [],
             "stateFields": [state("tags", "Set<Str>", {"$type": "set", "elements": []}),
                             state("notes", "Set<Str>", {"$type": "set", "elements": []}),
                             state("total", "Float", lit(0.0)), state("matched", "Bool", lit(False))],
             "handlers": [{"paramName": "r", "msgType": "Relay", "allowedSources": ["Source"], "body": [
                 assign("matched", matched),
                 assign("tags", tags),
                 assign("tags", lit("green"), set_add=True),
                 assign("notes", member("r", "note"), set_add=True),
                 assign("total", binary("+", binary("+", member("r", "amount"), member("r", "amount")), ident("total"))),
             ]}]},
        ],
        "policies": [], "verifications": [],
    }
    return {
        "schemaVersion": "1.0", "orgName": "TypeFidelity", "orgVersion": "0.1.0",
        "contractSha256": compute_contract_sha256(ir), "lawSha256": "a" * 64,
        "attestation": {"tier": "dev_bfs", "passed": True, "exploredStates": 1, "transitionsExplored": 1, "verifiedProperties": [], "verifierVersion": "test"},
        "ir": ir,
    }


def test_json_shaped_payloads_keep_declared_set_and_float_types(tmp_path: Path) -> None:
    bindings_path = tmp_path / "aorg.dev.toml"
    bindings_path.write_text('[actors]\nbackend = "sqlite"\npath = "actors.db"\n', encoding="utf-8")
    eng = AutoOrgLangGraphEngine(_type_fidelity_bundle(), bindings_path)
    # The shapes JSON yields for `["red","blue"]` and an integral Float the .NET runtime writes as 2000000000.
    eng.submit_external("c1", "Client", "Source", "Seed", {"id": "k1", "note": "n1", "tags": ["red", "blue"], "amount": 2_000_000_000})
    sink = eng.actor_store.load_one("Sink", "k1").state.fields
    assert sink["matched"] is True
    assert sink["tags"] == {"red", "blue", "green"}
    # int32 arithmetic on the Float payload would overflow and fail the turn.
    assert sink["total"] == 4e9 and isinstance(sink["total"], float)


def test_persisted_set_and_float_state_rehydrate_with_declared_types(tmp_path: Path) -> None:
    bindings_path = tmp_path / "aorg.dev.toml"
    bindings_path.write_text('[actors]\nbackend = "sqlite"\npath = "actors.db"\n', encoding="utf-8")
    bundle = _type_fidelity_bundle()
    first = AutoOrgLangGraphEngine(bundle, bindings_path)
    first.submit_external("c1", "Client", "Source", "Seed", {"id": "k1", "note": "n1", "tags": ["red", "blue"], "amount": 1.0})

    # Persist the Float the way .NET serializes an integral double (2.0 -> 2).
    persisted = first.actor_store.load_one("Sink", "k1").state
    persisted.fields["total"] = 2
    first.actor_store.save_state("Sink", "k1", persisted)

    restarted = AutoOrgLangGraphEngine(bundle, bindings_path)
    assert isinstance(restarted.get_actor_state("Sink", "k1")["total"], float)
    restarted.submit_external("c2", "Client", "Source", "Seed", {"id": "k1", "note": "n2", "tags": ["red", "blue"], "amount": 1.0})
    sink = restarted.actor_store.load_one("Sink", "k1").state.fields
    assert sink["notes"] == {"n1", "n2"}
    assert sink["total"] == 4.0 and isinstance(sink["total"], float)


def test_typed_numeric_collections_survive_restart_and_failed_add(tmp_path: Path) -> None:
    bindings = tmp_path / "aorg.toml"
    bindings.write_text('[actors]\nbackend = "sqlite"\npath = "actors.db"\n', encoding="utf-8")
    bundle = _type_fidelity_bundle()
    source = bundle["ir"]["actors"][0]
    source["stateFields"].extend([
        {"name": "seen", "typeName": "Set<Int?>", "defaultValue": {"$type": "set", "elements": [{"$type": "lit", "value": None}]}},
        {"name": "labels", "typeName": "List<Set<Float?>>", "defaultValue": {"$type": "lit", "value": [[1, None]]}},
    ])
    source["handlers"][0]["body"].append({
        "$type": "assign", "targetField": "seen", "setAdd": True,
        "value": {"$type": "member", "target": {"$type": "ident", "name": "s"}, "member": "amount"},
    })
    payload = {"id": "k1", "note": "n1", "tags": [], "amount": 2.0}
    with AutoOrgLangGraphEngine(bundle, bindings) as first:
        first.submit_external("c1", "Client", "Source", "Seed", payload, "e1")
        persisted = first.actor_store.load_one("Source", "k1").state
        assert persisted.fields["seen"] == {None, 2}
        persisted.fields["labels"] = [[3, None]]
        first.actor_store.save_state("Source", "k1", persisted)
    with AutoOrgLangGraphEngine(bundle, bindings) as restarted:
        state = restarted.get_actor_state("Source", "k1")
        assert state["labels"] == [{3.0, None}] and any(type(x) is float for x in state["labels"][0])
        assert state["seen"] == {None, 2} and any(type(x) is int for x in state["seen"])
        with pytest.raises(OrgContractViolationError, match="EVAL_ERROR"):
            restarted.submit_external("c2", "Client", "Source", "Seed", {**payload, "amount": 2.5}, "e2")
        stored = restarted.actor_store.load_one("Source", "k1")
        assert stored.state == persisted and not stored.pending_batches
