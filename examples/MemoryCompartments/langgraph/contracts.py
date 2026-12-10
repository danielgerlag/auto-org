# AUTO-GENERATED Plane 2 Zero-Logic Contracts — DO NOT EDIT
# Source Org: MemoryCompartments v0.1.0
from __future__ import annotations
from typing import Literal, Protocol, TypedDict

class MemoryCompartmentsNames:
    class Actors:
        IncidentGateActor = "IncidentGateActor"
    class Agents:
        TriageAgent = "TriageAgent"
        SecurityAgent = "SecurityAgent"
    class Roles:
        IncidentCommander = "IncidentCommander"
    class Memories:
        ServiceCatalog = "ServiceCatalog"
        RunbookArtifacts = "RunbookArtifacts"
        IncidentKnowledge = "IncidentKnowledge"
        ThreatIntelVault = "ThreatIntelVault"
        IncidentAuditLog = "IncidentAuditLog"

class OrgCallContext(TypedDict, total=False):
    correlation_id: str
    caller_principal: str
    idempotency_key: str | None

class AlertEvent(TypedDict):
    alert_id: str
    service: str
    summary: str

class TriageReport(TypedDict):
    alert_id: str
    service: str
    suspected_exploit: bool
    action_plan: str

class SecurityAssessment(TypedDict):
    alert_id: str
    confirmed_threat: bool
    mitigation: str

class IncidentClosed(TypedDict):
    alert_id: str
    outcome: str

