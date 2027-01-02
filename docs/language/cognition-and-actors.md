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

### Mode 1: Rule tables (`first`, `unique`, `collect`)

```aorg
decision RefundRoute(usd: Int, risk: Float) -> Str first {
  usd > 500 || risk >= tunable(0.70, 0.50..0.90) => "NeedsManager"
  usd > 0 => "AutoPay"
  else => "ReplyOnly"
}
```

| Hit policy | Semantics | Static checks |
| :--- | :--- | :--- |
| `first` | Returns the result of the first matching row in top-down order. | Must be exhaustive (`AORG010`). |
| `unique` | Exactly one row must match every valid input combination. | Must be exhaustive (`AORG010`) and mutually exclusive (`AORG011`). |
| `collect` | Evaluates every row and collects all matching results into a canonical sorted `Set<T>`. | Partial matches allowed (returns `{}` if none match). |

Only `first` accepts a final `else`. A nonempty `first` or `unique` table with only bare symbolic results can omit its return type. The compiler declares a closed enum named after the decision plus `Result` (here, `RouteResult`). Use an explicit type for strings, parameter values, computed results, collections or an existing enum.

Write one row per line. In particular, start a guard beginning with `(` or unary `-` on a new line so it cannot be read as a call or subtraction continuing the preceding result.

```aorg
decision Route(amount: Int) first {
  amount <= 0 => Reject
  amount <= 100 => Auto
  else => Review
}
```

Use `Route(amount)` directly in actor handlers and actions. For example, `let route = Route(amount)` binds the result locally, and `match Route(amount) { ... }` dispatches by label. Calls can nest in an actor expression. Decision rows, utility formulas and state defaults accept built-ins, not calls to other decisions. To combine decisions, pass the first result to the second in the actor. Unknown function names are compilation errors.

### Continuous `tunable(default, min..max)`

Any numeric threshold in a decision expression may be declared as `tunable(default, min..max)`. Tunable keys are addressed as `"<DecisionName>#<0-based-index>"` (for example `"RefundRoute#0"`). Each occurrence is independent, even if two defaults and bounds are identical. Indices count every tunable in row order, conditions and results alike.

For supported scalar tables, `DecisionIntervalProver` checks completeness and, for `unique`, mutual exclusion for every runtime value in each interval, not just the endpoints and default. For each input region it chooses tunable values that minimize or maximize the number of matching rows. Equality can hold in the interior: for example, `x != 0.7 || x != tunable(0.5, 0.0..1.0)` is false at `x = 0.7` with override `0.7`. A table proof concerns row matches, not the safety of every downstream use of the results.

Each numeric comparison may involve at most one `Int` or `Float` parameter, with literals, negated literals or tunables. The prover also supports `&&`, `||`, `!`, `implies`, and equality or `in` tests over `Bool`/enum parameters. Runtime numeric `==` uses `abs(a - b) < 1e-9`, while order comparisons are strict or inclusive as written. For example, both `x > 1.0` and `x == 1.0` match `1.0000000005`. The prover splits at the actual binary64 equality boundaries. It reports unsupported scalar conditions (`abs(x)`, `-x`, `x + y`, comparisons between two numeric parameters) as unprovable.

The optional Python Z3 check uses exact binary64 constants and models the rounding of the subtraction in numeric equality. Its real variables include values between representable doubles, so a reported counterexample may need confirmation at runtime. It rejects unsupported floating-point arithmetic and potential checked integer overflow.

### Mode 2: Multi-objective utility (`utility`)

```aorg
decision RankDeal(arr: Int, margin: Int, weeks: Int) -> Float utility {
  require margin >= 65
  maximize + 0.60 * linear(arr, 0..1000) + 0.40 * linear(margin, 65..95) - 0.20 * linear(weeks, 1..52)
}
```

- Each `require` guard must hold; if any fails, the decision returns `-1.0`.
- Each `linear(expr, min..max)` term normalizes `expr` into `[0.0, 1.0]` (clamped) and multiplies by its signed weight.
- The runtime sums the weighted terms in binary64, then rounds the score to six decimal places using .NET `Math.Round(score, 6)` semantics. For magnitudes below 10¹⁶ it multiplies by 1,000,000, rounds to the nearest integer with ties to even, then divides by 1,000,000. Larger magnitudes pass through unchanged.

