---
title: Progressive Examples
description: Learn auto-org step by step from a 40-line deterministic actor to a multi-model autonomous software factory.
---

# Progressive examples and live apps

## Part 1: 6-level learning curve (`examples/learning-curve/`)

Each spec adds 1 or 2 new `.aorg` concepts on top of the previous level and runs right away with `aorg verify`, `aorg run`, and `aorg viz`.

| Level | Spec | New concepts introduced | Try it |
| :---: | :--- | :--- | :--- |
| 01 | `examples/learning-curve/01-hello-actor.aorg` | `enum`, `msg`, `decision by table(unique)`, deterministic `actor`, safety `invariant` (zero LLMs) | `aorg verify examples/learning-curve/01-hello-actor.aorg` |
| 02 | `examples/learning-curve/02-human-gate.aorg` | Human `role` and `sla on_timeout`, `request_approval`, `ApprovalGranted`, `tool(external_irreversible)` post-commit outbox | `aorg verify examples/learning-curve/02-human-gate.aorg` |
| 03 | `examples/learning-curve/03-add-an-agent.aorg` | Generative `agent` harness, `memory` and `memory_group` (`read \| propose` quarantine), `policy` firewall, demonic-agent proof | `aorg verify examples/learning-curve/03-add-an-agent.aorg` |
| 04 | `examples/learning-curve/04-system1-judge.aorg` | System-1 `judge` (`noul` and `choice`), `tunable(default, min..max)` continuous interval proofs, zero-LLM prompt-injection drop | `aorg verify examples/learning-curve/04-system1-judge.aorg` |
| 05 | `examples/learning-curve/05-concurrency-and-extern.aorg` | Parallel actor fan-out, `stash_until`, `extern fn ... ensures` postcondition rollback, `temporal` liveness proof | `aorg verify examples/learning-curve/05-concurrency-and-extern.aorg` |
| 06 | `examples/learning-curve/06-multi-agent-decisions.aorg` | `by utility` scoring, `table(collect)`, `by protocol(daci)` multi-role quorum, `Restricted` memory taint wall | `aorg verify examples/learning-curve/06-multi-agent-decisions.aorg` |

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
> **Try breaking it.** Change `<= 50` to `< 50` on row 1 and run `aorg verify`. `DecisionIntervalProver` catches the uncovered gap at `amount_usd=50`.

---

### Level 02: Human role gate and irreversible tool outbox (`02-human-gate.aorg`)
Adds a money transfer (`effect: external_irreversible`) and a human `FinanceLead` role for claims over `$50`. `OrgStepKernel` commits actor state first, then flushes `PayoutApi.transfer` from the durable outbox with a deterministic `IdempotencyKey`.

```aorg
role FinanceLead { sla: 8h on_timeout -> default_reject }
```
> **Try breaking it.** Change `call PayoutApi.transfer(...)` to `let r = call PayoutApi.transfer(...)`. `StaticAnalyzer` blocks it (`AORG012`) because irreversible side effects cannot run pre-commit.

---

### Level 03: Capability-jailed AI agent and quarantined memory (`03-add-an-agent.aorg`)
Real receipts are messy text, so this level adds `ReceiptAnalystAgent`. `policy PayoutControls { deny agent(*) -> tool(PayoutApi) }` keeps the agent away from payouts, and `VendorPatterns: read | propose` holds learned patterns in quarantine until reviewed.

Even though the verifier assumes `ReceiptAnalystAgent` is 100% prompt-injected (demonic non-determinism), `Over50StillRequiresFinanceLead` still holds mathematically.

---

### Level 04: System-1 neural judge and tunable thresholds (`04-system1-judge.aorg`)
Puts a fast (~120 ms, zero-text-output) `ScreenReceipt` `judge` in front of the generative agent to drop spam and prompt injections cheaply. Using `tunable(0.65, 0.50..0.85)` lets `aorg.prod.toml` or offline tuning adjust sensitivity without breaking formal proofs.

---

### Level 05: Parallel fan-out (`stash_until`) and `extern fn ... ensures` (`05-concurrency-and-extern.aorg`)
When `IntakeActor` emits `OrderContext` to both `SettlementActor` and `EligibilityActor` in parallel, `EligibilityReady` can race ahead of `OrderContext`. Adding `stash_until initialized` defers out-of-order messages until `OrderContext` commits, so `temporal EveryCancellationSettles` passes. Alongside it, `extern fn calc_prorated_refund ... ensures result >= 0 && result <= captured_usd` lets you write custom C# or Python math while enforcing `NeverOverRefund`.

> **Try breaking it.** Replace `stash_until initialized` with `require initialized` and run `aorg verify`. The model checker outputs the 4-step race counterexample that stalls `EveryCancellationSettles`.

---

### Level 06: Multi-department org with utility, DACI, and taint walls (`06-multi-agent-decisions.aorg`)
Combines all three `decision` forms (`ScoreDeal` `by utility`, `RequiredRoles` `by table(collect)`, `GovernDeal` `by protocol(daci)`) across `SalesAgent`, `LegalAnalystAgent`, `CFO`, and `GeneralCounsel`, sealed by `deny classification(Restricted) ~> external` so `LegalPlaybook` never leaks out of the company.

