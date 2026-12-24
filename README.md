<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="./assets/icons/auto-org-icon-dark.svg">
  <source media="(prefers-color-scheme: light)" srcset="./assets/icons/auto-org-icon-light.svg">
  <img src="./assets/icons/auto-org-icon-dark-256.png" alt="auto-org" width="112" height="112">
</picture>

# auto-org (`.aorg`)

**Program autonomous organizations — with rules enforced by math, not prompts.**

[![Docs](https://img.shields.io/badge/Docs-auto--org.io-2563eb)](https://auto-org.io/)
[![NuGet](https://img.shields.io/badge/NuGet-AutoOrg.Cli-004880)](https://www.nuget.org/packages/AutoOrg.Cli)
[![PyPI](https://img.shields.io/badge/PyPI-autoorg--langgraph-3775A9)](https://pypi.org/project/autoorg-langgraph/)
[![Open in GitHub Codespaces](https://github.com/codespaces/badge.svg)](https://codespaces.new/danielgerlag/auto-org)

[Documentation](https://auto-org.io/) · [Try in browser](https://auto-org.io/#try-it) · [Quick start](#quick-start-offline-no-api-keys) · [Examples](https://auto-org.io/examples)

</div>

---

AI agents are great at reasoning and drafting, and unreliable at enforcing hard operational guarantees. **auto-org** is a declarative language (`.aorg`), formal verifier, and distributed runtime for building teams where **AI agents**, **deterministic stateful actors**, **typed tools**, and **human roles** collaborate safely.

- **Deterministic gates around LLMs:** Stateful actors enforce routing ACLs, state guards, budgets, and postconditions (`ensures`) around probabilistic agents.
- **Formally verified before deployment:** Built-in static analysis, SMT checks, bounded model checking (`aorg verify`), and unbounded proofs (`aorg prove`) catch broken approval gates and produce concrete counterexamples offline.
- **Safe side effects & human roles:** `irreversible` tools execute only in a post-commit durable outbox with deterministic idempotency keys; human `approval` and structured `task` gates park cleanly with SLAs and escalation.
- **Compile once, run anywhere:** One proof-carrying bundle (`*.orgir.json`) runs on the no-code [`aorg-server`](https://auto-org.io/server), [`.NET 10` (MAF & Orleans)](https://auto-org.io/maf-guide), or [`Python 3.12` (LangGraph)](https://auto-org.io/langgraph-guide).

---

## What `.aorg` looks like

Declare messages, human roles, `irreversible` tools, decision tables, stateful actors, and the invariants they must satisfy in one file:

```aorg
org ExpenseDesk version "0.1.0"

msg ExpenseClaim(claim_id: Id, amount_usd: Int)
msg ExpensePaid(claim_id: Id, amount_usd: Int)

role FinanceLead sla 8h timeout expire

approval ApproveExpense(claim_id: Id, amount_usd: Int) {
  prompt "Approve expense claim over $50"
}

irreversible tool PayoutApi {
  transfer(claim_id: Id, amount_usd: Int) -> Str
}

decision ApprovalTier(amount_usd: Int) first {
  amount_usd <= 50 => Auto
  else             => NeedsFinanceLead
}

actor ExpenseGateActor[claim_id: Id] {
  state {
    paid = false
    paid_usd = 0
    pending_usd = 0
    approvals: Set<Role> = {}
  }

  action pay(amount: Int) {
    paid = true
    paid_usd = amount
    call PayoutApi.transfer(claim_id, amount)
    emit ExpensePaid(claim_id, amount) -> External
  }

  on ExpenseClaim {amount_usd} from Employee {
    require !paid && pending_usd == 0 && amount_usd > 0
    match ApprovalTier(amount_usd) {
      Auto => do pay(amount_usd)
      NeedsFinanceLead => {
        pending_usd = amount_usd
        assign ApproveExpense(claim_id, pending_usd) -> FinanceLead
          for PayoutApi.transfer(claim_id, pending_usd)
      }
    }
  }

  on sig: ApproveExpense from FinanceLead {
    require !paid && pending_usd > 0
    if sig.approved {
      approvals += sig.role
      do pay(pending_usd)
    }
    pending_usd = 0
  }
}

verify HumanGateProof {
  bounds { Id: {"C1"} amount_usd: {25, 300} max_mailboxes: 4 max_agent_steps: 0 }
  input Employee: ExpenseClaim -> ExpenseGateActor

  effect PayoutApi.transfer from ExpenseGateActor {
    invariant ExactApproval: amount_usd > 50 implies approved_by(FinanceLead)
  }
}
```

Change `amount_usd <= 50` to `amount_usd <= 500`, run `aorg verify`, and the model checker immediately prints the exact counterexample trace showing how a $300 claim reaches `PayoutApi.transfer` without `FinanceLead`.

**[Try breaking an approval gate in the browser (no install) →](https://auto-org.io/#try-it)**

---

## Quick start (offline, no API keys)

Install the `aorg` CLI with Homebrew or Chocolatey ([other install methods](https://auto-org.io/installing-other)):

```bash
# macOS / Linux (Homebrew)
brew install autonomous-organization/tap/aorg

# Windows (Chocolatey)
choco install aorg --pre
```

Scaffold a starter organization, verify it offline, and open **Mission Control**:

```bash
aorg init my-org --target maf
aorg verify my-org/specs/org.aorg
aorg viz my-org/specs/org.aorg --mock-tools --port 5180
```

Open `http://127.0.0.1:5180/mission/` to dispatch messages, inspect live actor state, and resolve parked role tasks. Ready to host as a service? Install [`aorg-server`](https://auto-org.io/installing#aorg-server) and follow [Running with `aorg-server`](https://auto-org.io/server-tutorial).

---

## See a full company in action: PulseMetrics

PulseMetrics is a five-department example org (Support, Engineering, Growth Marketing, Finance, and Operations) running locally with scripted AI replies and no API keys required. A customer requests CSV export; Support briefs Engineering, an agent prepares a patch, a tech lead reviews the tested build, and once live, Marketing asks Finance to fund a launch campaign.

[![PulseMetrics activity replay showing messages across Support, Engineering, Growth Marketing, Finance, and Operations](./docs/public/demos/whole-company.gif)](https://auto-org.io/micro-saas-company)

[Run the PulseMetrics demo](https://auto-org.io/micro-saas-company) · [Read `company.live.aorg`](./examples/MicroSaaSCompany/company.live.aorg) · [View example README](./examples/MicroSaaSCompany/README.md)

---

## Capabilities

| Capability | What it does | Learn more |
| --- | --- | --- |
| **No-code server (`aorg-server`)** | Host any `.aorg` spec or signed `.orgir.json` bundle with durable ingress inbox, OpenAPI 3.1, Mission Control UI, Rendezvous/Orleans clustering, or multi-org `--mode api`. | [No-Code Server](https://auto-org.io/server) |
| **Inbound MCP gateway (`[mcp_server]`)** | Expose verified org workflows as typed MCP tools at `POST /mcp` so external agents (Claude, Copilot, VS Code) invoke governed workflows instead of raw irreversible tools. | [Verified Workflows as MCP Tools](https://auto-org.io/server/mcp) |
| **Behavioral policy diffs** | Re-check every baseline guarantee against a candidate PR and flag newly reachable violations, lost approval gates, or changed routing. | [`aorg diff --impact`](https://auto-org.io/cli#behavioral-policy-diffs) |
| **Counterfactual replay ("What if")** | Replay recorded production traces under a tweaked `tunable` or edited law side by side in Mission Control — zero live tool or LLM calls. | [Mission Control → What if](https://auto-org.io/observability#counterfactual-replay-in-mission-control-what-if) |
| **Bounded self-learning** | Optimize `tunable` thresholds against labeled traces strictly inside formally proven `[min..max]` bounds. | [Learning & Curation](https://auto-org.io/learning-and-curation) |
| **Structural redesign** | Propose a redesigned org route, prove it preserves the original guarantees, and gate rollout on signed approval. | [Offline redesign example](./examples/RefundDeskRedesign/README.md) |

---

## Runtimes, providers & ecosystem

- **Hosts:** Turnkey [`aorg-server`](https://auto-org.io/server) with Mission Control UI, [`.NET 10` SDK (MAF & Orleans)](https://auto-org.io/maf-guide), and [`Python 3.12` SDK (LangGraph & Deep Agents)](https://auto-org.io/langgraph-guide).
- **Model providers:** [Microsoft Foundry](https://auto-org.io/foundry), [Amazon Bedrock](https://auto-org.io/bedrock), [Google Vertex AI](https://auto-org.io/vertex), [OpenRouter](https://auto-org.io/openrouter), and [GitHub Copilot](https://auto-org.io/copilot) — switched in `bindings/aorg.<env>.toml` with zero `.aorg` changes.
- **Sandboxes:** [Local directory, Docker, Kubernetes (`agent-sandbox`), Azure Container Apps, Daytona, and E2B](https://auto-org.io/sandboxes) with zero-secret egress credential injection.
- **Editor & coding agents:** [VS Code extension](https://auto-org.io/vscode-extension) (syntax highlighting, live verification, counterexample stepping), [`aorg mcp import`](https://auto-org.io/tool-libraries), and Agent Skills via `aorg skill install` or `npx skills add danielgerlag/auto-org` ([Installing](https://auto-org.io/installing#install-coding-agent-skills)).

---

## Documentation

Full documentation lives at **[auto-org.io](https://auto-org.io/)**:

- **Start:** [Overview](https://auto-org.io/overview) · [Core concepts](https://auto-org.io/core-concepts) · [Installing](https://auto-org.io/installing) · [Language Basics](https://auto-org.io/language-tutorial) · [Verification Walkthrough](https://auto-org.io/verification-walkthrough) · [Running with `aorg-server`](https://auto-org.io/server-tutorial)
- **Examples:** [All Examples](https://auto-org.io/examples) · [6-Level Learning Curve](https://auto-org.io/learning-curve) · [Live Treasury Bank](https://auto-org.io/live-treasury-bank) · [MicroSaaS Company](https://auto-org.io/micro-saas-company) · [Memory Compartments](https://auto-org.io/memory-compartments) · [SLA Reminder Desk](https://auto-org.io/sla-reminder-desk) · [GitHub Software Factory](https://auto-org.io/github-factory-tutorial) · [Self-Learning Loop](https://auto-org.io/self-learning-tutorial)
- **Reference:** [Language Reference](https://auto-org.io/language) · [No-Code Server](https://auto-org.io/server) · [Tool Libraries & MCP](https://auto-org.io/tool-libraries) · [Formal Verification](https://auto-org.io/verification) · [Runtimes](https://auto-org.io/runtimes) · [CLI](https://auto-org.io/cli) · [VS Code Extension](https://auto-org.io/vscode-extension)
- **Deployment:** [AWS](https://auto-org.io/deploy-aws) · [Azure](https://auto-org.io/deploy-azure) · [Google Cloud](https://auto-org.io/deploy-gcp) · [Kubernetes](https://auto-org.io/deploy-kubernetes) · [Custom SDK Apps](https://auto-org.io/deploy-sdk)

---

## Development & running from a clone

```bash
git clone https://github.com/danielgerlag/auto-org.git
cd auto-org

# .NET 10 test suite (run `mise install` once for local TLA+ TLC tests)
dotnet test AutoOrg.slnx

# Python 3.12 test suite
cd src/langgraph && python3.12 -m venv .venv && .venv/bin/pip install -e ".[dev,deepagents]" && .venv/bin/pytest -v

# Run a pre-compiled Python example without the .NET SDK
pip install --pre autoorg-langgraph
python examples/ExternContractGate/langgraph/app.py

# Local docs preview
cd docs && npm install && npm run docs:dev
```

*Note: Examples on `main` can use `.aorg` syntax newer than the latest release. If you installed a released `aorg` CLI, check out the matching release tag before running repository examples.*
