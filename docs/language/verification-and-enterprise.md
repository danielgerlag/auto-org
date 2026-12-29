---
title: Verification, Learning & Enterprise Blocks
description: Complete .aorg reference for verify, learn, budget, domain, world, and migrate blocks.
---

# Verification, learning, and enterprise blocks

This page documents the formal verification, closed-loop optimization, cost governance, modular composition, world simulation, and state migration constructs in `.aorg`.

---

## Verification (`verify`)

Declares a bounded model-checking scenario explored exhaustively by `OrgModelChecker`. `TlaEmitter` can also compile scenarios without effect contracts, recurring response or precedence to TLA+ for TLC. See [Formal verification](/verification) for how it is checked.

```aorg
verify EnterpriseSafety {
  bounds {
    Id: {"ORD-1"}
    amount: {500, 6000}
    risk: {0.20, 0.85}
    max_mailboxes: 4
    max_agent_steps: 1
  }
  input Customer: OrderSubmitted -> IntakeActor
  invariant BoundedCost: correlation_cost <= 2.0
  invariant NonNegativeShipped: forall f in FulfillmentActor: f.shipped_amount >= 0
  temporal EventuallyDone: eventually forall f in FulfillmentActor: f.dispatched || f.escalated
}
```

### Clauses inside `verify`

