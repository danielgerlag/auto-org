"""Proof trust chain parity with `.NET`: advisories, transparency logs, runtime conformance, and checked_formal."""
from __future__ import annotations

import base64
import copy
import hashlib
import json
from pathlib import Path

import pytest

from autoorg_core.bundle import OrgBundleIntegrityError, ProofPolicy, can_hot_swap, verify_bundle_integrity
from autoorg_core.proof import canonical_sha256, generate_key_pair, load_public_key_pem, open_envelope, sign_certificate, sign_payload
from autoorg_core.proof_trust import (
    ADVISORIES_PAYLOAD_TYPE,
    ADVISORIES_SCHEMA_V1,
    RUNTIME_SUITE_V1,
    affecting_advisories,
    leaf_hash,
    load_advisories,
    run_conformance_vectors,
    verify_inclusion,
)

FIXTURES = Path(__file__).parent / "fixtures"
# Built by `aorg build --backend induction --strict --sign-key ... --tlog ...` (.NET).
BUNDLE = FIXTURES / "trust-desk.signed.orgir.json"
SIGNER = FIXTURES / "trust-desk.pub.pem"
LOG = FIXTURES / "trust-desk.tlog.pub.pem"


def _bundle() -> dict:
    return json.loads(BUNDLE.read_text(encoding="utf-8"))


def _cert(bundle: dict) -> dict:
    cert, err = open_envelope(bundle["attestation"]["envelope"], [load_public_key_pem(SIGNER.read_text())])
    assert cert is not None, err
    return cert


def _verify(bundle: dict, keys: list[str] | None = None, **trust) -> None:
    verify_bundle_integrity(bundle, ProofPolicy.STRICT_FORMAL, keys or [SIGNER.read_text()], **trust)


def _resign(bundle: dict, cert: dict) -> list[str]:
    priv, pub = generate_key_pair()
    bundle["attestation"]["envelope"] = sign_certificate(cert, priv)
    return [pub]


def test_dotnet_bundle_clears_the_full_trust_chain_in_python() -> None:
    bundle = _bundle()
    _verify(bundle, transparency_log_keys=[LOG.read_text()], require_transparency=True, require_runtime_conformance=True)
    assert _cert(bundle)["evidence"]["obligations"][0]["covers"] == ["PayProof.NonNeg"]


def test_python_kernel_reproduces_the_dotnet_golden_vectors() -> None:
    bundle = _bundle()
    recorded = _cert(bundle)["runtime"]["vectors"]
    assert recorded and run_conformance_vectors(bundle, recorded) == recorded


def test_checked_formal_is_rejected_because_python_cannot_check_evidence(monkeypatch: pytest.MonkeyPatch) -> None:
    with pytest.raises(OrgBundleIntegrityError, match="only the .NET evidence checker"):
        _verify(_bundle(), require_checked_evidence=True)
    monkeypatch.setenv("AORG_PROOF_REQUIRE_CHECKED", "true")
    allowed, reason = can_hot_swap(_bundle(), _bundle(), ProofPolicy.STRICT_FORMAL, [SIGNER.read_text()])
    assert not allowed and "checked_formal" in reason


@pytest.mark.parametrize("change, expected", [
    (lambda r: r["vectors"][0]["expectedFields"].__setitem__("total", 41), "kernel diverges on vector 'PayActor_on_Pay'"),
    (lambda r: r.__setitem__("vectorsSha256", "0" * 64), "do not match their digest"),
    (lambda r: r.__setitem__("suite", "other"), "unsupported runtime conformance suite"),
])
def test_runtime_conformance_rejects_divergent_or_tampered_vectors(change, expected: str) -> None:
    bundle = _bundle()
    cert = _cert(bundle)
    runtime = cert["runtime"]
    change(runtime)
    if expected.startswith("kernel"):
        runtime["vectorsSha256"] = canonical_sha256(runtime["vectors"])
    keys = _resign(bundle, cert)
    _verify(bundle, keys)
    with pytest.raises(OrgBundleIntegrityError, match=expected):
        _verify(bundle, keys, require_runtime_conformance=True)
    cert["runtime"] = {**runtime, "suite": RUNTIME_SUITE_V1, "vectors": [], "vectorsSha256": canonical_sha256([])}
    keys = _resign(bundle, cert)
    with pytest.raises(OrgBundleIntegrityError, match="no conformance vector for handler"):
        _verify(bundle, keys, require_runtime_conformance=True)
    del cert["runtime"]
    keys = _resign(bundle, cert)
    with pytest.raises(OrgBundleIntegrityError, match="no runtime conformance binding"):
        _verify(bundle, keys, require_runtime_conformance=True)


