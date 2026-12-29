#!/usr/bin/env python3
"""Standalone LiveTreasuryBank Web App + Streamable HTTP /mcp Server (Python 3 stdlib only)."""

from __future__ import annotations

import json
import os
import queue
import threading
import urllib.error
import urllib.parse
import urllib.request
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

PORT = int(os.environ.get("PORT", "3000"))
AORG_SERVER_URL = os.environ.get("AORG_SERVER_URL", "http://127.0.0.1:8080").rstrip("/")
INDEX_HTML = (Path(__file__).resolve().parent / "index.html").read_bytes()


def utc_now() -> str:
    return datetime.now(timezone.utc).isoformat()


def mcp_tool(name: str, description: str, *fields: str, read_only: bool = False) -> dict[str, Any]:
    return {
        "name": name,
        "description": description,
        "inputSchema": {
            "type": "object",
            "properties": {f: {"type": "integer" if f == "amount_usd" else "string"} for f in fields},
            "required": list(fields),
        },
        "annotations": {"readOnlyHint": read_only},
    }


MCP_TOOLS = [
    mcp_tool("get_account", "Read an account's current balance and status.", "account_id", read_only=True),
    mcp_tool("list_transfers", "List recent transfers involving an account.", "account_id", read_only=True),
    mcp_tool("show_transfer", "Show a transfer on the live board, if it isn't there yet.",
             "transfer_id", "from_account", "to_account", "amount_usd", "memo"),
    mcp_tool("post_note", "Post an analyst or system review note on a transfer.", "transfer_id", "author", "note"),
    mcp_tool("set_status", "Update a transfer's workflow status on the live board.", "transfer_id", "status", "detail"),
    mcp_tool("execute_transfer", "Irreversibly debit source account and credit destination account.",
             "transfer_id", "from_account", "to_account", "amount_usd", "memo"),
]


