# auto-org (`.aorg`)

> **Prompting is advice. Topology is law.**

[![Docs](https://img.shields.io/badge/docs-VitePress-38bdf8)](https://danielgerlag.github.io/auto-org/)
[![NuGet](https://img.shields.io/badge/NuGet-AutoOrg.Cli-004880)](https://www.nuget.org/packages/AutoOrg.Cli)
[![PyPI](https://img.shields.io/badge/PyPI-autoorg--langgraph-3775A9)](https://pypi.org/project/autoorg-langgraph/)

**An AI agent can recommend a refund. It cannot issue one without the required approval.**

`auto-org` lets you write your multi-agent system's rules—tool permissions, human approval gates, memory boundaries, and state invariants—in one `.aorg` file. An offline verifier checks those rules before any LLM runs, and the same compiled bundle executes in `.NET 10` or `Python 3.12` while your existing C# or Python code handles APIs and databases.

```text
CustomerTicket ─► ScreenTicket (fast classifier) ─► SupportAgent (LLM — blocked from PaymentApi)
                                                          │ proposes refund_usd
                                                          ▼
                  RefundGateActor (deterministic state machine)
                    ├── <= $100 ──► PaymentApi.issue_refund
                    └──  > $100 ──► Manager approval gate ──► PaymentApi.issue_refund
```

*New here?* Start with [Getting Started](./docs/getting-started.md) (2-minute offline walkthrough) or the [plain-English overview](./docs/overview.md).

---

## Try it offline in 2 minutes (no Azure, no API keys)

**Prerequisites:** Download a standalone `aorg` binary from [GitHub Releases](https://github.com/danielgerlag/auto-org/releases) (no `.NET SDK` required), or install via the [`.NET 10 SDK`](https://dotnet.microsoft.com/download). No Azure, Python, or Java needed.

```bash
# 1. Clone the repo and install the `aorg` CLI
git clone https://github.com/danielgerlag/auto-org.git
cd auto-org

# Option A: Standalone binary (macOS/Linux; set RID to osx-arm64, osx-x64, linux-x64, or linux-arm64)
# curl -fsSL "https://github.com/danielgerlag/auto-org/releases/download/v0.1.0-preview.4/aorg-osx-arm64.tar.gz" | tar -xz -C ~/.local/bin
# Option B: .NET 10 global tool (NuGet.org)
dotnet tool install -g AutoOrg.Cli --prerelease
# (Or skip global install and replace `aorg` with `dotnet run --project src/core/AutoOrg.Cli --`)

# 2. Verify a 45-line zero-LLM expense checker
aorg verify examples/learning-curve/01-hello-actor.aorg
```

```text
[PARSE]  Level01ExpenseCheck v0.1.0 | contract=d21e11ddd49d | law=2b93258d69f5
[STATIC] PASS (0 warning(s))
[SMT]    CheckLimit.UniversalCompleteness: PROVED
[SMT]    CheckLimit.UniversalMutualExclusion: PROVED
[MODEL]  LimitProof: PASS (states=46, transitions=90, 15ms)
[OK]     All verification checks passed.
```

**Try breaking it:** In `examples/learning-curve/01-hello-actor.aorg`, change `<= 50` to `< 50` on the first rule row and re-run `aorg verify`:

```text
[ERROR] AORG010: Decision 'CheckLimit' (unique) is incomplete: 0 rows match input (amount_usd=50).
```

Now watch a human approval gate run **100% offline with zero LLMs** (`examples/learning-curve/02-human-gate.aorg`):

```bash
# CLI run (`--auto-approve` simulates FinanceLead approving the $300 claim)
aorg run examples/learning-curve/02-human-gate.aorg --mock-tools --auto-approve

# Interactive browser visualizer at http://127.0.0.1:5180 — click Approve or Reject on $300
aorg viz examples/learning-curve/02-human-gate.aorg --mock-tools --port 5180
```

---

## What a `.aorg` rule looks like

In [`SimpleSupportDesk`](./examples/SimpleSupportDesk/desk.aorg), a support agent can recommend a refund but cannot call the payment API. The verifier checks the **actual payment instruction** before any LLM runs. Recording $40 in actor state while instructing the API to pay $250 fails the check.

```aorg
// 1. Statically blocks every AI agent from ever calling PaymentApi directly
policy FinancialControls {
  deny agent(*) -> tool(PaymentApi)
}

// 2. Pure deterministic routing table (checked for completeness by SMT)
decision RefundTier(usd: Int) -> Str by table(first) {
  when usd <= 0   => "ReplyOnly"
  when usd <= 100 => "AutoPay"
  when true       => "NeedsManager"
}

// 3. Checked offline assuming SupportAgent can emit any valid message (even if prompt-injected)
verify SupportGuarantees {
  bounds { Id: {"T1"} refund_usd: {0, 40, 250} MaxMailboxes: {4} MaxAgentSteps: {2} }
  world_emit Customer : CustomerTicket -> RefundGateActor
  effect RefundRequiresApproval:
    always on PaymentApi.issue_refund(ticket_id, amount_usd) from RefundGateActor:
      amount_usd > 100 implies approved_by(Manager, ticket_id, amount_usd)
  effect OneRefundPerTicket:
    at_most_once on PaymentApi.issue_refund(ticket_id, amount_usd) from RefundGateActor by ticket_id
}
```

- **Static checks** enforce tool and memory walls unconditionally.
- **SMT proofs** verify `decision` tables across infinite integers and continuous `tunable` ranges.
- **Bounded model checking** explores message interleavings within the verified scope. The built-in BFS engine checks [effect contracts](./docs/verification.md#committed-effect-contracts) on outbox commitments, not external delivery attempts.
- **Unbounded proofs** (`aorg prove`) prove actor invariants by induction for all keys, all payload values, and all interleavings, with counterexamples to induction and solver-checked strengthening lemmas.
- **[Invariant discovery](docs/verification.md#invariant-discovery)** (`aorg discover`) suggests properties from reachable actor states, checks them by induction and flags missing irreversible-effect contracts without editing the spec.
- **The runtime kernel** enforces those same transitions, post-commit outboxes, and tool jails on every live turn while your C# or Python adapters perform the actual API calls.

**When you probably don't need it:** If you are building a single chatbot or a three-step script, a plain SDK is simpler. `auto-org` pays off once multiple agents touch money, sensitive data, human approvals, or concurrent state.

---

## Why not just use LangGraph + guardrails, OPA, or Temporal?

| Approach | What it does well | What `auto-org` adds |
| :--- | :--- | :--- |
| **Agent framework + prompt guardrails** (LangGraph, CrewAI, MAF) | Flexible prompts and tool loops | Prompt guardrails fail under injection. `auto-org` moves permissions, state transitions, and approval gates out of prompts into a checked spec—and compiles directly onto MAF or LangGraph. |
| **Policy engines** (OPA, Cedar) | Stateless request-time allow/deny checks | Real agent workflows are stateful and concurrent (human approval on a specific diff hash, out-of-order messages, post-commit outboxes). `auto-org` verifies invariants *across* multi-step message flows. |
| **Workflow engines / hand-coded state machines** (Temporal, Orleans) | Durable execution and retries | General-purpose code cannot be model-checked as a whole. `auto-org` keeps coordination law in a small verifiable surface while still running on Orleans, MAF, or LangGraph. |

---

## Choose your path

### 1. Python 3.12 / LangGraph (run shipped bundles with zero `.NET` or Azure)

Python loads pre-compiled `*.orgir.json` bundles directly—Python never parses `.aorg` syntax. **Note:** you only need the `.NET 10` `aorg` CLI if you edit a `.aorg` file and rebuild its bundle.

```bash
git clone https://github.com/danielgerlag/auto-org.git && cd auto-org
pip install --pre autoorg-langgraph

# Run 100% offline Python examples using their shipped bundles (no .NET, no Azure)
python examples/ExternContractGate/langgraph/app.py
python examples/SelfTuningFraudDesk/langgraph/app.py
```

See [`docs/langgraph-guide.md`](./docs/langgraph-guide.md) for wiring Python tools, FastAPI async `interrupt()` approvals, and LangChain Deep Agents (`autoorg-langgraph[deepagents]`).

### 2. Live LLM examples (Microsoft Foundry)

Examples with live AI `agent`s or `judge`s currently default to **Microsoft Foundry + `az login`**. Model deployment names in `bindings/aorg.dev.toml` (such as `gpt-5.4-mini` or `gpt-4.1-nano`) are configurable—edit them to match your resource's deployments.

```bash
cp .env.example .env
# Edit .env -> FOUNDRY_ENDPOINT=https://<your-resource>.cognitiveservices.azure.com
az login

# Launch SimpleSupportDesk in the browser (`--mock-tools` stubs PaymentApi only;
# ScreenTicket judge and SupportAgent call your Foundry endpoint)
aorg viz examples/SimpleSupportDesk/desk.aorg \
  --bindings examples/SimpleSupportDesk/bindings/aorg.dev.toml --mock-tools --port 5180
```

### 3. Scaffold your own project (`.NET 10` or `Python 3.12`)

```bash
aorg init ./my-org --target foundry      # or: --target langgraph
```

Inside an existing `.NET 10` `.csproj` directory, add the runtime packages:

```bash
dotnet add package AutoOrg.Runtime.Foundry --prerelease
dotnet add package AutoOrg.Contracts.Generator --prerelease
dotnet add package AutoOrg.Runtime.Orleans --prerelease   # optional, for Orleans grains
```

---

## Supported runtimes & starter examples

The same verified `*.orgir.json` bundle runs across **Microsoft Agent Framework + Foundry** (`.NET 10`), **Amazon Bedrock Converse** (`.NET 10` and `Python 3.12`), **Google Vertex AI Gemini** (`.NET 10` and `Python 3.12`), **GitHub Copilot SDK** (`.NET 10`), **Microsoft Orleans** (`.NET 10`), **LangGraph** (`Python 3.12`), and **LangChain Deep Agents** (`Python 3.12`) by swapping `bindings/aorg.<env>.toml`. Bedrock uses the AWS credential chain (an ECS task role, no Azure identity); see [`docs/bedrock.md`](./docs/bedrock.md). Vertex AI uses Google Application Default Credentials (a Cloud Run or GKE service account); see [`docs/vertex.md`](./docs/vertex.md).

Start here, or browse the full [6-level learning curve and live apps](./docs/examples.md):

| Starter example | Mode | What you learn |
| :--- | :---: | :--- |
| **[`LiveTreasuryBank`](./examples/LiveTreasuryBank/README.md)** *(Flagship)* | No-code `aorg-server` + live web app | Zero org host code: an LLM agent and deterministic actor share live `/mcp` tools (`BankRead`, `BankBoard`) on a real-time bank UI while `BankSettlement` is firewalled to the actor's outbox behind a `FinanceController` approval gate |
| [`examples/learning-curve/01–06`](./docs/examples.md#part-1-6-level-learning-curve-exampleslearning-curve) | Offline (01, 02, 05) · Foundry (03, 04, 06) | Progressive ladder: decision tables → human gates → agents → judges → concurrency → multi-role quorum |
| [`ExternContractGate`](./examples/ExternContractGate/README.md) | Offline (`.NET` & `Python`) | Host-code `extern fn ... ensures` checks with automatic state rollback |
| [`SelfTuningFraudDesk`](./examples/SelfTuningFraudDesk/README.md) | Offline (`.NET` & `Python`) | Quarantine curation (`aorg curate`), offline threshold tuning (`aorg learn`), and `[shadow]` diffs |
| [`SimpleSupportDesk`](./examples/SimpleSupportDesk/README.md) | Foundry (`.NET` & `Python`) | Prompt-injection judge, capability-jailed agent, $100 `Manager` gate, irreversible refund outbox |

Run the flagship **`LiveTreasuryBank`** example in two terminals (zero custom org code, zero Python installs):

```bash
# Terminal 1 — Standalone web UI + Streamable HTTP /mcp server (http://127.0.0.1:3000)
python3 examples/LiveTreasuryBank/app/server.py

# Terminal 2 — Vanilla aorg-server (http://127.0.0.1:8080/ui)
aorg-server --spec examples/LiveTreasuryBank/treasury.aorg \
  --bindings examples/LiveTreasuryBank/bindings/aorg.dev.toml --port 8080 --ui --watch
```

---

## Operate with Mission Control

Run `aorg-server --mode api --ui --port 8080` and open [Mission Control](http://127.0.0.1:8080/mission) to deploy organizations, inspect cluster health, follow a message through the map, or review approvals. The same UI is available at `/mission` on the .NET and Python visualizer hosts. [Connect multiple hosts and configure management permissions](./docs/server.md#mission-control).

## Deploy on AWS

The CloudFormation console can create the ECS stack (Fargate, an ALB, and RDS PostgreSQL 16) or the single-EC2 quick start. Parameters, the sample org, and `aorg deploy aws` are in [Deploying to AWS](./docs/deploy-aws.md).

**ECS Fargate + ALB + RDS**

[![Launch Stack](https://s3.amazonaws.com/cloudformation-examples/cloudformation-launch-stack.png)](https://console.aws.amazon.com/cloudformation/home?region=us-west-2#/stacks/quickcreate?templateURL=https%3A%2F%2Fauto-org-templates.s3.us-west-2.amazonaws.com%2Faws%2Fecs%2Flatest%2Faorg-ecs.yaml&stackName=auto-org)

**EC2 quick start**

[![Launch Stack](https://s3.amazonaws.com/cloudformation-examples/cloudformation-launch-stack.png)](https://console.aws.amazon.com/cloudformation/home?region=us-west-2#/stacks/quickcreate?templateURL=https%3A%2F%2Fauto-org-templates.s3.us-west-2.amazonaws.com%2Faws%2Fec2%2Flatest%2Faorg-ec2.yaml&stackName=auto-org-ec2)

```bash
aorg deploy aws --region us-west-2 --dry-run
```

## Deploy on Kubernetes

A Helm chart runs `aorg-server` on any cluster: one replica with file or PostgreSQL state, or an Orleans silo mesh on PostgreSQL or Redis, with optional bundled databases for development. Values, Ingress, secrets, and `aorg deploy kubernetes` are in [Deploying to Kubernetes](./docs/deploy-kubernetes.md).

```bash
aorg deploy kubernetes --orleans-provider postgres
helm install auto-org infra/kubernetes/helm/auto-org --namespace auto-org --create-namespace
```

## Deploy on Azure

Deploy `aorg-server` directly from the Azure Portal (Container Apps + PostgreSQL 16 + Managed Identity, or a single Ubuntu VM + Docker Compose) or via `aorg deploy azure`. Full parameters and `aorg-server` Azure options are in [Deploying to Azure](./docs/deploy-azure.md).

**Azure Container Apps + PostgreSQL 16 + Managed Identity**

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Fdanielgerlag%2Fauto-org%2Fmain%2Finfra%2Fazure%2Faca%2Fazuredeploy.json)

**Ubuntu VM + Docker Compose quick start**

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Fdanielgerlag%2Fauto-org%2Fmain%2Finfra%2Fazure%2Fvm%2Fazuredeploy.json)

```bash
aorg deploy azure --location westus --dry-run
```

## Deploy on Google Cloud

One command deploys a single Cloud Run service with Secret Manager and Cloud Storage. The Terraform stack in `infra/gcp/terraform` adds Cloud SQL for PostgreSQL 16, private networking, a load balancer with a Cloud Armor allowlist and a managed certificate, and an Orleans silo mesh on Compute Engine with PostgreSQL or Redis membership. Both, and `aorg deploy gcp`, are in [Deploying to Google Cloud](./docs/deploy-gcp.md).

```bash
PROJECT=my-project infra/gcp/cloudrun/deploy.sh
aorg deploy gcp --project my-project --dry-run
```

## Documentation and development

- **Docs site:** [danielgerlag.github.io/auto-org](https://danielgerlag.github.io/auto-org/) (local preview: `cd docs && npm install && npm run docs:dev`)
- **Key pages:** [Getting Started](./docs/getting-started.md) · [Overview](./docs/overview.md) · [Progressive Examples](./docs/examples.md) · [CLI Reference](./docs/cli.md) · [Language Reference](./docs/language.md) · [Verification](./docs/verification.md) · [Deploying to Azure](./docs/deploy-azure.md) · [Deploying to AWS](./docs/deploy-aws.md) · [Deploying to Google Cloud](./docs/deploy-gcp.md) · [Deploying to Kubernetes](./docs/deploy-kubernetes.md) · [Roadmap](./docs/roadmap.md)
- **Check the examples:** [Repeatable offline verification](./docs/testing.md#check-the-shipped-examples) builds every .NET example, exercises both offline runtimes, and reports documentation snippet coverage.
- **Run tests:**
  ```bash
  # Optional one-time JDK setup for local TLA+ TLC tests
  mise install

  # .NET 10 + TLA+ / TLC test suite
  dotnet test AutoOrg.slnx

  # Python 3.12 + LangGraph + Deep Agents + Z3 SMT test suite
  cd src/langgraph && python3.12 -m venv .venv && .venv/bin/pip install -e ".[dev,deepagents]" && .venv/bin/pytest -v
  ```
