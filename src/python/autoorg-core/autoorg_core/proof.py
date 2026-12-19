"""
Proof-carrying bundle certificates for `autoorg-core`.

Mirrors `.NET` `AutoOrg.Core.ProofCertificate` / `ProofSigning` / `CanonicalJson`:
  * `canonical_json` / `compute_ir_sha256` / `compute_abstraction_sha256` hash a bundle's IR exactly like `.NET`.
  * `open_envelope` verifies a DSSE envelope (in-toto Statement v1, ECDSA P-256 / SHA-256, DER signatures) against
    trusted public keys and returns the signed certificate. Nothing outside the signed payload is trusted.
  * `strict_formal_blockers` re-evaluates the `strict_formal` rule from certificate fields.

ECDSA P-256 is implemented in pure Python so `autoorg-core` stays dependency-free. Verification only handles public
data; `sign_certificate` / `generate_key_pair` exist for tests and tooling.
"""
from __future__ import annotations

import base64
import hashlib
import json
import math
import os
import re
import secrets
import warnings
from collections import Counter
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Iterable

from .assurance import assurance_blockers

SCHEMA_V1 = "https://auto-org.dev/proof-certificate/v1"
PAYLOAD_TYPE = "application/vnd.in-toto+json"
STATEMENT_TYPE = "https://in-toto.io/Statement/v1"
TRUSTED_KEYS_ENV = "AORG_PROOF_TRUSTED_KEYS"
MIN_VERIFIER_VERSION_ENV = "AORG_PROOF_MIN_VERIFIER_VERSION"
TIER_DEV_BFS = "dev_bfs"
TIER_STRICT_FORMAL = "strict_formal"


# --------------------------------------------------------------------------------------------------------------------
# Canonical JSON
# --------------------------------------------------------------------------------------------------------------------

def _canon_str(s: str) -> str:
    out = ['"']
    for ch in s:
        if ch == '"':
            out.append('\\"')
        elif ch == "\\":
            out.append("\\\\")
        elif ch == "\b":
            out.append("\\b")
        elif ch == "\f":
            out.append("\\f")
        elif ch == "\n":
            out.append("\\n")
        elif ch == "\r":
            out.append("\\r")
        elif ch == "\t":
            out.append("\\t")
        elif ord(ch) < 0x20:
            out.append("\\u%04x" % ord(ch))
        else:
            out.append(ch)
    out.append('"')
    return "".join(out)


def _canon_float(f: float) -> str:
    if not math.isfinite(f):
        raise ValueError("Non-finite numbers are not allowed in a proof-bound document.")
    if f == 0:
        return "0e0"
    r = repr(abs(f))
    exp = 0
    mant = r
    for sep in ("e", "E"):
        if sep in r:
            mant, e = r.split(sep, 1)
            exp = int(e)
            break
    if "." in mant:
        ip, frac = mant.split(".", 1)
        digits = ip + frac
        exp -= len(frac)
    else:
        digits = mant
    digits = digits.lstrip("0")
    while len(digits) > 1 and digits.endswith("0"):
        digits = digits[:-1]
        exp += 1
    if not digits:
        digits = "0"
    return f"{'-' if f < 0 else ''}{digits}e{exp}"


def _canon(v: Any, out: list[str]) -> None:
    if v is None:
        out.append("null")
    elif v is True:
        out.append("true")
    elif v is False:
        out.append("false")
    elif isinstance(v, int):
        out.append(str(v))
    elif isinstance(v, float):
        out.append(_canon_float(v))
    elif isinstance(v, str):
        out.append(_canon_str(v))
    elif isinstance(v, (list, tuple)):
        out.append("[")
        for i, item in enumerate(v):
            if i:
                out.append(",")
            _canon(item, out)
        out.append("]")
    elif isinstance(v, dict):
        for k in v:
            if not isinstance(k, str):
                raise ValueError("Proof-bound JSON objects must have string keys.")
        out.append("{")
        for i, k in enumerate(sorted(v, key=lambda s: s.encode("utf-16-be", "surrogatepass"))):
            if i:
                out.append(",")
            out.append(_canon_str(k))
            out.append(":")
            _canon(v[k], out)
        out.append("}")
    else:
        raise ValueError(f"Unsupported JSON value type '{type(v).__name__}'.")


def canonical_json(value: Any) -> str:
    """Deterministic JSON text: sorted keys (UTF-16 order), minimal escaping, normalized numbers."""
    out: list[str] = []
    _canon(value, out)
    return "".join(out)


def canonical_sha256(value: Any) -> str:
    return hashlib.sha256(canonical_json(value).encode("utf-8")).hexdigest()


def compute_ir_sha256(ir: dict[str, Any]) -> str:
    return canonical_sha256(ir)


def compute_legacy_crlf_ir_sha256(ir: dict[str, Any]) -> str | None:
    """Legacy canonical SHA-256 of `ir` with CRLF line endings in agent directives (Windows pre-normalization builds)."""
    agents = ir.get("agents")
    if not isinstance(agents, list):
        return None
    changed = False
    new_agents: list[Any] = []
    for ag in agents:
        if isinstance(ag, dict) and isinstance(ag.get("directive"), str):
            d = ag["directive"]
            crlf = d.replace("\r\n", "\n").replace("\n", "\r\n")
            if crlf != d:
                changed = True
                ag = {**ag, "directive": crlf}
        new_agents.append(ag)
    if not changed:
        return None
    return canonical_sha256({**ir, "agents": new_agents})


