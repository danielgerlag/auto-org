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
    # Overflow inside the invariant, not the assignment (a non-finite Float write fails earlier with EVAL_ERROR).
    bundle = _synthetic_bundle(
        [{"$type": "assign", "targetField": "total", "value": _member("req", "amount"), "setAdd": False}],
        [{"name": "total", "typeName": "Float", "defaultValue": _lit(0.0)}],
    )
    bundle["ir"]["verifications"] = [{"invariants": [{
        "name": "NonNeg", "targetCollection": "Gate", "quantifierVar": "x",
        "predicate": _bin(">=", _bin("+", _member("x", "total"), _member("x", "total")), _lit(0.0)),
    }]}]
    kernel = PythonOrgStepKernel(bundle)
    st = kernel.create_initial_state("Gate")
    step = _run(bundle, {"amount": 1.7e308}, st)
    assert step["outcome"] == "contract_violation" and step["code"] == "INVARIANT_VIOLATION" and step["invariant"] == "NonNeg"
    assert st.fields["total"] == 0.0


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


def test_state_defaults_have_declared_types_before_first_turn() -> None:
    fields = [
        {"name": "amount", "typeName": "Float?", "defaultValue": _lit(1)},
        {"name": "count", "typeName": "Option<Int>", "defaultValue": _lit(2.0)},
        {"name": "seen", "typeName": "Set<Float?>", "defaultValue": {"$type": "set", "elements": [_lit(3), _lit(None)]}},
    ]
    initial = PythonOrgStepKernel(_synthetic_bundle([], fields)).create_initial_state("Gate").fields
    assert type(initial["amount"]) is float and type(initial["count"]) is int
    assert initial["seen"] == {3.0, None} and any(type(x) is float for x in initial["seen"])


def test_state_writes_are_typed_before_next_expression() -> None:
    fields = [{"name": name, "typeName": t, "defaultValue": _lit(None)}
              for name, t in (("amount", "Float"), ("count", "Int?"), ("label", "Str"), ("code", "Id"), ("digest", "Hash"))]
    body = [{"$type": "assign", "targetField": name, "value": value} for name, value in (
        ("amount", _lit(2_000_000_000)), ("amount", _bin("+", _ident("amount"), _ident("amount"))),
        ("count", _lit(2.0)), ("label", _lit(2.0)), ("code", _lit(1e-5)), ("digest", _lit(-3)),
    )]
    step = _run(_synthetic_bundle(body, fields), {})
    assert step["outcome"] == "committed"
    result = step["state"].fields
    assert result == {"amount": 4e9, "count": 2, "label": "2", "code": "1E-05", "digest": "-3"}
    assert type(result["amount"]) is float and type(result["count"]) is int


@pytest.mark.parametrize(("type_name", "value", "add"), [
    ("Int", 2.5, False), ("Int?", 2**31, False), ("Int", -(2**31) - 1, False), ("Int", True, False),
    ("Float", float("inf"), False), ("Float?", float("nan"), False), ("Float", False, False),
    ("Int64", 2**63, False), ("Int64", -(2**63) - 1, False), ("Double", "1", False),
    ("Decimal", float("inf"), False), ("Bool", 1, False), ("File", {"id": "incomplete"}, False),
    ("List<Set<Int?>>", [[None, 1.25]], False), ("Set<Int>", 1.5, True), ("Set<Float>", float("inf"), True),
])
def test_invalid_state_write_discards_whole_turn(type_name, value, add) -> None:
    fields = [{"name": "before", "typeName": "Int", "defaultValue": _lit(0)},
              {"name": "bad", "typeName": type_name, "defaultValue": _lit([] if add else None)}]
    body = [{"$type": "assign", "targetField": "before", "value": _lit(1)},
            {"$type": "assign", "targetField": "bad", "value": _member("req", "value"), "setAdd": add}]
    bundle = _synthetic_bundle(body, fields)
    state = PythonOrgStepKernel(bundle).create_initial_state("Gate")
    before = state.clone()
    step = _run(bundle, {"value": value}, state)
    assert step["outcome"] == "contract_violation" and step["code"] == "EVAL_ERROR"
    assert "state" not in step and "outbox" not in step and state == before


