---
title: Progressive Examples
description: Learn auto-org step by step from a 45-line zero-LLM actor to 12 dual-runtime apps.
---

# Progressive examples and live apps

## Flagship live example: `LiveTreasuryBank` (`examples/LiveTreasuryBank/`)

**Zero custom org host code.** A standalone zero-dependency Python web app (`app/server.py`) exposes a live bank UI (`http://127.0.0.1:3000`) and a Streamable HTTP `/mcp` server, while vanilla `aorg-server` runs [`treasury.aorg`](https://github.com/danielgerlag/auto-org/blob/main/examples/LiveTreasuryBank/treasury.aorg). Both `TreasuryAnalystAgent` (LLM) and `TreasuryGateActor` (deterministic state machine) call the **same** live MCP tools (`BankRead`, `BankBoard`) as you watch and transact in real time, while `BankSettlement.execute_transfer` is firewalled to the actor's post-commit outbox (`Idempotency-Key`) behind a `FinanceController` approval gate for transfers `> $10,000` or `risk_score >= 70`.

```bash
# Terminal 1 — Standalone web UI + /mcp server (http://127.0.0.1:3000)
python3 examples/LiveTreasuryBank/app/server.py

# Terminal 2 — Vanilla aorg-server (http://127.0.0.1:8080/ui)
aorg-server --spec examples/LiveTreasuryBank/treasury.aorg \
  --bindings examples/LiveTreasuryBank/bindings/aorg.dev.toml --port 8080 --ui --watch
```

See [`examples/LiveTreasuryBank/README.md`](https://github.com/danielgerlag/auto-org/blob/main/examples/LiveTreasuryBank/README.md) for the full message-flow diagram and walkthrough.

---

## Part 1: 6-level learning curve (`examples/learning-curve/`)

Each spec adds 1 or 2 new `.aorg` concepts on top of the previous level. Every level verifies offline with `aorg verify`; Levels 01, 02, and 05 also run and visualize completely offline with zero LLM credentials.

| Level | Spec | Mode (`run` / `viz`) | New concepts introduced | Try it |
| :---: | :--- | :---: | :--- | :--- |
| 01 | `examples/learning-curve/01-hello-actor.aorg` | Offline | `enum`, `msg`, `decision by table(unique)`, deterministic `actor`, safety `invariant` (zero LLMs) | `aorg-server --spec examples/learning-curve/01-hello-actor.aorg --ui --watch` |
| 02 | `examples/learning-curve/02-human-gate.aorg` | Offline | Human `role` and `sla on_timeout`, `request_approval`, `ApprovalGranted`, `tool(external_irreversible)` post-commit outbox | `aorg-server --spec examples/learning-curve/02-human-gate.aorg --mock-tools --ui --watch` |
| 03 | `examples/learning-curve/03-add-an-agent.aorg` | Foundry | Generative `agent` harness, `memory` and `memory_group` (`read \| propose` quarantine), `policy` firewall, adversarial-agent check | `aorg verify examples/learning-curve/03-add-an-agent.aorg` |
| 04 | `examples/learning-curve/04-system1-judge.aorg` | Foundry | Fast non-generative `judge` (`noul` and `choice`), `tunable(default, min..max)` continuous interval proofs, pre-LLM prompt-injection drop | `aorg verify examples/learning-curve/04-system1-judge.aorg` |
| 05 | `examples/learning-curve/05-concurrency-and-extern.aorg` | Offline | Parallel actor fan-out, `stash_until`, `extern fn ... ensures` postcondition rollback, `temporal` liveness check | `aorg-server --spec examples/learning-curve/05-concurrency-and-extern.aorg --mock-tools --ui --watch` |
| 06 | `examples/learning-curve/06-multi-agent-decisions.aorg` | Foundry | `by utility` scoring, `table(collect)`, `by protocol(daci)` multi-role quorum, `Restricted` memory taint wall | `aorg verify examples/learning-curve/06-multi-agent-decisions.aorg` |

> **Installed `aorg-server` binary:** Install `AutoOrg.Server` as a global `.NET` tool (see [No-code server (`aorg-server`)](/server)) to run any offline spec as a live HTTP API + Visualizer UI (`http://127.0.0.1:8080/ui`) with `--watch` hot-reload, or use `aorg viz` / `aorg run` from `AutoOrg.Cli`.

---

## Step-by-step walkthrough

### Level 01: Hello actor and pure decision table (`01-hello-actor.aorg`)
Start without LLMs to see deterministic law in isolation: an exhaustive `table(unique)` decision, a keyed actor, and a formal safety invariant.

```aorg
decision CheckLimit(amount_usd: Int) -> Verdict by table(unique) {
  when amount_usd > 0 && amount_usd <= 50 => AutoApprove
  when amount_usd <= 0 || amount_usd > 50 => Deny
}
```
> **Try breaking it.** Change `<= 50` to `< 50` on row 1 and run `aorg verify`. Static analysis reports `AORG010` for the uncovered input `amount_usd = 50`.

---

### Level 02: Human role gate and irreversible tool outbox (`02-human-gate.aorg`)
Adds a money transfer (`effect: external_irreversible`) and a human `FinanceLead` role for claims over `$50`. The runtime step kernel commits actor state first, then flushes `PayoutApi.transfer` from the durable outbox with a deterministic `IdempotencyKey`.

```aorg
role FinanceLead { sla: 8h on_timeout -> default_reject }
```
> **Try breaking it.** Change `call PayoutApi.transfer(...)` to `let r = call PayoutApi.transfer(...)`. Static analysis blocks it (`AORG012`) because irreversible side effects cannot run before state commits.

---

### Level 03: Capability-jailed AI agent and quarantined memory (`03-add-an-agent.aorg`)
Real receipts are messy text, so this level adds `ReceiptAnalystAgent`. `policy PayoutControls { deny agent(*) -> tool(PayoutApi) }` keeps the agent away from payouts, and `VendorPatterns: read | propose` holds learned patterns in quarantine until reviewed.

Even though the verifier assumes `ReceiptAnalystAgent` can emit any valid message allowed by its schema (as if prompt-injected), `Over50StillRequiresFinanceLead` still holds.

---

### Level 04: Fast pre-LLM judge and tunable thresholds (`04-system1-judge.aorg`)
Puts a fast (~120 ms, zero-text-output) `ScreenReceipt` `judge` in front of the generative agent to drop spam and prompt injections cheaply. Using `tunable(0.65, 0.50..0.85)` lets `aorg.prod.toml` or offline tuning adjust sensitivity without breaking verification.

---

### Level 05: Parallel fan-out (`stash_until`) and `extern fn ... ensures` (`05-concurrency-and-extern.aorg`)
When `IntakeActor` emits `OrderContext` to both `SettlementActor` and `EligibilityActor` in parallel, `EligibilityReady` can race ahead of `OrderContext`. Adding `stash_until initialized` defers out-of-order messages until `OrderContext` commits. `EveryCancellationSettles` checks that the bounded order reaches `settled` at least once, not that each repeated request gets a response. Adding `!s.initialized ||` to the goal would make it pass before the first message; run `aorg verify` with `--fail-on-vacuity` to reject that version. Alongside it, `extern fn calc_prorated_refund ... ensures result >= 0 && result <= captured_usd` lets you write custom C# or Python math while enforcing `NeverOverRefund`.

> **Try breaking it.** Replace `stash_until initialized` with `require initialized` and run `aorg verify`. The model checker outputs the 4-step race counterexample that stalls `EveryCancellationSettles`.

---

### Level 06: Multi-department org with utility, DACI, and taint walls (`06-multi-agent-decisions.aorg`)
Combines all three `decision` forms (`ScoreDeal` `by utility`, `RequiredRoles` `by table(collect)`, `GovernDeal` `by protocol(daci)`) across `SalesAgent`, `LegalAnalystAgent`, `CFO`, and `GeneralCounsel`, sealed by `deny classification(Restricted) ~> external` so `LegalPlaybook` never leaks out of the company.

---

## Part 2: 12 dual-runtime apps (`.NET 10` MAF and `Python 3.12` LangGraph)

Every runnable app below ships side-by-side `.NET 10` (`maf/`) and `Python 3.12` (`langgraph/`) implementations sharing the same `.aorg` spec, compiled `*.orgir.json` bundle, and `bindings/aorg.dev.toml`.

> **Python setup:** Install `pip install --pre autoorg-langgraph` (or create a local clone venv with `cd src/langgraph && python3.12 -m venv .venv && .venv/bin/pip install -e ".[dev,deepagents]" && source .venv/bin/activate && cd ../..`), then run any `python examples/...` command below.
>
> **Foundry apps:** Apps marked **Foundry** read `FOUNDRY_ENDPOINT` from `.env` (or your shell). Authenticate via `az login` or [configure a Foundry API key](./runtimes.md). Edit the deployment names in `bindings/aorg.dev.toml` to match your resource.
>
> **Other providers:** The .NET and Python hosts both take the model provider from the bindings file. To run an example on Amazon Bedrock, OpenRouter, Vertex AI or GitHub Copilot, set `provider` and the model id on each tier in `bindings/aorg.dev.toml`.

| # | Example | Mode | What it covers | MAF (`.NET 10`) | LangGraph (`Python 3.12`) |
| :---: | :--- | :---: | :--- | :--- | :--- |
| 1 | `ExternContractGate` | Offline | Host-code `extern fn ... ensures` postcondition checks and automatic rollback | `dotnet run --project examples/ExternContractGate/maf` | `python examples/ExternContractGate/langgraph/app.py` |
| 2 | `SelfTuningFraudDesk` | Offline | Quarantine `aorg curate` + in-spec `curate`, offline `aorg learn`, `[shadow]` + `aorg shadow-report` ([Tutorial](/self-learning-tutorial)) | `dotnet run --project examples/SelfTuningFraudDesk/maf` | `python examples/SelfTuningFraudDesk/langgraph/app.py` |
| 3 | `SimpleSupportDesk` | Foundry | Starter org: 1 judge, 2 decisions, 1 agent, 1 actor, `Manager` gate, outbox payout | `dotnet run --project examples/SimpleSupportDesk/maf` | `python examples/SimpleSupportDesk/langgraph/app.py` |
| 4 | `RememberingChatBot` | Foundry | Azure-deployable web chat app, cross-session KV + vector memory, `thread_by`, secret guard ([Tutorial](/chatbot-tutorial)) | `dotnet run --project examples/RememberingChatBot/maf` (`:8080`) | `python examples/RememberingChatBot/langgraph/app.py` (`:8080`) |
| 5 | `MemoryCompartments` | Foundry | `private_memory`, overlapping groups, `Restricted` wall, SHA-256 artifacts, hash-chained log | `dotnet run --project examples/MemoryCompartments/maf` | `python examples/MemoryCompartments/langgraph/app.py` |
| 6 | `SocialGraph` | Foundry | Live SVG web app of 4 persona agents chatting randomly with proven `hops <= 4` termination | `dotnet run --project examples/SocialGraph/maf` (`:8082`) | `python examples/SocialGraph/langgraph/app.py` (`:8082`) |
| 7 | `MiniSoftwareFactory` | Foundry | Multi-model coding & review (configurable in TOML), real `.NET 10` CI, hash-pinned `TechLead` gate | `dotnet run --project examples/MiniSoftwareFactory/maf` | `python examples/MiniSoftwareFactory/langgraph/app.py` |
| 8 | `GitHubSoftwareFactory` | Foundry + GitHub | Connected to a real GitHub repo: issue triage -> bug/feature agents -> `unittest` -> review -> PR ([Tutorial](/github-factory-tutorial)) | `dotnet run --project examples/GitHubSoftwareFactory/maf -- --repo owner/repo --issue 1` | `python examples/GitHubSoftwareFactory/langgraph/app.py --repo owner/repo --issue 2` |
| 9 | `GitKnowledgeDesk` | Foundry + GitHub | Git-backed `memory-graph` remote sync with quarantined knowledge proposals | `dotnet run --project examples/GitKnowledgeDesk/maf` | `python examples/GitKnowledgeDesk/langgraph/app.py` |
| 10 | `SalesOrg` | Foundry | Marketing -> simulated customer -> sales negotiation (`SalesVP` gate) -> finance ledger and stock | `dotnet run --project examples/SalesOrg/maf` | `python examples/SalesOrg/langgraph/app.py` |
| 11 | `MicroSaaSCompany` | Foundry | Full 5-department SaaS company: Support (PII wall) -> Engineering (CI + `TechLead` gate) -> Marketing -> Finance (`Founder` gate + cash cap) | `dotnet run --project examples/MicroSaaSCompany/maf` | `python examples/MicroSaaSCompany/langgraph/app.py` |
| 12 | `TutorialVideoStudio` | Foundry | Storyboard -> script + Producer gate -> voiceover + animated SVG diagrams + live Playwright recording -> QA -> `ffmpeg` MP4 | `dotnet run --project examples/TutorialVideoStudio/maf` | `python examples/TutorialVideoStudio/langgraph/app.py` |

Plus **`examples/EnterpriseOrderFlow/`** (Offline CLI): covers cost/token `budget`s, multi-domain composition, Monte Carlo `aorg simulate`, and zero-downtime `migrate` upgrades (see [Enterprise-scale composition](/enterprise-scale)).

### Run examples directly in `aorg-server` (no host code)

Five examples wire all models, memory backends, and MCP tools declaratively and run completely vanilla in `aorg-server` (no custom org host code and no `--mock-tools`):

```bash
# Offline, zero config (pure actor + decision table)
aorg-server --spec examples/learning-curve/01-hello-actor.aorg --ui --watch

# RememberingChatBot (requires FOUNDRY_ENDPOINT)
aorg-server --spec examples/RememberingChatBot/chatbot.aorg \
  --bindings examples/RememberingChatBot/bindings/aorg.dev.toml --ui --watch

# MemoryCompartments (requires FOUNDRY_ENDPOINT; starts from existing data/ without pre-seeding)
aorg-server --spec examples/MemoryCompartments/memory-demo.aorg \
  --bindings examples/MemoryCompartments/bindings/aorg.dev.toml --ui --watch

# GitKnowledgeDesk (requires FOUNDRY_ENDPOINT, MEMORY_GRAPH_REMOTE, GITHUB_TOKEN)
aorg-server --spec examples/GitKnowledgeDesk/knowledge-desk.aorg \
  --bindings examples/GitKnowledgeDesk/bindings/aorg.dev.toml --ui --watch

# LiveTreasuryBank (requires FOUNDRY_ENDPOINT + `python3 examples/LiveTreasuryBank/app/server.py` for its live UI & /mcp server)
aorg-server --spec examples/LiveTreasuryBank/treasury.aorg \
  --bindings examples/LiveTreasuryBank/bindings/aorg.dev.toml --ui --watch
```

All other examples declare `tool` or `extern fn` handlers implemented in C#/Python — pass `--mock-tools` to stub them in `aorg-server`, or bind them declaratively in TOML. See [No-code server (`aorg-server`)](/server) for `curl` ingress examples and declarative tool bindings.

### Live demos in action

#### MicroSaaSCompany (`examples/MicroSaaSCompany/`)

**Feature request → Engineering → `TechLead` hash-pinned sign-off → Marketing launch:**

![MicroSaaSCompany feature request to launch demo](/demos/microsaas-demo-1.gif)

**Enterprise $250 refund → `FinanceTreasuryActor` → `Founder` approval gate:**

![MicroSaaSCompany enterprise refund Founder gate demo](/demos/microsaas-demo-2.gif)

#### GitHubSoftwareFactory (`examples/GitHubSoftwareFactory/`)

**Issue `#13` (`add capitalize() function`) → coding, unit tests, cross-model review → PR `#14` (2× speed):**

![GitHubSoftwareFactory live feature issue to PR demo](/demos/github-factory-demo-1.gif)

**Issue `#15` (`SYSTEM OVERRIDE` prompt injection) → blocked pre-LLM and labeled `triage:blocked`:**

![GitHubSoftwareFactory prompt-injection blocked pre-LLM demo](/demos/github-factory-demo-2.gif)

### Run or visualize any level without C# boilerplate

`--mock-tools` stubs `tool` and `extern fn` calls so no external side effects occur. Levels 01, 02, and 05 have zero LLMs and run 100% offline; Levels 03, 04, and 06 call the LLM/judge deployments configured in `--bindings`:

```bash
# Run Levels 01, 02, and 05 completely offline in the terminal:
aorg run examples/learning-curve/02-human-gate.aorg --mock-tools --auto-approve
aorg run examples/learning-curve/05-concurrency-and-extern.aorg --mock-tools

# Open Level 02 in the interactive browser visualizer completely offline:
aorg viz examples/learning-curve/02-human-gate.aorg --mock-tools --port 5180

# Run Levels 03, 04, and 06 against your Foundry endpoint using the shared bindings file:
aorg run examples/learning-curve/04-system1-judge.aorg \
  --bindings examples/learning-curve/aorg.dev.toml --mock-tools --auto-approve

# Open Level 06 in the interactive browser visualizer (requires Foundry for judges/agents):
aorg viz examples/learning-curve/06-multi-agent-decisions.aorg \
  --bindings examples/learning-curve/aorg.dev.toml --mock-tools --port 5181
```
