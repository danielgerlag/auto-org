"""
Plane 1 `OrgBundle` integrity and `ProofPolicy` verification for `autoorg-langgraph`.
Mirrors `.NET` `AutoOrg.Core.OrgBundle.VerifyIntegrity` and `CanHotSwapFrom`:
  1. Recomputes canonical `contractSha256` directly from `bundle["ir"]` and rejects tampering.
  2. Validates `lawSha256` format (64-char lowercase hex SHA-256).
  3. Enforces `ProofPolicy` (`unsafe_unverified`, `dev_bfs`, `strict_formal`) on `bundle["attestation"]`.
     `strict_formal` trusts only a DSSE-signed proof certificate from a trusted key that binds this exact contract,
     law, IR (`irSha256`), and bounded abstraction (`abstractionSha256`) with zero strict-formal blockers.
  4. Validates `can_hot_swap(current, candidate)` (candidate integrity + contract hashes recomputed from both IRs match).
"""
from __future__ import annotations

from enum import Enum
import hashlib
import re
from typing import Any, Iterable

from .proof import (
    TrustedProofKey,
    canonical_sha256,
    certificate_binding_errors,
    coerce_trusted_keys,
    min_verifier_version_from_env,
    open_envelope,
)


class ProofPolicy(str, Enum):
    UNSAFE_UNVERIFIED = "unsafe_unverified"
    DEV_BFS = "dev_bfs"
    STRICT_FORMAL = "strict_formal"


class OrgBundleIntegrityError(ValueError):
    """Raised when an OrgBundle fails contract hash, law hash, or ProofPolicy attestation verification."""


_HEX64_RE = re.compile(r"^[0-9a-f]{64}$")


def _field_type_name(f: dict[str, Any]) -> str:
    tn = f.get("typeName")
    if tn is not None:
        return str(tn)
    t = f.get("type")
    if isinstance(t, dict) and t.get("name") is not None:
        return str(t["name"])
    return ""


def _build_contract_canonical(ir: dict[str, Any], newline: str = "\n") -> str:
    lines: list[str] = [f"ORG:{ir['name']}"]

    for e in sorted(ir.get("enums") or [], key=lambda x: x["name"]):
        vals = ",".join(str(v) for v in (e.get("values") or []))
        lines.append(f"ENUM:{e['name']}={vals}")

    for m in sorted(ir.get("messages") or [], key=lambda x: x["name"]):
        fields = ",".join(f"{f['name']}:{_field_type_name(f)}" for f in (m.get("fields") or []))
        lines.append(f"MSG:{m['name']}({fields})")

    for t in sorted(ir.get("tools") or [], key=lambda x: x["name"]):
        ops_buf: list[str] = []
        for op in sorted(t.get("opDecls") or [], key=lambda o: o["name"]):
            params = ",".join(f"{p['name']}:{_field_type_name(p)}" for p in (op.get("params") or []))
            ops_buf.append(f"{op['name']}({params})->{op.get('returnType', 'Void')};")
        lines.append(f"TOOL:{t['name']}:{t['effect']}{{{''.join(ops_buf)}}}")

    for fn in sorted(ir.get("externFns") or [], key=lambda x: x["name"]):
        params = ",".join(f"{p['name']}:{_field_type_name(p)}" for p in (fn.get("params") or []))
        lines.append(f"EXTERN:{fn['name']}({params})->{fn.get('returnType', 'Void')}")

    for rt in sorted(ir.get("roleTasks") or [], key=lambda x: x["name"]):
        params = ",".join(f"{p['name']}:{_field_type_name(p)}" for p in (rt.get("params") or []))
        rfields = ",".join(
            f"{'?' if rf.get('isOptional') else ''}{rf['name']}:{_field_type_name(rf)}"
            for rf in (rt.get("responseFields") or [])
        )
        lines.append(f"ROLETASK:{rt['name']}({params})->{{{rfields}}}")

    if ir.get("assurance") is not None:
        lines.append(f"ASSURANCE:{canonical_sha256(ir['assurance'])}")

    return newline.join(lines) + newline