def test_state_collections_recurse_without_losing_null_or_numeric_type() -> None:
    fields = [{"name": "values", "typeName": "List<Set<Float?>>", "defaultValue": _lit(None)},
              {"name": "seen", "typeName": "Set<Int?>", "defaultValue": _lit([])}]
    body = [{"$type": "assign", "targetField": "values", "value": _member("req", "items")},
            *[{"$type": "assign", "targetField": "seen", "value": _lit(x), "setAdd": True} for x in (2.0, None)]]
    state = _run(_synthetic_bundle(body, fields), {"items": [[3, None, 3], None]})["state"].fields
    assert state["values"] == [{3.0, None}, None] and any(type(x) is float for x in state["values"][0])
    assert state["seen"] == {2, None} and any(type(x) is int for x in state["seen"])


def test_collect_preserves_distinct_types_until_assignment() -> None:
    from autoorg_core.kernel import eval_decision, eval_expr
    from autoorg_core.value_types import coerce

    def members(*values):
        return {"$type": "set", "elements": [_lit(v) for v in values]}

    assert eval_expr(_bin("==", members(1, True), members(True, 1)), {})
    assert len(eval_expr(members(1, 1.0), {})) == 2
    decision = {"name": "Pick", "hitPolicy": "collect", "rows": [
        {"condition": _lit(True), "result": members(1, 2)},
        {"condition": _lit(True), "result": _lit(True)}]}
    result = eval_decision(decision, {}, {})
    assert len(result) == 3
    with pytest.raises(ValueError, match="32-bit"):
        coerce(result, "Set<Int>", state=True)


def test_structured_members_are_coerced_only_at_the_destination() -> None:
    from autoorg_core.kernel import eval_expr
    from autoorg_core.value_types import coerce, to_json_value

    doc = {"id": "doc", "sha256": "abc", "media_type": "text/plain", "filename": "", "size_bytes": 3}
    values = eval_expr({"$type": "set", "elements": [_lit(doc), _lit(doc)]}, {})
    assert coerce(values, "Set<Str>", state=True) == {json.dumps(doc, separators=(",", ":"))}
    assert to_json_value(coerce(values, "Set<File>", state=True)) == [doc]
    assert to_json_value(coerce([[2], [1], [2]], "Set<List<Int>>", state=True)) == [[1], [2]]


def test_role_set_add_matches_replacement_and_reload() -> None:
    fields = [{"name": "roles", "typeName": "Set<Role>", "defaultValue": _lit([1])}]
    body = [{"$type": "assign", "targetField": "roles", "setAdd": True, "value": _lit(2)}]
    assert _run(_synthetic_bundle(body, fields), {})["state"].fields["roles"] == {"1", "2"}


def test_set_hash_representation_and_signed_zero() -> None:
    from autoorg_core.kernel import net_str, _snapshot
    from autoorg_core.value_types import coerce, literal_set, member_text

    for values in (literal_set([1]), literal_set([1, True]), coerce([], "Set<Float>", state=True)):
        assert net_str(_snapshot(values)) == "System.Collections.Generic.HashSet`1[System.Object]"
    assert net_str(literal_set([])) == "System.Collections.Generic.HashSet`1[System.String]"
    assert [member_text(x) for x in literal_set([-0.0, 0.0])] == ["0"]


