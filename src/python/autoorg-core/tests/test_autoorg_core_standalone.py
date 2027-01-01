"""Standalone tests proving `autoorg-core` works cleanly with zero LangGraph/OpenAI/Azure dependencies."""
from __future__ import annotations

import json
from pathlib import Path
import sys

import pytest

import autoorg_core
from autoorg_core import (
    InMemoryThreadStore,
    OrgEnvelope,
    ProofPolicy,
    PythonOrgStepKernel,
    build_topology,
    materialize_response_payload,
    materialize_timeout_payload,
    verify_bundle_integrity,
)
from autoorg_core.kernel import actor_instance_key, role_task_timeout_msg_type

REPO_ROOT = Path(__file__).resolve().parents[4]
FRAUD_BUNDLE = REPO_ROOT / "examples/SelfTuningFraudDesk/langgraph/fraud-desk.orgir.json"


def test_autoorg_core_has_zero_framework_imports() -> None:
    assert "langgraph" not in sys.modules
    assert "openai" not in sys.modules
    assert "azure" not in sys.modules


def test_autoorg_core_verifies_bundle_runs_kernel_and_builds_topology() -> None:
    bundle = json.loads(FRAUD_BUNDLE.read_text(encoding="utf-8"))
    verify_bundle_integrity(bundle, ProofPolicy.DEV_BFS)

    kernel = PythonOrgStepKernel(bundle, {"FraudRoute#0": 0.50})
    st0 = kernel.create_initial_state("FraudGateActor")
    env = OrgEnvelope("e1", "TX-1", "PaymentGateway", "FraudGateActor", "TransactionSubmitted", {"tx_id": "TX-1", "amount_usd": 200, "risk_score": 0.60})
    step = kernel.begin_turn("FraudGateActor", "TX-1", st0, env).advance()
    assert step["outcome"] == "committed"
    assert step["decisions_evaluated"] == [{"decision": "FraudRoute", "result": "HumanReview"}]
    assert any(o["kind"] == "assign_role_task" and o["role"] == "RiskLead" for o in step["outbox"])

    topo = build_topology(bundle)
    assert topo["orgName"] == "SelfTuningFraudDesk"
    assert any(e["label"] == "curate" for e in topo["edges"])

    ts = InMemoryThreadStore()
    ts.save("Agent", "k1", [{"role": "user", "content": "hello"}])
    assert ts.load("Agent", "k1") == [{"role": "user", "content": "hello"}]
    ts.delete("Agent", "k1")
    assert ts.load("Agent", "k1") is None
    assert hasattr(autoorg_core, "ShadowEvaluationRunner")


def _lit(v):
    return {"$type": "lit", "value": v}


def _ident(n):
    return {"$type": "ident", "name": n}


def _member(t, m):
    return {"$type": "member", "target": _ident(t), "member": m}


def _bin(op, left, right):
    return {"$type": "binary", "op": op, "left": left, "right": right}


def _synthetic_bundle(body, state_fields=None, tools=None, decisions=None, reentrant=False):
    return {"ir": {
        "name": "SynthOrg",
        "messages": [],
        "tools": tools or [],
        "judges": [],
        "decisions": decisions or [],
        "agents": [],
        "roleTasks": [{
            "name": "Approve",
            "contextParams": [],
            "prompt": "Approve?",
            "responseFields": [{"name": "approved", "typeName": "Bool", "optional": False, "defaultValue": None}],
            "authorizesWhen": None,
        }],
        "verifications": [],
        "externFns": [],
        "actors": [{
            "name": "Gate",
            "keyBy": None,
            "isReentrant": reentrant,
            "stateFields": state_fields or [],
            "memoryGroups": [],
            "handlers": [{"paramName": "req", "msgType": "Req", "allowedSources": ["*"], "body": body}],
        }],
    }}


