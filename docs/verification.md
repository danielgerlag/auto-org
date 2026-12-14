---
title: Formal Verification
description: How auto-org proves safety and liveness across LLM agents, judges, tunables, and actors.
---

# Formal verification

## How do you formally verify an LLM organization?

Instead of trying to model billions of floating-point neural weights, `auto-org` models every `agent` as a bounded demonic non-deterministic process:

- An `agent` may emit any value in its declared `emits` schemas, invoke any allowed tool op, or hit `max_turns` and escalate to `escalates_to`.
- A `judge` may return any symbolic threshold-interval cell (`Low` or `High` probability, any `choice` option, low `confidence`, or `Uncertain`).
- A human `role` may `approve`, `reject`, or hit its `sla` `on_timeout`.

If a safety `invariant` holds under demonic exploration, no prompt injection, jailbreak, hallucination, or model upgrade within the agent's declared capabilities can violate it. Enforcement lives in deterministic actor topology and `OrgFabric` gates, not in prompt wording.

The model provider is not part of that proof. `contract_sha256` and `law_sha256` hash the `.aorg` spec (including the tier *name* an agent declares). `provider`, `deployment`, region, and judge `mode` live in `bindings/aorg.<env>.toml`. Switching a tier from Foundry to Bedrock does not change the sealed bundle and does not require a new attestation. Bedrock's `constrained_token` judge returns values inside the domain the checker already quantifies over: noul `0` or `1`, one declared choice, or one score index.

---

## Four verification layers

| Layer | Engine | What it proves |
| :--- | :--- | :--- |
| 1. Static and taint analysis | `AutoOrg.Core.StaticAnalyzer` | Policy tool firewalls (`AORG001`), `Restricted` memory non-interference (`AORG003`), two-phase irreversible return bans (`AORG012`), and tool op arity checks (`AORG013`/`AORG014`). |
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

## External TLA+ and TLC verification (`--backend tlc`)

The repository pins Temurin 21 in `mise.toml` so you can run the official TLA+ TLC model checker locally or in CI:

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