def test_signed_zero_and_structured_text_agree_before_and_after_reload() -> None:
    import math
    from autoorg_core.value_types import coerce, to_json_value

    text = "\U0001F600\u2028\u007F\u0001\n\u200D\uFEFF\"\\"
    expected = r'[true,"\uD83D\uDE00\u2028\u007F\u0001\n' + "\u200D" + r'\uFEFF\"\\"]'
    assert coerce([True, text], "Str") == expected
    fields = [{"name": name, "typeName": kind, "defaultValue": _lit(default)} for name, kind, default in (
        ("f", "Set<Float>", []), ("n", "Float", 1), ("hit", "Bool", False),
        ("label", "Str", ""), ("labels", "Set<Str>", []))]
    x = _member("req", "x")
    pair = {"$type": "set", "elements": [_lit(True), _member("req", "s")]}
    writes = [{"$type": "assign", "targetField": "f", "value": {"$type": "set", "elements": [_lit(2000000000), x]}},
              {"$type": "assign", "targetField": "n", "value": x},
              {"$type": "assign", "targetField": "label", "value": pair},
              {"$type": "assign", "targetField": "labels", "value": pair, "setAdd": True}]
    read = {"$type": "assign", "targetField": "hit", "value": _bin("&&", _bin("in", x, _ident("f")),
            _bin("in", _lit(0.0), {"$type": "set", "elements": [_lit(-0.0)]}))}
    state = None
    for body in (writes + [read], [read]):
        state = _run(_synthetic_bundle(body, fields), {"x": -0.0, "s": text}, state)["state"]
        assert state.fields["hit"] and math.copysign(1, state.fields["n"]) == 1
        assert all(math.copysign(1, x) == 1 for x in state.fields["f"])
        assert state.fields["label"] == expected and state.fields["labels"] == {expected}
        state.fields = json.loads(json.dumps(to_json_value(state.fields)))
        state.processed_envelope_ids.clear()


def test_nested_members_preserve_boolean_and_use_dotnet_number_text() -> None:
    from autoorg_core.value_types import coerce, literal_set, member_text, to_json_value

    values = literal_set([[1], [True]])
    assert coerce(values, "Set<Str>", state=True) == {"[1]", "[true]"}
    with pytest.raises(ValueError, match="32-bit"):
        coerce(values, "Set<List<Int>>", state=True)
    groups = coerce([[2], [20]], "Set<List<Float>>", state=True)
    assert member_text([1]) == member_text([1.0])
    assert to_json_value(groups) == [[20], [2]]
    assert all(type(x[0]) is float for x in groups)
    with pytest.raises(ValueError, match="finite"):
        literal_set([[float("inf")]])


def test_local_set_does_not_collapse_bool_and_int_before_state_validation() -> None:
    fields = [{"name": "seen", "typeName": "Set<Str>", "defaultValue": _lit([])}]
    body = [{"$type": "assign", "targetField": "local", "value": {"$type": "set", "elements": [_lit(1), _lit(True)]}},
            {"$type": "assign", "targetField": "seen", "value": _ident("local")}]
    assert _run(_synthetic_bundle(body, fields), {})["state"].fields["seen"] == {"1", "True"}
    fields[0]["typeName"] = "Set<Int>"
    assert _run(_synthetic_bundle(body, fields), {})["code"] == "EVAL_ERROR"


def test_state_load_checks_aliases_and_preserves_missing_fields_atomically() -> None:
    from autoorg_core.kernel import OrgContractViolationError
    from autoorg_core.value_types import coerce_state_fields

    actor = {"stateFields": [{"name": t, "typeName": t} for t in (
        "Int", "Int64", "Double", "Decimal", "Bool", "Str", "Id", "Hash", "File")]}
    fields = {"Int64": -(2**63), "Double": 1, "Decimal": 2, "Str": False, "Id": True, "Hash": False,
              "File": {"id": "doc", "sha256": "abc", "media_type": "text/plain", "size_bytes": 3.0}, "Bool": None}
    coerce_state_fields(actor, fields)
    assert "Int" not in fields and fields["Bool"] is None and fields["Int64"] == -(2**63)
    assert type(fields["Double"]) is float and type(fields["Decimal"]) is float
    assert (fields["Str"], fields["Id"], fields["Hash"]) == ("False", "True", "False")
    assert type(fields["File"]["size_bytes"]) is int
    invalid = {"Int": 1.0, "Int64": 2**63}
    with pytest.raises(OrgContractViolationError, match="EVAL_ERROR"):
        coerce_state_fields(actor, invalid)
    assert type(invalid["Int"]) is float


