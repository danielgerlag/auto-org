"""Proof-carrying bundle certificates: canonical hashing, DSSE/ECDSA verification, and strict_formal enforcement."""
from __future__ import annotations

import base64
import copy
import hashlib
import json
from pathlib import Path

import pytest

from autoorg_core.bundle import (
    OrgBundleIntegrityError,
    ProofPolicy,
    can_hot_swap,
    compute_contract_sha256,
    compute_law_sha256,
    verify_bundle_integrity,
)
from autoorg_core.kernel import PythonOrgStepKernel
from autoorg_core.proof import (
    canonical_json,
    canonical_sha256,
    certificate_binding_errors,
    compute_abstraction_sha256,
    compute_ir_sha256,
    generate_key_pair,
    load_public_key_pem,
    open_envelope,
    sign_certificate,
    strict_formal_blockers,
)

FIXTURES = Path(__file__).parent / "fixtures"
SIGNED = FIXTURES / "cert-desk.signed.orgir.json"
PUBKEY = FIXTURES / "cert-desk.pub.pem"
# Byte-for-byte what `aorg build` wrote before proof certificates (shared with ProofCertificateTests).
PRE_CERTIFICATE = Path(__file__).resolve().parents[4] / "tests/fixtures/bundles/pre-certificate-desk.orgir.json"
SUPPORT_DESK = Path(__file__).resolve().parents[4] / "examples/SimpleSupportDesk/langgraph/desk.orgir.json"


def _signed_bundle() -> dict:
    return json.loads(SIGNED.read_text(encoding="utf-8"))


def _trusted() -> list[str]:
    return [PUBKEY.read_text(encoding="utf-8")]


def test_unsupported_conservation_cannot_be_ignored_even_without_proof_policy() -> None:
    bundle = _signed_bundle()
    bundle["ir"]["verifications"][0]["conservations"] = [{"name": "Balanced"}]
    with pytest.raises(OrgBundleIntegrityError, match="Conservation"):
        verify_bundle_integrity(bundle, ProofPolicy.UNSAFE_UNVERIFIED)
    with pytest.raises(OrgBundleIntegrityError, match="Conservation"):
        PythonOrgStepKernel(bundle)
    allowed, reason = can_hot_swap(bundle, _signed_bundle())
    assert not allowed and "Conservation" in reason


@pytest.mark.parametrize("key", ["verifications", "conservations"])
def test_direct_kernel_rejects_noncanonical_claim_keys(key: str) -> None:
    bundle = _signed_bundle()
    ir = bundle["ir"]
    block = ir["verifications"][0]
    block["conservations"] = [{"name": "Balanced"}]
    obj = ir if key == "verifications" else block
    obj[key.upper()] = obj.pop(key)
    with pytest.raises(OrgBundleIntegrityError, match=key):
        PythonOrgStepKernel(bundle)


@pytest.mark.parametrize("malformed", [None, {}, "bad", [None], [42]])
def test_malformed_verifications_reject_hot_swap(malformed) -> None:
    candidate = _signed_bundle()
    candidate["ir"]["verifications"] = malformed
    allowed, reason = can_hot_swap(_signed_bundle(), candidate)
    assert not allowed and "verifications" in reason


def _signed_cert(bundle: dict) -> dict:
    cert, err = open_envelope(bundle["attestation"]["envelope"], [load_public_key_pem(_trusted()[0])])
    assert cert is not None, err
    return cert


def _assured(bundle: dict | None = None, **requirements) -> tuple[dict, dict]:
    bundle = bundle or _signed_bundle()
    bundle["ir"]["assurance"] = {
        "name": "Production", "unboundedSafety": False, "verifiedLiveness": False,
        "protectedIrreversibleEffects": False, "noVacuity": True, "mutationScore": None,
        **requirements,
    }
    return bundle, copy.deepcopy(bundle["attestation"]["certificate"])


def _sign(bundle: dict, cert: dict) -> list[str]:
    priv, pub = generate_key_pair()
    ir = bundle["ir"]
    bundle["contractSha256"] = compute_contract_sha256(ir)
    cert.update(contractSha256=bundle["contractSha256"], irSha256=compute_ir_sha256(ir),
                abstractionSha256=compute_abstraction_sha256(ir))
    if bundle.get("bundleVersion") == "1.1":
        bundle["lawSha256"] = cert["lawSha256"] = compute_law_sha256(ir)
    bundle["attestation"]["envelope"] = sign_certificate(cert, priv)
    return [pub]


