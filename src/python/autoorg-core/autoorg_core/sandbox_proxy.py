"""Host-side Zero-Secret Egress Credential Proxy for Python agent sandboxes."""
from __future__ import annotations

import base64
from dataclasses import dataclass
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import os
import secrets
import select
import socket
import threading
from typing import Any, Callable
from urllib.error import HTTPError, URLError
from urllib.parse import quote, unquote, urlsplit
from urllib.request import HTTPRedirectHandler, HTTPSHandler, Request, build_opener
import ssl

from .sandbox import SandboxAuditEvent, utc_now_iso

MAX_PROXY_BODY_BYTES = 10 * 1024 * 1024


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


class SandboxEgressProxy:
    def __init__(
        self,
        bind_host: str = "127.0.0.1",
        port: int = 0,
        on_audit: Callable[[SandboxAuditEvent], None] | None = None,
        ssl_context: ssl.SSLContext | None = None,
    ) -> None:
        self._bind_host = bind_host
        self._on_audit = on_audit
        self._leases: dict[str, EgressProxyLease] = {}
        self._lock = threading.Lock()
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
                    with parent._lock:
                        return parent._leases.get(direct)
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
                with parent._lock:
                    return parent._leases.get(tok)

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

    def _emit(self, kind: str, lease: EgressProxyLease, summary: str, attrs: dict[str, str]) -> None:
        if self._on_audit is not None:
            self._on_audit(SandboxAuditEvent(utc_now_iso(), kind, lease.agent_name, lease.thread_key, summary, attrs))

    def register_lease(self, agent_name: str, thread_key: str, profile_cfg: dict[str, Any]) -> str:
        tok = "aorg_px_" + secrets.token_hex(20)
        with self._lock:
            self._leases[tok] = EgressProxyLease(tok, agent_name, thread_key, profile_cfg)
        return tok

    def revoke_lease(self, token: str) -> bool:
        with self._lock:
            return self._leases.pop(token, None) is not None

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