def test_tck_step_turn_round_trips_local_set_literal_and_nested_state() -> None:
    from autoorg_core.tck_adapter import handle_tck_request

    fields = [{"name": "seen", "typeName": "Set<Float?>", "defaultValue": _lit([])},
              {"name": "groups", "typeName": "List<Set<Int>>", "defaultValue": _lit([[1.0]])}]
    body = [{"$type": "assign", "targetField": "local", "value": {
        "$type": "set", "elements": [_lit(2), _lit(3.5), _lit(None)]}},
        {"$type": "if", "condition": _member("req", "replace"), "thenBranch": [
            {"$type": "assign", "targetField": "seen", "value": _ident("local")}], "elseBranch": [
            {"$type": "assign", "targetField": "seen", "setAdd": True, "value": _lit(4)}]}]
    request = {"bundle": _synthetic_bundle(body, fields), "actorName": "Gate", "key": "__singleton__",
               "envelope": {"envelopeId": "e1", "correlationId": "c", "sender": "X", "target": "Gate",
                            "msgType": "Req", "payload": {"replace": True}}}
    first = handle_tck_request("step_turn", request, runtime_name="test")
    request["state"] = json.loads(json.dumps(first["state"]))
    request["envelope"].update(envelopeId="e2", payload={"replace": False})
    second = handle_tck_request("step_turn", request, runtime_name="test")
    result = json.loads(json.dumps(second["state"]))["fields"]
    assert result == {"seen": {"__set__": [None, 2.0, 3.5, 4.0]}, "groups": [[1]]}
    assert all(type(x) is float for x in result["seen"]["__set__"][1:])
    assert type(result["groups"][0][0]) is int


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
    intervening.fields["tags"] = ["theirs"]
    intervening.fields["note"] = 3.0
    intervening.processed_envelope_ids.add("e0")
    sess.rebase_state(intervening)
    done = sess.resume(step["continuation_id"], "ok")
    assert done["outcome"] == "committed"
    assert done["state"].fields["tags"] == {"theirs", "mine"}
    assert done["state"].fields["note"] == "3"
    assert intervening.fields == {"tags": ["theirs"], "note": 3.0}


@pytest.mark.parametrize("invalid", [False, True])
def test_rebase_checks_fresh_numeric_state_and_preserves_typed_pending_writes(invalid) -> None:
    fields = [{"name": "seen", "typeName": "Set<Int>", "defaultValue": _lit([])},
              {"name": "amount", "typeName": "Float", "defaultValue": _lit(0)}]
    body = [{"$type": "assign", "targetField": "seen", "value": _lit(2.0), "setAdd": True},
            {"$type": "assign", "targetField": "amount", "value": _lit(4)},
            {"$type": "let_judge", "varName": "v", "judgeName": "Review", "args": []}]
    kernel = PythonOrgStepKernel(_synthetic_bundle(body, fields, reentrant=True))
    state = kernel.create_initial_state("Gate")
    session = kernel.begin_turn("Gate", "k", state, OrgEnvelope("e", "c", "X", "Gate", "Req", {}))
    step = session.advance()
    fresh = state.clone()
    fresh.fields["seen"] = [1.25 if invalid else 1.0]
    session.rebase_state(fresh)
    done = session.resume(step["continuation_id"], True)
    if invalid:
        assert done["code"] == "EVAL_ERROR" and "state" not in done
        assert fresh.fields["seen"] == [1.25] and not fresh.processed_envelope_ids
    else:
        result = done["state"].fields
        assert result["seen"] == {1, 2} and all(type(x) is int for x in result["seen"])
        assert result["amount"] == 4 and type(result["amount"]) is float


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
    assert coerce([1, 2, 2], "Set<Int>") == {1, 2}
    assert type(next(iter(coerce([2], "Set<Float>")))) is float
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
        for bad in (3_000_000_000, -3_000_000_000, 1.5, "7", True, None):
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




def test_role_set_uses_utf16_ordinal_order_and_lists_keep_their_order():
    bundle = _synthetic_bundle([{"$type": "assign_role_task", "taskName": "Approve",
                                 "args": [], "rolesExpr": _member("req", "roles")}])
    roles = ["Legal", "Audit", "\ue000", "\U00010000"]
    for value, expected in [(roles, roles), (set(roles), ["Audit", "Legal", "\U00010000", "\ue000"])]:
        step = _run(bundle, {"roles": value})
        assert [effect["role"] for effect in step["outbox"]] == expected
