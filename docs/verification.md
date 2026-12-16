---
title: Formal Verification
description: How auto-org proves safety and liveness across LLM agents, judges, tunables, and actors.
---

# Formal verification

## How do you formally verify an LLM organization?

Instead of trying to model billions of floating-point neural weights, `auto-org` models every `agent` as a bounded demonic non-deterministic process, matching what the runtime lets it do:

- An `agent` activation may emit one or more messages from its declared `emits` routes, with any payload value from the derived domains, or escalate to `escalates_to` (which is also what the runtime does when an agent ends without emitting). Correlation `Id` fields that match a field of the inbound message are pinned to it, because the runtime rejects emits that change them (the `PinAgentCorrelationKeys` / `pin_agent_correlation_keys` runtime option, on by default; model the opt-out with `AgentKeyPinning: {false}`). Before its final emit, an activation may also spend up to `max_turns - 1` calls on its priced tools.
- A `judge` may return any symbolic threshold-interval cell: every threshold its outputs reach (directly, through locals, or through `decide` parameters) splits the probability range, every `choice` option and `confidence` region is tried, and `status` may be `Ok` or `Uncertain`, which every runtime judge driver returns on provider errors.
- A human `role` may `approve`, `reject`, or hit its `sla` `on_timeout`.

If a safety `invariant` holds under this exploration, no prompt injection, jailbreak, hallucination, or model upgrade within the agent's declared capabilities can violate it **within the verified scope**: the derived value domains plus the count bounds (`MaxAgentSteps`, `MaxWorldInputsPerKey`, `MaxAgentEmitsPerActivation`, `MaxMailboxes`, keys in `Id`). Enforcement lives in deterministic actor topology and `OrgFabric` gates, not in prompt wording. [`aorg prove`](#unbounded-proofs-aorg-prove) removes the scope for per-actor invariants.

### What a PASS does and doesn't mean

