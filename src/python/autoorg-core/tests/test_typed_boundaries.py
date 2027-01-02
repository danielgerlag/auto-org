"""Results an actor turn binds hold values of their declared types. .NET `TypedBoundaryTests` reads the same cases."""
from decimal import Decimal
import enum
import json
from pathlib import Path

import pytest

from autoorg_core import OrgEnvelope, PythonOrgStepKernel
from autoorg_core.value_types import OrgValueTypeError, decode_text_result, to_json_value, validate_return_value

CASES = json.loads((Path(__file__).resolve().parents[4] / "tests/fixtures/values/typed-boundaries.json").read_text("utf-8"))
ENUMS = CASES["enums"]


def _same(actual, expected):
    return json.dumps(to_json_value(actual)) == json.dumps(expected)


@pytest.mark.parametrize("case", CASES["results"], ids=json.dumps)
def test_results_are_checked_against_their_declared_type(case):
    if case.get("reject"):
        with pytest.raises(OrgValueTypeError):
            validate_return_value("tool", case["type"], case["value"], ENUMS)
    else:
        assert _same(validate_return_value("tool", case["type"], case["value"], ENUMS), case["expect"])


class _Named(enum.Enum):
    Gold = 1


class _Valued(str, enum.Enum):
    GOLD = "Gold"


def test_results_accept_host_representations():
    assert validate_return_value("tool", "Tier", _Named.Gold, ENUMS) == "Gold"
    assert validate_return_value("tool", "Tier", _Valued.GOLD, ENUMS) == "Gold"
    assert _same(validate_return_value("tool", "Int64", Decimal(7), ENUMS), 7)
    assert _same(validate_return_value("tool", "Float", Decimal("2.5"), ENUMS), 2.5)
    assert validate_return_value("tool", "List<Int>", (1, 2), ENUMS) == [1, 2]
    for bad in (float("nan"), float("inf"), Decimal("NaN"), 10**400):
        with pytest.raises(OrgValueTypeError):
            validate_return_value("tool", "Float", bad, ENUMS)


@pytest.mark.parametrize("case", CASES["text"], ids=json.dumps)
def test_text_results_decode_to_the_declared_type(case):
    assert _same(decode_text_result(case["type"], case["value"]), case["expect"])


def _handler(msg, *body):
    return {"handlerKind": "on", "msgType": msg, "paramName": "m", "allowedSources": ["C"], "body": list(body)}


def _call(op, var="r"):
    return {"$type": "let_call", "varName": var, "toolName": "Risk", "opName": op, "args": []}


def _assign(field, value=None):
    return {"$type": "assign", "targetField": field, "value": value or {"$type": "ident", "name": "r"}}


def _turn(msg):
    handlers = [
        _handler("Check", _call("blocked"), _assign("blocked")),
        _handler("Lookup", {"$type": "let_extern", "varName": "r", "externName": "flagged", "args": []}, _assign("blocked")),
        _handler("Discard", _call("blocked", None), _assign("blocked", {"$type": "lit", "value": True})),
        _handler("Grade", _call("tier"), _assign("tier")),
    ]
    kernel = PythonOrgStepKernel({"orgName": "Gate", "orgVersion": "1.0", "ir": {
        "name": "Gate", "version": "1.0",
        "enums": [{"name": "Tier", "values": ["Basic", "Gold"]}],
        "messages": [{"name": h["msgType"], "fields": [{"name": "id", "typeName": "Id"}]} for h in handlers],
        "tools": [{"name": "Risk", "effect": "ReadOnly", "opDecls": [
            {"name": "blocked", "params": [], "returnType": "Bool"},
            {"name": "tier", "params": [], "returnType": "Tier"}]}],
        "externFns": [{"name": "flagged", "params": [], "returnType": "Bool", "ensures": None}],
        **{k: [] for k in ("memories", "memoryGroups", "judges", "decisions", "roles", "agents", "policies", "verifications")},
        "actors": [{"name": "A", "keyBy": {"name": "id", "typeName": "Id"}, "memoryGroups": [], "handlers": handlers,
                    "stateFields": [
                        {"name": "blocked", "typeName": "Bool", "defaultValue": {"$type": "lit", "value": False}},
                        {"name": "tier", "typeName": "Tier", "defaultValue": {"$type": "lit", "value": "Basic"}}]}],
    }})
    session = kernel.begin_turn("A", "k", kernel.create_initial_state("A"), OrgEnvelope("e", "c", "C", "A", msg, {"id": "k"}))
    step = session.advance()
    assert step["outcome"] == "need_effect"
    return session, lambda value: session.resume(step["continuation_id"], value)


@pytest.mark.parametrize("msg, result", [("Check", "false"), ("Check", None), ("Lookup", 1), ("Grade", "Platinum")])
def test_kernel_rolls_back_a_turn_whose_bound_result_has_the_wrong_type(msg, result):
    step = _turn(msg)[1](result)
    assert (step["outcome"], step["code"]) == ("contract_violation", "RETURN_TYPE_VIOLATION")


def test_kernel_binds_valid_results_and_ignores_discarded_ones():
    assert _turn("Check")[1](True)["state"].fields["blocked"] is True
    assert _turn("Grade")[1]("Gold")["state"].fields["tier"] == "Gold"
    assert _turn("Discard")[1]("anything")["state"].fields["blocked"] is True
    for msg in ("Check", "Lookup", "Grade"):
        session, resume = _turn(msg)
        assert resume(session.sample_pending_result("Passed"))["outcome"] == "committed"
