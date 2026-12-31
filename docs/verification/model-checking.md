---
title: Bounded Model Checking & Testing
description: Bounded BFS model checking (aorg verify), counterexample replay, committed effect contracts, spec mutation testing, and invariant discovery.
---

# Bounded model checking & testing

## Bounded model checking (`aorg verify`)

`aorg verify <spec.aorg>` runs layers 1–3 on every `verify` block, then the extra engine named by `--backend`:

```aorg-output
[MODEL]  PayProof: PASS (states=10, transitions=14, 3ms)
[COVER]  handlers=2/2 branches=2/2 decision_rows=3/3 vacuous_invariants=0 vacuous_temporals=0
[REDUCE] partial-order: steps of different `id` correlation keys that commute are not interleaved in every order
  [WARN] Bound: World inputs were limited to 2 per key for `input Client: Pay -> PayActor`; raise `max_world_inputs_per_key` to explore longer input sequences.
```

Read `[PROPERTY]` together with its `verify` block. **Exhaustive finite** means BFS covered the whole modeled state space, not arbitrary inputs or unbounded executions. `[BOUNDS]` shows declared values and domain mode, `[LIMITS]` the effective settings (including defaults), and `[ASSUME]` each fair or optional world input, mailbox delivery and [scheduling fairness](/language/verification-and-enterprise#fairness). `--show-domains` adds the derived value domains.

Each `input` step represents a fresh envelope. With `max_world_inputs_per_key: 2`, a client can send the same `Ping(id="K")` twice, even before the first copy is delivered. Replay submits each copy with a distinct envelope ID. A retry with the **same** envelope ID is different: runtime deduplication still applies.

`[REDUCE]` names the state-space reductions applied. `[WARN]` carries domain notes, scope limits reached and coverage findings. A **vacuous** implication never exercised its trigger; check the inputs and bounds. A `max_states` cutoff is **inconclusive**, not a property violation. Raise the budget or simplify the model. A **violated** property has a counterexample; a check stopped before its verdict is not a pass.

Every run, including one that finds a counterexample, ends with the [assurance matrix](/verification/unbounded-proofs#assurance-matrix). It combines the bounded results with any induction results of the same run into one level per declared property, such as `bounded-exhaustive` or `unbounded (validated)`. For anything weaker than the strongest level it names the main gap and a fix. `--json` prints only the matrix.

| `--backend` | What runs after the BFS checker passes |
| :--- | :--- |
| `bfs` (default) | Nothing else. |
| `tlc` | TLA+ TLC on the emitted module, an exhaustive cross-check (see [External TLA+ and TLC verification](/verification/external-and-assurance#external-tla-and-tlc-verification-backend-tlc)). |
| `apalache` | Snowcat-typed TLA+ emission + bounded symbolic check via `apalache-mc check` when installed on `PATH` (see [Apalache](/verification/external-and-assurance#apalache-backend-apalache)). |
| `z3` | Decision interval proofs, the compositional domain check, and a decision-table SMT check with [bundled Z3](/verification/unbounded-proofs#solver). |
| `induction` | `aorg prove` (see [Unbounded proofs](/verification/unbounded-proofs)). |

### How the BFS checker explores

- **Same kernel as the runtime.** Every actor, timer, reminder, and resumed reentrant turn runs through `OrgStepKernel`, the same step kernel the .NET runtime uses. Each delivered payload is coerced to its declared field types with `OrgValueTypes.CoerceEnvelope` (for example, an `Int` emitted into a `Float` field arrives as a double). A payload that does not fit fails with `ContractViolation` `PAYLOAD_TYPE`.
- **Symbolic external inputs.** The checker supplies what the runtime normally gets from outside: judge cells, tool returns, extern results (within `ensures`), and decision outputs across the `tunable` range. A reentrant turn can park at a judge, tool, or extern call while other turns interleave, then rebase onto the latest state just like the runtime.
- **Deferred messages.** A false `stash_until` discards the draft and outbox but keeps pre-commit tool charges. The envelope counts toward `max_mailboxes` and waits until the same actor instance commits. Replay starts the handler again, so a tool called before the guard can incur another charge. Without a later commit, the message can wait forever.
- **Violations instead of rollbacks.** The checker turns off the kernel's live invariant rollback so it can report the bad state. An invariant that fails to evaluate (such as an overflow to ±∞) counts as violated. Contract violations and unsatisfiable `ensures` (`ENSURES_UNSATISFIED`) also fail the check.
- **Counterexamples.** Each trace step records a structured event (`VerificationStep.Event`). `--emit-test` works for invariants and legacy `eventually` goals (see [Replaying counterexamples on the runtime](/verification/model-checking#replaying-counterexamples-on-the-runtime)). For recurring response and precedence monitors, use `--trace-json` to get the witness, including the offending key or tuple and its trigger step. Runtime replay does not evaluate those monitors.
- **Liveness traces.** An eventuality fails either in a state with no fair step left, or on a prefix plus a repeating loop (`VerificationReport.LoopStartIndex`). The loop is weakly fair: every class enabled throughout the loop is also taken on it. A missed deadline or missing prerequisite needs only a finite prefix.
- **[Recurring progress and ordering](/language/verification-and-enterprise#recurring-progress-and-ordering).** BFS includes the oldest pending deadline per property/key and previously emitted prerequisite tuples in state identity, because the same world reached through different histories can behave differently. These product states count toward `max_states`, and both symmetry and partial-order reductions turn off. For each pending key, the checker looks for a permitted stop or a fair cycle that never clears **that key**, checking full enabled classes rather than only edges inside the cycle. Prefixes are shortest BFS paths; fair loops are not guaranteed to be minimal. TLC and Apalache reject these blocks rather than silently dropping claims. Z3 uses BFS for the bounded model and SMT only for decision tables.
- **Memory footprint.** The checker stores visited states as 128-bit fingerprints with parent pointers, then replays the path to build a trace.
- **Reductions.** Each reduction preserves exactness for the reported verdict, and `VerificationReport.Reductions` lists what ran:
  - *Symmetry*: if nothing in the spec distinguishes the `Id` values (no literal, bound, or derived domain names one, they share the same length, none are numeric, and no function builds strings from them), states that only rename `Id`s are explored once. Per-key delivery fairness disables this reduction because renaming keys would change the classes on a loop.
  - *Partial order*: for verify blocks without `temporal` or global invariants, where every actor shares one key field carried first on every message and copied by every emit, the checker can explore one key's steps alone when they commute with everything else (no agent, world input, or approval steps, pending-message count unchanged, no pending approval or remaining world input on that key, and no cycle closed). Preserves per-instance invariants, coverage, and vacuity. Skipped when symmetry applies.
  - Disable either reduction in `bounds` with `symmetry_reduction: false` or `partial_order_reduction: false`.

### Refining domains with the prover

Derived domains are exact for one value compared with constants ([`NumericPartition.tla`](https://github.com/danielgerlag/auto-org/blob/main/specs/tla/proofs/NumericPartition.tla)). Accumulated state, joint sums and offsets are approximations, so a `PASS` is only as good as the domains. TLC shares them, so agreeing with TLC cannot expose an omission. `aorg verify` flags such fields statically:

```aorg-output
  [WARN] Domain for 'msg:Withdraw.amount' flows through arithmetic (accumulation `balance = balance - w.amount`); its boundary representatives are approximate. Candidate values: `Withdraw.amount: {25, 50}` in `bounds`, or run `aorg verify --refine-domains` to search the exact boundaries with SMT.
```

`--refine-domains` (also on `aorg build`) uses the SMT encoding of `aorg prove`, which models every comparison and arithmetic step. It needs an SMT solver; without one it falls back to the static candidates.

1. **Harvest.** For each actor, it unrolls up to `--refine-depth` turns (default 2) from the initial state and asks for executions that put each numeric comparison in a handler, decision row, or per-actor invariant on its boundary (`l == r`), and one step off it (`± 1` for `Int`, `± 0.01` otherwise). It also collects payload and pre-state values from counterexamples to induction and witness traces. Only payload fields the comparison can depend on are kept, so the solver's arbitrary don't-care values are discarded. Comparisons with a `tunable` are skipped because BFS already cuts the field at each tunable value it tries.
2. **Plan.** Values found for a world or agent input field come first, then values of fields in the same domain class (for example a downstream message field the input flows into), then the static candidates. Values already in the domain are dropped, and each field is limited to 4 new values. Blocks with `auto_domains: false` are not refined.
3. **Re-check.** BFS runs again with the extra values merged in as `Msg.field` bounds. Other backends and `--emit-tla` check the same refined abstraction.

```aorg-output
[REFINE] harvested 6 value(s) with z3 (42 SMT queries, depth 2)
[REFINE] WalletSafety: added Deposit.amount={1073741724, 99, 1073741823, 50} Withdraw.amount={99, 1073741823, 1073741724, 50}
  [REFINE] Withdraw.amount=99: next to the boundary of `w.amount <= balance` (Wallet on w: Withdraw from Client, turn 1)
  ...
[MODEL]  WalletSafety (refined domains): FAIL (states=6947, transitions=12200, 75ms)
  [DOMAIN] WalletSafety: refined domains change the verdict PASS -> VIOLATION (EVAL_ERROR: ... Arithmetic operation resulted in an overflow.); the derived domains missed it. Added ...
```

Here two large deposits overflow the `Int` balance, a schedule the derived domains never tried. `[DOMAIN]` warnings report a changed verdict, a branch, handler or decision row that only the refined domains reach, and per-actor invariant comparisons that the refined domains put exactly on their boundary for the first time. A refined violation fails `aorg verify` with the usual counterexample. A refined run that exceeds `max_states` is reported as inconclusive and keeps the original verdict. Refinement only adds representatives, so it can turn a bounded `PASS` into a violation, never the reverse. Harvested values are hints, not evidence. To keep a value, copy the `Msg.field` bound into the `verify` block. Certificates record refined values in each block's `refinedBounds`, next to the `derivedDomains` they produced. If the refined domains exceed `max_states`, the certificate covers the derived domains instead and has no `refinedBounds`.

---

## Example: catching a stale-approval TOCTOU bug in 10 ms

When `MergeGateActor` in `examples/MiniSoftwareFactory/flawed-factory.aorg` forgets to reset `review_ok = false` on a new patch revision, `aorg verify` prints a 5-step counterexample trace (guards, state diffs and source lines omitted here):

```text
VIOLATION: [SafetyInvariant] HashIntegrityInProd
  Step 1: [World:IssueReporter] emit InboundIssue(task_id=T1) -> CoderAgent
  Step 2: [Agent:CoderAgent] nondet emit PatchSubmitted(task_id=T1, diff_hash=H1) -> MergeGateActor
  Step 3: [MergeGateActor[T1]] on PatchSubmitted [run_dotnet_tests=>Passed] (ci_hash=H1)
  Step 4: [Agent:AdversarialReviewerAgent] nondet emit ReviewVerdict(diff_hash=H2, approved=True) -> MergeGateActor
  Step 5: [MergeGateActor[T1]] merged=True with merged_hash=H1 != reviewed_hash=H2
```

---

## Reading a counterexample

Every counterexample step is mapped back to the `.aorg` source. For each step `aorg verify` prints the handler's file and line, the guards it evaluated (`require`, `stash_until`, `if`) with the concrete values that satisfied them, and the state diff:

```text
VIOLATION: [SafetyInvariant] ManagerOver100
  PayActor[T1] violates (p.paid && p.amount > 100) implies (Manager in p.approvals)  [p.paid=true, p.amount=250, p.approvals={}]  (demo.aorg:15)
  Step 1: [World:Customer] emit Pay(id=T1, amount=250) -> PayActor  (demo.aorg:14)
      + mailbox = Customer -> PayActor: Pay(id="T1", amount=250)
  Step 2: [PayActor[T1]] on Pay from Customer  (demo.aorg:6)
      ✓ require ev.amount <= 500  [ev.amount=250]  (demo.aorg:7)
      ~ PayActor[T1].amount: 0 -> 250
      ~ PayActor[T1].paid: false -> true
      - mailbox = Customer -> PayActor: Pay(id="T1", amount=250)
```

Read it bottom-up: the guard on line 7 is the one that let the bad payment through, so either tighten it or add the missing `assign` role task. A `✗ ... BLOCKED` guard explains steps that consumed a message without effect, which is often the cause of a `temporal` (liveness) violation. `if` guards print `→ ... (then)` or `↳ ... (else)`.

The guards come from the same kernel run as the verdict: the checker replays the reported path through `OrgStepKernel` and records each condition through the kernel's condition observer, so exploration itself pays nothing for them.

A liveness lasso (from the BFS checker or TLC) is marked where the loop starts and where it closes:

```text
  -- loop: steps 3-5 repeat forever --
  Step 3: ...
  Step 5: ...
  -- back to the state before step 3 --
```

- `--trace-json <file>` writes the same trace as JSON (`{ report, initialState, violation }`, where `report.counterexampleTrace[*]` carries `state`, `changes`, `guards`, `consumed`, `sent`, `node`, `location` and `event`, and `report.loopStartIndex` marks a lasso) for CI artifacts and tools.
- `aorg viz <spec.aorg>` on a failing spec opens a **Counterexample** tab that animates the trace on the organization graph. Each step lights up the acting node, animates the consumed and sent messages, and shows the guards and state diff. The violating actor turns red on the final step. A lasso is labelled "lasso: steps N–M repeat forever", with a loop marker on its first step and a "back to the state before step N" marker after its last.
- The VS Code extension (`aorg lsp`) model-checks every `verify` block when a file is opened or saved. The violated invariant gets an error squiggle with every step attached as related information. The guards that let the final step through get an information squiggle showing their values. The editor run is capped at 20,000 states; a larger space gets a warning to run `aorg verify`.

### TLC counterexamples

With `--backend tlc`, TLC's error trace is parsed and mapped to the same `.aorg`-level steps, with state diffs and source lines:

- `World_*`, `Actor_*_H*` (including resumed reentrant turns and timer/reminder ticks), `Agent_*` and `Human_Approval_*` actions become principals and actions; `Unhandled_<A>_Step` becomes `drop unhandled <Msg>`.
- `actor_*` variables and the `mailboxes` bag become structured state. Bag counts expand to one pending message per copy, routing keys (including `__singleton__`) are kept, and pending ticks become the `timers`/`reminders` globals.
- `Inv_X` becomes invariant `X`, and the property's declaration line is printed.
- A lasso closed by TLC's `Back to state N: <action>` line (TLC 2.19; older versions print it as a state header) is mapped to a real closing step from the last state back to state N, and `TlcCounterexample.LoopStartIndex` marks where the loop starts; `aorg verify --backend tlc` prints the same loop markers as for BFS traces. A stuttering witness ends with `stuttering: no further step is ever taken`.

TLC traces carry no guard values, because TLC does not report which guard was evaluated. Pass `--verbose` to also print TLC's raw output.

### Agent tool spend

The checker adds `agent_step_cost_usd` and the chosen tool spend at each emit. With `turns 3`, a $0.10 step and a $0.30 tool, the first emit can bring `correlation_cost` from zero to $0.10, $0.40 or $0.70. Two emits in that activation leave room for just one tool call in total. A voluntary escalation is a paid step too: it adds `agent_step_cost_usd`, counts toward `agent_steps`, and can follow priced tool calls on every remaining turn, because the agent may spend all its turns researching before it gives up. The model uses the declared `cost_usd` of tools with an allowed operation; it does not model separate tool-only transitions, provider batching or binding price overrides.

BFS requires tool prices representable to six decimal places. TLA+ requires every spend to be exactly representable in cents, even when the maximum alone would fit. If the spend search exceeds `max_states`, 10,000 distinct totals per agent or 1,000,000 attempts to extend those totals by one call, verification fails rather than sampling a subset.

### Budgets across requests

A `budget` caps each correlation, and the runtime starts a new correlation for every request that doesn't send `X-Correlation-Id`. The checker does the same: each world input starts its own correlation, and every message, role task, timer, reminder and suspended turn it causes stays in that correlation. Cost, tokens and agent steps are counted per correlation, so one request's spend never stops another request's agent, and `max_agent_steps` limits each correlation separately. Global invariants on `correlation_cost`, `correlation_tokens` and `agent_steps` are checked against the largest total of any one correlation, including one that ends on that step. The model assumes clients don't reuse a correlation id across requests. The TLA+ backend keeps the same per-correlation tallies, but it refuses global temporal properties (`eventually`, `always`) over them; check those with the BFS checker. Because every request gets its own `max_agent_steps`, a spec with several world inputs explores more agent activity than a single shared cap would; if the search grows too large, lower `max_agent_steps` or `max_world_inputs_per_key`.

### Replaying counterexamples on the runtime

`aorg verify <spec.aorg> --emit-test <dir>` turns invariant or legacy `eventually` counterexamples into regression tests. For every such failing verify block it writes:

- `<Org>_<Verify>.replay.json`: the violated property, the failure kind, the spec (its path relative to the JSON file, its SHA-256, and its source), and every trace step with its structured event (world input, actor turn and the pre-commit effect results it got, agent emit or escalation, timer or reminder tick, approval decision).
- `<Org>_<Verify>_CounterexampleTests.cs`: one xUnit test that replays the scenario and asserts the property holds. It fails while the bug reproduces and passes once the spec is fixed. Keep it next to the JSON file in a test project that references `AutoOrg.Cli`.

`aorg replay <scenario.replay.json>` runs the same replay from the terminal and prints a step log. It exits `1` when the violation reproduces and `2` when the replay can't decide.

The replay runs the spec on the real `OrgFabricEngine`, not the checker:

- A delivery scheduler hook (`OrgFabricEngine.OnEnvelopeScheduled`) holds outbound envelopes from actor outboxes, unstashed replays, approval grants, and agent emits so the replay delivers every world input, tick, approval, and internal message in the checker's exact trace order, in one correlation. An unhandled message raises an ACL deny on its own delivery step (matching the checker's `Dropped` outcome) without aborting the rest of the sender's outbox or cascade.
- Agents are scripted models behind the runtime's harness. Each activation calls its real `emit_*` tools with the recorded payloads, so key pinning, ACLs, and `turns` apply. The engine enforces the `verify` block's `max_agent_steps` bound via `MaxAgentStepsPerCorrelation` and projects `agent_step_tokens` / `agent_step_cost_usd` before authorizing each step, so step-cap and budget escalations fire at the same step as the checker without overcharging the correlation budget. Replay uses a shortest sequence of allowed calls that costs exactly the recorded amount. If none fits, it reports a divergence.
- Actor judges, pre-commit tools, and externs return the recorded values in kernel request order. Decision tunables recorded with the trace become the runtime's tunable overrides. Approvals are parked and resolved (approved, rejected, or escalated) at their exact trace step, the way `aorg-server` resolves a deferred decision. While a suspended reentrant turn waits on its pre-commit effect, the scheduler runs every trace step up to its resume. A resume event's `suspendedIndex` identifies which waiting turn to resume even when two inputs have identical payloads.
- Safety invariants are checked after every committed actor state and after every trace step. When the kernel's live invariant guard rolls back the violating turn, that counts as reproduced. Temporal properties are checked at the end of the replay; lasso (cycle) witnesses replay the loop for two iterations and verify the property remains false across both.

What it can't reproduce, and reports as a divergence or an inconclusive result:

- Checker shortcuts the runtime doesn't take. An agent that voluntarily escalates after emitting doesn't escalate on the runtime. Replay runs every input in one correlation, so when an agent step runs after another request has spent and the spec has a `budget` or the property is a global spend invariant (see [Budgets across requests](#budgets-across-requests)), it reports the counterexample as inconclusive. A turn that would break another actor-scoped invariant is rolled back by the kernel's live invariant guard, which stops the rest of that turn.
- `MailboxLimitExceeded`, `StateLimitExceeded`, and `Vacuity` are checker bounds, not runtime properties, so `--emit-test` skips them (and `ContractViolation` failures) and `aorg replay` reports them as inconclusive. So is a trace whose steps carry no structured event.

---

## Committed effect contracts

An invariant over actor fields cannot tell whether the actor recorded $40 but instructed a payment tool to send $250. An `effect` property checks each evaluated `irreversible` record at the point where the turn would commit. In [SimpleSupportDesk](https://github.com/danielgerlag/auto-org/blob/main/examples/SimpleSupportDesk/desk.aorg):

```aorg
verify SupportGuarantees {
  input Customer: CustomerTicket -> RefundGateActor
  effect PaymentApi.issue_refund from RefundGateActor {
    invariant RefundRequiresApproval: amount_usd > 100 implies approved_by(Manager)
    invariant RefundMatchesRecord:
      state.paid && amount_usd > 0 && amount_usd == state.refund_usd
    at_most_once OneRefundPerTicket by ticket_id
  }
}
```

Arguments are snapshots from `call`; `state` is the final candidate state after any reentrant rebase. A blocked or stashed turn commits no intent. The bounded checker reports a candidate violation as `EffectViolation` with a trace. In both runtimes `EFFECT_VIOLATION` rejects the entire turn, including other effects, field changes, envelope deduplication and history updates. The runtime enforces the union of declarations; each BFS scenario checks its own declarations against its own world inputs.

**Role-task authorization.** In an earlier turn, write `assign ApproveRefund(ticket_id, pending_usd) -> Manager for PaymentApi.issue_refund(ticket_id, pending_usd)`. The `for` clause binds the same digest as `on_hash effect_hash("PaymentApi.issue_refund", ticket_id, pending_usd)`. Use an `approval` or a `task` declaring `authorizes when <expr>`. Only a current response with matching role, actor key, prior assignment, satisfied authorization predicate, and recomputed operation/argument digest qualifies. Merely adding a role to state does not. The authorization is consumed on commit.

`effect_hash` uses SHA-256 of length-prefixed UTF-8 fields: `autoorg.effect.v1`, the qualified operation and all values in order, tagged `s:`, `i:` or `b:` (lowercase Booleans). Hosts must authenticate principals and deliver responses via the trusted role-task path; a digest is not a signature. Raw kernel envelopes are trusted host input. World, actor and agent emits cannot synthesize role-task responses for such specs.

**Scope.** Use a single stateful writer keyed by `Id` or `Str`. Operation parameters must be `Id`, `Str`, `Hash`, `Int` (32-bit) or `Bool`. Their declared names are in scope automatically. `approved_by` takes only the role and checks the entire instruction, including any parameter named like the actor key. `by` names an `Id` or `Str` parameter whose evaluated value must equal the instance key. This restriction makes one serialized actor transaction authoritative; there is no cross-writer or cross-partition index. `AORG030` rejects invalid references, duplicate names in the effect's scope and unsupported bindings.

**History.** The kernel checks same-turn duplicates and persists the per-instance ledger with actor state and outbox. Durable stores must preserve the optional `state.effect_ledger` string array across restarts and migrations. Legacy records without it start empty: reconcile pre-existing commitments before enabling a contract and do not mix old writers. A second envelope cannot create another intent for a spent key. This is **not** exactly-once external delivery. The outbox can retry the same record; adapters still need idempotency.

**Evidence.** `aorg verify --fail-on-vacuity` rejects unmatched operations and top-level implications whose antecedent never held. Counts describe explored commit edges, not unique real-world calls. Certificates record bounded `effect` results, `effectTriggers` and `unprotectedOperations` per scenario. An unprotected operation is a coverage gap, not a proof failure. A rule does not require a call to happen. TLC, Apalache, the decision-only Z3 backend and domain projection reject effect contracts. Use whole-org BFS for approval history.

## Spec mutation testing: do your invariants have teeth?

A passing proof only means something if the properties would fail for a wrong implementation. `aorg mutate` checks this by making small, plausible bugs in the spec's *implementation*: actor handler bodies and decision-table rows. `verify` blocks, bounds, and properties are never mutated. Each mutant goes through the same pipeline as `aorg verify`: static analysis, decision proofs, domain composition, and model checking.

```bash
aorg mutate examples/SimpleSupportDesk/desk.aorg
aorg mutate examples/SimpleSupportDesk/desk.aorg --operators change-tool-argument,duplicate-tool-call --json
aorg mutate my-org.aorg --operators drop-require,drop-assign-role-task --json
aorg verify my-org.aorg --mutate --allow-survivors   # tolerate survivors, not incomplete checks
```

**Actor state is not the committed effect.** In `SimpleSupportDesk`, replacing just `call PaymentApi.issue_refund(ticket_id, d.refund_usd)` with `call PaymentApi.issue_refund(ticket_id, 250)` survives `HighRefundRequiresManager` alone: the actor still records 40. The desk's `RefundRequiresApproval` effect contract rejects the actual instruction. Run `aorg mutate examples/SimpleSupportDesk/desk.aorg --operators change-tool-argument,duplicate-tool-call` to exercise both payment paths without invoking the service.

| Operator | Mutation |
| :--- | :--- |
| `drop-require`, `drop-stash-until` | Remove a guard. |
| `drop-assign-role-task`, `drop-emit`, `drop-escalate`, `drop-assign` | Remove a governance or effect statement. |
| `change-tool-argument` | Replace one argument of an `irreversible` call using its declared parameter type. Tries numeric upper bounds from the source field, parameter or type, small constants, alternate strings/IDs/hashes, booleans and declared enum values. |
| `duplicate-tool-call` | Queue the same irreversible call twice in one turn. Each call gets its own outbox idempotency key. |
| `drop-approval-requirement` | Remove one role from a multi-role request or `Set<Role>` decision result, or bypass an `in`/`subset_of` check against a declared role set. Use `drop-assign-role-task` to remove a whole request. |
| `change-approval-payload` | Change the `on_hash` value without changing the requested roles. |
| `stale-revision` | Bypass a freshness comparison between an incoming field and stored value (`==` becomes true, `!=` false). Matches integer pairs and hashes compared with hashes or strings, not field names. Inspect the site to confirm it represents a revision. |
| `change-recipient` | Redirect one `emit` target to a compatible actor (message, sender and key), a receiving agent, or `External`, without duplicating targets. |
| `reorder-actions` | Swap adjacent distinct outbox actions or move an action before the state write it reads. Never move a local binding or cross a branch. |
| `negate-if` | `if c` → `if !(c)`. |
| `relational-boundary` | `<` ↔ `<=`, `>` ↔ `>=`. |
| `relational-invert` | `<=` → `>=`, `<` → `>`, `==` ↔ `!=`. |
| `swap-logical` | `&&` ↔ `\|\|`. |
| `off-by-one` | Integer literal `n` → `n+1` and `n-1`. |

A mutant is **killed** only by an invariant, temporal or effect property violation (for example `by V.ManagerOver100`). It **survived** if the selected checks passed. The path might be unreachable within the bounds, the edit might be equivalent, or the properties might miss the behavior. Use the source location, before/after text and survivor hint to investigate. JSON `coverage` identifies the concern: `effect`, `approval-or-freshness`, `delivery` or `actor-state`. It is not a claim that a path ran.

For multi-domain specs, a domain checked in isolation sees more inputs than the whole org sends it, and summing the separate worst cases can exceed a global cap even if no execution reaches that total. So a domain failure or a summed-cost failure never kills a mutant on its own: `mutate` checks the whole spec for a counterexample. Without one, the result is **inconclusive**, not a kill or a survivor.

If `change-tool-argument` cannot generate a supported alternative for a parameter, the report lists the site under `unsupported` (`MutationReport.Unsupported`) with a source location and reason. These gaps make the run incomplete and unscored without adding fictitious mutants. Select `--operators duplicate-tool-call,reorder-actions` to check only call count and order.

For CI, require `complete: true` and inspect the individual `mutants` by `operator`, `status` and `location`. `totalMutants` counts generated mutants before `--max-mutants`. Invalid mutants, failed prerequisites, evaluation errors and state or mailbox limits do **not** count as kills. A failing baseline, empty selection, truncated run or inconclusive result means no score (`null` in JSON) and exit 1, even with `--allow-survivors`. Otherwise the score is the percentage killed, and survivors cause exit 1 unless `--allow-survivors` is set. The same results are available from `MutationTester.Run` via `MutationReport.Complete`, `Outcomes` and `Score`.

---

## Invariant discovery

```bash
aorg discover examples/SimpleSupportDesk/desk.aorg
aorg discover my-org.aorg --max-states 20000 --json
```

Discovery suggests properties the implementation already appears to enforce. For example, the desk yields a relationship between payment and resolution:

```aorg
invariant PaidImpliesResolved: forall g in RefundGateActor: g.paid implies g.resolved
```

Each `verify` block supplies its original input domains and `input` routes. Discovery observes the runtime kernel's reachable states without symmetry or partial-order reductions. It tries the induction engine's field comparisons, thresholds from constants and guarded implications. Every referenced field must vary; an implication must fire and its conclusion must also be false somewhere else. `Witnesses` counts observed actor snapshots satisfying the guard (all observed snapshots for unguarded declarations), not independent executions. If nothing changes, check the routes and bounds.

The search keeps up to 1,500 templates and submits up to 24 surviving candidates per actor together to the ordinary induction prover. Houdini checks the base and preservation cases, dropping failed hypotheses. Discovery excludes observed and symbolic violations. Read `Invariants[].Evidence` in `--json` as follows:

| Evidence | What was established |
|---|---|
| `Proved` | SMT induction succeeded, possibly jointly with other properties. `FuzzValidated` reports fragment coverage separately. |
| `Conditional` | The induction depends on an undischarged domain assumption. See `Detail` before relying on it. |
| `Bounded` | All original finite scenarios completed without a counterexample, but there is no unbounded proof. |
| `Suggested` | Observations only. At least one scenario failed or stopped early, and there is no proof. |

`Scenarios` includes states, domains, effective limits and failures. `EffectTriggers` counts triggered committed calls. `Monitors` reports bounded results separately: `TriggerCount` counts distinct keys for recurring responses and distinct matching tuples for precedence. Incomplete exploration omits counts rather than reporting zero. An unbounded proof of a suggested invariant does not prove a monitor.

For [ranked responses](/verification/unbounded-proofs#ranked-responses), `Rankings` reports the separate induction status using only the original declared invariants. A successful ranking is `Conditional` on reliable, weakly fair self-delivery per key. It neither replaces the finite monitor nor establishes a deadline. If the ranking cannot be proved, `Evidence` is null and `Induction` and `Detail` explain why.

`--max-states` caps each block at 10,000 states by default; a smaller declared limit wins. With no solver, `Diagnostics` explains why induction is unavailable. A successful command means the report was produced, **not** that the spec passed.

`EffectGaps` lists irreversible operations without contracts, uniqueness-only checks and possible approval-binding gaps. Discovery matches each call's argument expressions and required roles to the effect hash bound by `assign ... for` or an explicit `on_hash effect_hash(...)`. It treats `approved_by(A) || approved_by(B)` as alternatives, not a requirement for both roles. A conditional approval (`guard implies approval` or `!guard || approval`) can exempt an unmatched site only if SMT rules out its guard there. This is a syntactic hint, not a dataflow proof. Complex approval expressions, aliases and automatic paths without SMT may need manual review. Check actual committed arguments, final state and business-key uniqueness with `effect` declarations; a state invariant alone cannot establish them.

Discovery never edits the spec or issues a certificate. Review the business meaning, copy the desired declarations into a `verify` block and run `aorg verify` and `aorg prove` again. A subset can lose supporting lemmas, and new literals can change the derived domains.

