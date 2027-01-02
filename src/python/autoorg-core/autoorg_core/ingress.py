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
import ipaddress
import json
import logging
import re
import threading
import time
from typing import Any, Callable
from urllib.parse import parse_qs, quote, unquote
from urllib.request import Request
import uuid

from .outbox_retry import BatchChange, FailureKind, kind_of
from .actor_store import identity_digest
from .bindings import IngressBindingEntry, OrgBindingsConfig
from .budget import ToolBudgetExceededError
from .cluster import ForwardedToolBudgetExceededError
from .ingress_admission import IngressAdmissionController, IngressBackpressureError
from .ingress_inbox import (
    IngressInbox, IngressRejectedError, IngressSubmission, InboxOutcome, InboxStatus, acquire_shared_inbox,
    format_seconds, format_timestamp, release_shared_inbox, sha256_hex, validate_external_route,
)
from .kernel import (
    REMINDER_SENDER,
    ROLE_TASK_TIMEOUT_SENDER,
    TIMER_SENDER,
    OrgAclDeniedError,
    OrgEnvelope,
    reminder_msg_type,
    role_task_timeout_msg_type,
    timer_msg_type,
)
from .outbound_http import open_no_redirect
from .role_tasks import compute_response_sha256, validate_role_task_response
from email import policy as email_policy
from email.parser import BytesParser
from .file_store import (
    FileStoreError,
    InMemoryFileStore,
    compute_sha256_hex,
    is_file_list_type,
    normalize_media_type,
    sanitize_filename,
)
from .value_types import OrgValueTypeError, to_json_value

MAX_BODY_BYTES = 1024 * 1024  # 1 MiB
_log = logging.getLogger(__name__)


def _encode_length_prefixed(*fields: str) -> str:
    return ";".join(f"{len(f.encode('utf-8'))}:{f}" for f in fields)


