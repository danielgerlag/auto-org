"""
Turnkey HTTP/Webhook ingress, HMAC-signed webhook egress, role-bound cryptographic
approval verification (`SignedApprovalVerifier`), and out-of-band Slack/Teams/Webhook
approval broker for `AutoOrgLangGraphEngine`.

Canonical HMAC signing format matches `.NET` `SignedApprovalVerifier` bit-for-bit.
"""
from __future__ import annotations

import hashlib
import hmac
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import logging
import re
import threading
import time
from typing import Any, Callable
from urllib.parse import parse_qs, unquote
from urllib.request import Request, urlopen
import uuid

from .actor_store import identity_digest
from .ingress_admission import IngressAdmissionController, IngressBackpressureError
from .ingress_inbox import (
    IngressInbox, IngressRejectedError, IngressSubmission, InboxStatus, acquire_shared_inbox, format_seconds, format_timestamp,
    release_shared_inbox, sha256_hex, validate_external_route,
)
from .kernel import REMINDER_SENDER, TIMER_SENDER, OrgAclDeniedError, OrgEnvelope, reminder_msg_type, timer_msg_type
from .value_types import OrgValueTypeError, to_json_value

MAX_BODY_BYTES = 1024 * 1024  # 1 MiB
_log = logging.getLogger(__name__)


def _encode_length_prefixed(*fields: str) -> str:
    return ";".join(f"{len(f.encode('utf-8'))}:{f}" for f in fields)


# Mirrors .NET long.TryParse(NumberStyles.AllowLeadingSign, InvariantCulture).
_UNIX_SECONDS_RE = re.compile(r"[+-]?[0-9]+")


def ingress_canonical_bytes(
    method: str,
    path: str,
    sender: str,
    correlation_id: str | None,
    idempotency_key: str | None,
    timestamp: str,
    raw_body: bytes,
) -> bytes:
    prefix = _encode_length_prefixed(method.upper(), path, sender, correlation_id or "", idempotency_key or "", timestamp) + "\n"
    return prefix.encode("utf-8") + raw_body


def validate_external_ingress(ir: dict[str, Any], sender: str | None, msg_type: str | None) -> str | None:
    """Mirrors .NET `ExternalIngressGuard.Validate`; returns an error when an external caller tries to
    submit a reserved timer/reminder envelope, `ApprovalGranted`, or to impersonate an internal principal."""
    if sender in (TIMER_SENDER, REMINDER_SENDER) or (
        msg_type is not None and msg_type.startswith((timer_msg_type(""), reminder_msg_type("")))
    ):
        return "Reserved internal timer/reminder envelopes cannot be submitted via external ingress."
    if msg_type == "ApprovalGranted":
        return "ApprovalGranted cannot be submitted via external ingress; use the signed approvals endpoint."
    internal = (
        {r["name"] for r in ir.get("roles") or []}
        | {a["name"] for a in ir.get("actors") or []}
        | {ag["name"] for ag in ir.get("agents") or []}
    )
    if sender and sender in internal:
        return f"External ingress cannot spoof internal principal '{sender}'."
    return None


def validate_external_ingress_target(ir: dict[str, Any], target: str | None) -> str | None:
    """Mirrors .NET `ExternalIngressGuard.ValidateTarget`: public ingress may only address a declared actor
    or agent, never the `External` output channel. Hosts answer an error with 404."""
    if target == "External":
        return "Target 'External' is the org output channel and cannot be addressed via external ingress."
    declared = {a["name"] for a in ir.get("actors") or []} | {ag["name"] for ag in ir.get("agents") or []}
    if not target or target not in declared:
        return f"Unknown actor or agent '{target}'."
    return None


INGRESS_ENVELOPE_ID_DOMAIN = "autoorg.ingress_env.v1"


def derive_ingress_envelope_id(
    scope: str,
    method: str,
    path: str,
    sender: str,
    correlation_id: str | None,
    timestamp: str,
    raw_body: bytes,
) -> str:
    """Mirrors .NET `SignedApprovalVerifier.DeriveIngressEnvelopeId`: the envelope id of a verified signed
    ingress request that carries no idempotency key, so an in-window replay dedups at the receiver."""
    canonical = _encode_length_prefixed(
        INGRESS_ENVELOPE_ID_DOMAIN, scope, method.upper(), path, sender, correlation_id or "", timestamp,
        hashlib.sha256(raw_body).hexdigest(),
    )
    return "ing_" + hashlib.sha256(canonical.encode("utf-8")).hexdigest()[:32]


_GATE_BOUND_DOMAIN = "autoorg.approval.v2"
_LEGACY_CONSUMED_RETENTION_SEC = 30 * 24 * 3600
_MAX_CONSUMED_ENTRIES = 100_000


def approval_gate_id(req: dict[str, Any]) -> str:
    """Stable gate identity matching .NET `HumanApprovalRequest.GateId`: the outbox effect id when
    known, otherwise a digest of the gate tuple."""
    rid = req.get("request_id") or req.get("requestId")
    if rid:
        return str(rid)
    return "gate_" + identity_digest(
        "autoorg.gate.v1",
        str(req.get("correlation_id") or ""),
        str(req.get("actor") or req.get("actor_name") or ""),
        str(req.get("key") or req.get("actor_key") or "__singleton__"),
        str(req.get("role") or req.get("role_name") or ""),
        str(req.get("bound_hash") or ""),
    )[:32]


def _decision_str(decision: dict[str, Any], *names: str) -> str:
    for n in names:
        v = decision.get(n)
        if v is not None and v != "":
            return str(v)
    return ""


def _decision_expires_at(decision: dict[str, Any]) -> int | None:
    for n in ("expiresAt", "expires_at", "expiresAtUnix"):
        v = decision.get(n)
        if isinstance(v, int) and not isinstance(v, bool):
            return v
    return None


def _matches_principal(pattern: str, principal_id: str) -> bool:
    if not principal_id or not principal_id.strip():
        return False
    if pattern == "*":
        return True
    pl = principal_id.lower()
    if pattern == pl:
        return True
    if pattern.startswith("*@"):
        if pl.count("@") != 1:
            return False
        local, domain = pl.split("@", 1)
        return bool(local) and domain == pattern[2:]
    return False


