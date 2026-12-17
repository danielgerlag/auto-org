# AUTO-GENERATED Plane 2 Zero-Logic Contracts — DO NOT EDIT
# Source Org: SalesOrg v0.1.0
from __future__ import annotations
from typing import Literal, Protocol, TypedDict

class SalesOrgNames:
    class Actors:
        CampaignActor = "CampaignActor"
        SalesDealActor = "SalesDealActor"
        FinanceOrderActor = "FinanceOrderActor"
    class Agents:
        MarketingAgent = "MarketingAgent"
        SimulatedCustomerAgent = "SimulatedCustomerAgent"
        SalesAgent = "SalesAgent"
        FinanceAgent = "FinanceAgent"
    class Roles:
        SalesVP = "SalesVP"
    class RoleTasks:
        ApproveDiscount = "ApproveDiscount"
    class Memories:
        ProductCatalog = "ProductCatalog"
        PricingRules = "PricingRules"
        BrandPlaybook = "BrandPlaybook"
        RevenueAuditLog = "RevenueAuditLog"

class OrgCallContext(TypedDict, total=False):
    correlation_id: str
    caller_principal: str
    idempotency_key: str | None

class LaunchCampaign(TypedDict):
    deal_id: str
    sku: str
    qty: int
    unit_price_usd: int
    lead_name: str
    lead_persona: str

class CampaignBrief(TypedDict):
    deal_id: str
    sku: str
    qty: int
    unit_price_usd: int
    lead_name: str
    lead_persona: str

class CampaignEmailDraft(TypedDict):
    deal_id: str
    subject: str
    body: str

class OutboundEmail(TypedDict):
    deal_id: str
    sku: str
    qty: int
    unit_price_usd: int
    lead_name: str
    lead_persona: str
    subject: str
    body: str

class CustomerReply(TypedDict):
    deal_id: str
    message: str
    accepted: bool
    requested_discount_pct: int

class SalesPrompt(TypedDict):
    deal_id: str
    sku: str
    qty: int
    unit_price_usd: int
    lead_name: str
    customer_message: str
    requested_discount_pct: int
    turn: int

class SalesOffer(TypedDict):
    deal_id: str
    reply: str
    offered_discount_pct: int
    ready_to_close: bool

class OrderClosed(TypedDict):
    deal_id: str
    sku: str
    qty: int
    total_usd: int
    discount_pct: int
    lead_name: str

class FinanceCheckRequest(TypedDict):
    deal_id: str
    sku: str
    qty: int
    total_usd: int
    discount_pct: int
    available_stock: int

class FinanceVerification(TypedDict):
    deal_id: str
    approved: bool
    ledger_memo: str

class DealOutcome(TypedDict):
    deal_id: str
    status: str
    sku: str
    qty: int
    total_usd: int
    note: str

class ApproveDiscountContext(TypedDict):
    deal_id: str
    discount_pct: int

class ApproveDiscountResponse(TypedDict):
    approved: bool

class StockLookupTool(Protocol):
    async def check_stock(self, ctx: OrgCallContext, sku: str) -> int: ...

class EmailApiTool(Protocol):
    async def send_campaign_email(self, ctx: OrgCallContext, deal_id: str, lead_name: str, subject: str, body: str) -> str: ...

class InventoryApiTool(Protocol):
    async def decrement_stock(self, ctx: OrgCallContext, deal_id: str, sku: str, qty: int) -> str: ...

class LedgerApiTool(Protocol):
    async def post_revenue(self, ctx: OrgCallContext, deal_id: str, sku: str, qty: int, total_usd: int, memo: str) -> str: ...

class SalesOrgExterns(Protocol):
    async def calc_net_total(self, ctx: OrgCallContext, qty: int, unit_price_usd: int, discount_pct: int) -> int: ...

