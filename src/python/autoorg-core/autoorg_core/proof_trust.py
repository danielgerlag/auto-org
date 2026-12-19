"""
Proof trust chain for `autoorg-core`: verifier soundness advisories, transparency-log inclusion proofs, runtime
(kernel) conformance binding, and the `checked_formal` evidence requirement.

Mirrors `.NET` `AutoOrg.Core.ProofAdvisoryList`, `ProofTransparency` and `KernelConformance`. Python cannot re-derive or
discharge SMT evidence, so a `checked_formal` requirement is always rejected here rather than silently accepted.
"""
from __future__ import annotations

import base64
import binascii
import hashlib
import json
import math
import os
from pathlib import Path
from typing import Any, Iterable

from .proof import (
    TrustedProofKey,
    canonical_json,
    canonical_sha256,
    coerce_trusted_keys,
    compare_semver,
    load_trusted_keys,
    pae,
    parse_semver,
)

ADVISORIES_SCHEMA_V1 = "https://auto-org.dev/proof-advisories/v1"
ADVISORIES_PAYLOAD_TYPE = "application/vnd.aorg.proof-advisories+json"
RUNTIME_SUITE_V1 = "https://auto-org.dev/kernel-conformance/v1"

REQUIRE_CHECKED_ENV = "AORG_PROOF_REQUIRE_CHECKED"
ADVISORIES_ENV = "AORG_PROOF_ADVISORIES"
ADVISORY_KEYS_ENV = "AORG_PROOF_ADVISORY_KEYS"
ADVISORIES_SHA256_ENV = "AORG_PROOF_ADVISORIES_SHA256"
TLOG_KEYS_ENV = "AORG_PROOF_TLOG_KEYS"
REQUIRE_TLOG_ENV = "AORG_PROOF_REQUIRE_TLOG"
REQUIRE_RUNTIME_CONFORMANCE_ENV = "AORG_PROOF_REQUIRE_RUNTIME_CONFORMANCE"

CHECKED_FORMAL_UNSUPPORTED = (
    "checked_formal requires re-deriving and discharging proof evidence, which only the .NET evidence checker can do; "
    "Python runtimes reject this requirement instead of accepting unchecked evidence"
)


def env_flag(name: str) -> bool:
    return os.environ.get(name, "").strip().lower() in ("1", "true", "yes")


def _paths(raw: str) -> list[str]:
    return [s.strip() for s in raw.split(os.pathsep) if s.strip()]


# --------------------------------------------------------------------------------------------------------------------
# Soundness advisories
# --------------------------------------------------------------------------------------------------------------------

def parse_advisories(data: bytes | str | dict[str, Any]) -> dict[str, Any]:
    """Validate an advisory list (mirrors `.NET` `ProofAdvisoryList.Parse`)."""
    try:
        doc = data if isinstance(data, dict) else json.loads(data)
    except (ValueError, UnicodeDecodeError) as exc:
        raise ValueError(f"Malformed proof advisory list: {exc}") from exc
    if not isinstance(doc, dict) or doc.get("schema") != ADVISORIES_SCHEMA_V1:
        raise ValueError(f"Proof advisory list must have schema '{ADVISORIES_SCHEMA_V1}'.")
    advisories = doc.get("advisories")
    if not isinstance(advisories, list):
        raise ValueError("Proof advisory list has no 'advisories' array.")
    for a in advisories:
        if not isinstance(a, dict) or not isinstance(a.get("id"), str) or not a["id"].strip() \
                or not isinstance(a.get("summary"), str):
            raise ValueError("Every proof advisory needs an id and a summary.")
        versions = a.get("versions") or []
        hashes = a.get("assemblySha256") or []
        if not isinstance(versions, list) or not isinstance(hashes, list) or (not versions and not hashes):
            raise ValueError(f"Advisory {a['id']} must name verifier versions or assembly hashes.")
        for r in versions:
            if not isinstance(r, dict) or any(
                    r.get(k) is not None and parse_semver(r.get(k)) is None for k in ("introduced", "fixed", "lastAffected")):
                raise ValueError(f"Advisory {a['id']} has an invalid version range.")
        if any(not isinstance(h, str) or len(h) != 64 or any(c not in "0123456789abcdefABCDEF" for c in h) for h in hashes):
            raise ValueError(f"Advisory {a['id']} has an invalid assembly SHA-256.")
        for key in ("tool",):
            if a.get(key) is not None and not isinstance(a[key], str):
                raise ValueError(f"Advisory {a['id']} has an invalid {key}.")
        if a.get("features") is not None and (not isinstance(a["features"], list)
                                              or not all(isinstance(f, str) for f in a["features"])):
            raise ValueError(f"Advisory {a['id']} has invalid features.")
    return doc