class TreasuryBankStore:
    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._accounts: dict[str, dict[str, Any]] = {
            "Operating": {"Id": "Operating", "Name": "Operating Checking", "BalanceUsd": 50_000},
            "Payroll": {"Id": "Payroll", "Name": "Payroll Disbursement", "BalanceUsd": 25_000},
            "VendorEscrow": {"Id": "VendorEscrow", "Name": "Vendor Escrow", "BalanceUsd": 12_000},
            "Reserve": {"Id": "Reserve", "Name": "Treasury Reserve", "BalanceUsd": 100_000},
        }
        self._transfers: list[dict[str, Any]] = []
        self._activity: list[dict[str, Any]] = []
        self._settled_idem_keys: set[str] = set()
        self._subscribers: set[queue.Queue[str]] = set()
        self._tx_seq = 0
        self._act_seq = 0

    def subscribe(self) -> queue.Queue[str]:
        q: queue.Queue[str] = queue.Queue()
        with self._lock:
            self._subscribers.add(q)
        return q

    def unsubscribe(self, q: queue.Queue[str]) -> None:
        with self._lock:
            self._subscribers.discard(q)

    def snapshot_json(self) -> str:
        with self._lock:
            return self._snapshot_json_locked()

    def _snapshot_json_locked(self) -> str:
        return json.dumps({
            "accounts": list(self._accounts.values()),
            "transfers": list(reversed(self._transfers)),
            "activity": list(reversed(self._activity[-40:])),
        })

    def _broadcast_locked(self) -> None:
        snap = self._snapshot_json_locked()
        for q in list(self._subscribers):
            q.put(snap)

    def _append_activity_locked(
        self, kind: str, caller: str, action: str, corr_id: str | None = None, idem_key: str | None = None
    ) -> None:
        self._act_seq += 1
        self._activity.append({
            "Seq": self._act_seq,
            "At": utc_now(),
            "CallerKind": kind,
            "Caller": caller,
            "Action": action,
            "CorrelationId": corr_id,
            "IdempotencyKey": idem_key,
        })

    def _find_account_locked(self, acct_id: str) -> dict[str, Any] | None:
        for k, v in self._accounts.items():
            if k.lower() == acct_id.lower():
                return v
        return None

    def record_activity(
        self, kind: str, caller: str, action: str, corr_id: str | None = None, idem_key: str | None = None
    ) -> None:
        with self._lock:
            self._append_activity_locked(kind, caller, action, corr_id, idem_key)
            self._broadcast_locked()

    def direct_deposit(self, account_id: str, amount_usd: int, note: str) -> bool:
        with self._lock:
            acct = self._find_account_locked(account_id)
            if acct is None:
                return False
            acct["BalanceUsd"] += amount_usd
            self._append_activity_locked("Human", "User", f"Deposited ${amount_usd:,} into {acct['Id']} ({note})")
            self._broadcast_locked()
            return True

    def _add_transfer_locked(
        self, tx_id: str, from_account: str, to_account: str, amount_usd: int, memo: str, status: str, detail: str
    ) -> None:
        self._transfers.append({
            "Id": tx_id,
            "FromAccount": from_account,
            "ToAccount": to_account,
            "AmountUsd": amount_usd,
            "Memo": memo,
            "Status": status,
            "Detail": detail,
            "CreatedAt": utc_now(),
            "Notes": [],
        })

    def create_user_transfer(self, from_account: str, to_account: str, amount_usd: int, memo: str) -> str:
        with self._lock:
            # An AI app chooses its own ids, so the next number can be taken.
            taken = {t["Id"] for t in self._transfers}
            self._tx_seq += 1
            while f"TX-{self._tx_seq:04d}" in taken:
                self._tx_seq += 1
            tx_id = f"TX-{self._tx_seq:04d}"
            self._add_transfer_locked(tx_id, from_account, to_account, amount_usd, memo, "SUBMITTED", "Sent to aorg-server")
            self._append_activity_locked(
                "Human", "User", f"Submitted {tx_id}: ${amount_usd:,} {from_account} → {to_account} ({memo})", tx_id
            )
            self._broadcast_locked()
            return tx_id

    def invoke_mcp_tool(
        self, tool_name: str, args: dict[str, Any], corr_id: str | None, idem_key: str | None
    ) -> tuple[str, bool]:
        with self._lock:
            is_error = False
            if tool_name == "get_account":
                acct = self._find_account_locked(str(args.get("account_id", "")))
                if acct is None:
                    text, is_error = f"Account '{args.get('account_id', '')}' not found.", True
                else:
                    text = f"{acct['Id']} ({acct['Name']}): balance=${acct['BalanceUsd']:,}"
                    self._append_activity_locked("MCP", "BankRead.get_account", f"Read {acct['Id']} (${acct['BalanceUsd']:,})", corr_id, idem_key)

            elif tool_name == "list_transfers":
                acct_id = str(args.get("account_id", ""))
                recent = [
                    f"{t['Id']}: ${t['AmountUsd']:,} {t['FromAccount']}->{t['ToAccount']} [{t['Status']}] '{t['Memo']}'"
                    for t in self._transfers
                    if t["FromAccount"].lower() == acct_id.lower() or t["ToAccount"].lower() == acct_id.lower()
                ][-5:]
                text = "\n".join(recent) if recent else f"No recent transfers for {acct_id}."
                self._append_activity_locked("MCP", "BankRead.list_transfers", f"Listed {len(recent)} transfer(s) for {acct_id}", corr_id, idem_key)

            elif tool_name == "show_transfer":
                # Transfers from this page are here already. Others start somewhere else, such as an AI app.
                tx_id = str(args.get("transfer_id", ""))
                text = f"{tx_id} is on the board."
                if all(t["Id"] != tx_id for t in self._transfers):
                    from_name, to_name = str(args.get("from_account", "")), str(args.get("to_account", ""))
                    amount, memo = int(args.get("amount_usd", 0)), str(args.get("memo", ""))
                    self._add_transfer_locked(tx_id, from_name, to_name, amount, memo, "RECEIVED", "Not sent from this page")
                    self._append_activity_locked("Actor", "TreasuryGateActor", f"Received {tx_id}: ${amount:,} {from_name} → {to_name} ({memo})", corr_id, idem_key)

            elif tool_name == "post_note":
                tx_id = str(args.get("transfer_id", ""))
                author = str(args.get("author", "") or "Agent")
                note = str(args.get("note", ""))
                for t in self._transfers:
                    if t["Id"] == tx_id:
                        t["Notes"].append({"Author": author, "Text": note, "At": utc_now()})
                        break
                text = f"Note recorded on {tx_id}."
                self._append_activity_locked("Agent", author, f"BankBoard.post_note({tx_id}): {note}", corr_id, idem_key)

            elif tool_name == "set_status":
                tx_id = str(args.get("transfer_id", ""))
                status = str(args.get("status", ""))
                detail = str(args.get("detail", ""))
                for t in self._transfers:
                    if t["Id"] == tx_id:
                        t["Status"] = status
                        t["Detail"] = detail
                        break
                text = f"Status for {tx_id} updated to {status}."
                self._append_activity_locked("Actor", "TreasuryGateActor", f"BankBoard.set_status({tx_id} → {status}): {detail}", corr_id, idem_key)

            elif tool_name == "execute_transfer":
                tx_id = str(args.get("transfer_id", ""))
                from_acct = self._find_account_locked(str(args.get("from_account", "")))
                to_acct = self._find_account_locked(str(args.get("to_account", "")))
                amount = int(args.get("amount_usd", 0))
                memo = str(args.get("memo", ""))

                if idem_key and idem_key in self._settled_idem_keys:
                    text = f"Idempotent replay ignored for {tx_id} (Idempotency-Key={idem_key})."
                    self._append_activity_locked("Actor", "BankSettlement.execute_transfer", text, corr_id, idem_key)
                elif from_acct is None or to_acct is None:
                    text, is_error = f"Invalid account(s): {args.get('from_account')} -> {args.get('to_account')}.", True
                elif from_acct["BalanceUsd"] < amount:
                    for t in self._transfers:
                        if t["Id"] == tx_id:
                            t["Status"], t["Detail"] = "FAILED", "Insufficient funds"
                    text = f"Insufficient funds in {from_acct['Id']}: balance=${from_acct['BalanceUsd']:,}, requested=${amount:,}."
                    self._append_activity_locked("Actor", "BankSettlement.execute_transfer", f"FAILED {tx_id}: {text}", corr_id, idem_key)
                else:
                    if idem_key:
                        self._settled_idem_keys.add(idem_key)
                    from_acct["BalanceUsd"] -= amount
                    to_acct["BalanceUsd"] += amount
                    matched = False
                    for t in self._transfers:
                        if t["Id"] == tx_id:
                            t["Status"] = "SETTLED"
                            t["Detail"] = f"Settled ${amount:,} ({memo})"
                            matched = True
                            break
                    if not matched:
                        self._add_transfer_locked(tx_id, from_acct["Id"], to_acct["Id"], amount, memo, "SETTLED", "Settled via MCP")
                    text = (
                        f"Settled {tx_id}: ${amount:,} {from_acct['Id']} -> {to_acct['Id']}. "
                        f"New balances: {from_acct['Id']}=${from_acct['BalanceUsd']:,}, {to_acct['Id']}=${to_acct['BalanceUsd']:,}."
                    )
                    self._append_activity_locked(
                        "Actor", "BankSettlement.execute_transfer",
                        f"SETTLED {tx_id}: ${amount:,} {from_acct['Id']} → {to_acct['Id']}", corr_id, idem_key
                    )
            else:
                text, is_error = f"Unknown tool '{tool_name}'.", True

            self._broadcast_locked()
            return text, is_error