class SignedApprovalVerifier:
    def __init__(
        self,
        org_name: str,
        hmac_secret: str,
        role_principals: dict[str, list[str]] | None = None,
        require_gate_bound: bool = False,
        clock: Callable[[], float] | None = None,
    ) -> None:
        """Gate-bound (v2) decisions carry `requestId`, `actorKey` and `expiresAt` and sign
        `("autoorg.approval.v2", org, correlation, actor, actorKey, role, boundHash, requestId, principal,
        approved, expiresAt)`; legacy (v1) decisions sign `(org, correlation, actor, role, boundHash,
        principal, approved)` and are accepted unless `require_gate_bound`. Both match .NET bit-for-bit."""
        if not hmac_secret:
            raise ValueError("hmac_secret must not be empty")
        self.org_name = org_name
        self._secret = hmac_secret.encode("utf-8")
        self._require_gate_bound = require_gate_bound
        self._clock = clock or time.time
        self._consumed: dict[str, float] = {}
        self._consumed_lock = threading.Lock()
        self._enforce_role_policy = role_principals is not None
        self._role_principals = {
            r: [p.lower() for p in ps] for r, ps in (role_principals or {}).items()
        }

    def sign(
        self,
        correlation_id: str,
        actor_name: str,
        role_name: str,
        bound_hash: str,
        principal_id: str,
        approved: bool,
    ) -> str:
        canonical = _encode_length_prefixed(
            self.org_name,
            correlation_id,
            actor_name,
            role_name,
            bound_hash,
            principal_id,
            "true" if approved else "false",
        )
        return hmac.new(self._secret, canonical.encode("utf-8"), hashlib.sha256).hexdigest()

    def sign_gate(
        self,
        correlation_id: str,
        actor_name: str,
        actor_key: str,
        role_name: str,
        bound_hash: str,
        request_id: str,
        principal_id: str,
        approved: bool,
        expires_at_unix: int,
    ) -> str:
        """Signs a gate-bound (v2) decision for one pending gate."""
        canonical = _encode_length_prefixed(
            _GATE_BOUND_DOMAIN, self.org_name, correlation_id, actor_name, actor_key, role_name, bound_hash,
            request_id, principal_id, "true" if approved else "false", str(int(expires_at_unix)),
        )
        return hmac.new(self._secret, canonical.encode("utf-8"), hashlib.sha256).hexdigest()

    @staticmethod
    def _signature_id(decision: dict[str, Any]) -> str:
        return _decision_str(decision, "signatureHex", "signature_hex").strip().lower()

    def try_consume(self, decision: dict[str, Any]) -> tuple[bool, str]:
        """Records a verified decision as used; False when its signature already resolved a gate."""
        now = self._clock()
        expires_at = _decision_expires_at(decision)
        retain_until = float(expires_at) if expires_at is not None else now + _LEGACY_CONSUMED_RETENTION_SEC
        sig = self._signature_id(decision)
        with self._consumed_lock:
            until = self._consumed.get(sig)
            if until is not None and until > now:
                return False, "Approval decision signature was already used."
            if len(self._consumed) >= _MAX_CONSUMED_ENTRIES:
                for stale in [k for k, v in self._consumed.items() if v <= now]:
                    del self._consumed[stale]
                if len(self._consumed) >= _MAX_CONSUMED_ENTRIES:
                    del self._consumed[min(self._consumed, key=self._consumed.__getitem__)]
            self._consumed[sig] = retain_until
        return True, ""

    def is_consumed(self, decision: dict[str, Any]) -> bool:
        with self._consumed_lock:
            until = self._consumed.get(self._signature_id(decision))
            return until is not None and until > self._clock()

    def verify(self, decision: dict[str, Any]) -> tuple[bool, str]:
        corr_id = str(decision.get("correlationId") or decision.get("correlation_id") or "")
        actor = str(decision.get("actorName") or decision.get("actor_name") or "")
        role = str(decision.get("roleName") or decision.get("role_name") or "")
        bhash = str(decision.get("boundHash") or decision.get("bound_hash") or "")
        principal = str(decision.get("principalId") or decision.get("principal_id") or "")
        provided = str(decision.get("signatureHex") or decision.get("signature_hex") or "").strip().lower()
        if not all([corr_id.strip(), actor.strip(), role.strip(), bhash.strip(), principal.strip(), provided]):
            return False, "Missing required signed approval fields."

        if self._enforce_role_policy:
            allowed = self._role_principals.get(role) or []
            if not allowed or not any(_matches_principal(pat, principal) for pat in allowed):
                return False, f"Principal '{principal}' is not authorized for role '{role}'."

        approved = bool(decision.get("approved"))
        expires_at = _decision_expires_at(decision)
        if expires_at is not None:
            request_id = _decision_str(decision, "requestId", "request_id")
            actor_key = _decision_str(decision, "actorKey", "actor_key")
            if not request_id.strip() or not actor_key.strip():
                return False, "Gate-bound approval decisions require requestId and actorKey."
            if int(self._clock()) > expires_at:
                return False, "Approval decision has expired."
            expected = self.sign_gate(corr_id, actor, actor_key, role, bhash, request_id, principal, approved, expires_at)
        elif self._require_gate_bound:
            return False, "Approval decisions must be gate-bound (requestId, actorKey, expiresAt)."
        else:
            expected = self.sign(corr_id, actor, role, bhash, principal, approved)
        if not hmac.compare_digest(expected, provided):
            return False, "Cryptographic approval signature verification failed."
        return True, ""

    @staticmethod
    def compute_webhook_signature(secret: str, raw_body: bytes) -> str:
        return "sha256=" + hmac.new(secret.encode("utf-8"), raw_body, hashlib.sha256).hexdigest()

    @staticmethod
    def verify_webhook_signature(secret: str, raw_body: bytes, header_value: str | None) -> bool:
        if not header_value:
            return False
        expected = SignedApprovalVerifier.compute_webhook_signature(secret, raw_body)
        return hmac.compare_digest(expected, header_value.strip().lower())

    @staticmethod
    def compute_ingress_signature(
        secret: str,
        method: str,
        path: str,
        sender: str,
        correlation_id: str | None,
        idempotency_key: str | None,
        timestamp: str,
        raw_body: bytes,
    ) -> str:
        """Canonical ingress signature shared with .NET `SignedApprovalVerifier.ComputeIngressSignature`:
        `"sha256=" + lowerhex(HMAC-SHA256(secret, LP(METHOD, path, sender, correlationId, idempotencyKey, timestamp) + "\n" + rawBody))`."""
        return SignedApprovalVerifier.compute_webhook_signature(
            secret, ingress_canonical_bytes(method, path, sender, correlation_id, idempotency_key, timestamp, raw_body)
        )

    @staticmethod
    def verify_ingress_signature(
        secret: str,
        method: str,
        path: str,
        sender: str,
        correlation_id: str | None,
        idempotency_key: str | None,
        timestamp: str | None,
        raw_body: bytes,
        header_value: str | None,
        max_skew_seconds: int = 300,
    ) -> bool:
        """The timestamp is mandatory and must be Unix seconds within `max_skew_seconds` of now, so a
        captured request cannot be replayed later."""
        if not header_value or not header_value.strip() or not timestamp or not timestamp.strip():
            return False
        if not _UNIX_SECONDS_RE.fullmatch(timestamp):
            return False
        if abs(int(time.time()) - int(timestamp)) > max_skew_seconds:
            return False
        expected = SignedApprovalVerifier.compute_ingress_signature(
            secret, method, path, sender, correlation_id, idempotency_key, timestamp, raw_body
        )
        return hmac.compare_digest(expected, header_value.strip().lower())