def compute_abstraction_sha256(ir: dict[str, Any]) -> str:
    return canonical_sha256(ir.get("verifications"))


_SEMVER_RE = re.compile(
    r"^[vV]?(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)"
    r"(?:-((?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*))?"
    r"(?:\+([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$"
)


def parse_semver(raw: Any) -> tuple[int, int, int, tuple[str, ...]] | None:
    """Parse strict SemVer 2.0.0 (`major.minor.patch[-prerelease][+build]`, optional leading `v`)."""
    if not isinstance(raw, str):
        return None
    m = _SEMVER_RE.fullmatch(raw.strip())
    if m is None:
        return None
    pre = tuple(m.group(4).split(".")) if m.group(4) is not None else ()
    return int(m.group(1)), int(m.group(2)), int(m.group(3)), pre


def compare_semver(a: tuple[int, int, int, tuple[str, ...]], b: tuple[int, int, int, tuple[str, ...]]) -> int:
    """Compare two parsed SemVer 2.0.0 tuples; returns -1, 0, or 1."""
    if a[:3] != b[:3]:
        return -1 if a[:3] < b[:3] else 1
    ap, bp = a[3], b[3]
    if not ap and not bp:
        return 0
    if not ap:
        return 1
    if not bp:
        return -1
    for ai, bi in zip(ap, bp):
        a_num = ai.isascii() and ai.isdigit()
        b_num = bi.isascii() and bi.isdigit()
        if a_num and b_num:
            av, bv = int(ai), int(bi)
            if av != bv:
                return -1 if av < bv else 1
        elif a_num != b_num:
            return -1 if a_num else 1
        elif ai != bi:
            return -1 if ai < bi else 1
    if len(ap) != len(bp):
        return -1 if len(ap) < len(bp) else 1
    return 0


def min_verifier_version_from_env() -> str | None:
    raw = os.environ.get(MIN_VERIFIER_VERSION_ENV, "").strip()
    return raw or None


# --------------------------------------------------------------------------------------------------------------------
# ECDSA P-256 (NIST secp256r1)
# --------------------------------------------------------------------------------------------------------------------

_P = 0xFFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF
_A = _P - 3
_B = 0x5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B
_N = 0xFFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551
_G = (
    0x6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296,
    0x4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5,
)

_Point = tuple[int, int] | None


def _on_curve(pt: tuple[int, int]) -> bool:
    x, y = pt
    return 0 <= x < _P and 0 <= y < _P and (y * y - (x * x * x + _A * x + _B)) % _P == 0


def _add(p1: _Point, p2: _Point) -> _Point:
    if p1 is None:
        return p2
    if p2 is None:
        return p1
    x1, y1 = p1
    x2, y2 = p2
    if x1 == x2 and (y1 + y2) % _P == 0:
        return None
    if p1 == p2:
        lam = (3 * x1 * x1 + _A) * pow(2 * y1, -1, _P) % _P
    else:
        lam = (y2 - y1) * pow(x2 - x1, -1, _P) % _P
    x3 = (lam * lam - x1 - x2) % _P
    return x3, (lam * (x1 - x3) - y1) % _P


def _mul(k: int, pt: _Point) -> _Point:
    result: _Point = None
    addend = pt
    while k:
        if k & 1:
            result = _add(result, addend)
        addend = _add(addend, addend)
        k >>= 1
    return result


def _der_len(data: bytes, i: int) -> tuple[int, int]:
    first = data[i]
    i += 1
    if first < 0x80:
        return first, i
    n = first & 0x7F
    if n == 0 or n > 2:
        raise ValueError("unsupported DER length")
    return int.from_bytes(data[i:i + n], "big"), i + n


def _der_tlv(data: bytes, i: int, tag: int) -> tuple[bytes, int]:
    if i >= len(data) or data[i] != tag:
        raise ValueError(f"expected DER tag 0x{tag:02x}")
    length, j = _der_len(data, i + 1)
    if j + length > len(data):
        raise ValueError("truncated DER")
    return data[j:j + length], j + length


def _decode_der_signature(sig: bytes) -> tuple[int, int]:
    body, end = _der_tlv(sig, 0, 0x30)
    if end != len(sig):
        raise ValueError("trailing bytes after DER signature")
    r_bytes, i = _der_tlv(body, 0, 0x02)
    s_bytes, i = _der_tlv(body, i, 0x02)
    if i != len(body):
        raise ValueError("trailing bytes in DER signature")
    return int.from_bytes(r_bytes, "big"), int.from_bytes(s_bytes, "big")


