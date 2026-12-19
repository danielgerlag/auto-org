"""Host-side Zero-Secret Egress Credential Proxy for Python agent sandboxes."""
from __future__ import annotations

import base64
from dataclasses import dataclass
import hashlib
import hmac
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
import secrets
import select
import socket
import threading
import time
from typing import Any, Callable
from urllib.error import HTTPError, URLError
from urllib.parse import quote, unquote, urlsplit
from urllib.request import HTTPRedirectHandler, HTTPSHandler, Request, build_opener
import ssl

from .sandbox import SandboxAuditEvent, utc_now_iso

MAX_PROXY_BODY_BYTES = 10 * 1024 * 1024
SIGNED_TOKEN_PREFIX = "aorg_pxs1."
DEFAULT_LEASE_TTL_SEC = 3600
REDACTED_PLACEHOLDER = "[REDACTED]"


class _NoRedirectHandler(HTTPRedirectHandler):
    """Never follow 3xx redirects inside the host proxy (prevents SSRF / allowlist bypass / secret leaks)."""

    def redirect_request(self, req, fp, code, msg, headers, newurl):  # noqa: ANN001, ANN201
        return None


_NO_REDIRECT_OPENER = build_opener(_NoRedirectHandler)


def parse_connect_authority(authority: str) -> tuple[str, int] | None:
    s = (authority or "").strip()
    if not s:
        return None
    if s.startswith("["):
        close = s.find("]")
        if close <= 1:
            return None
        host = s[1:close]
        rest = s[close + 1 :]
        if not rest:
            return host, 443
        if not rest.startswith(":"):
            return None
        try:
            port = int(rest[1:])
        except ValueError:
            return None
        return (host, port) if 1 <= port <= 65535 else None
    if s.count(":") == 1:
        host, port_s = s.split(":", 1)
        try:
            port = int(port_s)
        except ValueError:
            return None
        return (host, port) if host and 1 <= port <= 65535 else None
    return s, 443


@dataclass
class EgressProxyLease:
    token: str
    agent_name: str
    thread_key: str
    profile_cfg: dict[str, Any]


def host_matches(pattern: str, host: str, port: int) -> bool:
    pat = pattern.strip().lower()
    if not pat:
        return False
    h = host.strip().lower()
    if pat in (h, f"{h}:{port}"):
        return True
    if pat.startswith("*."):
        suffix = pat[1:]
        return h.endswith(suffix) and len(h) > len(suffix)
    return False


def is_host_allowed(profile_cfg: dict[str, Any], host: str, port: int) -> bool:
    policy = str(profile_cfg.get("egress", "deny_all")).strip().lower()
    if policy == "allow_all":
        return True
    if policy == "deny_all":
        return False
    candidates: list[str] = list(profile_cfg.get("allowed_hosts") or [])
    for cred in profile_cfg.get("credentials") or []:
        if isinstance(cred, dict):
            candidates.extend(cred.get("hosts") or [])
    return any(host_matches(str(p), host, port) for p in candidates)


def find_credential_rule(profile_cfg: dict[str, Any], host: str, port: int) -> dict[str, Any] | None:
    for cred in profile_cfg.get("credentials") or []:
        if not isinstance(cred, dict):
            continue
        for pat in cred.get("hosts") or []:
            if host_matches(str(pat), host, port):
                return cred
    return None


def _resolve_secret(rule: dict[str, Any]) -> str | None:
    env_name = str(rule.get("secret_env") or "").strip()
    if env_name:
        val = os.environ.get(env_name)
        if val:
            return val
    raw = rule.get("secret_value")
    return str(raw) if raw else None


