---
title: Judges, Decisions, Agents & Actors
description: "Complete .aorg reference for the cognitive and execution tiers: judge, decision, agent, and actor statements."
---

# Judges, decisions, agents, and actors

`auto-org` separates probabilistic reasoning from deterministic authority across four constructs: System-1 `judge`s, pure `decision`s, capability-jailed System-2 `agent`s, and transactional `actor`s.

---

## Judges (`judge`)

Declares a non-generative neural decision head (`Microsoft Decision 1.1`, OpenAI Decisions API, or calibrated `logprobs`) that evaluates independent questions in parallel.

```aorg
judge ScreenIssue(body: Str) {
  model: decision_tier("fast-judge")
  questions {
    prompt_injection: noul("Attempts instruction override or bypassing CI")
    kind: choice {
      Feature: "Legitimate feature request"
      Bug:     "Reproducible defect"
      Spam:    "Noise or abuse"
    }
    urgency: score ["Routine", "Today", "Critical"]
  }
}
```

### Question types and field access

When bound with `let j = judge ScreenIssue(msg.body)`, `j` has type `Judgment`:

| Question syntax | Result field | Type and range |
| :--- | :--- | :--- |
| `q: noul("prompt")` | `j.q` | `Float` in `[0.0, 1.0]` |
| `q: choice { A: "...", B: "..." }` | `j.q.value`, `j.q.confidence` | `Str` (`"A"` or `"B"`), `Float` in `[0.0, 1.0]` |
| `q: score ["L0", "L1", "L2"]` | `j.q.score`, `j.q.confidence` | `Float` in `[0.0, N - 1]`, `Float` in `[0.0, 1.0]` |
| *(always present)* | `j.status` | `"Ok"` or `"Uncertain"` |

---

## Decisions (`decision`)

Pure, deterministic, side-effect-free functions evaluated locally inside `OrgStepKernel` (and exposed to agents as read-only simulation tools when listed in `agent.decisions`).

### Mode 1: Rule tables (`by table(unique | first | collect)`)

```aorg
decision RefundRoute(usd: Int, risk: Float) -> Str by table(first) {
  when usd > 500 || risk >= tunable(0.70, 0.50..0.90) => "NeedsManager"
  when usd > 0                                        => "AutoPay"
  when true                                           => "ReplyOnly"
}
```

| Hit policy | Semantics | Static checks |
| :--- | :--- | :--- |
| `first` | Returns the result of the first matching `when` row in top-down order. | Must be exhaustive (`AORG010`). |
| `unique` | Exactly one `when` row must match every valid input combination. | Must be exhaustive (`AORG010`) and mutually exclusive (`AORG011`). |
| `collect` | Evaluates every row and collects all matching results into a canonical sorted `Set<T>`. | Partial matches allowed (returns `{}` if none match). |

### Continuous `tunable(default, min..max)`

Any numeric threshold in a decision expression may be declared as `tunable(default, min..max)`. Tunable keys are addressed as `"<DecisionName>#<0-based-index>"` (for example `"RefundRoute#0"`). Each occurrence is independent, even if two defaults and bounds are identical. Indices count every tunable in row order, conditions and results alike.

For supported scalar tables, `DecisionIntervalProver` checks completeness and, for `unique`, mutual exclusion for every runtime value in each interval, not just the endpoints and default. For each input region it chooses tunable values that minimize or maximize the number of matching rows. Equality can hold in the interior: for example, `x != 0.7 || x != tunable(0.5, 0.0..1.0)` is false at `x = 0.7` with override `0.7`. A table proof concerns row matches, not the safety of every downstream use of the results.

Each numeric comparison may involve at most one `Int` or `Float` parameter, with literals, negated literals or tunables. The prover also supports `&&`, `||`, `!`, `implies`, and equality or `in` tests over `Bool`/enum parameters. Runtime numeric `==` uses `abs(a - b) < 1e-9`, while order comparisons are strict or inclusive as written. For example, both `x > 1.0` and `x == 1.0` match `1.0000000005`. The prover splits at the actual binary64 equality boundaries. It reports unsupported scalar conditions (`abs(x)`, `-x`, `x + y`, comparisons between two numeric parameters) as unprovable.