def compute_contract_sha256(ir: dict[str, Any], newline: str = "\n") -> str:
    """Compute canonical Plane 2 contract SHA-256 matching `.NET` `OrgBundle.ComputeHashes`."""
    return hashlib.sha256(_build_contract_canonical(ir, newline=newline).encode("utf-8")).hexdigest()


def _normalize_policy(policy: ProofPolicy | str) -> ProofPolicy:
    if isinstance(policy, ProofPolicy):
        return policy
    key = str(policy).strip().lower()
    for p in ProofPolicy:
        if p.value == key:
            return p
    raise OrgBundleIntegrityError(
        f"Unsupported ProofPolicy '{policy}'. Expected 'unsafe_unverified', 'dev_bfs', or 'strict_formal'."
    )


def check_supported_verifications(ir: dict[str, Any]) -> None:
    # The .NET reader recognizes these keys case-insensitively. Never overlook an alias.
    if any(key != "verifications" and key.casefold() == "verifications" for key in ir):
        raise OrgBundleIntegrityError("Expected canonical spelling 'verifications' in OrgBundle IR.")
    verifications = ir.get("verifications", [])
    if not isinstance(verifications, list) or not all(isinstance(v, dict) for v in verifications):
        raise OrgBundleIntegrityError("OrgBundle 'ir.verifications' must be a list of objects.")
    for block in verifications:
        if any(key != "conservations" and key.casefold() == "conservations" for key in block):
            raise OrgBundleIntegrityError("Expected canonical spelling 'conservations' in verification block.")
        if any(key != "keyRelations" and key.casefold() == "keyrelations" for key in block):
            raise OrgBundleIntegrityError("Expected canonical spelling 'keyRelations' in verification block.")
        claims = block.get("conservations", [])
        if not isinstance(claims, list) or claims:
            raise OrgBundleIntegrityError("Conservation claims require the .NET induction verifier and kernel.")


