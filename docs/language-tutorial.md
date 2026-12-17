# `.aorg` Language Basics

This tutorial introduces the core building blocks of an `.aorg` specification. It gives you enough context to read and write small organizations before moving on to the [Verification Walkthrough](/verification-walkthrough), with links to the full reference for each construct.

## 1. Organizations and Messages

Every `.aorg` file declares an `org` block with a name and version. Inside it, `msg` declarations define the typed messages that flow between external callers, actors, and agents.

```aorg
org RefundDesk version "1.0.0" {
  msg RefundRequested(ticket_id: Id, amount_usd: Int, reason: Str)
  msg RefundApproved(ticket_id: Id, amount_usd: Int)
  role_task ApproveRefund(ticket_id: Id, amount_usd: Int) {
    prompt: "Approve refund over $500?"
    response {
      approved: Bool
      optional reason: Str = ""
    }
    authorizes when approved
  }
}
```

Common scalar types include `Id`, `Str`, `Int`, `Float`, `Bool`, and `Hash`. See [Lexical Grammar, Reserved Words & Types](/language/lexical-and-keywords) and [Core Declarations](/language/declarations) for the full type system, `enum` declarations, and imports.

## 2. Actors, State, and Handlers

An `actor` is a deterministic state machine partitioned by a key (`keyed_by`). Each key gets its own isolated state instance, and each `on` handler runs atomically when a matching message arrives from the declared sender.

```aorg
actor RefundGate keyed_by(ticket_id: Id) {
  state {
    settled: Bool = false
    pending_usd: Int = 0
  }

  on m: RefundRequested from Customer {
    require !settled && m.amount_usd > 0
    pending_usd = m.amount_usd
    emit RefundApproved(ticket_id, m.amount_usd) -> External
  }
}
```

- `require` guards the handler. If the condition is false, the state does not change.
- `emit` sends a typed message to another actor, an agent, or `External` (the outside world).

See [Judges, Decisions, Agents & Actors](/language/cognition-and-actors) for all 14 handler statements, timers, reminders, and stashing.

## 3. Pure Decision Tables

A `decision` encodes deterministic routing or policy logic as a pure table. Because decision tables have no side effects, the compiler checks them with an SMT solver for completeness.

```aorg
decision RefundTier(amount_usd: Int) -> Str by table(first) {
  when amount_usd > 500 => "NeedsManager"
  when true             => "AutoPay"
}
```

Inside an actor handler, call a decision with `let tier = decide RefundTier(m.amount_usd)`. See [Judges, Decisions, Agents & Actors](/language/cognition-and-actors) for `utility` and `protocol` decisions and tunable thresholds.

## 4. Roles and Role Tasks

A `role` declares an external authority (human or external automated fulfiller) with an SLA and timeout policy. Actors assign typed `role_task` work items with `assign` (supporting binary sign-offs, multiple-choice `enum` decisions, open-ended `Str` responses, or structured forms) and resume when a validated response arrives from that role.

```aorg
role Manager {
  sla: 4h on_timeout -> expire
}
```

```aorg
if tier == "NeedsManager" {
  pending_usd = m.amount_usd
  assign ApproveRefund(ticket_id, pending_usd) -> {Manager} on_hash ticket_id
}
```

```aorg
on a: ApproveRefund from Manager {
  require !settled && pending_usd > 0 && a.approved
  settled = true
  call PaymentApi.refund(ticket_id, pending_usd)
  emit RefundApproved(ticket_id, pending_usd) -> External
}
```

See [Core Declarations](/language/declarations) for role SLAs, escalation targets, and quorum approvals.

## 5. Tools and Effect Classes

External integrations are declared as `tool` blocks with an explicit `effect` class: `pure`, `read_only`, `sandboxed_mutating`, or `external_irreversible`.

```aorg
tool PaymentApi {
  effect: external_irreversible
  cost_usd: 0.02
  op refund(ticket_id: Id, amount_usd: Int) -> Str
}
```

Irreversible tools (`external_irreversible`) must be invoked as standalone `call` statements so the runtime executes them in the post-commit durable outbox rather than reading a return value pre-commit. See [Core Declarations](/language/declarations) and [Expressions & Diagnostics](/language/expressions-and-diagnostics) (`AORG012`).

## 6. Agents, Judges, and Policies

AI components are declared separately from deterministic actors so their boundaries are explicit:

- A `judge` scores or classifies evidence using a fast decision model (`decision_tier`).
- An `agent` runs an LLM harness with an explicit list of allowed `tools`, `memory_groups`, `receives`, and `emits`.
- A `policy` enforces static firewall rules across the whole organization.

```aorg
policy NoAgentPayouts {
  deny agent(*) -> tool(PaymentApi)
}

agent SupportAgent {
  harness { model: tier("fast"), max_turns: 4 }
  tools: []
  receives: [RefundRequested]
  emits: [RefundApproved -> RefundGate]
  escalates_to: Manager
  directive: "Review the customer request and propose a refund amount."
}
```

If an agent attempts to bind a denied tool, static analysis rejects the specification before deployment. See [Judges, Decisions, Agents & Actors](/language/cognition-and-actors) and [Core Declarations](/language/declarations).

## 7. Verification Blocks

A `verify` block tells `aorg verify` which bounds and world inputs to explore with the BFS model checker, along with the invariants that must hold in every reachable state.

```aorg
verify RefundSafety {
  bounds {
    Id: {"T-1"}
    amount_usd: {100, 1000}
    MaxMailboxes: {2}
  }
  world_emit Customer : RefundRequested -> RefundGate
  invariant NonNegativePending: always forall g in RefundGate: g.pending_usd >= 0
}
```

See [Verification, Learning & Enterprise Blocks](/language/verification-and-enterprise) for temporal properties, budgets, and domain composition.

## Next Step

Continue to the [Verification Walkthrough](/verification-walkthrough) to run `aorg verify` on six progressive examples covering static firewalls, SMT proofs, BFS counterexamples, exhaustive proofs, and coverage metrics.