@pytest.mark.parametrize(("type_decl", "address", "expected"), [
    ({"typeName": "Bool"}, "false", False),
    ({"typeName": "Int"}, "2147483647", 2147483647),
    ({"typeName": "Float"}, "2.5", 2.5),
    ({"typeName": "Int"}, "__singleton__", "__singleton__"),
    ({"typeName": "Str"}, "007", "007"),
    ({"type": {"name": "Id"}}, "007", "007"),
    ({"type": "Int"}, "42", 42),
])
def test_role_task_payloads_restore_keys_without_changing_the_address(type_decl, address, expected):
    actor = {"keyBy": {"name": "key", **type_decl}}
    for payload in (
        materialize_response_payload(actor, address, "Lead", "reviewer", "digest", {"approved": True}),
        materialize_timeout_payload(actor, address, "Lead", "Approve", "digest"),
    ):
        assert type(payload["key"]) is type(expected)
        assert payload["key"] == expected
        assert actor_instance_key(actor, payload) == address


def test_response_fields_cannot_overwrite_envelope_routing():
    actor = {"keyBy": {"name": "id", "typeName": "Id"}}
    payload = materialize_response_payload(
        actor, "K", "Lead", "reviewer", "digest",
        {"id": "L", "role": "Other", "principal": "x", "hash": "y", "note": "ok"},
    )
    assert payload == {"id": "K", "role": "Lead", "principal": "reviewer", "hash": "digest", "note": "ok"}
    assert actor_instance_key(actor, payload) == "K"


def test_kernel_normalizes_persisted_role_task_keys_before_evaluation():
    bundle = _synthetic_bundle(
        [{"$type": "assign", "targetField": "recorded", "value": _member("req", "key")}],
        [{"name": "recorded", "typeName": "Int", "defaultValue": _lit(0)}],
    )
    actor = bundle["ir"]["actors"][0]
    actor["keyBy"] = {"name": "key", "typeName": "Int"}
    handler = actor["handlers"][0]
    handler.update(msgType="Approve", allowedSources=["Lead"])
    timeout = role_task_timeout_msg_type("Approve")
    actor["handlers"].append(dict(handler, msgType=timeout, handlerKind="role_task_timeout", allowedSources=["__role_task_timeout__"]))
    kernel = PythonOrgStepKernel(bundle)
    for sender, message in (("Lead", "Approve"), ("__role_task_timeout__", timeout)):
        env = OrgEnvelope("envelope", "correlation", sender, "Gate", message, {"key": "7"})
        result = kernel.begin_turn("Gate", "7", kernel.create_initial_state("Gate"), env).advance()
        assert result["state"].fields["recorded"] == 7


def _run(bundle, payload, st=None):
    kernel = PythonOrgStepKernel(bundle)
    st = st or kernel.create_initial_state("Gate")
    return kernel.begin_turn("Gate", "__singleton__", st, OrgEnvelope("e1", "c1", "X", "Gate", "Req", payload)).advance()


def test_kernel_numeric_operands_reject_null_bool_and_non_finite_like_dotnet() -> None:
    bundle = _synthetic_bundle([{
        "$type": "if",
        "condition": _bin(">", _member("req", "amount"), _lit(1000)),
        "thenBranch": [{"$type": "assign_role_task", "taskName": "Approve", "contextArgs": [], "rolesExpr": _lit("Lead"), "payloadHashExpr": _lit("h")}],
        "elseBranch": [],
    }])
    for bad in ({}, {"amount": None}, {"amount": float("nan")}, {"amount": "NaN"}, {"amount": float("inf")}, {"amount": "Infinity"}, {"amount": True}, {"amount": "1_000"}):
        step = _run(bundle, bad)
        assert step["outcome"] == "contract_violation" and step["code"] == "EVAL_ERROR", bad
    step = _run(bundle, {"amount": " 1.5e3 "})
    assert step["outcome"] == "committed"
    assert [o["role"] for o in step["outbox"]] == ["Lead"]


