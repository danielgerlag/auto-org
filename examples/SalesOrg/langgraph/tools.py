"""
Plane 3 Python Tool & Extern Adapters for `SalesOrg` (LangGraph target).
Mirrors `maf/SalesTools.cs`: simulated CompanyBooks (Stock, Ledger, Emails) + `calc_net_total` extern.
"""
from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any


@dataclass
class CompanyBooks:
    stock_by_sku: dict[str, int] = field(default_factory=lambda: {"CLOUD-PRO": 25, "EDGE-BOX": 2})
    sent_emails: list[dict[str, Any]] = field(default_factory=list)
    ledger_entries: list[dict[str, Any]] = field(default_factory=list)
    idempotency_cache: dict[str, str] = field(default_factory=dict)

    @property
    def total_revenue_usd(self) -> int:
        return sum(int(e["total_usd"]) for e in self.ledger_entries)


def build_sales_org_tools(books: CompanyBooks) -> tuple[dict[str, Any], dict[str, Any]]:
    def stock_lookup_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> int:
        assert op == "check_stock"
        return int(books.stock_by_sku.get(str(args["sku"]), 0))

    def email_api_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        assert op == "send_campaign_email"
        key = ctx.get("idempotency_key") or f"{args['deal_id']}:email"
        if key not in books.idempotency_cache:
            books.sent_emails.append(dict(args))
            books.idempotency_cache[key] = f"Sent campaign email to {args['lead_name']}: \"{args['subject']}\""
        return books.idempotency_cache[key]

    def inventory_api_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        assert op == "decrement_stock"
        key = ctx.get("idempotency_key") or f"{args['deal_id']}:stock"
        if key not in books.idempotency_cache:
            sku = str(args["sku"])
            qty = int(args["qty"])
            books.stock_by_sku[sku] = books.stock_by_sku.get(sku, 0) - qty
            books.idempotency_cache[key] = f"Decremented {sku} by {qty} (remaining={books.stock_by_sku[sku]})"
        return books.idempotency_cache[key]

    def ledger_api_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        assert op == "post_revenue"
        key = ctx.get("idempotency_key") or f"{args['deal_id']}:ledger"
        if key not in books.idempotency_cache:
            books.ledger_entries.append({**args, "idempotency_key": key})
            books.idempotency_cache[key] = f"Posted ${args['total_usd']} revenue for {args['deal_id']} ({args['qty']}x {args['sku']}) — {args['memo']}"
        return books.idempotency_cache[key]

    def calc_net_total(args: dict[str, Any]) -> int:
        qty = int(args["qty"])
        unit = int(args["unit_price_usd"])
        disc = int(args["discount_pct"])
        return max(0, round(qty * unit * (100 - disc) / 100.0))

    tools = {
        "StockLookup": stock_lookup_tool,
        "EmailApi": email_api_tool,
        "InventoryApi": inventory_api_tool,
        "LedgerApi": ledger_api_tool,
    }
    externs = {"calc_net_total": calc_net_total}
    return tools, externs
