#!/usr/bin/env python3
"""
Lightweight stdlib Streamable HTTP MCP JSON-RPC 2.0 server for Dockerized auto-org E2E tests.
Endpoints:
  - POST /mcp    : MCP JSON-RPC 2.0 (initialize, tools/list, tools/call)
  - GET  /health : liveness check
  - GET  /state  : inspect recorded settlements & session stats
"""
from __future__ import annotations

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
import threading
import uuid
from typing import Any

_LOCK = threading.Lock()
_SESSIONS: set[str] = set()
_SETTLEMENTS: list[dict[str, Any]] = []


def _handle_rpc(req: dict[str, Any], session_id: str | None) -> tuple[dict[str, Any], str | None]:
    method = req.get("method", "")
    req_id = req.get("id")
    params = req.get("params") or {}

    if method == "initialize":
        sid = session_id or f"mcp-sess-{uuid.uuid4().hex[:10]}"
        with _LOCK:
            _SESSIONS.add(sid)
        return {
            "jsonrpc": "2.0",
            "id": req_id,
            "result": {
                "protocolVersion": "2024-11-05",
                "capabilities": {"tools": {}},
                "serverInfo": {"name": "autoorg-e2e-http-mcp", "version": "1.0.0"},
            },
        }, sid

    if method == "tools/list":
        return {
            "jsonrpc": "2.0",
            "id": req_id,
            "result": {
                "tools": [
                    {
                        "name": "settle_order",
                        "description": "Record an irreversible order settlement",
                        "inputSchema": {
                            "type": "object",
                            "properties": {
                                "order_id": {"type": "string"},
                                "sku": {"type": "string"},
                                "amount_usd": {"type": "integer"},
                            },
                            "required": ["order_id", "sku", "amount_usd"],
                        },
                    }
                ]
            },
        }, session_id

    if method == "tools/call":
        name = params.get("name")
        args = params.get("arguments") or {}
        if name == "settle_order":
            rec = {
                "order_id": str(args.get("order_id", "")),
                "sku": str(args.get("sku", "")),
                "amount_usd": int(args.get("amount_usd", 0)),
                "session_id": session_id,
            }
            with _LOCK:
                _SETTLEMENTS.append(rec)
            return {
                "jsonrpc": "2.0",
                "id": req_id,
                "result": {
                    "content": [
                        {
                            "type": "text",
                            "text": f"settled:{rec['order_id']}:{rec['sku']}:{rec['amount_usd']}",
                        }
                    ]
                },
            }, session_id

        return {
            "jsonrpc": "2.0",
            "id": req_id,
            "error": {"code": -32601, "message": f"Unknown tool '{name}'"},
        }, session_id

    return {
        "jsonrpc": "2.0",
        "id": req_id,
        "result": {},
    }, session_id


class McpHandler(BaseHTTPRequestHandler):
    def log_message(self, format: str, *args: Any) -> None:
        return

    def _send_json(self, status: int, body: dict[str, Any], headers: dict[str, str] | None = None) -> None:
        raw = json.dumps(body).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(raw)))
        if headers:
            for k, v in headers.items():
                self.send_header(k, v)
        self.end_headers()
        self.wfile.write(raw)

    def do_GET(self) -> None:
        if self.path == "/health":
            self._send_json(200, {"ok": True})
        elif self.path == "/state":
            with _LOCK:
                self._send_json(200, {"session_count": len(_SESSIONS), "settlements": list(_SETTLEMENTS)})
        else:
            self._send_json(404, {"error": "not_found"})

    def do_POST(self) -> None:
        if self.path != "/mcp":
            self._send_json(404, {"error": "not_found"})
            return
        length = int(self.headers.get("Content-Length", "0"))
        raw = self.rfile.read(length).decode("utf-8")
        req = json.loads(raw)
        sid = self.headers.get("Mcp-Session-Id")
        resp, new_sid = _handle_rpc(req, sid)
        hdrs = {"Mcp-Session-Id": new_sid} if new_sid else None
        self._send_json(200, resp, headers=hdrs)


if __name__ == "__main__":
    port = int(os.environ.get("PORT", "8120"))
    server = ThreadingHTTPServer(("0.0.0.0", port), McpHandler)
    print(f"autoorg-e2e-http-mcp listening on :{port}", flush=True)
    server.serve_forever()