def test_conservation_cannot_be_omitted_or_promoted_by_a_trusted_signer():
    bundle, cert = _assured(unboundedSafety=True)
    cert["engines"].append(dict(name="induction", completed=True, passed=True, decisionsSkipped=0))
    cert["properties"].append(dict(_unbounded("proved", True), inductionStatus="Proved"))
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    extra = dict(_unbounded("proved", True), kind="conservation", name="Balanced", inductionStatus="Proved")
    cert["properties"].append(extra)
    with pytest.raises(OrgBundleIntegrityError, match="conservation"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    cert["properties"].pop()
    ir = bundle["ir"]
    term = dict(owner="PayActor", field="total", inTransit=False)
    ir["verifications"][0]["conservations"] = [dict(name="Balanced", left=[term], right=[term])]
    keys = _sign(bundle, cert)
    for policy in ProofPolicy:
        with pytest.raises(OrgBundleIntegrityError, match="Conservation"):
            verify_bundle_integrity(bundle, policy, trusted_keys=keys)
    errors = certificate_binding_errors(cert, org_name=ir["name"], ir=ir, contract_sha256=bundle["contractSha256"],
                                        law_sha256=bundle["lawSha256"])
    assert any("not eligible for strict_formal" in error for error in errors)


def test_same_key_relations_are_never_strict_formal():
    """Mirrors KeyRelationProofTests: induction-only relations block strict_formal in the certificate and the IR."""
    bundle = _signed_bundle()
    cert = _signed_cert(bundle)
    assert strict_formal_blockers(cert) == []
    cert["properties"].append(dict(_unbounded("proved", False), kind="key_invariant", name="Consistent"))
    assert any("same-key relational" in b for b in strict_formal_blockers(cert))
    cert["properties"].pop()
    ir = bundle["ir"]
    ir["verifications"][0]["keyRelations"] = [{"name": "Consistent"}]
    errors = certificate_binding_errors(cert, org_name=ir["name"], ir=ir, contract_sha256=bundle["contractSha256"],
                                        law_sha256=bundle["lawSha256"])
    assert any("Same-key relational invariants are not eligible for strict_formal" in e for e in errors)
    ir["verifications"][0]["KEYRELATIONS"] = ir["verifications"][0].pop("keyRelations")
    with pytest.raises(OrgBundleIntegrityError, match="keyRelations"):
        PythonOrgStepKernel(bundle)


@pytest.mark.parametrize("policy", list(ProofPolicy))
def test_assurance_always_requires_opened_envelope(policy):
    bundle, cert = _assured(mutationScore=80)
    cert["mutation"] = dict(complete=True, fullScope=True, total=5, killed=4, survived=1,
                            inconclusive=0, unsupported=0, score=80)
    keys = _sign(bundle, cert)
    att = bundle["attestation"]
    att.update(passed=False, tier="dev_bfs", certificate={})
    verify_bundle_integrity(bundle, policy, trusted_keys=keys)
    with pytest.raises(OrgBundleIntegrityError, match="no trusted proof keys"):
        verify_bundle_integrity(bundle, policy, trusted_keys=[])
    with pytest.raises(OrgBundleIntegrityError, match="older than minimum"):
        verify_bundle_integrity(bundle, policy, trusted_keys=keys, min_verifier_version="99.0.0")
    att.update(passed=True, tier="strict_formal", certificate=copy.deepcopy(cert))
    del cert["mutation"]
    keys = _sign(bundle, cert)
    with pytest.raises(OrgBundleIntegrityError, match="mutation"):
        verify_bundle_integrity(bundle, policy, trusted_keys=keys)
    del att["envelope"]
    with pytest.raises(OrgBundleIntegrityError, match="signature"):
        verify_bundle_integrity(bundle, policy, trusted_keys=keys)


def test_assurance_contract_hash_and_hot_swap():
    bundle, cert = _assured()
    ir = bundle["ir"]
    keys = _sign(bundle, cert)
    canonical = ("ORG:CertDesk\nMSG:Pay(id:Id,amount:Int)\n"
                 f"ASSURANCE:{canonical_sha256(ir['assurance'])}\n")
    assert bundle["contractSha256"] == hashlib.sha256(canonical.encode()).hexdigest()
    assert can_hot_swap(bundle, bundle, trusted_keys=keys)[0]
    assert not can_hot_swap(bundle, _signed_bundle())[0]
    ir["assurance"]["name"] = "Other"
    with pytest.raises(OrgBundleIntegrityError, match="contract_sha256 mismatch"):
        verify_bundle_integrity(bundle, trusted_keys=keys)


def test_null_assurance_does_not_change_legacy_contract_or_policy():
    bundle = _signed_bundle()
    bundle["ir"]["assurance"] = None
    verify_bundle_integrity(bundle, ProofPolicy.DEV_BFS, trusted_keys=[])


@pytest.mark.parametrize("change", [
    lambda a: a.update(unknown=True), lambda a: a.update(name=" "), lambda a: a.pop("mutationScore"),
    lambda a: a.update(noVacuity=1), lambda a: a.update(mutationScore=True), lambda a: a.update(mutationScore=-1),
    lambda a: a.update(mutationScore=101), lambda a: a.update(noVacuity=False), lambda a: a.clear(),
])
def test_malformed_or_empty_assurance_rejected(change):
    bundle, cert = _assured()
    change(bundle["ir"]["assurance"])
    with pytest.raises(OrgBundleIntegrityError, match="assurance"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


@pytest.mark.parametrize("change", [
    lambda b, c: b["verifications"].append(copy.deepcopy(b["verifications"][0])),
    lambda b, c: b["verifications"][0].update(temporals=[{"name": "NonNeg"}]),
    lambda b, c: b["verifications"][0].update(monitors=[{"name": "Unsupported"}]),
    lambda b, c: b["verifications"][0]["invariants"].append({"name": "Missing"}),
    lambda b, c: c["engines"][0].update(exhaustive=False),
    lambda b, c: c["engines"][0].update(completed=False, required=False),
    lambda b, c: c["engines"].insert(0, None),
    lambda b, c: c["bounds"].clear(), lambda b, c: c["bounds"].append(c["bounds"][0]),
    lambda b, c: c["coverage"].update(verifyBlocks=2), lambda b, c: c["coverage"].update(propertiesProved=True),
    lambda b, c: c["coverage"].update(propertiesChecked=2), lambda b, c: c["coverage"].update(vacuousProperties=None),
    lambda b, c: c["properties"].append(c["properties"][-1]),
    lambda b, c: c["properties"][-1].update(engine="other"), lambda b, c: c["properties"][-1].update(scope="other"),
    lambda b, c: c["properties"][-1].update(kind="temporal", holdsInitially=False),
    lambda b, c: c["properties"].append(dict(c["properties"][-1], kind="monitor")),
    lambda b, c: c["properties"].append(_unbounded("skipped", None)),
    lambda b, c: c["properties"][-1].update(verify="Other"), lambda b, c: c["properties"][-1].update(name="Other"),
])
def test_assurance_reconciles_bfs_inventory_with_ir(change):
    bundle, cert = _assured()
    change(bundle["ir"], cert)
    with pytest.raises(OrgBundleIntegrityError, match="signed certificate"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


@pytest.mark.parametrize("kind", ["response", "precedence"])
def test_assured_recurring_progress_needs_triggered_finite_evidence(kind):
    bundle, cert = _recurring_bundle()
    _assured(bundle, verifiedLiveness=True)
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    monitor = next(p for p in cert["properties"] if p["kind"] == kind)
    original = monitor.copy()
    for change in (dict(triggerCount=None), dict(triggerCount=0), dict(scope="unbounded"), dict(result="skipped")):
        monitor.update(change)
        with pytest.raises(OrgBundleIntegrityError):
            verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
        monitor.clear()
        monitor.update(original)
    del bundle["ir"]["verifications"][0]["responses"]
    del cert["bounds"][0]["responses"]
    cert["properties"] = [p for p in cert["properties"] if p["kind"] != "response"]
    cert["coverage"].update(propertiesChecked=2, propertiesProved=2)
    with pytest.raises(OrgBundleIntegrityError, match="verified liveness"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


@pytest.mark.parametrize("change", [
    lambda rule, messages: rule.update(message="Unknown"),
    lambda rule, messages: rule.update(prerequisite="Unknown"),
    lambda rule, messages: messages.append(copy.deepcopy(messages[1])),
    lambda rule, messages: rule.update(matching=[]),
    lambda rule, messages: rule.update(matching=["id", "id"]),
    lambda rule, messages: rule.update(matching=["id", "unknown"]),
    lambda rule, messages: rule.update(matching=["amount"]),
    lambda rule, messages: messages[1]["fields"].pop(),
    lambda rule, messages: messages[0]["fields"].append(dict(name="amount", typeName="Int")),
    lambda rule, messages: messages[1]["fields"][1].update(typeName="Float"),
])
def test_signed_precedence_requires_resolved_messages_and_compatible_keys(change):
    bundle, cert = _recurring_bundle()
    _assured(bundle, verifiedLiveness=True)
    ir = bundle["ir"]
    change(ir["verifications"][0]["precedences"][0], ir["messages"])
    with pytest.raises(OrgBundleIntegrityError, match="precedence"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


def test_signed_precedence_allows_scalar_and_enum_fields_but_not_collections_or_empty_enums():
    bundle, cert = _recurring_bundle()
    _assured(bundle, verifiedLiveness=True)
    ir = bundle["ir"]
    ir["enums"].append(dict(name="Stage", values=["Ready", "Done"]))
    rule = ir["verifications"][0]["precedences"][0]
    rule["matching"].append("stage")
    for message in ir["messages"]:
        message["fields"].append(dict(name="stage", typeName="Stage"))
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    ir["enums"][0]["values"].clear()
    with pytest.raises(OrgBundleIntegrityError, match="precedence"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    for message in ir["messages"]:
        message["fields"][-1]["typeName"] = "Set<Str>"
    with pytest.raises(OrgBundleIntegrityError, match="precedence"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


@pytest.mark.parametrize("change", [
    lambda r: r.pop("trigger"),
    lambda r: r.pop("response"),
    lambda r: r.update(quantifierVar=""),
    lambda r: r.update(quantifierVar="true"),
    lambda r: r.update(withinSteps=-1),
    lambda r: r.update(withinSteps=True),
    lambda r: r.update(withinSteps=2**31),
    lambda r: r.update(trigger=r["trigger"]["left"]),
    lambda r: r.update(response={"$type": "lit", "value": 1}),
    lambda r: r["response"]["left"]["target"].update(name="other"),
    lambda r: r["trigger"]["left"].update(member="unknown"),
    lambda r: r["trigger"].update(op="+"),
    lambda r: r["response"].update(right={"$type": "lit", "value": True}),
    lambda r: r.update(trigger={"$type": "binary", "op": "||", "left": {"$type": "lit", "value": True},
                                "right": {"$type": "call", "funcName": "unknown", "args": []}}),
])
def test_signed_response_rejects_invalid_predicates_and_deadlines(change):
    bundle, cert = _recurring_bundle()
    _assured(bundle, verifiedLiveness=True)
    change(bundle["ir"]["verifications"][0]["responses"][0])
    with pytest.raises(OrgBundleIntegrityError, match="Resolves"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


def test_signed_response_binds_enum_and_virtual_escalated_even_with_zero_deadline():
    bundle, cert = _recurring_bundle()
    _assured(bundle, verifiedLiveness=True)
    ir = bundle["ir"]
    ir["enums"].append(dict(name="Stage", values=["Ready", "Done"]))
    fields = ir["actors"][0]["stateFields"]
    fields.append(dict(name="stage", typeName="Stage", defaultValue={"$type": "ident", "name": "Ready"}))
    rule = ir["verifications"][0]["responses"][0]
    field = {"$type": "member", "target": {"$type": "ident", "name": "a"}, "member": "stage"}
    rule.update(trigger={"$type": "binary", "op": "==", "left": {"$type": "ident", "name": "Ready"}, "right": field},
                response={"$type": "binary", "op": "||", "left": {**field, "member": "escalated"},
                          "right": {"$type": "binary", "op": "==", "left": field, "right": {"$type": "lit", "value": "Done"}}},
                withinSteps=0)
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    rule["trigger"]["left"]["name"] = "Unknown"
    with pytest.raises(OrgBundleIntegrityError, match="Resolves"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    rule["trigger"]["left"]["name"] = "Ready"
    fields.append(dict(name="escalated", typeName="Int", defaultValue={"$type": "lit", "value": 0}))
    with pytest.raises(OrgBundleIntegrityError, match="Resolves"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


@pytest.mark.parametrize("kind", ["temporal", "response"])
def test_signed_progress_requires_a_declared_actor_or_a_global_eventually_goal(kind):
    if kind == "response":
        bundle, cert = _recurring_bundle()
        _assured(bundle, verifiedLiveness=True)
        goal = bundle["ir"]["verifications"][0]["responses"][0]
    else:
        bundle, cert = _assured(verifiedLiveness=True)
        block = bundle["ir"]["verifications"][0]
        block["temporals"] = block.pop("invariants")
        cert["bounds"][0].update(invariants=[], temporals=["NonNeg"])
        goal = block["temporals"][0]
        cert["properties"][-1].update(kind="temporal", holdsInitially=False)

    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    del goal["targetCollection"]
    with pytest.raises(OrgBundleIntegrityError, match="actor target"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    for target in ("NotDeclared", "__global__", None):
        goal["targetCollection"] = target
        with pytest.raises(OrgBundleIntegrityError, match="actor target"):
            verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))

    goal.update(targetCollection="__global__", quantifierVar="__global__")
    if kind == "response":
        with pytest.raises(OrgBundleIntegrityError, match="actor target"):
            verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    else:
        goal["predicate"] = {"$type": "binary", "op": ">", "left": {"$type": "ident", "name": "agent_steps"},
                             "right": {"$type": "lit", "value": 0}}
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


@pytest.mark.parametrize("kind", ["invariant", "temporal"])
@pytest.mark.parametrize("global_goal", [False, True])
def test_signed_assertions_require_a_bound_predicate(kind, global_goal):
    bundle, cert = _assured(verifiedLiveness=kind == "temporal")
    ir = bundle["ir"]
    block = ir["verifications"][0]
    claim = block["invariants"][0]
    if kind == "temporal":
        block["temporals"] = block.pop("invariants")
        cert["bounds"][0].update(invariants=[], temporals=["NonNeg"])
        cert["properties"][-1].update(kind="temporal", holdsInitially=False)
    if global_goal:
        claim.update(targetCollection="__global__", quantifierVar="__global__")
        claim["predicate"] = {"$type": "binary", "op": ">", "left": {"$type": "ident", "name": "agent_steps"},
                              "right": {"$type": "lit", "value": 0}}
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    del claim["predicate"]
    with pytest.raises(OrgBundleIntegrityError, match="PayProof.NonNeg"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    for invalid in (None, {}, {"$type": "lit"}, {"$type": "ident", "name": "correlation_costs"},
                    {"$type": "member", "target": {"$type": "ident", "name": "other"}, "member": "total"},
                    {"$type": "member", "target": {"$type": "ident", "name": "a"}, "member": "typo"},
                    {"$type": "call", "funcName": "min", "args": [{"$type": "lit", "value": 1}]},
                    {"$type": "call", "funcName": "approved_by", "args": []},
                    {"$type": "binary", "op": "||", "left": {"$type": "lit", "value": True},
                     "right": {"$type": "call", "funcName": "unknown", "args": []}}):
        claim["predicate"] = invalid
        with pytest.raises(OrgBundleIntegrityError, match="PayProof.NonNeg"):
            verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    claim["predicate"] = {"$type": "lit", "value": True}
    del claim["quantifierVar"]
    with pytest.raises(OrgBundleIntegrityError, match="PayProof.NonNeg"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


def test_signed_predicates_preserve_global_counters_and_actor_only_scope():
    bundle, cert = _assured()
    ir = bundle["ir"]
    ir["roles"].append(dict(name="Manager"))
    ir["enums"].append(dict(name="Status", values=["Ready"]))
    claim = ir["verifications"][0]["invariants"][0]
    items = [{"$type": "ident", "name": name} for name in ("Ready", "Manager")]
    claim["predicate"] = {"$type": "binary", "op": "||",
                          "left": {"$type": "member", "target": {"$type": "ident", "name": "a"}, "member": "escalated"},
                          "right": {"$type": "call", "funcName": "non_empty", "args": [{"$type": "set", "elements": items}]}}
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    for counter in ("correlation_cost", "correlation_tokens", "agent_steps"):
        claim["predicate"] = {"$type": "binary", "op": ">=", "left": {"$type": "ident", "name": counter},
                              "right": {"$type": "lit", "value": 0}}
        with pytest.raises(OrgBundleIntegrityError, match="PayProof.NonNeg"):
            verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
        claim.update(targetCollection="__global__", quantifierVar="__global__")
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
        claim.update(targetCollection="PayActor", quantifierVar="a")


def test_assurance_liveness_needs_a_goal_that_starts_false():
    bundle, cert = _assured(verifiedLiveness=True)
    with pytest.raises(OrgBundleIntegrityError, match="temporal"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    block = bundle["ir"]["verifications"][0]
    block["temporals"] = block.pop("invariants")
    cert["bounds"][0].update(invariants=[], temporals=["NonNeg"])
    goal = cert["properties"][-1]
    goal.update(kind="temporal", holdsInitially=False)
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    for invalid in (True, None, 0):
        goal.update(holdsInitially=invalid)
        with pytest.raises(OrgBundleIntegrityError, match="initial"):
            verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


def test_assurance_induction_must_cover_every_invariant_and_can_only_rescue_allowed_vacuity():
    bundle, cert = _assured(unboundedSafety=True)
    cert["engines"].append(dict(name="induction", completed=True, passed=True, decisionsSkipped=0))
    proof = dict(_unbounded("proved", True), inductionStatus="ProvedWithLemmas")
    cert["properties"].append(proof)
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    for change in (dict(fuzzValidated=False), dict(engine="bfs"), dict(inductionStatus=None), dict(result="skipped"),
                   dict(scope="bounded"), dict(name="Other"), dict(verify="Other")):
        cert["properties"][-1] = dict(proof, **change)
        with pytest.raises(OrgBundleIntegrityError):
            verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    cert["properties"][-1] = proof
    cert["properties"].append(proof)
    with pytest.raises(OrgBundleIntegrityError):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    cert["properties"].pop()
    cert["coverage"].update(vacuousProperties=["PayProof.NonNeg"])
    bundle["ir"]["assurance"]["noVacuity"] = False
    with pytest.raises(OrgBundleIntegrityError, match="inconsistent vacuity"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    bundle["ir"]["assurance"]["noVacuity"] = True
    cert["coverage"].update(vacuousProperties=["PayProof.NonNeg"], propertiesProved=0)
    cert["properties"][-2]["result"] = "vacuous"
    with pytest.raises(OrgBundleIntegrityError, match="vacu"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    bundle["ir"]["assurance"]["noVacuity"] = False
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    cert["engines"].pop()
    with pytest.raises(OrgBundleIntegrityError, match="induction"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


def _use_decision(ir: dict) -> None:
    ir["actors"][0]["handlers"][0]["body"].append(
        {"$type": "let_decide", "varName": "route", "decisionName": ir["decisions"][0]["name"], "args": []})


def _producer(ir: dict, change) -> None:
    """A second actor feeding the proved actor, so it lies in the obligation's cone."""
    producer = copy.deepcopy(ir["actors"][0])
    message = ir["actors"][0]["handlers"][0]["msgType"]
    producer.update(name="Feeder")
    producer["handlers"][0]["body"].append({"$type": "emit", "msgType": message, "args": [], "targets": ["PayActor"]})
    ir["actors"].append(producer)
    change(producer)


@pytest.mark.parametrize("change", [
    lambda ir: ir["actors"][0]["stateFields"][0].update(typeName="Set<Int>"),
    lambda ir: ir["messages"][0]["fields"][0].update(typeName="List<Str>"),
    lambda ir: (_use_decision(ir), ir["decisions"][0].update(hitPolicy="unsupported")),
    lambda ir: _producer(ir, lambda a: a["stateFields"][0].update(typeName="Set<Int>")),
    lambda ir: _producer(ir, lambda a: a["handlers"][0].update(allowedSources=["*"])),
    lambda ir: ir["actors"][0]["handlers"][0].update(allowedSources=["*"]),
    lambda ir: ir["actors"][0]["handlers"][0].update(allowedSources=[]),
    lambda ir: ir["actors"][0]["handlers"][0].update(handlerKind="unsupported"),
    lambda ir: ir["actors"][0]["handlers"].append(ir["actors"][0]["handlers"][0]),
    lambda ir: ir["actors"][0]["handlers"][0]["body"].append(
        {"$type": "if", "thenBranch": [], "elseBranch": [{"$type": "unsupported"}]}),
    lambda ir: ir["actors"].clear(),
])
def test_assurance_rechecks_fuzz_fragment_for_signed_induction(change):
    bundle, cert = _assured(unboundedSafety=True)
    change(bundle["ir"])
    cert["engines"].append(dict(name="induction", completed=True, passed=True, decisionsSkipped=0))
    cert["properties"].append(dict(_unbounded("proved", True), inductionStatus="Proved"))
    with pytest.raises(OrgBundleIntegrityError, match="fuzz-validated induction"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


@pytest.mark.parametrize("change", [
    lambda ir: ir["enums"].append({"name": "Phase", "values": ["Idle", "Active"]}),
    lambda ir: ir["actors"][0]["stateFields"].append(dict(
        name="digest", typeName="Hash", defaultValue={"$type": "lit", "value": ""})),
    lambda ir: ir["actors"].append(dict(copy.deepcopy(ir["actors"][0]), name="Unrelated", stateFields=[
        dict(name="seen", typeName="Set<Int>", defaultValue={"$type": "set", "elements": []})])),
])
def test_assurance_fuzz_fragment_ignores_constructs_outside_the_obligation_cone(change):
    bundle, cert = _assured(unboundedSafety=True)
    change(bundle["ir"])
    cert["engines"].append(dict(name="induction", completed=True, passed=True, decisionsSkipped=0))
    cert["properties"].append(dict(_unbounded("proved", True), inductionStatus="Proved"))
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


@pytest.mark.parametrize("site", ["default", "nested", "decision", "extern"])
def test_effect_hash_is_accepted_under_signed_induction(site):
    bundle, cert = _assured(unboundedSafety=True)
    ir = bundle["ir"]
    call = {"$type": "call", "funcName": "effect_hash", "args": [{"$type": "lit", "value": "op"}]}
    actor = ir["actors"][0]
    if site == "default":
        actor["stateFields"].append(dict(name="digest", typeName="Str", defaultValue=call))
    elif site == "nested":
        actor["handlers"][0]["body"].append({"$type": "if", "condition": {"$type": "lit", "value": True},
                                             "thenBranch": [], "elseBranch": [{"$type": "require", "condition": {
                                                 "$type": "call", "funcName": "non_empty", "args": [call]}}]})
    elif site == "decision":
        ir["decisions"][0]["rows"][0]["result"] = call
        _use_decision(ir)
    else:
        ir["externFns"] = [dict(name="Digest", params=[], returnType="Str", ensures={
            "$type": "binary", "op": "==", "left": {"$type": "ident", "name": "result"}, "right": call})]
        actor["handlers"][0]["body"].append(
            {"$type": "let_extern", "varName": "digest", "externName": "Digest", "args": []})
    cert["engines"].append(dict(name="induction", completed=True, passed=True, decisionsSkipped=0))
    cert["properties"].append(dict(_unbounded("proved", True), inductionStatus="Proved"))
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


def test_assurance_accepts_fuzz_validated_non_approval_effects_and_rejects_approved_by_or_outside_cone():
    bundle, cert = _assured(json.loads(SUPPORT_DESK.read_text(encoding="utf-8")),
                            unboundedSafety=True, protectedIrreversibleEffects=True)
    cert["engines"].append(dict(name="induction", completed=True, passed=True, decisionsSkipped=0))
    cert["properties"].append(dict(verify="SupportGuarantees", name="HighRefundRequiresManager",
                                   kind="inductive_invariant", result="proved", engine="induction",
                                   scope="unbounded", fuzzValidated=True, inductionStatus="Proved"))
    cert["properties"].append(dict(verify="SupportGuarantees", name="RefundMatchesRecord",
                                   kind="effect", result="proved", engine="induction",
                                   scope="unbounded", fuzzValidated=True, inductionStatus="Proved"))
    cert["properties"].append(dict(verify="SupportGuarantees", name="OneRefundPerTicket",
                                   kind="effect", result="proved", engine="induction",
                                   scope="unbounded", fuzzValidated=True, inductionStatus="Proved"))
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))

    # Forging fuzzValidated=None on an unbounded effect is rejected.
    cert["properties"][-1]["fuzzValidated"] = None
    with pytest.raises(OrgBundleIntegrityError, match="unsupported unbounded effect"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    cert["properties"][-1]["fuzzValidated"] = True

    # Forging an unbounded proof for an approved_by effect is rejected (both fuzzValidated=True and False).
    for flag in (True, False):
        cert["properties"].append(dict(verify="SupportGuarantees", name="RefundRequiresApproval",
                                       kind="effect", result="proved", engine="induction",
                                       scope="unbounded", fuzzValidated=flag, inductionStatus="Proved"))
        with pytest.raises(OrgBundleIntegrityError, match="approval history"):
            verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
        cert["properties"].pop()

    # An outside-fragment construct on the effect's actor rejects fuzzValidated=True on the effect proof.
    bundle["ir"]["actors"][0]["stateFields"].append(
        dict(name="seen", typeName="Set<Int>", defaultValue={"$type": "set", "elements": []}))
    with pytest.raises(OrgBundleIntegrityError, match="fuzz-validated induction"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    bundle["ir"]["actors"][0]["stateFields"].pop()

    # An unbounded fuzz-validated effect proof still cannot discharge a vacuous bounded effect property.
    bounded_match = next(p for p in cert["properties"]
                         if p["name"] == "RefundMatchesRecord" and p.get("scope") == "bounded")
    bounded_match["result"] = "vacuous"
    cert["coverage"]["vacuousProperties"] = ["SupportGuarantees.RefundMatchesRecord"]
    cert["coverage"]["propertiesProved"] -= 1
    with pytest.raises(OrgBundleIntegrityError, match="vacuous"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


@pytest.mark.parametrize("invalid", ["undeclared", "missing", "ambiguous"])
def test_signed_induction_requires_one_declared_actor_target(invalid):
    bundle, cert = _assured(unboundedSafety=True)
    ir = bundle["ir"]
    invariant = ir["verifications"][0]["invariants"][0]
    cert["engines"].append(dict(name="induction", completed=True, passed=True, decisionsSkipped=0))
    cert["properties"].append(dict(_unbounded("proved", True), inductionStatus="Proved"))
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    if invalid == "undeclared":
        invariant["targetCollection"] = "NotAnActor"
    elif invalid == "missing":
        del invariant["targetCollection"]
    else:
        ir["actors"].append(copy.deepcopy(ir["actors"][0]))
    with pytest.raises(OrgBundleIntegrityError, match="actor"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


def test_assurance_rejects_signed_induction_for_global_invariant():
    bundle, cert = _assured(unboundedSafety=True)
    invariant = bundle["ir"]["verifications"][0]["invariants"][0]
    invariant.update(targetCollection="__global__", quantifierVar="__global__",
                     predicate={"$type": "lit", "value": True})
    cert["engines"].append(dict(name="induction", completed=True, passed=True, decisionsSkipped=0))
    cert["properties"].append(dict(_unbounded("proved", True), inductionStatus="Proved"))
    with pytest.raises(OrgBundleIntegrityError, match="global"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


def test_assurance_induction_requires_nonempty_complete_invariant_inventory():
    bundle, cert = _assured(unboundedSafety=True)
    block = bundle["ir"]["verifications"][0]
    block["temporals"] = block.pop("invariants")
    cert["bounds"][0].update(invariants=[], temporals=["NonNeg"])
    cert["properties"][-1].update(kind="temporal", holdsInitially=False)
    with pytest.raises(OrgBundleIntegrityError, match="at least one invariant"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    block["invariants"] = [dict(block["temporals"][0], name=name) for name in ("First", "Second")]
    cert["bounds"][0].update(invariants=["First", "Second"])
    cert["coverage"].update(propertiesChecked=3, propertiesProved=3)
    cert["engines"].append(dict(name="induction", completed=True, passed=True, decisionsSkipped=0))
    for name in ("First", "Second"):
        cert["properties"].append(dict(name=name, verify="PayProof", kind="invariant", result="proved", engine="bfs"))
    cert["properties"].append(dict(_unbounded("proved", True), name="First", inductionStatus="Proved"))
    with pytest.raises(OrgBundleIntegrityError, match="Second"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


def _protected() -> tuple[dict, dict]:
    return _assured(json.loads(SUPPORT_DESK.read_text(encoding="utf-8")), protectedIrreversibleEffects=True)


def test_assurance_protects_operations_across_blocks_and_checks_local_uncovered_lists():
    bundle, cert = _protected()
    ir = bundle["ir"]
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    ir["tools"][0]["opDecls"].append(dict(ir["tools"][0]["opDecls"][0], name="other"))
    cert["bounds"][0]["unprotectedOperations"] = ["PaymentApi.other"]
    with pytest.raises(OrgBundleIntegrityError, match="unprotected irreversible operation"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    other = dict(ir["verifications"][0]["effects"][-1], opName="other")
    ir["verifications"].append(dict(name="Other", effects=[other]))
    cert["bounds"].append(dict(verify="Other", effectTriggers={other["name"]: 1},
                               unprotectedOperations=["PaymentApi.issue_refund"]))
    cert["properties"].append(dict(cert["properties"][-1], verify="Other"))
    cert["coverage"].update(verifyBlocks=2, propertiesChecked=5, propertiesProved=5)
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    for bad in (None, [], ["PaymentApi.other"]):
        cert["bounds"][-1]["unprotectedOperations"] = bad
        with pytest.raises(OrgBundleIntegrityError, match="unprotectedOperations"):
            verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


def test_assurance_rejects_unprotected_nested_writer_and_agent_grants():
    bundle, cert = _protected()
    ir = bundle["ir"]
    call = {"$type": "let_call", "toolName": "PaymentApi", "opName": "issue_refund"}
    branch = {"$type": "if", "thenBranch": [], "elseBranch": [call]}
    ir["actors"].append({"name": "Other", "handlers": [{"body": [
        {"$type": "if", "thenBranch": [branch], "elseBranch": []}]}]})
    with pytest.raises(OrgBundleIntegrityError, match="sole writer"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    ir["actors"].pop()
    for ops in (None, [], ["issue_refund"]):
        ir["agents"][0]["tools"] = [{"toolName": "PaymentApi", "allowedOps": ops}]
        with pytest.raises(OrgBundleIntegrityError, match="agent"):
            verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


def test_assurance_requires_irreversible_operations_and_positive_effect_triggers():
    bundle, cert = _assured(protectedIrreversibleEffects=True)
    with pytest.raises(OrgBundleIntegrityError, match="external_irreversible"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    bundle, cert = _protected()
    effect = cert["properties"][-1]
    for triggers in (0, None, True):
        cert["bounds"][0]["effectTriggers"][effect["name"]] = triggers
        with pytest.raises(OrgBundleIntegrityError, match="effect"):
            verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    cert["bounds"][0]["effectTriggers"][effect["name"]] = 1
    effect["scope"] = None
    with pytest.raises(OrgBundleIntegrityError, match="effect"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


def test_assurance_accepts_fuzz_claim_for_specs_with_effects():
    bundle, cert = _protected()
    bundle["ir"]["assurance"]["unboundedSafety"] = True
    invariant = next(p for p in cert["properties"] if p["kind"] == "invariant")
    cert["engines"].append(dict(name="induction", completed=True, passed=True, decisionsSkipped=0))
    cert["properties"].append(dict(_unbounded("proved", True), verify=invariant["verify"], name=invariant["name"],
                                   inductionStatus="Proved"))
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


@pytest.mark.parametrize("validated", [False, True])
def test_assurance_rejects_unbounded_approval_history_even_alongside_bfs(validated):
    bundle, cert = _protected()
    approval = next(p for p in cert["properties"] if p["name"] == "RefundRequiresApproval")
    cert["engines"].append(dict(name="induction", completed=True, passed=True, decisionsSkipped=0))
    cert["properties"].append(dict(approval, engine="induction", scope="unbounded",
                                   inductionStatus="Proved", fuzzValidated=validated))
    with pytest.raises(OrgBundleIntegrityError, match="bounded only|fuzz-validated"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


@pytest.mark.parametrize("change", [
    dict(complete=False), dict(fullScope=False), dict(total=0, killed=0, survived=0, score=None),
    dict(killed=True), dict(survived=-1), dict(inconclusive=1, survived=2), dict(unsupported=1, survived=2),
    dict(total=6), dict(score=81.3), dict(score=None), dict(killed=8099, total=10000, survived=1901, score=81.0),
])
def test_assurance_requires_full_consistent_mutation_run_and_exact_threshold(change):
    bundle, cert = _assured(mutationScore=81)
    cert["mutation"] = dict(complete=True, fullScope=True, total=16, killed=13, survived=3,
                            inconclusive=0, unsupported=0, score=81.2)
    cert["mutation"].update(change)
    with pytest.raises(OrgBundleIntegrityError, match="mutation"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


@pytest.mark.parametrize("killed,total,score", [(13, 16, 81.2), (23, 2000, 1.2), (0, 1, 0)])
def test_mutation_score_rounds_midpoint_to_even(killed, total, score):
    bundle, cert = _assured(mutationScore=int(score), noVacuity=False)
    cert["mutation"] = dict(complete=True, fullScope=True, total=total, killed=killed, survived=total - killed,
                            inconclusive=0, unsupported=0, score=score)
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


def test_canonical_json_matches_dotnet_golden_vector() -> None:
    # Same vector is asserted by tests/AutoOrg.Tests/ProofCertificateTests.cs.
    doc = json.loads('{"b":[1,1.0,0.1,-2.5e-7,1E2,1e20,12345678901234567890],"a":"\\u00e9\\n\\"x\\u0001","c":{"z":null,"y":true}}')
    assert canonical_json(doc) == '{"a":"\u00e9\\n\\"x\\u0001","b":[1,1e0,1e-1,-25e-8,1e2,1e20,12345678901234567890],"c":{"y":true,"z":null}}'
    assert canonical_sha256(doc) == "4ed51cfa9b943d592900bd8a57c6d1fc51869c6ea3fe44fded3887a1b9fe968d"


def test_whole_number_floats_canonicalize_apart_from_ints() -> None:
    # A manifest spells Float literals with a fraction (`2.0`), which json.loads keeps as float; the canonical form must
    # keep it apart from the Int `2` so a flipped literal type changes irSha256 (mirrors ProofCertificateTests).
    assert canonical_json([0.0, -0.0, 2.0, 2, 100.0]) == "[0e0,0e0,2e0,2,1e2]"


def test_dotnet_signed_strict_bundle_is_accepted_only_with_trusted_key() -> None:
    bundle = _signed_bundle()
    verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=_trusted())
    verify_bundle_integrity(bundle, ProofPolicy.DEV_BFS)

    with pytest.raises(OrgBundleIntegrityError, match="no trusted proof keys"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=[])
    _, other_pub = generate_key_pair()
    with pytest.raises(OrgBundleIntegrityError, match="no DSSE signature verifies"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=[other_pub])


def test_trusted_keys_default_to_environment(monkeypatch: pytest.MonkeyPatch) -> None:
    bundle = _signed_bundle()
    monkeypatch.delenv("AORG_PROOF_TRUSTED_KEYS", raising=False)
    with pytest.raises(OrgBundleIntegrityError):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL)
    monkeypatch.setenv("AORG_PROOF_TRUSTED_KEYS", str(PUBKEY))
    verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL)
    ok, reason = can_hot_swap(bundle, bundle, ProofPolicy.STRICT_FORMAL)
    assert ok, reason


def test_forged_unsigned_strict_tier_is_rejected() -> None:
    bundle = _signed_bundle()
    del bundle["attestation"]["envelope"]
    bundle["attestation"]["tier"] = "strict_formal"
    with pytest.raises(OrgBundleIntegrityError, match="Unsigned tier claims are never trusted"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=_trusted())


def test_tampered_ir_or_bounds_is_rejected_even_with_valid_signature() -> None:
    law = _signed_bundle()
    rows = law["ir"]["decisions"][0]["rows"]
    rows[0]["condition"]["right"]["value"] = 900
    verify_bundle_integrity(law, ProofPolicy.DEV_BFS)  # Python cannot recompute law_sha256; the certificate can.
    with pytest.raises(OrgBundleIntegrityError, match="ir_sha256 mismatch"):
        verify_bundle_integrity(law, ProofPolicy.STRICT_FORMAL, trusted_keys=_trusted())

    bounds = _signed_bundle()
    bounds["ir"]["verifications"][0]["bounds"]["amount"] = [10]
    with pytest.raises(OrgBundleIntegrityError, match="abstraction_sha256 mismatch"):
        verify_bundle_integrity(bounds, ProofPolicy.STRICT_FORMAL, trusted_keys=_trusted())

    payload = _signed_bundle()
    env = payload["attestation"]["envelope"]
    statement = json.loads(base64.b64decode(env["payload"]))
    statement["predicate"]["coverage"]["decisionsSkipped"] = 0
    statement["predicate"]["issuedAt"] = "2000-01-01T00:00:00Z"
    env["payload"] = base64.b64encode(json.dumps(statement).encode()).decode()
    with pytest.raises(OrgBundleIntegrityError, match="no DSSE signature verifies"):
        verify_bundle_integrity(payload, ProofPolicy.STRICT_FORMAL, trusted_keys=_trusted())

    for bad in (5, [None], ["x"]):
        malformed = _signed_bundle()
        malformed["attestation"]["envelope"]["signatures"] = bad
        with pytest.raises(OrgBundleIntegrityError):
            verify_bundle_integrity(malformed, ProofPolicy.STRICT_FORMAL, trusted_keys=_trusted())
        ok, _ = can_hot_swap(_signed_bundle(), malformed, ProofPolicy.STRICT_FORMAL, _trusted())
        assert not ok


def test_signed_certificate_records_bounds_and_engine() -> None:
    cert = _signed_cert(_signed_bundle())
    assert cert["tier"] == "strict_formal"
    assert cert["bounds"][0]["bounds"]["amount"] == ["10", "200"]
    assert any(e["name"] == "bfs" and e["exhaustive"] for e in cert["engines"])
    assert cert["verifier"]["tool"] == "aorg-verify"
    assert strict_formal_blockers(cert) == []


@pytest.mark.parametrize("kind", ["invariant", "temporal"])
def test_strict_requires_the_full_ir_inventory_without_assurance(kind):
    bundle = _signed_bundle()
    cert = _signed_cert(bundle)
    block = bundle["ir"]["verifications"][0]
    extra = dict(block["invariants"][0], name="Missing")
    block.setdefault(kind + "s", []).append(extra)
    with pytest.raises(OrgBundleIntegrityError, match="verify claims in the IR"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=_sign(bundle, cert))
    cert["coverage"].update(propertiesChecked=2, propertiesProved=2)
    cert["properties"].append(cert["properties"][-1])
    cert["bounds"][0]["invariants"].append("NonNeg")
    with pytest.raises(OrgBundleIntegrityError, match="verify claims in the IR"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=_sign(bundle, cert))


@pytest.mark.parametrize("change", [
    lambda c: c["coverage"].update(propertiesProved=0),
    lambda c: c["coverage"].update(propertiesProved=True),
    lambda c: c["coverage"].update(exploredStates=0),
    lambda c: c["properties"][-1].update(scope="other"),
    lambda c: c["properties"][-1].update(engine="other"),
    lambda c: c["properties"].append(c["properties"][-1]),
    lambda c: c["coverage"].update(decisionsProved=0),
    lambda c: c["coverage"].update(decisionsSkipped=-1),
    lambda c: c["properties"][0].update(scope="unbounded", result="skipped"),
    lambda c: c["engines"][1].update(decisionsChecked=0),
])
def test_strict_rejects_inconsistent_evidence_without_assurance(change):
    cert = _signed_cert(_signed_bundle())
    change(cert)
    assert strict_formal_blockers(cert)


def test_unique_requires_both_universal_results_and_checks_judgment_structure():
    bundle = _signed_bundle()
    cert = _signed_cert(bundle)
    decision = bundle["ir"]["decisions"][0]
    decision["hitPolicy"] = "unique"
    decision["rows"][1]["condition"] = dict(decision["rows"][0]["condition"], op="<=")
    with pytest.raises(OrgBundleIntegrityError, match="universal decision evidence"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=_sign(bundle, cert))
    cert["properties"].append(dict(cert["properties"][0], name="Route.UniversalMutualExclusion"))
    verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=_sign(bundle, cert))
    decision["params"][0]["typeName"] = "Judgment<Screen>"
    with pytest.raises(OrgBundleIntegrityError, match="unsupported Judgment"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=_sign(bundle, cert))
    decision["rows"][1]["condition"] = {"$type": "lit", "value": True}
    with pytest.raises(OrgBundleIntegrityError, match="unsupported Judgment"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=_sign(bundle, cert))


def test_signed_legacy_omission_of_judgment_fallback_needs_rebuild():
    bundle = json.loads(SUPPORT_DESK.read_text(encoding="utf-8"))
    cert = bundle["attestation"]["certificate"]
    verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=_sign(bundle, cert))
    cert["properties"] = [p for p in cert["properties"] if p["name"] != "ScreenRoute.UniversalCompleteness"]
    cert["coverage"].update(decisionsTotal=1, decisionsProved=1)
    next(e for e in cert["engines"] if e["name"] == "decision-interval")["decisionsChecked"] = 1
    with pytest.raises(OrgBundleIntegrityError, match="universal decision evidence.*rebuild"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=_sign(bundle, cert))


def test_strict_effect_coverage_requires_each_named_bounded_bfs_result():
    bundle = json.loads(SUPPORT_DESK.read_text(encoding="utf-8"))
    cert = bundle["attestation"]["certificate"]
    def errors():
        return certificate_binding_errors(cert, org_name=bundle["orgName"], ir=bundle["ir"],
                                          contract_sha256=bundle["contractSha256"], law_sha256=bundle["lawSha256"])

    assert errors() == []
    effect = next(p for p in cert["properties"] if p["kind"] == "effect")
    expected = f"missing bounded effect proof for {effect['verify']}.{effect['name']}"
    for field, value in (("kind", "invariant"), ("engine", "induction"), ("scope", "unbounded"),
                         ("verify", "Other"), ("name", "Other"), ("result", "vacuous")):
        original = effect.get(field)
        effect[field] = value
        assert expected in errors()
        effect[field] = original
    for count in (0, None, True):
        cert["bounds"][0]["effectTriggers"][effect["name"]] = count
        assert expected in errors()


@pytest.mark.parametrize(
    "mutate, expected",
    [
        (lambda c: c["coverage"].update(verifyBlocks=0, propertiesChecked=0) or c.update(properties=[]), "vacuous"),
        (lambda c: c["coverage"].update(decisionsSkipped=1), "skipped"),
        (lambda c: c.update(exhaustive=False), "exhaustive"),
        (lambda c: c["engines"].append({"name": "z3", "required": True, "completed": False, "passed": False, "exhaustive": False,
                                        "statesExplored": 0, "transitionsExplored": 0, "decisionsChecked": 0,
                                        "decisionsSkipped": 0, "detail": "z3 not installed"}), "did not run"),
    ],
)
def test_signed_but_ineligible_certificates_are_rejected(mutate, expected: str) -> None:
    priv, pub = generate_key_pair()
    bundle = _signed_bundle()
    cert = copy.deepcopy(_signed_cert(bundle))
    mutate(cert)
    assert any(expected in b for b in strict_formal_blockers(cert))
    bundle["attestation"]["envelope"] = sign_certificate(cert, priv)
    with pytest.raises(OrgBundleIntegrityError, match=expected):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=[pub])


@pytest.mark.parametrize("policy", [ProofPolicy.DEV_BFS, ProofPolicy.STRICT_FORMAL])
@pytest.mark.parametrize("engine_form", ["present", "null", "missing"])
def test_load_rejects_duplicate_property_results(policy, engine_form) -> None:
    bundle = _signed_bundle()
    cert = _signed_cert(bundle)
    result = cert["properties"][-1]
    duplicate = dict(result, detail="another result")
    if engine_form != "present":
        result["engine"] = duplicate["engine"] = None
        if engine_form == "missing":
            del duplicate["engine"]
    cert["properties"].append(duplicate)
    bundle["attestation"]["certificate"] = cert
    with pytest.raises(OrgBundleIntegrityError, match="duplicate property results"):
        verify_bundle_integrity(bundle, policy, trusted_keys=_sign(bundle, cert))


@pytest.mark.parametrize("change, expected", [
    (lambda blocks: blocks.append(copy.deepcopy(blocks[0])), "duplicate verify block name"),
    (lambda blocks: blocks[0].update(temporals=[copy.deepcopy(blocks[0]["invariants"][0])]), "duplicate property name"),
])
def test_signed_bundle_rejects_duplicate_ir_names_without_assurance(change, expected) -> None:
    bundle = _signed_bundle()
    cert = _signed_cert(bundle)
    change(bundle["ir"]["verifications"])
    with pytest.raises(OrgBundleIntegrityError, match=expected):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=_sign(bundle, cert))


def test_python_signature_round_trips_and_matches_cryptography_when_available() -> None:
    priv, pub = generate_key_pair()
    bundle = _signed_bundle()
    bundle["attestation"]["envelope"] = sign_certificate(_signed_cert(bundle), priv)
    verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=[pub])

    ec = pytest.importorskip("cryptography.hazmat.primitives.asymmetric.ec")
    hashes = pytest.importorskip("cryptography.hazmat.primitives.hashes")
    serialization = pytest.importorskip("cryptography.hazmat.primitives.serialization")
    key = ec.generate_private_key(ec.SECP256R1())
    pem = key.public_key().public_bytes(serialization.Encoding.PEM, serialization.PublicFormat.SubjectPublicKeyInfo).decode()
    trusted = load_public_key_pem(pem)
    assert trusted.verify(b"msg", key.sign(b"msg", ec.ECDSA(hashes.SHA256())))
    assert not trusted.verify(b"other", key.sign(b"msg", ec.ECDSA(hashes.SHA256())))


def _unbounded(result: str, fuzz: bool | None) -> dict:
    return {"verify": "PayProof", "name": "NonNeg", "kind": "inductive_invariant", "result": result,
            "engine": "induction", "scope": "unbounded", "fuzzValidated": fuzz}


def test_temporal_requires_initial_state_evidence_and_cannot_be_rescued_by_induction() -> None:
    cert = _signed_cert(_signed_bundle())
    goal = next(p for p in cert["properties"] if p["name"] == "NonNeg")
    goal["kind"] = "temporal"
    assert any("missing initial-state temporal evidence" in b for b in strict_formal_blockers(cert))
    goal["holdsInitially"] = False
    assert strict_formal_blockers(cert) == []
    goal["holdsInitially"] = True
    assert any("initial state" in b for b in strict_formal_blockers(cert))
    goal["result"] = "vacuous"
    cert["coverage"]["vacuousProperties"] = ["PayProof.NonNeg"]
    cert["properties"].append(_unbounded("proved", True))
    assert any("NonNeg=vacuous" in b for b in strict_formal_blockers(cert))


def _recurring_bundle() -> tuple[dict, dict]:
    bundle = _signed_bundle()
    cert = _signed_cert(bundle)
    ir = bundle["ir"]
    block = ir["verifications"][0]
    predicate = copy.deepcopy(block["invariants"][0]["predicate"])
    block["responses"] = [{"name": "Resolves", "quantifierVar": "a", "targetCollection": "PayActor",
                           "trigger": {**copy.deepcopy(predicate), "op": ">"}, "response": predicate, "withinSteps": 2}]
    ir["messages"].append({**copy.deepcopy(ir["messages"][0]), "name": "Approved"})
    block["precedences"] = [{"name": "Order", "message": "Pay", "prerequisite": "Approved", "matching": ["id", "amount"]}]
    bundle["contractSha256"] = cert["contractSha256"] = compute_contract_sha256(ir)
    cert.update(irSha256=compute_ir_sha256(ir), abstractionSha256=compute_abstraction_sha256(ir))
    cert["bounds"][0].update(responses=["Resolves"], precedences=["Order"])
    cert["coverage"].update(propertiesChecked=3, propertiesProved=3)
    for kind, name in (("response", "Resolves"), ("precedence", "Order")):
        cert["properties"].append({"verify": "PayProof", "name": name, "kind": kind, "result": "proved",
                                   "engine": "bfs", "triggerCount": 1})
    return bundle, cert


def test_mixed_recurring_evidence_round_trips_only_in_signed_payload() -> None:
    bundle, cert = _recurring_bundle()
    priv, pub = generate_key_pair()
    bundle["attestation"]["envelope"] = sign_certificate(cert, priv)
    verify_bundle_integrity(json.loads(json.dumps(bundle)), ProofPolicy.STRICT_FORMAL, trusted_keys=[pub])
    assert strict_formal_blockers(cert) == []


def test_assured_rank_requires_conditional_and_bounded_evidence():
    bundle, cert = _recurring_bundle()
    _assured(bundle, verifiedLiveness=True)
    ir = bundle["ir"]
    actor = ir["actors"][0]
    ir["messages"].append(dict(name="Tick", fields=[actor["keyBy"]]))
    actor["handlers"].append(dict(msgType="Tick", paramName="t", allowedSources=[actor["name"]],
                                  handlerKind="message", body=[{"$type": "assign", "targetField": "total",
                                                               "value": {"$type": "lit", "value": 0}}]))
    actor["handlers"][0]["body"].append({"$type": "emit", "msgType": "Tick", "targets": [actor["name"]],
                                         "args": [{"$type": "ident", "name": "id"}]})
    ranking = {"field": "total", "fairDelivery": "Tick"}
    rule = ir["verifications"][0]["responses"][0]
    rule.update(ranking=ranking, withinSteps=None, response={**rule["response"], "op": "=="})
    cert["engines"].append({**cert["engines"][0], "name": "induction", "exhaustive": False})
    rank = dict(_unbounded("proved", False), kind="ranked_response", name="Resolves", ranking=ranking,
                inductionStatus="Proved")
    cert["properties"].append(rank)
    verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    for change in (dict(fuzzValidated=True), dict(ranking={**ranking, "fairDelivery": "Other"}),
                   dict(result="skipped", inductionStatus="NotInductive", fuzzValidated=None)):
        cert["properties"][-1] = dict(rank, **change)
        with pytest.raises(OrgBundleIntegrityError):
            verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    cert["properties"][-1] = rank
    cert["properties"].append(dict(rank, kind="guarantee", ranking=None))
    with pytest.raises(OrgBundleIntegrityError, match="undeclared domain contract"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    cert["properties"].pop()
    actor["handlers"][-1]["allowedSources"] = ["Client"]
    with pytest.raises(OrgBundleIntegrityError, match="self-delivery"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))
    actor["handlers"][-1]["allowedSources"] = [actor["name"]]
    next(p for p in cert["properties"] if p["kind"] == "response")["triggerCount"] = 0
    with pytest.raises(OrgBundleIntegrityError, match="vacuous response"):
        verify_bundle_integrity(bundle, trusted_keys=_sign(bundle, cert))


def test_ranked_response_is_unvalidated_evidence_bound_to_the_ir_and_not_a_bfs_substitute() -> None:
    bundle, cert = _recurring_bundle()
    ir = bundle["ir"]
    ranking = {"field": "remaining", "fairDelivery": "Tick"}
    ir["verifications"][0]["responses"][0].update(ranking=ranking, withinSteps=None)
    cert.update(irSha256=compute_ir_sha256(ir), abstractionSha256=compute_abstraction_sha256(ir))
    cert["engines"].append({**cert["engines"][0], "name": "induction", "exhaustive": False})
    proof = {**_unbounded("proved", False), "kind": "ranked_response", "name": "Resolves", "ranking": ranking}
    cert["properties"].append(proof)
    priv, pub = generate_key_pair()

    def verify() -> None:
        bundle["attestation"]["envelope"] = sign_certificate(cert, priv)
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=[pub])

    verify()
    proof["fuzzValidated"] = True
    with pytest.raises(OrgBundleIntegrityError, match="invalid ranked response"):
        verify()
    proof.update(fuzzValidated=False, ranking={**ranking, "fairDelivery": "Other"})
    with pytest.raises(OrgBundleIntegrityError, match="ranked response results"):
        verify()
    proof.update(ranking=ranking)
    next(p for p in cert["properties"] if p["kind"] == "response")["triggerCount"] = 0
    with pytest.raises(OrgBundleIntegrityError, match="vacuous response"):
        verify()


@pytest.mark.parametrize("kind", ["response", "precedence"])
def test_recurring_claims_require_positive_bounded_trigger_evidence(kind: str) -> None:
    bundle, cert = _recurring_bundle()
    p = next(p for p in cert["properties"] if p["kind"] == kind)
    cert["properties"].append({**_unbounded("proved", True), "name": p["name"]})
    del p["triggerCount"]
    assert any("trigger count" in b for b in strict_formal_blockers(cert))
    for value in (None, False, True, -1, 0, 1.0, "1", 2**31):
        p["triggerCount"] = value
        assert any("trigger count" in b for b in strict_formal_blockers(cert))
    p.update(triggerCount=1, scope="unbounded", fuzzValidated=True)
    assert any("bounded BFS" in b for b in strict_formal_blockers(cert))
    p.update(triggerCount=0, scope="bounded", result="vacuous")
    cert["coverage"].update(propertiesProved=2, vacuousProperties=[f"PayProof.{p['name']}"])
    priv, pub = generate_key_pair()
    bundle["attestation"]["envelope"] = sign_certificate(cert, priv)
    with pytest.raises(OrgBundleIntegrityError, match=f"vacuous {kind}"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=[pub])


@pytest.mark.parametrize("kind", ["response", "precedence"])
def test_signed_omission_cannot_hide_an_ir_claim_even_with_adjusted_totals_and_bounds(kind: str) -> None:
    bundle, cert = _recurring_bundle()
    cert["properties"] = [p for p in cert["properties"] if p["kind"] != kind]
    cert["coverage"].update(propertiesChecked=2, propertiesProved=2)
    assert any("certificate bounds" in b for b in strict_formal_blockers(cert))
    del cert["bounds"][0][kind + "s"]
    assert strict_formal_blockers(cert) == []
    priv, pub = generate_key_pair()
    bundle["attestation"]["envelope"] = sign_certificate(cert, priv)
    with pytest.raises(OrgBundleIntegrityError, match="verify claims in the IR"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=[pub])


def test_same_named_invariants_cannot_replace_all_recurring_claims() -> None:
    bundle, cert = _recurring_bundle()
    bound = cert["bounds"][0]
    for p in cert["properties"]:
        if p["kind"] in ("response", "precedence"):
            bound["invariants"].extend(bound.pop(p["kind"] + "s"))
            p["kind"] = "invariant"
            del p["triggerCount"]
    assert strict_formal_blockers(cert) == []
    priv, pub = generate_key_pair()
    bundle["attestation"]["envelope"] = sign_certificate(cert, priv)
    with pytest.raises(OrgBundleIntegrityError, match="verify claims in the IR"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=[pub])


def test_unbounded_results_count_only_inside_the_fuzz_validated_fragment() -> None:
    """Mirrors ProofCertificateTests.UnboundedResults_CountTowardStrictOnlyInsideTheFuzzValidatedFragment."""
    cert = _signed_cert(_signed_bundle())
    vacuous = copy.deepcopy(cert)
    vacuous["coverage"].update(vacuousProperties=["PayProof.NonNeg"], propertiesProved=0)
    for p in vacuous["properties"]:
        if p["name"] == "NonNeg":
            p["result"] = "vacuous"
    assert strict_formal_blockers(vacuous)

    outside = copy.deepcopy(vacuous)
    outside["properties"].append(_unbounded("proved", False))
    assert strict_formal_blockers(outside)
    inside = copy.deepcopy(vacuous)
    inside["properties"].append(_unbounded("proved", True))
    assert strict_formal_blockers(inside) == []

    skipped = copy.deepcopy(cert)
    skipped["properties"].append(_unbounded("skipped", None))
    assert strict_formal_blockers(skipped) == []
    violated = copy.deepcopy(cert)
    violated["properties"].append(_unbounded("violated", None))
    assert any("not proved" in b for b in strict_formal_blockers(violated))
    replaced = copy.deepcopy(cert)
    replaced["properties"] = [p for p in replaced["properties"] if p["name"] != "NonNeg"] + [_unbounded("proved", True)]
    assert strict_formal_blockers(replaced)


def test_pre_certificate_bundle_still_loads_and_hot_swaps() -> None:
    """Python counterpart of ProofCertificateTests.StrictFormal_ReverifyOnLoad_AcceptsBundlesBuiltBeforeThisVersion."""
    pre = json.loads(PRE_CERTIFICATE.read_text(encoding="utf-8"))
    verify_bundle_integrity(pre, ProofPolicy.DEV_BFS)
    # Python has no on-load re-verifier: strict_formal needs a signed certificate.
    with pytest.raises(OrgBundleIntegrityError, match="Unsigned tier claims are never trusted"):
        verify_bundle_integrity(pre, ProofPolicy.STRICT_FORMAL, trusted_keys=[])

    ok, reason = can_hot_swap(pre, pre, ProofPolicy.DEV_BFS)
    assert ok, reason

    breaking = copy.deepcopy(pre)
    breaking["ir"]["messages"][0]["fields"].append({"name": "extra", "typeName": "Str"})
    ok, reason = can_hot_swap(pre, breaking, ProofPolicy.DEV_BFS)
    assert not ok and "contract_sha256 mismatch" in reason
    breaking["contractSha256"] = compute_contract_sha256(breaking["ir"])
    ok, reason = can_hot_swap(pre, breaking, ProofPolicy.DEV_BFS)
    assert not ok and "Contract mismatch" in reason


def test_legacy_crlf_contract_rejected_on_load_and_as_hot_swap_candidate() -> None:
    from autoorg_core.bundle import _build_contract_canonical

    signed = _signed_bundle()
    legacy = copy.deepcopy(signed)
    lines = _build_contract_canonical(signed["ir"]).replace("\n", "\r\n")
    legacy["contractSha256"] = hashlib.sha256(lines.encode()).hexdigest()
    with pytest.raises(OrgBundleIntegrityError, match="contract_sha256 mismatch"):
        verify_bundle_integrity(legacy, ProofPolicy.UNSAFE_UNVERIFIED)
    ok, reason = can_hot_swap(signed, legacy, ProofPolicy.UNSAFE_UNVERIFIED)
    assert not ok and "contract_sha256 mismatch" in reason

    # A running deployment can still upgrade to a verified build of the same contract.
    ok, reason = can_hot_swap(legacy, signed, ProofPolicy.STRICT_FORMAL, _trusted())
    assert ok, reason


def test_legacy_crlf_directive_ir_sha256_rejected() -> None:
    priv, pub = generate_key_pair()
    bundle = _signed_bundle()
    bundle["ir"]["agents"] = [{
        "name": "Helper",
        "modelTier": "m",
        "maxTurns": 2,
        "tools": [],
        "decisions": [],
        "receives": ["Pay"],
        "emits": [],
        "escalatesTo": "Boss",
        "directive": "line one\nline two",
    }]
    legacy_ir = copy.deepcopy(bundle["ir"])
    legacy_ir["agents"][0]["directive"] = "line one\r\nline two"
    cert = copy.deepcopy(_signed_cert(bundle))
    cert["irSha256"] = compute_ir_sha256(legacy_ir)
    bundle["attestation"]["certificate"] = cert
    bundle["attestation"]["envelope"] = sign_certificate(cert, priv)

    with pytest.raises(OrgBundleIntegrityError, match="ir_sha256 mismatch"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=[pub])

    cert["irSha256"] = compute_ir_sha256(bundle["ir"])
    bundle["attestation"]["envelope"] = sign_certificate(cert, priv)
    verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=[pub])


def test_min_verifier_version_enforced_under_strict_formal(monkeypatch: pytest.MonkeyPatch) -> None:
    bundle = _signed_bundle()
    # Fixture certificate verifier version is 0.1.0-preview.5+<sha>.
    verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=_trusted(), min_verifier_version="0.1.0-preview.5")
    verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=_trusted(), min_verifier_version="0.1.0-preview.4")

    with pytest.raises(OrgBundleIntegrityError, match="older than minimum required"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=_trusted(), min_verifier_version="0.1.0-preview.6")
    with pytest.raises(OrgBundleIntegrityError, match="older than minimum required"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=_trusted(), min_verifier_version="0.1.0")
    with pytest.raises(OrgBundleIntegrityError, match="invalid minimum verifier version"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=_trusted(), min_verifier_version="bad")

    from autoorg_core.proof import compare_semver, parse_semver
    for bad in ("0.1.0-preview.5/old", "01.0.0", "0.1.0-01", "0.1.0+", "0.1.0+a..b", "0.1.0-"):
        assert parse_semver(bad) is None
    assert compare_semver(parse_semver("0.1.0-preview.9999999999"), parse_semver("0.1.0-preview.10000000000")) < 0

    monkeypatch.setenv("AORG_PROOF_MIN_VERIFIER_VERSION", "0.1.0")
    with pytest.raises(OrgBundleIntegrityError, match="older than minimum required"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=_trusted())
    ok, reason = can_hot_swap(bundle, bundle, ProofPolicy.STRICT_FORMAL, _trusted())
    assert not ok and "older than minimum required" in reason


def test_domain_approximations_accepted_under_strict_formal_and_malformed_rejected() -> None:
    bundle = _signed_bundle()
    cert = copy.deepcopy(_signed_cert(bundle))
    assert "domainApproximations" not in cert["bounds"][0]
    assert strict_formal_blockers(cert) == []

    cert["bounds"][0]["domainApproximations"] = [
        "Domain for 'msg:Pay.amount' flows through arithmetic; its boundary representatives are approximate."
    ]
    assert strict_formal_blockers(cert) == []
    keys = _sign(bundle, cert)
    bundle["attestation"]["certificate"] = copy.deepcopy(cert)
    verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=keys)

    for bad in ("not-a-list", 42, {"note": "x"}, [None], ["ok", 123]):
        cert["bounds"][0]["domainApproximations"] = bad
        assert any("domainApproximations" in b for b in strict_formal_blockers(cert))
        bad_keys = _sign(bundle, cert)
        with pytest.raises(OrgBundleIntegrityError, match="domainApproximations"):
            verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=bad_keys)