def verify_dsse_payload(envelope: Any, payload_type: str, keys: list[TrustedProofKey]) -> tuple[bytes | None, str]:
    """Return the payload of a DSSE envelope of `payload_type` signed by one of `keys`."""
    if not isinstance(envelope, dict):
        return None, "missing DSSE envelope"
    if not keys:
        return None, "no trusted keys are configured"
    if envelope.get("payloadType") != payload_type:
        return None, f"unexpected DSSE payloadType '{envelope.get('payloadType')}'"
    try:
        payload = base64.b64decode(str(envelope.get("payload") or ""), validate=True)
    except (ValueError, binascii.Error):
        return None, "DSSE payload is not valid base64"
    message = pae(payload_type, payload)
    for sig in envelope.get("signatures") or []:
        if not isinstance(sig, dict):
            continue
        try:
            der = base64.b64decode(str(sig.get("sig") or ""), validate=True)
        except (ValueError, binascii.Error):
            continue
        for k in keys:
            if sig.get("keyid") and sig["keyid"] != k.key_id:
                continue
            if k.verify(message, der):
                return payload, ""
    return None, "no DSSE signature verifies against a trusted key"


def load_advisories(path: str | os.PathLike[str], advisory_keys: Iterable[TrustedProofKey | str] | None = None,
                    pinned_sha256: str | None = None) -> dict[str, Any]:
    """Load a DSSE-signed advisory list (required when keys are given) or a plain list matching `pinned_sha256`."""
    data = Path(path).read_bytes()
    keys = coerce_trusted_keys(advisory_keys) if advisory_keys is not None else []
    try:
        doc = json.loads(data)
    except (ValueError, UnicodeDecodeError) as exc:
        raise ValueError(f"Malformed proof advisory file '{path}': {exc}") from exc
    if isinstance(doc, dict) and "payloadType" in doc:
        payload, err = verify_dsse_payload(doc, ADVISORIES_PAYLOAD_TYPE, keys)
        if payload is None:
            raise ValueError(f"Proof advisory envelope '{path}': {err}")
        return parse_advisories(payload)
    if keys:
        raise ValueError(f"Proof advisory file '{path}' must be a DSSE envelope signed by a trusted advisory key.")
    if pinned_sha256 and pinned_sha256.strip() and hashlib.sha256(data).hexdigest() != pinned_sha256.strip().lower():
        raise ValueError(f"Proof advisory file '{path}' does not match the pinned SHA-256.")
    return parse_advisories(doc)


def load_advisories_with_env_trust(path: str | os.PathLike[str]) -> dict[str, Any]:
    """Load `path` with the advisory keys and pin configured in the environment."""
    raw_keys = os.environ.get(ADVISORY_KEYS_ENV, "").strip()
    keys = load_trusted_keys(_paths(raw_keys)) if raw_keys else None
    return load_advisories(path, keys, os.environ.get(ADVISORIES_SHA256_ENV))


def advisories_from_env() -> dict[str, Any] | None:
    path = os.environ.get(ADVISORIES_ENV, "").strip()
    return load_advisories_with_env_trust(path) if path else None


