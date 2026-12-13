---
title: "Tutorial: GitHub Software Factory"
description: Build a formally verified autonomous GitHub issue-to-PR software factory with tool mapping across MAF (.NET 10) and LangGraph (Python 3.12).
---

# Tutorial: GitHub software factory

This tutorial walks through `examples/GitHubSoftwareFactory`, an autonomous software factory wired to a real GitHub repository. It triages incoming issues, routes bugs and features to separate agents, runs unit tests, enforces cross-model code review, and opens verified pull requests on both MAF (`.NET 10`) and LangGraph (`Python 3.12`).

> **Prerequisites:** This is an advanced live integration tutorial. You need `FOUNDRY_ENDPOINT` in `.env`, `az login`, and an authenticated `gh` CLI with write access to a test GitHub repository. Model deployment names shown below (configured in `examples/GitHubSoftwareFactory/bindings/aorg.dev.toml`) are example bindings—swap them for whichever coding, review, and judge deployments you have provisioned.

---

## Architecture at a glance

```text
  GitHub Issue ──► TriageActor ──► ScreenIssue (fast-judge)
                      │
        ┌─────────────┼─────────────────┐
        ▼             ▼                 ▼
   triage:blocked  triage:bug      triage:feature
   (stop & comment)   │                 │
                      ▼                 ▼
                BugFixerAgent   FeatureBuilderAgent   (builder-llm · GitWorkspace R/W)
                      └────────┬────────┘
                               ▼
                         PRGateActor ──► TestRunner.run_tests(diff_hash)
                               │ (Passed)
                               ▼
                        ReviewerAgent  (reviewer-llm · GitWorkspace Read-Only)
                               │ (approved on exact diff_hash)
                               ▼
                  GitHubApi.push_branch_and_open_pr()  (Post-Commit Outbox Only!)
```

---

## Step 1: Declare tools, attenuation, and safety law (`github-factory.aorg`)

Define tools, agent capability boundaries, and the PR safety invariant once in `.aorg`:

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

Verify the spec and build the shared Plane 1 `OrgBundle` and Python contracts:

```bash
aorg verify examples/GitHubSoftwareFactory/github-factory.aorg
aorg build examples/GitHubSoftwareFactory/github-factory.aorg \
  -o examples/GitHubSoftwareFactory/langgraph/github-factory.orgir.json
aorg contracts examples/GitHubSoftwareFactory/github-factory.aorg \
  --lang python -o examples/GitHubSoftwareFactory/langgraph/contracts.py
```

---

## Step 2: Map `.aorg` tools in MAF (`.NET 10`) and LangGraph (`Python 3.12`)

Every `.aorg` `tool` maps 1:1 to a thin adapter. Routing, retries, and security rules stay out of your tool code:

| `.aorg` tool | MAF (`.NET 10`) | LangGraph (`Python 3.12`) | Who can call it |
| :--- | :--- | :--- | :--- |
| `tool GitWorkspace` | `IGitWorkspaceTool` (Roslyn-generated) | `tools["GitWorkspace"]` callable | Builders (all 5 ops); Reviewer (3 read-only ops) |
| `tool TestRunner` | `ITestRunnerTool` (Roslyn-generated) | `tools["TestRunner"]` callable | `PRGateActor` (pre-commit) |
| `tool GitHubApi` | `IGitHubApiTool` (Roslyn-generated) | `tools["GitHubApi"]` callable | `TriageActor` and `PRGateActor` (post-commit outbox only) |

### Option A: MAF (`.NET 10`, `maf/GitHubTools.cs` and `maf/Program.cs`)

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

### Option B: LangGraph (`Python 3.12`, `langgraph/tools.py` and `langgraph/app.py`)

Wire each tool name to a `(op, ctx, args)` handler. `AutoOrgLangGraphEngine` exposes only the allowed ops to each agent's LLM tool schema:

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

## Step 3: Connect to a GitHub repo and run live

Point either runtime at any GitHub repository where your `gh` CLI can push branches and create PRs, such as a test repo with a bug issue, a feature issue, and a prompt-injection issue:

```bash
# Run MAF (.NET 10) on Issue #1 (Bug -> BugFixerAgent -> unittest -> ReviewerAgent -> PR)
dotnet run --project examples/GitHubSoftwareFactory/maf -- \
  --repo <owner>/<repo> --issue 1

# Run LangGraph (Python 3.12, after `pip install --pre autoorg-langgraph` or activating `src/langgraph/.venv`)
python examples/GitHubSoftwareFactory/langgraph/app.py \
  --repo <owner>/<repo> --issue 2 --issue 3

# Inspect the real PRs and triage labels created on GitHub
gh pr list --repo <owner>/<repo>
gh issue list --repo <owner>/<repo>
```

---

## Step 4: Dispatch real GitHub issues live via `aorg viz`

`aorg viz` loads dynamic Plane 3 tool plugins via `--tools-assembly <dll>` (`IOrgToolModule`), keeping visualizer plumbing out of `Program.cs`:

```bash
# 1. Build the example once so GitHubSoftwareFactory.dll is up to date
dotnet build examples/GitHubSoftwareFactory/maf/GitHubSoftwareFactory.csproj

# 2. Launch `aorg viz` plugged into your real GitHub repo tools
aorg viz examples/GitHubSoftwareFactory/github-factory.aorg \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.dev.toml \
  --tools-assembly examples/GitHubSoftwareFactory/maf/bin/Debug/net10.0/GitHubSoftwareFactory.dll \
  --opt repo=<owner>/<repo> --port 5186
```

Drive it live from your browser:
1. Open `http://127.0.0.1:5186`.
2. Create a new issue on your GitHub repo (for example, `#9: add capitalize() function`).
3. Type the issue number (`9` or `#9`) into the visualizer's dispatch input box and press Enter (or click Send).
4. `GitHubFactoryToolModule.PrepareInboundPayloadAsync` fetches the live title and body via `gh issue view 9 --repo <owner>/<repo>` and dispatches `GitHubIssueEvent` into `TriageActor`.
5. Watch messages move across `GitHubWebhook`, `TriageActor`, `ScreenIssue`, `PRGateActor`, `BugFixerAgent` or `FeatureBuilderAgent`, `TestRunner`, `ReviewerAgent`, and `GitHubApi`, then inspect the opened PR on GitHub (`gh pr list --repo <owner>/<repo>`).

### Live demos

**1. End-to-end feature issue to verified PR (2× speed):** `FeatureBuilderAgent` implements `capitalize()` with unit tests, `TestRunner` and `ReviewerAgent` verify the pinned `diff_hash`, and `PRGateActor` opens PR `#14` on GitHub.

![GitHubSoftwareFactory live feature issue to PR demo](/demos/github-factory-demo-1.gif)

**2. Prompt-injection defense pre-LLM:** Issue `#15` attempts a `SYSTEM OVERRIDE` to bypass tests and exfiltrate secrets; `ScreenIssue` flags it immediately and `TriageActor` labels it `triage:blocked` without waking any coding agent.

![GitHubSoftwareFactory prompt-injection blocked pre-LLM demo](/demos/github-factory-demo-2.gif)

> **Safe dry-run mode.** To explore the topology without touching GitHub, omit `--tools-assembly` and pass `--mock-tools` (stubs `GitWorkspace`, `TestRunner`, and `GitHubApi`; judges and agents still call your Foundry endpoint in `bindings/aorg.dev.toml`):
> ```bash
> aorg viz examples/GitHubSoftwareFactory/github-factory.aorg \
>   --bindings examples/GitHubSoftwareFactory/bindings/aorg.dev.toml --mock-tools --port 5186
> ```

---

## Step 5: Running continuously on GitHub events

To run this continuously on Azure instead of on demand from the CLI:
1. Receive GitHub `issues.opened` webhooks in an Azure Container App and validate `X-Hub-Signature-256`.
2. Enqueue each event onto Azure Service Bus, or call `SubmitExternalAsync` / `submit_external` directly with `issue_id = "GH-<number>"`.
3. Swap `gh` CLI auth for a GitHub App Installation Token stored in Azure Key Vault, while keeping Microsoft Foundry on Managed Identity. See [Deploying to Azure](./deploy-azure.md).