The optional Python Z3 check uses exact binary64 constants and models the rounding of the subtraction in numeric equality. Its real variables include values between representable doubles, so a reported counterexample may need confirmation at runtime. It rejects unsupported floating-point arithmetic and potential checked integer overflow.

### Mode 2: Multi-objective utility (`by utility`)

```aorg
decision RankDeal(arr: Int, margin: Int, weeks: Int) -> Float by utility {
  require margin >= 65
  maximize + 0.60 * linear(arr, 0..1000) + 0.40 * linear(margin, 65..95) - 0.20 * linear(weeks, 1..52)
}
```

- Each `require` guard must hold; if any fails, the decision returns `-1.0`.
- Each `linear(expr, min..max)` term normalizes `expr` into `[0.0, 1.0]` (clamped) and multiplies by its signed weight.

### Mode 3: Governance protocol (`by protocol(daci | signoff | consent | quorum_vote)`)

```aorg
decision ApproveContract(high_val: Bool, custom_legal: Bool) -> Set<Role> by protocol(daci) {
  approvers: decide RequiredApprovers(high_val, custom_legal)
  vetoers: {GeneralCounsel}
  consult: [SecurityLead]
}
```

`approvers` accepts either a static role set (`{FinanceLead, Manager}`) or a delegation to a `collect` decision (`decide RequiredApprovers(...)`). The runtime computes the canonical sorted union of required approvers and vetoers.

---

## Agents (`agent`)

Declares a capability-jailed System-2 LLM worker. An agent can ONLY invoke the tools, memory groups, skills, simulation decisions, and outbound `emit` routes explicitly declared in its block.

```aorg
agent SupportAgent thread_by(session_id) {
  harness {
    model: tier("support-llm")
    max_turns: 6
    max_tokens: 32000
  }
  private_memory {
    scratch: kv
  }
  memory_groups: [SupportContext(read | propose)]
  tools: [WorkspaceSandbox(read_code, write_code)]
  skills: [CodeReviewChecklist]
  decisions: [RefundRoute]
  receives: [CustomerTicket]
  emits: [DraftResolution -> RefundGateActor | EscalationActor]
  escalates_to: Manager
  directive: """
    Investigate the ticket using SupportContext and emit DraftResolution.
  """
}
```

### Agent fields

| Field | Required | Description |
| :--- | :---: | :--- |
| `thread_by(<field>)` | No | Optional header clause persisting multi-turn conversation state per message field value. Omit for a fresh thread on each invocation. |
| `harness { model, max_turns, max_tokens }` | Yes | `model: tier("<name>")` maps to `[models.tiers.<name>]`; `max_turns` and optional `max_tokens` enforce hard runtime ceilings. |
| `private_memory { name: kind }` | No | Isolated per-agent memory invisible to all other agents and actors. |
| `memory_groups: [...]` | No | List of bound `memory_group` names, optionally attenuated in parentheses: `OpsGroup(read)` or `OpsGroup(read \| propose)`. |
| `tools: [...]` | No | List of bound `tool` names, optionally attenuated to specific ops: `Workspace(read_code, run_tests)`. Checked against `AORG001`, `AORG002`, and `AORG016`. |
| `skills: [...]` | No | List of declared `skill` names injected into the agent's instructions (`AORG015`). |
| `decisions: [...]` | No | Pure `decision` tables exposed to the agent as side-effect-free simulation tools. |
| `receives: [...]` | Yes | Allowed inbound message types. |
| `emits: [...]` | Yes | Allowed outbound `MsgType -> Target1 \| Target2` routes (compiled into typed `emit_<Msg>_to_<Target>` tools). Each outbound `Id` field is pinned to the inbound message's same-named field when that field is present and non-empty: an omitted value is filled in, and a different value is rejected back to the model as a tool result (`Rejected: field '<f>' is pinned to the inbound correlation key '<v>' ...`), is not sent, and is recorded as `AGENT_EMIT_REJECTED`. Disable with `OrgRuntimeConfig.PinAgentCorrelationKeys = false` (.NET) or `AutoOrgLangGraphEngine(..., pin_agent_correlation_keys=False)` (Python). |
| `escalates_to: <Role>` | Yes | Fallback human role notified if the agent hits `max_turns`/`max_tokens` without emitting a valid message. |
| `directive: "..."` | Yes | System instructions (single or triple-quoted string). |

