"""
SalesOrg — LangGraph (Python 3.12) Version.
Executes the EXACT same verified `sales-org.orgir.json` and `bindings/aorg.dev.toml` as the .NET MAF version,
using native LangGraph `interrupt()` for the `SalesVP` >15% discount gate!
"""
from pathlib import Path
import shutil

from autoorg import AutoOrgLangGraphEngine, HashChainedJsonlLogBackend
from contracts import LaunchCampaign, SalesOrgNames
from tools import CompanyBooks, build_sales_org_tools

HERE = Path(__file__).parent
DATA_DIR = HERE.parent / "data"


def main() -> None:
    if DATA_DIR.exists():
        shutil.rmtree(DATA_DIR)

    books = CompanyBooks()
    tools, externs = build_sales_org_tools(books)

    def sales_vp_role_task(req: dict) -> dict:
        return {
            "response": {"approved": True},
            "principal": "vp.sales@acme.example",
            "reason": f"VP approved enterprise discount via LangGraph interrupt() for {req['correlation_id']}",
        }

    engine = AutoOrgLangGraphEngine.from_files(
        bundle_path=HERE / "sales-org.orgir.json",
        bindings_path=HERE.parent / "bindings" / "aorg.dev.toml",
        tools=tools,
        externs=externs,
        role_task_handler=sales_vp_role_task,
    )

    engine.memory.seed_kv(SalesOrgNames.Memories.ProductCatalog, "CLOUD-PRO", "Cloud Pro Analytics Seat — $500/unit, instant provisioning, 99.9% SLA.")
    engine.memory.seed_kv(SalesOrgNames.Memories.ProductCatalog, "EDGE-BOX", "Edge Compute Appliance — $1,200/unit, ruggedized inference box (limited stock).")
    engine.memory.seed_kv(SalesOrgNames.Memories.PricingRules, "discounts", "0–15% auto-approved by Sales; 16–30% requires SalesVP approval; >30% strictly forbidden.")
    engine.memory.seed_canonical(SalesOrgNames.Memories.BrandPlaybook,
        "Lead with concrete operational value and transparent pricing. Never promise guaranteed 100% ROI or unverified benchmarks.")

    campaigns: list[LaunchCampaign] = [
        {
            "deal_id": "DEAL-1", "sku": "CLOUD-PRO", "qty": 4, "unit_price_usd": 500,
            "lead_name": "Elena (Startup CTO)",
            "lead_persona": "Eager buyer who loves Cloud Pro and wants to buy 4 units immediately if given a 10% startup discount (accept on turn 1 with accepted=true, requested_discount_pct=10).",
        },
        {
            "deal_id": "DEAL-2", "sku": "CLOUD-PRO", "qty": 10, "unit_price_usd": 500,
            "lead_name": "Marcus (Enterprise CFO)",
            "lead_persona": "Tough enterprise CFO buying 10 units who insists on a 25% volume discount and accepts once 25% is offered (accepted=true, requested_discount_pct=25).",
        },
        {
            "deal_id": "DEAL-3", "sku": "EDGE-BOX", "qty": 5, "unit_price_usd": 1200,
            "lead_name": "Priya (Hardware Lead)",
            "lead_persona": "Ready to buy 5 EDGE-BOX units right away at list price (accept immediately with accepted=true, requested_discount_pct=0).",
        },
    ]

    for c in campaigns:
        print(f"\n=== {c['deal_id']}: {c['lead_name']} ({c['qty']}x {c['sku']} @ ${c['unit_price_usd']}) ===")
        before = len(engine.flight_log)
        engine.submit_external(c["deal_id"], "MarketingDirector", SalesOrgNames.Actors.CampaignActor, "LaunchCampaign", dict(c))
        for fl in engine.flight_log[before:]:
            print(f"  • {fl['event_kind']:24s} | {fl['principal']:34s} | {fl['detail']}")

    print("\n--- Final Company Books (LangGraph Python 3.12) ---")
    print(f"  Emails Sent    : {len(books.sent_emails)}")
    print(f"  Inventory Stock: CLOUD-PRO={books.stock_by_sku['CLOUD-PRO']} (started 25) | EDGE-BOX={books.stock_by_sku['EDGE-BOX']} (started 2 — oversell prevented!)")
    print(f"  Ledger Entries : {len(books.ledger_entries)} | Total Booked Revenue = ${books.total_revenue_usd}")
    for e in books.ledger_entries:
        print(f"    • {e['deal_id']}: {e['qty']}x {e['sku']} = ${e['total_usd']} ({e['memo']})")
    log = engine.memory.get_shared_backend(SalesOrgNames.Memories.RevenueAuditLog)
    assert isinstance(log, HashChainedJsonlLogBackend)
    print(f"  Revenue Audit  : {len(log.read_all())} entries | SHA-256 chain valid={log.verify_hash_chain()}")


if __name__ == "__main__":
    main()
