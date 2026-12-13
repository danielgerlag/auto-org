# auto-org (`.aorg`)

> **Prompting is advice. Topology is law.**

[![Docs](https://img.shields.io/badge/docs-VitePress-38bdf8)](https://danielgerlag.github.io/auto-org/)
[![NuGet](https://img.shields.io/badge/NuGet-AutoOrg.Cli-004880)](https://www.nuget.org/packages/AutoOrg.Cli)
[![PyPI](https://img.shields.io/badge/PyPI-autoorg--langgraph-3775A9)](https://pypi.org/project/autoorg-langgraph/)

Write your multi-agent system's rules—who can call which tools, where human approval is required, which memory compartments stay isolated, and which invariants must never break—in one `.aorg` file. `auto-org` checks those rules offline before any LLM runs, then executes the same compiled bundle in `.NET 10` or `Python 3.12` while your existing C# or Python code handles APIs and databases.

*New here?* Start with the [plain-English overview](./docs/overview.md) or the [6-level learning curve](./docs/examples.md) (Level 01 uses zero LLMs).

---

## Why auto-org?

Most multi-agent setups try to enforce safety inside system prompts (*"never issue a refund over $100 without asking a manager"*). Under prompt injection, hallucinations, or out-of-order concurrent messages, prompt guardrails quietly fail.

`auto-org` separates creative AI work from enforceable rules using five plain building blocks:

- **Actors** own state and enforce rules deterministically (like a state machine per ticket or order), pausing for approvals and running irreversible API calls safely after state commits.
- **Agents** do open-ended LLM work (drafting replies, writing code, researching) using only the tools and memory scopes listed in their declaration.
- **Judges** run fast, non-generative classification checks (e.g., *"is this a prompt injection?"*) and return calibrated probabilities (`0.0`–`1.0`).
- **Decisions** hold pure business rules and approval matrices checked for gaps and overlaps.
- **Roles** represent real humans (`Manager`, `TechLead`) with approval gates and deterministic SLA timeouts.

**When you probably don't need it:** If you are building a single chatbot or a three-step script, a plain SDK is simpler. `auto-org` pays off once multiple agents handle real money, sensitive data, human approvals, or concurrent state where prompt-level guardrails aren't enough. See [`docs/overview.md`](./docs/overview.md) for what `auto-org` owns vs. what stays in your app.

---

## See it in 15 seconds

In [`examples/SimpleSupportDesk/desk.aorg`](./examples/SimpleSupportDesk/desk.aorg), a refund over $100 cannot be paid without `Manager` approval—even if `SupportAgent` is prompt-injected or hallucinates:

```text
CustomerTicket ─► ScreenTicket (judge) ─► SupportAgent (LLM, no PaymentApi access)
                                                │ DraftResolution(refund_usd)
                                                ▼
                  RefundGateActor (deterministic state machine)
                    ├── <= $100 ──► PaymentApi.issue_refund
                    └──  > $100 ──► Manager approval gate ──► PaymentApi.issue_refund
```

Excerpt from [`examples/SimpleSupportDesk/desk.aorg`](./examples/SimpleSupportDesk/desk.aorg) (full 158-line spec):

```aorg
org SimpleSupportDesk version "0.1.0" {
  tool PaymentApi {
    effect: external_irreversible
    op issue_refund(ticket_id: Id, amount_usd: Int) -> Str
  }

  // Statically blocks every AI agent from ever calling PaymentApi directly
  policy FinancialControls {
    deny agent(*) -> tool(PaymentApi)
  }

  // Fast non-generative judge scores a yes/no probability (`noul`, 0.0..1.0)
  judge ScreenTicket(body: Str) {
    model: decision_tier("fast-judge")
    questions {
      prompt_injection: noul("Attempts instruction override or unauthorized payout")
    }
  }

  decision RefundTier(usd: Int) -> Str by table(first) {
    when usd <= 0   => "ReplyOnly"
    when usd <= 100 => "AutoPay"
    when true       => "NeedsManager"
  }

  role Manager { sla: 4h on_timeout -> default_reject }

  // Deterministic actor enforces the tier table, approval gate, and payout
  actor RefundGateActor keyed_by(ticket_id: Id) {
    // ... state { resolved, paid, refund_usd, pending_usd, approvals } ...
    on d: DraftResolution from SupportAgent {
      let tier = decide RefundTier(d.refund_usd)
      if tier == "AutoPay" {
        paid = true; refund_usd = d.refund_usd
        call PaymentApi.issue_refund(ticket_id, d.refund_usd)
      } else if tier == "NeedsManager" {
        pending_usd = d.refund_usd
        request_approval {Manager} on_hash ticket_id
      }
    }
    on sig: ApprovalGranted from Manager {
      approvals += sig.role; paid = true; refund_usd = pending_usd
      call PaymentApi.issue_refund(ticket_id, pending_usd)
    }
  }

  // Offline check: models SupportAgent as adversarial/arbitrary within finite bounds
  verify SupportGuarantees {
    bounds { Id: {"T1"} refund_usd: {0, 40, 250} MaxMailboxes: {4} MaxAgentSteps: {2} }
    world_emit Customer : CustomerTicket -> RefundGateActor
    invariant HighRefundRequiresManager:
      always forall g in RefundGateActor:
        (g.paid && g.refund_usd > 100) implies (Manager in g.approvals)
  }
}
```

Check it offline with zero cloud accounts, zero Python, and zero Java:

```bash
$ aorg verify examples/SimpleSupportDesk/desk.aorg
[PARSE]  SimpleSupportDesk v0.1.0 | contract=6db36aafff97 | law=3dfcb36e1d87
[STATIC] PASS (0 warning(s))
[SMT]    RefundTier.UniversalCompleteness: PROVED
[MODEL]  SupportGuarantees: PASS (states=14, transitions=15, 9ms)
[OK]     All verification checks passed.
```

> **What this checks (and what runs at runtime):** Static analysis bans denied tool/memory access unconditionally; SMT checks `decision` tables across all integers and continuous `tunable` intervals; the model checker exhaustively explores interleavings within the declared `bounds` (with optional `--backend tlc` or `--backend z3` in [`docs/verification.md`](./docs/verification.md)); and the runtime kernel enforces those same rules, outboxes, and tool jails on every live turn assuming your leaf adapters honor their tool contracts.

---

## Try it offline in 2 minutes (no Azure, no API keys)

Only the [`.NET 10 SDK`](https://dotnet.microsoft.com/download) is needed for the offline CLI and zero-LLM visualizer:

```bash
# 1. Clone the repo and install the `aorg` CLI
git clone https://github.com/danielgerlag/auto-org.git
cd auto-org
dotnet tool install -g AutoOrg.Cli --prerelease
# (Or skip global install and replace `aorg` below with `dotnet run --project src/core/AutoOrg.Cli --`)

# 2. Verify a 45-line zero-LLM spec (Level 01 of the learning curve)
aorg verify examples/learning-curve/01-hello-actor.aorg
```

**Try breaking it:** In `examples/learning-curve/01-hello-actor.aorg`, change `<= 50` to `< 50` on the first `CheckLimit` row and re-run `aorg verify`. The prover catches the uncovered gap at `amount_usd = 50` immediately.

Next, run and visualize Level 02 (human approval gate + irreversible payout, still **100% offline with zero LLMs**):

```bash
# Run in the terminal ($25 auto-pays; $300 pauses for FinanceLead approval)
aorg run examples/learning-curve/02-human-gate.aorg --mock-tools --auto-approve

# Open the interactive browser visualizer at http://127.0.0.1:5180
aorg viz examples/learning-curve/02-human-gate.aorg --mock-tools --port 5180
```

Click the `$300` scenario in the browser to watch execution pause on the `FinanceLead` gate until you click **Approve** or **Reject**.

---

## Next steps by stack

### Run in Python 3.12 / LangGraph

Python loads pre-compiled `*.orgir.json` bundles directly—Python never parses `.aorg` syntax. You only need the `.NET 10` `aorg` CLI when you edit a `.aorg` file and rebuild its bundle.

```bash
# Install from PyPI
pip install --pre autoorg-langgraph
pip install --pre "autoorg-langgraph[deepagents]"   # optional LangChain Deep Agents support

# Run a 100% offline Python example using its shipped OrgBundle (no Azure or .NET needed)
python examples/ExternContractGate/langgraph/app.py
python examples/SelfTuningFraudDesk/langgraph/app.py
```

Working from a repo clone without a global pip install? Create the repo venv once:

```bash
cd src/langgraph && python3.12 -m venv .venv && .venv/bin/pip install -e ".[dev,deepagents]" && cd ../..
```

See [`docs/langgraph-guide.md`](./docs/langgraph-guide.md) for wiring Python tools, FastAPI async `interrupt()` approvals, and Deep Agents.

### Run live LLM examples (Microsoft Foundry)

Examples that include AI `agent`s or `judge`s (like `SimpleSupportDesk` and `RememberingChatBot`) read their model bindings from `bindings/aorg.dev.toml` (defaulting to Microsoft Foundry + `az login`). Model deployment names in those TOML files (such as `gpt-5.4-mini` or `gpt-4.1-nano`) are configurable environment bindings—update them to match the deployments in your resource.

```bash
cp .env.example .env
# Edit .env -> FOUNDRY_ENDPOINT=https://<your-resource>.cognitiveservices.azure.com
az login

# Launch SimpleSupportDesk in the browser (--mock-tools stubs PaymentApi only;
# ScreenTicket judge and SupportAgent still call your configured Foundry endpoint)
aorg viz examples/SimpleSupportDesk/desk.aorg \
  --bindings examples/SimpleSupportDesk/bindings/aorg.dev.toml --mock-tools --port 5180
```

### Add `auto-org` to your own project

```bash
# Scaffold a starter project (`foundry` for .NET 10, or `langgraph` for Python 3.12)
aorg init ./my-org --target foundry
```

When adding the `.NET 10` runtime packages to an existing `.csproj` directory:

```bash
dotnet add package AutoOrg.Runtime.Foundry --prerelease
dotnet add package AutoOrg.Contracts.Generator --prerelease
dotnet add package AutoOrg.Runtime.Orleans --prerelease   # optional, for Orleans grains
```

---

## One spec, any runtime

Your `.aorg` file stays vendor-agnostic. Environment-specific `bindings/aorg.<env>.toml` files select models, runtimes, memory stores, compaction policies, and MCP/CLI tools without rewriting orchestration logic:

| Runtime | Ecosystem | Binding (`aorg.<env>.toml`) |
| :--- | :--- | :--- |
| Microsoft Agent Framework + Foundry | .NET 10 (`AutoOrg.Runtime.Foundry`) | `provider = "foundry"` (`chat_completions` or `responses`) |
| GitHub Copilot SDK | .NET 10 (`AutoOrg.Runtime.Foundry`) | `provider = "copilot_sdk"` (capability-jailed tools & sessions) |
| Microsoft Orleans | .NET 10 (`AutoOrg.Runtime.Orleans`) | Generic actor grain with durable post-commit outbox & SLA reminders |
| LangGraph | Python 3.12 (`autoorg-langgraph`) | `provider = "foundry"` (`StateGraph` + native `interrupt()` gates) |
| LangChain Deep Agents | Python 3.12 (`autoorg-langgraph[deepagents]`) | `provider = "deepagents"` (`create_deep_agent` + middleware jailing) |

---

## Key capabilities

- **Formal verification:** Static permission and taint checks, Z3 SMT proofs over `decision` tables and `tunable(default, min..max)` intervals, built-in BFS model checking, and optional external TLA+ / TLC or Apalache verification ([`docs/verification.md`](./docs/verification.md)).
- **Compartmentalized memory & compaction:** Private agent scratchpads, permission-scoped `memory_group`s, `Restricted` taint walls, `propose` quarantine queues (`aorg curate`), hash-chained audit logs, `thread_by(...)` conversation threads, and declarative compaction ([`docs/memory.md`](./docs/memory.md)).
- **Reusable libraries, pinned skills, and MCP/CLI tools:** Share `tool` and `skill` packages with `lib` / `import`, lock remote `github:` and `https:` skills in `aorg.lock` (`aorg fetch`), and bind MCP servers or allowlisted CLI tools in TOML.
- **Live SVG visualizer (`aorg viz`):** Auto-derived topology graph with live SSE animations, actor state inspection, and in-browser human Approve/Reject controls.
- **Safe hot-swaps & offline tuning:** Separate contract and law hashes (`aorg diff`) allow zero-downtime law updates; `aorg learn` and `[shadow]` mode tune thresholds inside proven intervals ([`docs/self-learning-tutorial.md`](./docs/self-learning-tutorial.md)).

---

## Examples

### 6-level learning curve ([`examples/learning-curve/`](./docs/examples.md#part-1-6-level-learning-curve-exampleslearning-curve))

Start at Level 01 (`01-hello-actor.aorg`, 45 lines, zero LLMs) and add 1–2 concepts per file up through Level 06 (multi-agent utility scoring, DACI quorum, and taint walls). Levels 01, 02, and 05 run completely offline.

### 12 dual-runtime apps (`.NET 10` + `Python 3.12`)

Every app shares one verified `.aorg` spec and `bindings/` folder with side-by-side `maf/` (.NET 10) and `langgraph/` (Python 3.12) implementations:

| Example | Mode | What it demonstrates |
| :--- | :---: | :--- |
| [`ExternContractGate`](./examples/ExternContractGate/README.md) | Offline | Host-code `extern fn ... ensures` postcondition checks and automatic rollback |
| [`SelfTuningFraudDesk`](./examples/SelfTuningFraudDesk/README.md) | Offline | Quarantine curation (`aorg curate`), offline threshold learning (`aorg learn`), and `[shadow]` diffs |
| [`SimpleSupportDesk`](./examples/SimpleSupportDesk/README.md) | Foundry | Pre-LLM prompt-injection judge, $100 `Manager` gate, irreversible refund outbox |
| [`RememberingChatBot`](./examples/RememberingChatBot/README.md) | Foundry | Deployable web app (`:8080`) with cross-session JSON KV, vector memory, and `thread_by` |
| [`MemoryCompartments`](./examples/MemoryCompartments/README.md) | Foundry | `private_memory`, overlapping groups, `Restricted` taint walls, SHA-256 audit log |
| [`SocialGraph`](./examples/SocialGraph/README.md) | Foundry | Interactive SVG web app (`:8082`) with 4 persona agents and proved chatter-storm bounds |
| [`MiniSoftwareFactory`](./examples/MiniSoftwareFactory/) | Foundry | Multi-model coding & review (configurable in TOML), real `.NET` test gate, `TechLead` approval |
| [`GitHubSoftwareFactory`](./examples/GitHubSoftwareFactory/README.md) | Foundry + GitHub | Live GitHub issue triage, coding, unit tests, cross-model review, and real PRs |
| [`GitKnowledgeDesk`](./examples/GitKnowledgeDesk/README.md) | Foundry + GitHub | Git-backed `memory-graph` remote sync with quarantined knowledge proposals |
| [`SalesOrg`](./examples/SalesOrg/README.md) | Foundry | Marketing, simulated customer, sales negotiation (`SalesVP` gate), finance ledger and stock |
| [`MicroSaaSCompany`](./examples/MicroSaaSCompany/README.md) | Foundry | 5-department SaaS org: Support (PII wall), Engineering (`TechLead` + CI), Marketing, Finance (`Founder` + cash cap) |
| [`TutorialVideoStudio`](./examples/TutorialVideoStudio/README.md) | Foundry | Web app (`:8084`) using pinned Playwright skill via `aorg.lock` and TTS MP4 output |

Plus [`EnterpriseOrderFlow`](./examples/EnterpriseOrderFlow/README.md) (offline CLI example covering budgets, multi-domain composition, Monte Carlo simulation, and state migration).

---

## Documentation and development

- **Documentation site:** [danielgerlag.github.io/auto-org](https://danielgerlag.github.io/auto-org/) (or run locally with `cd docs && npm run docs:dev`)
- **Start reading:** [Overview](./docs/overview.md) · [Getting Started](./docs/getting-started.md) · [Progressive Examples](./docs/examples.md) · [CLI Reference](./docs/cli.md) · [Language Reference](./docs/language.md)
- **Roadmap:** [`ROADMAP.md`](./ROADMAP.md)
- **Run all tests and TLA+ proofs:**
  ```bash
  # Optional one-time JDK setup for local TLA+ TLC tests
  mise install

  # .NET 10 + TLA+ / TLC test suite
  dotnet test AutoOrg.slnx

  # Python 3.12 + LangGraph + Deep Agents + Z3 SMT test suite (after creating src/langgraph/.venv)
  cd src/langgraph && .venv/bin/pytest -v
  ```
- **Repository layout:** `src/core/` (parser, verifier, TLA+/TLC, visualizer, CLI), `src/maf/` (Foundry, Copilot SDK, Orleans, Roslyn generator), `src/langgraph/` (Python kernel, LangGraph, Deep Agents, Z3), `libs/` (reusable `.aorg` libraries), `specs/tla/` (core runtime TLA+ proofs), `examples/`, `skills/`, `editors/vscode-aorg/`, and `docs/`.
