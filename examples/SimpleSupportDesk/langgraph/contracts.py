# AUTO-GENERATED Plane 2 Zero-Logic Contracts — DO NOT EDIT
# Source Org: SimpleSupportDesk v0.1.0
from __future__ import annotations
from typing import Literal, Protocol, TypedDict

class SimpleSupportDeskNames:
    class Actors:
        RefundGateActor = "RefundGateActor"
    class Agents:
        SupportAgent = "SupportAgent"
    class Roles:
        Manager = "Manager"
    class RoleTasks:
        ApproveRefund = "ApproveRefund"
    class Memories:
        SupportPolicy = "SupportPolicy"
        FaqLessons = "FaqLessons"
        AuditLog = "AuditLog"

class OrgCallContext(TypedDict, total=False):
    correlation_id: str
    caller_principal: str
    idempotency_key: str | None

class CustomerTicket(TypedDict):
    ticket_id: str
    body: str

class DraftResolution(TypedDict):
    ticket_id: str
    reply: str
    refund_usd: int

class TicketResolved(TypedDict):
    ticket_id: str
    reply: str
    refund_usd: int

class ApproveRefundContext(TypedDict):
    ticket_id: str
    amount_usd: int

class ApproveRefundResponse(TypedDict):
    approved: bool
    reason: str

class PaymentApiTool(Protocol):
    async def issue_refund(self, ctx: OrgCallContext, ticket_id: str, amount_usd: int) -> str: ...