def format_approval_card(req: dict[str, Any], card_format: str = "generic") -> dict[str, Any]:
    """Build a generic JSON, Slack Block Kit, or Microsoft Teams Adaptive Card approval payload matching `.NET`."""
    fmt = (card_format or "generic").strip().lower()
    role = str(req.get("role") or req.get("role_name") or "")
    actor = str(req.get("actor") or req.get("actor_name") or "")
    corr = str(req.get("correlation_id") or "")
    bhash = str(req.get("bound_hash") or "")
    actor_key = str(req.get("key") or req.get("actor_key") or "__singleton__")
    gate_id = approval_gate_id(req)
    if fmt == "slack":
        return {
            "text": f"Approval required from {role} for {actor}[{corr}] (hash={bhash})",
            "request_id": gate_id,
            "blocks": [
                {
                    "type": "section",
                    "text": {
                        "type": "mrkdwn",
                        "text": f"*auto-org Governance Gate*\nRole: `{role}` | Actor: `{actor}[{actor_key}]` | Correlation: `{corr}` | Hash: `{bhash}` | Request: `{gate_id}`",
                    },
                }
            ],
        }
    if fmt == "teams":
        return {
            "type": "message",
            "attachments": [
                {
                    "contentType": "application/vnd.microsoft.card.adaptive",
                    "content": {
                        "type": "AdaptiveCard",
                        "version": "1.4",
                        "body": [
                            {"type": "TextBlock", "text": f"auto-org Approval Required ({role})", "weight": "Bolder"},
                            {"type": "TextBlock", "text": f"Actor: {actor}[{actor_key}] | Correlation: {corr} | Hash: {bhash} | Request: {gate_id}"},
                        ],
                    },
                }
            ],
        }
    return {
        "event_type": "approval_requested",
        "request_id": gate_id,
        "actor_key": actor_key,
        "correlation_id": corr,
        "actor": actor,
        "role": role,
        "bound_hash": bhash,
        **{k: v for k, v in req.items() if k not in ("correlation_id", "actor", "role", "bound_hash")},
    }


class WebhookApprovalBroker:
    """
    Async out-of-band human approval broker matching `.NET` `WebhookHumanApprovalBroker`:
    dispatches Slack Block Kit, Teams Adaptive Card, or generic webhook notifications and parks
    until a cryptographically signed callback arrives or the SLA timeout expires.
    """

    def __init__(
        self,
        verifier: SignedApprovalVerifier,
        notify_webhook_url: str | None = None,
        card_format: str = "generic",
        timeout_sec: float = 1800.0,
    ) -> None:
        self._verifier = verifier
        self._notify_url = notify_webhook_url
        self._card_format = card_format
        self._timeout_sec = timeout_sec
        self._lock = threading.Lock()
        self._pending: dict[str, tuple[dict[str, Any], threading.Event, dict[str, Any]]] = {}
        # Gates whose approver notification was delivered: only these are listed as pending.
        self._announced: dict[str, threading.Event] = {}

    def list_pending(self) -> list[dict[str, Any]]:
        """Gates awaiting a decision whose approver has been notified (never one whose notification is in flight)."""
        with self._lock:
            return [dict(req) for gate_id, (req, ev, _) in self._pending.items() if self._announced.get(gate_id) is ev]

    def __call__(self, req: dict[str, Any]) -> dict[str, Any]:
        return self.request_approval(req)

    def request_approval(self, req: dict[str, Any]) -> dict[str, Any]:
        gate_id = approval_gate_id(req)
        ev = threading.Event()
        result_box: dict[str, Any] = {}
        with self._lock:
            existing = self._pending.get(gate_id)
            if existing is None:
                self._pending[gate_id] = (dict(req), ev, result_box)
        if existing is not None:
            # A redelivered outbox effect asks for the same gate again: wait on the existing request.
            _, ev, result_box = existing
            ev.wait(timeout=self._timeout_sec)
            return result_box.get("decision") or {"approved": False, "principal": "sla-timeout", "reason": "SLA timeout expired (default_reject)"}

        try:
            if self._notify_url:
                card = format_approval_card(req, self._card_format)
                raw = json.dumps(card).encode("utf-8")
                r = Request(self._notify_url, data=raw, headers={"Content-Type": "application/json"}, method="POST")
                with urlopen(r, timeout=15):
                    pass
            with self._lock:
                self._announced[gate_id] = ev

            signaled = ev.wait(timeout=self._timeout_sec)
            if not signaled or "decision" not in result_box:
                return {"approved": False, "principal": "sla-timeout", "reason": "SLA timeout expired (default_reject)"}
            return result_box["decision"]
        finally:
            with self._lock:
                if self._announced.get(gate_id) is ev:
                    self._announced.pop(gate_id, None)
                if self._pending.get(gate_id, (None, None))[1] is ev:
                    self._pending.pop(gate_id, None)

    def submit_signed_decision(self, decision: dict[str, Any]) -> tuple[bool, str]:
        ok, err, _ = self.try_submit_signed_decision(decision)
        return ok, err

    def try_submit_signed_decision(self, decision: dict[str, Any]) -> tuple[bool, str, bool]:
        """Resolves one pending gate; returns `(ok, error, conflict)` like .NET `TrySubmitSignedDecision`."""
        ok, err = self._verifier.verify(decision)
        if not ok:
            return False, err, False
        with self._lock:
            gate_id, err, conflict = select_pending_gate({k: v[0] for k, v in self._pending.items()}, decision)
            if gate_id is None:
                return False, err, conflict
            ok, err = self._verifier.try_consume(decision)
            if not ok:
                return False, err, True
            _, ev, result_box = self._pending.pop(gate_id)
        result_box["decision"] = {
            "approved": bool(decision.get("approved")),
            "principal": _decision_str(decision, "principalId", "principal_id"),
            "reason": str(decision.get("reason") or "signed-webhook-approval"),
        }
        ev.set()
        return True, "", False


