"""Short-lived Cloud Workload Identity Broker (AWS Container Creds, Azure IMDS, GCP external token)."""
from __future__ import annotations

from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import secrets
import threading
import time
from typing import Any, Callable
from urllib.parse import parse_qs, urlencode, urlsplit
from urllib.request import Request, urlopen

from .bindings import SandboxCloudIdentityEntry
from .sandbox import SandboxAuditEvent, utc_now_iso


@dataclass
class CloudIdentityLease:
    token: str
    agent_name: str
    thread_key: str
    identity: SandboxCloudIdentityEntry
    expires_at: float


class SandboxIdentityBroker:
    def __init__(
        self,
        bind_host: str = "127.0.0.1",
        port: int = 0,
        on_audit: Callable[[SandboxAuditEvent], None] | None = None,
        allow_synthetic_for_tests: bool = False,
    ) -> None:
        self._on_audit = on_audit
        self._allow_synthetic = allow_synthetic_for_tests
        self._leases: dict[str, CloudIdentityLease] = {}
        self._lock = threading.Lock()
        parent = self

        class IdentityHandler(BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def log_message(self, fmt: str, *args: Any) -> None:
                return

            def _send_json(self, code: int, payload: dict[str, Any]) -> None:
                raw = json.dumps(payload).encode("utf-8")
                self.send_response(code)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(raw)))
                self.send_header("Connection", "close")
                self.end_headers()
                self.wfile.write(raw)

            def _authenticate(self) -> CloudIdentityLease | None:
                tok = self.headers.get("X-IDENTITY-HEADER", "").strip()
                if not tok:
                    auth = self.headers.get("Authorization", "").strip()
                    tok = auth[7:].strip() if auth.lower().startswith("bearer ") else auth
                if not tok:
                    return None
                with parent._lock:
                    lease = parent._leases.get(tok)
                if lease is None or lease.expires_at <= time.time():
                    return None
                return lease

            def do_GET(self) -> None:  # noqa: N802
                lease = self._authenticate()
                if lease is None:
                    self._send_json(401, {"error": "Invalid, expired, or revoked sandbox identity lease."})
                    return
                parsed = urlsplit(self.path)
                qs = parse_qs(parsed.query)
                identity = lease.identity
                ttl = identity.token_ttl_seconds
                exp_dt = datetime.now(timezone.utc) + timedelta(seconds=ttl)

                try:
                    if parsed.path == "/aws/credentials":
                        role = identity.aws_role_arn
                        if not role:
                            self._send_json(403, {"error": "AWS role not configured on profile."})
                            return
                        ep = identity.aws_sts_endpoint
                        if ep:
                            sep = "&" if "?" in ep else "?"
                            url = f"{ep.rstrip('/')}{sep}{urlencode({'Action': 'AssumeRole', 'Version': '2011-06-15', 'RoleArn': role, 'RoleSessionName': f'aorg-{lease.agent_name}-{lease.thread_key}', 'DurationSeconds': ttl})}"
                            with urlopen(url, timeout=15) as r:
                                data = json.loads(r.read().decode("utf-8"))
                            creds = {
                                "AccessKeyId": data["AccessKeyId"],
                                "SecretAccessKey": data["SecretAccessKey"],
                                "Token": data.get("Token") or data.get("SessionToken", ""),
                                "Expiration": data.get("Expiration") or exp_dt.isoformat().replace("+00:00", "Z"),
                            }
                        elif parent._allow_synthetic:
                            creds = {
                                "AccessKeyId": "ASIA" + secrets.token_hex(8).upper(),
                                "SecretAccessKey": secrets.token_urlsafe(32),
                                "Token": f"aorg-test-sts-{lease.agent_name}-{secrets.token_hex(12)}",
                                "Expiration": exp_dt.isoformat().replace("+00:00", "Z"),
                            }
                        else:
                            self._send_json(503, {"error": "AWS cloud identity minter requires 'aws_sts_endpoint'; refusing to fabricate synthetic credentials."})
                            return
                        parent._emit("identity_mint", lease, f"Minted short-lived AWS credentials for {role} (ttl={ttl}s)", {"provider": "aws", "role": role})
                        self._send_json(200, creds)
                        return

                    if parsed.path == "/azure/token":
                        cid = identity.azure_managed_identity_client_id
                        if not cid:
                            self._send_json(403, {"error": "Azure Managed Identity not configured on profile."})
                            return
                        resource = (qs.get("resource") or ["https://management.azure.com/"])[0]
                        ep = identity.azure_token_endpoint
                        if ep:
                            sep = "&" if "?" in ep else "?"
                            url = f"{ep.rstrip('/')}{sep}{urlencode({'resource': resource, 'client_id': cid})}"
                            with urlopen(Request(url, headers={"Metadata": "true"}), timeout=15) as r:
                                data = json.loads(r.read().decode("utf-8"))
                            resp_obj = {
                                "access_token": data["access_token"],
                                "expires_on": str(data.get("expires_on") or int(exp_dt.timestamp())),
                                "resource": resource,
                                "token_type": "Bearer",
                            }
                        elif parent._allow_synthetic:
                            resp_obj = {
                                "access_token": f"aorg-test-az-{lease.agent_name}-{secrets.token_hex(12)}",
                                "expires_on": str(int(exp_dt.timestamp())),
                                "resource": resource,
                                "token_type": "Bearer",
                            }
                        else:
                            self._send_json(503, {"error": "Azure cloud identity minter requires 'azure_token_endpoint'; refusing to fabricate synthetic tokens."})
                            return
                        parent._emit("identity_mint", lease, f"Minted short-lived Azure MI token for client_id={cid}", {"provider": "azure", "resource": resource})
                        self._send_json(200, resp_obj)
                        return

                    if parsed.path == "/gcp/token":
                        sa = identity.gcp_service_account
                        if not sa:
                            self._send_json(403, {"error": "GCP service account not configured on profile."})
                            return
                        scope = (qs.get("scope") or ["https://www.googleapis.com/auth/cloud-platform"])[0]
                        ep = identity.gcp_token_endpoint
                        if ep:
                            sep = "&" if "?" in ep else "?"
                            url = f"{ep.rstrip('/')}{sep}{urlencode({'service_account': sa, 'scope': scope})}"
                            with urlopen(url, timeout=15) as r:
                                data = json.loads(r.read().decode("utf-8"))
                            tok = data["access_token"]
                        elif parent._allow_synthetic:
                            tok = f"aorg-test-gcp-{lease.agent_name}-{secrets.token_hex(12)}"
                        else:
                            self._send_json(503, {"error": "GCP cloud identity minter requires 'gcp_token_endpoint'; refusing to fabricate synthetic tokens."})
                            return
                        parent._emit("identity_mint", lease, f"Minted short-lived GCP token for {sa}", {"provider": "gcp", "serviceAccount": sa})
                        self._send_json(200, {"access_token": tok, "expires_in": ttl, "token_type": "Bearer"})
                        return

                    self._send_json(404, {"error": "Unknown identity endpoint."})
                except Exception as exc:
                    self._send_json(502, {"error": str(exc)})

        self._server = ThreadingHTTPServer((bind_host, port), IdentityHandler)
        self._server.daemon_threads = True
        self.port = int(self._server.server_address[1])
        self.bind_host = "127.0.0.1" if bind_host == "0.0.0.0" else bind_host
        self._thread = threading.Thread(target=self._server.serve_forever, daemon=True)
        self._thread.start()

    def _emit(self, kind: str, lease: CloudIdentityLease, summary: str, attrs: dict[str, str]) -> None:
        if self._on_audit is not None:
            self._on_audit(SandboxAuditEvent(utc_now_iso(), kind, lease.agent_name, lease.thread_key, summary, attrs))

    def register_lease(self, agent_name: str, thread_key: str, identity: SandboxCloudIdentityEntry) -> str:
        tok = "aorg_id_" + secrets.token_hex(20)
        ttl = identity.token_ttl_seconds
        with self._lock:
            self._leases[tok] = CloudIdentityLease(tok, agent_name, thread_key, identity, time.time() + ttl)
        return tok

    def revoke_lease(self, token: str) -> bool:
        with self._lock:
            return self._leases.pop(token, None) is not None

    def build_sandbox_env(self, lease_token: str, identity: SandboxCloudIdentityEntry, host_override: str | None = None) -> dict[str, str]:
        base = f"http://{host_override or self.bind_host}:{self.port}"
        env: dict[str, str] = {}
        if identity.aws_role_arn:
            env["AWS_CONTAINER_CREDENTIALS_FULL_URI"] = f"{base}/aws/credentials"
            env["AWS_CONTAINER_AUTHORIZATION_TOKEN"] = lease_token
            if identity.aws_region:
                env["AWS_REGION"] = identity.aws_region
        if identity.azure_managed_identity_client_id:
            env["IDENTITY_ENDPOINT"] = f"{base}/azure/token"
            env["IDENTITY_HEADER"] = lease_token
            env["AZURE_CLIENT_ID"] = identity.azure_managed_identity_client_id
        if identity.gcp_service_account:
            env["AORG_GCP_IDENTITY_ENDPOINT"] = f"{base}/gcp/token"
            env["AORG_GCP_IDENTITY_TOKEN"] = lease_token
        return env

    def close(self) -> None:
        try:
            self._server.shutdown()
            self._server.server_close()
        except Exception:
            pass