def test_transparency_entry_must_verify_against_a_trusted_log_key() -> None:
    log = [LOG.read_text()]
    bundle = _bundle()
    entry = bundle["attestation"]["transparency"]
    with pytest.raises(OrgBundleIntegrityError, match="not a trusted transparency log"):
        _verify(bundle, transparency_log_keys=[SIGNER.read_text()])
    for body in (b"[]", b'{"kind":1}'):
        malformed = _bundle()
        malformed["attestation"]["transparency"]["body"] = base64.b64encode(body).decode()
        with pytest.raises(OrgBundleIntegrityError, match="not a dsse entry"):
            _verify(malformed, transparency_log_keys=log)
    tampered = _bundle()
    tampered["attestation"]["transparency"]["inclusionProof"]["rootHash"] = "00" * 32
    with pytest.raises(OrgBundleIntegrityError, match="does not reach"):
        _verify(tampered, transparency_log_keys=log)
    forged_note = _bundle()
    note = entry["inclusionProof"]["checkpoint"]
    forged_note["attestation"]["transparency"]["inclusionProof"]["checkpoint"] = note[:note.index("\n\n")] + "\n\n\u2014 x AAAAAAAA\n"
    with pytest.raises(OrgBundleIntegrityError, match="checkpoint is not signed"):
        _verify(forged_note, transparency_log_keys=log)
    # The entry binds the exact DSSE payload: a re-signed certificate is not the logged one.
    resigned = _bundle()
    cert = _cert(resigned)
    cert["issuedAt"] = "later"
    keys = _resign(resigned, cert)
    with pytest.raises(OrgBundleIntegrityError, match="does not record this certificate"):
        _verify(resigned, keys, transparency_log_keys=log)
    unlogged = _bundle()
    del unlogged["attestation"]["transparency"]
    _verify(unlogged, transparency_log_keys=log)
    with pytest.raises(OrgBundleIntegrityError, match="no transparency-log entry"):
        _verify(unlogged, transparency_log_keys=log, require_transparency=True)


def _mth(leaves: list[bytes]) -> bytes:
    if len(leaves) == 1:
        return leaves[0]
    k = 1
    while k << 1 < len(leaves):
        k <<= 1
    return hashlib.sha256(b"\x01" + _mth(leaves[:k]) + _mth(leaves[k:])).digest()


def _path(leaves: list[bytes], i: int) -> list[bytes]:
    if len(leaves) <= 1:
        return []
    k = 1
    while k << 1 < len(leaves):
        k <<= 1
    return _path(leaves[:k], i) + [_mth(leaves[k:])] if i < k else _path(leaves[k:], i - k) + [_mth(leaves[:k])]


def test_inclusion_verification_matches_rfc6962_for_every_leaf() -> None:
    for size in range(1, 18):
        leaves = [leaf_hash(bytes([i])) for i in range(size)]
        root = _mth(leaves)
        for i in range(size):
            assert verify_inclusion(i, size, leaves[i], _path(leaves, i), root)
            assert not verify_inclusion(size, size, leaves[i], _path(leaves, i), root)
            if size > 1:
                assert not verify_inclusion(i, size, leaves[(i + 1) % size], _path(leaves, i), root)


def _advisories(**advisory) -> dict:
    return {"schema": ADVISORIES_SCHEMA_V1, "advisories": [{"id": "AORG-PY-1", "summary": "unsound", **advisory}]}


