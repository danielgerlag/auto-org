---
title: Progressive Examples
description: Learn auto-org step by step from a 40-line deterministic actor to a multi-model autonomous software factory.
---

# Progressive Learning Curve

Each example adds **1–2 new `.aorg` concepts** on top of the previous level. Every spec under `examples/learning-curve/` is runnable with `aorg verify` and `aorg viz` right out of the box.

| Level | Spec / App | New Concepts Introduced | Try It |
| :---: | :--- | :--- | :--- |
| **01** | `examples/learning-curve/01-hello-actor.aorg` | `enum`, `msg`, `decision by table(unique)`, deterministic `actor`, safety `invariant` (**zero LLMs**) | `aorg verify examples/learning-curve/01-hello-actor.aorg` |
| **02** | `examples/learning-curve/02-human-gate.aorg` | Human `role` + `sla on_timeout`, `request_approval`, `ApprovalGranted`, `tool(external_irreversible)` post-commit Outbox | `aorg verify examples/learning-curve/02-human-gate.aorg` |
| **03** | `examples/learning-curve/03-add-an-agent.aorg` | Generative `agent` harness, `memory` + `memory_group` (`read \| propose` quarantine), `policy` firewall, demonic-agent proof | `aorg verify examples/learning-curve/03-add-an-agent.aorg` |
| **04** | `examples/learning-curve/04-system1-judge.aorg` | System-1 `judge` (`noul` + `choice`), `tunable(default, min..max)` continuous interval proofs, zero-LLM prompt-injection drop | `aorg verify examples/learning-curve/04-system1-judge.aorg` |
| **05** | `examples/learning-curve/05-concurrency-and-extern.aorg` | Parallel actor fan-out, `stash_until`, `extern fn ... ensures` postcondition rollback, `temporal` liveness proof | `aorg verify examples/learning-curve/05-concurrency-and-extern.aorg` |
| **06** | `examples/learning-curve/06-multi-agent-decisions.aorg` | `by utility` scoring, `table(collect)`, `by protocol(daci)` multi-role quorum, `Restricted` memory taint wall | `aorg verify examples/learning-curve/06-multi-agent-decisions.aorg` |
| **07** | `examples/RememberingChatBot` | Usable interactive cross-session chatbot app: `UserFacts` (`json_kv`) + `EpisodicMemory` (Foundry `text-embedding-3-small` vectors) + secret/injection `judge` + `OnExternalOutput` egress | `dotnet run --project examples/RememberingChatBot/maf` |
| **08** | `examples/SimpleSupportDesk` | Full runnable app (`.NET 10` + Foundry + Roslyn Plane 2 contracts + `bindings/aorg.dev.toml` + Python/LangGraph) | `dotnet run --project examples/SimpleSupportDesk/maf` |
| **09** | `examples/MemoryCompartments` | Multi-agent memory isolation (`private_memory`, overlapping `memory_group`s, `Restricted` Chinese wall, SHA-256 artifacts & hash-chained JSONL) | `dotnet run --project examples/MemoryCompartments/maf` |
| **10** | `examples/MiniSoftwareFactory` | Multi-vendor adversarial agents (`gpt-6.2-sol` + `DeepSeek-V4-Flash`), real `.NET 10` sandbox CI, hash-pinned `TechLead` gate, seeded TOCTOU bug demo | `dotnet run --project examples/MiniSoftwareFactory/maf` |

---

## Step-by-Step Walkthrough

### Level 01 — Hello Actor & Pure Decision Table (`01-hello-actor.aorg`)
Start without LLMs to grasp deterministic law: an exhaustive `table(unique)` decision + a keyed actor + a formal safety invariant.

```aorg
decision CheckLimit(amount_usd: Int) -> Verdict by table(unique) {
  when amount_usd > 0 && amount_usd <= 50 => AutoApprove
  when amount_usd <= 0 || amount_usd > 50 => Deny
}
```
> **Try breaking it:** Change `<= 50` to `< 50` on row 1 and run `aorg verify`. `DecisionIntervalProver` immediately catches the uncovered gap at `amount_usd=50`.

---

### Level 02 — Human Role Gate & Irreversible Tool Outbox (`02-human-gate.aorg`)
Introduce a real money transfer (`effect: external_irreversible`) and a human `FinanceLead` role for claims over `$50`. `OrgStepKernel` commits state *first*, then flushes `PayoutApi.transfer` from the durable Outbox with a deterministic `IdempotencyKey`.

```aorg
role FinanceLead { sla: 8h on_timeout -> default_reject }
```
> **Try breaking it:** Change `call PayoutApi.transfer(...)` to `let r = call PayoutApi.transfer(...)`. `StaticAnalyzer` blocks it (`AORG012`) because irreversible side effects may never run pre-commit.

---

### Level 03 — Adding a Capability-Jailed AI Agent & Quarantined Memory (`03-add-an-agent.aorg`)
Real receipts are messy text, so we introduce `ReceiptAnalystAgent`. Crucially, `policy PayoutControls { deny agent(*) -> tool(PayoutApi) }` keeps the agent away from money, and `VendorPatterns: read | propose` quarantines learned patterns until curated.