def certificate_features(cert: dict[str, Any]) -> set[str]:
    features: set[str] = set()
    for e in cert.get("engines") or []:
        if isinstance(e, dict) and e.get("completed") is True:
            features.add(f"engine:{e.get('name')}")
    for p in cert.get("properties") or []:
        if isinstance(p, dict):
            features.add(f"kind:{p.get('kind')}")
            if p.get("scope") == "unbounded":
                features.add("scope:unbounded")
    if cert.get("evidence") is not None:
        features.add("evidence")
    return features


def _in_range(r: dict[str, Any], v: tuple[int, int, int, tuple[str, ...]]) -> bool:
    lo, hi, last = (parse_semver(r.get(k)) for k in ("introduced", "fixed", "lastAffected"))
    if lo is not None and compare_semver(v, lo) < 0:
        return False
    if hi is not None and compare_semver(v, hi) >= 0:
        return False
    return not (last is not None and compare_semver(v, last) > 0)


def affecting_advisories(advisories: dict[str, Any], cert: dict[str, Any]) -> list[dict[str, Any]]:
    """Advisories that apply to `cert` (tool, then version range or assembly hash, narrowed by features)."""
    verifier = cert.get("verifier") if isinstance(cert.get("verifier"), dict) else {}
    tool = verifier.get("tool") or ""
    version = parse_semver(verifier.get("version"))
    sha = verifier.get("assemblySha256")
    features = certificate_features(cert)
    hits = []
    for a in advisories.get("advisories") or []:
        if (a.get("tool") or "aorg-verify") != tool:
            continue
        wanted = a.get("features") or []
        if wanted and not any(f in features for f in wanted):
            continue
        versions = a.get("versions") or []
        version_hit = bool(versions) and (version is None or any(_in_range(r, version) for r in versions))
        hash_hit = isinstance(sha, str) and sha.lower() in {h.lower() for h in a.get("assemblySha256") or []}
        if version_hit or hash_hit:
            hits.append(a)
    return hits


# --------------------------------------------------------------------------------------------------------------------
# Transparency log (RFC 6962 inclusion + signed-note checkpoint)
# --------------------------------------------------------------------------------------------------------------------

def leaf_hash(body: bytes) -> bytes:
    return hashlib.sha256(b"\x00" + body).digest()


def _node(left: bytes, right: bytes) -> bytes:
    return hashlib.sha256(b"\x01" + left + right).digest()


def verify_inclusion(index: int, size: int, leaf: bytes, proof: list[bytes], root: bytes) -> bool:
    """RFC 9162 section 2.1.3.2 inclusion proof verification."""
    if index < 0 or index >= size:
        return False
    fn, sn, r = index, size - 1, leaf
    for p in proof:
        if len(p) != 32 or sn == 0:
            return False
        if fn & 1 or fn == sn:
            r = _node(p, r)
            if not fn & 1:
                while not fn & 1 and fn != 0:
                    fn >>= 1
                    sn >>= 1
        else:
            r = _node(r, p)
        fn >>= 1
        sn >>= 1
    return sn == 0 and r == root


def _parse_checkpoint(checkpoint: str, key: TrustedProofKey) -> tuple[tuple[str, int, bytes] | None, str]:
    split = checkpoint.find("\n\n")
    if split < 0:
        return None, "checkpoint is malformed"
    text = checkpoint[:split + 1]
    lines = text.split("\n")
    if len(lines) < 4 or not lines[1].isdigit():
        return None, "checkpoint is malformed"
    try:
        root = base64.b64decode(lines[2], validate=True)
    except (ValueError, binascii.Error):
        return None, "checkpoint is malformed"
    hint = bytes.fromhex(key.key_id)[:4]
    for line in checkpoint[split + 2:].split("\n"):
        if not line.startswith("\u2014 "):
            continue
        try:
            raw = base64.b64decode(line.rsplit(" ", 1)[-1], validate=True)
        except (ValueError, binascii.Error):
            continue
        if len(raw) > 4 and raw[:4] == hint and key.verify(text.encode("utf-8"), raw[4:]):
            return (lines[0], int(lines[1]), root), ""
    return None, "checkpoint is not signed by the trusted log key"