- **`bounds { amount: {1, 2} max_mailboxes: 4 auto_domains: false }`**: Value domains are sets even for one value. Exploration options take a single scalar, not a set. See [Bounds and auto-derived domains](#bounds-and-auto-derived-domains).
- **`input <ExternalName> : <MsgType> -> <Target> [fair | optional]`**: Declares an external stimulus. The message must be declared and the target must be an actor or agent. The external sender is a label, not a declaration reference. The default is `fair`.
- **`invariant <Name>: forall <var> in <Actor>: <expr>`**: Safety invariant checked across every reachable state for every instance of `<Actor>`. Inside `<expr>`, `<var>.escalated` checks whether that instance's key has been escalated. The verifier checks invariants that read this built-in view, but the runtime's live invariant guard does not enforce them, because escalation is not part of the actor's stored state (warning `AORG037`). An actor that declares its own `escalated` state field is unaffected.
- **`invariant <Name>: <expr>`**: Global safety invariant without an actor quantifier, typically over `correlation_cost` or `correlation_tokens`.
- **`for <Actor> { ... }`**: Scope multiple invariants or recurring responses to each instance. Use unqualified state fields. Explicit `forall` and `temporal` forms remain available.
- **`conservation <Name>: <sum> == <sum>`**: Unbounded equality over actor state and pending internal messages. Each side adds one or more `sum(Actor.field)` or `in_transit(Message.field)` terms with `+`. Fields must be declared `Int`, and at least one actor term is required. Use `aorg prove` or `--backend induction`; see [cross-actor conservation](/verification/unbounded-proofs#cross-actor-conservation) for the fragment and delivery assumptions.
- **`temporal <Name>: eventually forall <var> in <Actor>: <expr>`**: On every fair execution, there must be some state where the expression holds for all instances at once. The initial state counts. `eventually <expr>` checks a global goal without an actor quantifier.
- **`effect Tool.op from Actor { ... }`**: Group rules over matching irreversible outbox records. The operation's declared parameter names bind automatically. Use `invariant Name: predicate`, `state.field` for the final draft and `approved_by(Manager)` for authorization covering the entire instruction.
- **`at_most_once Name by parameter`**: Inside `effect`, the named argument must equal the writer's instance key. Reject a second commitment for the same operation and key. See [committed effect contracts](/verification/model-checking#committed-effect-contracts) for restrictions, evidence and restart behavior.
- **`temporal <Name>: forall <var> in <Actor>: whenever <P> eventually <Q> [within <N> steps]`**: Every state satisfying `P` requires `Q` for that instance, now or later. No simultaneous win across keys is required.
- **`... whenever <P> eventually <Q> decreases <var>.<IntField> under fair_delivery <Message>`**: Also request a [ranked response proof](/verification/unbounded-proofs#ranked-responses) under reliable, weakly fair delivery of self-messages for each key. Cannot be combined with `within`.
- **`temporal <Name>: <Message> must_be_preceded_by <Earlier> matching <field>, ...`**: Every emission of `Message` requires one strictly earlier emission of `Earlier` with the same values for all listed fields.

#### Recurring progress and ordering

Inside `for`, put the property name after `whenever`. The following checks a per-job safety property and requests a ranked response proof:

```aorg
verify Countdown {
  input Client: Start -> Job
  for Job {
    invariant Natural: remaining >= 0
    whenever Drains: remaining > 0 eventually remaining == 0
      decreases remaining under fair_delivery Tick
  }
}
```

Use explicit `temporal` clauses for a quantified response or a precedence requirement:

```aorg
verify OrderProgress {
  temporal EveryOrderSettles:
    forall o in OrderActor:
      whenever o.initialized eventually o.settled || o.escalated

  temporal BoundedDispatch:
    forall o in OrderActor:
      whenever o.paid eventually o.dispatched within 20 steps

  temporal ApprovalBeforePayment:
    PaymentIssued must_be_preceded_by ApproveOrder matching order_id, amount
}
```

`whenever` checks the initial state and every subsequent state, not only a change from false to true. A trigger stays pending even if `P` becomes false. Another trigger cannot extend its deadline. A single `Q` satisfies all outstanding triggers for that key; if `Q` later becomes false while `P` is true, the obligation opens again. `within N steps` counts **all** model transitions, including other keys and world inputs, not wall-clock time or actor turns alone. The deadline is inclusive; `0` requires `Q` immediately. Stopping with an outstanding trigger fails even with time left.

Use Boolean predicates over the quantified actor's scalar state fields, including the usual `escalated` view. Supported operations are `!`, `&&`, `||`, `implies`, compatible equality/inequality, and numeric comparisons. Use declared enum values or literals; functions, arithmetic, collections and nested fields are unsupported. Invalid references are errors (`AORG031`), even in unreachable conditions.

Precedence observes `input`, agent emits, role approval grants, and committed actor outbox messages (including `External`), **not** receipt, physical delivery or tool execution. A blocked turn emits nothing. All emissions in one transition are simultaneous, regardless of source order. An earlier emission can justify multiple later ones. `matching` requires at least one shared field, including every common `Id` field. Names and types must agree; matching is exact on scalar values (`Id`, `Str`, `Hash`, `Bool`, `Int`, `Float`, enums). Supply any other correlation fields explicitly. Values from separate earlier messages cannot be combined.

`[TRIGGER]` counts distinct actor keys or emitted tuples that exercised each claim over the complete exploration, including immediate responses. Zero means **vacuous**, not proved; `--fail-on-vacuity` rejects it. A positive count does not say every key triggered. These forms require whole-model BFS; TLC, Apalache and domain decomposition reject them. A rank annotation requests a separate induction result; it does not alter BFS fairness or coverage.

`aorg verify`, `aorg prove` and `aorg build` resolve proof references before checking any states, even in short-circuited expressions. An unknown `forall` target is an error (`AORG030`), not an empty collection. This check does not depend on `--fail-on-vacuity`.

| Predicate | Names in scope |
| :--- | :--- |
| Actor `forall` | The quantified variable exposes the actor's declared state fields and `escalated`. Use `g.open`, not `open`. |
| Actor `for` | Unqualified state fields and `escalated`, e.g. `open` instead of `g.open`. |
| Global `invariant` or `eventually` | `correlation_cost`, `correlation_tokens`, `agent_steps` |
| Domain `assume` or `guarantee` | The quantified variable exposes the declared message fields. An undeclared message is `AORG023`. |
| Extern `ensures` | The function's parameters and `result` |
| Effect `invariant` | Evaluated operation arguments, `state.<field>`, and `approved_by(Role)` |

All accept declared role names, enum values and the built-ins `is_empty`, `non_empty`, `not_empty`, `size`, `len`, `count`, `abs` (one argument), `min` and `max` (two). Quote literal strings. Binding checks names and arity, not operand types or reachability.

#### Fairness

Weak fairness means that if a **class** stays enabled, some step in that class must eventually run. It does not impose a deadline. By default BFS and TLA+ use these classes:

- `handler(A, i)`: handler `i` of actor `A` (message, timer and reminder handlers), including resuming its suspended reentrant turns.
- `drop(A)`: discarding a message addressed to `A` that none of its handlers accept.
- `agent(G)`: a step of agent `G`.
- `role(R)`: resolving (approve, reject or SLA-escalate) a pending approval assigned to role `R`.
- `world(i)`: all inputs of one **fair** `input` declaration. If there is continuously mailbox space and budget, the environment must send again. This can exhaust every key's budget, but does not force distinct payloads or a particular order.

```aorg
org Jobs version "1"

msg Begin(id: Id)
msg Finish(id: Id)
actor Job[id: Id] {
  state { started: Bool = false done: Bool = false }
  on b: Begin from Client { started = true }
  on f: Finish from Client { done = true }
}
verify JobProgress {
  input Client: Begin -> Job fair
  input Client: Finish -> Job optional
  temporal Completes: eventually forall j in Job: j.started && j.done
}
```

`Completes` fails because the client can send `Begin` but never send `Finish`. Changing `optional` to `fair` makes the check pass by assuming the client will send while continuously enabled. Both modes explore the same inputs for safety. A trace can stop with only optional inputs or ephemeral timer losses enabled, even with a response pending and time left. A fair loop can omit optional inputs forever. Losing a timer is never forced, but remains possible.

**Delivery is separate from input.** The bounded model uses an unordered mailbox with no transport loss or duplication. By default a handler looping on key A can starve the same handler on key B. `bounds { fair_delivery_per_key: true }` splits each actor message handler's class by actual instance key, including keys first addressed by internal emits. Resumes share that handler/key class. This is not fairness per envelope, sender or payload, and it does not change timers, reminders, drops, agents, roles, or world inputs.

The split applies to BFS cycle checks (`eventually` and responses without `within`). It disables symmetry and partial-order reductions for those checks. It cannot rule out a finite delay, change runtime scheduling, or establish a ranked response's separate `under fair_delivery` assumption. TLC and Apalache reject per-key liveness rather than assume initial keys cover all reachable deliveries.

### Bounds and auto-derived domains

The checker derives finite domains for `Int`, `Int64`, `Float`, `Double`, `Decimal` and `Str`, and for `Bool`, enums, `Hash`, `Id` and `File`. An optional `T?` (or `Option<T>`) field also tries null. A `Set<T>` or `List<T>` field ranges over collections of its element values: the empty collection, one per element, every combination of the compared elements (`"admin" in m.tags && "user" in m.tags`; for `Bool` and small enums, every combination of all values), and each combination filled to every compared size and its neighbours (`size(m.tags) == 2`). Sets are filled with other distinct elements, lists may also repeat elements. When the collection is tested for membership of another value (`m.x in m.tags`), every element value counts as a compared member. A list compared with `==`/`!=` also ranges over every ordering of those collections and every sequence of its members up to the compared sizes. More than 8 compared members, or more than 4096 collections, is reported as `Unsupported`. Collection results of externs and tools are derived the same way. A field, extern result or tool result of any other type (maps, nested collections, unknown types) has no derived domain: verification reports `Unsupported` unless you list its values in `bounds`. It follows assignments, `emit` and decision arguments, judge outputs and locals to collect comparison boundaries. For example, if `p.amount_usd <= 100` gates a payment and an invariant talks about `paid_usd > 50`, the domain includes `51` and `101` even if you never wrote them. Fractional bounds for integer fields are errors, not rounded inputs. TLC cannot check integers outside its supported range.

When a field's domain flows through arithmetic the one-scalar partition rule does not cover (accumulation such as `balance = balance - w.amount`, joint sums or comparisons of several values, offsets, `abs`, `min`/`max` of arguments with different signs, utility scores), `aorg verify` warns, names those constructs and suggests candidate values (differences of the constants involved) as a `Msg.field` bound. `aorg verify --refine-domains` searches the exact boundaries with SMT; see [Refining domains with the prover](/verification/model-checking#refining-domains-with-the-prover).

Direct comparisons between fields get multiple representatives per region so two values can be ordered within the same interval or unequal at the same string length. Set cardinality is separate from string length: `size(r.tags) <= 4` calls for five distinct candidate tags, not a five-character tag. Compared literals such as `""` in a `non_empty` guard do not count toward the fresh tags. Automatic set expansion is limited to 256 fresh values and warns above that threshold. The checker also samples checked integer edges for comparisons of a value with an offset of itself. These are finite approximations: inspect `--show-domains`, add critical joint inputs, and use induction for all-payload safety.

Numeric bound validation applies to the world and agent payloads the scenario enumerates, not to same-named fields on deterministic actor outputs. An explicit `Keys_<Actor>` domain overrides field and type bounds for that actor's key. A runtime evaluation error in an extern's `ensures` is reported as `EVAL_ERROR`; an expression skipped by short-circuit evaluation does not produce an error.

Numeric equality creates a narrow region on either side of a threshold because `==` uses a `1e-9` tolerance. The shared BFS and TLA+ domains include representatives for those regions. Judge probabilities keep the exact threshold itself even if it is also a tunable default or endpoint. These finite domains are distinct from the [scalar decision proof](/language/cognition-and-actors), which checks the full interval for supported tables.

Values you list for a message field are **added** to the derived domain; they can't remove derived representatives, and on `Bool`, enum and `Hash` fields they can't remove any of the type's values either. A `Str` field always gets a value that no comparison singles out, and fields compared with each other share two such values so both the equal and unequal cases are tried. Comparisons between two values with a constant offset (`a > b + 5`) get values that far apart, `abs(x) > 5` tries both `5` and `-5`, `min(m.x + 100, 1000) <= 500` tries `x` around `400` and `900` (each argument's offset and sign is solved), a compared utility score `s > 0.6` with a single `linear(x, 0..100)` term tries `x` around `60` (other terms are taken at their extremes, so the domain is approximate), and `size(s) > 280` (or `len`/`count`) tries strings of length 279, 280 and 281. Bounds on a tool op or extern function name are used exactly, because they state the external system's contract (like `ensures`). Without such bounds, an enum, `Hash` or `Id` result ranges over every value of its type (the `Id` key universe for `Id`). Otherwise an extern's results also include the values where each `result op expr` comparison in its `ensures` flips for the actual arguments; if no tried result satisfies `ensures`, verification fails with `ENSURES_UNSATISFIED` instead of skipping the rest of the turn.

| Bound key | Default | Meaning |
| :--- | :--- | :--- |
| `Id`, `Hash` | `{"K1"}`, `{"H1", "H2"}` | Correlation keys and payload hashes. |
| `Keys_<Actor>` | derived | Explicit key universe for an actor keyed by a non-`Id` field (for example `Keys_Ledger: {"alice", "bob"}`). |
| `<field>` / `<TypeName>` | derived | Extra values for a message field (merged with the derived domain, or with every value of a `Bool`/enum/`Hash` type). |
| `<Msg>.<field>` | derived | Extra values for one message (or `task` response) field only, merged the same way. `--refine-domains` records its values in this form. Naming an undeclared field is an error. |
| `<operation>` / `<extern name>` | derived | Exact return values for that tool operation or extern function. |
| `max_mailboxes` | `4` | Pending messages, including stashed envelopes (identical copies count separately). World inputs and approvals wait while it's full; an actor, timer, reminder or agent step that exceeds it fails with `MailboxLimitExceeded`. |
| `max_suspended_turns` | `4` | Simultaneous reentrant turns waiting on pre-commit effects across all instances. Verification fails if another turn could suspend beyond this limit; raise it to check that schedule. |
| `max_agent_steps` | `4` | Agent steps per correlation before the harness escalates. The runtime doesn't enforce this limit, so reaching it prints a `Bound:` warning. |
| `max_world_inputs_per_key` | `2` | Total inputs per `input` declaration and key, including repeats. The key is the target actor's instance key or, for an agent, the tuple of `Id` fields (one shared budget if there are none). |
| `fair_delivery_per_key` | `false` | Split weak fairness for actor message handlers by instance key in BFS liveness checks. Supply exactly one Boolean. |
| `max_agent_emits_per_activation` | `2` | Messages one agent activation may emit before it finishes. |
| `symmetry_reduction` | `true` | Explore states that differ only by renaming interchangeable `Id` values once (applied only when sound). |
| `partial_order_reduction` | `true` | Skip redundant interleavings of independent correlation keys in safety-only checks (applied only when sound). |
| `agent_key_pinning` | `true` | Set `false` if your runtime disables correlation-key pinning; agents may then emit any `Id`. |
| `agent_step_cost_usd`, `agent_step_tokens` | `0.25`, `1000` | Cost of one agent step. |
| `max_repeat_ticks` | `2` | Repeating timer/reminder firings. |
| `max_states` | `200000` | BFS bounds stored states, each message or judge input product, and successors per expansion. Exceeding a budget returns `StateLimitExceeded` (inconclusive), not a pass. |
| `auto_domains` | `true` | `false` uses only listed bounds for bounded fields. The result then only holds for those values; `aorg verify` says so and the proof certificate records `autoDomains: false`. |
| `fail_on_vacuity` | `false` | `true` fails verification when an invariant, temporal or effect property is vacuous (same as `--fail-on-vacuity`). |

Count bounds (`max_world_inputs_per_key`, `max_agent_emits_per_activation`, `max_agent_steps`, ...) are scope limits. When one actually cuts off exploration, `aorg verify` prints a `Bound:` warning so it's never silent.

### Coverage and vacuity

After a complete exploration, `aorg verify` prints a `[COVER]` line and warns about handlers, branches and decision rows that never ran. `vacuous_invariants` flags `implies` antecedents that never held and quantified domains that stayed empty. `vacuous_temporals` counts `eventually` goals already true in the initial state, including a `forall` over an initially empty domain.

For example, `eventually forall s in SettlementActor: !s.initialized || s.settled` passes before any work starts, even if settlement later stalls. To check one-shot progress for the bounded orders, use `s.settled` when it starts false. This does not check a new obligation each time an order arrives. Use `--fail-on-vacuity` or `fail_on_vacuity: true` to reject vacuous passes. See [strict certification](/verification/certificates-and-trust#when-is-a-proof-strict-formal).

`aorg verify` checks invariants and temporal clauses within `bounds`. `aorg prove` (or `aorg verify --backend induction`) checks actor invariants and root-org `conservation` claims by induction over all keys, typed payloads and interleavings. Ranked responses additionally need a concrete `input` witness and the declared delivery fairness. Global invariants and other `temporal` clauses stay bounded-only. See [Unbounded proofs](/verification/unbounded-proofs).

---

## Assurance (`assurance`)

A root org can require stronger evidence for all its `verify` blocks. For example, `assurance Release { require verified liveness; require no_vacuity }` requires non-vacuous bounded progress and makes strict admission mandatory. See [Assurance policies](/verification/certificates-and-trust#assurance-policies) for all five clauses, their scope and signing requirements.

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

Declares per-correlation cost, token, and latency caps verified statically (`AORG022`), checked formally by `OrgModelChecker`, and enforced at runtime by `CorrelationBudgetTracker` in both `.NET` and `Python`. Each engine reserves fixed tool prices before dispatch. See [fixed-price tools and outbox recovery](/enterprise-scale#fixed-price-tools-and-outbox-recovery) for accounting, denial receipts and the limits of recovery across process restarts.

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

## Domains (`domain`)

Splits large organizations across versioned `.aorg` bounded-context modules with explicit message/memory boundaries and assume-guarantee contracts. `CompositionalVerifier` checks each domain in isolation before the whole-org model check (`aorg verify`, `aorg build`); a domain failure is inconclusive and the whole-org check decides (see [Enterprise-scale composition](/enterprise-scale#_2-multi-domain-composition-domain)). `aorg prove` proves predicate contracts unboundedly.

```aorg
// File-backed domain (merges declarations from ./domains/intake.aorg)
domain Intake from "./domains/intake.aorg" {
  exports: [OrderApproved]
  // Proven for every OrderApproved that Intake's actors emit
  guarantee OrderValidated: forall m in OrderApproved: m.amount > 0 && m.amount <= 5000
}

// Consumer domain: the assumption constrains imported OrderApproved payloads in its proofs
domain Fulfillment from "./domains/fulfillment.aorg" {
  imports: [OrderApproved]
  exports: [ShipmentDispatched]
  assume PositiveOrders: forall m in OrderApproved: m.amount > 0
  guarantees: [ShipmentCommitted]   // tag-only contract (not proven)
}

// Inline domain grouping existing actors/agents
domain Governance {
  actors: [AuditActor]
  exports_memory: [OrderLedger]
  guarantees: [AuditRecorded]
}
```

### Domain fields and aliases

| Canonical field | Accepted alias | Rules |
| :--- | :--- | :--- |
| `exports_msgs` | `exports` | Declared `msg` names produced by this domain (`AORG023`). |
| `imports_msgs` | `imports` | Declared `msg` names consumed from peer domains (`AORG023`). |
| `exports_memories` | `exports_memory` | Declared non-`Restricted` `memory` stores shared across boundaries (`AORG024`). |
| `actors` | - | Actor names belonging to this domain (auto-populated when using `from`). |
| `agents` | - | Agent names belonging to this domain (auto-populated when using `from`). |
| `assume` | `assumes` | Contract tags that must be discharged by at least one peer domain's `guarantee` (`AORG023`; self-discharge is rejected). |
| `guarantee` | `guarantees` | Contract tags provided to peer domains. |
| `guarantee <Name>: forall <m> in <Msg>: <expr>` | - | Predicate contract over an **exported** message (`AORG023`). `aorg prove` proves it at every `emit <Msg>` of the domain's actors (an agent emitting `<Msg>` violates it). The name is also a guarantee tag. |
| `assume <Name>: forall <m> in <Msg>: <expr>` | - | Predicate contract over an **imported** message; a peer domain exporting `<Msg>` must declare a predicate guarantee (`AORG023`). `aorg prove` discharges it by checking that every exporting peer's proven guarantees entail it, and uses it to constrain `<Msg>` payloads in handlers whose senders all live in such peers. |

Predicate contracts may be circular (domain A assumes what B guarantees and vice versa): each contract is a per-message safety predicate, so the proofs compose by induction over message causality. A legacy `assumes: [X]` naming a peer's predicate `guarantee X: ...` adopts that predicate.

Cyclic `domain ... from "..."` references raise a parse error.

---

## World simulation (`world`)

Declares stochastic arrival profiles, judge latency, human approval latency, and approval rates for deterministic seeded Monte Carlo forecasting via `aorg simulate` or `autoorg.simulate_world`.

```aorg
world PeakTraffic {
  arrivals: 200
  seed: 42
  judge_latency_ms: normal(90, 20)
  role_task_latency_min: 12
  role_task_rate FinanceLead: 0.92
  profile Customer : OrderSubmitted -> IntakeActor {
    amount: uniform(100, 9000)
    risk: uniform(0.10, 0.95)
    region: choice("US", "EU", "APAC")
    source: "web"
  }
}
```

### Field distributions inside `profile`

| Distribution | Syntax | Behavior |
| :--- | :--- | :--- |
| Uniform | `uniform(min, max)` | Samples uniformly in `[min, max]` (integer if target field is `Int`, float otherwise). |
| Normal | `normal(mean, std)` | Samples Gaussian with given mean and standard deviation. |
| Discrete choice | `choice(v1, v2, ...)` | Uniform random choice among string/identifier/numeric literals. |
| Constant | A literal, e.g. `"web"` or `42` | Always emits the given value. |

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

Fields that keep the same name and type across versions are preserved automatically without needing an explicit operation. Processed envelope deduplication IDs and stashed envelopes are always preserved across migration. See `AORG025` in [Diagnostics](/language/expressions-and-diagnostics#static-diagnostic-code-index-aorg001-aorg034).