def test_kernel_invariant_that_cannot_be_evaluated_rolls_the_turn_back_like_dotnet() -> None:
    # total + amount overflows to +inf, and `x.total >= 0.0` then has a non-finite operand: the live invariant check
    # must reject the turn (nothing committed) rather than raise.
    bundle = _synthetic_bundle(
        [{"$type": "assign", "targetField": "total", "value": _bin("+", _ident("total"), _member("req", "amount")), "setAdd": False}],
        [{"name": "total", "typeName": "Float", "defaultValue": _lit(0.0)}],
    )
    bundle["ir"]["verifications"] = [{"invariants": [{
        "name": "NonNeg", "targetCollection": "Gate", "quantifierVar": "x",
        "predicate": _bin(">=", _member("x", "total"), _lit(0.0)),
    }]}]
    kernel = PythonOrgStepKernel(bundle)
    st = kernel.create_initial_state("Gate")
    st.fields["total"] = 1.7e308
    step = _run(bundle, {"amount": 1.7e308}, st)
    assert step["outcome"] == "contract_violation" and step["code"] == "INVARIANT_VIOLATION" and step["invariant"] == "NonNeg"
    assert st.fields["total"] == 1.7e308


def test_kernel_live_guard_skips_invariants_over_builtin_escalated_like_dotnet() -> None:
    # `d.escalated` is the checker's built-in view, not stored state: the live guard must not reject turns on it,
    # unless the actor declares its own `escalated` field.
    body = [{"$type": "assign", "targetField": "parked", "value": _lit(True), "setAdd": False}]
    inv = {"name": "ParkedIsEscalated", "targetCollection": "Gate", "quantifierVar": "d",
           "predicate": _bin("implies", _member("d", "parked"), _member("d", "escalated"))}
    bundle = _synthetic_bundle(body, [{"name": "parked", "typeName": "Bool", "defaultValue": _lit(False)}])
    bundle["ir"]["verifications"] = [{"invariants": [inv]}]
    step = _run(bundle, {})
    assert step["outcome"] == "committed" and step["state"].fields["parked"] is True

    own = _synthetic_bundle(body, [{"name": "parked", "typeName": "Bool", "defaultValue": _lit(False)},
                                   {"name": "escalated", "typeName": "Bool", "defaultValue": _lit(False)}])
    own["ir"]["verifications"] = [{"invariants": [inv]}]
    step = _run(own, {})
    assert step["outcome"] == "contract_violation" and step["code"] == "INVARIANT_VIOLATION"


def test_payload_int_outside_int32_is_rejected_at_decode_like_dotnet() -> None:
    # The kernel computes a wider integer in unchecked floats while the verifiers model Int as int32.
    from autoorg_core.value_types import OrgValueTypeError, coerce_payload
    messages = {"In": {"name": "In", "fields": [{"name": "id", "typeName": "Id"}, {"name": "n", "typeName": "Int"}]}}
    for bad in (3_000_000_000, -(2**31) - 1, 1.5, "7", True):
        try:
            coerce_payload(messages, "In", {"id": "k", "n": bad})
        except OrgValueTypeError as exc:
            assert exc.field == "n"
        else:
            raise AssertionError(f"{bad!r} was accepted")
    assert coerce_payload(messages, "In", {"id": "k", "n": 2.0})["n"] == 2
    assert type(coerce_payload(messages, "In", {"id": "k", "n": 2.0})["n"]) is int


@pytest.mark.parametrize(("n", "weight", "expected"), [
    (5, 1.0, 0.000002),   # 2.5 rounds down to even after binary64 scaling
    (7, 1.0, 0.000004),   # 3.5 rounds up
    (5, -1.0, -0.000002),
    (6, 1.0, 0.000003),   # threshold itself
    (2_000_000, 1e305, 1e305),  # avoid overflow during scaling
])
def test_utility_rounding_matches_dotnet_at_actor_threshold(n, weight, expected):
    decision = {
        "name": "Score", "hitPolicy": "utility", "params": [{"name": "n", "typeName": "Int"}],
        "utility": {"hardConstraints": [], "terms": [
            {"weight": weight, "valueExpr": _ident("n"), "minVal": 0.0, "maxVal": 2_000_000.0},
        ]},
    }
    bundle = _synthetic_bundle([
        {"$type": "let_decide", "varName": "s", "decisionName": "Score", "args": [_member("req", "n")]},
        {"$type": "assign", "targetField": "score", "value": _ident("s")},
        {"$type": "assign", "targetField": "ready", "value": _bin(">=", _ident("s"), _lit(0.000003))},
    ], [
        {"name": "score", "typeName": "Float", "defaultValue": _lit(0.0)},
        {"name": "ready", "typeName": "Bool", "defaultValue": _lit(False)},
    ], decisions=[decision])
    turn = _run(bundle, {"n": n})
    assert turn["outcome"] == "committed"
    assert turn["state"].fields == {"score": expected, "ready": expected >= 0.000003}


