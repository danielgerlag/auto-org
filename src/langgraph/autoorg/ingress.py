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
import threading
import time
from typing import Any
from urllib.parse import unquote
from urllib.request import Request, urlopen
import uuid

from .engine import AutoOrgLangGraphEngine
from .kernel import OrgAclDeniedError

MAX_BODY_BYTES = 1024 * 1024  # 1 MiB


def _encode_length_prefixed(*fields: str) -> str:
    return ";".join(f"{len(f.encode('utf-8'))}:{f}" for f in fields)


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
        idempotency_key: str | None,
        timestamp: str | None,
        raw_body: bytes,
    ) -> str:
        prefix = (
            _encode_length_prefixed(method.upper(), path, sender, idempotency_key or "", timestamp or "") + "\n"
        ).encode("utf-8")
        return SignedApprovalVerifier.compute_webhook_signature(secret, prefix + raw_body)

    @staticmethod
    def verify_ingress_signature(
        secret: str,
        method: str,
        path: str,
        sender: str,
        idempotency_key: str | None,
        timestamp: str | None,
        raw_body: bytes,
        header_value: str | None,
        max_skew_seconds: int = 300,
    ) -> bool:
        if not header_value:
            return False
        if timestamp:
            try:
                unix_sec = int(timestamp.strip())
            except ValueError:
                return False
            if abs(int(time.time()) - unix_sec) > max_skew_seconds:
                return False
        expected = SignedApprovalVerifier.compute_ingress_signature(
            secret, method, path, sender, idempotency_key, timestamp, raw_body
        )
        return hmac.compare_digest(expected, header_value.strip().lower())


class WebhookEgressDispatcher:
    def __init__(self, egress_url: str, hmac_secret: str | None = None, max_retries: int = 3) -> None:
        self.egress_url = egress_url
        self.hmac_secret = hmac_secret
        self.max_retries = max(1, max_retries)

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
      - `POST /ingress/{actor}/{msg_type}` (blocks internal principal spoofing & `ApprovalGranted`; verifies canonical HMAC)
      - `GET  /approvals/pending`
      - `POST /approvals/{correlation_id}/decide` (fails closed without `approval_verifier`, handles multi-stage interrupts)
    """

    def __init__(
        self,
        engine: AutoOrgLangGraphEngine,
        host: str = "127.0.0.1",
        port: int = 0,
        ingress_hmac_secret: str | None = None,
        approval_verifier: SignedApprovalVerifier | None = None,
        notify_webhook_url: str | None = None,
        allowed_external_senders: list[str] | None = None,
    ) -> None:
        self.engine = engine
        self.ingress_hmac_secret = ingress_hmac_secret
        self.approval_verifier = approval_verifier
        self.notify_webhook_url = notify_webhook_url
        self._allowed_senders = set(allowed_external_senders) if allowed_external_senders is not None else None
        ir = engine.ir
        self._internal_principals: set[str] = (
            {r["name"] for r in ir.get("roles") or []}
            | {a["name"] for a in ir.get("actors") or []}
            | {ag["name"] for ag in ir.get("agents") or []}
        )
        self._pending: dict[str, dict[str, Any]] = {}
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
        raw = json.dumps({"event_type": "approval_requested", **req}).encode("utf-8")
        r = Request(self.notify_webhook_url, data=raw, headers={"Content-Type": "application/json"}, method="POST")
        with urlopen(r, timeout=15):
            pass

    def _register_interrupt_if_any(self, corr_id: str, res: dict[str, Any]) -> None:
        if "__interrupt__" in res:
            intr = res["__interrupt__"][0]
            req = intr.value if hasattr(intr, "value") else intr
            with self._lock:
                self._pending[corr_id] = req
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
                    path = self.path.split("?", 1)[0].rstrip("/")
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
                        with parent._lock:
                            req = parent._pending.get(corr_id)
                            if req is None:
                                self._json(409, {"error": f"No pending approval for '{corr_id}'"})
                                return
                            if role != req["role"] or bhash != req["bound_hash"] or actor != req["actor"]:
                                self._json(403, {"error": "Decision metadata does not match pending approval"})
                                return
                            parent._pending.pop(corr_id, None)

                        next_res = parent.engine.resume_approval(corr_id, {
                            "approved": bool(decision.get("approved")),
                            "principal": str(decision.get("principalId") or decision.get("principal_id") or "human"),
                            "reason": str(decision.get("reason") or ""),
                        })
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
                        env_id = self.headers.get("X-Idempotency-Key")
                        ts = self.headers.get("X-AutoOrg-Timestamp")

                        if msg_type == "ApprovalGranted" or sender in parent._internal_principals:
                            self._json(403, {"error": f"Ingress cannot spoof internal principal '{sender}' or governance message '{msg_type}'."})
                            return
                        if parent._allowed_senders is not None and sender not in parent._allowed_senders:
                            self._json(403, {"error": f"External sender '{sender}' is not allow-listed for ingress."})
                            return

                        if parent.ingress_hmac_secret and not SignedApprovalVerifier.verify_ingress_signature(
                            parent.ingress_hmac_secret, "POST", path, sender, env_id, ts, raw, self.headers.get("X-AutoOrg-Signature")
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

                        corr_id = self.headers.get("X-Correlation-Id") or uuid.uuid4().hex[:12]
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