### Mode 3: Governance protocol (`protocol(daci | signoff | consent | quorum_vote)`)

```aorg
role FinanceDirector
role GeneralCounsel
role SecurityLead

decision RequiredApprovers(high_val: Bool, custom_legal: Bool) -> Set<Role> collect {
  high_val => FinanceDirector
  custom_legal => GeneralCounsel
}

decision ApproveContract(high_val: Bool, custom_legal: Bool) -> Set<Role> protocol(daci) {
  approvers: RequiredApprovers(high_val, custom_legal)
  vetoers: {GeneralCounsel}
  consult: [SecurityLead]
}
```

`approvers` accepts a static role set (`{FinanceDirector, GeneralCounsel}`) or a delegation to a `collect` decision. The compiler requires identical parameter names, order, types and return type. Forward the parameters unchanged. The protocol returns only the static or delegated approvers. Neither `vetoers` nor `consult` automatically adds a role to that result. Here `GeneralCounsel` is required only when `custom_legal` is true.

---

## Agents (`agent`)

Declares a capability-jailed System-2 LLM worker. An agent can ONLY invoke the tools, memory groups, skills, simulation decisions, and outbound `emit` routes explicitly declared in its block.

```aorg
agent SupportAgent[ticket_id] {
  model "support-llm" turns 6 tokens 32000
  private_memory {
    scratch: kv
  }
  memory SupportContext(read | propose)
  tools WorkspaceSandbox(read_code, write_code)
  skills CodeReviewChecklist
  decisions RefundRoute
  receives CustomerTicket
  emits DraftResolution -> RefundGateActor | EscalationActor
  escalates Manager
  """
    Investigate the ticket using SupportContext and emit DraftResolution.
  """
}
```

### Agent fields

Separate entries in each list with commas; omit empty lists. For example, `memory SupportContext(read), Shared` restricts the first grant only. `tools Workspace(read_code, run_tests), Catalog.lookup` binds specific operations. `emits Draft -> Desk | Audit, Note -> Archive` grants two destinations for `Draft` and one for `Note`.

| Field | Required | Description |
| :--- | :---: | :--- |
| `[<field>]` | No | Optional header clause persisting multi-turn conversation state per message field value. Omit for a fresh thread on each invocation. |
| `model "<name>" turns N tokens M` | No | The name maps to `[models.tiers.<name>]`; `turns` and `tokens` set runtime ceilings. Defaults: `"reasoning-high"`, 8 turns, no explicit token limit. |
| `private_memory { name: kind }` | No | Isolated per-agent memory invisible to all other agents and actors. |
| `memory G, H` | No | Bound `group` names, optionally attenuated in parentheses: `OpsGroup(read \| propose)`. |
| `tools T, U` | No | Allowed tools or operations, checked against `AORG001`, `AORG002`, and `AORG016`. |
| `skills S` | No | Declared skills injected into the agent's instructions (`AORG015`). |
| `decisions D` | No | Pure decisions exposed as side-effect-free simulation tools. |
| `receives M` | No | Allowed inbound message types. |
| `emits M -> A \| B` | No | Allowed outbound routes compiled into typed `emit_<Msg>_to_<Target>` tools. |
| `escalates Manager` | No | Fallback role notified if the agent exhausts its budget without emitting a valid message. Defaults to `Admin`. |
| `"..."` | No | Final system instructions, in double or triple quotes. |

An emit tool accepts a message only when every required field is present and each value fits its declared type. The tool's schema lists enum members and describes `Set<T>` and `List<T>` fields as arrays. Numbers and booleans written as text (`"12"`, `"true"`) are accepted, and a number or boolean given for a text field becomes text. A missing field, an object or list for a text field, an out-of-range or fractional `Int`, a non-finite `Float`, a blank `Id` or an undeclared enum member is rejected back to the model as a `Rejected: ...` tool result, so it can correct the call. The message is not sent, and the rejection is recorded as `AGENT_EMIT_REJECTED`.

Each outbound `Id` field is pinned to the inbound message's same-named field when that field is present and non-empty. An omitted value is filled in; a different value is rejected back to the model as a tool result, is not sent, and is recorded as `AGENT_EMIT_REJECTED`. Disable with `OrgRuntimeConfig.PinAgentCorrelationKeys = false` (.NET) or `AutoOrgLangGraphEngine(..., pin_agent_correlation_keys=False)` (Python).