def test_decision_binding_rejects_unknown_calls_and_mismatched_protocol_signatures() -> None:
    import pytest
    from autoorg_core.kernel import eval_decision, eval_expr

    with pytest.raises(ValueError, match="Alowed"):
        eval_expr({"$type": "call", "funcName": "Alowed", "args": [_lit(True)]}, {})

    param = {"name": "big", "typeName": "Bool"}
    protocol = {"name": "Govern", "hitPolicy": "protocol", "returnType": "Set<Role>", "params": [param],
                "protocol": {"approversDecisionName": "Roles"}}
    roles = {"name": "Roles", "hitPolicy": "collect", "returnType": "Set<Role>", "params": [param],
             "rows": [{"condition": {"$type": "ident", "name": "big"}, "result": _lit("Lead")}]}
    assert eval_decision(protocol, {"big": True}, {"Roles": roles}) == {"Lead"}
    for decisions in ({}, {"Roles": {**roles, "params": [{**param, "name": "flag"}]}}):
        with pytest.raises(ValueError, match="Roles"):
            eval_decision(protocol, {"big": True}, decisions)


def test_kernel_string_rendering_roles_and_eval_errors_match_dotnet() -> None:
    from autoorg_core.kernel import net_str

    assert [net_str(v) for v in (None, 2.0, 0.1, 1e17, 1e-5, True, False, 12345678901, -0.0)] == [
        "", "2", "0.1", "1E+17", "1E-05", "True", "False", "12345678901", "-0",
    ]
    body = [
        {"$type": "assign_role_task", "taskName": "Approve", "contextArgs": [], "rolesExpr": _member("req", "roles"), "payloadHashExpr": {"$type": "call", "funcName": "hash", "args": [_member("req", "a"), _member("req", "b"), _member("req", "c")]}},
        {"$type": "append_memory", "memoryName": "M", "entryExpr": _member("req", "a")},
    ]
    step = _run(_synthetic_bundle(body), {"roles": None, "a": 2.0, "b": True, "c": None})
    assert step["outcome"] == "committed"
    assert [o for o in step["outbox"] if o["kind"] == "assign_role_task"] == []
    assert step["outbox"] == [{"kind": "append_memory", "memory": "M", "entry": "2"}]
    step = _run(_synthetic_bundle(body), {"roles": "Lead", "a": 2.0, "b": True, "c": None})
    assert step["outbox"][0] == {"kind": "assign_role_task", "role": "Lead", "task": "Approve", "context_args": {}, "bound_hash": "2:True:"}

    subset = [{"$type": "assign", "targetField": "ok", "value": _bin("subset_of", _member("req", "a"), _member("req", "b")), "setAdd": False}]
    fields = [{"name": "ok", "typeName": "Bool", "defaultValue": _lit(False)}]
    assert _run(_synthetic_bundle(subset, fields), {"a": "ab", "b": "abc"})["state"].fields["ok"] is False
    assert _run(_synthetic_bundle(subset, fields), {"a": ["a"], "b": ["a", "b"]})["state"].fields["ok"] is True

    overflow = [{"$type": "assign", "targetField": "ok", "value": _bin("+", _lit(2**31 - 1), _lit(1)), "setAdd": False}]
    assert _run(_synthetic_bundle(overflow, fields), {})["code"] == "EVAL_ERROR"

    unique = {"name": "Pick", "params": [{"name": "x", "typeName": "Int"}], "hitPolicy": "unique", "rows": [
        {"condition": _bin(">", _ident("x"), _lit(0)), "result": _lit("A")},
        {"condition": _bin(">", _ident("x"), _lit(5)), "result": _lit("B")},
    ]}
    decide = [{"$type": "let_decide", "varName": "r", "decisionName": "Pick", "args": [_member("req", "x")]}]
    for x in (-1, 9):
        step = _run(_synthetic_bundle(decide, decisions=[unique]), {"x": x})
        assert step["outcome"] == "contract_violation" and step["code"] == "EVAL_ERROR"