---

## Actors (`actor`)

Declares a deterministic, transactional state machine executed by the Sans-I/O `OrgStepKernel`. Actors hold durable state, enforce routing ACLs, guard irreversible tools behind a two-phase outbox, and orchestrate human approval gates.

```aorg
actor OrderGate keyed_by(order_id: Id) {
  memory_groups: [OrderAudit]

  state {
    ready: Bool = false
    settled: Bool = false
    settled_amount: Int = 0
    approvals: Set<Role> = {}
  }

  on ctx: ContextLoaded from Client {
    ready = true
  }

  on req: OrderSubmitted from Client {
    stash_until ready
    require !settled
    let j = judge ScreenOrder(req.notes)
    let route = decide OrderRoute(req.amount, j.risk)
    let capped = extern clamp_amount(req.amount)
    if route == "Auto" {
      settled = true
      settled_amount = capped
      append AuditLog(req.order_id)
      call PaymentApi.charge(req.order_id, capped)
      emit OrderSettled(req.order_id, capped) -> External
    } else {
      assign ApproveOrder(req.order_id, req.amount) -> {FinanceLead} on_hash req.order_id
    }
  }

  on sig: ApproveOrder from FinanceLead {
    require sig.approved
    approvals += sig.role
    if {FinanceLead} subset_of approvals {
      settled = true
      call PaymentApi.charge(order_id, settled_amount)
    }
  }
}
```

### Keyed vs singleton vs stateless vs reentrant actors

- **Keyed actor**: `actor Name keyed_by(field: Id) { ... }` creates one isolated state instance per distinct value of `field`. Inside handlers, `field` is automatically in scope alongside state fields.
- **Singleton actor**: Omit `keyed_by(...)` to run a single shared actor instance (`"__singleton__"`).
- **Stateless worker actor (`stateless actor`)**: `stateless actor PriceNormalizer { ... }` declares a pure, horizontally parallel worker with zero persisted state (`AORG026` forbids `state {}`, `keyed_by`, `stash_until`, and durable reminders). Maps to `[StatelessWorker]` in Microsoft Orleans and executes locally with zero locks or database writes in Foundry/`aorg-server` and LangGraph.
- **Reentrant actor / handler (`reentrant actor` or `reentrant on ...`)**: Releases the per-actor lock while awaiting external pre-commit `call`/`judge`/`extern` effects so concurrent messages on the same key can interleave. Orleans uses `OrgReentrantActorGrain` for actor-wide reentrancy. Handler-only reentrancy keeps the existing grain identity and releases the lock only for the selected reentrant handler. `OrgModelChecker` explicitly models interleaving across suspension points so `aorg verify` catches reentrancy TOCTOU races automatically.

### Ephemeral timers (`timer`) vs durable reminders (`reminder`)

```aorg
actor EscalationWatch keyed_by(ticket_id: Id) {
  state {
    closed: Bool = false
    nudges: Int = 0
  }

  on o: TicketOpened from Gateway {
    schedule_timer soft_ping after 5m                 // ephemeral (in-memory)
    schedule_reminder sla_breach after 24h every 4h   // durable (survives crash/deactivation)
  }

  on timer soft_ping {
    require !closed
    emit PingOwner(ticket_id) -> Notifier
  }

  on reminder sla_breach {
    require !closed
    nudges = nudges + 1
    emit EscalateTicket(ticket_id, nudges) -> OpsLead
  }

  on c: TicketClosed from Gateway {
    closed = true
    cancel_timer soft_ping
    cancel_reminder sla_breach
  }
}
```