---

## Actors (`actor`)

Declares a deterministic, transactional state machine executed by the Sans-I/O `OrgStepKernel`. Actors hold durable state, enforce routing ACLs, guard irreversible tools behind a two-phase outbox, and orchestrate human approval gates. This example uses the `Route` decision from [Rule tables](#mode-1-rule-tables-first-unique-collect).

```aorg
msg ContextLoaded(order_id: Id)
msg OrderSubmitted(order_id: Id, amount: Int, risk: Float)
msg OrderSettled(order_id: Id, amount: Int)
role FinanceLead sla 4h timeout expire
approval ApproveOrder(order_id: Id, amount: Int) {
  prompt "Approve the order?"
}
irreversible tool PaymentApi {
  charge(order_id: Id, amount: Int) -> Str
}
memory AuditLog: log Confidential
group OrderAudit { AuditLog: append }

actor OrderGate[order_id: Id] {
  memory OrderAudit

  state {
    ready = false
    settled = false
    pending = 0
    approvals: Set<Role> = {}
  }

  action charge(usd: Int) {
    settled = true
    append AuditLog(order_id)
    call PaymentApi.charge(order_id, usd)
    emit OrderSettled(order_id, usd) -> External
  }

  on ctx: ContextLoaded from Client {
    ready = true
  }

  on OrderSubmitted { amount: requested, risk } from Client {
    stash_until ready
    require !settled && pending == 0 && risk >= 0
    match Route(requested) {
      Reject => { escalate FinanceLead reason "Invalid amount" }
      Auto => do charge(requested)
      Review => {
        pending = requested
        assign ApproveOrder(order_id, pending) -> FinanceLead for PaymentApi.charge(order_id, pending)
      }
    }
  }

  on sig: ApproveOrder from FinanceLead {
    require !settled && pending > 0 && sig.approved
    approvals += sig.role
    do charge(pending)
  }
}
```

The compiler infers state types from unambiguous literals. Keep annotations for empty sets and for values such as a string literal intended as a `Hash` or `Id`. `memory OrderAudit, Shared` binds multiple groups.

In `on OrderSubmitted { amount: requested, risk }`, `requested` aliases the `amount` field and `risk` keeps its name. Destructuring must not shadow state fields or rename another field to the actor key. `on req: OrderSubmitted` instead binds the whole envelope. If no payload fields are needed, use `on OrderSubmitted from Client { ... }`.

`let` creates a local binding, never a state write. An inner `let` hides an outer binding only inside its block; assignment without `let` updates the existing binding. Actions are local to the actor, nonrecursive, and expanded statically. They run in the invoking turn, with the same state draft, guards and outbox.

`match` must cover every enum alternative exactly once. Each arm has a block or a single statement. The compiler checks enum-valued decision results against the declared alternatives. If a runtime value still matches no arm, the turn is blocked without committing state or outbox effects.

### Keyed vs singleton vs stateless vs reentrant actors

- **Keyed actor**: `actor Name[field: Id] { ... }` creates one isolated state instance per distinct value of `field`. Inside handlers, `field` is automatically in scope alongside state fields.
- **Singleton actor**: Omit `[...]` to run a single shared actor instance (`"__singleton__"`).
- **Stateless worker actor (`stateless actor`)**: `stateless actor PriceNormalizer { ... }` declares a pure, horizontally parallel worker with zero persisted state (`AORG026` forbids `state {}`, `[field: Type]`, `stash_until`, and durable reminders). Maps to `[StatelessWorker]` when hosted on Microsoft Orleans and executes locally with zero locks or database writes in standalone MAF (`aorg-server` / `.NET` SDK) and LangGraph.
- **Reentrant actor / handler (`reentrant actor` or `reentrant on ...`)**: Releases the per-actor lock while awaiting external pre-commit `call`/`judge`/`extern` effects so concurrent messages on the same key can interleave. Orleans uses `OrgReentrantActorGrain` for actor-wide reentrancy. Handler-only reentrancy keeps the existing grain identity and releases the lock only for the selected reentrant handler. `OrgModelChecker` explicitly models interleaving across suspension points so `aorg verify` catches reentrancy TOCTOU races automatically.

### Ephemeral timers (`timer`) vs durable reminders (`reminder`)

```aorg
actor EscalationWatch[ticket_id: Id] {
  state {
    closed: Bool = false
    nudges: Int = 0
  }

  on o: TicketOpened from Gateway {
    timer soft_ping after 5m                 // ephemeral (in-memory)
    reminder sla_breach after 24h every 4h   // durable (survives crash/deactivation)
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
    cancel timer soft_ping
    cancel reminder sla_breach
  }
}
```

- **Timers (`timer` / `cancel timer` / `on timer`)** are ephemeral in-memory callbacks (`RegisterGrainTimer` on Orleans, in-process scheduler on standalone MAF and LangGraph). In `aorg verify`, active timers may fire **or be silently dropped** on crash/deactivation, so `temporal` liveness proofs cannot rely on ephemeral timers.
- **Reminders (`reminder` / `cancel reminder` / `on reminder`)** are durable and survive crashes/restarts (`IRemindable` on Orleans, `ReminderStore` such as `PostgresReminderStore` with `FOR UPDATE SKIP LOCKED` on standalone MAF and LangGraph). In `aorg verify`, active reminders are never lost and fire with fairness so `temporal` (`eventually`) liveness proofs succeed.

For a runnable zero-LLM example with restart recovery, see [SLA Reminder Desk](/sla-reminder-desk).

### Message handler routing ACL (`on`)

```aorg
on req: OrderSubmitted from Client | Gateway {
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
| `let x = D(args...)` | Pure local | Evaluates pure decision `D` with active `[tunables]` overrides and binds result to `x`. |
| `do actionName(args...)` | Same turn | Runs the actor-local action. |
| `match D(args...) { Label => ... }` | Control flow | Exhaustive dispatch on a closed enum. |
| `let x = extern fn_name(args...)` | Pre-commit effect | Invokes host leaf function and checks `ensures`; rolls back turn on postcondition failure. |
| `let x = call Tool.op(args...)` | Pre-commit effect | Invokes `pure`, `readonly`, or `sandboxed` tool and binds result to `x`. Forbidden for `irreversible` (`AORG012`). |
| `call Tool.op(args...)` | Post-commit outbox | Schedules an `irreversible` (or fire-and-forget) tool call with a deterministic escaped `IdempotencyKey` flushed only after durable state commit. |
| `<field> = <expr>` | State draft | Mutates declared state field (or creates a local binding if `<field>` is not in `state`). |
| `<field> += <expr>` | State draft | Inserts `<expr>` into a `Set<T>` state field. Any other field type is refused (`AORG038`); write `n = n + 1`. |
| `append <Memory>(<expr>)` | Post-commit outbox | Appends `<expr>` to a `log` memory store (requires `append` in a bound group). |
| `curate <Memory>(<expr>)` | Post-commit outbox | Promotes matching quarantined proposal into canonical `<Memory>` (requires `curate` grant; checked by `AORG021`). |
| `emit <Msg>(args...) -> T1, T2` | Post-commit outbox | Dispatches typed message `<Msg>` to one or more actors, agents, or `External`. |
| `assign T(args...) -> Manager` | Post-commit outbox | Assigns a task or approval to a role or role set. Add `for Tool.op(args...)` to bind the exact instruction, or `on_hash expr` for an explicit hash. |
| `escalate <Role> reason "<msg>"` | Post-commit outbox | Records an escalation to `<Role>` with reason string `<msg>`. |
| `timer <name> after <dur> [every <dur>]` | Post-commit outbox | Schedules an ephemeral timer targeting `on timer <name>` (durations: `ms`, `s`, `m`, `h`, `d`; checked by `AORG027`). |
| `cancel timer <name>` | Post-commit outbox | Cancels an active ephemeral timer `<name>` (checked by `AORG027`). |
| `reminder <name> after <dur> [every <dur>]` | Post-commit outbox | Schedules a durable crash-surviving reminder targeting `on reminder <name>` (checked by `AORG028`). |
| `cancel reminder <name>` | Post-commit outbox | Cancels a durable reminder `<name>` (checked by `AORG028`). |
| `if <cond> { ... } else if <cond2> { ... } else { ... }` | Control flow | Conditional execution over copy-on-write state draft. |
