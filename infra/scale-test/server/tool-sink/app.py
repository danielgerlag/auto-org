"""
Zero-dependency external HTTP tool sink for `aorg-server` horizontal scale tests (k3s & ACA).
Implements declarative `[tools.InventoryApi]` and `[tools.PaymentApi]` HTTP endpoints and tracks
every `PaymentApi.capture` invocation and `Idempotency-Key` so the scale verifier can prove
exact once-only irreversible tool execution across scale-up, scale-down, retries, and SIGKILLs.
"""
from __future__ import annotations

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
import threading
import time
from typing import Any

_lock = threading.Lock()
_captures_by_key: dict[str, dict[str, Any]] = {}
_raw_capture_hits: int = 0
_idempotent_retries: int = 0
_inventory_calls: int = 0


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, format: str, *args: Any) -> None:
        return  # quiet under load

    def _send_json(self, code: int, payload: dict[str, Any]) -> None:
        raw = json.dumps(payload).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(raw)))
        self.send_header("Connection", "close")
        self.end_headers()
        self.wfile.write(raw)

    def do_GET(self) -> None:
        if self.path == "/healthz":
            self._send_json(200, {"ok": True})
            return
        if self.path == "/stats":
            with _lock:
                unique_captures = list(_captures_by_key.values())
                total_unique = len(unique_captures)
                total_usd = sum(int(c.get("amountUsd") or 0) for c in unique_captures)
                by_order: dict[str, int] = {}
                for c in unique_captures:
                    oid = f"{c.get('correlationId')}:{c.get('orderId')}:{c.get('amountUsd')}"
                    by_order[oid] = by_order.get(oid, 0) + 1
                dup_orders = [k for k, cnt in by_order.items() if cnt > 1]
                inv = _inventory_calls
                raw_hits = _raw_capture_hits
                idem_retries = _idempotent_retries
            self._send_json(200, {
                "totalCaptures": total_unique,
                "uniqueIdempotencyKeys": total_unique,
                "rawCaptureHits": raw_hits,
                "idempotentRetries": idem_retries,
                "duplicates": len(dup_orders),
                "duplicateOrders": dup_orders[:10],
                "totalCapturedUsd": total_usd,
                "inventoryCalls": inv,
            })
            return
        self._send_json(404, {"error": "not found"})

    def do_POST(self) -> None:
        global _inventory_calls, _raw_capture_hits, _idempotent_retries
        length = int(self.headers.get("Content-Length") or "0")
        raw = self.rfile.read(length) if length > 0 else b"{}"
        try:
            body = json.loads(raw.decode("utf-8")) if raw else {}
        except Exception:
            body = {}

        if self.path == "/reset":
            with _lock:
                _captures_by_key.clear()
                _raw_capture_hits = 0
                _idempotent_retries = 0
                _inventory_calls = 0
            self._send_json(200, {"ok": True, "reset": True})
            return

        if self.path.startswith("/inventory/"):
            with _lock:
                _inventory_calls += 1
            self._send_json(200, {"result": "OK"})
            return

        if self.path.startswith("/payment/"):
            args = body.get("args") or {}
            idem = self.headers.get("Idempotency-Key") or body.get("idempotencyKey") or f"no-key-{time.time_ns()}"
            corr = self.headers.get("X-AutoOrg-Correlation-Id") or body.get("correlationId") or ""
            order_id = str(args.get("order_id") or corr)
            amount = int(args.get("amount_usd") or 0)
            with _lock:
                _raw_capture_hits += 1
                if idem in _captures_by_key:
                    _idempotent_retries += 1
                else:
                    _captures_by_key[idem] = {
                        "idempotencyKey": idem,
                        "correlationId": corr,
                        "orderId": order_id,
                        "amountUsd": amount,
                        "ts": time.time(),
                    }
            self._send_json(200, {"result": f"CAPTURED:{order_id}:{amount}"})
            return

        self._send_json(404, {"error": f"unknown path {self.path}"})


if __name__ == "__main__":
    port = int(os.environ.get("PORT", "9000"))
    server = ThreadingHTTPServer(("0.0.0.0", port), Handler)
    print(f"tool-sink listening on :{port}", flush=True)
    server.serve_forever()
