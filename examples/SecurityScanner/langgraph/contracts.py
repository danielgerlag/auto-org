# AUTO-GENERATED Plane 2 Zero-Logic Contracts — DO NOT EDIT
# Source Org: SecurityScanner v0.1.0
from __future__ import annotations
from typing import Literal, Protocol, TypedDict

class SecurityScannerNames:
    class Actors:
        ScanCoordinator = "ScanCoordinator"
    class Agents:
        KimiScannerAgent = "KimiScannerAgent"
        DeepSeekScannerAgent = "DeepSeekScannerAgent"
        CollatorAgent = "CollatorAgent"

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

class ScanRequested(TypedDict):
    scan_id: str
    repo: str

class ScanAssigned(TypedDict):
    scan_id: str
    repo: str

class KimiReport(TypedDict):
    scan_id: str
    repo: str
    findings: str

class DeepSeekReport(TypedDict):
    scan_id: str
    repo: str
    findings: str

class CollateFindings(TypedDict):
    scan_id: str
    repo: str
    kimi_findings: str
    deepseek_findings: str

class FilingCandidate(TypedDict):
    scan_id: str
    title: str
    body: str
    severity: str

class CollationFinished(TypedDict):
    scan_id: str
    summary: str

class ScanCompleted(TypedDict):
    scan_id: str
    repo: str
    issues_opened: int
    summary: str

class RepoWorkspaceTool(Protocol):
    async def list_files(self, ctx: OrgCallContext, repo: str) -> str: ...
    async def read_file(self, ctx: OrgCallContext, repo: str, path: str) -> str: ...
    async def search_code(self, ctx: OrgCallContext, repo: str, query: str) -> str: ...

class GitHubIssuesTool(Protocol):
    async def open_issue(self, ctx: OrgCallContext, scan_id: str, repo: str, title: str, body: str, severity: str) -> str: ...