def verify_transparency(entry: Any, payload: bytes, log_keys: list[TrustedProofKey]) -> tuple[dict[str, Any] | None, str]:
    """Verify a transparency entry for a DSSE `payload` (mirrors `.NET` `ProofTransparency.Verify`)."""
    proof = entry.get("inclusionProof") if isinstance(entry, dict) else None
    if not isinstance(proof, dict):
        return None, "no transparency-log entry"
    if not log_keys:
        return None, "no trusted transparency-log keys are configured"
    key = next((k for k in log_keys if k.key_id == str(entry.get("logId") or "").lower()), None)
    if key is None:
        return None, f"log id '{entry.get('logId')}' is not a trusted transparency log"
    try:
        body = base64.b64decode(str(entry.get("body") or ""), validate=True)
    except (ValueError, binascii.Error):
        return None, "entry body is not valid base64"
    try:
        doc = json.loads(body)
    except (ValueError, UnicodeDecodeError):
        return None, "entry body is not JSON"
    spec = doc.get("spec") if isinstance(doc, dict) else None
    ph = spec.get("payloadHash") if isinstance(spec, dict) else None
    if (not isinstance(doc, dict) or doc.get("kind") != "dsse" or not isinstance(ph, dict) or ph.get("algorithm") != "sha256"
            or not isinstance(ph.get("value"), str)):
        return None, "entry body is not a dsse entry with a sha256 payloadHash"
    if ph["value"].lower() != hashlib.sha256(payload).hexdigest():
        return None, "entry body does not record this certificate's DSSE payload"
    index, size = proof.get("logIndex"), proof.get("treeSize")
    if type(index) is not int or type(size) is not int or index != entry.get("logIndex"):
        return None, "inclusion proof is for a different log index"
    try:
        root = bytes.fromhex(str(proof.get("rootHash") or ""))
        hashes = [bytes.fromhex(h) for h in proof.get("hashes") or []]
    except (ValueError, TypeError):
        return None, "inclusion proof hashes are not hex"
    if len(root) != 32 or not verify_inclusion(index, size, leaf_hash(body), hashes, root):
        return None, "inclusion proof does not reach the recorded root"
    note, err = _parse_checkpoint(str(proof.get("checkpoint") or ""), key)
    if note is None:
        return None, err
    origin, note_size, note_root = note
    if note_size != size or note_root != root:
        return None, "checkpoint does not sign the inclusion proof's tree head"
    return {"logId": key.key_id, "logIndex": index, "treeSize": size, "origin": origin}, ""


# --------------------------------------------------------------------------------------------------------------------
# Runtime (kernel) conformance binding
# --------------------------------------------------------------------------------------------------------------------

_INPUT_FIELDS = ("name", "actorName", "entityKey", "envelope", "mockJudgeResult")


def _output_value(v: Any) -> Any:
    """Outputs compare by value: a whole-number float within +/-2^53 is written as an integer (mirrors `.NET`)."""
    if isinstance(v, bool) or v is None or isinstance(v, (str, int)):
        return v
    if isinstance(v, float):
        if not math.isfinite(v):
            raise ValueError("non-finite value in conformance vector")
        return int(v) if v == math.floor(v) and abs(v) <= 2**53 else v
    if isinstance(v, (set, frozenset)):
        # Match .NET StringComparer.Ordinal: UTF-16 code units, not code points.
        return sorted((_output_value(x) for x in v),
                      key=lambda x: x.encode("utf-16-be", "surrogatepass") if isinstance(x, str) else x)
    if isinstance(v, dict):
        return {str(k): _output_value(x) for k, x in v.items()}
    if isinstance(v, (list, tuple)):
        return [_output_value(x) for x in v]
    try:
        return _output_value(float(v))
    except (TypeError, ValueError):
        return str(v)


