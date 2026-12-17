# AUTO-GENERATED Plane 2 Zero-Logic Contracts — DO NOT EDIT
# Source Org: SelfTuningFraudDesk v1.0.0
from __future__ import annotations
from typing import Literal, Protocol, TypedDict

class SelfTuningFraudDeskNames:
    class Actors:
        FraudGateActor = "FraudGateActor"
    class Roles:
        RiskLead = "RiskLead"
    class RoleTasks:
        ReviewFraudCharge = "ReviewFraudCharge"
    class Memories:
        FraudPlaybook = "FraudPlaybook"

class OrgCallContext(TypedDict, total=False):
    correlation_id: str
    caller_principal: str
    idempotency_key: str | None

class TransactionSubmitted(TypedDict):
    tx_id: str
    amount_usd: int
    risk_score: float

class CurationApproved(TypedDict):
    tx_id: str
    rule_note: str

class TransactionSettled(TypedDict):
    tx_id: str
    status: str
    amount_usd: int

class ReviewFraudChargeContext(TypedDict):
    tx_id: str
    amount_usd: int

class ReviewFraudChargeResponse(TypedDict):
    approved: bool

class CardLedgerApiTool(Protocol):
    async def settle_charge(self, ctx: OrgCallContext, tx_id: str, amount_usd: int) -> str: ...