def verify_bundle_integrity(
    bundle: dict[str, Any],
    proof_policy: ProofPolicy | str = ProofPolicy.DEV_BFS,
    trusted_keys: Iterable[TrustedProofKey | str] | None = None,
    min_verifier_version: str | None = None,
) -> None:
    """
    Verify Plane 1 OrgBundle integrity before execution or hot-swap:
      - `contractSha256` must match recomputed canonical IR contract hash (Unix LF or Windows CRLF).
      - `lawSha256` must be a valid 64-char hex SHA-256 digest.
      - `dev_bfs` requires an attestation with `passed=True` and tier `dev_bfs|strict_formal` (an unsigned claim).
      - `strict_formal` requires `attestation.envelope` signed by one of `trusted_keys` (PEM strings or
        `TrustedProofKey`; default `AORG_PROOF_TRUSTED_KEYS`) whose certificate binds this bundle, meets
        `min_verifier_version` (default `AORG_PROOF_MIN_VERIFIER_VERSION`), and has no strict-formal blockers.
        Unsigned tier fields are ignored. An explicit IR assurance declaration requires this policy
        regardless of the caller's default and adds its own requirements on the same signed certificate.
    """
    policy = _normalize_policy(proof_policy)
    ir = bundle.get("ir")
    if not isinstance(ir, dict) or not ir.get("name"):
        raise OrgBundleIntegrityError("OrgBundle is missing a valid 'ir' specification object.")
    check_supported_verifications(ir)

    name = str(ir["name"])
    if ir.get("assurance") is not None:
        policy = ProofPolicy.STRICT_FORMAL
    claimed_contract = str(bundle.get("contractSha256") or "").strip().lower()
    try:
        expected_lf = compute_contract_sha256(ir, newline="\n")
        expected_crlf = compute_contract_sha256(ir, newline="\r\n")
    except (KeyError, ValueError, TypeError, AttributeError) as exc:
        raise OrgBundleIntegrityError(f"Malformed IR contract for '{name}': {exc}") from exc
    if claimed_contract not in (expected_lf, expected_crlf):
        raise OrgBundleIntegrityError(
            f"OrgBundle contract_sha256 mismatch for '{name}': expected {expected_lf}, got '{claimed_contract}'."
        )

    claimed_law = str(bundle.get("lawSha256") or "").strip().lower()
    if not _HEX64_RE.match(claimed_law):
        raise OrgBundleIntegrityError(
            f"OrgBundle law_sha256 for '{name}' is missing or not a valid SHA-256 hex digest (got '{claimed_law}')."
        )

    if policy == ProofPolicy.UNSAFE_UNVERIFIED:
        return

    att = bundle.get("attestation")

    if policy == ProofPolicy.STRICT_FORMAL:
        try:
            keys = coerce_trusted_keys(trusted_keys)
        except (OSError, ValueError) as exc:
            raise OrgBundleIntegrityError(
                f"OrgBundle for '{name}' rejected under ProofPolicy 'strict_formal': cannot load trusted proof keys: {exc}"
            ) from exc
        effective_min_ver = min_verifier_version_from_env() if min_verifier_version is None else min_verifier_version
        envelope = att.get("envelope") if isinstance(att, dict) else None
        cert, err = open_envelope(envelope, keys)
        if cert is None:
            reason = f"signature: {err}"
        else:
            errors = certificate_binding_errors(
                cert,
                org_name=name,
                contract_sha256=claimed_contract,
                law_sha256=claimed_law,
                ir=ir,
                min_verifier_version=effective_min_ver,
            )
            if not errors:
                return
            reason = "signed certificate: " + "; ".join(errors)
        raise OrgBundleIntegrityError(
            f"OrgBundle for '{name}' rejected under ProofPolicy 'strict_formal': {reason}. "
            "Unsigned tier claims are never trusted; sign with `aorg build --sign-key` and trust the public key."
        )

    if not isinstance(att, dict) or not bool(att.get("passed")):
        raise OrgBundleIntegrityError(
            f"OrgBundle for '{name}' failed ProofPolicy '{policy.value}': missing or failed proof attestation."
        )

    tier = str(att.get("tier") or "").strip().lower()
    if tier not in ("dev_bfs", "strict_formal"):
        raise OrgBundleIntegrityError(
            f"OrgBundle for '{name}' has attestation tier '{tier}', which does not satisfy ProofPolicy 'dev_bfs'."
        )
    cert = att.get("certificate")
    if isinstance(cert, dict) and (
        str(cert.get("contractSha256") or "").lower() != claimed_contract
        or str(cert.get("lawSha256") or "").lower() != claimed_law
    ):
        raise OrgBundleIntegrityError(
            f"OrgBundle for '{name}' rejected under ProofPolicy 'dev_bfs': the attestation certificate was issued for a different contract/law."
        )


def can_hot_swap(
    current_bundle: dict[str, Any],
    candidate_bundle: dict[str, Any],
    proof_policy: ProofPolicy | str = ProofPolicy.DEV_BFS,
    trusted_keys: Iterable[TrustedProofKey | str] | None = None,
    min_verifier_version: str | None = None,
) -> tuple[bool, str]:
    """Check whether `candidate_bundle` can safely hot-swap over `current_bundle` without redeploy."""
    cur_ir = current_bundle.get("ir")
    if not isinstance(cur_ir, dict) or not cur_ir.get("name"):
        return False, "Active OrgBundle has no valid 'ir' specification object (redeploy required)."
    try:
        check_supported_verifications(cur_ir)
        verify_bundle_integrity(candidate_bundle, proof_policy, trusted_keys, min_verifier_version=min_verifier_version)
    except OrgBundleIntegrityError as exc:
        return False, str(exc)

    # Compare hashes recomputed from both IRs (always LF), like .NET `CanHotSwapFrom`: a bundle built on Windows before
    # canonical lines were pinned to LF claims the legacy CRLF hash for the same contract.
    cur_c = compute_contract_sha256(cur_ir)
    new_c = compute_contract_sha256(candidate_bundle["ir"])
    if cur_c != new_c:
        return False, f"Contract mismatch (redeploy required): active={cur_c[:12]} vs candidate={new_c[:12]}."
    return True, "HOT_SWAP_SAFE"