def test_kernel_irreversible_call_binding_return_var_is_aorg012() -> None:
    tool = {"name": "Pay", "effect": "ExternalIrreversible", "opDecls": [{"name": "send", "params": [{"name": "n", "typeName": "Int"}], "returnType": "Str"}]}
    body = [{"$type": "let_call", "varName": "receipt", "toolName": "Pay", "opName": "send", "args": [_lit(1)]}]
    step = _run(_synthetic_bundle(body, tools=[tool]), {})
    assert step["outcome"] == "contract_violation" and step["code"] == "AORG012"
    body[0]["varName"] = None
    step = _run(_synthetic_bundle(body, tools=[tool]), {})
    assert step["outcome"] == "committed" and step["outbox"][0]["kind"] == "irreversible_tool"


def test_kernel_reentrant_rebase_merges_set_adds_with_intervening_turns() -> None:
    tool = {"name": "Lookup", "effect": "ReadOnly", "opDecls": [{"name": "get", "params": [], "returnType": "Str"}]}
    fields = [
        {"name": "tags", "typeName": "Set<Str>", "defaultValue": {"$type": "set", "elements": []}},
        {"name": "note", "typeName": "Str", "defaultValue": _lit("")},
    ]
    body = [
        {"$type": "assign", "targetField": "tags", "value": _member("req", "tag"), "setAdd": True},
        {"$type": "let_call", "varName": "v", "toolName": "Lookup", "opName": "get", "args": []},
    ]
    kernel = PythonOrgStepKernel(_synthetic_bundle(body, fields, tools=[tool], reentrant=True))
    st0 = kernel.create_initial_state("Gate")
    sess = kernel.begin_turn("Gate", "__singleton__", st0, OrgEnvelope("e1", "c1", "X", "Gate", "Req", {"tag": "mine"}))
    step = sess.advance()
    assert step["outcome"] == "need_effect"

    intervening = st0.clone()
    intervening.fields["tags"] = {"theirs"}
    intervening.fields["note"] = "kept"
    intervening.processed_envelope_ids.add("e0")
    sess.rebase_state(intervening)
    done = sess.resume(step["continuation_id"], "ok")
    assert done["outcome"] == "committed"
    assert done["state"].fields["tags"] == {"theirs", "mine"}
    assert done["state"].fields["note"] == "kept"


def test_kernel_values_escaping_state_do_not_alias_live_sets() -> None:
    tool = {"name": "Lookup", "effect": "ReadOnly", "opDecls": [{"name": "get", "params": [{"name": "tags", "typeName": "Set<Str>"}], "returnType": "Str"}]}
    fields = [{"name": "tags", "typeName": "Set<Str>", "defaultValue": {"$type": "set", "elements": [_lit("a")]}}]
    body = [
        {"$type": "assign", "targetField": "snap", "value": _ident("tags"), "setAdd": False},
        {"$type": "assign", "targetField": "tags", "value": _lit("b"), "setAdd": True},
        {"$type": "let_call", "varName": "v", "toolName": "Lookup", "opName": "get", "args": [_ident("snap")]},
    ]
    step = _run(_synthetic_bundle(body, fields, tools=[tool]), {})
    assert step["outcome"] == "need_effect"
    assert step["effect"]["args"] == {"tags": {"a"}}


