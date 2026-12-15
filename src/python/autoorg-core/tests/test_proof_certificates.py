"""Proof-carrying bundle certificates: canonical hashing, DSSE/ECDSA verification, and strict_formal enforcement."""
from __future__ import annotations

import base64
import copy
import json
from pathlib import Path

import pytest

from autoorg_core.bundle import (
    OrgBundleIntegrityError,
    ProofPolicy,
    can_hot_swap,
    compute_contract_sha256,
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


def test_strict_effect_coverage_requires_each_named_bounded_bfs_result():
    bundle = json.loads((Path(__file__).resolve().parents[4] / "examples/SimpleSupportDesk/langgraph/desk.orgir.json").read_text())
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
    predicate = block["invariants"][0]["predicate"]
    block["responses"] = [{"name": "Resolves", "quantifierVar": "a", "targetCollection": "PayActor",
                           "trigger": {**predicate, "op": ">"}, "response": predicate, "withinSteps": 2}]
    ir["messages"].append({**ir["messages"][0], "name": "Approved"})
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
    vacuous["coverage"]["vacuousProperties"] = ["PayProof.NonNeg"]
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


def _with_contract_hash(bundle: dict, newline: str) -> dict:
    out = copy.deepcopy(bundle)
    out["contractSha256"] = compute_contract_sha256(out["ir"], newline=newline)
    return out


def test_bundles_built_before_this_version_still_load_and_hot_swap_across_line_ending_forms() -> None:
    """Python counterpart of ProofCertificateTests.StrictFormal_ReverifyOnLoad_AcceptsBundlesBuiltBeforeThisVersion."""
    pre = json.loads(PRE_CERTIFICATE.read_text(encoding="utf-8"))
    verify_bundle_integrity(pre, ProofPolicy.DEV_BFS)
    # Python has no on-load re-verifier: strict_formal needs a signed certificate.
    with pytest.raises(OrgBundleIntegrityError, match="Unsigned tier claims are never trusted"):
        verify_bundle_integrity(pre, ProofPolicy.STRICT_FORMAL, trusted_keys=[])

    lf, legacy = _with_contract_hash(pre, "\n"), _with_contract_hash(pre, "\r\n")
    assert lf["contractSha256"] != legacy["contractSha256"]
    for current, candidate in ((legacy, lf), (lf, legacy), (pre, lf), (legacy, pre)):
        verify_bundle_integrity(current, ProofPolicy.DEV_BFS)
        ok, reason = can_hot_swap(current, candidate, ProofPolicy.DEV_BFS)
        assert ok, reason

    # A running legacy bundle upgrades to a signed strict_formal build of the same contract.
    signed = _signed_bundle()
    ok, reason = can_hot_swap(_with_contract_hash(signed, "\r\n"), signed, ProofPolicy.STRICT_FORMAL, _trusted())
    assert ok, reason

    # A real contract change is still refused, and so is a candidate whose IR no longer matches its claimed hash.
    breaking = copy.deepcopy(lf)
    breaking["ir"]["messages"][0]["fields"].append({"name": "extra", "typeName": "Str"})
    ok, reason = can_hot_swap(legacy, _with_contract_hash(breaking, "\n"), ProofPolicy.DEV_BFS)
    assert not ok and "Contract mismatch" in reason
    ok, reason = can_hot_swap(legacy, breaking, ProofPolicy.DEV_BFS)
    assert not ok and "contract_sha256 mismatch" in reason


def test_legacy_crlf_directive_ir_sha256_accepted_with_deprecation_warning() -> None:
    from autoorg_core.proof import compute_legacy_crlf_ir_sha256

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
    legacy_ir = compute_legacy_crlf_ir_sha256(bundle["ir"])
    assert legacy_ir is not None
    cert = copy.deepcopy(_signed_cert(bundle))
    cert["irSha256"] = legacy_ir
    bundle["attestation"]["certificate"] = cert
    bundle["attestation"]["envelope"] = sign_certificate(cert, priv)

    with pytest.warns(DeprecationWarning, match="legacy CRLF irSha256"):
        verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, trusted_keys=[pub])

    # Unrelated IR tampering still fails even with the legacy CRLF hash.
    tampered = copy.deepcopy(bundle)
    tampered["ir"]["agents"][0]["maxTurns"] = 99
    with pytest.raises(OrgBundleIntegrityError, match="ir_sha256 mismatch"):
        verify_bundle_integrity(tampered, ProofPolicy.STRICT_FORMAL, trusted_keys=[pub])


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