def run_conformance_vectors(bundle: dict[str, Any], vectors: list[Any]) -> list[dict[str, Any]]:
    """Replay vector inputs through `PythonOrgStepKernel` and return vectors with this kernel's outputs."""
    from .kernel import OrgEnvelope, PythonOrgStepKernel

    kernel = PythonOrgStepKernel(bundle)
    out: list[dict[str, Any]] = []
    for vec in vectors:
        if not isinstance(vec, dict):
            raise ValueError("conformance vector must be an object")
        actor = vec["actorName"]
        env_d = vec["envelope"]
        env = OrgEnvelope(envelope_id=env_d["envelopeId"], correlation_id=env_d["correlationId"], sender=env_d["sender"],
                          target=env_d["target"], msg_type=env_d["msgType"], payload=env_d["payload"])
        initial = kernel.create_initial_state(actor)
        outcome, fields, keys = "error", initial.fields, []
        try:
            sess = kernel.begin_turn(actor, vec["entityKey"], initial, env)
            step = sess.advance()
            while step["outcome"] == "need_effect":
                value = vec.get("mockJudgeResult") if step["effect"]["kind"] == "judge" else "Passed"
                step = sess.resume(step["continuation_id"], value)
            outcome = step["outcome"]
            if outcome in ("committed", "stashed"):
                fields = step["state"].fields
            if outcome == "committed":
                keys = [o["idempotency_key"] for o in step["outbox"] if o.get("kind") == "irreversible_tool"]
            elif outcome not in ("guard_blocked", "stashed", "duplicate", "contract_violation"):
                outcome = "unknown"
        except Exception:  # noqa: BLE001 - any kernel failure is a recorded outcome, like `.NET`
            outcome, fields, keys = "error", initial.fields, []
        result = {k: vec.get(k) for k in _INPUT_FIELDS}
        result.update(expectedOutcome=outcome, expectedFields=_output_value(dict(fields)),
                      expectedIrreversibleIdempotencyKeys=list(keys))
        out.append(result)
    return out


def runtime_conformance_errors(bundle: dict[str, Any], cert: dict[str, Any]) -> tuple[list[str], int]:
    """Errors when this runtime's kernel does not reproduce the certificate's golden conformance vectors."""
    binding = cert.get("runtime")
    if not isinstance(binding, dict):
        return ["certificate has no runtime conformance binding"], 0
    if binding.get("suite") != RUNTIME_SUITE_V1:
        return [f"unsupported runtime conformance suite '{binding.get('suite')}'"], 0
    recorded = binding.get("vectors")
    if not isinstance(recorded, list):
        return ["runtime conformance vectors are malformed"], 0
    try:
        if canonical_sha256(recorded) != binding.get("vectorsSha256"):
            return ["runtime conformance vectors do not match their digest"], 0
        covered = {(v["actorName"], v["envelope"]["msgType"]) for v in recorded}
        declared = {m.get("name") for m in bundle["ir"].get("messages") or []}
        missing = [f"{a['name']}.{h['msgType']}" for a in bundle["ir"].get("actors") or [] for h in a.get("handlers") or []
                   if h.get("handlerKind") == "message" and h.get("msgType") in declared
                   and (a["name"], h["msgType"]) not in covered]
        if missing:
            return [f"no conformance vector for handler(s) {', '.join(missing)}"], 0
        actual = run_conformance_vectors(bundle, recorded)
    except (KeyError, TypeError, ValueError) as exc:
        return [f"runtime conformance vectors are malformed: {exc}"], 0
    errors, matched = [], 0
    for want, got in zip(recorded, actual):
        if canonical_json(want) == canonical_json(got):
            matched += 1
        else:
            errors.append(f"kernel diverges on vector '{want.get('name', '?')}'")
    if not errors and canonical_sha256(actual) != binding.get("vectorsSha256"):
        errors.append("executing kernel's conformance digest differs from the certificate")
    return errors, matched