def select_pending_gate(pending: dict[str, dict[str, Any]], decision: dict[str, Any]) -> tuple[str | None, str, bool]:
    """Picks the gate a decision answers: by `requestId` when given, otherwise the single gate in the
    correlation matching actor/role/bound hash (and actor key when given). Returns `(gate_id, error,
    conflict)`; conflict is set when a legacy decision matches several gates."""
    corr = _decision_str(decision, "correlationId", "correlation_id")
    actor = _decision_str(decision, "actorName", "actor_name")
    role = _decision_str(decision, "roleName", "role_name")
    bhash = _decision_str(decision, "boundHash", "bound_hash")
    actor_key = _decision_str(decision, "actorKey", "actor_key") or None
    request_id = _decision_str(decision, "requestId", "request_id")

    def matches(req: dict[str, Any]) -> bool:
        return (str(req.get("correlation_id") or "") == corr
                and str(req.get("actor") or "") == actor
                and str(req.get("role") or "") == role
                and str(req.get("bound_hash") or "") == bhash
                and (actor_key is None or str(req.get("key") or "__singleton__") == actor_key))

    if request_id:
        req = pending.get(request_id)
        if req is None:
            return None, f"No pending approval '{request_id}'.", False
        if not matches(req):
            return None, "Decision correlation, role, actor, actor key, or bound hash does not match pending approval request.", False
        return request_id, "", False
    found = [gid for gid, req in pending.items() if matches(req)]
    if not found:
        if any(str(req.get("correlation_id") or "") == corr for req in pending.values()):
            return None, "Decision role, actor, or bound hash does not match pending approval request.", False
        return None, f"No pending approval for correlation '{corr}'.", False
    if len(found) > 1:
        return None, (f"Several approvals are pending for correlation '{corr}' with this role and bound hash; "
                      "address one by requestId."), True
    return found[0], "", False


class WebhookEgressDispatcher:
    def __init__(
        self,
        egress_url: str,
        hmac_secret: str | None = None,
        max_retries: int = 3,
        engine: Any = None,
    ) -> None:
        self.egress_url = egress_url
        self.hmac_secret = hmac_secret
        self.max_retries = max(1, max_retries)
        self._inflight: list[threading.Thread] = []
        self._lock = threading.Lock()
        self.errors: list[Exception] = []
        if engine is not None:
            prev = engine.on_external_output

            def _wrapped(out_ev: dict[str, Any]) -> None:
                try:
                    self(out_ev)
                except Exception as exc:
                    with self._lock:
                        self.errors.append(exc)
                    raise
                if prev is not None:
                    prev(out_ev)

            engine.on_external_output = _wrapped

    def flush(self, timeout_sec: float = 30.0) -> None:
        with self._lock:
            threads = list(self._inflight)
            self._inflight.clear()
        deadline = time.time() + timeout_sec
        for t in threads:
            rem = max(0.0, deadline - time.time())
            t.join(timeout=rem)

    def __call__(self, out_ev: dict[str, Any]) -> None:
        raw = json.dumps(to_json_value(out_ev)).encode("utf-8")
        headers = {"Content-Type": "application/json"}
        if self.hmac_secret:
            headers["X-AutoOrg-Signature"] = SignedApprovalVerifier.compute_webhook_signature(self.hmac_secret, raw)
        for attempt in range(1, self.max_retries + 1):
            try:
                req = Request(self.egress_url, data=raw, headers=headers, method="POST")
                with urlopen(req, timeout=15) as resp:
                    if 200 <= resp.status < 300:
                        return
            except Exception:
                if attempt == self.max_retries:
                    raise
                time.sleep(0.1 * attempt)