def test_z3_decision_param_named_like_enum_variant_is_not_aliased() -> None:
    import pytest

    pytest.importorskip("z3")
    from autoorg_core.z3_verifier import verify_decision_table_z3

    dec = {
        "name": "Shadow",
        "hitPolicy": "first",
        "params": [{"name": "Low", "typeName": "Str"}],
        "rows": [{
            "condition": {"$type": "binary", "op": "==", "left": {"$type": "ident", "name": "Low"}, "right": {"$type": "lit", "value": "Low"}},
            "result": {"$type": "lit", "value": "Ok"},
        }],
    }
    with pytest.raises(KeyError):
        verify_decision_table_z3(dec, {"RiskLevel": ["Low", "High"]})


def _numeric_table(*conditions, type_name="Float"):
    return {
        "name": "D", "hitPolicy": "unique", "params": [{"name": "x", "typeName": type_name}],
        "rows": [{"condition": condition, "result": _lit("ok")} for condition in conditions],
    }


def _verify_table(dec):
    import pytest

    pytest.importorskip("z3")
    from autoorg_core.z3_verifier import verify_decision_table_z3

    return verify_decision_table_z3(dec, {})


def test_z3_float_equality_overlaps_strict_order_at_runtime() -> None:
    import pytest
    from autoorg_core.kernel import OrgContractViolationError, eval_decision

    dec = _numeric_table(*(_bin(op, _ident("x"), _lit(1.0)) for op in ("<", "==", ">")))
    with pytest.raises(OrgContractViolationError, match="matched 2 rows"):
        eval_decision(dec, {"x": 1.0000000005}, {})
    complete, exclusive = _verify_table(dec)
    assert complete.proved and not exclusive.proved


def test_z3_tunable_inequality_gap_includes_nondefault_interior_values() -> None:
    import pytest
    from autoorg_core.kernel import OrgContractViolationError, eval_decision

    for low, default, override in [(0.0, 0.5, 0.7), (0.7000000005, 0.9, 0.7000000006)]:
        t = {"$type": "tunable", "defaultVal": default, "minVal": low, "maxVal": 1.0}
        dec = _numeric_table(_bin("||", _bin("!=", _ident("x"), _lit(0.7)), _bin("!=", _ident("x"), t)))
        with pytest.raises(OrgContractViolationError, match="matched 0 rows"):
            eval_decision(dec, {"x": 0.7}, {}, {"D#0": override})
        complete, exclusive = _verify_table(dec)
        assert not complete.proved and exclusive.proved


def test_z3_tunable_is_independent_of_similarly_named_input() -> None:
    t = {"$type": "tunable", "defaultVal": 0.5, "minVal": 0.0, "maxVal": 1.0}
    dec = _numeric_table(_bin("==", _ident("D_tunable_0"), t))
    dec["params"][0]["name"] = "D_tunable_0"
    complete, _ = _verify_table(dec)
    assert not complete.proved


def test_z3_equality_matches_binary64_subtraction_at_epsilon_boundary() -> None:
    import math
    from autoorg_core.kernel import eval_expr

    half_ulp = math.ulp(1e-9) / 2
    for a, b in [(1.0, 0.999999999), (1e-9, 0), (1e-9, half_ulp), (1e-9, math.nextafter(half_ulp, 0))]:
        condition = _bin("==", _lit(a), _lit(b))
        complete, _ = _verify_table(_numeric_table(condition))
        assert complete.proved == eval_expr(condition, {}), (a, b)


def test_z3_numeric_partitions_remain_provable() -> None:
    for type_name, ops in [("Float", ("==", "!=")), ("Float", ("<", ">=")), ("Int", ("<", "==", ">"))]:
        dec = _numeric_table(*(_bin(op, _ident("x"), _lit(1)) for op in ops), type_name=type_name)
        assert all(r.proved for r in _verify_table(dec))


def test_z3_rejects_unmodeled_rounding_and_possible_checked_overflow() -> None:
    import pytest
    from autoorg_core.kernel import eval_expr

    condition = _bin(">", _bin("+", _ident("x"), _lit(1)), _ident("x"))
    assert not eval_expr(condition, {"x": float(2**53)})
    with pytest.raises(OverflowError):
        eval_expr(condition, {"x": 2**31 - 1})
    for type_name in ("Float", "Int"):
        with pytest.raises(ValueError, match="Unsupported"):
            _verify_table(_numeric_table(condition, type_name=type_name))


