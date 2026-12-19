# SecurityScanner — Dual-Model GitHub Security Audit

Point this `auto-org` organization at any GitHub repository (`--repo owner/repo`) on either **MAF (`.NET 10`)** or **LangGraph (`Python 3.12`)**:

1. **Parallel Dual-Model Fan-Out (`ScanCoordinator`)**: Dispatches `ScanAssigned` to two independent Microsoft Foundry scanner agents:
   - **`KimiScannerAgent`** (`Kimi-K3.1-Pro`) — read-only `RepoWorkspace` audit
   - **`DeepSeekScannerAgent`** (`DeepSeek-V4-Flash`) — independent second-opinion read-only audit
2. **Barrier Join + Collation (`CollatorAgent`)**: Once **both** scanners have reported back, `ScanCoordinator` sends both reports to `CollatorAgent`, which deduplicates overlapping findings, drops false positives (with read-only `RepoWorkspace(read_file)` verification), and emits one `FilingCandidate` per confirmed security concern.
3. **Deterministic Issue Outbox (`policy ScannerSafetyPolicy`)**: Every agent is statically blocked from calling `GitHubIssues` directly (`deny agent(*) -> tool(GitHubIssues)`). Only `ScanCoordinator` opens GitHub issues in the post-commit idempotent outbox, capped at 10 issues per scan and formally verified offline.

## Prerequisites

- **Verify offline (`aorg verify`):** `.NET 10 SDK` only (zero cloud credentials).
- **Run live (`dotnet run` or `python`):**
  - `gh` CLI authenticated (`gh auth status`) with access to clone the target repo and open issues (use `--dry-run` to preview issues without creating them).
  - `FOUNDRY_ENDPOINT` in `.env` + `az login` (or `FOUNDRY_API_KEY`), with `Kimi-K3.1-Pro`, `DeepSeek-V4-Flash`, and `gpt-5.4-mini` deployments (update `bindings/aorg.dev.toml` if your Foundry deployment names differ).
- **Python runtime:** `pip install --pre autoorg-langgraph` (or activate `src/langgraph/.venv` when working from a clone).

## Core `.aorg` Spec (`scanner.aorg`)

```aorg
readonly tool RepoWorkspace {
  list_files() -> Str
  read_file(path: Str) -> Str
  search_code(query: Str) -> Str
}

irreversible tool GitHubIssues {
  open_issue(scan_id: Id, repo: Str, title: Str, body: Str, severity: Str) -> Str
}

policy ScannerSafetyPolicy {
  deny agent(*) -> tool(GitHubIssues)
}

verify SecurityScannerProofs {
  bounds { Id: {"SCAN-1"} max_mailboxes: 6 max_agent_steps: 4 }
  input ScanTrigger: ScanRequested -> ScanCoordinator

  effect GitHubIssues.open_issue from ScanCoordinator {
    invariant IssueRequiresBothScanners:
      state.kimi_done && state.deepseek_done && state.collation_started && state.issues_opened <= 10
  }

  for ScanCoordinator {
    invariant CollationRequiresBothScanners:
      collation_started implies (kimi_done && deepseek_done)
    invariant IssueCountWithinCap:
      issues_opened <= 10 && (issues_opened > 0 implies collation_started)
  }
}
```

## Run It

```bash
# Offline formal verification (no Azure or GitHub required)
aorg verify examples/SecurityScanner/scanner.aorg --fail-on-vacuity

# MAF (.NET 10) — preview collated issues first with --dry-run (Foundry direct)
dotnet run --project examples/SecurityScanner/maf -- --repo owner/repo --dry-run

# MAF (.NET 10) — GitHub Copilot SDK harness (`provider = "copilot_sdk"`)
dotnet run --project examples/SecurityScanner/maf -- --repo owner/repo --dry-run \
  --bindings examples/SecurityScanner/bindings/aorg.copilot.toml

# MAF (.NET 10) — open real GitHub issues
dotnet run --project examples/SecurityScanner/maf -- --repo owner/repo

# LangGraph (Python 3.12) — Foundry direct
python examples/SecurityScanner/langgraph/app.py --repo owner/repo --dry-run

# LangGraph (Python 3.12) — Deep Agents harness (`provider = "deepagents"` backed by Foundry)
python examples/SecurityScanner/langgraph/app.py --repo owner/repo --dry-run \
  --bindings examples/SecurityScanner/bindings/aorg.deepagents.toml

# Mission Control UI (`aorg-server` — no host code or `--mock-tools` needed!)
# Open http://127.0.0.1:8080/mission and submit ScanRequested(scan_id, repo) to ScanCoordinator.
# Prefix with SECURITY_SCANNER_DRY_RUN=1 to preview issues without creating them on GitHub.
SECURITY_SCANNER_DRY_RUN=1 dotnet run --project src/maf/AutoOrg.Server -- \
  --spec examples/SecurityScanner/scanner.aorg \
  --bindings examples/SecurityScanner/bindings/aorg.dev.toml \
  --ui --port 8080
```
