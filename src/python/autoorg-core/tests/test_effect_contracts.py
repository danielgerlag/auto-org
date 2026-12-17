"""Effect assertions are checked against committed requests and the final candidate turn."""
import pytest

from autoorg_core.bundle import OrgBundleIntegrityError
from autoorg_core.kernel import OrgEnvelope, PythonOrgStepKernel, effect_hash, eval_expr
from autoorg_core.migration import migrate_actor_state
from autoorg_core.tck_adapter import handle_tck_request


def ident(name):
    return {"$type": "ident", "name": name}


def lit(value):
    return {"$type": "lit", "value": value}


def contracts():
    args = [ident("arg"), ident("amount")]
    call = {"$type": "let_call", "toolName": "Tool", "opName": "op", "args": args}
    request = {"$type": "assign_role_task", "taskName": "ApproveOp", "contextArgs": [], "rolesExpr": ident("Role"),
               "payloadHashExpr": {"$type": "call", "funcName": "effect_hash", "args": [lit("Tool.op"), *args]}}
    approval = {"$type": "call", "funcName": "approved_by", "args": [ident("Role"), *args]}
    predicate = {"$type": "binary", "op": "implies",
                 "left": {"$type": "binary", "op": ">", "left": ident("amount"), "right": lit(100)},
                 "right": approval}
    rule = {"actorName": "Actor", "toolName": "Tool", "opName": "op", "arguments": ["arg", "amount"]}
    key = {"name": "arg", "typeName": "Id"}
    actor = {"name": "Actor", "keyBy": key,
             "stateFields": [{"name": "amount", "typeName": "Int", "defaultValue": lit(101)}],
             "handlers": [{"msgType": msg, "paramName": "m", "allowedSources": ["*"], "body": body}
                          for msg, body in [("Request", [request]), ("Direct", [call]), ("ApproveOp", [call])]]}
    role_task = {"name": "ApproveOp", "contextParams": [], "prompt": "Approve?",
                 "responseFields": [{"name": "approved", "typeName": "Bool", "optional": False, "defaultValue": None}],
                 "authorizesWhen": ident("approved")}
    return {"ir": {"name": "Effects", "actors": [actor], "messages": [], "judges": [], "agents": [],
                   "roles": [{"name": "Role", "timeoutAction": "expire"}], "roleTasks": [role_task], "decisions": [],
                   "tools": [{"name": "Tool", "effect": "ExternalIrreversible",
                              "opDecls": [{"name": "op", "params": [key, {"name": "amount", "typeName": "Int"}]}]}],
                   "verifications": [{"name": "Safety", "effects": [
                       dict(rule, name="Large", predicate=predicate), dict(rule, name="Once", keyArgument="arg")]}]}}


def turn(kernel, state, msg="Direct", *, sender="Role", key="T1", envelope_id="e", **payload):
    env = OrgEnvelope(envelope_id, "corr", sender, "Actor", msg, {"arg": key, "role": "Role", "approved": True} | payload)
    return kernel.begin_turn("Actor", key, state, env).advance()


def rejected(step):
    assert step["outcome"] == "contract_violation" and step["code"] == "EFFECT_VIOLATION", step
    assert "outbox" not in step and "state" not in step


def test_effect_support_does_not_silently_enable_conservation():
    bundle = contracts()
    bundle["ir"]["verifications"][0]["conservations"] = [{"name": "Balance"}]
    with pytest.raises(OrgBundleIntegrityError, match="Conservation"):
        PythonOrgStepKernel(bundle)


def test_hash_vector_utf8_framing_and_types():
    assert effect_hash("Pay.send", "abc:λ", 250, True) == "07867be3a563d92ab8d1aa89bde97d2d8e76c1bb2dad7e8c00df306aefd7c23a"
    assert len({effect_hash("Tool.op", value) for value in (1, True, "1")}) == 3
    for invalid in (None, [], {}, 1.0, 2**31, -(2**31) - 1):
        with pytest.raises(ValueError):
            effect_hash("Tool.op", invalid)
    with pytest.raises(ValueError, match="only in effect"):
        eval_expr({"$type": "call", "funcName": "approved_by", "args": [ident("Role")]}, {"Role": "Role"})


