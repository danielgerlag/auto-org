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
import re
import threading
import time
from typing import Any
from urllib.parse import unquote
from urllib.request import Request, urlopen
import uuid

from .kernel import REMINDER_SENDER, TIMER_SENDER, OrgAclDeniedError, reminder_msg_type, timer_msg_type

MAX_BODY_BYTES = 1024 * 1024  # 1 MiB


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
    ) -> None:
        if not hmac_secret:
            raise ValueError("hmac_secret must not be empty")
        self.org_name = org_name
        self._secret = hmac_secret.encode("utf-8")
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

        expected = self.sign(corr_id, actor, role, bhash, principal, bool(decision.get("approved")))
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
    if fmt == "slack":
        return {
            "text": f"Approval required from {role} for {actor}[{corr}] (hash={bhash})",
            "blocks": [
                {
                    "type": "section",
                    "text": {
                        "type": "mrkdwn",
                        "text": f"*auto-org Governance Gate*\nRole: `{role}` | Actor: `{actor}` | Correlation: `{corr}` | Hash: `{bhash}`",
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
                            {"type": "TextBlock", "text": f"Actor: {actor} | Correlation: {corr} | Hash: {bhash}"},
                        ],
                    },
                }
            ],
        }
    return {
        "event_type": "approval_requested",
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

    def list_pending(self) -> list[dict[str, Any]]:
        with self._lock:
            return [dict(req) for req, _, _ in self._pending.values()]

    def __call__(self, req: dict[str, Any]) -> dict[str, Any]:
        return self.request_approval(req)

    def request_approval(self, req: dict[str, Any]) -> dict[str, Any]:
        corr_id = str(req["correlation_id"])
        ev = threading.Event()
        result_box: dict[str, Any] = {}
        with self._lock:
            if corr_id in self._pending:
                raise RuntimeError(f"An approval request is already pending for correlation '{corr_id}'.")
            self._pending[corr_id] = (dict(req), ev, result_box)

        try:
            if self._notify_url:
                card = format_approval_card(req, self._card_format)
                raw = json.dumps(card).encode("utf-8")
                r = Request(self._notify_url, data=raw, headers={"Content-Type": "application/json"}, method="POST")
                with urlopen(r, timeout=15):
                    pass

            signaled = ev.wait(timeout=self._timeout_sec)
            if not signaled or "decision" not in result_box:
                return {"approved": False, "principal": "sla-timeout", "reason": "SLA timeout expired (default_reject)"}
            return result_box["decision"]
        finally:
            with self._lock:
                self._pending.pop(corr_id, None)

    def submit_signed_decision(self, decision: dict[str, Any]) -> tuple[bool, str]:
        corr_id = str(decision.get("correlationId") or decision.get("correlation_id") or "")
        with self._lock:
            entry = self._pending.get(corr_id)
        if entry is None:
            return False, f"No pending approval found for correlation '{corr_id}'."
        req, ev, result_box = entry
        expected_actor = str(req.get("actor") or req.get("actor_name") or "")
        expected_role = str(req.get("role") or req.get("role_name") or "")
        expected_hash = str(req.get("bound_hash") or req.get("boundHash") or "")
        dec_actor = str(decision.get("actorName") or decision.get("actor_name") or "")
        dec_role = str(decision.get("roleName") or decision.get("role_name") or "")
        dec_hash = str(decision.get("boundHash") or decision.get("bound_hash") or "")
        if expected_actor and dec_actor != expected_actor:
            return False, f"Actor mismatch: expected '{expected_actor}', got '{dec_actor}'."
        if expected_role and dec_role != expected_role:
            return False, f"Role mismatch: expected '{expected_role}', got '{dec_role}'."
        if expected_hash and dec_hash != expected_hash:
            return False, f"Hash mismatch: expected '{expected_hash}', got '{dec_hash}'."
        ok, err = self._verifier.verify(decision)
        if not ok:
            return False, err
        principal = str(decision.get("principalId") or decision.get("principal_id") or "")
        result_box["decision"] = {
            "approved": bool(decision["approved"]),
            "principal": principal,
            "reason": str(decision.get("reason") or "signed-webhook-approval"),
        }
        ev.set()
        return True, ""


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
        raw = json.dumps(out_ev).encode("utf-8")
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
    """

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
    ) -> None:
        self.engine = engine
        self.ingress_hmac_secret = ingress_hmac_secret
        self.ingress_max_skew_sec = ingress_max_skew_sec
        self.approval_verifier = approval_verifier
        self.notify_webhook_url = notify_webhook_url
        self.card_format = card_format
        self._allowed_senders = set(allowed_external_senders) if allowed_external_senders is not None else None
        # Keyed by (correlation, actor, role, bound_hash): one correlation may park several gates.
        self._pending: dict[tuple[str, str, str, str], dict[str, Any]] = {}
        self._lock = threading.Lock()
        self._server = ThreadingHTTPServer((host, port), self._make_handler())
        self.port = self._server.server_address[1]
        self.base_url = f"http://{host}:{self.port}"
        self._thread: threading.Thread | None = None

    def start(self) -> None:
        self._thread = threading.Thread(target=self._server.serve_forever, daemon=True)
        self._thread.start()

    def stop(self) -> None:
        self._server.shutdown()
        self._server.server_close()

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

    @staticmethod
    def _pending_key(corr_id: str, actor: str, role: str, bound_hash: str) -> tuple[str, str, str, str]:
        return (corr_id, actor, role, bound_hash)

    def _register_interrupt_if_any(self, corr_id: str, res: dict[str, Any]) -> None:
        if "__interrupt__" in res:
            intr = res["__interrupt__"][0]
            req = intr.value if hasattr(intr, "value") else intr
            with self._lock:
                self._pending[self._pending_key(corr_id, req["actor"], req["role"], req["bound_hash"])] = req
            self._notify_approval(req)

    def _make_handler(self):
        parent = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, fmt: str, *args: Any) -> None:
                return

            def _json(self, status: int, data: dict[str, Any]) -> None:
                raw = json.dumps(data).encode("utf-8")
                self.send_response(status)
                self.send_header("Content-Type", "application/json")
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

            def do_GET(self) -> None:
                path = self.path.split("?", 1)[0].rstrip("/")
                if path == "/health":
                    self._json(200, {"ok": True, "org": parent.engine.bundle.get("orgName"), "law_sha256": parent.engine.bundle.get("lawSha256")})
                elif path == "/approvals/pending":
                    with parent._lock:
                        self._json(200, {"pending": list(parent._pending.values())})
                else:
                    self._json(404, {"error": "not_found"})

            def do_POST(self) -> None:
                try:
                    request_path = self.path.split("?", 1)[0]
                    path = request_path.rstrip("/")
                    raw, err_status = self._read_bounded_body()
                    if err_status is not None or raw is None:
                        self._json(err_status or 400, {"error": "Invalid or oversized request body"})
                        return

                    if path.startswith("/approvals/") and path.endswith("/decide"):
                        if parent.approval_verifier is None:
                            self._json(403, {"error": "Approval verifier is not configured; refusing unauthenticated approval."})
                            return
                        inner = path[len("/approvals/"):-len("/decide")]
                        if not inner or "/" in inner:
                            self._json(400, {"error": "Expected /approvals/{correlation_id}/decide"})
                            return
                        path_corr_id = unquote(inner)
                        try:
                            decision = json.loads(raw.decode("utf-8"))
                        except Exception:
                            self._json(400, {"error": "Malformed JSON body"})
                            return
                        if not isinstance(decision, dict):
                            self._json(400, {"error": "Decision body must be a JSON object"})
                            return
                        corr_id = str(decision.get("correlationId") or decision.get("correlation_id") or "")
                        if corr_id != path_corr_id:
                            self._json(400, {"error": "URL correlation_id does not match body correlationId"})
                            return

                        ok, err = parent.approval_verifier.verify(decision)
                        if not ok:
                            self._json(403, {"error": err})
                            return

                        role = str(decision.get("roleName") or decision.get("role_name") or "")
                        bhash = str(decision.get("boundHash") or decision.get("bound_hash") or "")
                        actor = str(decision.get("actorName") or decision.get("actor_name") or "")
                        pkey = parent._pending_key(corr_id, actor, role, bhash)
                        with parent._lock:
                            if not any(k[0] == corr_id for k in parent._pending):
                                self._json(409, {"error": f"No pending approval for '{corr_id}'"})
                                return
                            if pkey not in parent._pending:
                                self._json(403, {"error": "Decision metadata does not match pending approval"})
                                return
                            parent._pending.pop(pkey, None)

                        try:
                            next_res = parent.engine.resume_approval(corr_id, {
                                "approved": bool(decision.get("approved")),
                                "principal": str(decision.get("principalId") or decision.get("principal_id") or "human"),
                                "reason": str(decision.get("reason") or ""),
                            }, match={"actor": actor, "role": role, "bound_hash": bhash})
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

                        try:
                            payload = json.loads(raw.decode("utf-8"))
                        except Exception:
                            self._json(400, {"error": "Malformed JSON body"})
                            return
                        if not isinstance(payload, dict):
                            self._json(400, {"error": "Payload must be a JSON object"})
                            return

                        corr_id = header_corr_id or uuid.uuid4().hex[:12]
                        res = parent.engine.submit_external(corr_id, sender, actor, msg_type, payload, envelope_id=env_id)
                        parent._register_interrupt_if_any(corr_id, res)
                        self._json(202, {"accepted": True, "correlationId": corr_id, "actor": actor, "msgType": msg_type})
                        return

                    self._json(404, {"error": "not_found"})
                except OrgAclDeniedError as exc:
                    self._json(403, {"error": str(exc)})
                except Exception as exc:
                    self._json(500, {"error": str(exc)})

        return Handler