---

## Part 2: 10 dual-runtime live apps (MAF `.NET 10` and LangGraph `Python 3.12`)
Every runnable example ships side-by-side Microsoft Agent Framework (`.NET 10`) and LangGraph (`Python 3.12`) implementations sharing the same `.aorg` spec, verified Plane 1 `OrgBundle`, and `bindings/aorg.dev.toml`:

| # | Example | What it covers | MAF (`.NET 10`) | LangGraph (`Python 3.12`) |
| :---: | :--- | :--- | :--- | :--- |
| 1 | SimpleSupportDesk | Starter org: 1 judge, 2 decisions, 1 agent, 1 actor, Manager gate, outbox payout | `dotnet run --project examples/SimpleSupportDesk/maf` | `src/langgraph/.venv/bin/python examples/SimpleSupportDesk/langgraph/app.py` |
| 2 | SelfTuningFraudDesk | Offline closed-loop v1.2 example: quarantine `aorg curate` + in-spec `curate`, bounded `aorg learn`, `[shadow]` + `aorg shadow-report` ([Tutorial](/self-learning-tutorial)) | `dotnet run --project examples/SelfTuningFraudDesk/maf` | `src/langgraph/.venv/bin/python examples/SelfTuningFraudDesk/langgraph/app.py` |
| 3 | RememberingChatBot | Azure-deployable web chat app, cross-session KV + Foundry vectors, `thread_by`, secret guard | `dotnet run --project examples/RememberingChatBot/maf` (`:8080`) | `src/langgraph/.venv/bin/python examples/RememberingChatBot/langgraph/app.py` (`:8080`) |
| 4 | MemoryCompartments | `private_memory`, overlapping groups, `Restricted` wall, SHA-256 artifacts, hash-chained log | `dotnet run --project examples/MemoryCompartments/maf` | `src/langgraph/.venv/bin/python examples/MemoryCompartments/langgraph/app.py` |
| 5 | SocialGraph | Live SVG web app of 4 persona agents chatting randomly with proven `hops <= 4` termination | `dotnet run --project examples/SocialGraph/maf` (`:8082`) | `src/langgraph/.venv/bin/python examples/SocialGraph/langgraph/app.py` (`:8082`) |
| 6 | MiniSoftwareFactory | Multi-vendor (`gpt-6.2-sol` + `DeepSeek-V4-Flash`), real `.NET 10` CI, hash-pinned `TechLead` gate | `dotnet run --project examples/MiniSoftwareFactory/maf` | `src/langgraph/.venv/bin/python examples/MiniSoftwareFactory/langgraph/app.py` |
| 7 | GitHubSoftwareFactory | Connected to a real GitHub repo: issue triage -> bug/feature agents -> `unittest` -> review -> PR | `dotnet run --project examples/GitHubSoftwareFactory/maf -- --repo owner/repo --issue 1` | `src/langgraph/.venv/bin/python examples/GitHubSoftwareFactory/langgraph/app.py --repo owner/repo --issue 2` |
| 8 | SalesOrg | Marketing -> simulated customer -> sales negotiation (`SalesVP` gate) -> finance ledger and stock | `dotnet run --project examples/SalesOrg/maf` | `src/langgraph/.venv/bin/python examples/SalesOrg/langgraph/app.py` |
| 9 | MicroSaaSCompany | Full 5-department SaaS company: Support (PII wall) -> Engineering (CI + `TechLead` gate) -> Marketing -> Finance (`Founder` gate + cash cap) | `dotnet run --project examples/MicroSaaSCompany/maf` | `src/langgraph/.venv/bin/python examples/MicroSaaSCompany/langgraph/app.py` |
| 10 | TutorialVideoStudio | Storyboard -> script + Producer gate -> voiceover + animated SVG diagrams + live Playwright recording -> QA -> `ffmpeg` MP4 | `dotnet run --project examples/TutorialVideoStudio/maf` | `src/langgraph/.venv/bin/python examples/TutorialVideoStudio/langgraph/app.py` |

### Run or visualize any level without C# boilerplate

```bash
# Run Levels 01, 02, and 05 completely offline in the terminal with auto-stubbed tools & externs:
aorg run examples/learning-curve/02-human-gate.aorg --mock-tools --auto-approve
aorg run examples/learning-curve/05-concurrency-and-extern.aorg --mock-tools

# Run Levels 03, 04, and 06 live against Foundry using the shared bindings file:
aorg run examples/learning-curve/04-system1-judge.aorg \
  --bindings examples/learning-curve/aorg.dev.toml --mock-tools --auto-approve

# Open ANY level in the interactive browser visualizer (with auto-derived scenario buttons & live Approve/Reject):
aorg viz examples/learning-curve/06-multi-agent-decisions.aorg \
  --bindings examples/learning-curve/aorg.dev.toml --mock-tools --port 5181
```
