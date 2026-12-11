# SalesOrg — Autonomous Marketing → Sales → Finance Organization

An end-to-end autonomous B2B sales organization with **simulated customer personas**, available on **both MAF (`.NET 10`) and LangGraph (`Python 3.12`)**:

1. **Marketing (`MarketingAgent` + `CampaignActor` + `ScreenCampaign` judge)**: Drafts personalized outbound emails grounded in `ProductCatalog` and `BrandPlaybook`, screened by a System-1 compliance judge before `CampaignActor` dispatches via `EmailApi`.
2. **Simulated Customers (`SimulatedCustomerAgent`)**: Roleplays realistic buyer personas (`Elena` eager startup CTO, `Marcus` tough enterprise CFO asking for 25% off, `Priya` ordering more than available stock).
3. **Sales (`SalesAgent` `thread_by(deal_id)` + `SalesDealActor` + `SalesVP` role)**: Negotiates across turns under `DiscountPolicy` (`<= 15%` auto-approved, `16–30%` requires `SalesVP` approval, `> 30%` forbidden).
4. **Finance & Stock (`FinanceAgent` + `FinanceOrderActor`)**: Checks real available inventory (`StockLookup.check_stock`), audits totals, and atomically updates `InventoryApi` + `LedgerApi` + SHA-256 `RevenueAuditLog` in the post-commit Outbox.

### Formally Verified Invariants (`sales-org.aorg`)
- `HighDiscountRequiresSalesVP` — no deal closes with `> 15%` discount without `SalesVP` approval.
- `NeverOverDiscount` — no deal ever closes above the `30%` cap.
- `NeverOversellStock` — ledger & stock never mutate unless stock covers `qty` and `FinanceAgent` verifies.
- `FinancialControls` policy — agents are statically denied direct access to `EmailApi`, `InventoryApi`, and `LedgerApi`.

## Run Locally

```bash
# MAF (.NET 10)
dotnet run --project examples/SalesOrg/maf

# LangGraph (Python 3.12)
src/langgraph/.venv/bin/python examples/SalesOrg/langgraph/app.py

# Visualize live via `aorg viz` (plugged into SalesOrgToolModule — zero viz code in Program.cs!)
dotnet build examples/SalesOrg/maf/SalesOrg.csproj
dotnet run --project src/core/AutoOrg.Cli -- viz examples/SalesOrg/sales-org.aorg \
  --bindings examples/SalesOrg/bindings/aorg.dev.toml \
  --tools-assembly examples/SalesOrg/maf/bin/Debug/net10.0/SalesOrg.dll --port 5189
```

### Sample Payloads to Paste in `aorg viz` (`http://127.0.0.1:5189`)

Paste any JSON payload below into the visualizer's dispatch input box and press **Enter** (`deal_id` is auto-generated; stock starts at `CLOUD-PRO=25`, `EDGE-BOX=2`):

**1. Auto-Approved Sale (10% discount → updates stock & ledger):**
```json
{"sku":"CLOUD-PRO","qty":4,"unit_price_usd":500,"lead_name":"Elena (Startup CTO)","lead_persona":"Eager buyer who accepts 4 CLOUD-PRO units at a 10% discount (accepted=true, requested_discount_pct=10)."}
```

**2. Interactive `SalesVP` Human Approval Gate (25% discount → pauses live in browser for Approve/Reject):**
```json
{"sku":"CLOUD-PRO","qty":10,"unit_price_usd":500,"lead_name":"Marcus (Enterprise CFO)","lead_persona":"Enterprise CFO buying 10 CLOUD-PRO units who insists on a 25% discount and accepts once offered (accepted=true, requested_discount_pct=25)."}
```

**3. Out-of-Stock Protection (`EDGE-BOX` only has 2 in stock → Finance rejects oversell):**
```json
{"sku":"EDGE-BOX","qty":5,"unit_price_usd":1200,"lead_name":"Priya (Hardware Lead)","lead_persona":"Ready to buy 5 EDGE-BOX units immediately at list price (accepted=true, requested_discount_pct=0)."}
```
