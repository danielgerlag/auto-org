#!/usr/bin/env python3
"""
Lightweight stdlib stdio MCP JSON-RPC 2.0 server for Dockerized auto-org E2E tests.
Runs via `docker exec -i <container> python3 /app/stdio_mcp_server.py` (or locally with `python3`).
Exposes `lookup_catalog(sku)` returning "enterprise", "standard", or "blocked".
"""
from __future__ import annotations

import json
import sys

CATALOG = {
    "PRO-SEAT": "standard",
    "ENT-CLUSTER": "enterprise",
    "RESTRICTED-SKU": "blocked",
}


def main() -> None:
    for line in sys.stdin:
        s = line.strip()
        if not s:
            continue
        req = json.loads(s)
        method = req.get("method", "")
        req_id = req.get("id")
        params = req.get("params") or {}

        if req_id is None:
            # Notification (e.g. notifications/initialized)
            continue

        if method == "initialize":
            resp = {
                "jsonrpc": "2.0",
                "id": req_id,
                "result": {
                    "protocolVersion": "2024-11-05",
                    "capabilities": {"tools": {}},
                    "serverInfo": {"name": "autoorg-e2e-stdio-mcp", "version": "1.0.0"},
                },
            }
        elif method == "tools/list":
            resp = {
                "jsonrpc": "2.0",
                "id": req_id,
                "result": {
                    "tools": [
                        {
                            "name": "lookup_catalog",
                            "description": "Look up product tier by SKU",
                            "inputSchema": {
                                "type": "object",
                                "properties": {"sku": {"type": "string"}},
                                "required": ["sku"],
                            },
                        }
                    ]
                },
            }
        elif method == "tools/call":
            name = params.get("name")
            args = params.get("arguments") or {}
            if name == "lookup_catalog":
                sku = str(args.get("sku", ""))
                tier = CATALOG.get(sku, "standard")
                resp = {
                    "jsonrpc": "2.0",
                    "id": req_id,
                    "result": {"content": [{"type": "text", "text": tier}]},
                }
            else:
                resp = {
                    "jsonrpc": "2.0",
                    "id": req_id,
                    "error": {"code": -32601, "message": f"Unknown tool '{name}'"},
                }
        else:
            resp = {"jsonrpc": "2.0", "id": req_id, "result": {}}

        sys.stdout.write(json.dumps(resp) + "\n")
        sys.stdout.flush()


if __name__ == "__main__":
    main()
