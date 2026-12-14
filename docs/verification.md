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

If a safety `invariant` holds under this exploration, no prompt injection, jailbreak, hallucination, or model upgrade within the agent's declared capabilities can violate it **within the verified scope**: the derived value domains plus the count bounds (`MaxAgentSteps`, `MaxWorldInputsPerKey`, `MaxAgentEmitsPerActivation`, `MaxMailboxes`, keys in `Id`). Scope limits that actually cut exploration short are printed as `Bound:` warnings. Enforcement lives in deterministic actor topology and `OrgFabric` gates, not in prompt wording.

### What a PASS does and doesn't mean

- Value domains are auto-derived from the constants your spec compares against, so `bounds` can't hide a boundary (for example `amount_usd: {25, 500}` no longer skips the `(50, 100]` region). See [Bounds and auto-derived domains](/language/verification-and-enterprise#bounds-and-auto-derived-domains). Arithmetic on derived values (sums, differences) is tracked approximately and reported as a warning.
- The result is bounded: longer input sequences, more agent steps, or more keys than the declared scope aren't explored.
- A property can pass vacuously. `aorg verify` reports handlers, branches, and decision rows that were never exercised, and invariants whose `implies` antecedent never held. Use `--fail-on-vacuity` in CI.
- The built-in BFS checker and the TLA+ emitter share the same domains, agent model, bound defaults, message routing (the runtime's `keyed_by` rule) and [fairness classes](/language/verification-and-enterprise#fairness), but the BFS checker has the coverage report.

### How the BFS checker explores

- **One semantics.** Every actor, timer, reminder and resumed reentrant turn runs through `OrgStepKernel`, the same step kernel the .NET runtime uses. The checker only supplies what the runtime gets from the outside world: each judge cell, tool return, extern result (within its `ensures`) and decision output across the `tunable` envelope. A reentrant turn may also park at a judge, tool or extern call while other turns interleave, then rebase onto the latest state, exactly like the runtime. The kernel's live invariant rollback is switched off so the violating state is reported instead.
- **Counterexamples are replayable.** Each trace step carries a structured event (`VerificationStep.Event`), which `--emit-test` turns into a runtime test.
- **Liveness traces are lassos.** A `temporal` failure either ends in a state where nothing fair is left to do, or shows a prefix plus a loop (`VerificationReport.LoopStartIndex`; `aorg verify` prints `-- loop: steps N-M repeat forever --`). The loop is weakly fair: every class enabled throughout it is also taken on it.
- **Fingerprints and parent pointers.** Visited states are stored as 128-bit fingerprints with a parent pointer; traces are rebuilt by re-running the path.
- **Reductions.** `aorg verify` prints each reduction it applied as `[REDUCE]`, and `VerificationReport.Reductions` lists them. Each keeps the result exhaustive for the reported verdict:
  - *Symmetry*: when nothing in the spec can tell the `Id` values apart (no literal, bound or derived domain names one of them, they have the same length and aren't numeric, and no function builds new strings from them), states that differ only by renaming them are explored once. It applies to invariants, temporals and coverage.
  - *Partial order*: for verify blocks without `temporal` or global invariants, whose actors all share one `keyed_by` field that every message carries first and every emit copies, a state may explore just one key's steps when they commute with everything else (no agent, world input or approval steps, the pending-message count is unchanged, that key has no pending approval or remaining world input, and nothing closes a cycle). Per-instance invariants, coverage and vacuity are preserved. It's skipped when symmetry applies.
  - Turn either off with `SymmetryReduction: {false}` or `PartialOrderReduction: {false}` in `bounds`.

The model provider is not part of that proof. `contract_sha256` and `law_sha256` hash the `.aorg` spec (including the tier *name* an agent declares). `provider`, `deployment`, region, and judge `mode` live in `bindings/aorg.<env>.toml`. Switching a tier from Foundry to Bedrock does not change the sealed bundle and does not require a new attestation. Bedrock's `constrained_token` judge returns values inside the domain the checker already quantifies over: noul `0` or `1`, one declared choice, or one score index.

---

## Four verification layers

| Layer | Engine | What it proves |
| :--- | :--- | :--- |
| 1. Static and taint analysis | `AutoOrg.Core.StaticAnalyzer` | Policy tool firewalls (`AORG001`), `Restricted` memory non-interference (`AORG003`), two-phase irreversible return bans (`AORG012`), and tool op arity checks (`AORG013`/`AORG014`). |
| 2. Continuous `tunable` and SMT proofs | `DecisionIntervalProver` (C#) and Z3 SMT (`autoorg.z3_verifier`) | Universal completeness and mutual exclusion across every real value inside `tunable(default, min..max)`, plus unbounded integer monotonicity and symbolic BMC over `(-∞, +∞)`. |
| 3. Bounded state-space model checking | `AutoOrg.Verify.OrgModelChecker` (BFS) and `TlaEmitter` (`.tla` + `.cfg`) | Safety (`invariant`), progress (`temporal`), race conditions, TOCTOU stale-approval slips, and causal `stash_until` ordering within the verified scope, emitting minimal step-by-step counterexample traces plus a coverage and vacuity report. |
| 2. Continuous `tunable` and SMT proofs | `DecisionIntervalProver` (C#) and Z3 SMT (`autoorg.z3_verifier`) | Universal completeness and mutual exclusion of decision tables across every real value inside `tunable(default, min..max)`. |
| 3. Exhaustive state-space model checking | `AutoOrg.Verify.OrgModelChecker` (BFS) and `TlaEmitter` (`.tla` + `.cfg`) | Safety (`invariant`), progress (`temporal`), race conditions, TOCTOU stale-approval slips, and causal `stash_until` ordering **within the finite `bounds`**, emitting minimal step-by-step counterexample traces. |
| 4. Unbounded inductive proofs (`aorg prove`) | `AutoOrg.Verify.Induction.InductiveInvariantProver` + an SMT solver | Per-actor `invariant`s for **all keys, all payload values and all interleavings** (no `bounds`), assume/guarantee message contracts between domains, counterexamples to induction with solver-checked strengthening lemmas, and real-bug traces from the initial state. |

---

## Unbounded proofs (`aorg prove`)

Layer 3 is exhaustive but bounded: `bounds { amount: {40, 250} }` checks two amounts. `aorg prove` removes the bounds.

```bash
aorg prove examples/SimpleSupportDesk/desk.aorg
aorg verify examples/EnterpriseOrderFlow/order-flow.aorg --backend induction   # bounded checks, then unbounded proofs
```

```text
[PROVE]  SimpleSupportDesk — unbounded proofs (solver: z3 (/usr/local/bin/z3))
[INDUCT] RefundGateActor.HighRefundRequiresManager: PROVED Inductive: holds for all keys, all message payloads and all interleavings (3 handler(s)).
[OK]     1/1 obligation(s) proven unboundedly; 0 property(ies) bounded-only (1 solver queries, 570ms).
```

### How it works

Every keyed actor instance processes one turn at a time, so a state predicate `Inv` over one instance (`invariant N: always forall g in Actor: ...`) holds in every reachable state if

1. it holds in the initial state (field defaults), and
2. for every handler, `Inv(s) ∧ handler(s, msg) ⇒ Inv(s')`.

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

Numbers follow the runtime's types exactly: `Int` values are 32-bit two's-complement bit-vectors (`int + int` is checked, and an overflow rolls the turn back; only subexpressions the runtime actually evaluates count, so `||`, `&&`, `implies` and decision rows short-circuit as at runtime), `Float`, judge and tunable values are IEEE-754 doubles with round-to-nearest-even arithmetic, and mixed arithmetic happens in doubles; numeric `==` uses the runtime's `1e-9` tolerance. Strings are compared only for equality (string contents produced by other functions are arbitrary).

Trust assumptions, stated explicitly:

- Message fields carry values of their declared types (`Int` fields hold 32-bit integers). Agent emits are coerced to the declared schema; the generic HTTP ingress does not yet reject, for example, `50.5` for an `Int` field.
- Judge drivers return every declared question (values are unconstrained), and tool/`extern fn` adapters return values of the declared return type.

Some inputs are handled conservatively instead of trusted:

- Actor `emit`s are type-checked against the message declaration. If any actor emits a message with a missing argument or a mismatched field type, its guarantees are `UNSUPPORTED` and every handler of that message is untrusted.
- `Set<...>` message fields are delivered as JSON lists rather than sets, so proofs that read them are `UNSUPPORTED`.
- `ApprovalGranted` from a role carries only the key field, `role` and `payload_hash`; other declared fields are `UNSUPPORTED`, and if an actor or agent shares a role's name, no approval constraints are assumed.
- A whole-number `Float` may arrive as an `int`, so `-x` at `-2147483648` may yield either sign.
- A predicate whose evaluation overflows does not hold.
- `migrate` blocks are not checked against invariants.

Everything else is an over-approximation of the runtime: turns that the runtime rolls back (failed `require`/`stash_until`/`ensures`, evaluation errors) leave the state unchanged and are pruned or replaced by unconstrained values. Proofs are as strong as the solver: every UNSAT is checked against a satisfiable encoding, and `AORG_SMT_LOG=<file>` records every SMT-LIB2 command so obligations can be re-checked with another solver.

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

Otherwise the result is `NOT INDUCTIVE` with the CTI. Optional external proposers (for example an LLM) can add candidates with `--propose-cmd "<command>"`: the command receives the actor, its fields, the invariants and the CTI as JSON on stdin and prints one `.aorg` expression per line. Proposals are parsed, encoded and solver-checked like every other candidate — never trusted.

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
- Circular contracts are allowed: guarantees are per-message safety predicates, so mutual assumptions compose soundly by induction over message causality.

Legacy tag-only `assumes: [X]` / `guarantees: [X]` keep working for `aorg verify`; `aorg prove` treats `assumes: [X]` as the predicate of a peer `guarantee X: ...` when one exists, and otherwise reports the tag as not semantically checked.

### What stays bounded

`aorg prove` reports these as bounded-only (covered by layer 3): global `always <expr>` invariants over `correlation_cost`/`correlation_tokens`, `temporal` (`eventually`) liveness properties, and invariants that use constructs the encoding does not support (for example `<var>.escalated`) — those are reported as `UNSUPPORTED`, never as proven.

### Solver

The .NET verifier has no native dependency: it emits SMT-LIB2 and drives a solver process. It uses, in order, `AORG_SMT_SOLVER` (path to `z3`, `cvc5` or a Python with `z3-solver`; `none` disables), `z3` on `PATH`, `cvc5` on `PATH`, then a Python on `PATH` with `pip install z3-solver`. Without a solver `aorg prove` fails with an explicit `UNAVAILABLE` result — it never reports a pass.

### How the prover itself is tested

`tests/AutoOrg.Tests/InductionDifferentialFuzzTests.cs` checks the prover against the real runtime kernel:

1. It generates random specs: keyed and reentrant actors, guards, `Int` arithmetic at the int32 edges, `Float` arithmetic, first/unique/utility decisions with tunables, judges, externs with `ensures`, pre-commit and irreversible tool calls, `stash_until`, approvals and guarded emits.
2. It runs `aorg prove` on each spec.
3. Every invariant, suggested lemma and guarantee reported as proven is checked against many random executions of `OrgStepKernel`. These use demonic payloads, judge, extern and tool results, random tunable overrides, stash replays, duplicate envelopes, Floats delivered as ints, and reentrant interleavings rebased exactly as the engine does. The kernel runs without its own invariant rollback, so proofs cannot lean on it.
4. A break is a false proof. It is shrunk to a minimal spec and printed with the runtime trace.

The test runs whenever a solver is available. The budget is set with `AORG_FUZZ_SPECS` (default 24), `AORG_FUZZ_SEED`, `AORG_FUZZ_RUNS` (executions per spec, default 150), `AORG_FUZZ_STEPS`, `AORG_FUZZ_PARALLEL` and `AORG_FUZZ_REPORT`:

```bash
AORG_FUZZ_SPECS=2000 AORG_FUZZ_SEED=11 dotnet test tests/AutoOrg.Tests --filter InductionDifferentialFuzz
```

---

## Example: catching a stale-approval TOCTOU bug in 10 ms

When `MergeGateActor` in `examples/MiniSoftwareFactory/flawed-factory.aorg` forgets to reset `review_ok = false` on a new patch revision, `aorg verify` prints a 5-step counterexample trace:

```text
VIOLATION: [SafetyInvariant] HashIntegrityInProd
  Step 1: [World:IssueReporter] emit InboundIssue(task_id=T1) -> CoderAgent
  Step 2: [Agent:CoderAgent] nondet emit PatchSubmitted(task_id=T1, diff_hash=H1) -> MergeGateActor
  Step 3: [MergeGateActor[T1]] on PatchSubmitted [run_dotnet_tests=>Passed] (ci_hash=H1)
  Step 4: [Agent:AdversarialReviewerAgent] nondet emit ReviewVerdict(diff_hash=H2, approved=True) -> MergeGateActor
  Step 5: [MergeGateActor[T1]] merged=True with merged_hash=H1 != reviewed_hash=H2
```

### Replaying counterexamples on the runtime

`aorg verify <spec.aorg> --emit-test <dir>` turns each safety or temporal counterexample into a regression test. For every such failing verify block it writes:

- `<Org>_<Verify>.replay.json`: the violated property, the failure kind, the spec (its path relative to the JSON file, its SHA-256, and its source), and every trace step with its structured event (world input, actor turn and the pre-commit effect results it got, agent emit or escalation, timer or reminder tick, approval decision).
- `<Org>_<Verify>_CounterexampleTests.cs`: one xUnit test that replays the scenario and asserts the property holds. It fails while the bug reproduces and passes once the spec is fixed. Keep it next to the JSON file in a test project that references `AutoOrg.Cli`.

`aorg replay <scenario.replay.json>` runs the same replay from the terminal and prints a step log. It exits `1` when the violation reproduces and `2` when the replay can't decide.

The replay runs the spec on the real `OrgFabricEngine`, not the checker:

- World inputs and ticks are submitted in trace order, in one correlation. A world input the checker left pending while later steps ran is submitted at the step that delivers it. Inside each cascade the runtime picks its own delivery order.
- Agents are scripted models behind the runtime's harness. Each activation calls its real `emit_*` tools with the recorded payloads, so key pinning, ACLs, and `max_turns` apply. Tool spend is replayed as calls to the agent's most expensive priced tool, and each emit reports the `AgentStepTokens` bound priced at `AgentStepCostUsd`, so correlation budgets add up the way the checker counts them. A `max_agent_steps` escalation idles until the harness trips `max_turns`.
- Actor judges, pre-commit tools, and externs return the recorded values in kernel request order. Decision tunables recorded with the trace become the runtime's tunable overrides. Approvals follow the recorded approve, reject, or SLA escalation; an approval the trace grants after later inputs is parked and granted at its own step, the way `aorg-server` resolves a deferred decision. Inputs the checker delivered before a suspended reentrant turn resumed, and that the runtime hasn't received yet, are delivered while that turn waits on its effect.
- Safety invariants are checked after every committed actor state. When the kernel's live invariant guard rolls back the violating turn, that counts as reproduced. Temporal properties are checked once the runtime goes quiescent.

What it can't reproduce, and reports as a divergence or an inconclusive result:

- Interleavings the runtime doesn't allow. Messages from actors and agents are delivered in the runtime's order; only world inputs and ticks can be interleaved into a suspended reentrant turn.
- Checker shortcuts the runtime doesn't take. The checker's global `MaxAgentSteps` cap is replayed through the agent's own `max_turns`. A budget escalation happens after the runtime records the step's cost, not before. An agent that escalates after emitting doesn't escalate on the runtime. A dropped message raises an ACL deny that stops the rest of its cascade.
- A lasso (cycle) witness for a temporal property is replayed once; the replay only shows the property is still false when the runtime goes quiescent.
- `MailboxLimitExceeded`, `StateLimitExceeded`, and `Vacuity` are checker bounds, not runtime properties, so `--emit-test` skips them and `aorg replay` reports them as inconclusive. So is a trace whose steps carry no structured event.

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

Read it bottom-up: the guard on line 7 is the one that let the bad payment through, so either tighten it or add the missing `request_approval`. A `✗ ... BLOCKED` guard explains steps that consumed a message without effect, which is often the cause of a `temporal` (liveness) violation.

- `--trace-json <file>` writes the same trace as JSON (`counterexampleTrace[*].state`, `changes`, `guards`, `consumed`, `sent`, `node`, `location`, plus `initialState` and `violation`) for CI artifacts and tools.
- `aorg viz <spec.aorg>` on a failing spec opens a **Counterexample** tab that animates the trace on the organization graph. Each step lights up the acting node, animates the consumed and sent messages, and shows the guards and state diff. The violating actor turns red on the final step.
- The VS Code extension (`aorg lsp`) model-checks every `verify` block when a file is opened or saved. The violated invariant gets an error squiggle with every step attached as related information. The guards that let the final step through get an information squiggle showing their values. The editor run is capped at 20,000 states; a larger space gets a warning to run `aorg verify`.
- With `--backend tlc`, TLC's error trace is parsed and mapped to the same `.aorg`-level steps: `World_*`, `Actor_*_H*`, `Agent_*`, and `Human_Approval_Step` actions become principals and actions, `actor_*` and `mailboxes` become structured state, and `Inv_X` becomes invariant `X`. Pass `--verbose` to also print TLC's raw output. TLC traces carry state diffs and source lines but no guard values, because TLC does not report which guard was evaluated.

---

## Spec mutation testing: do your invariants have teeth?

A passing proof only means something if the properties would fail for a wrong implementation. `aorg mutate` checks this by making small, plausible bugs in the spec's *implementation*: actor handler bodies and decision-table rows. `verify` blocks, bounds, and properties are never mutated. Each mutant goes through the same pipeline as `aorg verify`: static analysis, decision proofs, domain composition, and model checking.

```bash
aorg mutate examples/SimpleSupportDesk/desk.aorg
aorg mutate my-org.aorg --operators drop-require,drop-request-approval --json
aorg verify my-org.aorg --mutate --allow-survivors   # report only, exit 0
```

| Operator | Mutation |
| :--- | :--- |
| `drop-require`, `drop-stash-until` | Remove a guard. |
| `drop-request-approval`, `drop-emit`, `drop-escalate`, `drop-assign` | Remove a governance or effect statement. |
| `negate-if` | `if c` → `if !(c)`. |
| `relational-boundary` | `<` ↔ `<=`, `>` ↔ `>=`. |
| `relational-invert` | `<=` → `>=`, `<` → `>`, `==` ↔ `!=`. |
| `swap-logical` | `&&` ↔ `\|\|`. |
| `off-by-one` | Integer literal `n` → `n+1` and `n-1`. |

A mutant is **killed** when any check fails (for example `by V.ManagerOver100`). It **survived** when everything still passes: no property can tell the mutated behavior apart from the original. Each survivor comes with a hint. For example, a surviving `relational-boundary` or `off-by-one` mutant usually means the `bounds` never exercise the boundary value, and a surviving `drop-require` means no invariant depends on that guard. Mutants that exhaust the state budget are reported as **inconclusive**. The score is killed / (killed + survived). The command exits 1 when any mutant survives, so it can run in CI; pass `--allow-survivors` to only report.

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

## Proof-carrying bundles: certificates and trust

`aorg build` seals a **proof certificate** into every `OrgBundle`. Under `ProofPolicy.StrictFormal` a runtime never trusts an unsigned tier claim: it accepts a bundle only when either

1. the attestation's DSSE envelope is signed by a **trusted key** and the signed certificate proves *this exact bundle*, or
2. the runtime **re-verifies on load**: it re-runs the exhaustive BFS model checker on the spec (milliseconds for typical specs) and gets a certificate with zero strict-formal blockers.

`ProofPolicy.DevBfs` still accepts the unsigned summary (`tier`, `passed`) for local development. If an unsigned certificate is present, it must name the bundle's own `contractSha256`/`lawSha256`.

### When is a proof `strict_formal`?

The tier is derived, never chosen. A certificate is `strict_formal` only when every rule below holds. Runtimes re-check these rules from the signed fields, so a trusted signer can't sign its way past them:

| Rule | Why |
| :--- | :--- |
| `passed` and `exhaustive` are true. | Every `verify` block was explored to a fixpoint by an exhaustive engine. The BFS checker fails closed when it hits its state limit, so a truncated run never passes. |
| `coverage.verifyBlocks > 0` and `coverage.propertiesChecked > 0` | A spec with no `verify` block, or no `invariant`/`temporal`, is a **vacuous** proof. It still builds, but only as `dev_bfs`. |
| `coverage.truncated == false`, `coverage.vacuousProperties == []` | No partial exploration and no property that holds only vacuously. |
| `coverage.decisionsSkipped == 0` and no engine has `decisionsSkipped > 0` | `--backend z3` reports every decision table it couldn't encode. A skipped table blocks `strict_formal`. |
| Every `properties[].result == "proved"`, one result per checked invariant/temporal | Per-property results are recorded. |
| Every requested engine (`engines[].required`) completed and passed. | `--backend z3` without an installed solver, or with nothing it could check, doesn't count as having run. |

`--backend apalache` runs `apalache-mc check` with its default bounded length. It's recorded as a non-exhaustive cross-check (`engines[].exhaustive = false`). A strict tier comes from the exhaustive BFS run, not from Apalache. `--backend tlc` adds an exhaustive TLC run.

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
                "externalEmits": ["Client:Pay->PayActor"], "invariants": ["NonNeg"], "temporals": [] } ],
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

The manifest carries it as `attestation.certificate`, an unsigned, readable copy that `StrictFormal` ignores. It also carries `attestation.envelope`, a [DSSE](https://github.com/secure-systems-lab/dsse) envelope (`payloadType: application/vnd.in-toto+json`) whose payload is an [in-toto Statement v1](https://github.com/in-toto/attestation). The statement's subjects are `<org>@<version>/ir`, `/contract`, and `/law` with their SHA-256 digests, and its `predicate` is the certificate. Signatures are ECDSA P-256 over SHA-256 of the DSSE pre-authentication encoding, DER-encoded. `keyid` is the SHA-256 of the signer's DER SubjectPublicKeyInfo.

### What a runtime checks under `StrictFormal`

1. Recompute `contractSha256` (and, in `.NET`, `lawSha256`) from the IR.
2. Verify a DSSE signature against a trusted key, then read only the signed payload.
3. Require the signed certificate's `contractSha256`, `lawSha256`, `irSha256`, and `abstractionSha256` to match the bundle. `irSha256` covers everything the runtime executes, so editing the IR and recomputing `contractSha256`/`lawSha256` still fails. `abstractionSha256` covers the `verify` bounds, which `law_sha256` intentionally excludes. Widening or narrowing a bound invalidates the certificate without changing the law hash used for hot-swap.
4. Require `tier == "strict_formal"` and zero blockers (table above).

`irSha256` and `abstractionSha256` use a canonical JSON form that both runtimes compute identically:

- Object keys are sorted by UTF-16 code units, and duplicate keys are rejected.
- Strings use minimal escaping (`\" \\ \b \f \n \r \t`, other control characters as `\u00xx`).
- Integers, and integral doubles below 2^53, are written as plain integers.
- Every other number is written as `<shortest-round-trip digits>e<exponent>`, for example `0.1` → `1e-1`.

A manifest with duplicate top-level properties is rejected so the hashed `ir` is the executed `ir`.

### Signing and trusting keys

```bash
aorg keygen -o ci/aorg-proof                 # ci/aorg-proof.key.pem (keep secret), ci/aorg-proof.pub.pem
aorg build org.aorg --sign-key ci/aorg-proof.key.pem --strict    # or AORG_PROOF_SIGNING_KEY=...
aorg verify-bundle org.orgir.json --trusted-key ci/aorg-proof.pub.pem
```

`--strict` fails the build unless the certificate is `strict_formal`, and prints the blockers if it isn't.

Runtimes trust public keys from `AORG_PROOF_TRUSTED_KEYS`, a path-separator-delimited list of PEM files or directories of `*.pem`. You can also pass them explicitly:

| Runtime | Trusted keys | Re-verify on load |
| :--- | :--- | :--- |
| `aorg-server` | `--trusted-key <pem\|dir>` (repeatable) or `AORG_PROOF_TRUSTED_KEYS` | On by default. Disable with `--no-proof-reverify` or `AORG_PROOF_REVERIFY=false`. |
| `.NET` library | `OrgBundle.FromManifestJson(json, ProofPolicy.StrictFormal, new ProofTrustOptions { TrustedKeys = … })`, `OrgFabricEngine(..., proofTrust: …)` | `ProofTrustOptions.None.WithReverification()` (`AutoOrg.Verify`) |
| Python | `verify_bundle_integrity(bundle, "strict_formal", trusted_keys=[pem, …])`, `AutoOrgLangGraphEngine(..., proof_trusted_keys=[…])` | Not available. Python runtimes need a signed certificate. |

In tests, build a strict bundle with `ProofCertifier.Seal(spec, src, ProofCertifier.Certify(spec).Certificate!, testKey)` and trust `testKey`'s public key. Don't hand-construct `ProofAttestation("strict_formal", …)`, because `StrictFormal` ignores it.

---

## External TLA+ and TLC verification (`--backend tlc`)

The repository pins Temurin 21 in `mise.toml` so you can run the official TLA+ TLC model checker locally or in CI.

For `--backend tlc`, `TlaEmitter` compiles the spec to a module in which `mailboxes` is a bag (`Bags` module) of `[src, dst, type, key, payload]` records. `key` follows the runtime's routing rule: the payload's `keyed_by` field, or `"__singleton__"`. `Spec == Init /\ [][Next]_vars /\ Fairness`, where `Fairness` is weak fairness per class (see [Fairness](/language/verification-and-enterprise#fairness)). The `.cfg` always checks `Inv_MailboxLimitExceeded`, which is the TLC counterpart of the BFS checker's `MailboxLimitExceeded`. As in the kernel, a failed `require` consumes the message and changes nothing else (only `stash_until` leaves it pending), and an agent escalation marks the first payload field of the agent's inbound message, the key `<var>.escalated` checks.

`TlcRunner` runs TLC with `-lncheck final`, so like the BFS checker it reports a reachable safety violation before any temporal one. Both report shortest safety counterexamples (TLC only with `workers: 1`; the BFS checker checks invariants when it first reaches a state).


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
- `specs/tla/MultiOrgControlPlane.tla` proves strict cross-tenant isolation (`TenantStateIsolation`), pre-turn version fencing (`NoStaleGenerationExecution`), pause/delete enforcement (`NoTurnExecutedWhilePausedOrDeleted`), and eventual cluster convergence (`EventualClusterConvergence`) across Postgres `LISTEN/NOTIFY` drops + background registry polling (8,513 states, 1,444 distinct, 0 errors).

---

## Differential fuzzing

`tests/AutoOrg.Tests/Fuzz` generates small random specs (seeded and deterministic) and checks that the BFS checker with and without reductions, TLC, and the runtime replay agree on each: same verdict, same violated property, and the same counterexample length. When two properties are violated, each engine must also fail the other's property checked alone. A safety counterexample that doesn't reproduce on the runtime has to be explained by a documented replay difference above (the runtime's delivery order, or an ACL deny that stops a cascade). `EngineDifferentialFuzzTests` runs a fixed set of seeds; set `AORG_FUZZ_SEEDS=<count>` (optionally `AORG_FUZZ_START` and `AORG_FUZZ_REPORT=<absolute path>`) to run more:

```bash
AORG_FUZZ_SEEDS=1000 dotnet test tests/AutoOrg.Tests --filter FullyQualifiedName~EngineDifferentialFuzzTests.EnvironmentSeeds
```