def test_advisories_reject_affected_verifier_builds() -> None:
    bundle = _bundle()
    cert = _cert(bundle)
    _verify(bundle, advisories=_advisories(versions=[{"fixed": "0.0.1"}]))
    with pytest.raises(OrgBundleIntegrityError, match="soundness advisory AORG-PY-1"):
        _verify(bundle, advisories=_advisories(versions=[{"introduced": "0.0.0"}]))
    with pytest.raises(OrgBundleIntegrityError, match="AORG-PY-1"):
        _verify(bundle, advisories=_advisories(assemblySha256=[cert["verifier"]["assemblySha256"]]))
    _verify(bundle, advisories=_advisories(versions=[{"introduced": "0.0.0"}], features=["engine:tlc"]))
    assert affecting_advisories(_advisories(versions=[{"introduced": "0.0.0"}], features=["engine:induction"]), cert)
    nightly = copy.deepcopy(cert)
    nightly["verifier"]["version"] = "nightly"
    assert affecting_advisories(_advisories(versions=[{"fixed": "0.0.1"}]), nightly)


def test_advisory_files_must_be_signed_or_pinned(tmp_path: Path) -> None:
    doc = _advisories(versions=[{"lastAffected": "0.1.0"}])
    priv, pub = generate_key_pair()
    _, other = generate_key_pair()
    signed = tmp_path / "signed.json"
    signed.write_text(json.dumps(sign_payload(ADVISORIES_PAYLOAD_TYPE, json.dumps(doc).encode(), priv)))
    assert load_advisories(signed, [pub])["advisories"][0]["id"] == "AORG-PY-1"
    with pytest.raises(ValueError, match="no DSSE signature"):
        load_advisories(signed, [other])
    plain = tmp_path / "plain.json"
    plain.write_text(json.dumps(doc))
    assert load_advisories(plain, None, hashlib.sha256(plain.read_bytes()).hexdigest())
    with pytest.raises(ValueError, match="pinned"):
        load_advisories(plain, None, "a" * 64)
    with pytest.raises(ValueError, match="DSSE envelope"):
        load_advisories(plain, [pub])
    plain.write_text(json.dumps({"schema": ADVISORIES_SCHEMA_V1, "advisories": [{"id": "A", "summary": "no selector"}]}))
    with pytest.raises(ValueError, match="versions or assembly hashes"):
        load_advisories(plain)
    with pytest.raises(OrgBundleIntegrityError, match="cannot load proof trust settings"):
        _verify(_bundle(), advisories=plain)


def test_explicit_advisory_path_keeps_environment_authentication(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    _, pub = generate_key_pair()
    keyfile = tmp_path / "advisory.pub.pem"
    keyfile.write_text(pub)
    plain = tmp_path / "plain.json"
    plain.write_text(json.dumps(_advisories(versions=[{"fixed": "0.0.1"}])))
    monkeypatch.setenv("AORG_PROOF_ADVISORY_KEYS", str(keyfile))
    with pytest.raises(OrgBundleIntegrityError, match="must be a DSSE envelope"):
        _verify(_bundle(), advisories=plain)
    monkeypatch.delenv("AORG_PROOF_ADVISORY_KEYS")
    monkeypatch.setenv("AORG_PROOF_ADVISORIES_SHA256", "a" * 64)
    with pytest.raises(OrgBundleIntegrityError, match="pinned"):
        _verify(_bundle(), advisories=plain)


def test_set_outputs_sort_by_utf16_code_units_like_dotnet() -> None:
    from autoorg_core.proof_trust import _output_value
    assert _output_value({"\U00010000", "\ue000"}) == ["\U00010000", "\ue000"]


def test_advisory_envelope_without_a_trusted_signature_is_rejected(tmp_path: Path) -> None:
    payload = base64.b64encode(json.dumps(_advisories(versions=[{"fixed": "0.0.1"}])).encode()).decode()
    envelope = {"payloadType": ADVISORIES_PAYLOAD_TYPE, "payload": payload, "signatures": []}
    path = tmp_path / "unsigned-envelope.json"
    path.write_text(json.dumps(envelope))
    with pytest.raises(ValueError, match="no DSSE signature"):
        load_advisories(path, [SIGNER.read_text()])
