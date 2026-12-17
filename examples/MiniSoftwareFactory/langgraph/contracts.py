# AUTO-GENERATED Plane 2 Zero-Logic Contracts — DO NOT EDIT
# Source Org: MiniSoftwareFactory v0.1.0
from __future__ import annotations
from typing import Literal, Protocol, TypedDict

class MiniSoftwareFactoryNames:
    class Actors:
        IntakeActor = "IntakeActor"
        CoordinatorActor = "CoordinatorActor"
        MergeGateActor = "MergeGateActor"
        ReleaseActor = "ReleaseActor"
    class Agents:
        CoderAgent = "CoderAgent"
        AdversarialReviewerAgent = "AdversarialReviewerAgent"
    class Roles:
        TechLead = "TechLead"
    class RoleTasks:
        ApprovePatch = "ApprovePatch"
    class Memories:
        ArchitectureRules = "ArchitectureRules"
        EngineeringLessons = "EngineeringLessons"
        ReleaseAuditLog = "ReleaseAuditLog"
        SecretSigningVault = "SecretSigningVault"

RiskLevel = Literal["Low", "High"]
CIStatus = Literal["Passed", "Failed"]

class OrgCallContext(TypedDict, total=False):
    correlation_id: str
    caller_principal: str
    idempotency_key: str | None

class InboundIssue(TypedDict):
    task_id: str
    body: str

class TaskInitialized(TypedDict):
    task_id: str
    spec: str
    risk: RiskLevel

class TaskAssigned(TypedDict):
    task_id: str
    spec: str
    risk: RiskLevel
    rev: int
    feedback: str

class PatchSubmitted(TypedDict):
    task_id: str
    rev: int
    diff_hash: str
    summary: str

class ReviewVerdict(TypedDict):
    task_id: str
    rev: int
    diff_hash: str
    approved: bool
    notes: str

class RetryRequested(TypedDict):
    task_id: str
    notes: str

class MergeReady(TypedDict):
    task_id: str
    diff_hash: str
    risk: RiskLevel

class ProdDeployed(TypedDict):
    task_id: str
    diff_hash: str

class ApprovePatchContext(TypedDict):
    task_id: str
    diff_hash: str

class ApprovePatchResponse(TypedDict):
    approved: bool
    reason: str

class WorkspaceSandboxTool(Protocol):
    async def read_code(self, ctx: OrgCallContext, path: str) -> str: ...
    async def write_code(self, ctx: OrgCallContext, path: str, content: str) -> str: ...
    async def compute_hash(self, ctx: OrgCallContext) -> str: ...

class CISuiteRunnerTool(Protocol):
    async def run_dotnet_tests(self, ctx: OrgCallContext, diff_hash: str) -> str: ...

class ProdDeployerTool(Protocol):
    async def deploy_prod(self, ctx: OrgCallContext, diff_hash: str) -> str: ...

