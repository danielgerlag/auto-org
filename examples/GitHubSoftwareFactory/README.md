# GitHubSoftwareFactory — Live GitHub Repo Issue-to-PR Factory

Connects an `auto-org` organization to a **real GitHub repository** (`--repo owner/name`, tested live against `danielgerlag/auto-org-factory-demo`) on **both MAF (`.NET 10`) and LangGraph (`Python 3.12`)**:

1. **System-1 Triage (`judge ScreenIssue` + `TriageActor`)**: Drops prompt injections (`triage:blocked`) before waking any coding agent, and routes real issues to either **`BugFixerAgent`** (`triage:bug`) or **`FeatureBuilderAgent`** (`triage:feature`).
2. **Real Code Changes + Real Unit Tests**: The downstream agent clones the repo into an isolated sandbox, edits code, writes unit tests, and computes a SHA-256 `diff_hash`. `PRGateActor` runs `TestRunner.run_tests(diff_hash)`.
3. **Cross-Vendor Adversarial Review (`ReviewerAgent` on `DeepSeek-V4-Flash`)**: Audits `git diff` with **read-only** `GitWorkspace(read_file, git_diff, compute_diff_hash)` permissions.
4. **Formally Verified PR Gate**: `policy { deny agent(*) -> tool(GitHubApi) }` blocks every agent from touching GitHub. Only `PRGateActor` can push a branch and open a PR—and only after `tests_ok && review_ok` on the **exact same `diff_hash`**.

## Live Demos

**End-to-end feature issue to verified PR (2× speed):**

![GitHubSoftwareFactory live feature issue to PR demo](../../docs/public/demos/github-factory-demo-1.gif)

**Prompt-injection issue blocked pre-LLM (`triage:blocked`):**

![GitHubSoftwareFactory prompt-injection blocked pre-LLM demo](../../docs/public/demos/github-factory-demo-2.gif)

---

## How `.aorg` Tools Map to MAF (`.NET`) and LangGraph (`Python`)

### 1. Declared Once in `github-factory.aorg`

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

// Capability attenuation & security policy enforced identically on BOTH runtimes:
agent BugFixerAgent       { tools: [GitWorkspace] }                                // full sandbox R/W
agent ReviewerAgent       { tools: [GitWorkspace(read_file, git_diff, compute_diff_hash)] } // read-only!
policy GitHubSafetyPolicy { deny agent(*) -> tool(GitHubApi) }                     // actors only!
```

### 2. Mapped in MAF (`.NET 10` — Plane 2 Roslyn Interfaces)

Adding `<AdditionalFiles Include="..\github-factory.aorg" />` causes `AutoOrg.Contracts.Generator` to project `IGitWorkspaceTool`, `ITestRunnerTool`, and `IGitHubApiTool` automatically:

```csharp
public sealed class GitHubApiToolAdapter(RepoClonePool pool) : IGitHubApiTool
{
    public Task<string> PushBranchAndOpenPrAsync(
        OrgCallContext ctx, int issueNumber, string branch, string title, string body, string diffHash, CancellationToken ct = default)
    {
        // Executed post-commit from Outbox with deterministic `ctx.IdempotencyKey`!
        ...
    }
}

// Register via TypedContractBridge — OrgFabric auto-generates attenuated MAF AIFunctions per agent!
IOrgToolAdapter[] tools =
[
    TypedContractBridge.AdaptTool<IGitWorkspaceTool>(new GitWorkspaceToolAdapter(clonePool)),
    TypedContractBridge.AdaptTool<ITestRunnerTool>(new TestRunnerToolAdapter(clonePool)),
    TypedContractBridge.AdaptTool<IGitHubApiTool>(new GitHubApiToolAdapter(clonePool))
];
```

### 3. Mapped in LangGraph (`Python 3.12` — `tools={...}` Registry)

`aorg contracts --lang python` projects `GitWorkspaceTool`, `TestRunnerTool`, and `GitHubApiTool` Protocols, and `AutoOrgLangGraphEngine` wires each `.aorg` tool name to `(op, ctx, args)`:

```python
def github_api_tool(op: str, ctx: dict, args: dict) -> str:
    if op == "push_branch_and_open_pr":
        idem = ctx["idempotency_key"]  # Deterministic post-commit Outbox key!
        ...

engine = AutoOrgLangGraphEngine.from_files(
    bundle_path="github-factory.orgir.json",
    bindings_path="../bindings/aorg.dev.toml",
    tools={
        "GitWorkspace": git_workspace_tool,
        "TestRunner": test_runner_tool,
        "GitHubApi": github_api_tool,
    },
)
```

On **both** runtimes:
- `BugFixerAgent` / `FeatureBuilderAgent` only receive LLM function schemas for the 5 `GitWorkspace_*` ops.
- `ReviewerAgent` ONLY receives `GitWorkspace_read_file`, `GitWorkspace_git_diff`, and `GitWorkspace_compute_diff_hash` (`write_file` is never even exposed to the LLM!).
- `GitHubApi` is **never exposed to any agent**—only `TriageActor` and `PRGateActor` can invoke it post-commit.

---

## Run Live Against a GitHub Repo

```bash
# MAF (.NET 10) — uses GitHub Copilot SDK (`bindings/aorg.copilot.toml`) for BugFixerAgent & FeatureBuilderAgent
# + Foundry for System-1 triage & cross-vendor review! (Pass `--bindings bindings/aorg.dev.toml` for pure Foundry.)
dotnet run --project examples/GitHubSoftwareFactory/maf -- \
  --repo danielgerlag/auto-org-factory-demo --issue 6

# LangGraph (Python 3.12) — uses LangChain Deep Agents (`bindings/aorg.deepagents.toml`) for coding agents
# + Foundry for System-1 triage & cross-vendor review! (Pass `--bindings bindings/aorg.dev.toml` for standard LangGraph loop.)
python examples/GitHubSoftwareFactory/langgraph/app.py \
  --repo danielgerlag/auto-org-factory-demo --issue 2 --issue 3
```

## Run the Interactive Visualizer (`aorg viz`)

```bash
# 1. LIVE GitHub-wired visualizer using GitHub Copilot SDK bindings (`aorg.copilot.toml`)
#    Open http://127.0.0.1:5186, type any GitHub issue number (e.g. `6` or `#6`) into the dispatch box,
#    and watch the factory triage it, run tests + review, and open a real PR!
dotnet build examples/GitHubSoftwareFactory/maf/GitHubSoftwareFactory.csproj
aorg viz examples/GitHubSoftwareFactory/github-factory.aorg \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.copilot.toml \
  --tools-assembly examples/GitHubSoftwareFactory/maf/bin/Debug/net10.0/GitHubSoftwareFactory.dll \
  --opt repo=danielgerlag/auto-org-factory-demo --port 5186

# 2. Safe dry-run visualizer with mocked tools (no branches pushed or PRs opened)
aorg viz examples/GitHubSoftwareFactory/github-factory.aorg \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.copilot.toml --mock-tools --port 5186
```