def test_value_types_restore_declared_types_and_batches_persist_set_payloads() -> None:
    from autoorg_core.actor_store import PersistedActorEntry, _deserialize_entry, materialize_batch, serialize_actor_entry
    from autoorg_core.kernel import ActorInstanceState, OrgEnvelope
    from autoorg_core.value_types import coerce, coerce_payload

    assert isinstance(coerce(2, "Float"), float) and isinstance(coerce(2, "Float?"), float)
    assert coerce(2.0, "Int") == 2 and isinstance(coerce(2.0, "Int"), int)
    assert coerce(True, "Float") is True
    assert coerce([1, 2, 2], "Set<Int>") == {"1", "2"}
    assert coerce([2], "Set<Float>") == {"2"}
    assert coerce({"a": [1]}, "Str") == '{"a":[1]}'
    messages = {"M": {"name": "M", "fields": [{"name": "tags", "typeName": "Set<Str>"}, {"name": "x", "typeName": "Float"}]}}
    assert coerce_payload(messages, "M", {"tags": ["b", "a"], "x": 3, "extra": [1]}) == {"tags": {"a", "b"}, "x": 3.0, "extra": [1]}
    assert coerce_payload(messages, "__timer__:t", {"k": [1]}) == {"k": [1]}

    env = OrgEnvelope("e1", "c1", "Src", "A", "M", {"tags": {"b", "a"}, "x": 3.0})
    state = ActorInstanceState(fields={"s": {"x"}}, stashed_envelopes=[env])
    outbox = [{"kind": "emit", "target": "B", "msg_type": "M", "payload": {"tags": {"b", "a"}, "x": 3.0}},
              {"kind": "irreversible_tool", "idempotency_key": "i", "tool": "T", "op": "o", "args": {"s": {"z"}}}]
    batch = materialize_batch("org", "A", "k", env, state, outbox, [env], "law", [], None)
    wire = json.dumps(serialize_actor_entry(PersistedActorEntry("A", "k", state, [batch])))
    entry = _deserialize_entry(json.loads(wire))
    assert entry.pending_batches[0]["effects"][0]["envelope"]["payload"]["tags"] == ["a", "b"]
    assert coerce_payload(messages, "M", entry.state.stashed_envelopes[0].payload)["tags"] == {"a", "b"}


