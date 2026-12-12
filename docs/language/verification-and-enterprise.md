---
title: Verification, Learning & Enterprise Blocks
description: Complete .aorg reference for verify, learn, budget, department, world, and migrate blocks.
---

# Verification, learning, and enterprise blocks

This page documents the formal verification, closed-loop optimization, cost governance, modular composition, world simulation, and state migration constructs in `.aorg`.

---

## Verification (`verify`)

Declares a bounded model-checking scenario explored exhaustively by `OrgModelChecker` (and compiled to TLA+ by `TlaEmitter` for TLC and Apalache).

```aorg
verify EnterpriseSafety {
  bounds {
    Id: {"ORD-1"}
    amount: {500, 6000}
    risk: {0.20, 0.85}
    MaxMailboxes: {4}
    MaxAgentSteps: {1}
  }
  world_emit Customer : OrderSubmitted -> IntakeActor
  invariant BoundedCost: always correlation_cost <= 2.0
  invariant NonNegativeShipped: always forall f in FulfillmentActor: f.shipped_amount >= 0
  temporal EventuallyDone: eventually forall f in FulfillmentActor: f.dispatched || f.escalated
}
```

### Clauses inside `verify`

- **`bounds { <Name>: { v1, v2, ... } }`**: Finite exploration domains for message fields, `Id`, `Hash`, tool return outcomes, `MaxMailboxes`, `MaxAgentSteps`, `AgentStepCostUsd`, and `AgentStepTokens`.
- **`world_emit <ExternalName> : <MsgType> -> <TargetActor>`**: Declares an external stimulus injected by the environment during state-space exploration.
- **`invariant <Name>: always forall <var> in <Actor>: <expr>`**: Safety invariant checked across every reachable state for every instance of `<Actor>`. Inside `<expr>`, `<var>.escalated` checks whether that instance's key has been escalated.
- **`invariant <Name>: always <expr>`**: Global safety invariant without an actor quantifier, typically over `correlation_cost` or `correlation_tokens`.
- **`temporal <Name>: eventually forall <var> in <Actor>: <expr>`**: Liveness property checked on terminal states and strongly connected cycles (with weak fairness).

---

## Learn loops (`learn`)

Declares a bounded offline counterfactual optimization loop over declared `tunable` parameters (`aorg learn` / `autoorg.optimize_tunables`).

```aorg
learn TuneFraudGate {
  targets: ["FraudGate#0", "FraudGate#1"]
  evaluator: frozen("./eval/golden-labels.jsonl")
  metric: accuracy
  step_size: 0.05
  require_approval: RiskLead
}
```

| Field | Required | Rules |
| :--- | :---: | :--- |
| `targets` | Yes | Non-empty list of `"<DecisionName>#<index>"` keys matching declared `tunable(default, min..max)` expressions (`AORG018`). |
| `evaluator` | Yes | Must use `frozen("<path>")` and cannot name a writable organization `memory` store (anti-wireheading rule `AORG019`). |
| `metric` | No | Evaluation objective (default `accuracy`). |
| `step_size` | No | Positive grid step size inside proven `[min, max]` bounds (default `0.05`; checked by `AORG020`). |
| `require_approval` | No | Declared `role` required before `aorg learn --apply --approved-by <Role>` writes updated `[tunables]` (`AORG020`). |

---

## Budgets (`budget`)

Declares hard per-correlation cost, token, and latency caps verified statically (`AORG022`), checked formally by `OrgModelChecker`, and enforced at runtime by `CorrelationBudgetTracker` in both `.NET` and `Python`.

```aorg
budget OrderBudget {
  max_usd_per_correlation: 2.00
  max_tokens_per_correlation: 25000
  max_latency_ms: 15000
  on_exceeded: escalate(FinanceLead)
}
```

| Field | Type | Constraints (`AORG022`) |
| :--- | :--- | :--- |
| `max_usd_per_correlation` | `Float` | Finite number `> 0` (at least one cap required). |
| `max_tokens_per_correlation` | `Int` | Integer `> 0`. |
| `max_latency_ms` | `Int` | Integer `> 0`. |
| `on_exceeded` | Action | Either `halt` or `escalate(<DeclaredRole>)` (accepts `:` or `->`). |

