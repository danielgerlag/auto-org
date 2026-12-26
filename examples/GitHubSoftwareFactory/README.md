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
sandboxed tool GitWorkspace {
  list_files() -> Str
  read_file(path: Str) -> Str
  write_file(path: Str, content: Str) -> Str
  git_diff() -> Str
  compute_diff_hash() -> Hash
}

sandboxed tool TestRunner {
  run_tests(diff_hash: Hash) -> Str
}

irreversible tool GitHubApi {
  label_and_comment(issue_number: Int, label: Str, comment: Str) -> Str
  push_branch_and_open_pr(issue_number: Int, branch: Str, title: Str, body: Str, diff_hash: Hash) -> Str
}

// Capability attenuation & security policy enforced identically on BOTH runtimes:
agent BugFixerAgent       { tools GitWorkspace }                                // full sandbox R/W
agent ReviewerAgent       { tools GitWorkspace(read_file, git_diff, compute_diff_hash) } // read-only!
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

## Run from an AI App (Preview)

Claude, ChatGPT and other MCP apps can run the factory with [`bindings/ai-app.toml`](bindings/ai-app.toml) and [`ai-app/server.py`](ai-app/server.py), which offers `langgraph/tools.py` as a web service. See [Run it from your AI app](https://auto-org.io/github-factory-tutorial#run-it-from-your-ai-app-preview). `tests/desktop/github-factory.test.mjs` tests it.

## Run the Interactive Visualizer & Management UI (`aorg viz`)

```bash
# 1. LIVE GitHub-wired visualizer using GitHub Copilot SDK bindings (`aorg.copilot.toml`)
#    Open http://127.0.0.1:5186, type any GitHub issue number (e.g. `6` or `#6`) into the dispatch box,
#    and watch the factory triage it, run tests + review, and open a real PR!
dotnet build examples/GitHubSoftwareFactory/maf/GitHubSoftwareFactory.csproj
aorg viz examples/GitHubSoftwareFactory/github-factory.aorg \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.copilot.toml \
  --tools-assembly examples/GitHubSoftwareFactory/maf/bin/Debug/net10.0/GitHubSoftwareFactory.dll \
  --opt repo=danielgerlag/auto-org-factory-demo --port 5186

# 2. LIVE Docker Sandbox + Zero-Secret Egress Proxy variant (`aorg.sandbox.toml`) with Mission Control
#    Host resolves GITHUB_TOKEN from `gh auth token`; the token is scrubbed from the container and
#    injected on the wire by the host egress proxy (`$AORG_CRED_GATEWAY_GITHUB`) during `git clone`.
#    `GitWorkspace` & `TestRunner` run inside Docker; `GitHubApi` stays on the host and applies only
#    the hash-verified patch.
#    - Open http://127.0.0.1:5186/mission to dispatch an issue (enter e.g. `6` or `#6` in Dispatch)
#      and inspect the live container, `/workspace/repo` files, and egress audit log under
#      Explore -> Sandboxes (the topology visualizer is also available at http://127.0.0.1:5186).
export GITHUB_TOKEN="$(gh auth token)"
dotnet build examples/GitHubSoftwareFactory/maf/GitHubSoftwareFactory.csproj
aorg viz examples/GitHubSoftwareFactory/github-factory.aorg \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.sandbox.toml \
  --tools-assembly examples/GitHubSoftwareFactory/maf/bin/Debug/net10.0/GitHubSoftwareFactory.dll \
  --opt repo=danielgerlag/auto-org-factory-demo --port 5186

# 3. LIVE Kubernetes Agent Sandbox variant (`aorg.k8s-sandbox.toml`, `kubernetes-sigs/agent-sandbox`)
#    Requires a cluster with `agent-sandbox` installed (`sandbox-with-extensions.yaml`) and the template applied:
#      kubectl apply -f examples/GitHubSoftwareFactory/k8s/sandbox-template.yaml
#    Open http://127.0.0.1:5186/mission to dispatch an issue and inspect the claimed K8s pod under Explore -> Sandboxes.
dotnet build examples/GitHubSoftwareFactory/maf/GitHubSoftwareFactory.csproj
aorg viz examples/GitHubSoftwareFactory/github-factory.aorg \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.k8s-sandbox.toml \
  --tools-assembly examples/GitHubSoftwareFactory/maf/bin/Debug/net10.0/GitHubSoftwareFactory.dll \
  --opt repo=danielgerlag/auto-org-factory-demo --port 5186

# 4. Safe dry-run visualizer with mocked tools (no branches pushed or PRs opened)
aorg viz examples/GitHubSoftwareFactory/github-factory.aorg \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.copilot.toml --mock-tools --port 5186
```

### How the Docker Sandbox & Egress Proxy Variant Works (`bindings/aorg.sandbox.toml`)

- **Shared per-issue container (`GitWorkspace/GH-<n>`):** When `[sandboxes]` is configured, `GitHubFactoryToolModule.AttachSandboxes` binds `RepoClonePool` to `engine.Sandboxes` so `BugFixerAgent`, `FeatureBuilderAgent`, `TestRunner`, and `ReviewerAgent` share one Docker container per issue while `.aorg` tool attenuation still keeps `ReviewerAgent` read-only.
- **Zero-secret `git clone`:** Host `GITHUB_TOKEN` is scrubbed from the container environment. Inside Docker, `git clone` targets `$AORG_CRED_GATEWAY_GITHUB/<owner>/<repo>.git` with `X-Aorg-Proxy-Token: $AORG_CRED_GATEWAY_TOKEN`; the host egress proxy opens TLS to `github.com`, injects `Authorization: Basic` (`scheme = "Basic:x-access-token"`), and records `egress_allow (credential=github)` in Mission Control.
- **Irreversible boundary stays on the host:** `PRGateActor`'s `GitHubApi.push_branch_and_open_pr` never runs inside the container—it pulls the diff from the sandbox, verifies `SHA256(diff)[..12] == diff_hash`, applies it to a clean host clone, and opens the PR via `gh`.
- **Inspect & clean up in Mission Control:** Open `http://127.0.0.1:5186/mission` → **Explore → Sandboxes** to browse `/workspace/repo`, view exec/egress audit events, or **Snapshot / Revoke / Destroy** containers (idle containers also auto-suspend after `idle_ttl_minutes`). See [`docs/sandboxes.md`](../../docs/sandboxes.md) for full details.