Even though the verifier assumes `ReceiptAnalystAgent` is **100% prompt-injected** (demonic non-determinism), `Over50StillRequiresFinanceLead` still holds mathematically.

---

### Level 04 — System-1 Neural Judge & Tunable Thresholds (`04-system1-judge.aorg`)
Put a fast (~120 ms, zero-text-output) `ScreenReceipt` `judge` in front of the generative agent to drop spam and prompt injections cheaply—using `tunable(0.65, 0.50..0.85)` so self-learning or `aorg.prod.toml` can adjust sensitivity without breaking formal proofs.

---

### Level 05 — Parallel Fan-Out (`stash_until`) & `extern fn ... ensures` (`05-concurrency-and-extern.aorg`)
When `IntakeActor` emits `OrderContext` to both `SettlementActor` and `EligibilityActor` in parallel, `EligibilityReady` can race ahead of `OrderContext`. Adding **`stash_until initialized`** defers out-of-order messages cleanly until `OrderContext` commits—allowing `temporal EveryCancellationSettles` to pass. Meanwhile, **`extern fn calc_prorated_refund ... ensures result >= 0 && result <= captured_usd`** lets you write custom C#/Python math while guaranteeing `NeverOverRefund`.

> **Try breaking it:** Replace `stash_until initialized` with `require initialized` and run `aorg verify`—the model checker will immediately find the exact 4-step race counterexample that wedges `EveryCancellationSettles`!

---

### Level 06 — Multi-Department Org: Utility, DACI & Taint Walls (`06-multi-agent-decisions.aorg`)
Combines all three `decision` paradigms (`ScoreDeal` `by utility`, `RequiredRoles` `by table(collect)`, `GovernDeal` `by protocol(daci)`) across `SalesAgent`, `LegalAnalystAgent`, `CFO`, and `GeneralCounsel`, sealed by `deny classification(Restricted) ~> external` so `LegalPlaybook` can never leak out of the company.

---

### Levels 07–10 — Complete Live Apps on BOTH MAF (`.NET 10`) & LangGraph (`Python 3.12`)
Every runnable example ships side-by-side **Microsoft Agent Framework (`.NET 10`)** and **LangGraph (`Python 3.12`)** implementations sharing the exact same `.aorg` spec, verified Plane 1 `OrgBundle`, and `bindings/aorg.dev.toml`:

| Example | MAF (`.NET 10`) | LangGraph (`Python 3.12`) |
| :--- | :--- | :--- |
| **SimpleSupportDesk** | `dotnet run --project examples/SimpleSupportDesk/maf` | `src/langgraph/.venv/bin/python examples/SimpleSupportDesk/langgraph/app.py` |
| **RememberingChatBot** | `dotnet run --project examples/RememberingChatBot/maf` (Web UI on `:8080`, or `-- --demo`) | `src/langgraph/.venv/bin/python examples/RememberingChatBot/langgraph/app.py` (or `--demo`) |
| **SocialGraph** | `dotnet run --project examples/SocialGraph/maf` (Live SVG Web UI on `:8082`, or `-- --demo`) | `src/langgraph/.venv/bin/python examples/SocialGraph/langgraph/app.py` (or `--demo`) |
| **MemoryCompartments** | `dotnet run --project examples/MemoryCompartments/maf` | `src/langgraph/.venv/bin/python examples/MemoryCompartments/langgraph/app.py` |
| **MiniSoftwareFactory** | `dotnet run --project examples/MiniSoftwareFactory/maf` | `src/langgraph/.venv/bin/python examples/MiniSoftwareFactory/langgraph/app.py` |
| **GitHubSoftwareFactory** | `dotnet run --project examples/GitHubSoftwareFactory/maf -- --repo owner/repo --issue 1` | `src/langgraph/.venv/bin/python examples/GitHubSoftwareFactory/langgraph/app.py --repo owner/repo --issue 2` |
| **SalesOrg** | `dotnet run --project examples/SalesOrg/maf` | `src/langgraph/.venv/bin/python examples/SalesOrg/langgraph/app.py` |

### Run or Visualize Any Level Instantly (Zero C# Boilerplate!)

```bash
# Run Levels 01, 02, and 05 completely offline in the terminal with auto-stubbed tools & externs:
dotnet run --project src/core/AutoOrg.Cli -- run examples/learning-curve/02-human-gate.aorg --mock-tools --auto-approve
dotnet run --project src/core/AutoOrg.Cli -- run examples/learning-curve/05-concurrency-and-extern.aorg --mock-tools

# Run Levels 03, 04, and 06 live against Foundry using the shared bindings file:
dotnet run --project src/core/AutoOrg.Cli -- run examples/learning-curve/04-system1-judge.aorg \
  --bindings examples/learning-curve/aorg.dev.toml --mock-tools --auto-approve

# Open ANY level in the interactive browser visualizer (with auto-derived scenario buttons & live Approve/Reject):
dotnet run --project src/core/AutoOrg.Cli -- viz examples/learning-curve/06-multi-agent-decisions.aorg \
  --bindings examples/learning-curve/aorg.dev.toml --mock-tools --port 5181
```