---

## Departments (`department`)

Splits large organizations across versioned `.aorg` modules with explicit message/memory boundaries and assume-guarantee contracts verified compositionally by `CompositionalVerifier`.

```aorg
// File-backed department (merges declarations from ./departments/intake.aorg)
department Intake from "./departments/intake.aorg" {
  exports: [OrderApproved]
  guarantees: [OrderValidated]
}

// Consumer department assuming peer guarantee
department Fulfillment from "./departments/fulfillment.aorg" {
  imports: [OrderApproved]
  exports: [ShipmentDispatched]
  assumes: [OrderValidated]
  guarantees: [ShipmentCommitted]
}

// Inline department grouping existing actors/agents
department Governance {
  actors: [AuditActor]
  exports_memory: [OrderLedger]
  guarantees: [AuditRecorded]
}
```

### Department fields and aliases

| Canonical field | Accepted alias | Rules |
| :--- | :--- | :--- |
| `exports_msgs` | `exports` | Declared `msg` names produced by this department (`AORG023`). |
| `imports_msgs` | `imports` | Declared `msg` names consumed from peer departments (`AORG023`). |
| `exports_memories` | `exports_memory` | Declared non-`Restricted` `memory` stores shared across boundaries (`AORG024`). |
| `actors` | - | Actor names belonging to this department (auto-populated when using `from`). |
| `agents` | - | Agent names belonging to this department (auto-populated when using `from`). |
| `assume` | `assumes` | Contract tags that must be discharged by at least one peer department's `guarantee` (`AORG023`; self-discharge is rejected). |
| `guarantee` | `guarantees` | Contract tags provided to peer departments. |

Cyclic `department ... from "..."` references raise a parse error.

---

## World simulation (`world`)

Declares stochastic arrival profiles, judge latency, human approval latency, and approval rates for deterministic seeded Monte Carlo forecasting via `aorg simulate` or `autoorg.simulate_world`.

```aorg
world PeakTraffic {
  arrivals: 200
  seed: 42
  judge_latency_ms: normal(90, 20)
  approval_latency_min: 12
  approval_rate FinanceLead: 0.92
  profile Customer : OrderSubmitted -> IntakeActor {
    amount: uniform(100, 9000)
    risk: uniform(0.10, 0.95)
    region: choice("US", "EU", "APAC")
    source: const("web")
  }
}
```

### Field distributions inside `profile`

| Distribution | Syntax | Behavior |
| :--- | :--- | :--- |
| Uniform | `uniform(min, max)` | Samples uniformly in `[min, max]` (integer if target field is `Int`, float otherwise). |
| Normal | `normal(mean, std)` | Samples Gaussian with given mean and standard deviation. |
| Discrete choice | `choice(v1, v2, ...)` | Uniform random choice among string/identifier/numeric literals. |
| Constant | `const(value)` | Always emits `value`. |

---

## State migration (`migrate`)

Declares deterministic actor state transformations when upgrading `law_sha256` from an earlier spec version with evolved actor state fields (`MIGRATION_SAFE` in `aorg diff`).

```aorg
migrate from "1.0.0" {
  actor IntakeActor {
    map approved_amount -> settled_amount
    init fulfillment_tier = "Express"
    drop legacy_checked
  }
}
```

### Migration operations

| Operation | Syntax | Semantics |
| :--- | :--- | :--- |
| `map` | `map <old_field> -> <new_field>` | Copies the persisted value from `<old_field>` into `<new_field>`. |
| `init` | `init <new_field> = <expr>` | Evaluates `<expr>` against the actor's v1 state fields and assigns the result to `<new_field>`. |
| `drop` | `drop <old_field>` | Explicitly discards a removed v1 field (must not still exist in the v2 actor state). |

Fields that keep the same name and type across versions are preserved automatically without needing an explicit operation. Processed envelope deduplication IDs and stashed envelopes are always preserved across migration. See `AORG025` in [Diagnostics](/language/expressions-and-diagnostics#static-diagnostic-code-index-aorg001-aorg025).
