---
title: "Tutorial: GitHub Software Factory"
description: Build a formally verified autonomous GitHub issue-to-PR software factory with tool mapping across MAF (.NET 10) and LangGraph (Python 3.12).
---

# Tutorial: GitHub Software Factory

In this tutorial you will walk through **`examples/GitHubSoftwareFactory`**—an autonomous software factory wired to a **real GitHub repository** that triages incoming issues, routes bugs vs. features to specialized agents, runs real unit tests, enforces cross-vendor code review, and opens verified Pull Requests on **both MAF (`.NET 10`) and LangGraph (`Python 3.12`)**.

---

## Architecture at a Glance

```text
  GitHub Issue ──► TriageActor ──► ScreenIssue (gpt-4.1-nano Judge)
                      │
        ┌─────────────┼─────────────────┐
        ▼             ▼                 ▼
   triage:blocked  triage:bug      triage:feature
   (stop & comment)   │                 │
                      ▼                 ▼
                BugFixerAgent   FeatureBuilderAgent   (gpt-6.2-sol · GitWorkspace R/W)
                      └────────┬────────┘
                               ▼
                         PRGateActor ──► TestRunner.run_tests(diff_hash)
                               │ (Passed)
                               ▼
                        ReviewerAgent  (DeepSeek-V4-Flash · GitWorkspace Read-Only)
                               │ (approved on exact diff_hash)
                               ▼
                  GitHubApi.push_branch_and_open_pr()  (Post-Commit Outbox Only!)
```

---

## Step 1 — Declare Tools, Attenuation & Safety Law (`github-factory.aorg`)

Define your tools, agent capability boundaries, and formal PR safety invariant once in `.aorg`:

```aorg
tool GitWorkspace {
  effect: sandboxed_mutating
  op list_files() -> Str
  op read_file(path: Str) -> Str
  op write_file(path: Str, content: Str) -> Str
  op git_diff() -> Str
  op compute_diff_hash() -> Hash
}

tool TestRunner {
  effect: sandboxed_mutating
  op run_tests(diff_hash: Hash) -> Str
}

tool GitHubApi {
  effect: external_irreversible
  op label_and_comment(issue_number: Int, label: Str, comment: Str) -> Str
  op push_branch_and_open_pr(issue_number: Int, branch: Str, title: Str, body: Str, diff_hash: Hash) -> Str
}

// Capability attenuation: builders get R/W workspace; reviewer gets read-only diff access!
agent BugFixerAgent       { tools: [GitWorkspace] }
agent FeatureBuilderAgent { tools: [GitWorkspace] }
agent ReviewerAgent       { tools: [GitWorkspace(read_file, git_diff, compute_diff_hash)] }

// Security firewall: NO agent may ever push branches, open PRs, or comment on GitHub!
policy GitHubSafetyPolicy {
  deny agent(*) -> tool(GitHubApi)
}

verify GitHubFactoryProofs {
  bounds { Id: {"I1"} Hash: {"H1", "H2"} rev: {1, 2} run_tests: {"Passed", "Failed"} MaxMailboxes: {5} MaxAgentSteps: {3} }
  world_emit GitHubWebhook : GitHubIssueEvent -> TriageActor

  invariant NeverOpenPrWithoutVerifiedTestsAndReview:
    always forall g in PRGateActor:
      g.pr_opened implies (g.tests_ok && g.review_ok && g.pr_hash == g.test_hash && g.pr_hash == g.review_hash)
}
```

Verify the spec and build the shared Plane 1 `OrgBundle` + Python contracts:

```bash
dotnet run --project src/core/AutoOrg.Cli -- verify examples/GitHubSoftwareFactory/github-factory.aorg
dotnet run --project src/core/AutoOrg.Cli -- build examples/GitHubSoftwareFactory/github-factory.aorg \
  -o examples/GitHubSoftwareFactory/langgraph/github-factory.orgir.json
dotnet run --project src/core/AutoOrg.Cli -- contracts examples/GitHubSoftwareFactory/github-factory.aorg \
  --lang python -o examples/GitHubSoftwareFactory/langgraph/contracts.py
```

---

## Step 2 — Map `.aorg` Tools in MAF (`.NET 10`) vs. LangGraph (`Python 3.12`)

Every `.aorg` `tool` maps 1:1 to a thin adapter—**zero routing, retry, or security logic lives in your tool code**:

| `.aorg` Tool | MAF (`.NET 10`) | LangGraph (`Python 3.12`) | Who Can Call It |
| :--- | :--- | :--- | :--- |
| `tool GitWorkspace` | `IGitWorkspaceTool` (Roslyn-generated) | `tools["GitWorkspace"]` callable | Builders (all 5 ops); Reviewer (3 read-only ops) |
| `tool TestRunner` | `ITestRunnerTool` (Roslyn-generated) | `tools["TestRunner"]` callable | `PRGateActor` (pre-commit) |
| `tool GitHubApi` | `IGitHubApiTool` (Roslyn-generated) | `tools["GitHubApi"]` callable | `TriageActor` & `PRGateActor` **post-commit Outbox only** |

### Option A: MAF (`.NET 10` — `maf/GitHubTools.cs` & `maf/Program.cs`)

Implement the compiler-generated Plane 2 interfaces and hand them to `TypedContractBridge.AdaptTool<T>()`:

```csharp
public sealed class GitHubApiToolAdapter(RepoClonePool pool) : IGitHubApiTool
{
    public Task<string> PushBranchAndOpenPrAsync(
        OrgCallContext ctx, int issueNumber, string branch, string title, string body, string diffHash, CancellationToken ct = default)
    {
        // Executed post-commit from Outbox with deterministic `ctx.IdempotencyKey`!
        var dir = pool.EnsureClone(ctx.CorrelationId);
        // git checkout -b ..., git commit, git push, gh pr create ...
        return Task.FromResult(prUrl);
    }
}

IOrgToolAdapter[] tools =
[
    TypedContractBridge.AdaptTool<IGitWorkspaceTool>(new GitWorkspaceToolAdapter(clonePool)),
    TypedContractBridge.AdaptTool<ITestRunnerTool>(new TestRunnerToolAdapter(clonePool)),
    TypedContractBridge.AdaptTool<IGitHubApiTool>(new GitHubApiToolAdapter(clonePool))
];

var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, foundry, tools, new AutoApproveHumanHandler());
await engine.SubmitExternalAsync("GH-1", "GitHubWebhook", GitHubSoftwareFactoryNames.Actors.TriageActor,
    nameof(GitHubIssueEvent), new GitHubIssueEvent("GH-1", 1, title, body).ToPayload());
```

### Option B: LangGraph (`Python 3.12` — `langgraph/tools.py` & `langgraph/app.py`)

Wire each tool name to a `(op, ctx, args)` handler—`AutoOrgLangGraphEngine` exposes only the allowed ops to each agent's LLM tool schema:

```python
def github_api_tool(op: str, ctx: dict, args: dict) -> str:
    if op == "push_branch_and_open_pr":
        idem = ctx["idempotency_key"]  # Deterministic post-commit Outbox key!
        # git checkout -b ..., git commit, git push, gh pr create ...
        return pr_url

engine = AutoOrgLangGraphEngine.from_files(
    bundle_path="github-factory.orgir.json",
    bindings_path="../bindings/aorg.dev.toml",
    tools={
        "GitWorkspace": git_workspace_tool,
        "TestRunner": test_runner_tool,
        "GitHubApi": github_api_tool,
    },
)

engine.submit_external("GH-2", "GitHubWebhook", GitHubSoftwareFactoryNames.Actors.TriageActor,
    "GitHubIssueEvent", {"issue_id": "GH-2", "issue_number": 2, "title": title, "body": body})
```

---

## Step 3 — Connect to a GitHub Repo & Run Live

Point either runtime at any GitHub repository where your `gh` CLI has push + PR permissions (for example a test repo with a Bug issue, a Feature issue, and a Prompt-Injection issue):

```bash
# Run MAF (.NET 10) on Issue #1 (Bug -> BugFixerAgent -> unittest -> DeepSeek review -> PR)
dotnet run --project examples/GitHubSoftwareFactory/maf -- \
  --repo <owner>/<repo> --issue 1

# Run LangGraph (Python 3.12) on Issue #2 (Feature -> FeatureBuilderAgent -> PR) & Issue #3 (Injection -> Blocked)
src/langgraph/.venv/bin/python examples/GitHubSoftwareFactory/langgraph/app.py \
  --repo <owner>/<repo> --issue 2 --issue 3

# Inspect the real PRs and triage labels created on GitHub
gh pr list --repo <owner>/<repo>
gh issue list --repo <owner>/<repo>
```

---

## Step 4 — Dispatch Real GitHub Issues Live via `aorg viz`

`aorg viz` supports dynamic Plane 3 tool plugins via `--tools-assembly <dll>` (`IOrgToolModule`), keeping visualizer plumbing completely out of `Program.cs`:

```bash
# 1. Build the example once so GitHubSoftwareFactory.dll is up to date
dotnet build examples/GitHubSoftwareFactory/maf/GitHubSoftwareFactory.csproj

# 2. Launch `aorg viz` plugged into your real GitHub repo tools
dotnet run --project src/core/AutoOrg.Cli -- viz examples/GitHubSoftwareFactory/github-factory.aorg \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.dev.toml \
  --tools-assembly examples/GitHubSoftwareFactory/maf/bin/Debug/net10.0/GitHubSoftwareFactory.dll \
  --opt repo=<owner>/<repo> --port 5186
```

Now drive it live from your browser:
1. Open **`http://127.0.0.1:5186`**.
2. Create any new issue on your GitHub repo (for example, `#9: add capitalize() function`).
3. Type just the issue number (e.g., **`9`** or **`#9`**) into the visualizer's dispatch input box and press **Enter** (or click **Send**).
4. `GitHubFactoryToolModule.PrepareInboundPayloadAsync` automatically fetches the live title & body via `gh issue view 9 --repo <owner>/<repo>` and dispatches `GitHubIssueEvent` into `TriageActor`.
5. Watch the animated message orbs travel across `GitHubWebhook` → `TriageActor` → `ScreenIssue` → `PRGateActor` → `BugFixerAgent`/`FeatureBuilderAgent` → `TestRunner` → `ReviewerAgent` → `GitHubApi`, and inspect the opened PR on GitHub (`gh pr list --repo <owner>/<repo>`).

> **Safe dry-run mode**: To explore the topology without touching GitHub, omit `--tools-assembly` and pass `--mock-tools`:
> ```bash
> dotnet run --project src/core/AutoOrg.Cli -- viz examples/GitHubSoftwareFactory/github-factory.aorg \
>   --bindings examples/GitHubSoftwareFactory/bindings/aorg.dev.toml --mock-tools --port 5186
> ```

---

## Step 5 — Running Continuously on GitHub Events

To run this continuously on Azure instead of on-demand via CLI:
1. Receive GitHub **`issues.opened`** webhooks in an Azure Container App (validating `X-Hub-Signature-256`).
2. Enqueue each event onto Azure Service Bus (or call `SubmitExternalAsync` / `submit_external` directly with `issue_id = "GH-<number>"`).
3. Swap `gh` CLI auth for a **GitHub App Installation Token** stored in Azure Key Vault, while keeping Microsoft Foundry on **Managed Identity** (see [Deploying to Azure](./deploy-azure.md)).