def test_tck_prior_gate_exact_grant_and_consumption():
    bundle = contracts()
    bundle["ir"]["verifications"][0]["effects"].pop()  # Gate consumption must work without at_most_once.
    def step(msg, state, env_id):
        request = {"bundle": bundle, "actorName": "Actor", "key": "T1", "state": state,
                   "envelope": {"envelopeId": env_id, "correlationId": "c", "sender": "Role", "target": "Actor",
                                "msgType": msg, "payload": {"arg": "T1", "role": "Role", "hash": digest, "approved": True}}}
        return handle_tck_request("step_turn", request, runtime_name="python")
    digest = "5378b778d4c21ae8873a7cbc2a28da4f8872687ba4abc6451287904e0718c298"
    assert step("ApproveOp", None, "bad")["errorCode"] == "EFFECT_VIOLATION"
    request = step("Request", None, "req")
    assert request["outbox"][0]["boundHash"] == digest
    assert request["state"]["effectLedger"] == [f"gate:Role:ApproveOp:{digest}"]
    paid = step("ApproveOp", request["state"], "ok")
    assert paid["outbox"][0]["kind"] == "irreversible_tool"
    assert not paid["state"].get("effectLedger")
    assert step("ApproveOp", paid["state"], "replay")["errorCode"] == "EFFECT_VIOLATION"


def test_only_matching_current_grant_can_authorize_the_actual_intent():
    kernel = PythonOrgStepKernel(contracts())
    state = kernel.create_initial_state("Actor")
    pending = turn(kernel, state, "Request", envelope_id="req")["state"]
    digest = effect_hash("Tool.op", "T1", 101)
    pending.fields.update(approved=True, Role="Other", hash=digest)
    rejected(turn(kernel, pending, "Direct", hash=digest))
    for mismatch in ({"arg": "other"}, {"sender": "Other"}, {"role": "Other"}, {"approved": False},
                     {"hash": effect_hash("Tool.other", "T1", 101)}):
        rejected(turn(kernel, pending, "ApproveOp", **({"hash": digest} | mismatch)))
    pending.fields["amount"] = 102
    rejected(turn(kernel, pending, "ApproveOp", hash=digest))
    pending.fields["amount"] = 101
    committed = turn(kernel, pending, "ApproveOp", hash=digest)["state"]
    assert committed.effect_ledger == {"once:Tool.op"}
    assert pending.effect_ledger == {f"gate:Role:ApproveOp:{digest}"}
    assert not state.effect_ledger


def test_request_in_grant_turn_is_not_prior_authorization():
    bundle = contracts()
    request, _, grant = bundle["ir"]["actors"][0]["handlers"]
    grant["body"] = request["body"] + grant["body"]
    kernel = PythonOrgStepKernel(bundle)
    state = kernel.create_initial_state("Actor")
    digest = effect_hash("Tool.op", "T1", 101)
    rejected(turn(kernel, state, "ApproveOp", hash=digest))
    pending = turn(kernel, state, "Request", envelope_id="request")["state"]
    paid = turn(kernel, pending, "ApproveOp", hash=digest)
    assert paid["state"].effect_ledger == {f"gate:Role:ApproveOp:{digest}", "once:Tool.op"}


def test_once_per_call_and_instance_not_per_declaration_or_envelope():
    bundle = contracts()
    rules = bundle["ir"]["verifications"][0]["effects"]
    rules.append(dict(rules[1], name="OnceAgain"))
    kernel = PythonOrgStepKernel(bundle)
    initial = kernel.create_initial_state("Actor")
    initial.fields["amount"] = 100
    paid = turn(kernel, initial)["state"]
    assert turn(kernel, paid)["outcome"] == "duplicate"
    migrated = migrate_actor_state(kernel.actors["Actor"], paid, None)
    paid.effect_ledger.clear()
    rejected(turn(kernel, migrated, envelope_id="new"))
    assert turn(kernel, initial, key="T2")["outcome"] == "committed"
    bundle["ir"]["actors"][0]["handlers"][1]["body"] *= 2
    rejected(turn(PythonOrgStepKernel(bundle), initial))
    assert initial.effect_ledger == set()


