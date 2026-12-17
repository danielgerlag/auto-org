# AUTO-GENERATED Plane 2 Zero-Logic Contracts — DO NOT EDIT
# Source Org: MicroSaaSCompany v0.1.0
from __future__ import annotations
from typing import Literal, Protocol, TypedDict

class MicroSaaSCompanyNames:
    class Actors:
        SupportDeskActor = "SupportDeskActor"
        ReleaseGateActor = "ReleaseGateActor"
        CampaignGateActor = "CampaignGateActor"
        FinanceTreasuryActor = "FinanceTreasuryActor"
    class Agents:
        SupportAgent = "SupportAgent"
        EngineerAgent = "EngineerAgent"
        MarketingAgent = "MarketingAgent"
    class Roles:
        TechLead = "TechLead"
        Founder = "Founder"
    class RoleTasks:
        ApproveRelease = "ApproveRelease"
        ApproveSpend = "ApproveSpend"
    class Memories:
        CustomerPiiStore = "CustomerPiiStore"
        ProductKnowledge = "ProductKnowledge"
        BrandGuidelines = "BrandGuidelines"
        OrgAuditLog = "OrgAuditLog"

class OrgCallContext(TypedDict, total=False):
    correlation_id: str
    caller_principal: str
    idempotency_key: str | None

class CustomerInbound(TypedDict):
    ticket_id: str
    customer_email: str
    message: str
    requested_refund_usd: int

class SupportPrompt(TypedDict):
    ticket_id: str
    message: str
    requested_refund_usd: int

class FeatureBrief(TypedDict):
    ticket_id: str
    feature_name: str
    spec_summary: str

class RefundRequest(TypedDict):
    ticket_id: str
    amount_usd: int
    reason: str

class ReleaseCandidate(TypedDict):
    ticket_id: str
    feature_name: str
    diff_summary: str
    build_hash: str

class FeatureShipped(TypedDict):
    ticket_id: str
    feature_name: str
    release_notes: str

class CampaignProposal(TypedDict):
    ticket_id: str
    channel: str
    headline: str
    ad_spend_usd: int

class BudgetRequest(TypedDict):
    ticket_id: str
    kind: str
    amount_usd: int
    detail: str

class BudgetDecision(TypedDict):
    ticket_id: str
    kind: str
    approved: bool
    amount_usd: int
    note: str

class CompanyOutcome(TypedDict):
    ticket_id: str
    department: str
    status: str
    detail: str

class ApproveReleaseContext(TypedDict):
    ticket_id: str
    build_hash: str

class ApproveReleaseResponse(TypedDict):
    approved: bool

class ApproveSpendContext(TypedDict):
    ticket_id: str
    kind: str

class ApproveSpendResponse(TypedDict):
    approved: bool

class CodeWorkspaceTool(Protocol):
    async def read_roadmap(self, ctx: OrgCallContext) -> str: ...

class CiRunnerTool(Protocol):
    async def run_tests(self, ctx: OrgCallContext, build_hash: str) -> bool: ...

class TreasuryLookupTool(Protocol):
    async def get_available_budget_usd(self, ctx: OrgCallContext) -> int: ...

class DeployApiTool(Protocol):
    async def deploy_release(self, ctx: OrgCallContext, ticket_id: str, feature_name: str, build_hash: str) -> str: ...

class PaymentApiTool(Protocol):
    async def issue_refund(self, ctx: OrgCallContext, ticket_id: str, amount_usd: int, reason: str) -> str: ...

class AdPlatformApiTool(Protocol):
    async def launch_campaign(self, ctx: OrgCallContext, ticket_id: str, channel: str, headline: str, ad_spend_usd: int) -> str: ...