BANK = TreasuryBankStore()


def _forward_transfer(tx_id: str, from_account: str, to_account: str, amount_usd: int, memo: str) -> None:
    body = json.dumps({
        "correlationId": tx_id,
        "payload": {
            "transfer_id": tx_id,
            "from_account": from_account,
            "to_account": to_account,
            "amount_usd": amount_usd,
            "memo": memo,
        },
    }).encode("utf-8")
    req = urllib.request.Request(
        f"{AORG_SERVER_URL}/v1/ingress/TreasuryGateActor/TransferRequested",
        data=body,
        headers={
            "Content-Type": "application/json",
            "X-Sender": "User",
            "X-Idempotency-Key": f"ingress-{tx_id}",
        },
        method="POST",
    )
    try:
        with urllib.request.urlopen(req, timeout=120) as resp:
            resp.read()
    except urllib.error.HTTPError as ex:
        err = ex.read().decode("utf-8", errors="replace")
        BANK.record_activity("System", "aorg-server", f"Ingress error ({ex.code}): {err}", tx_id)
    except Exception as ex:
        BANK.record_activity("System", "aorg-server", f"Could not reach aorg-server at {AORG_SERVER_URL}: {ex}", tx_id)


class Handler(BaseHTTPRequestHandler):
    def log_message(self, format: str, *args: Any) -> None:
        pass

    def _send_json(self, data: Any, status: int = 200, extra_headers: dict[str, str] | None = None) -> None:
        raw = data.encode("utf-8") if isinstance(data, str) else json.dumps(data).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(raw)))
        for k, v in (extra_headers or {}).items():
            self.send_header(k, v)
        self.end_headers()
        self.wfile.write(raw)

    def _read_json(self) -> dict[str, Any]:
        if "chunked" in self.headers.get("Transfer-Encoding", "").lower():
            raw = b""
            while size := int(self.rfile.readline().split(b";")[0], 16):
                raw += self.rfile.read(size)
                self.rfile.readline()
            self.rfile.readline()
        else:
            raw = self.rfile.read(int(self.headers.get("Content-Length", "0")))
        return json.loads((raw or b"{}").decode("utf-8"))

    def do_GET(self) -> None:
        if self.path in ("/", "/index.html"):
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(INDEX_HTML)))
            self.end_headers()
            self.wfile.write(INDEX_HTML)
        elif self.path == "/api/state":
            self._send_json(BANK.snapshot_json())
        elif self.path == "/events":
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Cache-Control", "no-cache")
            self.send_header("Connection", "keep-alive")
            self.end_headers()
            q = BANK.subscribe()
            try:
                self.wfile.write(f"data: {BANK.snapshot_json()}\n\n".encode("utf-8"))
                self.wfile.flush()
                while True:
                    snap = q.get()
                    self.wfile.write(f"data: {snap}\n\n".encode("utf-8"))
                    self.wfile.flush()
            except (BrokenPipeError, ConnectionResetError, OSError):
                pass
            finally:
                BANK.unsubscribe(q)
        elif self.path == "/api/role-tasks":
            try:
                with urllib.request.urlopen(f"{AORG_SERVER_URL}/v1/role-tasks/pending", timeout=5) as resp:
                    self._send_json(resp.read().decode("utf-8"), resp.status)
            except Exception as ex:
                self._send_json({"pending": [], "error": str(ex)})
        else:
            self._send_json({"error": "Not found"}, 404)

    def do_POST(self) -> None:
        body = self._read_json()

        if self.path == "/api/deposit":
            amount = int(body.get("amountUsd", 0))
            if amount <= 0:
                self._send_json({"error": "Amount must be positive."}, 400)
                return
            ok = BANK.direct_deposit(str(body.get("accountId", "")), amount, str(body.get("note") or "Manual deposit"))
            self._send_json({"ok": True} if ok else {"error": "Unknown account."}, 200 if ok else 404)

        elif self.path == "/api/transfers":
            from_acct = str(body.get("fromAccount", ""))
            to_acct = str(body.get("toAccount", ""))
            amount = int(body.get("amountUsd", 0))
            memo = str(body.get("memo") or "")
            if amount <= 0:
                self._send_json({"error": "Amount must be positive."}, 400)
                return
            if from_acct == to_acct:
                self._send_json({"error": "Source and destination accounts must differ."}, 400)
                return
            tx_id = BANK.create_user_transfer(from_acct, to_acct, amount, memo)
            threading.Thread(target=_forward_transfer, args=(tx_id, from_acct, to_acct, amount, memo), daemon=True).start()
            self._send_json({"transfer_id": tx_id}, 202)

        elif self.path.startswith("/api/role-tasks/") and self.path.endswith("/respond"):
            task_id = urllib.parse.unquote(self.path[len("/api/role-tasks/"):-len("/respond")])
            approved = bool(body.get("approved", False))
            payload = json.dumps({
                "response": {"approved": approved, "reason": "Web UI response"},
                "principal": "FinanceController (Web UI)",
            }).encode("utf-8")
            req = urllib.request.Request(
                f"{AORG_SERVER_URL}/v1/role-tasks/{urllib.parse.quote(task_id, safe='')}/respond",
                data=payload, headers={"Content-Type": "application/json"}, method="POST",
            )
            try:
                with urllib.request.urlopen(req, timeout=15) as resp:
                    text = resp.read().decode("utf-8")
                    BANK.record_activity("Role", "FinanceController", f"{'Approved' if approved else 'Rejected'} task {task_id}")
                    self._send_json(text, resp.status)
            except urllib.error.HTTPError as ex:
                self._send_json(ex.read().decode("utf-8", errors="replace"), ex.code)
            except Exception as ex:
                self._send_json({"ok": False, "error": str(ex)}, 502)

        elif self.path == "/mcp":
            rpc_id = body.get("id")
            method = str(body.get("method", ""))
            corr_id = self.headers.get("X-AutoOrg-Correlation-Id")
            idem_key = self.headers.get("Idempotency-Key")

            if rpc_id is None:
                # A notification, which gets no answer.
                self.send_response(202)
                self.send_header("Content-Length", "0")
                self.end_headers()
            elif method == "initialize":
                self._send_json({
                    "jsonrpc": "2.0", "id": rpc_id,
                    "result": {
                        "protocolVersion": "2024-11-05",
                        "capabilities": {"tools": {}},
                        "serverInfo": {"name": "LiveTreasuryBank", "version": "1.0.0"},
                    },
                }, extra_headers={"Mcp-Session-Id": "live-treasury-bank-session"})
            elif method == "tools/list":
                self._send_json({
                    "jsonrpc": "2.0", "id": rpc_id,
                    "result": {
                        "tools": MCP_TOOLS
                    },
                })
            elif method == "tools/call":
                params = body.get("params") or {}
                tool_name = str(params.get("name", ""))
                args = params.get("arguments") or {}
                text, is_error = BANK.invoke_mcp_tool(tool_name, args, corr_id, idem_key)
                self._send_json({
                    "jsonrpc": "2.0", "id": rpc_id,
                    "result": {"isError": is_error, "content": [{"type": "text", "text": text}]},
                })
            else:
                self._send_json({"jsonrpc": "2.0", "id": rpc_id, "error": {"code": -32601, "message": f"Unknown method '{method}'"}})
        else:
            self._send_json({"error": "Not found"}, 404)


if __name__ == "__main__":
    server = ThreadingHTTPServer(("127.0.0.1", PORT), Handler)
    print(f"LiveTreasuryBank Web App + MCP Server listening on http://127.0.0.1:{PORT}", flush=True)
    print(f"  Web UI : http://127.0.0.1:{PORT}/", flush=True)
    print(f"  MCP    : http://127.0.0.1:{PORT}/mcp", flush=True)
    print(f"  Org API: {AORG_SERVER_URL}", flush=True)
    server.serve_forever()