def test_rebase_checks_staged_call_against_final_state_and_fresh_ledger():
    bundle = contracts()
    body = bundle["ir"]["actors"][0]["handlers"][1]["body"]
    body.append({"$type": "let_judge", "judgeName": "J", "varName": "r", "args": []})
    bundle["ir"]["verifications"][0]["effects"][0]["predicate"] = {
        "$type": "binary", "op": "==", "left": ident("amount"),
        "right": {"$type": "member", "target": ident("state"), "member": "amount"}}
    kernel = PythonOrgStepKernel(bundle)
    for changed in (True, False):
        initial = kernel.create_initial_state("Actor")
        sess = kernel.begin_turn("Actor", "T1", initial, OrgEnvelope("e", "c", "Client", "Actor", "Direct", {}))
        pending = sess.advance()
        fresh = initial.clone()
        if changed:
            fresh.fields["amount"] += 1
        else:
            fresh.effect_ledger.add("once:Tool.op")
        sess.rebase_state(fresh)
        rejected(sess.resume(pending["continuation_id"], True))


@pytest.mark.parametrize("implied", [False, True])
def test_effect_requires_boolean_true_not_a_truthy_value(implied):
    bundle = contracts()
    rule = bundle["ir"]["verifications"][0]["effects"][0]
    if implied:
        rule["predicate"]["right"] = lit(1)
    else:
        rule["predicate"] = lit("true")
    kernel = PythonOrgStepKernel(bundle)
    rejected(turn(kernel, kernel.create_initial_state("Actor")))


@pytest.mark.parametrize("values", [["other", 80], ["T1", True], ["T1", 1.0], ["T1", 2**31], ["T1"], ["T1", 1, 2]])
def test_wrong_business_key_or_argument_shape_rolls_back(values):
    bundle = contracts()
    bundle["ir"]["actors"][0]["handlers"][1]["body"][0]["args"] = list(map(lit, values))
    kernel = PythonOrgStepKernel(bundle)
    rejected(turn(kernel, kernel.create_initial_state("Actor")))


@pytest.mark.parametrize("invalid", ["actor", "agent", "world", "agent_emit", "actor_emit", "params", "stateless",
                                     "role", "approval_args", "tunable", "unbound", "key", "type", "operation",
                                     "verify_name", "effect_name", "invariant_name"])
def test_invalid_contracts_are_rejected_before_any_turn(invalid):
    bundle = contracts()
    ir = bundle["ir"]
    block = ir["verifications"][0]
    actor = ir["actors"][0]
    predicate = block["effects"][0]["predicate"]
    if invalid == "actor":
        ir["actors"].append(dict(actor, name="Other"))
    elif invalid == "agent":
        ir["agents"].append({"name": "Agent", "tools": [{"toolName": "Tool", "allowedOps": []}]})
    elif invalid == "world":
        block["externalEmits"] = [{"msgType": "ApproveOp"}]
    elif invalid == "agent_emit":
        ir["agents"].append({"name": "Agent", "emits": [{"msgType": "ApproveOp"}]})
    elif invalid == "actor_emit":
        actor["handlers"][0]["body"].append({"$type": "if", "thenBranch": [], "elseBranch": [
            {"$type": "emit", "msgType": "ApproveOp"}]})
    elif invalid == "params":
        block["effects"][0]["arguments"].reverse()
    elif invalid == "stateless":
        actor["isStateless"] = True
    elif invalid == "role":
        ir["roles"] = []
    elif invalid == "approval_args":
        predicate["right"]["args"].pop()
    elif invalid == "tunable":
        predicate["left"] = {"$type": "tunable", "defaultVal": 100}
    elif invalid == "unbound":
        predicate["left"] = ident("bad")
    elif invalid == "key":
        block["effects"][1]["keyArgument"] = "amount"
    elif invalid == "type":
        ir["tools"][0]["opDecls"][0]["params"][1]["typeName"] = "Float"
    elif invalid == "operation":
        ir["tools"][0]["effect"] = "Pure"
    elif invalid == "verify_name":
        ir["verifications"].append({"name": block["name"]})
    elif invalid == "effect_name":
        block["effects"].append(block["effects"][1])
    elif invalid == "invariant_name":
        block["invariants"] = [{"name": "Once"}]
    with pytest.raises(ValueError, match="EFFECT_VIOLATION"):
        PythonOrgStepKernel(bundle)