def scrub_credential_secrets(text: str, profile_cfg: dict[str, Any] | None) -> str:
    if not text or not isinstance(profile_cfg, dict):
        return text
    creds = profile_cfg.get("credentials") or []
    if not creds:
        return text
    secrets_set: set[str] = set()
    for rule in creds:
        if not isinstance(rule, dict):
            continue
        secret = _resolve_secret(rule)
        if not secret or len(secret) < 4:
            continue
        secrets_set.add(secret)
        raw_scheme = rule.get("scheme")
        scheme = "Bearer" if raw_scheme is None else str(raw_scheme).strip()
        if scheme.lower().startswith("basic:"):
            user = scheme[6:]
            encoded = base64.b64encode(f"{user}:{secret}".encode("utf-8")).decode("ascii")
            if len(encoded) >= 4:
                secrets_set.add(encoded)
    if not secrets_set:
        return text
    out = text
    for s in sorted(secrets_set, key=len, reverse=True):
        out = out.replace(s, REDACTED_PLACEHOLDER)
    return out


def _derive_signing_key(signing_secret: str) -> bytes:
    return hashlib.sha256(f"aorg-sandbox-proxy-lease-v1:{signing_secret}".encode("utf-8")).digest()


def _b64url_encode(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode("ascii")


def _b64url_decode(text: str) -> bytes | None:
    if not text:
        return None
    mod = len(text) % 4
    if mod == 1:
        return None
    padded = text + ("=" * ((4 - mod) % 4))
    try:
        return base64.urlsafe_b64decode(padded.encode("ascii"))
    except Exception:
        return None


def _create_signed_token(
    agent_name: str,
    thread_key: str,
    profile_cfg: dict[str, Any],
    key: bytes,
    ttl_sec: int,
) -> str:
    creds_payload: list[dict[str, Any]] = []
    for c in profile_cfg.get("credentials") or []:
        if not isinstance(c, dict):
            continue
        entry: dict[str, Any] = {
            "n": str(c.get("name") or ""),
            "h": [str(h) for h in (c.get("hosts") or [])],
            "hd": str(c.get("header") or "Authorization"),
            "s": "Bearer" if c.get("scheme") is None else str(c.get("scheme")),
        }
        if c.get("secret_env"):
            entry["se"] = str(c["secret_env"])
        creds_payload.append(entry)

    payload: dict[str, Any] = {
        "a": agent_name,
        "t": thread_key,
        "p": str(profile_cfg.get("name") or ""),
        "e": str(profile_cfg.get("egress") or "deny_all"),
        "exp": int(time.time()) + ttl_sec,
        "jti": secrets.token_hex(8),
    }
    allowed_hosts = [str(h) for h in (profile_cfg.get("allowed_hosts") or [])]
    if allowed_hosts:
        payload["h"] = allowed_hosts
    if creds_payload:
        payload["c"] = creds_payload

    payload_bytes = json.dumps(payload, separators=(",", ":"), ensure_ascii=True).encode("utf-8")
    signing_input = SIGNED_TOKEN_PREFIX + _b64url_encode(payload_bytes)
    sig = hmac.new(key, signing_input.encode("ascii"), hashlib.sha256).digest()
    return f"{signing_input}.{_b64url_encode(sig)}"


def _try_read_signed_token_expiry(token: str) -> int | None:
    if not token.startswith(SIGNED_TOKEN_PREFIX):
        return None
    rest = token[len(SIGNED_TOKEN_PREFIX) :]
    dot = rest.find(".")
    if dot <= 0:
        return None
    raw = _b64url_decode(rest[:dot])
    if raw is None:
        return None
    try:
        data = json.loads(raw.decode("utf-8"))
        exp = data.get("exp")
        return int(exp) if isinstance(exp, (int, float)) else None
    except Exception:
        return None


class SandboxEgressProxy:
    def __init__(
        self,
        bind_host: str = "127.0.0.1",
        port: int = 0,
        on_audit: Callable[[SandboxAuditEvent], None] | None = None,
        ssl_context: ssl.SSLContext | None = None,
        signing_secret: str | None = None,
        lease_ttl_sec: int = DEFAULT_LEASE_TTL_SEC,
        resolve_profile: Callable[[str], dict[str, Any] | None] | None = None,
    ) -> None:
        self._bind_host = bind_host
        self._on_audit = on_audit
        self._leases: dict[str, EgressProxyLease] = {}
        self._revoked_tokens: dict[str, int] = {}
        self._lock = threading.Lock()
        cleaned_secret = (signing_secret or "").strip()
        self._signing_key: bytes | None = _derive_signing_key(cleaned_secret) if cleaned_secret else None
        self._lease_ttl_sec = lease_ttl_sec if lease_ttl_sec > 0 else DEFAULT_LEASE_TTL_SEC
        self._resolve_profile = resolve_profile
        self._opener = (
            build_opener(_NoRedirectHandler, HTTPSHandler(context=ssl_context))
            if ssl_context is not None
            else _NO_REDIRECT_OPENER
        )
        parent = self

        class ProxyHandler(BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def log_message(self, fmt: str, *args: Any) -> None:
                return

            def _auth(self) -> EgressProxyLease | None:
                direct = (self.headers.get("X-Aorg-Proxy-Token") or "").strip()
                if direct:
                    return parent._resolve_lease_token(direct)
                raw = (self.headers.get("Proxy-Authorization") or self.headers.get("Authorization") or "").strip()
                if not raw:
                    return None
                parts = raw.split(" ", 1)
                if len(parts) != 2:
                    return None
                tok = None
                if parts[0].lower() == "basic":
                    try:
                        decoded = base64.b64decode(parts[1]).decode("utf-8")
                        tok = decoded.split(":", 1)[1] if ":" in decoded else decoded
                    except Exception:
                        return None
                elif parts[0].lower() == "bearer":
                    tok = parts[1].strip()
                if not tok:
                    return None
                return parent._resolve_lease_token(tok)

            def _send_text(self, status: int, body: str, extra: dict[str, str] | None = None) -> None:
                data = body.encode("utf-8")
                self.send_response(status)
                self.send_header("Content-Type", "text/plain; charset=utf-8")
                self.send_header("Content-Length", str(len(data)))
                for k, v in (extra or {}).items():
                    self.send_header(k, v)
                self.send_header("Connection", "close")
                self.end_headers()
                self.wfile.write(data)

            def do_CONNECT(self) -> None:  # noqa: N802
                lease = self._auth()
                if lease is None:
                    self._send_text(407, "Missing or revoked AutoOrg sandbox proxy lease token.", {"Proxy-Authenticate": 'Basic realm="AutoOrgSandbox"'})
                    return
                parsed_auth = parse_connect_authority(self.path)
                if parsed_auth is None:
                    self._send_text(400, f"Malformed CONNECT authority '{self.path}'.")
                    return
                host, port = parsed_auth
                if not is_host_allowed(lease.profile_cfg, host, port):
                    parent._emit("egress_deny", lease, f"CONNECT denied to {host}:{port}", {"host": host, "port": str(port), "method": "CONNECT"})
                    self._send_text(403, f"AutoOrg sandbox egress policy denied host '{host}'.")
                    return
                parent._emit("egress_allow", lease, f"CONNECT allowed to {host}:{port}", {"host": host, "port": str(port), "method": "CONNECT"})
                try:
                    up = socket.create_connection((host, port), timeout=15)
                except OSError as exc:
                    self._send_text(502, f"Upstream connect failed: {exc}")
                    return
                with up:
                    self.wfile.write(b"HTTP/1.1 200 Connection Established\r\n\r\n")
                    self.wfile.flush()
                    sockets = [self.connection, up]
                    open_readers = set(sockets)
                    while open_readers:
                        r, _, _ = select.select(list(open_readers), [], [], 30)
                        if not r:
                            break
                        for s in r:
                            chunk = s.recv(8192)
                            dst = up if s is self.connection else self.connection
                            if not chunk:
                                open_readers.discard(s)
                                try:
                                    dst.shutdown(socket.SHUT_WR)
                                except OSError:
                                    pass
                                continue
                            dst.sendall(chunk)

            def _handle_http(self) -> None:
                lease = self._auth()
                if lease is None:
                    self._send_text(407, "Missing or revoked AutoOrg sandbox proxy lease token.", {"Proxy-Authenticate": 'Basic realm="AutoOrgSandbox"'})
                    return

                target_url = self.path
                if target_url.startswith("/_aorg_gateway/"):
                    rest = target_url[len("/_aorg_gateway/") :]
                    slash = rest.find("/")
                    rule_name = unquote(rest[:slash] if slash >= 0 else rest)
                    upstream_path = rest[slash:] if slash >= 0 else "/"
                    rule = next(
                        (c for c in (lease.profile_cfg.get("credentials") or [])
                         if isinstance(c, dict) and str(c.get("name") or "").lower() == rule_name.lower()),
                        None,
                    )
                    if rule is None:
                        parent._emit("egress_deny", lease, f"Gateway denied unknown credential rule '{rule_name}'", {"rule": rule_name, "method": self.command})
                        self._send_text(403, f"Credential gateway rule '{rule_name}' is not authorized for this sandbox.")
                        return
                    req_host = (self.headers.get("X-Aorg-Target-Host") or "").strip() or str((rule.get("hosts") or [""])[0]).strip()
                    if req_host.startswith("*."):
                        self._send_text(400, "Wildcard credential rule requires an explicit X-Aorg-Target-Host header.")
                        return
                    requested_http = (self.headers.get("X-Aorg-Target-Scheme") or "").strip().lower() == "http"
                    scheme = "http" if requested_http else "https"
                    target_url = f"{scheme}://{req_host}{upstream_path}"
                    gp = urlsplit(target_url)
                    if requested_http and (gp.hostname or "").strip("[]").lower() not in ("127.0.0.1", "localhost", "::1"):
                        parent._emit("egress_deny", lease, f"Gateway denied plaintext HTTP downgrade to non-loopback host '{gp.hostname}' for rule '{rule_name}'", {"host": gp.hostname or "", "rule": rule_name, "method": self.command})
                        self._send_text(400, "X-Aorg-Target-Scheme: http is only permitted for loopback hosts; upstream credentials require HTTPS.")
                        return
                    gport = gp.port or (443 if gp.scheme == "https" else 80)
                    if not gp.hostname or not any(host_matches(str(h), gp.hostname, gport) for h in (rule.get("hosts") or [])):
                        parent._emit("egress_deny", lease, f"Gateway denied host '{gp.hostname}' for rule '{rule_name}'", {"host": gp.hostname or "", "rule": rule_name, "method": self.command})
                        self._send_text(403, f"Host '{gp.hostname}' is not permitted by credential rule '{rule_name}'.")
                        return

                parsed = urlsplit(target_url)
                if parsed.scheme not in ("http", "https") or not parsed.hostname:
                    self._send_text(400, f"Expected absolute HTTP/HTTPS URI (got '{target_url}').")
                    return
                host = parsed.hostname
                port = parsed.port or (443 if parsed.scheme == "https" else 80)
                if not is_host_allowed(lease.profile_cfg, host, port):
                    parent._emit("egress_deny", lease, f"{self.command} denied to {host}:{port}", {"host": host, "port": str(port), "method": self.command})
                    self._send_text(403, f"AutoOrg sandbox egress policy denied host '{host}'.")
                    return

                te = (self.headers.get("Transfer-Encoding") or "").lower()
                if "chunked" in te:
                    self._send_text(411, "Length Required (chunked Transfer-Encoding is not supported; supply Content-Length).")
                    return

                raw_cl = self.headers.get("Content-Length")
                length = 0
                if raw_cl is not None:
                    try:
                        length = int(raw_cl.strip())
                    except ValueError:
                        self._send_text(400, "Invalid Content-Length header.")
                        return
                    if length < 0:
                        self._send_text(400, "Invalid negative Content-Length header.")
                        return
                    if length > MAX_PROXY_BODY_BYTES:
                        self._send_text(413, f"Payload Too Large (max {MAX_PROXY_BODY_BYTES} bytes).")
                        return
                body = self.rfile.read(length) if length > 0 else None
                out_headers: dict[str, str] = {}
                for k, v in self.headers.items():
                    if k.lower() in (
                        "proxy-authorization", "proxy-connection", "connection", "transfer-encoding",
                        "x-aorg-proxy-token", "x-aorg-target-host", "x-aorg-target-scheme", "host", "content-length",
                    ):
                        continue
                    out_headers[k] = v

                rule = find_credential_rule(lease.profile_cfg, host, port)
                cred_name = ""
                if rule is not None:
                    secret = _resolve_secret(rule)
                    if secret:
                        header_name = str(rule.get("header") or "Authorization").strip()
                        raw_scheme = rule.get("scheme")
                        scheme = "Bearer" if raw_scheme is None else str(raw_scheme).strip()
                        if scheme.lower().startswith("basic:"):
                            user = scheme[6:]
                            encoded = base64.b64encode(f"{user}:{secret}".encode("utf-8")).decode("ascii")
                            out_headers[header_name] = f"Basic {encoded}"
                        else:
                            out_headers[header_name] = f"{scheme} {secret}" if scheme else secret
                        cred_name = str(rule.get("name") or "")

                parent._emit(
                    "egress_allow",
                    lease,
                    f"{self.command} {host}:{port}" + (f" (credential={cred_name})" if cred_name else ""),
                    {"host": host, "port": str(port), "method": self.command, "credential": cred_name},
                )

                req = Request(target_url, data=body, headers=out_headers, method=self.command)
                try:
                    with parent._opener.open(req, timeout=30) as resp:
                        rbody = resp.read()
                        self.send_response(resp.status)
                        for k, v in resp.headers.items():
                            if k.lower() in ("transfer-encoding", "connection", "content-length"):
                                continue
                            self.send_header(k, v)
                        self.send_header("Content-Length", str(len(rbody)))
                        self.send_header("Connection", "close")
                        self.end_headers()
                        self.wfile.write(rbody)
                except HTTPError as err:
                    rbody = err.read()
                    self.send_response(err.code)
                    for k, v in (err.headers.items() if err.headers else []):
                        if k.lower() in ("transfer-encoding", "connection", "content-length"):
                            continue
                        self.send_header(k, v)
                    self.send_header("Content-Length", str(len(rbody)))
                    self.send_header("Connection", "close")
                    self.end_headers()
                    self.wfile.write(rbody)
                except URLError as err:
                    self._send_text(502, f"Upstream error: {err}")

            do_GET = _handle_http
            do_POST = _handle_http
            do_PUT = _handle_http
            do_PATCH = _handle_http
            do_DELETE = _handle_http
            do_HEAD = _handle_http

        self._server = ThreadingHTTPServer((bind_host, port), ProxyHandler)
        self._server.daemon_threads = True
        self.port = int(self._server.server_address[1])
        self.bind_host = "127.0.0.1" if bind_host == "0.0.0.0" else bind_host
        self._thread = threading.Thread(target=self._server.serve_forever, daemon=True)
        self._thread.start()

    @property
    def uses_signed_tokens(self) -> bool:
        return self._signing_key is not None

    def _emit(self, kind: str, lease: EgressProxyLease, summary: str, attrs: dict[str, str]) -> None:
        if self._on_audit is not None:
            self._on_audit(SandboxAuditEvent(utc_now_iso(), kind, lease.agent_name, lease.thread_key, summary, attrs))

    def _resolve_lease_token(self, token: str) -> EgressProxyLease | None:
        if not token:
            return None
        with self._lock:
            if token in self._revoked_tokens:
                return None
            local = self._leases.get(token)
            if local is not None:
                return local
        return self._try_validate_signed_token(token)

    def _try_validate_signed_token(self, token: str) -> EgressProxyLease | None:
        if self._signing_key is None or not token.startswith(SIGNED_TOKEN_PREFIX):
            return None
        rest = token[len(SIGNED_TOKEN_PREFIX) :]
        dot = rest.find(".")
        if dot <= 0 or dot == len(rest) - 1 or "." in rest[dot + 1 :]:
            return None
        payload_b64 = rest[:dot]
        sig_b64 = rest[dot + 1 :]
        provided_sig = _b64url_decode(sig_b64)
        if provided_sig is None:
            return None
        signing_input = SIGNED_TOKEN_PREFIX + payload_b64
        expected_sig = hmac.new(self._signing_key, signing_input.encode("ascii"), hashlib.sha256).digest()
        if not hmac.compare_digest(provided_sig, expected_sig):
            return None
        payload_bytes = _b64url_decode(payload_b64)
        if payload_bytes is None:
            return None
        try:
            payload = json.loads(payload_bytes.decode("utf-8"))
        except Exception:
            return None
        if not isinstance(payload, dict):
            return None
        exp = payload.get("exp")
        if not isinstance(exp, (int, float)) or int(exp) <= int(time.time()):
            return None

        profile_name = str(payload.get("p") or "")
        local_profile = self._resolve_profile(profile_name) if (profile_name and self._resolve_profile) else None
        local_creds = (local_profile.get("credentials") or []) if isinstance(local_profile, dict) else []

        creds: list[dict[str, Any]] = []
        for c in payload.get("c") or []:
            if not isinstance(c, dict):
                continue
            cname = str(c.get("n") or "")
            local_rule = next(
                (r for r in local_creds if isinstance(r, dict) and str(r.get("name") or "").lower() == cname.lower()),
                None,
            )
            rule: dict[str, Any] = {
                "name": cname,
                "hosts": list(c.get("h") or []),
                "header": str(c.get("hd") or "Authorization"),
                "scheme": "" if c.get("s") is None else str(c.get("s")),
            }
            if c.get("se"):
                rule["secret_env"] = str(c["se"])
            if local_rule and local_rule.get("secret_value"):
                rule["secret_value"] = local_rule["secret_value"]
            creds.append(rule)

        profile_cfg: dict[str, Any] = {
            "name": profile_name,
            "egress": str(payload.get("e") or "deny_all"),
            "allowed_hosts": list(payload.get("h") or []),
            "credentials": creds,
        }
        return EgressProxyLease(token, str(payload.get("a") or ""), str(payload.get("t") or ""), profile_cfg)

    def register_lease(self, agent_name: str, thread_key: str, profile_cfg: dict[str, Any]) -> str:
        if self._signing_key is not None:
            tok = _create_signed_token(agent_name, thread_key, profile_cfg, self._signing_key, self._lease_ttl_sec)
        else:
            tok = "aorg_px_" + secrets.token_hex(20)
        with self._lock:
            self._leases[tok] = EgressProxyLease(tok, agent_name, thread_key, profile_cfg)
        return tok

    def revoke_lease(self, token: str) -> bool:
        with self._lock:
            removed = self._leases.pop(token, None) is not None
            if token.startswith(SIGNED_TOKEN_PREFIX):
                now = int(time.time())
                expired = [k for k, v in self._revoked_tokens.items() if v <= now]
                for k in expired:
                    self._revoked_tokens.pop(k, None)
                if token not in self._revoked_tokens:
                    exp = _try_read_signed_token_expiry(token) or (now + self._lease_ttl_sec)
                    self._revoked_tokens[token] = exp
                    return True
            return removed

    def build_proxy_url(self, token: str, host_override: str | None = None) -> str:
        return f"http://aorg:{token}@{host_override or self.bind_host}:{self.port}"

    def build_gateway_url(self, rule_name: str, host_override: str | None = None) -> str:
        return f"http://{host_override or self.bind_host}:{self.port}/_aorg_gateway/{quote(rule_name, safe='')}"

    def close(self) -> None:
        try:
            self._server.shutdown()
            self._server.server_close()
        except Exception:
            pass
