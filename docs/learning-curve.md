---
title: 6-Level Learning Curve
description: Six progressive .aorg specs from a 45-line zero-LLM actor to multi-agent DACI protocols and taint walls.
---

# 6-level learning curve (`examples/learning-curve/`)

Each spec adds 1 or 2 `.aorg` concepts on top of the previous level. Every level verifies offline with `aorg verify`; Levels 01, 02, and 05 also run and visualize offline with no LLM credentials.

> Install `AutoOrg.Server` (see [Installing](/installing)) to run any offline spec as a live HTTP API + Mission Control UI (`http://127.0.0.1:8080/ui`) with `--watch` hot-reload, or use `aorg viz` / `aorg run` from `AutoOrg.Cli`.

## Level 01: Hello actor and pure decision table (`01-hello-actor.aorg`)

*Offline, zero LLMs.* Introduces `enum`, `msg`, a `unique` decision, a keyed `actor`, and a formal safety `invariant`.

```aorg
decision CheckLimit(amount_usd: Int) -> Verdict unique {
  amount_usd > 0 && amount_usd <= 50 => AutoApprove
  amount_usd <= 0 || amount_usd > 50 => Deny
}
```

```bash
aorg-server --spec examples/learning-curve/01-hello-actor.aorg --ui --watch
```

> **Try breaking it:** Change `<= 50` to `< 50` on row 1 and run `aorg verify`. Static analysis reports `AORG010` for the uncovered input `amount_usd = 50`.

## Level 02: Human role gate and irreversible tool outbox (`02-human-gate.aorg`)

*Offline, zero LLMs.* Adds a money transfer (`irreversible tool`), a role with an SLA and timeout, and an `approval` assigned for claims over `$50`. The runtime step kernel commits actor state first, then flushes `PayoutApi.transfer` from the durable outbox with a deterministic `IdempotencyKey`.

```aorg
role FinanceLead sla 8h timeout expire

approval ApproveExpense(claim_id: Id, amount_usd: Int) {
  prompt "Approve expense claim over $50"
}

decision ApprovalTier(amount_usd: Int) first {
  amount_usd <= 50 => Auto
  else => NeedsFinanceLead
}
```

`ApprovalTier` infers the enum `ApprovalTierResult` from its two labels. The actor uses `match ApprovalTier(amount_usd)` to cover both cases. The `Auto` arm and the approved response handler share `do pay(...)`, an actor-local action executed in the same turn. The `NeedsFinanceLead` arm binds the proposed payment with `for PayoutApi.transfer(claim_id, pending_usd)`.

Levels 2–4 block new proposals for the same claim while approval is pending. A decline clears the pending amount so the claim can be resubmitted. The `ExactApproval` effect invariant checks the actual transfer against the approved claim ID and amount. Recording only that `FinanceLead` approved *something* would not catch an $80 request being overwritten by a $300 request.

```bash
aorg-server --spec examples/learning-curve/02-human-gate.aorg --mock-tools --ui --watch
```

> **Try breaking it:** Change `call PayoutApi.transfer(...)` to `let r = call PayoutApi.transfer(...)`. Static analysis blocks it (`AORG012`) because irreversible side effects cannot run before state commits.

## Level 03: Capability-jailed AI agent and quarantined memory (`03-add-an-agent.aorg`)

*Verifies offline; runs with Foundry.* Real receipts are messy text, so this level adds `ReceiptAnalystAgent`. `policy PayoutControls { deny agent(*) -> tool(PayoutApi) }` keeps the agent away from payouts, and `VendorPatterns: read | propose` holds learned patterns in quarantine until reviewed.

Even though the verifier assumes `ReceiptAnalystAgent` can emit any valid message allowed by its schema (as if prompt-injected), `Over50StillRequiresFinanceLead` still holds.

```bash
aorg verify examples/learning-curve/03-add-an-agent.aorg
```

## Level 04: Fast pre-LLM judge and tunable thresholds (`04-system1-judge.aorg`)

*Verifies offline; runs with Foundry.* Puts a fast (~120 ms, zero-text-output) `ScreenReceipt` `judge` (`noul` and `choice`) in front of the generative agent to drop spam and prompt injections cheaply. Using `tunable(0.65, 0.50..0.85)` lets `aorg.prod.toml` or offline tuning adjust sensitivity without breaking verification.

```bash
aorg verify examples/learning-curve/04-system1-judge.aorg
```

## Level 05: Parallel fan-out (`stash_until`) and `extern ... ensures` (`05-concurrency-and-extern.aorg`)

*Offline, zero LLMs.* When `IntakeActor` emits `OrderContext` to both `SettlementActor` and `EligibilityActor` in parallel, `EligibilityReady` can race ahead of `OrderContext`. Adding `stash_until initialized` defers out-of-order messages until `OrderContext` commits. `EveryCancellationSettles` checks that the bounded order reaches `settled` at least once, not that each repeated request gets a response. Adding `!s.initialized ||` to the goal would make it pass before the first message; run `aorg verify` with `--fail-on-vacuity` to reject that version. Alongside it, `extern calc_prorated_refund ... ensures result >= 0 && result <= captured_usd` lets you write custom C# or Python math while enforcing `NeverOverRefund`.

```bash
aorg-server --spec examples/learning-curve/05-concurrency-and-extern.aorg --mock-tools --ui --watch
```

> **Try breaking it:** Replace `stash_until initialized` with `require initialized` and run `aorg verify`. The model checker outputs the 4-step race counterexample that stalls `EveryCancellationSettles`.

## Level 06: Multi-department org with utility, DACI, and taint walls (`06-multi-agent-decisions.aorg`)

*Verifies offline; runs with Foundry.* Combines all three `decision` forms (`ScoreDeal` `utility`, `RequiredRoles` `collect`, `GovernDeal` `protocol(daci)`) across `SalesAgent`, `LegalAnalystAgent`, `CFO`, and `GeneralCounsel`, sealed by `deny classification(Restricted) ~> external` so `LegalPlaybook` never leaks out of the company.

```bash
aorg verify examples/learning-curve/06-multi-agent-decisions.aorg
```

---

## Run or visualize any level

`--mock-tools` stubs `tool` and `extern` calls so no external side effects occur. Levels 01, 02, and 05 run offline; Levels 03, 04, and 06 call the LLM/judge deployments configured in `--bindings`:

```bash
# Run Levels 01, 02, and 05 offline in the terminal
aorg run examples/learning-curve/02-human-gate.aorg --mock-tools --auto-approve
aorg run examples/learning-curve/05-concurrency-and-extern.aorg --mock-tools

# Open Level 02 in the interactive browser visualizer offline
aorg viz examples/learning-curve/02-human-gate.aorg --mock-tools --port 5180

# Run Levels 03, 04, and 06 against your Foundry endpoint using the shared bindings file
aorg run examples/learning-curve/04-system1-judge.aorg \
  --bindings examples/learning-curve/aorg.dev.toml --mock-tools --auto-approve

# Open Level 06 in the interactive browser visualizer (requires Foundry for judges/agents)
aorg viz examples/learning-curve/06-multi-agent-decisions.aorg \
  --bindings examples/learning-curve/aorg.dev.toml --mock-tools --port 5181
```

Ready for full multi-runtime applications? Continue to [Examples](/examples).