def test_extern_and_tool_int_return_values_validated_in_kernel() -> None:
    bundle = {
        "orgName": "ReturnCheck",
        "orgVersion": "0.1.0",
        "ir": {
            "name": "ReturnCheck",
            "version": "0.1.0",
            "enums": [],
            "messages": [
                {"name": "RunExtern", "fields": [{"name": "id", "typeName": "Id"}]},
                {"name": "RunTool", "fields": [{"name": "id", "typeName": "Id"}]},
            ],
            "tools": [{
                "name": "CalcTool",
                "effect": "ReadOnly",
                "opDecls": [{"name": "compute", "params": [{"name": "x", "typeName": "Int"}], "returnType": "Int"}],
            }],
            "externFns": [{
                "name": "calc",
                "params": [{"name": "x", "typeName": "Int"}],
                "returnType": "Int",
                "ensures": None,
            }],
            "memories": [],
            "memoryGroups": [],
            "judges": [],
            "decisions": [],
            "roles": [],
            "agents": [],
            "policies": [],
            "verifications": [],
            "actors": [{
                "name": "Worker",
                "keyBy": {"name": "id", "typeName": "Id"},
                "stateFields": [{"name": "total", "typeName": "Int", "defaultValue": {"$type": "lit", "value": 0}}],
                "memoryGroups": [],
                "handlers": [
                    {
                        "handlerKind": "on",
                        "msgType": "RunExtern",
                        "paramName": "m",
                        "allowedSources": ["Client"],
                        "body": [
                            {"$type": "let_extern", "varName": "r", "externName": "calc", "args": [{"$type": "lit", "value": 1}]},
                            {"$type": "assign", "targetField": "total", "value": {"$type": "ident", "name": "r"}},
                        ],
                    },
                    {
                        "handlerKind": "on",
                        "msgType": "RunTool",
                        "paramName": "m",
                        "allowedSources": ["Client"],
                        "body": [
                            {"$type": "let_call", "varName": "r", "toolName": "CalcTool", "opName": "compute", "args": [{"$type": "lit", "value": 1}]},
                            {"$type": "assign", "targetField": "total", "value": {"$type": "ident", "name": "r"}},
                        ],
                    },
                ],
            }],
        },
    }
    kernel = PythonOrgStepKernel(bundle)
    for msg_type in ("RunExtern", "RunTool"):
        for bad in (3_000_000_000, -3_000_000_000, 1.5, "7", True):
            st = kernel.create_initial_state("Worker")
            sess = kernel.begin_turn("Worker", "k1", st, OrgEnvelope(f"e_{msg_type}_{bad}", "c1", "Client", "Worker", msg_type, {"id": "k1"}))
            step = sess.advance()
            assert step["outcome"] == "need_effect"
            res = sess.resume(step["continuation_id"], bad)
            assert res["outcome"] == "contract_violation"
            assert res["code"] == "RETURN_TYPE_VIOLATION"

        # Integral float within int32 coerces cleanly to int.
        st = kernel.create_initial_state("Worker")
        sess = kernel.begin_turn("Worker", "k1", st, OrgEnvelope(f"e_ok_{msg_type}", "c1", "Client", "Worker", msg_type, {"id": "k1"}))
        step = sess.advance()
        res = sess.resume(step["continuation_id"], 5.0)
        assert res["outcome"] == "committed"
        assert res["state"].fields["total"] == 5 and type(res["state"].fields["total"]) is int


def test_tier_fallback_resolution_and_budget_pricing() -> None:
    import pytest
    from autoorg_core.bindings import DecisionTierEntry, ModelTierEntry, OrgBindingsConfig
    from autoorg_core.budget import CorrelationBudgetTracker

    def model(tier: str, *bound: str) -> str:
        return OrgBindingsConfig(model_tiers={name: ModelTierEntry(name) for name in bound}).require_model_tier(tier).deployment

    def judge(tier: str, *bound: str) -> str:
        return OrgBindingsConfig(
            decision_tiers={name: DecisionTierEntry(name) for name in bound}).require_decision_tier(tier).deployment

    assert model("chat-llm", "chat-llm", "*", "default", "default-llm") == "chat-llm"
    assert model("org-llm", "chat-llm", "*", "default", "default-llm") == "*"
    assert model("org-llm", "default", "default-llm") == "default"
    assert model("org-llm", "default-llm") == "default-llm"
    with pytest.raises(KeyError, match="Missing ModelTier binding for 'org-llm'"):
        model("org-llm", "other")

    assert judge("fast-judge", "fast-judge", "*", "default", "default-judge") == "fast-judge"
    assert judge("risk-judge", "fast-judge", "*", "default", "default-judge") == "*"
    assert judge("risk-judge", "default", "default-judge") == "default"
    assert judge("risk-judge", "default-judge") == "default-judge"
    with pytest.raises(KeyError, match="Missing DecisionTier binding for 'risk-judge'"):
        judge("risk-judge", "other")

    tracker = CorrelationBudgetTracker(
        budgets=[],
        bindings=OrgBindingsConfig(model_tiers={
            "free-llm": ModelTierEntry("local"),
            "*": ModelTierEntry(input_usd_per_1m=2.0, output_usd_per_1m=4.0),
        }),
    )
    _, snap = tracker.record_model_usage("c1", "chat-llm", 1_000_000, 500_000)
    assert snap.total_usd == pytest.approx(4.0)
    _, free_snap = tracker.record_model_usage("c2", "free-llm", 1_000_000, 500_000)
    assert free_snap.total_usd == pytest.approx(0.0)