def _is_loopback_host(host: str | None) -> bool:
    if not host or not host.strip():
        return False
    value = host.strip()
    if value.lower() == "localhost":
        return True
    if value.startswith("[") and value.endswith("]"):
        value = value[1:-1]
    try:
        return ipaddress.ip_address(value).is_loopback
    except ValueError:
        return False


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
    submit a reserved timer/reminder/timeout envelope, a declared `task`, or impersonate an internal principal."""
    if sender in (TIMER_SENDER, REMINDER_SENDER, ROLE_TASK_TIMEOUT_SENDER) or (
        msg_type is not None
        and msg_type.startswith((timer_msg_type(""), reminder_msg_type(""), role_task_timeout_msg_type("")))
    ):
        return "Reserved internal timer/reminder/timeout envelopes cannot be submitted via external ingress."
    rt_names = {rt["name"] for rt in (ir.get("roleTasks") or [])}
    if msg_type and msg_type in rt_names:
        return f"Role task '{msg_type}' cannot be submitted via external ingress; use the signed role-tasks endpoint."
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


ROLE_TASK_DOMAIN = "autoorg.role_task.v1"
_MAX_CONSUMED_ENTRIES = 100_000


def role_task_gate_id(req: dict[str, Any]) -> str:
    """Stable gate identity matching .NET `RoleTaskRequest.GateId`."""
    tid = req.get("task_id") or req.get("taskId") or req.get("request_id") or req.get("requestId")
    if tid:
        return str(tid)
    return "rt_" + identity_digest(
        "autoorg.role_task.gate.v1",
        str(req.get("correlation_id") or ""),
        str(req.get("actor") or req.get("actor_name") or ""),
        str(req.get("key") or req.get("actor_key") or "__singleton__"),
        str(req.get("role") or req.get("role_name") or ""),
        str(req.get("task") or req.get("task_name") or req.get("taskName") or ""),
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


class SignedRoleTaskVerifier:
    def __init__(
        self,
        org_name: str,
        hmac_secret: str,
        role_principals: dict[str, list[str]] | None = None,
        clock: Callable[[], float] | None = None,
    ) -> None:
        """Gate-bound role task response verifier matching .NET `SignedRoleTaskVerifier` bit-for-bit:
        signs `("autoorg.role_task.v1", org, correlation, actor, actorKey, role, taskName, boundHash,
        taskId, principal, responseSha256, expiresAtUnix)`."""
        if not hmac_secret:
            raise ValueError("hmac_secret must not be empty")
        self.org_name = org_name
        self._secret = hmac_secret.encode("utf-8")
        self._clock = clock or time.time
        self._consumed: dict[str, tuple[str, float]] = {}
        self._consumed_lock = threading.Lock()
        self._enforce_role_policy = role_principals is not None
        self._role_principals = {
            r: [p.lower() for p in ps] for r, ps in (role_principals or {}).items()
        }

    def sign(
        self,
        correlation_id: str,
        actor_name: str,
        actor_key: str,
        role_name: str,
        task_name: str,
        bound_hash: str,
        task_id: str,
        principal_id: str,
        response_sha256: str,
        expires_at_unix: int,
    ) -> str:
        canonical = _encode_length_prefixed(
            ROLE_TASK_DOMAIN,
            self.org_name,
            correlation_id,
            actor_name,
            actor_key,
            role_name,
            task_name,
            bound_hash,
            task_id,
            principal_id,
            response_sha256,
            str(int(expires_at_unix)),
        )
        return hmac.new(self._secret, canonical.encode("utf-8"), hashlib.sha256).hexdigest()

    @staticmethod
    def _signature_id(decision: dict[str, Any]) -> str:
        return _decision_str(decision, "signatureHex", "signature_hex").strip().lower()

    def try_consume(self, decision: dict[str, Any]) -> tuple[bool, str]:
        now = self._clock()
        expires_at = _decision_expires_at(decision)
        retain_until = float(expires_at) if expires_at is not None else now + 3600.0
        sig = self._signature_id(decision)
        holder = _decision_str(decision, "taskId", "task_id") or uuid.uuid4().hex
        with self._consumed_lock:
            existing = self._consumed.get(sig)
            if existing is not None and existing[1] > now:
                return False, "Role task response signature was already used."
            if len(self._consumed) >= _MAX_CONSUMED_ENTRIES:
                for stale in [k for k, (_, u) in self._consumed.items() if u <= now]:
                    del self._consumed[stale]
                if len(self._consumed) >= _MAX_CONSUMED_ENTRIES:
                    del self._consumed[min(self._consumed, key=lambda k: self._consumed[k][1])]
            self._consumed[sig] = (holder, retain_until)
        return True, ""

    def is_consumed(self, decision: dict[str, Any]) -> bool:
        with self._consumed_lock:
            existing = self._consumed.get(self._signature_id(decision))
            return existing is not None and existing[1] > self._clock()

    def verify(self, decision: dict[str, Any]) -> tuple[bool, str]:
        corr_id = _decision_str(decision, "correlationId", "correlation_id")
        actor = _decision_str(decision, "actorName", "actor_name")
        actor_key = _decision_str(decision, "actorKey", "actor_key")
        role = _decision_str(decision, "roleName", "role_name")
        task_name = _decision_str(decision, "taskName", "task_name")
        bhash = _decision_str(decision, "boundHash", "bound_hash")
        task_id = _decision_str(decision, "taskId", "task_id")
        principal = _decision_str(decision, "principalId", "principal_id", "principal")
        resp_sha = _decision_str(decision, "responseSha256", "response_sha256")
        provided = self._signature_id(decision)
        expires_at = _decision_expires_at(decision)
        if not all([corr_id.strip(), actor.strip(), actor_key.strip(), role.strip(), task_name.strip(), task_id.strip(), principal.strip(), resp_sha.strip(), provided]) or expires_at is None:
            return False, "Missing required signed role task response fields."

        if self._enforce_role_policy:
            allowed = self._role_principals.get(role) or []
            if not allowed or not any(_matches_principal(pat, principal) for pat in allowed):
                return False, f"Principal '{principal}' is not authorized for role '{role}'."

        if int(self._clock()) > expires_at:
            return False, "Role task response signature has expired."

        expected = self.sign(corr_id, actor, actor_key, role, task_name, bhash, task_id, principal, resp_sha, expires_at)
        if not hmac.compare_digest(expected, provided):
            return False, "Cryptographic role task response signature verification failed."
        return True, ""

    @staticmethod
    def compute_webhook_signature(secret: str, raw_body: bytes) -> str:
        return "sha256=" + hmac.new(secret.encode("utf-8"), raw_body, hashlib.sha256).hexdigest()

    @staticmethod
    def verify_webhook_signature(secret: str, raw_body: bytes, header_value: str | None) -> bool:
        if not header_value:
            return False
        expected = SignedRoleTaskVerifier.compute_webhook_signature(secret, raw_body)
        return hmac.compare_digest(expected, header_value.strip().lower())

    @staticmethod
    def compute_multipart_signing_body(
        raw_envelope_json: bytes | str,
        attachments: list[tuple[str, str, str, int, str]],
    ) -> bytes:
        """Canonical signing and deduplication body for multipart/form-data ingress (matches .NET bit-for-bit)."""
        env_text = raw_envelope_json.decode("utf-8") if isinstance(raw_envelope_json, (bytes, bytearray)) else str(raw_envelope_json)
        if not attachments:
            return env_text.encode("utf-8")
        parts: list[str] = ["autoorg.multipart_ingress.v1", env_text]
        for field_name, filename, media_type, size_bytes, digest in attachments:
            parts.append(
                _encode_length_prefixed(
                    field_name,
                    sanitize_filename(filename),
                    normalize_media_type(media_type),
                    str(int(size_bytes)),
                    digest.lower(),
                )
            )
        return _encode_length_prefixed(*parts).encode("utf-8")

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
        return SignedRoleTaskVerifier.compute_webhook_signature(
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
        return SignedRoleTaskVerifier.ingress_signature_error(
            secret, method, path, sender, correlation_id, idempotency_key, timestamp, raw_body, header_value, max_skew_seconds
        ) is None

    @staticmethod
    def ingress_signature_error(
        secret: str, method: str, path: str, sender: str, correlation_id: str | None,
        idempotency_key: str | None, timestamp: str | None, raw_body: bytes, header_value: str | None,
        max_skew_seconds: int = 300,
    ) -> str | None:
        if not header_value or not header_value.strip():
            return "INVALID_SIGNATURE"
        if not timestamp or not timestamp.strip():
            return "TIMESTAMP_REQUIRED"
        if not _UNIX_SECONDS_RE.fullmatch(timestamp):
            return "INVALID_TIMESTAMP"
        if abs(int(time.time()) - int(timestamp)) > max_skew_seconds:
            return "TIMESTAMP_EXPIRED"
        expected = SignedRoleTaskVerifier.compute_ingress_signature(
            secret, method, path, sender, correlation_id, idempotency_key, timestamp, raw_body
        )
        return None if hmac.compare_digest(expected, header_value.strip().lower()) else "INVALID_SIGNATURE"


def format_role_task_card(req: dict[str, Any], card_format: str = "generic") -> dict[str, Any]:
    """Build a generic JSON, Slack Block Kit, or Microsoft Teams Adaptive Card role task payload matching `.NET`."""
    fmt = (card_format or "generic").strip().lower()
    role = str(req.get("role") or req.get("role_name") or "")
    task = str(req.get("task") or req.get("task_name") or req.get("taskName") or "")
    actor = str(req.get("actor") or req.get("actor_name") or "")
    corr = str(req.get("correlation_id") or "")
    bhash = str(req.get("bound_hash") or "")
    actor_key = str(req.get("key") or req.get("actor_key") or "__singleton__")
    schema = req.get("schema") or {}
    prompt = str(schema.get("prompt") or task)
    task_id = role_task_gate_id(req)
    if fmt == "slack":
        return {
            "text": f"Role task {task} assigned to {role} for {actor}[{actor_key}]: {prompt}",
            "task_id": task_id,
            "blocks": [
                {
                    "type": "section",
                    "text": {
                        "type": "mrkdwn",
                        "text": f"*auto-org Role Task: `{task}`*\n{prompt}\nRole: `{role}` | Actor: `{actor}[{actor_key}]` | Correlation: `{corr}` | Task: `{task_id}`",
                    },
                }
            ],
        }
    if fmt == "teams":
        body: list[dict[str, Any]] = [
            {"type": "TextBlock", "text": f"auto-org Role Task: {task} ({role})", "weight": "Bolder"},
            {"type": "TextBlock", "text": prompt, "wrap": True},
            {"type": "TextBlock", "text": f"Actor: {actor}[{actor_key}] | Correlation: {corr} | Task: {task_id}", "isSubtle": True},
        ]
        for rf in schema.get("responseFields") or []:
            opts = rf.get("options")
            if opts:
                body.append({"type": "Input.ChoiceSet", "id": rf["name"], "label": rf["name"], "isRequired": not rf.get("optional"),
                             "choices": [{"title": o, "value": o} for o in opts]})
            elif rf.get("type") == "Bool":
                body.append({"type": "Input.ChoiceSet", "id": rf["name"], "label": rf["name"], "isRequired": not rf.get("optional"),
                             "choices": [{"title": "Yes / Approve", "value": "true"}, {"title": "No / Reject", "value": "false"}]})
            elif rf.get("type") in ("Int", "Float"):
                body.append({"type": "Input.Number", "id": rf["name"], "label": rf["name"], "isRequired": not rf.get("optional")})
            else:
                body.append({"type": "Input.Text", "id": rf["name"], "label": rf["name"], "isMultiline": True, "isRequired": not rf.get("optional")})
        return {
            "type": "message",
            "attachments": [{"contentType": "application/vnd.microsoft.card.adaptive", "content": {"type": "AdaptiveCard", "version": "1.4", "body": body}}],
        }
    return {
        "event_type": "role_task_assigned",
        "task_id": task_id,
        "actor_key": actor_key,
        "correlation_id": corr,
        "actor": actor,
        "role": role,
        "task_name": task,
        "prompt": prompt,
        "bound_hash": bhash,
        "context": to_json_value(req.get("context_args") or req.get("context") or {}),
        "schema": schema,
    }


class WebhookRoleTaskBroker:
    """Async out-of-band role task broker matching `.NET` `WebhookRoleTaskBroker`."""

    def __init__(
        self,
        verifier: SignedRoleTaskVerifier,
        notify_webhook_url: str | None = None,
        card_format: str = "generic",
        timeout_sec: float = 1800.0,
        ir: dict[str, Any] | None = None,
    ) -> None:
        self._verifier = verifier
        self._notify_url = notify_webhook_url
        self._card_format = card_format
        self._timeout_sec = timeout_sec
        self._ir = ir
        self._lock = threading.Lock()
        self._pending: dict[str, tuple[dict[str, Any], threading.Event, dict[str, Any]]] = {}
        self._announced: dict[str, threading.Event] = {}

    def list_pending(self) -> list[dict[str, Any]]:
        with self._lock:
            return [dict(req) for gate_id, (req, ev, _) in self._pending.items() if self._announced.get(gate_id) is ev]

    def __call__(self, req: dict[str, Any]) -> dict[str, Any]:
        return self.assign_role_task(req)

    def assign_role_task(self, req: dict[str, Any]) -> dict[str, Any]:
        gate_id = role_task_gate_id(req)
        ev = threading.Event()
        result_box: dict[str, Any] = {}
        with self._lock:
            existing = self._pending.get(gate_id)
            if existing is None:
                self._pending[gate_id] = (dict(req), ev, result_box)
        if existing is not None:
            _, ev, result_box = existing
            ev.wait(timeout=self._timeout_sec)
            return result_box.get("response") or {"timed_out": True, "principal": "sla-timeout", "response": {}, "reason": "SLA timeout expired"}

        try:
            if self._notify_url:
                card = format_role_task_card(req, self._card_format)
                raw = json.dumps(card).encode("utf-8")
                r = Request(self._notify_url, data=raw, headers={"Content-Type": "application/json"}, method="POST")
                with open_no_redirect(r, timeout=15):
                    pass
            with self._lock:
                self._announced[gate_id] = ev

            signaled = ev.wait(timeout=self._timeout_sec)
            if not signaled or "response" not in result_box:
                return {"timed_out": True, "principal": "sla-timeout", "response": {}, "reason": "SLA timeout expired"}
            return result_box["response"]
        finally:
            with self._lock:
                if self._announced.get(gate_id) is ev:
                    self._announced.pop(gate_id, None)
                if self._pending.get(gate_id, (None, None))[1] is ev:
                    self._pending.pop(gate_id, None)

    def submit_signed_response(self, submission: dict[str, Any]) -> tuple[bool, str]:
        ok, err, _ = self.try_submit_signed_response(submission)
        return ok, err

    def try_submit_signed_response(self, submission: dict[str, Any]) -> tuple[bool, str, bool]:
        ok, err = self._verifier.verify(submission)
        if not ok:
            return False, err, False
        task_id = _decision_str(submission, "taskId", "task_id")
        with self._lock:
            entry = self._pending.get(task_id)
            if entry is None:
                return False, f"No pending role task '{task_id}'.", False
            req, ev, result_box = entry
            if not _matches_role_task_gate(req, submission):
                return False, "Submission correlation, actor, actor key, role, task name, or bound hash does not match pending role task.", False
            raw_resp = submission.get("response") if isinstance(submission.get("response"), dict) else {}
            if self._ir is None:
                return False, f"Role task schema for '{req.get('task')}' is unavailable; configure WebhookRoleTaskBroker with the active OrgIR.", False
            tdecl = next((t for t in (self._ir.get("roleTasks") or []) if t["name"] == req.get("task")), None)
            if tdecl is None:
                return False, f"Unknown task '{req.get('task')}'.", False
            vok, coerced, verr = validate_role_task_response(self._ir, tdecl, raw_resp)
            if not vok:
                return False, verr, False
            if compute_response_sha256(tdecl, coerced) != _decision_str(submission, "responseSha256", "response_sha256").lower():
                return False, "Response payload does not match signed responseSha256.", False
            validated = coerced
            ok, err = self._verifier.try_consume(submission)
            if not ok:
                return False, err, True
            self._pending.pop(task_id, None)
        result_box["response"] = {
            "timed_out": False,
            "response": validated,
            "principal": _decision_str(submission, "principalId", "principal_id", "principal"),
            "reason": str(submission.get("reason") or "signed-webhook-response"),
        }
        ev.set()
        return True, "", False


def _matches_role_task_gate(req: dict[str, Any], submission: dict[str, Any]) -> bool:
    return (
        str(req.get("correlation_id") or "") == _decision_str(submission, "correlationId", "correlation_id")
        and str(req.get("actor") or "") == _decision_str(submission, "actorName", "actor_name")
        and str(req.get("key") or "__singleton__") == _decision_str(submission, "actorKey", "actor_key")
        and str(req.get("role") or "") == _decision_str(submission, "roleName", "role_name")
        and str(req.get("task") or "") == _decision_str(submission, "taskName", "task_name")
        and str(req.get("bound_hash") or "") == _decision_str(submission, "boundHash", "bound_hash")
    )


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
            headers["X-AutoOrg-Signature"] = SignedRoleTaskVerifier.compute_webhook_signature(self.hmac_secret, raw)
        for attempt in range(1, self.max_retries + 1):
            try:
                req = Request(self.egress_url, data=raw, headers=headers, method="POST")
                with open_no_redirect(req, timeout=15) as resp:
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
      - `POST /ingress/{actor}/{msg_type}` (blocks internal principal/timer/reminder spoofing & reserved `task` responses; verifies timestamped canonical HMAC)
      - `GET  /approvals/pending`
      - `POST /approvals/{correlation_id}/decide` (fails closed without `approval_verifier`, handles multi-stage interrupts)

    The durable inbox is on by default (`[ingress] inbox = "auto"`; `inbox_binding` replaces the engine's `[ingress]`):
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
        role_task_verifier: SignedRoleTaskVerifier | None = None,
        notify_webhook_url: str | None = None,
        allowed_external_senders: list[str] | None = None,
        card_format: str = "generic",
        ingress_max_skew_sec: int = 300,
        inbox_store: Any = None,
        inbox_binding: IngressBindingEntry | None = None,
        admin_token: str | None = None,
        cluster_secret: str | None = None,
        pod_id: str | None = None,
    ) -> None:
        self.engine = engine
        self.ingress_hmac_secret = ingress_hmac_secret
        self.ingress_max_skew_sec = ingress_max_skew_sec
        self.role_task_verifier = role_task_verifier
        self.notify_webhook_url = notify_webhook_url
        self.card_format = card_format
        self.admin_token = admin_token
        self._is_loopback = _is_loopback_host(host)
        self.cluster_secret = cluster_secret.strip() if isinstance(cluster_secret, str) and cluster_secret.strip() else None
        self.pod_id = pod_id or f"{host}:{port}"
        self._allowed_senders = set(allowed_external_senders) if allowed_external_senders is not None else None
        self.ingress_admission: IngressAdmissionController = getattr(engine, "ingress_admission", None) or IngressAdmissionController(
            str((getattr(engine, "bundle", None) or {}).get("orgName") or ""))
        # Keyed by gate id (`approval_gate_id`): one correlation may park several gates.
        self._pending: dict[str, dict[str, Any]] = {}
        self._lock = threading.Lock()
        self._shared_inbox = False
        self.inbox: IngressInbox | None = self._create_inbox(inbox_store, inbox_binding)
        self._remove_interrupt_handler = (self.inbox.add_interrupt_handler(self._register_interrupt_if_any)
                                          if self.inbox is not None else None)
        self._server = ThreadingHTTPServer((host, port), self._make_handler())
        self.port = self._server.server_address[1]
        self.base_url = f"http://{host}:{self.port}"
        self._thread: threading.Thread | None = None

    def _create_inbox(self, store: Any, ingress: IngressBindingEntry | None) -> IngressInbox | None:
        """`ingress` replaces only the engine's `[ingress]` options: the store still follows its `[actors]`
        unless `inbox_store` is given. An inbox following `[actors]` is shared with the other hosts on this engine."""
        bindings: OrgBindingsConfig = getattr(self.engine, "bindings", None) or OrgBindingsConfig()
        ingress = ingress or bindings.ingress
        mode = ingress.effective_inbox
        if mode not in ("on", "auto"):
            return None
        # This host runs no stale-batch reaper, so the inbox recovers the outbox itself.
        if store is not None:
            return (self.engine.create_ingress_inbox(store, ingress=ingress, recover_outboxes=True)
                    if hasattr(self.engine, "create_ingress_inbox") else IngressInbox(self.engine, store, ingress, recover_outboxes=True))
        if not hasattr(self.engine, "create_ingress_inbox"):
            from .inbox_stores import InMemoryInboxStore
            return IngressInbox(self.engine, InMemoryInboxStore(), ingress, owns_store=True, recover_outboxes=True)
        from .inbox_stores import inbox_enabled_for
        if not inbox_enabled_for(mode, bindings.actors):
            return None
        self._shared_inbox = True
        return acquire_shared_inbox(self.engine, lambda: self.engine.create_ingress_inbox(ingress=ingress, recover_outboxes=True))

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

    def _notify_role_task(self, req: dict[str, Any]) -> None:
        if not self.notify_webhook_url:
            return
        card = format_role_task_card(req, self.card_format)
        raw = json.dumps(card).encode("utf-8")
        r = Request(self.notify_webhook_url, data=raw, headers={"Content-Type": "application/json"}, method="POST")
        with open_no_redirect(r, timeout=15):
            pass

    def _register_interrupt_if_any(self, corr_id: str, res: dict[str, Any]) -> None:
        if "__interrupt__" in res:
            intr = res["__interrupt__"][0]
            req = dict(intr.value if hasattr(intr, "value") else intr)
            gate_id = role_task_gate_id(req)
            req.setdefault("taskId", gate_id)
            req.setdefault("actorKey", str(req.get("key") or "__singleton__"))
            with self._lock:
                self._pending[gate_id] = req
            self._notify_role_task(req)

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
                }
                try:
                    outcome = parent.engine.deliver_forwarded(fwd, inbox=parent.inbox)
                except IngressBackpressureError as exc:
                    self._json(429, {"ok": False, "code": exc.code, "error": str(exc)},
                               {"Retry-After": str(exc.retry_after_sec)})
                    return
                except (ToolBudgetExceededError, ForwardedToolBudgetExceededError) as exc:
                    self._json(422, {"ok": False, "error": str(exc)},
                               {"X-AutoOrg-Outcome": InboxOutcome.BUDGET_EXCEEDED})
                    return
                except Exception as exc:
                    # The sender's outbox repeats a 503 for its whole retry window, and other failures only a few times.
                    if kind_of(exc) is FailureKind.TEMPORARY:
                        _log.warning("Temporary failure on internal delivery of %s", fwd["envelope_id"], exc_info=True)
                        self._json(503, {"ok": False, "error": "The receiver is temporarily unavailable."}, {"Retry-After": "1"})
                    elif isinstance(exc, (OrgAclDeniedError, PermissionError, RuntimeError)):
                        self._json(422, {"ok": False, "error": str(exc)})
                    elif isinstance(exc, OrgValueTypeError):
                        self._json(400, {"ok": False, "error": str(exc)})
                    else:
                        raise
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
                if secret and not self._admin_ok() and not SignedRoleTaskVerifier.verify_ingress_signature(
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

            def _read_bounded_body(self, max_bytes: int = MAX_BODY_BYTES) -> tuple[bytes | None, int | None]:
                raw_len = self.headers.get("Content-Length", "0")
                try:
                    length = int(raw_len)
                except ValueError:
                    return None, 400
                if length < 0:
                    return None, 400
                if length > max_bytes:
                    return None, 413
                return self.rfile.read(length), None

            def _file_store(self) -> tuple[Any, str]:
                store = getattr(parent.engine, "files", None)
                if store is None:
                    store = getattr(parent, "_fallback_files", None)
                    if store is None:
                        store = InMemoryFileStore()
                        parent._fallback_files = store
                scope = str(getattr(parent.engine, "file_scope", None) or parent.engine.bundle.get("orgName") or "default")
                return store, scope

            def _file_error(self, exc: FileStoreError) -> None:
                status = {"too_large": 413, "unsupported_media_type": 415, "not_found": 404}.get(exc.kind, 400)
                self._json(status, {"ok": False, "code": exc.kind, "error": str(exc)})

            def _parse_multipart(self, content_type: str, raw: bytes) -> list[tuple[str, str, str, bytes]]:
                msg = BytesParser(policy=email_policy.HTTP).parsebytes(
                    f"Content-Type: {content_type}\r\nMIME-Version: 1.0\r\n\r\n".encode("utf-8") + raw
                )
                if not msg.is_multipart():
                    raise ValueError("Expected multipart/form-data body")
                parts: list[tuple[str, str, str, bytes]] = []
                for part in msg.iter_parts():
                    name = part.get_param("name", header="content-disposition") or ""
                    filename = part.get_filename() or ""
                    ctype = part.get_content_type() or "application/octet-stream"
                    data = part.get_payload(decode=True) or b""
                    if name:
                        parts.append((str(name), str(filename), str(ctype), data))
                return parts

            def _files_auth_ok(self) -> bool:
                if parent.admin_token:
                    return self._admin_ok()
                return parent._is_loopback

            def _handle_file_upload(self, route_prefix: str, query: str) -> None:
                if not self._files_auth_ok():
                    self._json(401, {"ok": False, "error": "Unauthorized."})
                    return
                files, scope = self._file_store()
                ctype = self.headers.get("Content-Type") or "application/octet-stream"
                # Allow slight multipart boundary overhead on top of max_bytes.
                limit = files.max_bytes + (64 * 1024 if ctype.lower().startswith("multipart/form-data") else 0)
                raw, err_status = self._read_bounded_body(max_bytes=limit)
                if err_status is not None or raw is None:
                    self._json(err_status or 400, {"ok": False, "error": "Invalid or oversized file body"})
                    return
                try:
                    if ctype.lower().startswith("multipart/form-data"):
                        parts = self._parse_multipart(ctype, raw)
                        file_part = next((p for p in parts if p[1] or p[0] == "file"), None)
                        if file_part is None:
                            raise FileStoreError("invalid_request", "Multipart upload must contain a file part.")
                        _, filename, part_ctype, data = file_part
                        stored = files.put_bytes(scope, data, part_ctype, filename or None)
                    else:
                        qs = parse_qs(query)
                        filename = self.headers.get("X-Filename") or (qs.get("filename") or [None])[0]
                        stored = files.put_bytes(scope, raw, ctype, filename)
                except FileStoreError as exc:
                    self._file_error(exc)
                    return
                except ValueError as exc:
                    self._json(400, {"ok": False, "error": str(exc)})
                    return
                self._json(201, stored.to_dict(), {"Location": f"{route_prefix}/{stored.id}"})

            def _handle_file_download(self, file_id: str) -> None:
                if not self._files_auth_ok():
                    self._json(401, {"ok": False, "error": "Unauthorized."})
                    return
                files, scope = self._file_store()
                try:
                    loaded = files.read_bytes(scope, file_id)
                except FileStoreError as exc:
                    self._file_error(exc)
                    return
                if loaded is None:
                    self._json(404, {"ok": False, "error": f"File '{file_id}' not found."})
                    return
                desc, data = loaded
                self.send_response(200)
                self.send_header("Content-Type", desc.media_type)
                self.send_header("ETag", f'"{desc.sha256}"')
                self.send_header("X-Content-Type-Options", "nosniff")
                dl_name = desc.filename or desc.id
                ascii_fallback = "".join(c if 32 <= ord(c) < 127 and c not in ('"', "\\", ";") else "_" for c in dl_name) or desc.id
                self.send_header(
                    "Content-Disposition",
                    f"attachment; filename=\"{ascii_fallback}\"; filename*=UTF-8''{quote(dl_name, safe='')}",
                )
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

            def _outbox_admin(self, method: str, path: str, query: str = "") -> bool:
                """Failed outbox batches. A retrying one is tried again by itself: try it now, or stop it. A dead one needs a
                person: requeue it, or discard it."""
                parts = [unquote(p) for p in path.strip("/").split("/")]
                if parts[0] != "outbox" or len(parts) < 2:
                    return False
                engine = parent.engine
                operation = (method, parts[1], *parts[3:])
                batch_id = parts[2] if len(parts) > 2 else None
                lists = {("GET", "retrying"): engine.list_retrying_outbox_batches, ("GET", "dead"): engine.list_dead_outbox_batches}
                options = parse_qs(query)
                confirmed = (options.get("confirm") or [""])[-1].lower() == "true"
                version = (options.get("version") or [None])[0]  # For a caller that decided by what a list said.
                changes = {
                    ("POST", "retrying", "retry"): (
                        lambda batch: engine.retry_outbox_batch_now(batch, version=version), "pending", "Only retrying batches can be retried now."),
                    ("POST", "retrying", "stop"): (
                        lambda batch: engine.stop_retrying_outbox_batch(batch, version=version), "dead", "Only retrying batches can be stopped."),
                    ("POST", "dead", "requeue"): (
                        lambda batch: engine.requeue_dead_outbox_batch(batch, confirmed=confirmed, version=version), "pending",
                        "Only dead batches can be requeued."),
                    ("POST", "dead", "confirm-call"): (
                        lambda batch: engine.confirm_dead_outbox_call(batch, version=version), "pending",
                        "Only a call in a dead batch can be confirmed."),
                    ("DELETE", "dead"): (
                        lambda batch: engine.discard_dead_outbox_batch(batch, version=version), "discarded",
                        "Only dead batches can be discarded."),
                }
                if operation not in (lists if batch_id is None else changes):
                    return False
                if not self._admin_ok():
                    self._json(401, {"ok": False, "error": parent.ADMIN_UNAUTHORIZED})
                    return True
                if batch_id is None:
                    self._json(200, {"batches": lists[operation]()})
                    return True
                change, status, wrong_status = changes[operation]
                result = change(batch_id)
                if result.change is BatchChange.DONE:
                    self._json(200, {"ok": True, "actorName": result.actor_name, "key": result.key, "batchId": batch_id, "status": status})
                elif result.change is BatchChange.NOT_FOUND:
                    self._json(404, {"ok": False, "error": f"Unknown outbox batch '{batch_id}'."})
                else:
                    code, error = {
                        BatchChange.NEEDS_CONFIRMATION: ("confirmation_required", (
                            "The retry window is over, so the receiver may have forgotten the idempotency key and could repeat the call. "
                            "Use confirm-call for verified success, requeue with ?confirm=true for a safe repeat, or discard the batch.")),
                        BatchChange.NO_FAILED_CALL: ("no_failed_call", "No potentially dispatched tool call to confirm."),
                        BatchChange.CHANGED: ("changed", "The batch isn't in that version any more. Look at it again."),
                        BatchChange.DELIVERING: (
                            "delivering", "The batch is being delivered right now. Try again when this attempt is over."),
                    }.get(result.change, ("invalid_status", wrong_status))
                    self._json(409, {"ok": False, "code": code, "error": error})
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
                    elif path == "/role-tasks/pending":
                        with parent._lock:
                            self._json(200, {"pending": list(parent._pending.values())})
                    elif self._outbox_admin("GET", path):
                        return
                    elif path.startswith("/files/") or path.startswith("/v1/files/"):
                        prefix = "/v1/files/" if path.startswith("/v1/files/") else "/files/"
                        file_id = unquote(path[len(prefix):])
                        if not file_id or "/" in file_id:
                            self._json(400, {"error": "Expected /v1/files/{fileId}"})
                        else:
                            self._handle_file_download(file_id)
                    elif inbox is not None and (path == "/inbox" or path.startswith("/inbox/")):
                        if not self._inbox_admin(inbox, "GET", path, parse_qs(query)):
                            self._inbox_receipt(inbox, request_path)
                    else:
                        self._json(404, {"error": "not_found"})
                except Exception:
                    self._internal_error()

            def do_DELETE(self) -> None:
                try:
                    request_path, _, query = self.path.partition("?")
                    path = request_path.rstrip("/")
                    if self._outbox_admin("DELETE", path, query):
                        return
                    if parent.inbox is None or not path.startswith("/inbox/") or not self._inbox_admin(parent.inbox, "DELETE", path, {}):
                        self._json(404, {"error": "not_found"})
                except Exception:
                    self._internal_error()

            def do_POST(self) -> None:
                try:
                    request_path, _, query = self.path.partition("?")
                    path = request_path.rstrip("/")
                    if path in ("/files", "/v1/files"):
                        self._handle_file_upload(path, query)
                        return

                    ctype = self.headers.get("Content-Type") or ""
                    is_multipart_ingress = (
                        ctype.lower().startswith("multipart/form-data")
                        and (path.startswith("/ingress/") or path.startswith("/v1/ingress/"))
                    )
                    if is_multipart_ingress:
                        files, scope = self._file_store()
                        raw, err_status = self._read_bounded_body(max_bytes=MAX_BODY_BYTES + files.max_bytes * 4)
                    else:
                        raw, err_status = self._read_bounded_body()
                    if err_status is not None or raw is None:
                        self._json(err_status or 400, {"error": "Invalid or oversized request body"})
                        return

                    if path == "/internal/deliver":
                        self._handle_internal_deliver(raw)
                        return

                    if self._outbox_admin("POST", path, query):
                        return
                    if parent.inbox is not None and path.startswith("/inbox/") and self._inbox_admin(parent.inbox, "POST", path, {}):
                        return

                    if path.startswith("/role-tasks/") and path.endswith("/respond"):
                        if parent.role_task_verifier is None:
                            self._json(403, {"error": "Role task verifier is not configured; refusing unauthenticated response."})
                            return
                        inner = path[len("/role-tasks/"):-len("/respond")]
                        if not inner or "/" in inner:
                            self._json(400, {"error": "Expected /role-tasks/{taskId}/respond"})
                            return
                        path_id = unquote(inner)
                        try:
                            submission = json.loads(raw.decode("utf-8"))
                        except Exception:
                            self._json(400, {"error": "Malformed JSON body"})
                            return
                        if not isinstance(submission, dict):
                            self._json(400, {"error": "Response body must be a JSON object"})
                            return
                        submission = dict(submission)
                        submission.setdefault("taskId", path_id)
                        if _decision_str(submission, "taskId", "task_id") != path_id:
                            self._json(400, {"error": "URL taskId does not match body taskId"})
                            return

                        with parent._lock:
                            gate = parent._pending.get(path_id)
                        if gate is None:
                            self._json(404, {"error": f"No pending role task '{path_id}'"})
                            return
                        corr_id = str(gate.get("correlation_id") or "")
                        submission.setdefault("correlationId", corr_id)
                        submission.setdefault("actorName", str(gate.get("actor") or ""))
                        submission.setdefault("actorKey", str(gate.get("key") or "__singleton__"))
                        submission.setdefault("roleName", str(gate.get("role") or ""))
                        submission.setdefault("taskName", str(gate.get("task") or ""))
                        submission.setdefault("boundHash", str(gate.get("bound_hash") or ""))
                        raw_resp = submission.get("response") if isinstance(submission.get("response"), dict) else {}
                        tdecl = next((t for t in (parent.engine.ir.get("roleTasks") or []) if t["name"] == gate.get("task")), None)
                        validated = dict(raw_resp)
                        if tdecl is not None:
                            vok, coerced, verr = validate_role_task_response(parent.engine.ir, tdecl, raw_resp)
                            if not vok:
                                self._json(400, {"error": verr})
                                return
                            validated = coerced
                            expected_sha = compute_response_sha256(tdecl, coerced)
                            supplied_sha = _decision_str(submission, "responseSha256", "response_sha256").lower()
                            if supplied_sha and not hmac.compare_digest(supplied_sha, expected_sha):
                                self._json(403, {"error": "Response payload does not match signed responseSha256."})
                                return
                            submission["responseSha256"] = expected_sha

                        ok, err = parent.role_task_verifier.verify(submission)
                        if not ok:
                            self._json(403, {"error": err})
                            return

                        with parent._lock:
                            gate = parent._pending.get(path_id)
                            if gate is None:
                                self._json(409, {"error": f"Role task '{path_id}' was already resolved."})
                                return
                            if not _matches_role_task_gate(gate, submission):
                                self._json(403, {"error": "Submission fields do not match pending role task."})
                                return
                            ok, err = parent.role_task_verifier.try_consume(submission)
                            if not ok:
                                self._json(409, {"error": err})
                                return
                            gate = parent._pending.pop(path_id)

                        match = {"actor": gate["actor"], "role": gate["role"], "task": gate["task"],
                                 "bound_hash": gate["bound_hash"], "key": gate.get("key")}
                        if gate.get("task_id"):
                            match["task_id"] = gate["task_id"]
                        try:
                            next_res = parent.engine.resume_role_task(corr_id, {
                                "timed_out": False,
                                "response": validated,
                                "principal": _decision_str(submission, "principalId", "principal_id", "principal") or "operator",
                                "reason": str(submission.get("reason") or ""),
                            }, match=match)
                        except LookupError as exc:
                            self._json(409, {"error": str(exc)})
                            return
                        parent._register_interrupt_if_any(corr_id, next_res)
                        self._json(200, {"accepted": True, "taskId": path_id, "correlationId": corr_id})
                        return

                    if path.startswith("/ingress/") or path.startswith("/v1/ingress/"):
                        ingress_prefix = "/v1/ingress/" if path.startswith("/v1/ingress/") else "/ingress/"
                        parts = [p for p in path[len(ingress_prefix):].split("/") if p]
                        if len(parts) != 2:
                            self._json(400, {"error": "Expected /ingress/{actor}/{msgType}"})
                            return
                        actor, msg_type = unquote(parts[0]), unquote(parts[1])
                        files, scope = self._file_store()
                        pending_file_parts: list[tuple[str, str, str, bytes]] = []
                        sig_raw = raw
                        if is_multipart_ingress:
                            try:
                                mp_parts = self._parse_multipart(ctype, raw)
                            except ValueError as exc:
                                self._json(400, {"error": f"Malformed multipart request: {exc}"})
                                return
                            if len(mp_parts) > 64:
                                self._json(400, {"error": "Multipart request exceeds maximum of 64 parts."})
                                return
                            env_bytes = b"{}"
                            for name, filename, part_ctype, data in mp_parts:
                                if name.lower() == "envelope" and not filename:
                                    if len(data) > MAX_BODY_BYTES:
                                        self._json(413, {"error": f"Envelope part exceeds {MAX_BODY_BYTES} bytes"})
                                        return
                                    env_bytes = data
                                else:
                                    pending_file_parts.append((name, filename, part_ctype, data))
                            manifest = [
                                (n, fn, ct, len(d), compute_sha256_hex(d))
                                for n, fn, ct, d in pending_file_parts
                            ]
                            sig_raw = SignedRoleTaskVerifier.compute_multipart_signing_body(env_bytes, manifest)
                        else:
                            env_bytes = raw

                        try:
                            parsed_body = json.loads(env_bytes.decode("utf-8"))
                        except Exception:
                            parsed_body = None

                        sender = self.headers.get("X-Sender") or "External"
                        env_id = self.headers.get("X-Idempotency-Key") or self.headers.get("Idempotency-Key")
                        header_corr_id = self.headers.get("X-Correlation-Id")
                        if is_multipart_ingress and isinstance(parsed_body, dict) and isinstance(parsed_body.get("payload"), dict):
                            if parsed_body.get("sender"):
                                sender = str(parsed_body["sender"])
                            if parsed_body.get("envelopeId") and not env_id:
                                env_id = str(parsed_body["envelopeId"])
                            if parsed_body.get("correlationId") and not header_corr_id:
                                header_corr_id = str(parsed_body["correlationId"])
                        ts = self.headers.get("X-AutoOrg-Timestamp")

                        spoof_err = validate_external_ingress(parent.engine.ir, sender, msg_type)
                        if spoof_err is not None:
                            self._json(403, {"error": spoof_err})
                            return
                        if parent._allowed_senders is not None and sender not in parent._allowed_senders:
                            self._json(403, {"error": f"External sender '{sender}' is not allow-listed for ingress."})
                            return

                        if parent.ingress_hmac_secret and not SignedRoleTaskVerifier.verify_ingress_signature(
                            parent.ingress_hmac_secret, "POST", request_path, sender, header_corr_id, env_id, ts, sig_raw,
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
                                "POST", request_path, sender, header_corr_id, ts or "", sig_raw,
                            )

                        if parsed_body is None:
                            self._json(400, {"error": "Malformed JSON body"})
                            return
                        if not isinstance(parsed_body, dict):
                            self._json(400, {"error": "Payload must be a JSON object"})
                            return
                        payload = parsed_body
                        if is_multipart_ingress:
                            uploaded_ids: list[str] = []
                            uploaded_by_field: dict[str, list[dict[str, Any]]] = {}
                            try:
                                for name, filename, part_ctype, data in pending_file_parts:
                                    stored = files.put_bytes(scope, data, part_ctype, filename or None)
                                    uploaded_ids.append(stored.id)
                                    uploaded_by_field.setdefault(name, []).append(stored.to_dict())
                            except FileStoreError as exc:
                                for uid in uploaded_ids:
                                    files.delete(scope, uid)
                                self._file_error(exc)
                                return
                            target_payload = payload["payload"] if isinstance(payload.get("payload"), dict) else payload
                            mdecl = next((m for m in (parent.engine.ir.get("messages") or []) if m["name"] == msg_type), None)
                            field_types = {f["name"]: f.get("typeName") or "" for f in ((mdecl or {}).get("fields") or [])}
                            for fname, descs in uploaded_by_field.items():
                                if is_file_list_type(field_types.get(fname, "")):
                                    cur = target_payload.get(fname)
                                    lst = list(cur) if isinstance(cur, list) else []
                                    lst.extend(descs)
                                    target_payload[fname] = lst
                                elif fname in field_types:
                                    target_payload[fname] = descs[-1]
                                else:
                                    target_payload[fname] = descs[0] if len(descs) == 1 else descs
                            if isinstance(payload.get("payload"), dict):
                                payload = target_payload
                        raw = sig_raw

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