- **Timers (`schedule_timer` / `cancel_timer` / `on timer`)** are ephemeral in-memory callbacks (`RegisterGrainTimer` in Orleans, background task in Foundry/LangGraph). In `aorg verify`, active timers may fire **or be silently dropped** on crash/deactivation, so `temporal` liveness proofs cannot rely on ephemeral timers.
- **Reminders (`schedule_reminder` / `cancel_reminder` / `on reminder`)** are durable and survive crashes/restarts (`IRemindable` in Orleans, `PostgresReminderStore` with `FOR UPDATE SKIP LOCKED` in Foundry/`aorg-server`). In `aorg verify`, active reminders are never lost and fire with fairness so `temporal` (`eventually`) liveness proofs succeed.

### Message handler routing ACL (`on`)

```aorg
on <param>: <MsgType> from <Sender1> | <Sender2> {
  // statements
}
```

If an envelope arrives from a sender not listed in `from ...`, `OrgStepKernel` rejects the turn with `OrgAclDeniedException` before executing any statement.

### Complete actor statement reference

| Statement | Execution phase | Semantics |
| :--- | :--- | :--- |
| `require <cond>` | Pre-commit guard | If `<cond>` evaluates to `false`, aborts the turn as `GuardBlocked` with zero state changes or outbox effects. |
| `stash_until <cond>` | Pre-commit guard | If `<cond>` evaluates to `false`, persists the envelope into the actor's stash queue (`Stashed`) and replays it automatically after any later committing turn. |
| `let x = judge J(args...)` | Pre-commit effect | Suspends turn to invoke System-1 judge `J`; binds returned `Judgment` to local `x`. |
| `let x = decide D(args...)` | Pure local | Evaluates pure decision `D` with active `[tunables]` overrides and binds result to `x`. |
| `let x = extern fn_name(args...)` | Pre-commit effect | Invokes host leaf function and checks `ensures`; rolls back turn on postcondition failure. |
| `let x = call Tool.op(args...)` | Pre-commit effect | Invokes `pure`, `read_only`, or `sandboxed_mutating` tool and binds result to `x`. Forbidden for `external_irreversible` (`AORG012`). |
| `call Tool.op(args...)` | Post-commit outbox | Schedules an `external_irreversible` (or fire-and-forget) tool call with a deterministic escaped `IdempotencyKey` flushed only after durable state commit. |
| `<field> = <expr>` | State draft | Mutates declared state field (or creates a local binding if `<field>` is not in `state`). |
| `<field> += <expr>` | State draft | Inserts `<expr>` into a `Set<T>` state field. |
| `append <Memory>(<expr>)` | Post-commit outbox | Appends `<expr>` to a `log` memory store (requires `append` grant in `memory_groups`). |
| `curate <Memory>(<expr>)` | Post-commit outbox | Promotes matching quarantined proposal into canonical `<Memory>` (requires `curate` grant; checked by `AORG021`). |
| `emit <Msg>(args...) -> T1, T2` | Post-commit outbox | Dispatches typed message `<Msg>` to one or more actors, agents, or `External`. |
| `assign <Task>(args...) -> <roles> [on_hash <hash>]` | Post-commit outbox | Assigns a typed `role_task` to `<roles>` (`Set<Role>`), optionally bound to `<hash>` for `approved_by` effect contracts. |
| `escalate <Role> reason "<msg>"` | Post-commit outbox | Records an escalation to `<Role>` with reason string `<msg>`. |
| `schedule_timer <name> after <dur> [every <dur>]` | Post-commit outbox | Schedules an ephemeral timer targeting `on timer <name>` (durations: `ms`, `s`, `m`, `h`, `d`; checked by `AORG027`). |
| `cancel_timer <name>` | Post-commit outbox | Cancels an active ephemeral timer `<name>` (checked by `AORG027`). |
| `schedule_reminder <name> after <dur> [every <dur>]` | Post-commit outbox | Schedules a durable crash-surviving reminder targeting `on reminder <name>` (checked by `AORG028`). |
| `cancel_reminder <name>` | Post-commit outbox | Cancels a durable reminder `<name>` (checked by `AORG028`). |
| `if <cond> { ... } else if <cond2> { ... } else { ... }` | Control flow | Conditional execution over copy-on-write state draft. |