class OrgHttpIngressServer:
    """
    Zero-dependency HTTP/Webhook ingress + signed human approval server for `AutoOrgLangGraphEngine`:
      - `GET  /health`
      - `POST /ingress/{actor}/{msg_type}` (blocks internal principal/timer/reminder spoofing & `ApprovalGranted`; verifies timestamped canonical HMAC)
      - `GET  /approvals/pending`
      - `POST /approvals/{correlation_id}/decide` (fails closed without `approval_verifier`, handles multi-stage interrupts)

    The durable inbox is on by default (`[ingress] inbox = "auto"`; `inbox_bindings` overrides the engine's bindings):
    submissions are admitted (`docs/server.md`, "Durable ingress inbox") and answered per `Prefer` / `mode` /
    `sync_wait_sec`: the terminal result, or `202` + `Location: /inbox/{receiptId}`. Receipts are read at
    `GET /inbox/{receiptId}`; `admin_token` (`Authorization: Bearer`) guards `GET /inbox`, `GET /inbox/stats`,
    `POST /inbox/{envelopeId}/requeue|cancel` and `DELETE /inbox/{envelopeId}`. The inbox follows `[actors]` unless
    `inbox_store` is given. `inbox = "off"` keeps the synchronous path.
    """

    ADMIN_UNAUTHORIZED = "Unauthorized. Send the admin token as a bearer credential."

    def __init__(
        self,
        engine: Any,
        host: str = "127.0.0.1",
        port: int = 0,
        ingress_hmac_secret: str | None = None,
        approval_verifier: SignedApprovalVerifier | None = None,
        notify_webhook_url: str | None = None,
        allowed_external_senders: list[str] | None = None,
        card_format: str = "generic",
        ingress_max_skew_sec: int = 300,
        inbox_store: Any = None,
        inbox_bindings: dict[str, Any] | None = None,
        admin_token: str | None = None,
        cluster_secret: str | None = None,
        pod_id: str | None = None,
    ) -> None:
        self.engine = engine
        self.ingress_hmac_secret = ingress_hmac_secret
        self.ingress_max_skew_sec = ingress_max_skew_sec
        self.approval_verifier = approval_verifier
        self.notify_webhook_url = notify_webhook_url
        self.card_format = card_format
        self.admin_token = admin_token
        self.cluster_secret = cluster_secret.strip() if isinstance(cluster_secret, str) and cluster_secret.strip() else None
        self.pod_id = pod_id or f"{host}:{port}"
        self._allowed_senders = set(allowed_external_senders) if allowed_external_senders is not None else None
        self.ingress_admission: IngressAdmissionController = getattr(engine, "ingress_admission", None) or IngressAdmissionController(
            str((getattr(engine, "bundle", None) or {}).get("orgName") or ""))
        # Keyed by gate id (`approval_gate_id`): one correlation may park several gates.
        self._pending: dict[str, dict[str, Any]] = {}
        self._lock = threading.Lock()
        self._shared_inbox = False
        self.inbox: IngressInbox | None = self._create_inbox(inbox_store, inbox_bindings)
        self._remove_interrupt_handler = (self.inbox.add_interrupt_handler(self._register_interrupt_if_any)
                                          if self.inbox is not None else None)
        self._server = ThreadingHTTPServer((host, port), self._make_handler())
        self.port = self._server.server_address[1]
        self.base_url = f"http://{host}:{self.port}"
        self._thread: threading.Thread | None = None

    def _create_inbox(self, store: Any, cfg: dict[str, Any] | None) -> IngressInbox | None:
        """`inbox_bindings` replaces only the engine's `[ingress]` options: the store still follows its `[actors]`
        unless `inbox_store` is given. An inbox following `[actors]` is shared with the other hosts on this engine."""
        from .bindings import effective_ingress_inbox
        bindings = getattr(self.engine, "bindings", None) or {}
        if cfg is None:
            cfg = bindings.get("ingress")
        mode = effective_ingress_inbox(cfg)
        if mode not in ("on", "auto"):
            return None
        # This host runs no stale-batch reaper, so the inbox recovers the outbox itself.
        if store is not None:
            return (self.engine.create_ingress_inbox(store, ingress=cfg, recover_outboxes=True)
                    if hasattr(self.engine, "create_ingress_inbox") else IngressInbox(self.engine, store, cfg, recover_outboxes=True))
        if not hasattr(self.engine, "create_ingress_inbox"):
            from .inbox_stores import InMemoryInboxStore
            return IngressInbox(self.engine, InMemoryInboxStore(), cfg, owns_store=True, recover_outboxes=True)
        from .inbox_stores import inbox_enabled_for
        if not inbox_enabled_for(mode, bindings.get("actors")):
            return None
        self._shared_inbox = True
        return acquire_shared_inbox(self.engine, lambda: self.engine.create_ingress_inbox(ingress=cfg, recover_outboxes=True))

    def start(self) -> None:
        if self.inbox is not None:
            self.inbox.start()
        self._thread = threading.Thread(target=self._server.serve_forever, daemon=True)
        self._thread.start()

    def stop(self) -> None:
        self._server.shutdown()
        self._server.server_close()
        if self.inbox is not None:
            if self._remove_interrupt_handler is not None:
                self._remove_interrupt_handler()
            if self._shared_inbox:
                release_shared_inbox(self.engine, self.inbox)
            else:
                self.inbox.close()

    def __enter__(self) -> OrgHttpIngressServer:
        self.start()
        return self

    def __exit__(self, *args: Any) -> None:
        self.stop()

    def _notify_approval(self, req: dict[str, Any]) -> None:
        if not self.notify_webhook_url:
            return
        card = format_approval_card(req, self.card_format)
        raw = json.dumps(card).encode("utf-8")
        r = Request(self.notify_webhook_url, data=raw, headers={"Content-Type": "application/json"}, method="POST")
        with urlopen(r, timeout=15):
            pass

    def _register_interrupt_if_any(self, corr_id: str, res: dict[str, Any]) -> None:
        if "__interrupt__" in res:
            intr = res["__interrupt__"][0]
            req = dict(intr.value if hasattr(intr, "value") else intr)
            gate_id = approval_gate_id(req)
            req.setdefault("requestId", gate_id)
            req.setdefault("actorKey", str(req.get("key") or "__singleton__"))
            with self._lock:
                self._pending[gate_id] = req
            self._notify_approval(req)

    def _make_handler(self):
        parent = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, fmt: str, *args: Any) -> None:
                return

            def _json(self, status: int, data: dict[str, Any], headers: dict[str, str] | None = None) -> None:
                raw = json.dumps(to_json_value(data)).encode("utf-8")
                self.send_response(status)
                self.send_header("Content-Type", "application/json")
                for name, value in (headers or {}).items():
                    self.send_header(name, value)
                self.send_header("Content-Length", str(len(raw)))
                self.end_headers()
                self.wfile.write(raw)

            def _internal_error(self) -> None:
                """Unexpected failures (a store outage, a bug) are logged; their text never reaches the client."""
                _log.exception("%s %s failed", self.command, self.path.split("?", 1)[0])
                self._json(500, {"error": "Internal server error."})

            def _admin_ok(self) -> bool:
                token = parent.admin_token
                return bool(token) and hmac.compare_digest(
                    (self.headers.get("Authorization") or "").encode("utf-8"), f"Bearer {token}".encode("utf-8"))

            def _handle_internal_deliver(self, raw: bytes) -> None:
                if parent.cluster_secret is None:
                    self._json(403, {"error": "Internal delivery endpoint is disabled; configure cluster_secret to enable /internal/deliver."})
                    return
                supplied = (self.headers.get("X-AutoOrg-Cluster-Secret") or "").encode("utf-8")
                if not hmac.compare_digest(supplied, parent.cluster_secret.encode("utf-8")):
                    self._json(403, {"error": "Forbidden: invalid or missing X-AutoOrg-Cluster-Secret."})
                    return
                try:
                    body = json.loads(raw.decode("utf-8"))
                except Exception:
                    self._json(400, {"error": "Malformed JSON body"})
                    return
                if not isinstance(body, dict):
                    self._json(400, {"error": "Expected JSON object body"})
                    return
                for req_key in ("envelopeId", "correlationId", "sender", "target", "msgType"):
                    if not isinstance(body.get(req_key), str) or not body[req_key]:
                        self._json(400, {"error": f"Missing required field '{req_key}'."})
                        return
                payload = body.get("payload")
                if payload is None:
                    payload = {}
                elif not isinstance(payload, dict):
                    self._json(400, {"error": "Field 'payload' must be a JSON object."})
                    return
                target_err = validate_external_ingress_target(parent.engine.ir, body["target"])
                if target_err is not None:
                    self._json(404, {"error": target_err})
                    return
                fwd = {
                    "envelope_id": body["envelopeId"],
                    "correlation_id": body["correlationId"],
                    "sender": body["sender"],
                    "target": body["target"],
                    "msg_type": body["msgType"],
                    "payload": payload,
                    "root_envelope_id": body.get("rootEnvelopeId") or body.get("inboxRootEnvelopeId"),
                    "receiver_commit_only": bool(body.get("receiverCommitOnly", False)),
                    "ingress_root": bool(body.get("ingressRoot", False)),
                    "await_cascade": bool(body.get("awaitCascade", False)),
                    "inbox_root": bool(body.get("inboxRoot", False)),
                    "inbox_root_envelope_id": body.get("inboxRootEnvelopeId") or body.get("rootEnvelopeId"),
                    "stash_replay": bool(body.get("stashReplay", False)),
                }
                try:
                    outcome = parent.engine.deliver_forwarded(fwd, inbox=parent.inbox)
                except IngressBackpressureError as exc:
                    self._json(429, {"ok": False, "code": exc.code, "error": str(exc)},
                               {"Retry-After": str(exc.retry_after_sec)})
                    return
                except (OrgAclDeniedError, PermissionError, RuntimeError) as exc:
                    self._json(422, {"ok": False, "error": str(exc)})
                    return
                except OrgValueTypeError as exc:
                    self._json(400, {"ok": False, "error": str(exc)})
                    return
                headers = {"X-AutoOrg-Executed-Pod": parent.pod_id}
                if outcome is not None:
                    headers["X-AutoOrg-Outcome"] = outcome
                self._json(200, {"status": "delivered", "outcome": outcome, "executedPod": parent.pod_id}, headers)

            def _inbox_submit(self, inbox: IngressInbox, env: OrgEnvelope, raw: bytes, explicit_id: bool) -> None:
                corr = env.correlation_id
                if inbox.options.require_idempotency_key and not explicit_id:
                    self._json(400, {"ok": False, "code": "idempotency_key_required",
                                     "error": "An envelopeId or Idempotency-Key is required.", "correlationId": corr})
                    return
                route_err = validate_external_route(parent.engine.ir, env.target, env.sender, env.msg_type)
                if route_err is not None:
                    self._json(422, {"ok": False, "error": route_err, "correlationId": corr})
                    return
                # Like .NET `OrgHttpIngressHost`: answer `202` + receipt unless the client asks to wait (`Prefer: wait=N`).
                respond_async, prefer_wait = inbox.options.parse_prefer(self.headers.get("Prefer"))
                wait = min(prefer_wait, inbox.options.max_prefer_wait_sec) if prefer_wait is not None else 0.0
                applied = (f"{'respond-async, ' if respond_async else ''}wait={format_seconds(wait)}" if prefer_wait is not None
                           else "respond-async" if respond_async else None)
                try:
                    admitted = inbox.admit(IngressSubmission(
                        env, sha256_hex(raw), inbox.pod_id, "hmac" if parent.ingress_hmac_secret else "none",
                        "async" if wait == 0 else "sync", self.headers.get("traceparent")))
                except IngressRejectedError as exc:
                    headers = {"Retry-After": str(exc.retry_after_sec)} if exc.retry_after_sec is not None else {}
                    self._json(exc.status_code, {"ok": False, "code": exc.code, "error": str(exc), "correlationId": corr}, headers)
                    return
                headers = {"X-AutoOrg-Ingress-Pod": inbox.pod_id}
                if applied is not None:
                    headers["Preference-Applied"] = applied
                if admitted.duplicate:
                    headers["X-AutoOrg-Idempotent-Replay"] = "true"
                entry = admitted.entry
                if not InboxStatus.is_terminal(entry.status) and wait != 0:
                    entry = inbox.wait_for_terminal(entry.envelope_id, wait) or entry
                self._inbox_entry_response(inbox, entry, admitted.receipt_id, headers)

            def _inbox_entry_response(self, inbox: IngressInbox, entry: Any, receipt_id: str, headers: dict[str, str]) -> None:
                common = {"correlationId": entry.envelope.correlation_id, "envelopeId": entry.envelope_id}
                if InboxStatus.is_terminal(entry.status):
                    status = IngressInbox.terminal_status_code(entry)
                    if status == 200:
                        outputs = [{"sender": o.sender, "msgType": o.msg_type, "payload": o.payload} for o in inbox.outputs_for(entry)]
                        body = {"ok": True, **common, "ingressPod": inbox.pod_id, "externalOutputs": outputs, "receiptId": receipt_id,
                                "status": entry.status, "outcome": entry.outcome}
                    else:
                        body = {"ok": False, "code": entry.outcome or entry.status,
                                "error": IngressInbox.public_error(entry) or f"The message ended {entry.status}.", **common,
                                "receiptId": receipt_id, "status": entry.status, "outcome": entry.outcome}
                    self._json(status, body, headers)
                    return
                position = inbox.store.lane_position(inbox.scope, entry.envelope_id)
                headers = {**headers, "Location": f"/inbox/{receipt_id}", "Retry-After": str(inbox.receipt_retry_after_sec(position))}
                self._json(202, {"ok": True, "accepted": True, "receiptId": receipt_id, "status": entry.status, **common,
                                 "lanePosition": position}, headers)

            def _inbox_receipt(self, inbox: IngressInbox, request_path: str) -> None:
                secret = parent.ingress_hmac_secret
                if secret and not self._admin_ok() and not SignedApprovalVerifier.verify_ingress_signature(
                        secret, "GET", request_path, self.headers.get("X-Sender") or "External", self.headers.get("X-Correlation-Id"),
                        self.headers.get("X-Idempotency-Key"), self.headers.get("X-AutoOrg-Timestamp"), b"",
                        self.headers.get("X-AutoOrg-Signature"), parent.ingress_max_skew_sec):
                    self._json(401, {"ok": False, "error": "A signed request or the read credential is required to read receipts."})
                    return
                receipt_id = unquote(request_path.rstrip("/")[len("/inbox/"):])
                entry = inbox.find_by_receipt(receipt_id)
                if entry is None:
                    self._json(404, {"ok": False, "error": "Unknown or expired receipt."})
                    return
                headers: dict[str, str] = {}
                _, wait = inbox.options.parse_prefer(self.headers.get("Prefer"))
                if wait is not None and not InboxStatus.is_terminal(entry.status):
                    capped = min(wait, inbox.options.max_prefer_wait_sec)
                    entry = inbox.wait_for_terminal(entry.envelope_id, capped) or entry
                    headers["Preference-Applied"] = f"wait={format_seconds(capped)}"
                body = inbox.receipt(entry, receipt_id)
                if not InboxStatus.is_terminal(entry.status):
                    headers["Retry-After"] = str(inbox.receipt_retry_after_sec(body["lanePosition"]))
                self._json(200, body, headers)

            def _inbox_admin(self, inbox: IngressInbox, method: str, path: str, query: dict[str, list[str]]) -> bool:
                """Admin endpoints; False when `path` is not one of them."""
                tail = path[len("/inbox"):].strip("/")
                parts = tail.split("/") if tail else []
                if method == "GET" and parts in ([], ["stats"]):
                    pass
                elif method == "POST" and len(parts) == 2 and parts[1] in ("requeue", "cancel"):
                    pass
                elif method == "DELETE" and len(parts) == 1:
                    pass
                else:
                    return False
                if not self._admin_ok():
                    self._json(401, {"ok": False, "error": parent.ADMIN_UNAUTHORIZED})
                    return True
                if method == "GET" and not parts:
                    status = (query.get("status") or [None])[0]
                    if status is not None and status not in InboxStatus.ALL:
                        self._json(400, {"ok": False, "error": f"Unknown status '{status}'. Expected one of: {', '.join(InboxStatus.ALL)}."})
                        return True
                    raw_limit = (query.get("limit") or [""])[0]
                    limit = min(500, max(1, int(raw_limit))) if raw_limit.isdigit() else 100
                    page = inbox.store.list_entries(inbox.scope, status, (query.get("cursor") or [None])[0], limit)
                    self._json(200, {"scope": inbox.scope, "entries": [{
                        "envelopeId": e.envelope_id, "correlationId": e.envelope.correlation_id, "target": e.envelope.target,
                        "msgType": e.envelope.msg_type, "sender": e.envelope.sender, "lane": e.lane_key, "laneSeq": e.lane_seq,
                        "status": e.status, "outcome": e.outcome, "attempts": e.attempts, "lastError": e.last_error,
                        "admittedAt": format_timestamp(e.admission.admitted_at_ms),
                        "nextAttemptAt": format_timestamp(e.next_attempt_at_ms) if e.next_attempt_at_ms is not None else None,
                    } for e in page.entries], "nextCursor": page.next_cursor})
                    return True
                if method == "GET":
                    s = inbox.dispatcher.refresh_stats()
                    self._json(200, {"scope": inbox.scope, "depth": s.depth, "oldestAgeSec": s.oldest_age_sec, "handedOff": s.handed_off,
                                     "dead": s.dead, "topLanes": [{"lane": k, "depth": d} for k, d in s.top_lanes], "lanes": s.lanes,
                                     "dispatcherRunning": inbox.dispatcher.running, "dispatching": inbox.dispatcher.dispatching,
                                     "cascading": inbox.dispatcher.cascading, "capabilities": inbox.store.capabilities})
                    return True
                envelope_id = unquote(parts[0])
                if method == "DELETE":
                    changed, result, error = inbox.store.delete(inbox.scope, envelope_id), {"deleted": True}, \
                        "Only completed, failed, dead, or cancelled entries can be deleted."
                elif parts[1] == "requeue":
                    changed, result, error = inbox.store.requeue(inbox.scope, envelope_id), {"status": InboxStatus.QUEUED}, \
                        "Only dead entries can be requeued."
                else:
                    changed, result, error = inbox.store.cancel(inbox.scope, envelope_id, inbox.options.dedup_retention_sec), \
                        {"status": InboxStatus.CANCELLED}, "Only queued entries can be cancelled."
                if changed:
                    inbox.notify_changed(envelope_id)
                    inbox.dispatcher.signal()
                    self._json(200, {"ok": True, "envelopeId": envelope_id, **result})
                    return True
                entry = inbox.store.get(inbox.scope, envelope_id)
                if entry is None:
                    self._json(404, {"ok": False, "error": f"Unknown inbox entry '{envelope_id}'."})
                else:
                    self._json(409, {"ok": False, "code": "invalid_status", "status": entry.status, "error": error})
                return True

            def _backpressure(self, exc: IngressBackpressureError, corr_id: str) -> None:
                raw = json.dumps({"ok": False, "code": exc.code, "error": str(exc), "correlationId": corr_id}).encode("utf-8")
                self.send_response(429)
                self.send_header("Content-Type", "application/json")
                self.send_header("Retry-After", str(exc.retry_after_sec))
                self.send_header("Content-Length", str(len(raw)))
                self.end_headers()
                self.wfile.write(raw)

            def _read_bounded_body(self) -> tuple[bytes | None, int | None]:
                raw_len = self.headers.get("Content-Length", "0")
                try:
                    length = int(raw_len)
                except ValueError:
                    return None, 400
                if length < 0:
                    return None, 400
                if length > MAX_BODY_BYTES:
                    return None, 413
                return self.rfile.read(length), None

            def _outbox_admin(self, method: str, path: str) -> bool:
                if path != "/outbox/dead" and not path.startswith("/outbox/dead/"):
                    return False
                tail = path[len("/outbox/dead"):].strip("/")
                parts = [unquote(p) for p in tail.split("/")] if tail else []
                if method == "GET" and not parts:
                    pass
                elif method == "POST" and len(parts) == 2 and parts[1] == "requeue":
                    pass
                elif method == "DELETE" and len(parts) == 1:
                    pass
                else:
                    return False
                if not self._admin_ok():
                    self._json(401, {"ok": False, "error": parent.ADMIN_UNAUTHORIZED})
                    return True
                if method == "GET":
                    self._json(200, {"batches": parent.engine.list_dead_outbox_batches()})
                    return True
                batch_id = parts[0]
                if method == "POST":
                    changed, found, actor_name, key = parent.engine.requeue_dead_outbox_batch(batch_id)
                    if not found:
                        self._json(404, {"ok": False, "error": f"Unknown outbox batch '{batch_id}'."})
                    elif not changed:
                        self._json(409, {"ok": False, "code": "invalid_status", "error": "Only dead batches can be requeued."})
                    else:
                        self._json(200, {"ok": True, "actorName": actor_name, "key": key, "batchId": batch_id, "status": "pending"})
                    return True
                changed, found, actor_name, key = parent.engine.discard_dead_outbox_batch(batch_id)
                if not found:
                    self._json(404, {"ok": False, "error": f"Unknown outbox batch '{batch_id}'."})
                elif not changed:
                    self._json(409, {"ok": False, "code": "invalid_status", "error": "Only dead batches can be discarded."})
                else:
                    self._json(200, {"ok": True, "actorName": actor_name, "key": key, "batchId": batch_id, "discarded": True})
                return True

            def do_GET(self) -> None:
                try:
                    request_path, _, query = self.path.partition("?")
                    path = request_path.rstrip("/")
                    inbox = parent.inbox
                    if path == "/health":
                        body = {"ok": True, "org": parent.engine.bundle.get("orgName"), "law_sha256": parent.engine.bundle.get("lawSha256")}
                        if inbox is not None:
                            body["ingress"] = {"inbox": inbox.health()}
                        self._json(200, body)
                    elif path == "/approvals/pending":
                        with parent._lock:
                            self._json(200, {"pending": list(parent._pending.values())})
                    elif self._outbox_admin("GET", path):
                        return
                    elif inbox is not None and (path == "/inbox" or path.startswith("/inbox/")):
                        if not self._inbox_admin(inbox, "GET", path, parse_qs(query)):
                            self._inbox_receipt(inbox, request_path)
                    else:
                        self._json(404, {"error": "not_found"})
                except Exception:
                    self._internal_error()

            def do_DELETE(self) -> None:
                try:
                    path = self.path.split("?", 1)[0].rstrip("/")
                    if self._outbox_admin("DELETE", path):
                        return
                    if parent.inbox is None or not path.startswith("/inbox/") or not self._inbox_admin(parent.inbox, "DELETE", path, {}):
                        self._json(404, {"error": "not_found"})
                except Exception:
                    self._internal_error()

            def do_POST(self) -> None:
                try:
                    request_path = self.path.split("?", 1)[0]
                    path = request_path.rstrip("/")
                    raw, err_status = self._read_bounded_body()
                    if err_status is not None or raw is None:
                        self._json(err_status or 400, {"error": "Invalid or oversized request body"})
                        return

                    if path == "/internal/deliver":
                        self._handle_internal_deliver(raw)
                        return

                    if self._outbox_admin("POST", path):
                        return
                    if parent.inbox is not None and path.startswith("/inbox/") and self._inbox_admin(parent.inbox, "POST", path, {}):
                        return

                    if path.startswith("/approvals/") and path.endswith("/decide"):
                        if parent.approval_verifier is None:
                            self._json(403, {"error": "Approval verifier is not configured; refusing unauthenticated approval."})
                            return
                        inner = path[len("/approvals/"):-len("/decide")]
                        if not inner or "/" in inner:
                            self._json(400, {"error": "Expected /approvals/{correlationId|requestId}/decide"})
                            return
                        path_id = unquote(inner)
                        try:
                            decision = json.loads(raw.decode("utf-8"))
                        except Exception:
                            self._json(400, {"error": "Malformed JSON body"})
                            return
                        if not isinstance(decision, dict):
                            self._json(400, {"error": "Decision body must be a JSON object"})
                            return
                        corr_id = _decision_str(decision, "correlationId", "correlation_id")
                        request_id = _decision_str(decision, "requestId", "request_id")
                        if path_id != corr_id and path_id != request_id:
                            self._json(400, {"error": "URL id does not match body correlationId or requestId"})
                            return

                        ok, err = parent.approval_verifier.verify(decision)
                        if not ok:
                            self._json(403, {"error": err})
                            return

                        with parent._lock:
                            if request_id not in parent._pending and not any(
                                r.get("correlation_id") == corr_id for r in parent._pending.values()
                            ):
                                self._json(409, {"error": f"No pending approval for '{request_id or corr_id}'"})
                                return
                            gate_id, err, conflict = select_pending_gate(parent._pending, decision)
                            if gate_id is None:
                                self._json(409 if conflict else 403, {"error": err})
                                return
                            ok, err = parent.approval_verifier.try_consume(decision)
                            if not ok:
                                self._json(409, {"error": err})
                                return
                            gate = parent._pending.pop(gate_id)

                        match = {"actor": gate["actor"], "role": gate["role"], "bound_hash": gate["bound_hash"],
                                 "key": gate.get("key")}
                        if gate.get("request_id"):
                            match["request_id"] = gate["request_id"]
                        try:
                            next_res = parent.engine.resume_approval(corr_id, {
                                "approved": bool(decision.get("approved")),
                                "principal": _decision_str(decision, "principalId", "principal_id") or "human",
                                "reason": str(decision.get("reason") or ""),
                            }, match=match)
                        except LookupError as exc:
                            self._json(409, {"error": str(exc)})
                            return
                        parent._register_interrupt_if_any(corr_id, next_res)
                        self._json(200, {"accepted": True, "correlationId": corr_id})
                        return

                    if path.startswith("/ingress/"):
                        parts = [p for p in path[len("/ingress/"):].split("/") if p]
                        if len(parts) != 2:
                            self._json(400, {"error": "Expected /ingress/{actor}/{msgType}"})
                            return
                        actor, msg_type = unquote(parts[0]), unquote(parts[1])
                        sender = self.headers.get("X-Sender") or "External"
                        env_id = self.headers.get("X-Idempotency-Key") or self.headers.get("Idempotency-Key")
                        header_corr_id = self.headers.get("X-Correlation-Id")
                        ts = self.headers.get("X-AutoOrg-Timestamp")

                        spoof_err = validate_external_ingress(parent.engine.ir, sender, msg_type)
                        if spoof_err is not None:
                            self._json(403, {"error": spoof_err})
                            return
                        if parent._allowed_senders is not None and sender not in parent._allowed_senders:
                            self._json(403, {"error": f"External sender '{sender}' is not allow-listed for ingress."})
                            return

                        if parent.ingress_hmac_secret and not SignedApprovalVerifier.verify_ingress_signature(
                            parent.ingress_hmac_secret, "POST", request_path, sender, header_corr_id, env_id, ts, raw,
                            self.headers.get("X-AutoOrg-Signature"), parent.ingress_max_skew_sec,
                        ):
                            self._json(401, {"error": "Invalid webhook signature"})
                            return

                        target_err = validate_external_ingress_target(parent.engine.ir, actor)
                        if target_err is not None:
                            self._json(404, {"ok": False, "error": target_err})
                            return
                        if not env_id and parent.ingress_hmac_secret:
                            env_id = derive_ingress_envelope_id(
                                parent.engine.bundle.get("orgName") or parent.engine.ir.get("name") or "",
                                "POST", request_path, sender, header_corr_id, ts or "", raw,
                            )

                        try:
                            payload = json.loads(raw.decode("utf-8"))
                        except Exception:
                            self._json(400, {"error": "Malformed JSON body"})
                            return
                        if not isinstance(payload, dict):
                            self._json(400, {"error": "Payload must be a JSON object"})
                            return

                        corr_id = header_corr_id or uuid.uuid4().hex[:12]
                        if parent.inbox is not None:
                            explicit_id = bool(self.headers.get("X-Idempotency-Key") or self.headers.get("Idempotency-Key"))
                            env = OrgEnvelope(env_id or "env_" + uuid.uuid4().hex[:12], corr_id, sender, actor, msg_type, payload)
                            self._inbox_submit(parent.inbox, env, raw, explicit_id)
                            return
                        try:
                            with parent.ingress_admission.admit():
                                res = parent.engine.submit_external(corr_id, sender, actor, msg_type, payload,
                                                                    envelope_id=env_id, ingress_root=True)
                        except IngressBackpressureError as exc:
                            self._backpressure(exc, corr_id)
                            return
                        parent._register_interrupt_if_any(corr_id, res)
                        self._json(202, {"accepted": True, "correlationId": corr_id, "actor": actor, "msgType": msg_type})
                        return

                    self._json(404, {"error": "not_found"})
                except OrgAclDeniedError as exc:
                    self._json(403, {"error": str(exc)})
                except OrgValueTypeError as exc:
                    # A payload its declared types can't hold (e.g. an Int beyond int32) is the client's error.
                    self._json(400, {"error": str(exc), "code": "invalid_payload"})
                except Exception:
                    self._internal_error()

        return Handler