def _encode_der_int(v: int) -> bytes:
    b = v.to_bytes((v.bit_length() + 8) // 8 or 1, "big")
    return b"\x02" + bytes([len(b)]) + b


def _encode_der_signature(r: int, s: int) -> bytes:
    body = _encode_der_int(r) + _encode_der_int(s)
    return b"\x30" + bytes([len(body)]) + body


_OID_EC_PUBLIC_KEY = bytes.fromhex("2a8648ce3d0201")
_OID_P256 = bytes.fromhex("2a8648ce3d030107")


def _pem_to_der(pem: str, label: str) -> bytes:
    begin, end = f"-----BEGIN {label}-----", f"-----END {label}-----"
    if begin not in pem or end not in pem:
        raise ValueError(f"expected a PEM '{label}' block")
    b64 = pem.split(begin, 1)[1].split(end, 1)[0]
    return base64.b64decode("".join(b64.split()), validate=True)


@dataclass(frozen=True)
class TrustedProofKey:
    key_id: str
    x: int
    y: int

    def verify(self, message: bytes, der_signature: bytes) -> bool:
        try:
            r, s = _decode_der_signature(der_signature)
        except (ValueError, IndexError):
            return False
        if not (1 <= r < _N and 1 <= s < _N):
            return False
        e = int.from_bytes(hashlib.sha256(message).digest(), "big")
        w = pow(s, -1, _N)
        pt = _add(_mul(e * w % _N, _G), _mul(r * w % _N, (self.x, self.y)))
        return pt is not None and pt[0] % _N == r


def load_public_key_pem(pem: str) -> TrustedProofKey:
    """Parse an ECDSA P-256 SubjectPublicKeyInfo PEM (`-----BEGIN PUBLIC KEY-----`)."""
    der = _pem_to_der(pem, "PUBLIC KEY")
    spki, end = _der_tlv(der, 0, 0x30)
    if end != len(der):
        raise ValueError("trailing bytes after SubjectPublicKeyInfo")
    alg, i = _der_tlv(spki, 0, 0x30)
    bits, i = _der_tlv(spki, i, 0x03)
    oid1, j = _der_tlv(alg, 0, 0x06)
    oid2, j = _der_tlv(alg, j, 0x06)
    if oid1 != _OID_EC_PUBLIC_KEY or oid2 != _OID_P256:
        raise ValueError("proof signing keys must be ECDSA P-256")
    if len(bits) != 66 or bits[0] != 0 or bits[1] != 0x04:
        raise ValueError("expected an uncompressed P-256 public key")
    x = int.from_bytes(bits[2:34], "big")
    y = int.from_bytes(bits[34:66], "big")
    if not _on_curve((x, y)):
        raise ValueError("public key point is not on P-256")
    return TrustedProofKey(hashlib.sha256(der).hexdigest(), x, y)


def load_trusted_keys(paths: Iterable[str | os.PathLike[str]]) -> list[TrustedProofKey]:
    """Load PEM public keys from files or directories (`*.pem`)."""
    keys: list[TrustedProofKey] = []
    for raw in paths:
        p = Path(raw)
        if p.is_dir():
            for f in sorted(p.glob("*.pem")):
                keys.append(load_public_key_pem(f.read_text(encoding="utf-8")))
        elif p.is_file():
            keys.append(load_public_key_pem(p.read_text(encoding="utf-8")))
        else:
            raise FileNotFoundError(f"Trusted proof key '{raw}' was not found.")
    return keys


def trusted_keys_from_env() -> list[TrustedProofKey]:
    raw = os.environ.get(TRUSTED_KEYS_ENV, "")
    parts = [s.strip() for s in raw.split(os.pathsep) if s.strip()]
    return load_trusted_keys(parts)


def coerce_trusted_keys(keys: Iterable[TrustedProofKey | str] | None) -> list[TrustedProofKey]:
    """Accept `TrustedProofKey`s or PEM strings; `None` reads `AORG_PROOF_TRUSTED_KEYS`."""
    if keys is None:
        return trusted_keys_from_env()
    return [k if isinstance(k, TrustedProofKey) else load_public_key_pem(k) for k in keys]


def _spki_der(x: int, y: int) -> bytes:
    alg = b"\x06\x07" + _OID_EC_PUBLIC_KEY + b"\x06\x08" + _OID_P256
    alg = b"\x30" + bytes([len(alg)]) + alg
    bits = b"\x03\x42\x00\x04" + x.to_bytes(32, "big") + y.to_bytes(32, "big")
    body = alg + bits
    return b"\x30" + bytes([len(body)]) + body


def generate_key_pair() -> tuple[int, str]:
    """Return `(private_scalar, public_key_pem)`. Intended for tests and tooling."""
    d = secrets.randbelow(_N - 1) + 1
    pt = _mul(d, _G)
    assert pt is not None
    b64 = base64.b64encode(_spki_der(*pt)).decode("ascii")
    lines = [b64[i:i + 64] for i in range(0, len(b64), 64)]
    return d, "-----BEGIN PUBLIC KEY-----\n" + "\n".join(lines) + "\n-----END PUBLIC KEY-----\n"


# --------------------------------------------------------------------------------------------------------------------
# DSSE + in-toto
# --------------------------------------------------------------------------------------------------------------------

def pae(payload_type: str, payload: bytes) -> bytes:
    t = payload_type.encode("utf-8")
    return b"DSSEv1 %d %s %d " % (len(t), t, len(payload)) + payload


def sign_certificate(certificate: dict[str, Any], private_scalar: int) -> dict[str, Any]:
    """Wrap a certificate in an in-toto Statement and DSSE-sign it. Intended for tests and tooling."""
    subject = f"{certificate.get('orgName')}@{certificate.get('orgVersion')}"
    statement = {
        "_type": STATEMENT_TYPE,
        "subject": [
            {"name": f"{subject}/ir", "digest": {"sha256": certificate.get("irSha256")}},
            {"name": f"{subject}/contract", "digest": {"sha256": certificate.get("contractSha256")}},
            {"name": f"{subject}/law", "digest": {"sha256": certificate.get("lawSha256")}},
        ],
        "predicateType": SCHEMA_V1,
        "predicate": certificate,
    }
    payload = json.dumps(statement, separators=(",", ":")).encode("utf-8")
    return sign_payload(PAYLOAD_TYPE, payload, private_scalar)


def sign_payload(payload_type: str, payload: bytes, private_scalar: int) -> dict[str, Any]:
    """DSSE-sign arbitrary `payload` bytes (for example an advisory list). Intended for tests and tooling."""
    e = int.from_bytes(hashlib.sha256(pae(payload_type, payload)).digest(), "big")
    while True:
        k = secrets.randbelow(_N - 1) + 1
        pt = _mul(k, _G)
        assert pt is not None
        r = pt[0] % _N
        s = pow(k, -1, _N) * (e + r * private_scalar) % _N
        if r and s:
            break
    pub = _mul(private_scalar, _G)
    assert pub is not None
    return {
        "payloadType": payload_type,
        "payload": base64.b64encode(payload).decode("ascii"),
        "signatures": [{"keyid": hashlib.sha256(_spki_der(*pub)).hexdigest(), "sig": base64.b64encode(_encode_der_signature(r, s)).decode("ascii")}],
    }


def open_envelope(envelope: Any, trusted_keys: list[TrustedProofKey]) -> tuple[dict[str, Any] | None, str]:
    """Return `(certificate, "")` when a trusted key signed the envelope, else `(None, reason)`."""
    if not isinstance(envelope, dict):
        return None, "attestation carries no signed certificate envelope"
    if not trusted_keys:
        return None, "no trusted proof keys are configured"
    if envelope.get("payloadType") != PAYLOAD_TYPE:
        return None, f"unexpected DSSE payloadType '{envelope.get('payloadType')}'"
    try:
        payload = base64.b64decode(str(envelope.get("payload") or ""), validate=True)
    except (ValueError, TypeError):
        return None, "DSSE payload is not valid base64"

    message = pae(PAYLOAD_TYPE, payload)
    signatures = envelope.get("signatures")
    if not isinstance(signatures, list):
        return None, "DSSE envelope has malformed signatures"
    verified = False
    for sig in signatures:
        if not isinstance(sig, dict):
            continue
        try:
            der = base64.b64decode(str(sig.get("sig") or ""), validate=True)
        except (ValueError, TypeError):
            continue
        keyid = sig.get("keyid") or ""
        for k in trusted_keys:
            if keyid and keyid != k.key_id:
                continue
            if k.verify(message, der):
                verified = True
                break
        if verified:
            break
    if not verified:
        return None, "no DSSE signature verifies against a trusted proof key"

    try:
        statement = json.loads(payload.decode("utf-8"))
    except (ValueError, UnicodeDecodeError) as exc:
        return None, f"signed payload is malformed: {exc}"
    if not isinstance(statement, dict) or statement.get("_type") != STATEMENT_TYPE:
        return None, "signed payload is not an in-toto Statement v1"
    predicate = statement.get("predicate")
    if statement.get("predicateType") != SCHEMA_V1 or not isinstance(predicate, dict):
        return None, f"signed predicateType '{statement.get('predicateType')}' is not {SCHEMA_V1}"
    return predicate, ""


# --------------------------------------------------------------------------------------------------------------------
# strict_formal rule
# --------------------------------------------------------------------------------------------------------------------

_REQUIRED_CERT_FIELDS = (
    "schema", "orgName", "orgVersion", "contractSha256", "lawSha256", "irSha256", "abstractionSha256", "tier", "engine",
    "exhaustive", "passed", "verifier", "bounds", "coverage", "properties", "engines", "issuedAt",
)
_REQUIRED_COVERAGE_FIELDS = (
    "verifyBlocks", "propertiesChecked", "propertiesProved", "exploredStates", "transitionsExplored", "decisionsTotal",
    "decisionsProved", "decisionsSkipped", "truncated", "vacuousProperties", "unreachableHandlers",
)


def _as_int(v: Any) -> int:
    if isinstance(v, bool) or not isinstance(v, int):
        raise ValueError
    return v


SCOPE_UNBOUNDED = "unbounded"
_MONITOR_KINDS = ("response", "precedence")
_BOUNDED_KINDS = ("invariant", "temporal", "effect", *_MONITOR_KINDS)


def _bounded_claims(props: list[Any]) -> list[dict[str, Any]]:
    return [p for p in props if isinstance(p, dict) and p.get("scope") != SCOPE_UNBOUNDED
            and p.get("kind") in _BOUNDED_KINDS]


def _is_validated_unbounded_proof(p: dict[str, Any]) -> bool:
    """An unbounded proof that counts toward `strict_formal`: proved, and inside the fuzz-validated fragment."""
    return (p.get("kind") not in ("ranked_response", "conservation", "key_invariant") and p.get("scope") == SCOPE_UNBOUNDED
            and p.get("fuzzValidated") is True and p.get("result") == "proved")


def _monitor_blockers(cert: dict[str, Any], monitors: list[dict[str, Any]]) -> list[str]:
    b: list[str] = []
    for p in monitors:
        name = f"{p.get('verify')}.{p.get('name')}"
        if p.get("scope") not in (None, "bounded") or p.get("engine") != "bfs":
            b.append(f"{name}: {p['kind']} requires bounded BFS evidence")
        count = p.get("triggerCount")
        if count is None:
            b.append(f"{name}: missing trigger count for {p['kind']}; rebuild the certificate")
        elif type(count) is not int or count > 2**31 - 1:
            b.append(f"{name}: invalid trigger count for {p['kind']}")
        elif count <= 0:
            b.append(f"{name}: vacuous {p['kind']}; trigger count must be positive")
    declared: list[tuple[str, str, str]] = []
    for bound in cert["bounds"] if isinstance(cert["bounds"], list) else []:
        if not isinstance(bound, dict):
            continue
        for kind in _MONITOR_KINDS:
            names = bound.get(kind + "s")
            if names is None:
                continue
            if (not isinstance(names, list) or not isinstance(bound.get("verify"), str)
                    or not all(isinstance(n, str) for n in names)):
                return b + ["malformed response or precedence bounds"]
            declared.extend((bound["verify"], kind, n) for n in names)
    results = [(p["verify"], p["kind"], p["name"]) for p in monitors
               if isinstance(p.get("verify"), str) and isinstance(p.get("name"), str)]
    if (len(declared) != len(monitors) or len({(v, n) for v, _, n in declared}) != len(declared)
            or set(declared) != set(results)):
        b.append("bounded response and precedence results do not match the claims in the certificate bounds")
    return b


def strict_formal_blockers(cert: dict[str, Any]) -> list[str]:
    """Reasons a certificate cannot support `strict_formal`, ignoring its own tier claim (mirrors `.NET`)."""
    missing = [f for f in _REQUIRED_CERT_FIELDS if f not in cert or cert[f] is None]
    if missing:
        return [f"malformed certificate: missing {', '.join(missing)}"]
    b: list[str] = []
    if cert["schema"] != SCHEMA_V1:
        b.append(f"unsupported certificate schema '{cert['schema']}'")
    if cert["passed"] is not True:
        b.append("verification did not pass")
    if cert["exhaustive"] is not True:
        b.append("no exhaustive engine covered every verify block")
    cov = cert["coverage"]
    if not isinstance(cov, dict) or any(f not in cov or cov[f] is None for f in _REQUIRED_COVERAGE_FIELDS):
        b.append("certificate has no coverage record")
        return b
    try:
        verify_blocks = _as_int(cov["verifyBlocks"])
        props_checked = _as_int(cov["propertiesChecked"])
        props_proved = _as_int(cov["propertiesProved"])
        decisions_total = _as_int(cov["decisionsTotal"])
        decisions_proved = _as_int(cov["decisionsProved"])
        decisions_skipped = _as_int(cov["decisionsSkipped"])
    except ValueError:
        b.append("malformed certificate coverage")
        return b
    if verify_blocks <= 0 or props_checked <= 0:
        b.append("vacuous proof: no invariant, temporal or effect property was checked")
    if cov["truncated"] is not False:
        b.append("state-space exploration was truncated")
    if decisions_skipped > 0:
        b.append(f"{decisions_skipped} decision table(s) lack a universal proof (skipped)")
    if decisions_skipped < 0 or decisions_proved < 0 or decisions_total != decisions_proved + decisions_skipped:
        b.append("inconsistent decision coverage; rebuild the certificate")
    props = cert["properties"] if isinstance(cert["properties"], list) else []
    if any(isinstance(p, dict) and p.get("kind") == "conservation" for p in props):
        b.append("conservation proofs are outside the fuzz-validated fragment")
    if any(isinstance(p, dict) and p.get("kind") == "key_invariant" for p in props):
        b.append("same-key relational invariants have no bounded evidence and are outside the fuzz-validated fragment")
    monitors = [p for p in props if isinstance(p, dict) and p.get("kind") in _MONITOR_KINDS]
    b.extend(_monitor_blockers(cert, monitors))
    engines = cert["engines"] if isinstance(cert["engines"], list) else []
    bfs = [e for e in engines if isinstance(e, dict) and e.get("name") == "bfs"]
    if (len(bfs) != 1 or not all(bfs[0].get(k) is True for k in ("completed", "passed", "exhaustive"))
            or any(type(cov[k]) is not int or cov[k] < 0 or type(bfs[0].get(field)) is not int
                   or bfs[0][field] != cov[k] for k, field in (("exploredStates", "statesExplored"),
                                                              ("transitionsExplored", "transitionsExplored")))):
        b.append("missing or inconsistent exhaustive BFS coverage; rebuild the certificate")
    decisions = [p for p in props if isinstance(p, dict) and p.get("kind") == "decision"]
    if (any(p.get("verify") != "" or p.get("engine") != "decision-interval" or p.get("scope") is not None
            or not isinstance(p.get("name"), str) for p in decisions)
            or sum(p["name"].endswith(".UniversalCompleteness") for p in decisions) != decisions_total):
        b.append("missing or inconsistent universal decision results; rebuild the certificate")
    interval = [e for e in engines if isinstance(e, dict) and e.get("name") == "decision-interval"]
    if (decisions_total or interval) and (
            len(interval) != 1 or interval[0].get("completed") is not True or interval[0].get("passed") is not True
            or type(interval[0].get("decisionsChecked")) is not int or interval[0]["decisionsChecked"] != decisions_proved
            or interval[0].get("decisionsSkipped") != decisions_skipped):
        b.append("missing or inconsistent decision-interval coverage; rebuild the certificate")
    for p in props:
        if not isinstance(p, dict) or p.get("kind") != "ranked_response":
            continue
        rank = p.get("ranking")
        if (p.get("scope") != SCOPE_UNBOUNDED or p.get("engine") != "induction"
                or p.get("result") not in ("proved", "skipped") or p.get("fuzzValidated") is True
                or (p.get("result") == "proved" and p.get("fuzzValidated") is not False)
                or not isinstance(rank, dict)
                or not all(isinstance(rank.get(k), str) and rank[k] for k in ("field", "fairDelivery"))
                or not any(isinstance(e, dict) and e.get("name") == "induction" and e.get("completed") is True
                           and e.get("passed") is True for e in engines)
                or not any(m["kind"] == "response" and m.get("verify") == p.get("verify")
                           and m.get("name") == p.get("name") for m in monitors)):
            b.append(f"{p.get('verify')}.{p.get('name')}: invalid ranked response evidence")
    # Induction can discharge an invariant, never a same-named progress obligation.
    unbounded_proofs = {
        f"{p.get('verify')}.{p.get('name')}" for p in props
        if isinstance(p, dict) and p.get("kind") == "inductive_invariant" and p.get("engine") == "induction"
        and _is_validated_unbounded_proof(p)
    }
    unbounded_proofs.difference_update(f"{p.get('verify')}.{p.get('name')}" for p in monitors)
    for p in props:
        if not isinstance(p, dict) or p.get("scope") == SCOPE_UNBOUNDED or p.get("kind") != "temporal":
            continue
        name = f"{p.get('verify')}.{p.get('name')}"
        if p.get("holdsInitially") is True:
            b.append(f"{name}: `eventually` already holds in the initial state; use a goal that starts false to check progress")
        elif p.get("holdsInitially") is not False:
            b.append(f"{name}: missing initial-state temporal evidence; rebuild the certificate")
    vac = cov["vacuousProperties"]
    if not isinstance(vac, list):
        b.append("malformed certificate coverage")
    else:
        vac = [v for v in vac if str(v) not in unbounded_proofs]
        if vac:
            b.append(f"vacuous properties: {', '.join(str(v) for v in vac)}")

    def _not_proved(p: Any) -> bool:
        if not isinstance(p, dict):
            return True
        if p.get("scope") == SCOPE_UNBOUNDED:
            return p.get("result") == "violated"
        if p.get("result") == "proved":
            return False
        return not (p.get("kind") == "invariant" and p.get("result") == "vacuous"
                    and f"{p.get('verify')}.{p.get('name')}" in unbounded_proofs)

    not_proved = [p for p in props if _not_proved(p)]
    if not_proved:
        b.append("properties not proved: " + ", ".join(
            f"{p.get('verify')}.{p.get('name')}={p.get('result')}".lstrip(".") if isinstance(p, dict) else "?" for p in not_proved))
    bounded = _bounded_claims(props)
    if (any(p.get("engine") != "bfs" or p.get("scope") not in (None, "bounded") for p in bounded)
            or any(isinstance(p, dict) and p.get("scope") != SCOPE_UNBOUNDED
                   and p.get("kind") not in (*_BOUNDED_KINDS, "decision") for p in props)):
        b.append("bounded claims require bounded BFS evidence")
    if len(bounded) != props_checked or sum(p.get("result") == "proved" for p in bounded) != props_proved:
        b.append("property results do not account for every checked property")
    reported = cov["vacuousProperties"]
    if (not isinstance(reported, list) or not all(isinstance(v, str) for v in reported)
            or Counter(reported) != Counter(f"{p.get('verify')}.{p.get('name')}" for p in bounded
                                            if p.get("result") == "vacuous")):
        b.append("inconsistent vacuity evidence; rebuild the certificate")
    for e in engines:
        if not isinstance(e, dict):
            b.append("malformed engine record")
            continue
        name = e.get("name")
        if e.get("required") is True and e.get("completed") is not True:
            b.append(f"requested engine '{name}' did not run ({e.get('detail')})")
        if e.get("completed") is True and e.get("passed") is not True:
            b.append(f"engine '{name}' failed")
        skipped = e.get("decisionsSkipped")
        if not isinstance(skipped, int) or isinstance(skipped, bool):
            b.append(f"engine '{name}' has malformed decision counts")
        elif skipped > 0:
            b.append(f"engine '{name}' skipped {skipped} decision table(s)")
        elif skipped < 0 or (name == "z3" and e.get("completed") is True and (
                type(e.get("decisionsChecked")) is not int or e["decisionsChecked"] != decisions_total)):
            b.append(f"engine '{name}' has inconsistent decision counts")
    return list(dict.fromkeys(b))


def _claim_binding_errors(cert: dict[str, Any], ir: dict[str, Any]) -> list[str]:
    blocks = ir.get("verifications")
    props = cert["properties"] if isinstance(cert.get("properties"), list) else []
    results = _bounded_claims(props)
    if not isinstance(blocks, list):
        return ["missing verify claims in the IR"]
    monitored = [v for v in blocks if isinstance(v, dict) and (v.get("responses") or v.get("precedences") or v.get("effects"))]

    # Compare to the IR even when the signed bounds and coverage totals agree with the signed results.
    claims: list[tuple[str, str, str]] = []
    rankings: dict[tuple[str, str], Any] = {}
    for v in blocks:
        if not isinstance(v, dict) or not isinstance(v.get("name"), str):
            return ["malformed verify block in the IR"]
        names: set[str] = set()
        for kind in _BOUNDED_KINDS:
            entries = v.get(kind + "s")
            if entries is None:
                continue
            if not isinstance(entries, list):
                return [f"malformed {kind} claims in the IR"]
            for entry in entries:
                if not isinstance(entry, dict) or not isinstance(entry.get("name"), str):
                    return [f"malformed {kind} claim in the IR"]
                if kind in (*_MONITOR_KINDS, "effect") and (not entry["name"].strip() or entry["name"] in names):
                    return [f"empty or duplicate {kind} claim in the IR: {v['name']}.{entry['name']}"]
                names.add(entry["name"])
                claims.append((v["name"], kind, entry["name"]))
                if kind == "response" and entry.get("ranking") is not None:
                    if entry.get("withinSteps") is not None:
                        return ["ranked responses cannot have step deadlines"]
                    rankings[v["name"], entry["name"]] = entry["ranking"]
    block_counts = Counter(v["name"] for v in blocks)
    if any(block_counts[v["name"]] != 1 for v in monitored):
        return ["duplicate verify block name for response, precedence or effect in the IR"]
    coverage = cert.get("coverage")
    actual = [(p["verify"], p["kind"], p["name"]) for p in results
              if isinstance(p.get("verify"), str) and isinstance(p.get("name"), str)]
    bounds = cert.get("bounds")
    if (not isinstance(coverage, dict) or coverage.get("verifyBlocks") != len(blocks)
            or not isinstance(bounds, list) or not all(isinstance(b, dict) and isinstance(b.get("verify"), str) for b in bounds)
            or Counter(b["verify"] for b in bounds) != block_counts
            or len(actual) != len(results) or Counter(claims) != Counter(actual)):
        return ["bounded property results do not match the verify claims in the IR; rebuild the certificate"]
    listed: list[tuple[str, str, str]] = []
    for bound in bounds:
        for kind in ("invariant", "temporal"):
            labels = bound.get(kind + "s", [])
            if not isinstance(labels, list) or not all(isinstance(n, str) for n in labels):
                return [f"malformed {kind} bounds; rebuild the certificate"]
            listed.extend((bound["verify"], kind, n) for n in labels)
    if Counter(listed) != Counter(c for c in claims if c[1] in ("invariant", "temporal")):
        return ["certificate bounds do not match the verify claims in the IR; rebuild the certificate"]
    engines = cert.get("engines")
    if isinstance(engines, list) and any(isinstance(e, dict) and e.get("name") == "induction"
                                         and e.get("completed") is True for e in engines):
        ranked = [p for p in props if isinstance(p, dict) and p.get("kind") == "ranked_response"]
        for p in ranked:
            if (not isinstance(p.get("verify"), str) or not isinstance(p.get("name"), str)
                    or rankings.pop((p["verify"], p["name"]), None) != p.get("ranking")):
                return ["ranked response results do not match the verify claims in the IR"]
        if rankings:
            return ["ranked response results do not match the verify claims in the IR"]
    return []


def _decision_binding_errors(cert: dict[str, Any], ir: dict[str, Any]) -> list[str]:
    tables = ir.get("decisions")
    if not isinstance(tables, list):
        return ["missing decision declarations in the IR"]
    expected: list[str] = []
    total = 0
    errors: list[str] = []
    for table in tables:
        if not isinstance(table, dict) or not isinstance(table.get("name"), str):
            return ["malformed decision declaration in the IR"]
        if table.get("hitPolicy") not in ("first", "unique"):
            continue
        total += 1
        name = table["name"]
        expected.append(f"{name}.UniversalCompleteness")
        if table["hitPolicy"] == "unique":
            expected.append(f"{name}.UniversalMutualExclusion")
        params = table.get("params")
        if not isinstance(params, list) or not all(isinstance(p, dict) and isinstance(p.get("typeName"), str) for p in params):
            return [f"{name}: malformed decision parameters in the IR"]
        if any(p["typeName"] == "Judgment" or p["typeName"].startswith("Judgment<") for p in params):
            rows = table.get("rows")
            if (not isinstance(rows, list) or not any(
                    isinstance(row, dict) and isinstance(cond := row.get("condition"), dict)
                    and cond.get("$type") == "lit" and cond.get("value") is True for row in rows)
                    or table["hitPolicy"] == "unique" and len(rows) > 1):
                errors.append(f"{name}: unsupported Judgment obligation; bounded calls are not universal evidence")
    props = cert.get("properties")
    coverage = cert.get("coverage")
    actual = [p.get("name") for p in props if isinstance(p, dict) and p.get("kind") == "decision"] if isinstance(props, list) else []
    if (not isinstance(coverage, dict) or coverage.get("decisionsTotal") != total
            or not all(isinstance(n, str) for n in actual) or Counter(actual) != Counter(expected)):
        errors.append("missing or inconsistent universal decision evidence for the tables in the IR; rebuild the certificate")
    return errors


def certificate_binding_errors(
    cert: dict[str, Any],
    *,
    org_name: str,
    contract_sha256: str,
    law_sha256: str,
    ir: dict[str, Any],
    min_verifier_version: str | None = None,
) -> list[str]:
    """Check that a certificate proves exactly this bundle, meets `min_verifier_version`, and supports `strict_formal`."""
    errors: list[str] = []
    if any(isinstance(v, dict) and v.get("conservations") for v in ir.get("verifications") or []):
        errors.append("Conservation is not eligible for strict_formal.")
    if any(isinstance(v, dict) and v.get("keyRelations") for v in ir.get("verifications") or []):
        errors.append("Same-key relational invariants are not eligible for strict_formal.")
    if cert.get("orgName") != org_name:
        errors.append(f"issued for org '{cert.get('orgName')}'")
    if cert.get("contractSha256") != contract_sha256:
        errors.append("contract_sha256 mismatch")
    if cert.get("lawSha256") != law_sha256:
        errors.append("law_sha256 mismatch")
    try:
        if cert.get("irSha256") != compute_ir_sha256(ir):
            legacy_ir = compute_legacy_crlf_ir_sha256(ir)
            if legacy_ir is not None and cert.get("irSha256") == legacy_ir:
                warnings.warn(
                    f"OrgBundle '{org_name}' uses a legacy CRLF irSha256 certificate; rebuild with `aorg build`.",
                    DeprecationWarning,
                    stacklevel=3,
                )
            else:
                errors.append("ir_sha256 mismatch (IR was modified after proving)")
        if cert.get("abstractionSha256") != compute_abstraction_sha256(ir):
            errors.append("abstraction_sha256 mismatch (verify bounds changed)")
    except (ValueError, UnicodeEncodeError) as exc:
        errors.append(f"IR is not canonicalizable: {exc}")
    if cert.get("tier") != TIER_STRICT_FORMAL:
        errors.append(f"tier is '{cert.get('tier')}'")
    if min_verifier_version and min_verifier_version.strip():
        min_raw = min_verifier_version.strip()
        min_parsed = parse_semver(min_raw)
        if min_parsed is None:
            errors.append(f"invalid minimum verifier version '{min_raw}'")
        else:
            verifier = cert.get("verifier")
            cert_raw = verifier.get("version") if isinstance(verifier, dict) else None
            cert_parsed = parse_semver(cert_raw)
            if cert_parsed is None:
                errors.append(
                    f"verifier version '{cert_raw or ''}' is missing or not valid SemVer (minimum required: '{min_raw}')"
                )
            elif compare_semver(cert_parsed, min_parsed) < 0:
                errors.append(f"verifier version '{cert_raw}' is older than minimum required '{min_raw}'")
    properties = cert.get("properties")
    for block in ir.get("verifications") or []:
        if not isinstance(block, dict) or not isinstance(block.get("effects", []), (list, type(None))):
            errors.append("malformed verify block")
            continue
        for rule in block.get("effects") or []:
            if not isinstance(rule, dict) or not block.get("name") or not rule.get("name"):
                errors.append("malformed effect assertion")
                continue
            bounds = cert.get("bounds")
            triggered = isinstance(bounds, list) and any(
                isinstance(b, dict) and b.get("verify") == block["name"] and isinstance(b.get("effectTriggers"), dict)
                and type(count := b["effectTriggers"].get(rule["name"])) is int and count > 0
                for b in bounds
            )
            if not triggered or not isinstance(properties, list) or not any(
                isinstance(p, dict) and p.get("verify") == block["name"] and p.get("name") == rule["name"]
                and p.get("kind") == "effect" and p.get("scope") == "bounded"
                and p.get("engine") == "bfs" and p.get("result") == "proved"
                for p in properties
            ):
                errors.append(f"missing bounded effect proof for {block['name']}.{rule['name']}")
    errors.extend(strict_formal_blockers(cert))
    errors.extend(_claim_binding_errors(cert, ir))
    errors.extend(_decision_binding_errors(cert, ir))
    if ir.get("assurance") is not None:
        errors.extend(assurance_blockers(ir, cert))
    return errors