- Value domains are auto-derived from the constants your spec compares against, so `bounds` can't hide a boundary (for example `amount_usd: {25, 500}` no longer skips the `(50, 100]` region). See [Bounds and auto-derived domains](/language/verification-and-enterprise#bounds-and-auto-derived-domains). Arithmetic on derived values (sums, differences) is tracked approximately and reported as a warning. `AutoDomains: {false}` turns derivation off; the result then only holds for the listed values, and `aorg verify` says so.
- The result is bounded: longer input sequences, more agent steps, or more keys than the declared scope aren't explored. Scope limits that actually cut exploration short are printed as `Bound:` warnings.
- Actors keyed by a non-`Id` field (for example `keyed_by(name: Str)`) instantiate one actor per value in that field's derived domain, so invariants across instances and global invariants such as `correlation_cost` hold only for that many keys. Use `Keys_<Actor>: { ... }` in `bounds` to set an explicit key universe for a non-`Id` keyed actor (just like `Id: { ... }` for `Id`-keyed actors). The key count used per actor is reported in `[COVER]`, `--show-domains`, and the proof certificate's `bounds[].actorKeyCounts`.
- A property can pass vacuously. `aorg verify` warns about unexercised handlers, branches, decision rows and invariant antecedents or domains. It also warns when `eventually` already holds at initialization: the formula passes, but no transition was needed. Use `--fail-on-vacuity` in CI. `--show-domains` prints the derived value domains and per-actor key counts.
- The built-in BFS checker and the TLA+ emitter share the same domains, agent model, bound defaults, message routing (the runtime's `keyed_by` rule) and [fairness classes](/language/verification-and-enterprise#fairness), but only the BFS checker produces the coverage report.

The model provider is not part of the proof. `contract_sha256` and `law_sha256` hash the `.aorg` spec (including the tier *name* an agent declares). `provider`, `deployment`, region, and judge `mode` live in `bindings/aorg.<env>.toml`. Switching a tier from Foundry to Bedrock does not change the sealed bundle and does not require a new attestation. Bedrock's `constrained_token` judge returns values inside the domain the checker already quantifies over: noul `0` or `1`, one declared choice, or one score index.

---

## Four verification layers

| Layer | Engine | What it proves |
| :--- | :--- | :--- |
| 1. Static and taint analysis | `AutoOrg.Core.StaticAnalyzer` | Policy tool firewalls (`AORG001`), `Restricted` memory non-interference (`AORG003`), two-phase irreversible return bans (`AORG012`), and tool op arity checks (`AORG013`/`AORG014`). |
| 2. Continuous `tunable` and SMT proofs | `DecisionIntervalProver` (C#) and Z3 SMT (`--backend z3`, `autoorg.z3_verifier`) | Universal completeness and mutual exclusion of decision tables across every real value inside `tunable(default, min..max)`. |
| 3. Bounded state-space model checking (`aorg verify`) | `AutoOrg.Verify.OrgModelChecker` (BFS) and `TlaEmitter` (`.tla` + `.cfg`, checked by TLC) | Safety (`invariant`), progress (`temporal`), race conditions, TOCTOU stale-approval slips, and causal `stash_until` ordering **within the verified scope**, with minimal step-by-step counterexample traces and a coverage and vacuity report. |
| 4. Unbounded inductive proofs (`aorg prove`) | `AutoOrg.Verify.Induction.InductiveInvariantProver` + an SMT solver | Per-actor `invariant`s for **all keys, all payload values and all interleavings** (no `bounds`), assume/guarantee message contracts between domains, counterexamples to induction with solver-checked strengthening lemmas, and real-bug traces from the initial state. |

---

## Bounded model checking (`aorg verify`)

`aorg verify <spec.aorg>` runs layers 1–3 on every `verify` block, then the extra engine named by `--backend`:

```text
[MODEL]  PayProof: PASS (states=10, transitions=14, 3ms)
[COVER]  handlers=2/2 branches=2/2 decision_rows=3/3 vacuous_invariants=0 vacuous_temporals=0
[REDUCE] partial-order: steps of different `id` correlation keys that commute are not interleaved in every order
  [WARN] Bound: World inputs were limited to 2 per key for `world_emit Client : Pay -> PayActor`; raise `MaxWorldInputsPerKey` to explore longer input sequences.
```

Read `[PROPERTY]` together with its `verify` block. **Exhaustive finite** means BFS covered the whole modeled state space, not arbitrary inputs or unbounded executions. `[BOUNDS]` shows declared values and domain mode, `[LIMITS]` the effective settings (including defaults), and `[ASSUME]` the modeled world inputs and liveness fairness. `--show-domains` adds the derived value domains.

`[REDUCE]` names the state-space reductions applied. `[WARN]` carries domain notes, scope limits reached and coverage findings. A **vacuous** implication never exercised its trigger; check the inputs and bounds. A `MaxStates` cutoff is **inconclusive**, not a property violation. Raise the budget or simplify the model. A **violated** property has a counterexample; a check stopped before its verdict is not a pass.

| `--backend` | What runs after the BFS checker passes |
| :--- | :--- |
| `bfs` (default) | Nothing else. |
| `tlc` | TLA+ TLC on the emitted module, an exhaustive cross-check (see [External TLA+ and TLC verification](#external-tla-and-tlc-verification-backend-tlc)). |
| `apalache` | Snowcat-typed TLA+ emission + bounded symbolic check via `apalache-mc check` when installed on `PATH` (see [Apalache](#apalache-backend-apalache)). |
| `z3` | Decision interval proofs, the compositional domain check, and an external Z3 check of decision tables when Python `z3-solver` is installed. |
| `induction` | `aorg prove` (see [Unbounded proofs](#unbounded-proofs-aorg-prove)). |

### How the BFS checker explores

- **One semantics.** Every actor, timer, reminder and resumed reentrant turn runs through `OrgStepKernel`, the same step kernel the .NET runtime uses. Each delivered payload is first restored to its declared field types exactly as runtime dispatch does (`OrgValueTypes.CoerceEnvelope`, so an `Int` emitted into a `Float` field arrives as a double); a payload those types can't hold fails with `ContractViolation` `PAYLOAD_TYPE`. The checker only supplies what the runtime gets from the outside world: each judge cell, tool return, extern result (within its `ensures`) and decision output across the `tunable` envelope. A reentrant turn may also park at a judge, tool or extern call while other turns interleave, then rebase onto the latest state, exactly like the runtime. The kernel's live invariant rollback is switched off so the violating state is reported instead. An invariant that cannot be evaluated on a state (for example one whose operand overflowed to ±∞) counts as violated, as in the kernel's live check. A turn the kernel rejects as a contract violation (for example an evaluation error) fails with `ContractViolation`, and so does a turn for which no extern result the checker tries satisfies `ensures` (`ENSURES_UNSATISFIED`).
- **Counterexamples.** Each trace step carries a structured event (`VerificationStep.Event`). `--emit-test` supports invariants and legacy `eventually` goals (see [Replaying counterexamples on the runtime](#replaying-counterexamples-on-the-runtime)). For recurring response and precedence, use `--trace-json` for the BFS witness, including the offending key or tuple and trigger or emission step. Runtime replay does not evaluate these monitors.
- **Liveness traces.** An eventuality can fail in a state where nothing fair is left to do, or on a prefix plus a loop (`VerificationReport.LoopStartIndex`). The loop is weakly fair: every class enabled throughout it is also taken on it. A missed deadline or missing prerequisite needs only a finite prefix.
- **[Recurring progress and ordering](/language/verification-and-enterprise#recurring-progress-and-ordering).** BFS includes the oldest pending deadline per property/key and previously emitted prerequisite tuples in state identity. The same world reached via different histories can have different futures. These product states count against `MaxStates`; both symmetry and partial-order reduction are disabled. For each pending key, the checker looks for a permitted stop or a fair cycle that never clears **that key**, using the full enabled classes, not just edges inside the cycle. Prefixes to individual states are shortest BFS paths; a fair loop is not necessarily the shortest possible walk. TLC and Apalache reject these blocks instead of dropping claims. Z3 still uses BFS for the bounded model and SMT only for decision tables.
- **Fingerprints and parent pointers.** Visited states are stored as 128-bit fingerprints with a parent pointer; traces are rebuilt by re-running the path.
- **Reductions.** Each reduction keeps the result exhaustive for the reported verdict, and `VerificationReport.Reductions` lists the ones applied:
  - *Symmetry*: when nothing in the spec can tell the `Id` values apart (no literal, bound or derived domain names one of them, they have the same length and aren't numeric, and no function builds new strings from them), states that differ only by renaming them are explored once. It applies to invariants, temporals and coverage.
  - *Partial order*: for verify blocks without `temporal` or global invariants, whose actors all share one `keyed_by` field that every message carries first and every emit copies, a state may explore just one key's steps when they commute with everything else (no agent, world input or approval steps, the pending-message count is unchanged, that key has no pending approval or remaining world input, and nothing closes a cycle). Per-instance invariants, coverage and vacuity are preserved. It's skipped when symmetry applies.
  - Turn either off with `SymmetryReduction: {false}` or `PartialOrderReduction: {false}` in `bounds`.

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

Read it bottom-up: the guard on line 7 is the one that let the bad payment through, so either tighten it or add the missing `request_approval`. A `✗ ... BLOCKED` guard explains steps that consumed a message without effect, which is often the cause of a `temporal` (liveness) violation. `if` guards print `→ ... (then)` or `↳ ... (else)`.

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

- `World_*`, `Actor_*_H*` (including resumed reentrant turns and timer/reminder ticks), `Agent_*` and `Human_Approval_*` actions become principals and actions; `Actor_<A>_Drop_Step` becomes `drop unhandled <Msg>`.
- `actor_*` variables and the `mailboxes` bag become structured state. Bag counts expand to one pending message per copy, routing keys (including `__singleton__`) are kept, and pending ticks become the `timers`/`reminders` globals.
- `Inv_X` becomes invariant `X`, and the property's declaration line is printed.
- A lasso closed by TLC's `Back to state N: <action>` line (TLC 2.19; older versions print it as a state header) is mapped to a real closing step from the last state back to state N, and `TlcCounterexample.LoopStartIndex` marks where the loop starts; `aorg verify --backend tlc` prints the same loop markers as for BFS traces. A stuttering witness ends with `stuttering: no further step is ever taken`.

TLC traces carry no guard values, because TLC does not report which guard was evaluated. Pass `--verbose` to also print TLC's raw output.

### Replaying counterexamples on the runtime

`aorg verify <spec.aorg> --emit-test <dir>` turns invariant or legacy `eventually` counterexamples into regression tests. For every such failing verify block it writes:

- `<Org>_<Verify>.replay.json`: the violated property, the failure kind, the spec (its path relative to the JSON file, its SHA-256, and its source), and every trace step with its structured event (world input, actor turn and the pre-commit effect results it got, agent emit or escalation, timer or reminder tick, approval decision).
- `<Org>_<Verify>_CounterexampleTests.cs`: one xUnit test that replays the scenario and asserts the property holds. It fails while the bug reproduces and passes once the spec is fixed. Keep it next to the JSON file in a test project that references `AutoOrg.Cli`.

`aorg replay <scenario.replay.json>` runs the same replay from the terminal and prints a step log. It exits `1` when the violation reproduces and `2` when the replay can't decide.

The replay runs the spec on the real `OrgFabricEngine`, not the checker:

- A delivery scheduler hook (`OrgFabricEngine.OnEnvelopeScheduled`) holds outbound envelopes from actor outboxes, unstashed replays, approval grants, and agent emits so the replay delivers every world input, tick, approval, and internal message in the checker's exact trace order, in one correlation. An unhandled message raises an ACL deny on its own delivery step (matching the checker's `Dropped` outcome) without aborting the rest of the sender's outbox or cascade.
- Agents are scripted models behind the runtime's harness. Each activation calls its real `emit_*` tools with the recorded payloads, so key pinning, ACLs, and `max_turns` apply. The engine enforces the `verify` block's `MaxAgentSteps` bound via `MaxAgentStepsPerCorrelation` and projects `AgentStepTokens` / `AgentStepCostUsd` before authorizing each step, so step-cap and budget escalations fire at the same step as the checker without overcharging the correlation budget. Tool spend is replayed as calls to the agent's most expensive priced tool.
- Actor judges, pre-commit tools, and externs return the recorded values in kernel request order. Decision tunables recorded with the trace become the runtime's tunable overrides. Approvals are parked and resolved (approved, rejected, or escalated) at their exact trace step, the way `aorg-server` resolves a deferred decision. While a suspended reentrant turn waits on its pre-commit effect, the scheduler runs every trace step up to its resume.
- Safety invariants are checked after every committed actor state and after every trace step. When the kernel's live invariant guard rolls back the violating turn, that counts as reproduced. Temporal properties are checked at the end of the replay; lasso (cycle) witnesses replay the loop for two iterations and verify the property remains false across both.

What it can't reproduce, and reports as a divergence or an inconclusive result:

- Checker shortcuts the runtime doesn't take. An agent that voluntarily escalates after emitting doesn't escalate on the runtime. A turn that would break another actor-scoped invariant is rolled back by the kernel's live invariant guard, which stops the rest of that turn.
- `MailboxLimitExceeded`, `StateLimitExceeded`, and `Vacuity` are checker bounds, not runtime properties, so `--emit-test` skips them (and `ContractViolation` failures) and `aorg replay` reports them as inconclusive. So is a trace whose steps carry no structured event.

---

## Committed effect contracts

An invariant over actor fields cannot tell whether the actor recorded $40 but instructed a payment tool to send $250. An `effect` property checks each evaluated `external_irreversible` record at the point where the turn would commit. In [SimpleSupportDesk](https://github.com/danielgerlag/auto-org/blob/main/examples/SimpleSupportDesk/desk.aorg):

```aorg
verify SupportGuarantees {
  world_emit Customer : CustomerTicket -> RefundGateActor
  effect RefundRequiresApproval:
    always on PaymentApi.issue_refund(ticket_id, amount_usd) from RefundGateActor:
      amount_usd > 100 implies approved_by(Manager, ticket_id, amount_usd)
  effect RefundMatchesRecord:
    always on PaymentApi.issue_refund(ticket_id, amount_usd) from RefundGateActor:
      state.paid && amount_usd > 0 && amount_usd == state.refund_usd
  effect OneRefundPerTicket:
    at_most_once on PaymentApi.issue_refund(ticket_id, amount_usd) from RefundGateActor by ticket_id
}
```

Arguments are snapshots from `call`; `state` is the final candidate state after any reentrant rebase. A blocked or stashed turn commits no intent. The bounded checker reports a candidate violation as `EffectViolation` with a trace. In both runtimes `EFFECT_VIOLATION` rejects the entire turn, including other effects, field changes, envelope deduplication and history updates. The runtime enforces the union of declarations; each BFS scenario checks its own declarations against its own world inputs.

**Approval.** Request `request_approval {Manager} on_hash effect_hash("PaymentApi.issue_refund", ticket_id, pending_usd)` in an earlier turn. Only a current `ApprovalGranted` from the named role, with matching role, actor key, prior request and recomputed operation/argument digest, qualifies. Merely adding a role to state does not. The grant is consumed on commit. `effect_hash` uses SHA-256 of length-prefixed UTF-8 fields: `autoorg.effect.v1`, the qualified operation and all values in order, tagged `s:`, `i:` or `b:` (lowercase Booleans). Hosts must authenticate principals and deliver grants via the trusted approval path; a digest is not a signature. Raw kernel envelopes are trusted host input. World, actor and agent emits cannot synthesize grants for such specs.

**Scope.** Use a single stateful writer keyed by `Id` or `Str`. The operation parameters must be `Id`, `Str`, `Hash`, `Int` (32-bit) or `Bool`, named in declaration order. `approved_by` takes the role and every parameter, including one named like the actor key. `by` names an `Id` or `Str` parameter whose evaluated value must equal the instance key. This restriction makes one serialized actor transaction authoritative; there is no cross-writer or cross-partition index. `AORG030` rejects invalid references, duplicate names in the effect's scope and unsupported bindings.

**History.** The kernel checks same-turn duplicates and persists the per-instance ledger with actor state and outbox. Durable stores must preserve the optional `state.effect_ledger` string array across restarts and migrations. Legacy records without it start empty: reconcile pre-existing commitments before enabling a contract and do not mix old writers. A second envelope cannot create another intent for a spent key. This is **not** exactly-once external delivery. The outbox can retry the same record; adapters still need idempotency.

**Evidence.** `aorg verify --fail-on-vacuity` rejects unmatched operations and top-level implications whose antecedent never held. Counts describe explored commit edges, not unique real-world calls. Certificates record bounded `effect` results, `effectTriggers` and `unprotectedOperations` per scenario. An unprotected operation is a coverage gap, not a proof failure. A rule does not require a call to happen. TLC, Apalache, the decision-only Z3 backend and domain projection reject effect contracts. Use whole-org BFS for approval history.

## Spec mutation testing: do your invariants have teeth?

A passing proof only means something if the properties would fail for a wrong implementation. `aorg mutate` checks this by making small, plausible bugs in the spec's *implementation*: actor handler bodies and decision-table rows. `verify` blocks, bounds, and properties are never mutated. Each mutant goes through the same pipeline as `aorg verify`: static analysis, decision proofs, domain composition, and model checking.

```bash
aorg mutate examples/SimpleSupportDesk/desk.aorg
aorg mutate examples/SimpleSupportDesk/desk.aorg --operators change-tool-argument,duplicate-tool-call --json
aorg mutate my-org.aorg --operators drop-require,drop-request-approval --json
aorg verify my-org.aorg --mutate --allow-survivors   # tolerate survivors, not incomplete checks
```

**Actor state is not the committed effect.** In `SimpleSupportDesk`, replacing just `call PaymentApi.issue_refund(ticket_id, d.refund_usd)` with `call PaymentApi.issue_refund(ticket_id, 250)` survives `HighRefundRequiresManager` alone: the actor still records 40. The desk's `RefundRequiresApproval` effect contract rejects the actual instruction. Run `aorg mutate examples/SimpleSupportDesk/desk.aorg --operators change-tool-argument,duplicate-tool-call` to exercise both payment paths without invoking the service.

| Operator | Mutation |
| :--- | :--- |
| `drop-require`, `drop-stash-until` | Remove a guard. |
| `drop-request-approval`, `drop-emit`, `drop-escalate`, `drop-assign` | Remove a governance or effect statement. |
| `change-tool-argument` | Replace one argument of an `external_irreversible` call using its declared parameter type. Tries numeric upper bounds from the source field, parameter or type, small constants, alternate strings/IDs/hashes, booleans and declared enum values. |
| `duplicate-tool-call` | Queue the same irreversible call twice in one turn. Each call gets its own outbox idempotency key. |
| `drop-approval-requirement` | Remove one role from a multi-role request or `Set<Role>` decision result, or bypass an `in`/`subset_of` check against a declared role set. Use `drop-request-approval` to remove a whole request. |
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

For multi-domain specs, summing the separate worst cases can exceed a global cap even if no execution reaches that total. When the domains pass individually but the sum exceeds the cap, `mutate` checks the whole spec for a counterexample. Without one, the result is **inconclusive**, not a kill or a survivor.

Legacy `ops: [...]` declarations support duplication and reordering. They do not declare parameter types. If `change-tool-argument` is selected and such a call passes arguments, the report lists the site under `unsupported` (`MutationReport.Unsupported`) with a source location and reason. The same applies to typed parameters without a supported alternative. These gaps make the run incomplete and unscored without adding fictitious mutants. Declare a typed `op` signature to enable argument changes, or select `--operators duplicate-tool-call,reorder-actions` to check only call count and order.

For CI, require `complete: true` and inspect the individual `mutants` by `operator`, `status` and `location`. `totalMutants` counts generated mutants before `--max-mutants`. Invalid mutants, failed prerequisites, evaluation errors and state or mailbox limits do **not** count as kills. A failing baseline, empty selection, truncated run or inconclusive result means no score (`null` in JSON) and exit 1, even with `--allow-survivors`. Otherwise the score is the percentage killed, and survivors cause exit 1 unless `--allow-survivors` is set. The same results are available from `MutationTester.Run` via `MutationReport.Complete`, `Outcomes` and `Score`.

---

## Invariant discovery

```bash
aorg discover examples/SimpleSupportDesk/desk.aorg
aorg discover my-org.aorg --max-states 20000 --json
```

Discovery suggests properties the implementation already appears to enforce. For example, the desk yields a relationship between payment and resolution:

```aorg
invariant PaidImpliesResolved: always forall g in RefundGateActor: g.paid implies g.resolved
```

Each `verify` block supplies its original input domains and `world_emit` routes. Discovery observes the runtime kernel's reachable states without symmetry or partial-order reductions. It tries the induction engine's field comparisons, thresholds from constants and guarded implications. Every referenced field must vary; an implication must fire and its conclusion must also be false somewhere else. `Witnesses` counts observed actor snapshots satisfying the guard (all observed snapshots for unguarded declarations), not independent executions. If nothing changes, check the routes and bounds.

The search keeps up to 1,500 templates and submits up to 24 surviving candidates per actor together to the ordinary induction prover. Houdini checks the base and preservation cases, dropping failed hypotheses. Discovery excludes observed and symbolic violations. Read `Invariants[].Evidence` in `--json` as follows:

| Evidence | What was established |
|---|---|
| `Proved` | SMT induction succeeded, possibly jointly with other properties. `FuzzValidated` reports fragment coverage separately. |
| `Conditional` | The induction depends on an undischarged domain assumption. See `Detail` before relying on it. |
| `Bounded` | All original finite scenarios completed without a counterexample, but there is no unbounded proof. |
| `Suggested` | Observations only. At least one scenario failed or stopped early, and there is no proof. |

`Scenarios` includes states, domains, effective limits and failures. `EffectTriggers` counts triggered committed calls. `Monitors` reports bounded results separately: `TriggerCount` counts distinct keys for recurring responses and distinct matching tuples for precedence. Incomplete exploration omits counts rather than reporting zero. An unbounded proof of a suggested invariant does not prove a monitor.

For [ranked responses](#ranked-responses), `Rankings` reports the separate induction status using only the original declared invariants. A successful ranking is `Conditional` on reliable, weakly fair self-delivery per key. It neither replaces the finite monitor nor establishes a deadline. If the ranking cannot be proved, `Evidence` is null and `Induction` and `Detail` explain why.

`--max-states` caps each block at 10,000 states by default; a smaller declared limit wins. With no solver, `Diagnostics` explains why induction is unavailable. A successful command means the report was produced, **not** that the spec passed.

`EffectGaps` lists irreversible operations without contracts, uniqueness-only checks and possible approval-binding gaps. Discovery matches each call's argument expressions and required roles to `effect_hash` requests. It treats `approved_by(A, ...) || approved_by(B, ...)` as alternatives, not a requirement for both roles. A conditional approval (`guard implies approval` or `!guard || approval`) can exempt an unmatched site only if SMT rules out its guard there. This is a syntactic hint, not a dataflow proof. Complex approval expressions, aliases and automatic paths without SMT may need manual review. Check actual committed arguments, final state and business-key uniqueness with `effect` declarations; a state invariant alone cannot establish them.

Discovery never edits the spec or issues a certificate. Review the business meaning, copy the desired declarations into a `verify` block and run `aorg verify` and `aorg prove` again. A subset can lose supporting lemmas, and new literals can change the derived domains.

## Unbounded proofs (`aorg prove`)

Layer 3 is exhaustive but bounded: `bounds { amount: {40, 250} }` checks those amounts plus the derived boundary values, for the declared number of keys and inputs. `aorg prove` removes the bounds for supported obligations.

```bash
aorg prove examples/SimpleSupportDesk/desk.aorg
aorg verify examples/EnterpriseOrderFlow/order-flow.aorg --backend induction   # bounded checks, then unbounded proofs
```

```text
[PROVE]  SimpleSupportDesk — unbounded proofs (solver: z3 (/usr/local/bin/z3))
[INDUCT] RefundGateActor.HighRefundRequiresManager: PROVED (outside the fuzz-validated fragment; does not count toward strict_formal) ...
  Declarations: SupportGuarantees.HighRefundRequiresManager
[EFFECT] SupportGuarantees.RefundRequiresApproval: UNSUPPORTED approved_by requires the committed approval ledger; use bounded model checking.
[EFFECT] SupportGuarantees.RefundMatchesRecord: PROVED (outside the fuzz-validated fragment; does not count toward strict_formal) ...
[EFFECT] SupportGuarantees.OneRefundPerTicket: PROVED (outside the fuzz-validated fragment; does not count toward strict_formal) ...
FAIL: 3/4 obligation(s) proven unboundedly; 0 fuzz-validated; 1 property(ies) bounded-only ...
```

This example exits nonzero: the approval rule has a bounded proof, not an unbounded one. The symbolic checker retains each call's path and argument values through handler completion. For `at_most_once` it requires a non-reentrant writer, checks the actual key and same-turn exclusion, and proves a Boolean field permanently marks a spent instance across every handler. Unsupported or inconclusive obligations do not count as proof. Effect induction is outside the differential fuzzer's allow-list and cannot rescue a vacuous bounded certificate.

Options: `--depth N` (real-bug search depth, default 3), `--no-strengthen`, `--propose-cmd "<cmd>"`, `--timeout-ms N` (default 30000) and `--json`.

`prove --json` retains the obligation status, details and `Covers` declarations. `FuzzValidated` is true or false for proved obligations and null otherwise. `OutsideFragmentReasons` lists structural exclusions when the solver ran. Fragment membership describes the independent differential tests of the prover, not a score or a claim that this particular spec was fuzzed.

### How it works

Every keyed actor instance processes one turn at a time, so a state predicate `Inv` over one instance (`invariant N: always forall g in Actor: ...`) holds in every reachable state if

1. it holds in the initial state (field defaults), and
2. for every handler, `Inv(s) ∧ handler(s, msg) ⇒ Inv(s')`.

Step 2 ranges over values of the declared field types. Defaults are not coerced at runtime, so a default outside its type (for example `n: Int = 1.5`, which starts as a double) makes the actor's obligations `UNSUPPORTED`; a whole-number default in a `Float`/`Double` field (`total: Float = 0`) is fine.

Step 2 is checked by an SMT solver over a symbolic pre-state and a symbolic message. The encoding is generic — it is compiled from the handler bodies (`require`, assignments, `if`, `emit`, `decide`, `judge`, `call`, `extern`, `request_approval`, `escalate`, timers) and contains nothing specific to any example. It over-approximates runtime behaviour:

| Construct | Unbounded model |
| :--- | :--- |
| Message payloads (agents, external senders, other actors) | Every field may hold **any** value of its type — agents are demonic. |
| `ApprovalGranted` from roles | `role` is one of the allowed roles and the key field is the actor key (the runtime materializes signed approvals this way). |
| `judge` | Every value is unconstrained (drivers do not validate model output): `status` and each `choice.value` are any string; each `noul`, `confidence` and `score` is any double. |
| `extern fn` | Any result satisfying `ensures` (a failed `ensures` rolls the turn back). |
| `call Tool.op` | Any result. |
| `tunable(default, min..max)` inside decisions | The default or any value in `[min, max]` (proofs hold for every tuning `aorg learn` may apply). |
| `decision ... by utility` | The score is any double (or `-1` when a hard constraint fails); exact IEEE multiplication and division would make queries intractable. |
| `decision ... by table(first)` without a `when true` row | A run where no row matches yields `null`, which is not modelled: such runs are treated as potential violations, so nothing is claimed about them. |
| `require` / `stash_until` / evaluation errors | Rolled-back turns leave the state unchanged, so only committed turns are checked. |
| `reentrant` actors/handlers | The turn is split at every suspension point (`judge`, `extern`, pre-commit `call`) and resumed on an **arbitrary invariant-satisfying state** with the turn's pending writes re-applied, exactly like the kernel's rebase. |

Numbers follow the runtime's types exactly: `Int` values are 32-bit two's-complement bit-vectors (both runtimes reject a message whose declared `Int` field holds anything other than a 32-bit integer when it enters the org, with `OrgValueTypeException` in .NET and `OrgValueTypeError` in Python; `int + int` is checked, and an overflow rolls the turn back; only subexpressions the runtime actually evaluates count, so `||`, `&&`, `implies` and decision rows short-circuit as at runtime), `Float`, `Double` and `Decimal` (all decoded to doubles), judge and tunable values are IEEE-754 doubles with round-to-nearest-even arithmetic, and mixed arithmetic happens in doubles; numeric `==` uses the runtime's `1e-9` tolerance. Arithmetic may overflow to ±∞, but using ±∞ or NaN as a numeric operand is an evaluation error, as is using a bool, set or non-numeric string as a number (string literals parse exactly as the runtime parses them; other strings may or may not parse). Strings are compared only for equality (string contents produced by other functions are arbitrary). `Int64`, nullable and `List<...>` values are not modelled: obligations that read them are `UNSUPPORTED`.

Trust assumptions, stated explicitly:

- Message fields carry values of their declared types (`Int` fields hold 32-bit integers). The runtimes decode message and state values by declared type (sets arrive as sets, whole-number `Float`s as doubles), coerce messages emitted to `External` as well as actor-to-actor deliveries, and coerce agent emits to the declared schema.
- Judge drivers return every declared question (values are unconstrained). Both runtimes coerce and range-check `extern fn` and pre-commit `call Tool.op` return values against their declared return type; an out-of-range or non-integer result for a declared `Int` fails the turn as a `RETURN_TYPE_VIOLATION` contract violation.

Some inputs are handled conservatively instead of trusted:

- Actor `emit`s are type-checked against the message declaration. If any actor emits a message with a missing argument or a mismatched field type, its guarantees are `UNSUPPORTED` and every handler of that message is untrusted.
- Proofs that read a `Set<...>` message field are `UNSUPPORTED`. The runtimes now deliver these fields as sets, but the prover hasn't been relaxed to rely on that.
- `ApprovalGranted` from a role carries only the key field, `role` and `payload_hash`; other declared fields are `UNSUPPORTED`, and if an actor or agent shares a role's name, no approval constraints are assumed.
- `-x` on a `Float` equal to `-2147483648` may yield either sign, as if the value had arrived as an `int`. The runtimes now deliver whole-number Floats as doubles, so this only costs precision.
- A predicate whose evaluation fails (overflow, a non-finite or non-numeric operand) does not hold.
- `migrate` blocks are not checked against invariants.

Everything else is an over-approximation of the runtime: turns that the runtime rolls back (failed `require`/`stash_until`/`ensures`, evaluation errors) leave the state unchanged and are pruned or replaced by unconstrained values. `AORG_SMT_LOG=<file>` records the raw interactive SMT-LIB2 session for debugging. For standalone problems with expected results, see [Checking SMT artifacts](#checking-smt-artifacts).

### Counterexamples to induction, strengthening, and real bugs

An invariant can be true but not inductive. `aorg prove` then prints a **counterexample to induction (CTI)**: a pre-state that satisfies every proven invariant, the message, and the violating post-state. It searches for strengthening lemmas (Houdini over candidate predicates built from the actor's fields and constants, minimized with unsat cores) and checks every one with the solver:

```text
[INDUCT] Machine.FiredOnlyWhenArmed: PROVED (with lemmas) Not inductive as stated, but proven for all reachable states with 1 solver-checked auxiliary lemma(s).
    counterexample to induction — on g: Disarm from Ext
      pre-state : armed=true, fired=true, locked=false
      message   : id="", g.id=""
      post-state: armed=false, fired=true, locked=false
    suggested lemmas (solver-checked):
      invariant FiredOnlyWhenArmed_Lemma1: always forall m in Machine: m.fired implies m.locked
```

If no strengthening exists, a symbolic bounded search from the initial state (unbounded payload values, `--depth` steps, default 3) decides whether the CTI is a **real bug**:

```text
[INDUCT] Gate.ApprovalAbove50: VIOLATED Real bug: reachable from the initial state in 1 step(s) with unbounded payload values.
    reachable trace from the initial state:
      step 1: on p: Pay from Customer
        message: id="", p.id="", p.amount=51
        state  : paid=true, amount=51, pending=0, approvals={}
```

Otherwise the result is `NOT INDUCTIVE` with the CTI. Optional external proposers (for example an LLM) can add candidates with `--propose-cmd "<command>"`: the command receives the actor, its fields, the invariants and the CTI as JSON on stdin and prints one `.aorg` expression per line. The prover ignores proposals with syntax errors or unbound [proof references](/language/verification-and-enterprise#clauses-inside-verify) and reports why. It encodes and solver-checks the remaining proposals like every other candidate.

### Assume/guarantee contracts

Domains can declare message predicates (see [Domains](/language/verification-and-enterprise#domains-domain)):

```aorg
domain Intake from "./domains/intake.aorg" {
  exports: [OrderApproved]
  guarantee OrderValidated: forall m in OrderApproved: m.amount > 0 && m.amount <= 5000
}

domain Fulfillment from "./domains/fulfillment.aorg" {
  imports: [OrderApproved]
  assume PositiveOrders: forall m in OrderApproved: m.amount > 0
}
```

- A **guarantee** is proven at every `emit` of the message by the domain's actors (with the actors' proven invariants as hypotheses). If an agent of the domain emits it, the guarantee is reported as violated: LLM payloads are unconstrained.
- An **assumption** constrains the payloads of imported messages in the consumer's proofs, but only for handlers whose every allowed sender lives in a peer domain that exports the message.
- An assumption is **discharged** when the proven guarantees of every peer domain exporting the message entail it (checked by the solver). Anything proven under an undischarged assumption is reported as `UNDISCHARGED`, not proven.
- Circular contracts are allowed: guarantees are per-message safety predicates, so mutual assumptions compose soundly by induction over message causality (machine-checked in `specs/tla/proofs/AssumeGuarantee.tla`; see [What is machine-proven about the verifier itself](#what-is-machine-proven-about-the-verifier-itself)).

Legacy tag-only `assumes: [X]` / `guarantees: [X]` keep working for `aorg verify`; `aorg prove` treats `assumes: [X]` as the predicate of a peer `guarantee X: ...` when one exists, and otherwise reports the tag as not semantically checked.

### Cross-actor conservation

`aorg prove examples/Conservation/transfer.aorg` checks this equation after **every logical kernel step**, not just when queues are empty:

```text
conservation Balanced: sum(Sender.debited) == sum(Receiver.credited) + in_transit(Credit.amount)
```

`sum` ranges over all materialized instances of one actor. `in_transit` sums one field of all outstanding **internal** envelopes of that message type, across destinations. It is ghost state, not another runtime counter. Each side is a nonempty `+`-separated list of these terms, with at least one actor field in the equation. The sums are mathematical integers. Keys, payload combinations, interleavings, pending counts and execution length have no exploration bound.

**Proof rule.** Begin with no pending envelopes. Each actor's defaults must independently contribute zero to left minus right, since keys can be created in any order. For each handler the solver chooses arbitrary Int32 fields and input, even values no producer can reach. All untouched keys and envelopes cancel. Compare the signed contribution of the old fields and one consumed message with the new fields and every emitted envelope. A guarded emit captures its arguments *at that statement*, once per target, including repeated targets. Forwarding replaces one envelope with another. The encoder uses checked Int32 `+`/`-`, runtime unary negation and short-circuit conditions; it sign-extends individual terms before computing the local sums. Unlike exploring a fixed mailbox, this argument also covers arbitrarily many transfers to the same key.

**Rejection matters.** A failed `require` or arithmetic error rolls back all writes and staged emits. Retaining the input is a stutter; even discarding it must preserve the equation. A receiver that simply adds the amount can overflow and lose a transfer. The example re-emits it instead. That can repeat forever: the claim proves neither settlement nor fairness. A satisfiable local counterexample is `NOT INDUCTIVE`, not necessarily a reachable bug. The proof does not assume other invariants, bounds or domain contracts.

`aorg prove examples/Conservation/transfer.aorg --emit-smt transfer-smt` exports one SAT/UNSAT pair per claim and handler, including the rollback branch. Replay with `--check-smt transfer-smt`. Replay regenerates the concrete default checks; they are not SMT derivations. A claim with no handler queries cannot be exported. See [Checking SMT artifacts](#checking-smt-artifacts) for the difference between solver replay and independent proof checking.

A block may also declare recurring response or message precedence under distinct names. `verify --backend induction` checks those monitors with whole-model BFS and conservation with induction. Only the bounded results carry trigger counts. `prove` lists unranked monitors as bounded-only; a [ranked response](#ranked-responses) has its own unbounded obligation and fairness assumption, which conservation does not use. A failed bounded monitor prevents certification even if conservation holds.

**Committed effects are outside the conservation fragment.** An `effect` contract anywhere in the organization can reject a turn at commit. `aorg prove` reports the effect obligation separately and marks conservation `UNSUPPORTED`; it cannot issue a partial SMT package or a passing conservation certificate. An effect intent is not a pending message. An effect proof does not establish transport reliability.

**Supported fragment and assumptions:**

- Fixed actor-only code, serial singleton or `Id`-keyed actors, Int32 state/defaults, `Int` and opaque `Id` message fields. Handlers use state assignments, `require`, `if`/`else`, and typed `emit`. Numeric expressions use integer literals, fields, unary minus, `+` and `-`; guards compare numbers and combine booleans. IDs can be routed or copied, not used to branch. No agents, roles, budgets, migration, reentrancy, timers, stash, effects, or actor-local invariants on tracked receivers.
- External ingress must enforce sender identity and `OrgValueTypes.CoercePayload`. Any externally callable handler needs a leading numeric `require` per `Int` field (for example `require d.amount > 0`, with the field on the left of `<`, `<=`, `>` or `>=`). A missing or null field aborts the untracked input before it can commit. Tracked types cannot be world inputs or accept external senders; every tracked target must be an authorized actor. A missing route is unsupported, never credited as delivery.
- One logical envelope per committed outbox entry, no transport loss, fabrication or extra deliveries. A retry of the same logical envelope must be deduplicated; a retained message is counted only once. The theorem is about the .NET kernel model, **not** an exactly-once transport, crash recovery, persisted-state upgrade or distributed transaction proof. Unsupported constructs, solver errors and missing proofs do not pass.

**Upgrade every registry writer before the first conservation deployment.** Finish the rollout on all API replicas and upgrade or stop older administrative tools and custom writers, including those that only deploy ordinary bundles. Older writers can replace a protected record without checking compatibility. Do not roll a writer back while the registry contains conservation deployments.

In API mode, conservation bundles scope actor state, outboxes, reminders and ingress to a persistent deployment incarnation. **Use a fresh org ID** when changing a conservation program or its actor store, or switching between ordinary and conservation bundles. `/deploy` and `/upgrade` reject incompatible replacements with HTTP 409 before modifying the registry, so the old deployment retains its balances, queue and receipts. Single-writer backends (including `in_memory`, `json_dir`, Azure Table and Cosmos) also require a fresh ID for changes to deployed bindings. Restarts and pause/resume preserve the registry incarnation; internal cluster deliveries must match it. Drain outstanding work before deleting the old org.

Standalone conservation requires `--cluster none` and fresh storage when changing programs. Standalone rendezvous and Orleans do not scope deliveries and persisted state to a compatible deployment. In API mode, `--cluster rendezvous` requires the same shared PostgreSQL registry on every host. A PostgreSQL registry requires a shared PostgreSQL actor store with distributed turn locking **even with `--cluster none`**: disabling routing does not prevent another host from mounting a deployment. Setting only the deployment's actor bindings does not configure a shared registry. Memory and JSON registries are single-host only.

The control plane pins the resolved PostgreSQL host, port, database, creation schema and a persistent UUID in `autoorg_conservation_store`, not credentials. For `json_dir` it pins the full path and a UUID in `.autoorg-conservation-id` in the actor directory. Back up and restore the marker with the store. Do not clone an identity into an independent store, swap live storage or restore a marker without its data. A missing or mismatched identity on restart leaves that deployment unavailable; other orgs still mount. Restore the original store for reconciliation to retry. The proof assumes reliable logical transport; it does not prove the cluster protocol.

The control plane validates the first mount and changed conservation bindings before saving them, for both `/deploy` and `/upgrade`. Correct invalid bindings and retry under the same ID. If a saved actor store later becomes unavailable, `DELETE /v1/orgs/{orgId}` can retire the saved generation and incarnation without mounting the actor store. A concurrent generation or incarnation change returns HTTP 409 on registries supporting conditional deletion.

Custom registry adapters are treated as potentially shared, even without routing. For conservation they must opt in to both `SupportsConditionalDelete` and `SupportsAtomicConservationSave`. `DeleteIfCurrentAsync` must compare generation and incarnation atomically with removal. Every `SaveAsync`, including ordinary deployments and racing first deployments, must compare the contract and store identity against the current record atomically with publication, rejecting incompatible replacements and preserving the incarnation. Non-deploy updates must also match the current generation and conservation incarnation. Legacy adapters can still serve ordinary orgs.

The JSON registry serializes writes with `.registry-writer.lock`. Separately, one API host holds `.conservation-owner.lock` exclusively until shutdown for the entire registry directory. Other processes cannot mount or mutate conservation deployments (HTTP 503) but can serve ordinary orgs. Use a local filesystem that enforces exclusive file sharing. Never delete either lock file while a server is running.

Shared registries require PostgreSQL actor storage. An enabled conservation inbox must come from that pinned actor binding, not `InboxStoreOverride`. Purging the incarnation clears its receipt secret and keeps a permanent `retired` marker in `autoorg_inbox_scopes`. Admissions and output appends lock the same row through commit: a racing write either precedes the purge and is removed, or is refused or skipped even on a replica with a cached secret.

The registry also pins a credential-free inbox locator. JSON deployments record the absolute actor directory even when inherited from host bindings. Other derived providers use the backend name and pinned store identity; supply credentials for the original destination. Local inbox overrides are identified by a digest of a reserved non-org scope's secret. Actor plugins without an inbox provider record `none`. Custom registries must persist `ConservationInboxLocator` unchanged with the incarnation.

Deletion retires the pinned inbox even if the deleting host has `--ingress-inbox off`. If a required override or inherited remote binding no longer matches, restore the original configuration before retrying `DELETE`; the record stays in the registry. A missing or replaced JSON directory or a file deletion failure instead returns HTTP 202 with `inboxPurgePending: true` after removing the registry record. Restore the original directory or correct the file error while the deleting host is running so it can retry. It will not purge a replacement directory.

**Crash boundary:** the fence takes effect at inbox retirement, not at the earlier registry write. As in [API mode generally](server.md), failed purges retry in memory on each replica. If all replicas restart before the purge commits, the old inbox may remain unpurged. A redeployment gets a distinct scope; it cannot drain the old one. Neither atomic cross-store deletion nor crash recovery of cleanup jobs is part of the proof.

**Archiving a retired deployment.** Durable balances, pending outboxes and reminders remain under the retired incarnation until the operator removes them from storage. Before deleting, stop new ingress, drain work, pause the org and quiesce all writers. Save `OrgDeploymentRecord.InboxScope` from `IOrgRegistryStore.GetAsync(orgId)` and the original bundle; the registry record disappears on deletion. Take a consistent provider snapshot. In-memory stores do not survive shutdown.

To export from a durable snapshot, use the saved scope (not the bare org ID or a redeployment's scope) with the existing .NET store adapters. Here `actorStore` and `reminderStore` read the snapshot, `bundle` is the original bundle, and `archive` is a protected `TextWriter` for the actor JSON lines:

```csharp
var actors = bundle.Spec.Actors.ToDictionary(a => a.Name);
var retired = new NamespacedActorStateStore(scope, actorStore);
foreach (var entry in await retired.LoadAllAsync(actors))
    await archive.WriteLineAsync(ActorStateCodec.SerializeEntry(entry));
var reminders = await new NamespacedReminderStore(scope, reminderStore).ListActiveAsync();
```

Keep the scope, reminders and actor export together. Each actor entry includes its pending batches. For a provider-native export, match the exact `scope + "::"` prefix of the stored actor name (for example, `autoorg_actors.actor_name` in PostgreSQL). Never replay archived batches into a new deployment.

Use `aorg verify` or `aorg build` **with `--backend induction`** to run bounded checks of the other clauses and then discharge conservation. Direct BFS, domain projection, TLA+ and bounded symbolic backends reject the claim. The certificate records it under its verify block as `kind: "conservation"`, `scope: "unbounded"`, `fuzzValidated: false`. It cannot earn `strict_formal`. .NET `DevBfs` requires explicit matching evidence (still unsigned development trust); Python rejects these bundles. The law, IR and abstraction bind the equation, and the contract includes `REQUIRES:conservation-v1:<IR digest>` so older readers cannot silently erase it and different programs cannot hot-swap onto existing state. Specs without claims keep their legacy encoding.

### Ranked responses

```aorg
verify Jobs {
  world_emit Client : Start -> Job
  temporal Drains: forall j in Job: whenever j.remaining > 0 eventually j.remaining == 0
    decreases j.remaining under fair_delivery Tick
}
```

Run `aorg verify examples/RankedCountdown/countdown.aorg --backend induction`. The example accepts a positive `Start.count` while idle and queues a `Tick` for its own key. Each tick removes one unit of work and queues another tick if needed. BFS explores two keys and counts 0 and 3. The separate `[RANK]` proof covers **every** well-typed input (including `2147483647`), any number of keys and repeated starts, with no search depth or step deadline. It proves the response, not termination of the entire organization.

**Assumption.** `under fair_delivery Tick` means reliable delivery with weak fairness **per key**: a continuously enabled delivery of a fresh queued `Tick` for that key cannot be postponed forever. Commits atomically enqueue their outbox, envelopes have fresh identities, and undelivered messages persist until consumed. Other keys' deliveries do not count. This is stronger than BFS's per-handler fairness and is not inferred from it. The proof assumes serialized turns, stable code and state, and complete typed payloads. A deployment with message loss, a dropping `max_hops` limit, finite resource failures, or indefinite starvation does not meet this contract. Fairness gives no time or step bound; declare `within N steps` on a separate BFS claim.

**Proof rule.** Write `D = P && !Q`. The solver checks all of the following, independently of the bounded input samples:

1. Defaults satisfy every local invariant (across verify blocks) and `!D`. Every handler preserves the local invariants and `D => rank >= 0`. No turn can abort, including through checked Int32 overflow.
2. Opening `D` must emit a same-key progress message to the unique accepting self-handler. From `D`, every turn establishes `Q` or preserves `D` without increasing the signed rank. Losing `P` alone cannot erase a pending obligation.
3. A progress delivery from `D` must establish `Q` or strictly decrease the rank and enqueue another same-key message. No other turn can consume the queued message. Thus while pending there is always an enabled delivery. An infinite pending suffix would force infinitely many strict decreases of a natural number, which is impossible.

For non-vacuity the verifier additionally runs a real kernel turn from defaults using a `world_emit` in the declared bounds. It must reach `D` with a matching queued message. No such one-input witness gives `UNKNOWN`, even if a longer prefix might work. A failed inductive check is `NOT INDUCTIVE`, not a reachable violation. Solver uncertainty is `UNKNOWN`. BFS still checks the original response and can report a concrete violation.

**Fragment.** One stateful, non-reentrant `Id`-keyed actor; no agents, roles or domains. Use `Int`/`Bool` state, scalar Boolean/comparison predicates, and one atomic handler per message. Inputs carry the key plus `Int`/`Bool` fields. The progress message carries only the key and is accepted only from the actor itself. Use field assignments, `if`, checked `+`/`-` and same-key self-emits of that message. `require`, stashing, other effects, timers, reminders, calls, reentrancy and unsupported expressions give `UNSUPPORTED` rather than assuming they succeed.

### What stays bounded

`aorg prove` reports global `always <expr>` invariants over `correlation_cost`/`correlation_tokens`, plain `eventually`, unranked responses, deadlines and message precedence as bounded-only. Invariants with unsupported constructs (for example `<var>.escalated`) are `UNSUPPORTED`, never proven.

### Solver

The .NET verifier has no native dependency: it emits SMT-LIB2 and drives a solver process. It uses, in order, `AORG_SMT_SOLVER` (path to `z3`, `cvc5` or a Python with `z3-solver`; `none` disables), `z3` on `PATH`, `cvc5` on `PATH`, then a Python on `PATH` with `pip install z3-solver`. Without a solver `aorg prove` fails with an explicit `UNAVAILABLE` result — it never reports a pass.

### Checking SMT artifacts

Use a **new directory** for each export. For example, with Z3 and cvc5 on `PATH`:

```sh
AORG_SMT_SOLVER=z3 aorg prove examples/EnterpriseOrderFlow/order-flow.aorg --emit-smt order-smt
AORG_SMT_SOLVER=cvc5 aorg prove examples/EnterpriseOrderFlow/order-flow.aorg --check-smt order-smt
```

This is **solver replay**, or a cross-check when the solvers differ, **not proof checking**. Both commands run direct induction from the supplied definition. The checker regenerates the full package and compares the files byte for byte. It never takes a command, path, SMT input or expected result from the manifest. Use the same verifier build and a trusted tool `PATH`. `manifest.json` (`aorg-smt-v1`) binds the parsed definition's `ir_sha256` to the ordered obligation subjects, sites, expected results and SHA-256 digests. This gives integrity relative to regeneration, not a signature or proof of provenance.

Each invariant group (joint induction per actor), ranked response, guarantee emit site, assumption/exporter pair and supported effect call site has two standalone `.smt2` files. An `at_most_once` proof adds another pair for the successful monotone-state witness across all handlers. First the premises, including enabled hypotheses or peer guarantees, must be **SAT**. Adding a possible violation must give **UNSAT**. This rejects inconsistent premises even when the implication alone would pass; it does not establish reachability of every handler or emit. For example, run `cvc5 order-smt/0000-sat.smt2` and `cvc5 order-smt/0001-unsat.smt2` on your own export. Individual files do not establish completeness.

An `approved_by` obligation needs committed approval history. It prevents export or successful replay of the entire package, even when the other properties have direct proofs. Use `aorg verify` for that finite evidence.

For a ranked response the violation is the disjunction of all initial and per-handler failures. Export and replay rerun the concrete start witness separately. SMT does not prove the scheduler's fairness or the reliability of a deployment.

Artifact mode disables lemma search and rejects `--propose-cmd`. If an invariant needs strengthening, add the suggested lemmas as explicit invariants first. A failed, unknown, unsupported or query-free induction obligation prevents export; bounded-only properties and tag-only notes are outside the package. The artifact options also work with `verify --backend induction`. They do not change certificate policy or proof tiers. With `--json`, stdout remains the induction report; check the exit code and the `[SMT]` message on stderr for the artifact result.

**Independent UNSAT proof checking.** Put `cvc5` and `carcara` on `PATH` (tested with [cvc5 1.5.0](https://github.com/cvc5/cvc5/releases/tag/cvc5-1.5.0) and [Carcara 1.1.0](https://github.com/ufmg-smite/carcara/releases/tag/carcara-1.1.0) **with the `aorg` root check below**). Save this Boolean example as `latch.aorg`:

```aorg
org Latch version "1.0.0" {
  msg Close(id: Id, locked: Bool)
  actor Gate keyed_by(id: Id) {
    state { closed: Bool = true }
    on m: Close from Client { require m.locked closed = m.locked }
  }
  verify V {
    world_emit Client : Close -> Gate
    invariant Safe: always forall g in Gate: g.closed
  }
}
```

```sh
aorg prove latch.aorg --emit-smt latch-smt --alethe
aorg prove latch.aorg --check-smt latch-smt --alethe
```

Use `aorg prove <spec.aorg> --check-smt <dir> --alethe`, **not Carcara 1.1.0 alone**. Even `--strict` in that release can count a contradiction local to a subproof as a refutation of the input. On both export and check, `aorg` accepts only flat `assume` and `step` commands, and requires the final command to conclude the empty clause at the root (`(step ID (cl) :rule ...)`). Anchors, quoted symbols, strings, comments, non-ASCII text and other commands are unsupported. Even valid nested derivations are rejected.

`--alethe` adds cvc5 proof production at export. Both commands require Carcara to exit zero and print exactly `valid` for each proof against the regenerated problem. A missing tool or proof, `holey` (even with exit zero), unsupported rule, timeout or mismatch fails; there is no fallback to replay. Many arithmetic, floating-point, array and even Boolean rewrites may not have complete Alethe support. Checking an existing proof requires Carcara and a replay solver, not necessarily cvc5. SAT is always solver-checked. Carcara checks the UNSAT derivations, not the `.aorg` encoding, concrete initial-state evaluation, induction argument or runtime semantics.

---

## Assurance policies

Declare **one** named `assurance` block in the root org to make requirements mandatory for `aorg verify`, `aorg build` and bundle admission. The name labels diagnostics; there is no profile switch. Omit the block to keep existing behavior. For example, save this as `jobs.aorg`:

```aorg
org Jobs {
  msg Start(id: Id)
  actor Job keyed_by(id: Id) {
    state { started: Bool = false }
    on s: Start from Client { started = true }
  }
  verify Lifecycle {
    bounds { Id: {"J1"} }
    world_emit Client : Start -> Job
    temporal Starts: eventually forall j in Job: j.started
  }
  assurance Production {
    require verified liveness
    require no_vacuity
    require mutation_score >= 95%
  }
}
```

```bash
aorg verify jobs.aorg
aorg keygen -o local
aorg build jobs.aorg --sign-key local.key.pem
aorg verify-bundle jobs.orgir.json --trusted-key local.pub.pem
```

Dropping the assignment breaks `Starts`, so the example kills its one mutant. A score measures **test strength, not mathematical proof**. Use `aorg mutate` to inspect survivors and unsupported sites. A requested score runs all mutation operators across all verify blocks, not a filtered sample. The gate compares exact counts, not the rounded display: `100 * killed >= minimum * total`. Empty, incomplete, invalid, unsupported, skipped or inconclusive runs have no score, even at a 0% threshold. Without a score requirement mutation runs only when explicitly requested. `verify --mutate` cannot bypass assurance with filters or `--allow-survivors`.

Each declaration requires `strict_formal` plus at least one of these clauses (semicolons optional):

| Requirement | Evidence required |
|---|---|
| `require unbounded safety` | At least one invariant and a proved, fuzz-validated induction result for **each** invariant. Runs induction automatically. Missing solver, global bounded-only properties and unvalidated results block the build. This does not prove liveness or effects unboundedly. |
| `require verified liveness` | At least one `eventually` goal that starts false or a triggered `whenever ... eventually` response. All progress checks require exhaustive **finite** BFS under the declared bounds and fairness assumptions. A precedence check proves ordering, not progress. |
| `require protected irreversible_effects` | Every declared `external_irreversible` operation must have a matching effect contract across the verify blocks. Calls in either branch must use the contract's actor, tool and operation; no direct agent grants. Each contract needs a bounded proof with positive triggers. Coverage counts committed triggers per contract, not visits to every source line. |
| `require no_vacuity` | No vacuous property, even an invariant otherwise discharged by induction. Unexercised handlers are reported separately. |
| `require mutation_score >= 95%` | Complete full-scope mutation evidence meeting a whole percentage from 0 to 100. |

Use unique verify names and unique property names within each block. Check the per-property scope, bounds, limits reached, triggers and unprotected operations in the report. **Effect contracts currently put the entire spec outside the fuzz-validated induction fragment.** Combining protected effects with unbounded safety therefore fails closed. `approved_by` depends on bounded approval history, not an unconditional SMT proof. `aorg prove` and `aorg mutate` remain individual diagnostics, not policy certificates.

The report gives the number of distinct triggering actor keys for each recurring response and distinct matching tuples for each precedence property. Both need a positive trigger count and a proved finite result. Neither can be discharged by an unbounded invariant, even one with the same name.

A ranking annotation provides additional evidence when induction runs. Its conclusion depends on reliable, weakly fair delivery of fresh self-messages **per key**. It is outside the fuzz-validated fragment, cannot replace the bounded response, and does not satisfy `unbounded safety`. With assurance enabled, a skipped or inconclusive requested rank blocks certification; a BFS-only run makes no rank claim. Both runtimes recheck the induction fragment against the IR, including `effect_hash` calls in executable expressions even when no effect contracts are declared.

**Conservation and assurance cannot be combined.** A [conservation claim](#cross-actor-conservation) makes the whole spec ineligible for `strict_formal`, even if every bounded property passes. `verify` and `build` reject this combination rather than dropping the equation or lowering the admission policy. Use `aorg prove` to inspect the conditional kernel result separately. Python does not admit conservation bundles.

The policy is part of the IR, contract and law hashes. Changing it requires redeployment rather than a law-only hot swap. Even development and unsafe admission settings require trusted evidence when a policy is present. Deploy a sealed bundle, not raw source. Both runtimes evaluate the actual signed certificate, not its unsigned copy. .NET can instead use `--reverify` to regenerate **all** required evidence (including induction and mutation when requested); evidence from different attempts is never combined. Python needs a trusted signature. Keep the host's own strict policy for deployments that must reject unsigned bundles even when the incoming org declares no assurance.

## Proof-carrying bundles: certificates and trust

`aorg build` seals a **proof certificate** into every `OrgBundle`. Under `ProofPolicy.StrictFormal` a runtime never trusts an unsigned tier claim: it accepts a bundle only when either

1. the attestation's DSSE envelope is signed by a **trusted key** and the signed certificate proves *this exact bundle*, or
2. the runtime **re-verifies on load**: it re-runs exhaustive BFS and any additional checks the [assurance policy](#assurance-policies) requires and gets a certificate with zero blockers.

`ProofPolicy.DevBfs` still accepts the unsigned summary (`tier`, `passed`) for local development. If an unsigned certificate is present, it must name the bundle's own `contractSha256`/`lawSha256`.

`aorg build --backend bfs|tlc|apalache|z3|induction` runs the same pipeline as `aorg verify` (a failing check fails the build) and records each engine in the certificate.

### When is a proof `strict_formal`?

The tier is derived, never chosen. A certificate is `strict_formal` only when every rule below holds. Runtimes re-check these rules from the signed fields (`.NET` `ProofCertificate.StrictFormalBlockers`, Python `strict_formal_blockers`), so a trusted signer can't sign its way past them:

| Rule | Why |
| :--- | :--- |
| `passed` and `exhaustive` are true. | Every `verify` block was explored to a fixpoint by an exhaustive engine. The BFS checker fails closed when it hits its state limit, so a truncated run never passes. |
| `coverage.verifyBlocks > 0` and `coverage.propertiesChecked > 0` | A spec with no `verify` block, or no `invariant`/`temporal`, is a **vacuous** proof. It still builds, but only as `dev_bfs`. |
| `coverage.truncated == false` | No partial exploration. |
| `coverage.vacuousProperties` is empty, except for invariants with a fuzz-validated unbounded proof | Vacuous results count toward `propertiesChecked`, not `propertiesProved`. Only an invariant can be discharged by induction (below). |
| Every legacy `temporal` result has `holdsInitially: false` | An `eventually` goal true at step zero is recorded as `vacuous`, even if later false. Older temporal certificates without this evidence must be rebuilt or reverified on load. |
| Each `response` or `precedence` result has `triggerCount > 0` | Strict admission requires exhaustive bounded BFS evidence matching the declared IR claims and certificate bounds. Never-triggered properties are vacuous; an inductive invariant cannot discharge them. |
| `coverage.decisionsSkipped == 0` and no engine has `decisionsSkipped > 0` | `--backend z3` reports every decision table it couldn't encode. A skipped table blocks `strict_formal`. |
| Every bounded `properties[].result` is `proved` (or a discharged `vacuous`), one result per checked invariant/temporal, and no unbounded result is `violated`. | Per-property results are recorded. Unbounded results never stand in for a missing bounded result. |
| Every requested engine (`engines[].required`) completed and passed. | `--backend z3` without an installed solver, `--backend induction` without an SMT solver, or a backend with nothing to check doesn't count as having run. |

`coverage.unreachableHandlers` lists handlers the bounded run never exercised. It is informational and doesn't block the tier.

`--backend tlc` adds an exhaustive TLC run. `--backend apalache` runs bounded symbolic model checking (`apalache-mc check`, recorded with `exhaustive: false` so Apalache alone never mints `strict_formal`; see [Apalache](#apalache-backend-apalache)).

### Unbounded results (`--backend induction`)

`aorg build --backend induction` runs `aorg prove` after the bounded checks and records an `induction` engine run plus one property result per obligation, with `scope: "unbounded"` and `engine: "induction"`. Invariant obligations are recorded under each `verify` block that declares the invariant, so they line up with the bounded results; contracts are recorded under their `Domain.Contract` name with kind `guarantee` or `assumption`.

- A `VIOLATED` obligation (a real bug) fails the build.
- Unsupported, unknown, not-inductive and undischarged state, ranked response or message obligations are recorded as `skipped`. With induction requested, an unproved `effect` obligation prevents certification. [Conservation](#cross-actor-conservation) is induction-only: a missing or unproved claim fails the build.
- Proved invariants, guarantees and assumptions carry `fuzzValidated`: whether the spec fits the structural allow-list used by the [differential soundness fuzzer](#prover-soundness-fuzzing). This is **not** a claim that the particular spec was fuzzed or that testing proves the encoder sound. `fuzzValidatedFragment` is true when at least one obligation was proved and every proved obligation qualifies. The engine's `detail` lists exclusions.

`InductionFuzzFragment` covers one or more keyed or singleton actors (optionally reentrant), optional agent senders, any number of `verify` blocks and domains (including assume/guarantee contracts), explicit non-overlapping message sources, and timer and reminder handlers. State types are `Int`, `Float`, `Double`, `Bool`, `Str`, `Set<Str>` and `Set<Role>`. Message fields are scalar (`Id`, `Int`, `Float`, `Double`, `Decimal`, `Int64`, `Bool`, `Str`, `Hash`); set-valued payloads and enums remain outside the fragment. The generator includes `first`, `unique`, `utility`, `collect` and `protocol` decisions. Statements are limited to `require`, assignment, `if`, `decide`, `judge`, `extern`, `call`, `emit`, `stash_until`, `request_approval`, `append`, `curate`, `escalate`, and scheduling or cancelling timers and reminders.

Only a proved, fuzz-validated inductive invariant discharges bounded vacuity of the same invariant. It cannot establish temporal progress. Unbounded results never replace a property's bounded result, and a violated result always blocks.

`ranked_response` results record `ranking: { "field": "remaining", "fairDelivery": "Tick" }` separately from the bounded `response` and its trigger count. Proved ranks carry `fuzzValidated: false`; they are informational, never a substitute for BFS evidence. The law, IR and abstraction hashes bind the annotation. Both runtimes check that completed induction results match the ranked declarations.

**Completed engines are not a list of successful obligations.** The fragment covers `Set<Role>` state and memory appends but excludes effect contracts and any use of `effect_hash`, even in a handler without an `effect` declaration. `aorg build examples/SimpleSupportDesk/desk.aorg --strict` qualifies through exhaustive finite verification. Adding `--backend induction` fails because `approved_by` needs committed approval history. The other three obligations are proved unboundedly, but none is fuzz-validated for this spec.

For an invariant-only spec, an unused enum can put an otherwise successful proof outside the fragment. An `Int64` state field instead makes the invariant unsupported: `aorg prove` exits nonzero, but a strict build can still report `bfs+induction` with **zero unbounded proofs** if BFS qualifies. The certificate records `result: "skipped"` with `inductionStatus` and `detail` for diagnosis. A missing solver is different: the requested engine did not complete, so a strict build fails.

### Certificate format

The certificate is a JSON object (`predicateType` `https://auto-org.dev/proof-certificate/v1`):

```json
{
  "schema": "https://auto-org.dev/proof-certificate/v1",
  "orgName": "CertDesk", "orgVersion": "1.0.0",
  "contractSha256": "…", "lawSha256": "…",
  "irSha256": "…",            // canonical hash of the whole `ir` object
  "abstractionSha256": "…",   // canonical hash of `ir.verifications` (bounds, world_emits, properties)
  "tier": "strict_formal", "engine": "bfs+tlc", "exhaustive": true, "passed": true,
  "verifier": { "tool": "aorg-verify", "version": "0.1.0+<commit>", "assemblySha256": "…" },
  "bounds": [ { "verify": "PayProof", "bounds": { "amount": ["10", "200"], "MaxMailboxes": ["3"] },
                "externalEmits": ["Client:Pay->PayActor"], "invariants": ["NonNeg"], "temporals": [],
                "autoDomains": true, "derivedDomains": { "msg:Pay.amount": "{…}" },
                "reductions": [], "limitsHit": [] } ],
  "coverage": { "verifyBlocks": 1, "propertiesChecked": 1, "propertiesProved": 1, "exploredStates": 10,
                "transitionsExplored": 14, "decisionsTotal": 1, "decisionsProved": 1, "decisionsSkipped": 0,
                "truncated": false, "vacuousProperties": [], "unreachableHandlers": [] },
  "properties": [ { "verify": "PayProof", "name": "NonNeg", "kind": "invariant", "result": "proved", "engine": "bfs" },
                  { "verify": "", "name": "Route.UniversalCompleteness", "kind": "decision", "result": "proved", "engine": "decision-interval" } ],
  "engines": [ { "name": "bfs", "required": true, "completed": true, "passed": true, "exhaustive": true,
                 "statesExplored": 10, "transitionsExplored": 14, "decisionsChecked": 0, "decisionsSkipped": 0, "detail": "…" } ],
  "issuedAt": "2026-12-14T19:00:00.0000000+00:00"
}
```

Each `bounds` record states the abstraction its `verify` block was checked under: the declared bounds, `autoDomains` (`false` in bounds-only mode), the `derivedDomains` actually explored, the `actorKeyCounts` (instances explored per actor), the `reductions` applied, and the scope limits the exploration reached (`limitsHit`, the `Bound:` warnings). With `--backend induction`, `properties` also holds unbounded results such as `{ "verify": "PayProof", "name": "NonNeg", "kind": "inductive_invariant", "result": "proved", "engine": "induction", "scope": "unbounded", "fuzzValidated": true }`, and `engines` an `induction` run with `fuzzValidatedFragment`.

The manifest carries it as `attestation.certificate`, an unsigned, readable copy that `StrictFormal` ignores. It also carries `attestation.envelope`, a [DSSE](https://github.com/secure-systems-lab/dsse) envelope (`payloadType: application/vnd.in-toto+json`) whose payload is an [in-toto Statement v1](https://github.com/in-toto/attestation). The statement's subjects are `<org>@<version>/ir`, `/contract`, and `/law` with their SHA-256 digests, and its `predicate` is the certificate. Signatures are ECDSA P-256 over SHA-256 of the DSSE pre-authentication encoding, DER-encoded. `keyid` is the SHA-256 of the signer's DER SubjectPublicKeyInfo.

### What a runtime checks under `StrictFormal`

1. Recompute `contractSha256` (and, in `.NET`, `lawSha256`) from the IR.
2. Verify a DSSE signature against a trusted key, then read only the signed payload.
3. Require the signed certificate's `contractSha256`, `lawSha256`, `irSha256`, and `abstractionSha256` to match the bundle. `irSha256` covers everything the runtime executes, so editing the IR and recomputing `contractSha256`/`lawSha256` still fails. `abstractionSha256` covers the `verify` bounds, which `law_sha256` intentionally excludes. Widening or narrowing a bound invalidates the certificate without changing the law hash used for hot-swap.
4. Require `tier == "strict_formal"` and zero blockers (table above).

With on-load re-verification instead of a signature (steps 2 and 3), the runtime derives the certificate itself from the spec it is about to execute, after step 1 has checked the claimed hashes against that spec. That certificate binds to hashes recomputed from the spec, not to the manifest's claimed `contractSha256`/`lawSha256` or its original `ir` bytes. So bundles built by earlier versions still re-verify: those with legacy CRLF hashes, and those whose `ir` spells a whole-number double as `0` rather than `0.0`.

A manifest with duplicate top-level properties is rejected so the hashed `ir` is the executed `ir`.

### Canonical hashes

`irSha256` and `abstractionSha256` use a canonical JSON form that both runtimes compute identically:

- Object keys are sorted by UTF-16 code units, and duplicate keys are rejected.
- Strings use minimal escaping (`\" \\ \b \f \n \r \t`, other control characters as `\u00xx`).
- Integer literals are written as plain integers.
- Every other number, including a whole-number float such as `2.0`, is written as `<shortest-round-trip digits>e<exponent>`: `0.1` → `1e-1`, `2.0` → `2e0` (distinct from `2`).

Bundle manifests write every double with a fraction (`2.0`, never `2`), and both runtimes read `2` as an `Int` and `2.0` as a `Float`, so a `Float` literal or bound keeps its type through a bundle. The law hash likewise renders a whole-number `Float` literal as `5.0`. Hashes changed only for specs with whole-number `Float` literals or `Float` bounds.

All hashes are platform-independent. Contract and law canonical lines always end in `\n`, source text is normalized to LF before tokenizing (so multi-line directives don't change `law_sha256` with the checkout's line endings), and manifests use `\n`. Bundles built on Windows before this (legacy CRLF canonical hashes, as well as legacy certificates whose `irSha256` was computed before CRLF agent directives were normalized) still load in .NET and Python — legacy CRLF `irSha256` certificates emit a deprecation warning and should be rebuilt with `aorg build`. Hot-swap in both runtimes compares contract hashes recomputed from each bundle's IR, so a bundle rebuilt on another OS or by a newer `aorg build` is not reported as a contract change.

### Signing, trusting keys, and minimum verifier version

```bash
aorg keygen -o ci/aorg-proof                 # ci/aorg-proof.key.pem (keep secret), ci/aorg-proof.pub.pem
aorg build org.aorg --sign-key ci/aorg-proof.key.pem --strict    # or AORG_PROOF_SIGNING_KEY=...
aorg verify-bundle org.orgir.json --trusted-key ci/aorg-proof.pub.pem --min-verifier-version 0.1.0
```

`--strict` fails the build unless the certificate is `strict_formal`, and prints the blockers if it isn't. `aorg verify-bundle` checks a bundle exactly as a runtime would (`--policy dev|strict|unsafe`, default `strict`). Under strict policy the supplied certificate copy is informational. The property report comes from the payload of a trusted signature that passed binding and policy checks. `--reverify` allows a fallback to a newly computed local BFS certificate if no signature qualifies. In that case the report describes **only the local evidence**; it does not inherit induction results from the bundle. Older certificates may omit effective limits or detailed induction outcomes.

Runtimes trust public keys from `AORG_PROOF_TRUSTED_KEYS`, a path-separator-delimited list of PEM files or directories of `*.pem`, and can reject certificates from older verifiers by setting a minimum SemVer version (`AORG_PROOF_MIN_VERIFIER_VERSION`). You can also pass them explicitly:

| Runtime | Trusted keys | Minimum verifier version | Re-verify on load |
| :--- | :--- | :--- | :--- |
| `aorg-server` | `--trusted-key <pem\|dir>` (repeatable) or `AORG_PROOF_TRUSTED_KEYS` | `--min-verifier-version <semver>` or `AORG_PROOF_MIN_VERIFIER_VERSION` | On by default. Disable with `--no-proof-reverify` or `AORG_PROOF_REVERIFY=false`. |
| `.NET` library | `OrgBundle.FromManifestJson(json, ProofPolicy.StrictFormal, new ProofTrustOptions { TrustedKeys = … })`, `OrgFabricEngine(..., proofTrust: …)` | `ProofTrustOptions.MinVerifierVersion` or `AORG_PROOF_MIN_VERIFIER_VERSION` | `ProofTrustOptions.None.WithReverification()` (`AutoOrg.Verify`) |
| Python | `verify_bundle_integrity(bundle, "strict_formal", trusted_keys=[pem, …])`, `AutoOrgLangGraphEngine(..., proof_trusted_keys=[…])` | `min_verifier_version="…"` / `proof_min_verifier_version="…"` or `AORG_PROOF_MIN_VERIFIER_VERSION` | Not available. Python runtimes need a signed certificate. |

In tests, build a strict bundle with `ProofCertifier.Seal(spec, src, ProofCertifier.Certify(spec).Certificate!, testKey)` and trust `testKey`'s public key. Don't hand-construct `ProofAttestation("strict_formal", …)`, because `StrictFormal` ignores it.

---

## External TLA+ and TLC verification (`--backend tlc`)

The repository pins Temurin 21 in `mise.toml` so you can run the official TLA+ TLC model checker locally or in CI.

For `--backend tlc`, `TlaEmitter` compiles the spec to a module in which `mailboxes` is a bag (`Bags` module) of `[src, dst, type, key, payload]` records. `key` follows the runtime's routing rule: the string form of the payload's `keyed_by` field, or `"__singleton__"`. Each `actor_<A>` maps instance keys to states and, like the BFS checker, starts with the bounded keys and gains an instance the first time a message, tick or resume addresses a new key, so a message keyed by any value is handled. `Spec == Init /\ [][Next]_vars /\ Fairness`, where `Fairness` is weak fairness per class (see [Fairness](/language/verification-and-enterprise#fairness)). The `.cfg` always checks `Inv_MailboxLimitExceeded`, which is the TLC counterpart of the BFS checker's `MailboxLimitExceeded`. As in the kernel, a failed `require` consumes the message and changes nothing else (only `stash_until` leaves it pending).

The runtime records agent escalations under the envelope's correlation ID. BFS and TLC infer that ID from the first declared `Id` field of the inbound agent message, or use `global` if that field is absent or empty. Replay uses the same inference to map its synthetic runtime correlation ID back to the instance checked by `<var>.escalated`. The mailbox routing key is separate.

Turns follow `OrgStepKernel`: pre-commit tool spend is charged whenever a turn ends, while `external_irreversible` calls are staged in the outbox and charged only when the turn commits. A reentrant turn that suspends keeps its outbox, its plain field writes and its set additions in the `suspended` record; on resume they are rebased onto the latest committed state exactly as `RebaseState` does, the outbox is applied only if the resumed turn commits, and a resumed turn may suspend again while fewer than two turns are suspended.

TLA+ numbers are TLC's 32-bit integers, so values are typed statically: `Int` values are kept as is, `Float`, tunable, judge and utility values are milli-units (×1000), and correlation cost is in cents. Mixed `Int`/`Float` comparisons and arithmetic are rescaled to the finer unit, an `Int` stored in a `Float` field is scaled, and `is_empty`/`len`/`size` use string or set operations by the argument's type. Exactness is enforced rather than assumed: a constant that is not a whole number of milli-units (cents for costs) or falls outside TLC's integers makes the emitter refuse the spec, a derived representative (kept at full double precision by the checker) may only be rounded where no spec constant lies between it and its rounded value, and a `utility` term that is not a whole number of milli-units, or TLC arithmetic that overflows, stops TLC. Floating-point rounding of `Float` arithmetic in the runtime is not modeled (`0.1 + 0.2` is exactly `0.3` here). In all these cases `aorg verify` prints `TLC BACKEND ERROR` instead of a verdict: TLC parse, semantic and evaluation errors are never reported as property violations or shown as counterexamples (`TlcRunResult.BackendError`). Use the BFS checker for such specs.

`TlcRunner` runs TLC with `-lncheck final`, so like the BFS checker it reports a reachable safety violation before any temporal one. Both report shortest safety counterexamples (TLC only with `workers: 1`; the BFS checker checks invariants when it first reaches a state). TLC's error trace is mapped back to `.aorg` steps (see [TLC counterexamples](#tlc-counterexamples)). `--emit-tla <dir>` writes the `.tla` and `.cfg` files.

```bash
# 1. Install the pinned JDK (one-time) and download tla2tools.jar
mise install
mkdir -p ~/.aorg/tools
curl -fsSL https://github.com/tlaplus/tlaplus/releases/latest/download/tla2tools.jar -o ~/.aorg/tools/tla2tools.jar

# 2. Verify any .aorg spec with TLC (or seal a ProofPolicy.StrictFormal OrgBundle)
aorg verify examples/GitHubSoftwareFactory/github-factory.aorg --backend tlc
aorg build  examples/GitHubSoftwareFactory/github-factory.aorg --backend tlc

# 3. Verify auto-org's own core runtime protocol specs (`specs/tla/`)
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/TwoPhaseOutbox.cfg specs/tla/TwoPhaseOutbox.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/StashAndApprovalGate.cfg specs/tla/StashAndApprovalGate.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -config specs/tla/ClusterOutboxProtocol.cfg specs/tla/ClusterOutboxProtocol.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/LiveBundleUpgrade.cfg specs/tla/LiveBundleUpgrade.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/ApprovalSlaRace.cfg specs/tla/ApprovalSlaRace.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/DistributedBudget.cfg specs/tla/DistributedBudget.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/ThreadAndQuarantine.cfg specs/tla/ThreadAndQuarantine.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/ServerEndpointSecurity.cfg specs/tla/ServerEndpointSecurity.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/ApprovalBrokerProtocol.cfg specs/tla/ApprovalBrokerProtocol.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/MultiOrgControlPlane.cfg specs/tla/MultiOrgControlPlane.tla

# 4. The kernel's reentrant suspend -> rebase -> resume protocol, plus the broken variants TLC must refute
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/ReentrantRebase.cfg specs/tla/ReentrantRebase.tla
python scripts/verify_persistence_tla.py --model ReentrantRebase
```

- `specs/tla/TwoPhaseOutbox.tla` proves exactly-once external effects and eventual outbox drain under arbitrary actor crashes and at-least-once network redeliveries.
- `specs/tla/StashAndApprovalGate.tla` proves no stale-hash approvals, causal `stash_until` replay, and eventual publish under out-of-order message arrival.
- `specs/tla/ClusterOutboxProtocol.tla` proves linearizable actor commits (`NoSplitBrainOrLostUpdate`), deadlock freedom, exactly-once captures, `NoOutboxClearedBeforeDelivery`, and eventual end-to-end delivery across `ScaleUp`, `ScaleDown`, `SigkillPod`, stale Headless DNS ring skew, `pg_advisory_lock`, post-delivery `jsonb_set` outbox clearing, and autonomous stale-outbox reaper recovery.
- `specs/tla/LiveBundleUpgrade.tla` proves zero-downtime `v1 -> v2 -> v3` `MigrateInPlace` and `DrainInFlight` upgrades never mismatch handler vs. state schema (`NoSchemaVersionMismatch`), preserve `TryAdd` pins and pending outboxes, and never wedge the upgrade gate.
- `specs/tla/ApprovalSlaRace.tla` proves mutual exclusion between `ApprovalGranted` and Orleans `IRemindable` SLA timeouts across silo crashes, duplicate clicks, stale hashes, and duplicate reminder ticks (`ApprovalAndTimeoutMutuallyExclusive`, `EventualSingleTerminalResolution`).
- `specs/tla/DistributedBudget.tla` proves cross-pod budget reservation/reconciliation with `SIGKILL` lease expiry never exceeds `MaxBudget` (`BudgetCeilingNeverExceeded`, `LedgerConservativeBound`).
- `specs/tla/ThreadAndQuarantine.tla` proves zero lost turns under multi-pod `thread_by` serialization (`NoLostThreadTurn`), no double-promotion during curation (`NoDoublePromotion`), strict `Restricted -> Public` taint non-interference (`RestrictedNeverLeaksToPublic`), and monotonic `git_memory_graph` sync.
- `specs/tla/ServerEndpointSecurity.tla` models an active Dolev-Yao network attacker against `aorg-server`'s `--admin-port` isolation, timestamped ingress HMAC replay window, `/internal/deliver` cluster secret, and role-bound JWT/HMAC approvals (`AdminNeverReachableOnPublicPort`, `NoUnauthenticatedMutation`, `NoExpiredReplayAccepted`, `NoDoubleApplyUnderReplay`, `NoUnauthorizedApproval`).
- `specs/tla/ApprovalBrokerProtocol.tla` proves single-winner mutual exclusion (`SingleWinningOutcome`), stale-hash rejection (`NoStaleHashResolution`), and zero `_pending` map leaks (`NoPendingMapLeak`, `EventualResolutionAndCleanup`) under racing approvers, SLA timeout, and HTTP caller disconnects.
- `specs/tla/MultiOrgControlPlane.tla` proves strict cross-tenant isolation (`StrictTenantIsolation`), pre-turn and pre-claim version fencing (`NoStaleBundleCommitAfterFence`), pause/delete enforcement for synchronous turns and queued inbox entries (`NoTurnExecutedWhilePausedOrDeleted`), that a paused backlog is never lost (`NoAcceptedLost`) and drains in order on resume (`LaneFifo`, `ResumedBacklogDrains`), that a deleted deployment incarnation's inbox is eventually purged even when purges fail and are retried (`DeletedScopePurged`), that a redeploy after delete never dispatches the old incarnation's entries (`NoStaleIncarnationDispatch`) while a late purge never touches the new one (`NoAcceptedLost`), and eventual cluster convergence (`EventualMultiOrgConvergence`) across Postgres `LISTEN/NOTIFY` drops + background registry polling (71,284 distinct states). `scripts/verify_persistence_tla.py` also requires a counterexample for each fence removed (`no_status_fence`, `no_gen_fence`), for skipping the purge on delete, for dropping the backlog on pause, and for scoping the inbox by the bare org id instead of the incarnation (`org_scope`).
- `specs/tla/ReentrantRebase.tla` models `TurnSession`'s suspend → rebase → resume protocol for reentrant turns, with interleaved turns, concurrent redeliveries of the same envelope, turns with up to two suspension points and rollbacks at any segment. It proves that no `+=` is lost (`NoLostAdd`), plain writes made before a suspension are applied by the commit (`PreYieldWriteSurvives`), the staged outbox is released only by the commit, exactly once (`OutboxOnlyOnCommit`), no envelope is applied twice (`NoDoubleApply`), and every suspended turn finishes (`AllTurnsFinish`). `scripts/verify_persistence_tla.py` also requires TLC to refute five broken variants: resuming on the stale draft, rebasing without the recorded `+=` additions, forgetting writes recorded before an earlier suspension, skipping the processed-id check on rebase, and releasing the outbox at a suspension point.

### Apalache (`--backend apalache`)

`SymbolicBackends.EmitTypedTlaModule` emits a Snowcat-typed TLA+ module (`--emit-tla <dir> --backend apalache`): `mailboxes` is a record of per-message-type bag channels (plus dedicated approval and timer/reminder tick channels), agent activation turns are tracked in a top-level `turn: Int` envelope field instead of patching `_ao_turn` into payloads, reentrant `suspended` turns are split per yield point with uniform outbox records, and every `VARIABLE` carries a Snowcat `\* @type:` annotation. The emitted module uses only standard TLA+ and is differentially fuzzed against BFS and TLC in `EngineDifferentialFuzzTests`. `aorg verify --backend apalache` and `aorg build --backend apalache` invoke `apalache-mc check` when installed on `PATH` (and fail closed when `apalache-mc` is missing). Because `apalache-mc check` performs bounded symbolic model checking (default `--length`), Apalache runs are always recorded with `exhaustive: false` in proof certificates and never mint `strict_formal` alone.

---

## Cross-language golden conformance

To keep the .NET and Python runtimes bit-for-bit identical without maintaining two compilers:

```bash
# Export golden OrgStepKernel vectors from .NET
aorg conformance examples/SimpleSupportDesk/desk.aorg -o src/langgraph/tests/fixtures/desk.conformance.json

# Replay and assert identical state fields, outcomes, and idempotency keys in Python
cd src/langgraph && .venv/bin/pytest -v
```

---

## Testing the verifiers

### Engine differential fuzzing

`tests/AutoOrg.Tests/Fuzz` generates small random specs (seeded and deterministic) and checks that the BFS checker with and without reductions, TLC, and the runtime replay agree on each: same verdict, same violated property, and the same counterexample length. When two properties are violated, each engine must also fail the other's property checked alone. A safety counterexample that doesn't reproduce on the runtime has to be explained by a documented replay difference (see [Replaying counterexamples on the runtime](#replaying-counterexamples-on-the-runtime): a voluntary agent escalation after emitting, or another actor invariant's live guard rolling back an earlier turn). `EngineDifferentialFuzzTests` runs a fixed set of seeds; set `AORG_FUZZ_SEEDS=<count>` (optionally `AORG_FUZZ_START` and `AORG_FUZZ_REPORT=<absolute path>`) to run more:

```bash
AORG_FUZZ_SEEDS=1000 dotnet test tests/AutoOrg.Tests --filter FullyQualifiedName~EngineDifferentialFuzzTests.EnvironmentSeeds
```

TLC explores the same derived value domains as the BFS checker, so agreement between them can't reveal a domain that skips a reachable violation. Many generated specs therefore carry a *domain probe*: a condition built from constructs whose domains are easy to get wrong (two values compared with an offset, `size`/`len`/`count`, `abs`, a judge output compared with a state field, a tight extern `ensures`, Bool/enum/Hash bounds). When BFS passes a spec, `RandomRuntimeWalker` runs random concrete executions on `OrgStepKernel` with values drawn independently of the derived domains (the spec's literals and their neighbours, small and large numbers, strings of many lengths) while staying inside the verified scope; none of them may break an invariant. Walks resolve decisions with each `tunable` fixed at one of its envelope points, charge pre-commit and irreversible tool spend (so `correlation_cost` invariants are checked too), follow guard-blocked turns, and park reentrant turns at a pre-commit effect to resume them later rebased onto the latest state. Under `AutoDomains: {false}` they draw explicitly bounded payload fields from their bounds only. Generated specs may also carry a TLA+ *parity block* (`SpecFuzzer.ParityBlock`): an actor keyed by a `Str` field mixing `Int`/`Float` arithmetic, table decisions with tunables, `utility` scores, string operations, large `Float` values, irreversible spend before a guard, and reentrant set updates. A *type probe* (`SpecFuzzer.TypeProbe`) adds value-representation cases: `Float` regions narrower than a micro-unit, string literals equal to the domains' placeholder names, an `Int` emitted into a `Float` field, and an `Int` bound beyond int32. BFS and TLC must agree on every construct; the only TLC result accepted without a verdict is its refusal (an exactness or 32-bit range error) of a type probe whose values TLA+ can't represent. Walks also send `Int` payloads beyond int32 now and then, which the runtime boundary must reject.

A second independent oracle is TLC itself run with *brute-force domains* (`BruteForceDomains`, passed to `TlaEmitter.EmitTlaModule`/`TlcRunner.VerifyOrgSpec` as an `ITlaValueDomains`) instead of the derived ones. They come from a plain scan of the spec's literals, never from `ValueDomains`: `Int` is -3..3, every numeric literal rounded down and up with its ±1 neighbours, and the int32 edges (min+1, min+2, max-1, max; left out on a rerun if TLC's 32-bit arithmetic overflows on them); `Float` is the multiples of 0.25 in -2..2 plus every literal and its ±0.001 neighbours; `Str` is `""`, `"a"`, `"b"`, `"ab"`, `"ba"`, `"abc"`, `"aaaa"`, every string literal, and a string of each length a non-negative integer literal ±1 names; `Bool`, every enum value, `H1`–`H3` for `Hash`, and judge probabilities at multiples of 0.1 plus each literal in [0, 1] and its ±0.001 neighbours. They stay inside the verified scope exactly like the random walks: `Id` fields and fields an actor is keyed by keep the checker's key universe, `bounds` values are added, `AutoDomains: {false}` fields take only their bounds, and bounded extern/tool results only their bounds; extern results still include the `ensures` boundary neighbours. To keep TLC finishing, the widest of four levels whose enumerated payload and judge-cell sets have at most 160 elements is used (narrower levels shrink the ranges and drop the int32 edges), a TLC timeout (`AORG_FUZZ_ORACLE_TIMEOUT`, default 60 s) falls back to the narrowest level, and specs that still don't fit or finish are reported as skipped. When BFS passes a spec and this TLC run finds a violation, that is a false pass: `BruteForceOracle` shrinks the spec greedily (dropping blocks, lines and `bounds` entries and lowering numeric bounds while BFS still passes and TLC still finds the same violation) and reports the minimized spec with TLC's counterexample. A violation the oracle finds only because no brute-force extern result satisfies `ensures` is reported as inconclusive. The fixed seeds always run the oracle (with a 10 s TLC budget; `AORG_FUZZ_BRUTEFORCE=0` turns it off); set `AORG_FUZZ_BRUTEFORCE=1` to run it on environment seeds, whose report then lists how often it ran, passed, was skipped, met values TLA+ can't represent, errored and found a false pass:

```bash
AORG_FUZZ_BRUTEFORCE=1 AORG_FUZZ_SEEDS=1000 AORG_FUZZ_REPORT=$PWD/fuzz.txt dotnet test tests/AutoOrg.Tests --filter FullyQualifiedName~EngineDifferentialFuzzTests.EnvironmentSeeds
```

### Prover soundness fuzzing

`tests/AutoOrg.Tests/InductionDifferentialFuzzTests.cs` checks `aorg prove` against the real runtime kernel:

1. It generates random specs inside the fuzz-validated fragment (`InductionFuzzFragment`): one or more keyed or singleton, optionally reentrant actors, optional agents as senders, timers and reminders (`on timer`/`on reminder`, `schedule_timer`/`cancel_timer`, `schedule_reminder`/`cancel_reminder`), multi-domain assume/guarantee contracts (including cyclic A/G), guards, `Int` arithmetic at the int32 edges, `Float`/`Double` arithmetic up to overflow to ±∞, `Double`/`Decimal`/`Int64` message fields, strings and bools used as numbers, defaults that don't match their declared type, actors sometimes listed under a domain's `agents:`, first/unique/utility/collect/protocol decisions with tunables, judges, externs with `ensures`, pre-commit and irreversible tool calls, `stash_until`, approvals and actor-to-actor, actor-to-agent, and external emits.
2. It runs `aorg prove` on each spec.
3. Every invariant, suggested lemma, guarantee and discharged assumption reported as proven is checked against many random executions of `OrgStepKernel`. These use demonic payloads (all delivered envelopes — external, agent-emitted, and actor-to-actor — coerced by declared type through the runtime boundary, rejecting payloads their declared types cannot hold, as the runtimes do), scheduled timer/reminder ticks, judge, extern and tool results, random tunable overrides, stash replays, duplicate envelopes, and reentrant interleavings rebased exactly as the engine does. The kernel runs without its own invariant rollback, so proofs cannot lean on it.
4. A break is a false proof. It is shrunk to a minimal spec and printed with the runtime trace.

The generator mixes memory writes, escalations and role-set updates into random handlers. A focused generated family checks proved invariants across repeated approvals by two roles. The fuzzer samples arbitrary approval requests and uses the runtime's `ActorStateCodec.Materialize` to construct the replies. Tests observe committed `append`, `curate` and `escalate` entries on both branches, compare `size`/`len`/`count` on strings and sets against concrete lengths and distinct counts, and exercise `is_empty`/`non_empty`/`not_empty`. Both the solver and the kernel must refute deliberately false zero-size and single-approver claims.

This checks actor state around outbox effects, **not** downstream memory persistence, escalation delivery or the synthetic correlation-level `escalated` flag. The solver models string length as an arbitrary nonnegative integer, not exact string contents. Skipped or inconclusive obligations are not evidence of agreement.

The test runs whenever a solver is available. The budget is set with `AORG_FUZZ_SPECS` (default 24), `AORG_FUZZ_SEED`, `AORG_FUZZ_RUNS` (executions per spec, default 150), `AORG_FUZZ_STEPS`, `AORG_FUZZ_PARALLEL` and `AORG_FUZZ_REPORT`:

```bash
AORG_FUZZ_SPECS=2000 AORG_FUZZ_SEED=11 dotnet test tests/AutoOrg.Tests --filter InductionDifferentialFuzz
```

---

## What is machine-proven about the verifier itself

The fuzzers above test the engines against each other and against the runtime. The reasoning rules the engines rely on are also proven in TLA+ and checked by the TLA+ Proof System (`tlapm`) in `specs/tla/proofs/`. The `tlaps-proofs` CI job reruns the checks whenever a proof changes. Each module models the abstract structure a rule depends on, not the `.aorg` language, and states as explicit assumptions what the C# code establishes. [`specs/tla/proofs/README.md`](https://github.com/danielgerlag/auto-org/blob/main/specs/tla/proofs/README.md) maps every theorem to the code and lists its assumptions.

| Rule | Used by | Theorem |
| :--- | :--- | :--- |
| Per-key induction: if every turn, split at its suspension points and resumed on an arbitrary invariant state with its writes rebased, preserves `Inv`, every interleaving does | `aorg prove` | `PerKeyInduction.Soundness`, plus `RebaseIdempotent`, `RebaseFrame` and `RebaseNoLostAdd` for `TurnSession.RebaseState` |
| Circular assume/guarantee, under exactly the prover's gate (every allowed sender is an actor or agent of a peer domain exporting the message), agent check and discharge | `aorg prove` | `AssumeGuarantee.Soundness` |
| Ample sets per correlation key (safety only, pending-count-neutral steps only, cycle proviso) preserve verdicts | BFS checker | `PartialOrderReduction.VerdictPreserved` |
| One state per renaming of interchangeable `Id`s preserves safety and liveness verdicts | BFS checker | `SymmetrySafety.NoMissedViolation`, `NoMissedFailure`, `SymmetryLiveness.Lift`/`Project` |
| The fair-SCC check reports a violation of `eventually P` iff the TLA+ spec with per-class weak fairness admits a fair behaviour that never satisfies P | BFS checker | `FairSccLiveness.FairSccCorrect`, `LivenessVerdict.Verdict` |

The kernel's suspend → rebase → resume protocol is model-checked with TLC in `specs/tla/ReentrantRebase.tla` (see [External TLA+ and TLC verification](#external-tla-and-tlc-verification-backend-tlc)).

What remains trusted:

- **The step from C# to model.** Each assumption names the code that establishes it, for example `Select`'s checks for partial-order reduction or `SymmetricIds`' syntactic checks for symmetry. The C# itself is not proven to meet them.
- **The symbolic encoding.** That `SymbolicEncoder` encodes handler semantics faithfully is tested by prover soundness fuzzing, not proven.
- **Derived value domains.** `ValueDomains` is tested by the random runtime walker and the brute-force TLC oracle, not proven. A proof of the region-coverage argument behind it is not attempted.
- **Runtime facts the contracts rest on.** Sender names are authentic, agents emit only their declared routes, and payloads carry values of their declared types.
- **The tools themselves.** The SMT solver, TLC and `tlapm` are trusted, and 128-bit state fingerprints are assumed not to collide.
