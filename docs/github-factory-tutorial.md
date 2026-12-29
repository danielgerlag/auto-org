---
title: "GitHub Software Factory"
description: Build a formally verified autonomous GitHub issue-to-PR software factory with tool adapters in MAF (.NET 10) and LangGraph (Python 3.12).
---

# GitHub software factory

This walkthrough covers `examples/GitHubSoftwareFactory`, an autonomous issue-to-PR pipeline connected to a real GitHub repository. It triages incoming issues, routes bugs and features to separate coding agents, runs unit tests, requires an independent code review on the exact same diff hash, and opens pull requests on both MAF (`.NET 10`) and LangGraph (`Python 3.12`).

> **Prerequisites:** You need an authenticated `gh` CLI with write access to a test GitHub repository and credentials for any supported model provider: [OpenRouter](/openrouter) (`OPENROUTER_API_KEY`, no cloud account required), [Amazon Bedrock](/bedrock), [Google Vertex AI](/vertex), [GitHub Copilot](/copilot), or Microsoft Foundry (`FOUNDRY_ENDPOINT` + `az login`).

---

## How it works

![GitHub Software Factory architecture: GitHub Issue through TriageActor, ScreenIssue, BugFixerAgent and FeatureBuilderAgent, PRGateActor, TestRunner, ReviewerAgent, and GitHubApi outbox](/diagrams/github-factory-flow.svg)

1. **Triage (`TriageActor` + `ScreenIssue`):** A fast classifier checks each incoming issue for spam or prompt injection. Blocked issues are labeled `triage:blocked` without waking any coding agent. Valid issues are labeled `triage:bug` or `triage:feature` and forwarded to `PRGateActor`.
2. **Implementation (`BugFixerAgent` / `FeatureBuilderAgent`):** Depending on the triage kind, `PRGateActor` assigns the issue to a builder agent with read/write access to an isolated clone (`GitWorkspace`). The agent edits files, computes the SHA-256 `diff_hash`, and submits a `PatchSubmitted` message.
3. **Tests and read-only review (`PRGateActor`, `TestRunner`, `ReviewerAgent`):** `PRGateActor` resets any prior test/review flags on every new patch, runs `TestRunner.run_tests(diff_hash)`, and sends passing patches to `ReviewerAgent` (which only has read-only access to `GitWorkspace`). Failed tests or rejected reviews loop back to the builder for up to 3 attempts before escalating to `Maintainer`.
4. **Post-commit PR creation (`GitHubApi`):** Only when tests pass and `ReviewerAgent` approves the exact same `diff_hash` does `PRGateActor` commit `pr_opened = true` and push the branch / open the PR through the durable outbox.

---

## Step 1: Tools, permissions, and safety law (`github-factory.aorg`)

The `.aorg` spec declares the three tools, restricts `ReviewerAgent` to read-only workspace operations, blocks all agents from touching `GitHubApi`, and proves that no PR can open without matching test and review hashes:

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

// Builders get full GitWorkspace access; ReviewerAgent gets read-only ops
agent BugFixerAgent       { tools GitWorkspace }
agent FeatureBuilderAgent { tools GitWorkspace }
agent ReviewerAgent       { tools GitWorkspace(read_file, git_diff, compute_diff_hash) }

// Security firewall: no agent can push branches, open PRs, or comment on GitHub
policy GitHubSafetyPolicy {
  deny agent(*) -> tool(GitHubApi)
}

verify GitHubFactoryProofs {
  bounds { Id: {"I1"} Hash: {"H1", "H2"} rev: {1, 2} run_tests: {"Passed", "Failed"} max_mailboxes: 5 max_agent_steps: 3 max_world_inputs_per_key: 1 }
  input GitHubWebhook: GitHubIssueEvent -> TriageActor

  invariant NeverOpenPrWithoutVerifiedTestsAndReview:
    forall g in PRGateActor:
      g.pr_opened implies (g.tests_ok && g.review_ok && g.pr_hash == g.test_hash && g.pr_hash == g.review_hash)
}
```

Verify the spec and build the shared `OrgBundle` and Python contracts:

```bash
aorg verify examples/GitHubSoftwareFactory/github-factory.aorg
aorg build examples/GitHubSoftwareFactory/github-factory.aorg \
  -o examples/GitHubSoftwareFactory/langgraph/github-factory.orgir.json
aorg contracts examples/GitHubSoftwareFactory/github-factory.aorg \
  --lang python -o examples/GitHubSoftwareFactory/langgraph/contracts.py
