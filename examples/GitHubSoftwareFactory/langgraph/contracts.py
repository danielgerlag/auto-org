# AUTO-GENERATED Plane 2 Zero-Logic Contracts — DO NOT EDIT
# Source Org: GitHubSoftwareFactory v0.1.0
from __future__ import annotations
from typing import Literal, Protocol, TypedDict

class GitHubSoftwareFactoryNames:
    class Actors:
        TriageActor = "TriageActor"
        PRGateActor = "PRGateActor"
    class Agents:
        BugFixerAgent = "BugFixerAgent"
        FeatureBuilderAgent = "FeatureBuilderAgent"
        ReviewerAgent = "ReviewerAgent"
    class Roles:
        Maintainer = "Maintainer"
    class Memories:
        FactoryAuditLog = "FactoryAuditLog"

WorkKind = Literal["Bug", "Feature"]

class OrgCallContext(TypedDict, total=False):
    correlation_id: str
    caller_principal: str
    idempotency_key: str | None

class OrgFile(TypedDict):
    id: str
    sha256: str
    media_type: str
    filename: str
    size_bytes: int

class GitHubIssueEvent(TypedDict):
    issue_id: str
    issue_number: int
    title: str
    body: str

class WorkInitialized(TypedDict):
    issue_id: str
    issue_number: int
    kind: WorkKind
    title: str
    body: str

class BugTaskAssigned(TypedDict):
    issue_id: str
    issue_number: int
    title: str
    body: str
    rev: int
    feedback: str

class FeatureTaskAssigned(TypedDict):
    issue_id: str
    issue_number: int
    title: str
    body: str
    rev: int
    feedback: str

class PatchSubmitted(TypedDict):
    issue_id: str
    rev: int
    diff_hash: str
    branch: str
    summary: str

class ReviewVerdict(TypedDict):
    issue_id: str
    rev: int
    diff_hash: str
    approved: bool
    notes: str

class IssueFinished(TypedDict):
    issue_id: str
    issue_number: int
    status: str
    detail: str

class GitWorkspaceTool(Protocol):
    async def list_files(self, ctx: OrgCallContext) -> str: ...
    async def read_file(self, ctx: OrgCallContext, path: str) -> str: ...
    async def write_file(self, ctx: OrgCallContext, path: str, content: str) -> str: ...
    async def git_diff(self, ctx: OrgCallContext) -> str: ...
    async def compute_diff_hash(self, ctx: OrgCallContext) -> str: ...

class TestRunnerTool(Protocol):
    async def run_tests(self, ctx: OrgCallContext, diff_hash: str) -> str: ...

class GitHubApiTool(Protocol):
    async def label_and_comment(self, ctx: OrgCallContext, issue_number: int, label: str, comment: str) -> str: ...
    async def push_branch_and_open_pr(self, ctx: OrgCallContext, issue_number: int, branch: str, title: str, body: str, diff_hash: str) -> str: ...