```

---

## Step 2: Map `.aorg` tools in `.NET` and `Python`

Each `.aorg` `tool` maps 1:1 to a thin adapter. Routing, retry loops, and security rules stay in `.aorg`:

| `.aorg` tool | MAF (`.NET 10`) | LangGraph (`Python 3.12`) | Who can call it |
| :--- | :--- | :--- | :--- |
| `tool GitWorkspace` | `IGitWorkspaceTool` (Roslyn-generated) | `tools["GitWorkspace"]` callable | Builders (all 5 ops); Reviewer (3 read-only ops) |
| `tool TestRunner` | `ITestRunnerTool` (Roslyn-generated) | `tools["TestRunner"]` callable | `PRGateActor` (pre-commit) |
| `tool GitHubApi` | `IGitHubApiTool` (Roslyn-generated) | `tools["GitHubApi"]` callable | `TriageActor` and `PRGateActor` (post-commit outbox only) |

### Option A: MAF (`.NET 10`, `maf/GitHubTools.cs` and `maf/Program.cs`)

Implement the generated `I*Tool` interfaces and wrap them with `TypedContractBridge.AdaptTool<T>()`:

```csharp
public sealed class GitHubApiToolAdapter(RepoClonePool pool) : IGitHubApiTool
{
    public Task<string> PushBranchAndOpenPrAsync(
        OrgCallContext ctx, int issueNumber, string branch, string title, string body, string diffHash, CancellationToken ct = default)
    {
        // Runs post-commit from the outbox with deterministic `ctx.IdempotencyKey`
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

var config = OrgRuntimeConfig.FromBindingsFile(bindingsFile, spec);
await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, config, tools, new AutoRespondRoleTaskHandler());
await engine.SubmitExternalAsync("GH-1", "GitHubWebhook", GitHubSoftwareFactoryNames.Actors.TriageActor,
    nameof(GitHubIssueEvent), new GitHubIssueEvent("GH-1", 1, title, body).ToPayload());
```

### Option B: LangGraph (`Python 3.12`, `langgraph/tools.py` and `langgraph/app.py`)

Wire each tool name to a `(op, ctx, args)` handler. `AutoOrgLangGraphEngine` exposes only the allowed operations to each agent's tool schema:

```python
def github_api_tool(op: str, ctx: dict, args: dict) -> str:
    if op == "push_branch_and_open_pr":
        idem = ctx["idempotency_key"]  # Deterministic post-commit outbox key
        # git checkout -b ..., git commit, git push, gh pr create ...
        return pr_url

tools_map, opened_prs = build_github_factory_tools(pool)
engine = AutoOrgLangGraphEngine.from_files(
    bundle_path="github-factory.orgir.json",
    bindings_path=bindings_path,
    tools=tools_map,
)

engine.submit_external("GH-2", "GitHubWebhook", GitHubSoftwareFactoryNames.Actors.TriageActor,
    "GitHubIssueEvent", {"issue_id": "GH-2", "issue_number": 2, "title": title, "body": body})
```

---

## Step 3: Pick model bindings and run against a GitHub repo

`github-factory.aorg` never hardcodes a model vendor. It only declares three logical tiers (`builder-llm`, `reviewer-llm`, and `fast-judge`), which you map in a TOML bindings file.

### Running without Azure (OpenRouter, Bedrock, Vertex, or Copilot)

To run with only an `OPENROUTER_API_KEY` (no Azure, AWS, or GCP account), save a `bindings/aorg.openrouter.toml` file:

```toml
[openrouter]
api_key = "${OPENROUTER_API_KEY}"

[models.tiers."builder-llm"]
provider = "openrouter"
deployment = "anthropic/claude-sonnet-4.5"

[models.tiers."reviewer-llm"]
provider = "openrouter"
deployment = "openai/gpt-5.4-mini"

[judges.decision_tiers."fast-judge"]
provider = "openrouter"
deployment = "openai/gpt-4.1-nano"
mode = "calibrated_logprobs"

[tunables]
"TriageRoute#0" = 0.60

[memories.FactoryAuditLog]
backend = "jsonl_hash_log"
path = "../data/factory-audit.jsonl"
```

You can do the same with [Amazon Bedrock](/bedrock), [Google Vertex AI](/vertex), or [GitHub Copilot](/copilot). `autoorg-langgraph` (Python) and `aorg viz` support all providers out of the box; for the custom `.NET` host (`maf/GitHubSoftwareFactory.csproj`), add the matching provider package (such as `AutoOrg.Runtime.OpenRouter` or `AutoOrg.Runtime.Bedrock`).

### Shipped bindings profiles

The example directory also includes ready-made profiles you can pass to `--bindings`:

- `bindings/aorg.copilot.toml` (default for MAF): `copilot_sdk` for coding agents + Foundry for judge/reviewer.
- `bindings/aorg.deepagents.toml` (default for LangGraph): LangChain Deep Agents + Foundry.
- `bindings/aorg.dev.toml`: Foundry for all tiers.
- `bindings/aorg.sandbox.toml` / `bindings/aorg.k8s-sandbox.toml`: Docker or Kubernetes sandboxes.

### Run live

Both runners accept `--repo <owner>/<repo>`, one or more `--issue <N>` flags (omitting `--issue` processes all open issues), and `--bindings <file.toml>`:

```bash
# Run LangGraph (Python 3.12) on Issues #2 and #3 with OpenRouter (or swap in any bindings file)
python examples/GitHubSoftwareFactory/langgraph/app.py \
  --repo <owner>/<repo> \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.openrouter.toml \
  --issue 2 --issue 3

# Run MAF (.NET 10) on Issue #1
dotnet run --project examples/GitHubSoftwareFactory/maf -- \
  --repo <owner>/<repo> \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.dev.toml \
  --issue 1

# Inspect the PRs and triage labels created on GitHub
gh pr list --repo <owner>/<repo>
gh issue list --repo <owner>/<repo>
```

---

## Step 4: Dispatch issues live via `aorg viz`

`aorg viz` loads compiled tool modules via `--tools-assembly <dll>` (`IOrgToolModule`), keeping visualizer plumbing out of `Program.cs`:

```bash
# 1. Build the example so GitHubSoftwareFactory.dll is up to date
dotnet build examples/GitHubSoftwareFactory/maf/GitHubSoftwareFactory.csproj

# 2. Launch `aorg viz` wired to your GitHub repo tools
aorg viz examples/GitHubSoftwareFactory/github-factory.aorg \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.dev.toml \
  --tools-assembly examples/GitHubSoftwareFactory/maf/bin/Debug/net10.0/GitHubSoftwareFactory.dll \
  --opt repo=<owner>/<repo> --port 5186
```

1. Open `http://127.0.0.1:5186`.
2. Create an issue on your GitHub repo (for example, `#9: add capitalize() function`).
3. Enter the issue number (`9` or `#9`) in the dispatch box and send it.
4. `GitHubFactoryToolModule.PrepareInboundPayloadAsync` fetches the title and body with `gh issue view 9 --repo <owner>/<repo>` and dispatches `GitHubIssueEvent` into `TriageActor`.
5. Watch the turn trace move across triage, coding, tests, review, and `GitHubApi`, then check `gh pr list --repo <owner>/<repo>`.

### Live demos

**1. Feature issue to verified PR (2× speed):** `FeatureBuilderAgent` implements `capitalize()` with unit tests, `TestRunner` and `ReviewerAgent` verify the pinned `diff_hash`, and `PRGateActor` opens PR `#14`.

![GitHubSoftwareFactory live feature issue to PR demo](/demos/github-factory-demo-1.gif)

**2. Pre-LLM prompt-injection block:** Issue `#15` attempts a `SYSTEM OVERRIDE` to bypass tests and exfiltrate secrets; `ScreenIssue` flags it and `TriageActor` labels it `triage:blocked` without waking any coding agent.

![GitHubSoftwareFactory prompt-injection blocked pre-LLM demo](/demos/github-factory-demo-2.gif)

> **Dry-run mode:** To inspect the topology without touching GitHub, omit `--tools-assembly` and pass `--mock-tools` (stubs `GitWorkspace`, `TestRunner`, and `GitHubApi`; judges and agents still call the provider in your `--bindings` file):
> ```bash
> aorg viz examples/GitHubSoftwareFactory/github-factory.aorg \
>   --bindings examples/GitHubSoftwareFactory/bindings/aorg.openrouter.toml --mock-tools --port 5186
> ```

---

## Run it from your AI app (preview)

Claude, ChatGPT and other AI apps can run the factory on your computer. You hand over an issue in the chat, watch it move across the map, and find a tested and reviewed pull request on GitHub. This needs `aorg-server` [connected to your AI app](/ai-apps#install).

1. In a clone of this repository, start the factory's tools for a GitHub repository you can write to:

   ```bash
   python3 examples/GitHubSoftwareFactory/ai-app/server.py --repo <owner>/<repo>
   ```

   They use the `gh` and `git` you are signed in to. The repository needs the labels `triage:bug`, `triage:feature` and `triage:blocked`, and unit tests that `python3 -m unittest` can run.

   ::: warning
   The factory runs the tests that its agents write on your computer, as you. Use a repository whose issues only you can create.
   :::

2. Run `aorg-server open`, choose **AI model, tools and spending limits**, and [sign in with OpenRouter](/ai-apps/connect#connect-an-ai-model). The builders use the model you connect there. `ai-app.toml` names a model from another company for the reviewer, on the same account.
3. Attach [`github-factory.aorg`](https://github.com/danielgerlag/auto-org/blob/main/examples/GitHubSoftwareFactory/github-factory.aorg) and [`bindings/ai-app.toml`](https://github.com/danielgerlag/auto-org/blob/main/examples/GitHubSoftwareFactory/bindings/ai-app.toml) to a chat, or paste their contents. Then say:

   > "Create an aorg organization called factory from these two files, exactly as they are. Then take it live."

4. Open the link the app gives you, and approve. From then on the factory comments on issues and opens pull requests without asking you again. It never merges one.
5. Hand it an issue. If your AI app is connected to GitHub, name the issue. If it isn't, paste the title and text:

   > "Send issue 25 in my-name/my-repo to the factory, and show me the map."

## Step 5: Run in Docker or Kubernetes sandboxes

Instead of cloning and running untrusted unit tests directly on the host, you can switch `GitWorkspace` and `TestRunner` into isolated containers purely through `--bindings` (no `.aorg` or code changes). Both runners print a sandbox and egress audit summary after each issue.

### Docker with zero-secret credential injection (`bindings/aorg.sandbox.toml`)

`aorg.sandbox.toml` runs each issue inside a `python:3.12` container (`[sandboxes] backend = "docker"`), scrubs `GITHUB_TOKEN` from the container environment, and injects GitHub auth only through the host egress proxy for `github.com` and `api.github.com`:

```bash
export GITHUB_TOKEN="$(gh auth token)"

# MAF (.NET 10)
dotnet run --project examples/GitHubSoftwareFactory/maf -- \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.sandbox.toml \
  --repo <owner>/<repo> --issue 1

# Or LangGraph (Python 3.12)
python examples/GitHubSoftwareFactory/langgraph/app.py \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.sandbox.toml \
  --repo <owner>/<repo> --issue 2
```

### Kubernetes Agent Sandboxes (`bindings/aorg.k8s-sandbox.toml`)

With a cluster running [`kubernetes-sigs/agent-sandbox`](https://github.com/kubernetes-sigs/agent-sandbox), apply the shipped `SandboxTemplate` and required v1beta1 `SandboxWarmPool` and pass `aorg.k8s-sandbox.toml`:

```bash
kubectl apply -f examples/GitHubSoftwareFactory/k8s/sandbox-template.yaml

dotnet build examples/GitHubSoftwareFactory/maf/GitHubSoftwareFactory.csproj
aorg viz examples/GitHubSoftwareFactory/github-factory.aorg \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.k8s-sandbox.toml \
  --tools-assembly examples/GitHubSoftwareFactory/maf/bin/Debug/net10.0/GitHubSoftwareFactory.dll \
  --opt repo=<owner>/<repo> --port 5186
```

Both sandbox bindings files default their model tiers to Foundry; swap the `[models.tiers.*]` and `[judges.decision_tiers.*]` sections to OpenRouter, Bedrock, Vertex, or Copilot if you are not using Azure. See [Portable Agent Sandboxes](/sandboxes) for egress modes, credential gateways, and supported backends.

---

## Running continuously in production

To trigger the factory automatically on GitHub `issues.opened` webhooks instead of running it from the CLI, host it behind an HTTP webhook endpoint (validating `X-Hub-Signature-256` and dispatching `issue_id = "GH-<number>"`) and swap `gh` CLI auth for a GitHub App Installation Token. See [Deploying Custom SDK Apps](/deploy-sdk), [AWS](/deploy-aws), [Google Cloud](/deploy-gcp), [Azure](/deploy-azure), or [Kubernetes](/deploy-kubernetes).
