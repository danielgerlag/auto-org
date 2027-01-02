---
title: Unbounded Proofs (aorg prove)
description: Inductive proofs over all keys and payloads, assume/guarantee contracts, cross-actor conservation, ranked responses, and standalone SMT proof artifacts.
---

# Unbounded proofs (`aorg prove`)


Layer 3 is exhaustive but bounded: `bounds { amount: {40, 250} }` checks those amounts plus the derived boundary values, for the declared number of keys and inputs. `aorg prove` removes the bounds for supported obligations.

```bash
aorg prove examples/SimpleSupportDesk/desk.aorg
aorg verify examples/EnterpriseOrderFlow/order-flow.aorg --backend induction   # bounded checks, then unbounded proofs
```

```text
[PROVE]  SimpleSupportDesk — unbounded proofs (solver: z3 (/usr/local/bin/z3))
[INDUCT] RefundGateActor.HighRefundRequiresManager: PROVED (fuzz-validated fragment) ...
  Declarations: SupportGuarantees.HighRefundRequiresManager
[EFFECT] SupportGuarantees.RefundRequiresApproval: UNSUPPORTED approved_by requires the committed approval ledger; use bounded model checking.
[EFFECT] SupportGuarantees.RefundMatchesRecord: PROVED (fuzz-validated fragment) ...
[EFFECT] SupportGuarantees.OneRefundPerTicket: PROVED (fuzz-validated fragment) ...
FAIL: 3/4 obligation(s) proven unboundedly; 3 fuzz-validated; 1 property(ies) bounded-only ...
```

This example exits nonzero: the approval rule has a bounded proof, not an unbounded one. The symbolic checker retains each call's path and argument values through handler completion. For `at_most_once` it requires a non-reentrant writer, checks the actual key and same-turn exclusion, and proves a Boolean field permanently marks a spent instance across every handler. Unsupported or inconclusive obligations do not count as proof. Non-`approved_by` effect contracts (`invariant` and `at_most_once`) and `effect_hash(...)` expressions are inside the differential fuzzer's allow-list (`InductionFuzzFragment`), while `approved_by` remains bounded-only. Unbounded effect proofs never rescue a vacuous bounded effect certificate.

Options: `--depth N` (real-bug search depth, default 3), `--no-strengthen`, `--learn-clauses`, `--propose-cmd "<cmd>"`, `--timeout-ms N` (default 30000), `--validate-samples N` (default 24; 0 skips [translation validation](#translation-validation)), `--validate-seed S` and `--json`.

`prove --json` retains the obligation status, details and `Covers` declarations. `FuzzValidated` is true or false for proved obligations and null otherwise. `OutsideFragmentReasons` lists structural exclusions when the solver ran, `InferredContracts` lists the [sender contracts](#inferred-sender-contracts) the proofs could assume, and `AssuranceMatrix` holds the [assurance matrix](#assurance-matrix) rows. Fragment membership describes the independent differential tests of the prover, not a score or a claim that this particular spec was fuzzed. `Validation` carries the per-spec [translation validation](#translation-validation) evidence for that obligation.

Membership is decided **per obligation**, over its cone of influence: the actors the proof reads (the invariant's actor, a non-`approved_by` effect contract's actor, or the actors emitting a guaranteed or assumed message), transitively every actor that emits a message one of them handles, the messages they handle or emit, and the decisions and externs they reach. An `Int64` state field on an unrelated actor does not exclude the obligation. Conservation claims still exclude every obligation in the spec.

### Translation validation

Proofs are only as good as the SMT encoding of the handlers. For every proved invariant, guarantee, effect and [same-key relation](#same-key-relations), `aorg prove` checks the encoding of **this spec's** handlers against the runtime kernel:

```text
[INDUCT] RefundGateActor.HighRefundRequiresManager: PROVED ...
  Translation validation: agrees 82 kernel turn(s) (24 committed, 58 rolled back, 10 solver-generated), branches 13/14, 0 mismatch(es), seed 956923332072376803
```

1. Each handler gets `--validate-samples` random inputs: pre-states, payloads, decision tunings and judge, extern and tool results, biased to the spec's literals and the Int32/double edges. Reentrant turns are rebased onto random committed states at their suspension points.
2. For every `if`/`require`/`stash_until` outcome, `emit`, abort and effect request the random samples miss, the solver supplies an input that reaches it in the encoding (more samples). An outcome the solver proves unreachable is not counted as feasible.
3. Each input runs as a real `OrgStepKernel` turn. The solver then checks, with exactly those inputs, that the encoding admits the kernel's outcome: the same branch decisions, effect requests in order (and resumed states), post-state and emitted messages, or an execution the encoding marks as unmodelled.

A committed kernel turn outside the encoding is a **mismatch**: a likely encoder bug. The obligation keeps its status but `fuzzValidated` becomes false, and a note gives the reproducing inputs. A turn the kernel rolls back cannot refute a state proof (the state is unchanged), so it is only counted. The evidence (sample counts, branch coverage, seed, first mismatch) is in `prove --json` and in the certificate's unbounded property results (`translationValidation`). The same seed reproduces the same samples.

This is sampling, not proof. It shows that this spec's handlers do not exercise a known divergence on the sampled inputs; a divergence only at an unsampled boundary can still slip through. It therefore never relaxes the static fragment for `strict_formal`, only withdraws `fuzzValidated`.

### How it works

Every keyed actor instance processes one turn at a time, so a state predicate `Inv` over one instance (`invariant N: forall g in Actor: ...`) holds in every reachable state if

1. it holds in the initial state (field defaults), and
2. for every handler, `Inv(s) ∧ handler(s, msg) ⇒ Inv(s')`.

Step 2 ranges over values of the declared field types. The kernel converts defaults and assignments before the next read. Invalid defaults such as `n: Int = 1.5` fail compilation. A write that cannot be represented aborts the turn; the prover must model that rollback or report `UNSUPPORTED`.

Step 2 is checked by an SMT solver over a symbolic pre-state and a symbolic message. The encoding is generic, compiled directly from the handler bodies (`require`, assignments, `if`, `emit`, decision calls, `judge`, `call`, `extern`, `assign`, `escalate`, timers) with nothing specific to any example. It conservatively over-approximates runtime behaviour:

| Construct | Unbounded model |
| :--- | :--- |
| Message payloads (agents, external senders, other actors) | Every field can hold **any** value of its type, assuming agents emit the worst possible payload. A handler that accepts the message only from actors also assumes their solver-checked [sender contracts](#inferred-sender-contracts). |
| `task` responses from roles | `role` is one of the allowed roles and the key field is the actor key (matching how the runtime materializes signed role-task responses). |
| `judge` | Every value is unconstrained because drivers do not validate model output: `status` and each `choice.value` can be any string, and each `noul`, `confidence`, and `score` can be any double. |
| `extern` | Any result of its declared type satisfying `ensures` (a failed `ensures` rolls the turn back). |
| `call Tool.op` | Any result of its declared type. |
| `tunable(default, min..max)` inside decisions | The default or any value in `[min, max]`, so proofs hold for every tuning `aorg learn` can apply. |
| `decision ... utility` | Any double (or `-1` when a hard constraint fails). Exact IEEE multiplication and division would make queries intractable. |
| `decision ... first` without an unconditional fallback | A run where no row matches yields `null`, which is not modelled. Those runs count as potential violations. |
| `require` / `stash_until` / evaluation errors | Rolled-back turns leave the state unchanged, so only committed turns are checked. |
| `reentrant` actors/handlers | The turn splits at every suspension point (`judge`, `extern`, pre-commit `call`) and resumes on an **arbitrary invariant-satisfying state** with its pending writes re-applied, matching the kernel's rebase. |

### Numeric and type semantics

- **`Int` values** are 32-bit two's-complement bit-vectors. Both runtimes reject any incoming `Int` field that is not a 32-bit integer (`OrgValueTypeException` in .NET, `OrgValueTypeError` in Python). `int + int` is checked and overflows roll the turn back. Only subexpressions the runtime actually evaluates count, so `||`, `&&`, `implies`, and decision rows short-circuit as at runtime.
- **`Float`, `Double`, `Decimal` message fields, judge outputs, and tunables** use IEEE-754 doubles with round-to-nearest-even arithmetic. Mixed arithmetic promotes to doubles, and numeric `==` uses the runtime's `1e-9` tolerance.
- **Numeric state.** `total: Float = 0` and `total: Float = 0.0` both store a finite double, as do `Double` and `Decimal` fields. An `Int` write from a double must round-trip exactly through a signed 32-bit integer. The conversion happens *after* evaluating the right-hand side: integer arithmetic can still overflow in a local, message argument, decision result or intermediate expression. The encoder tracks possible boxed integers through branches, `min`/`max` and negation, declining proofs when it cannot model the arithmetic exactly.
- **Non-finite and type errors.** Arithmetic can overflow to ±∞, but using ±∞ or NaN as a numeric operand is an evaluation error. Using a bool, set, or non-numeric string as a number is also an error. String literals parse the same way they do at runtime; other strings may or may not parse.
- **Strings and unsupported types.** Equal strings have equal `len`/`size`/`count`, only the empty string has length zero, and literal lengths count UTF-16 code units as in the .NET kernel. Other string contents can be abstract. `Int64`, nullable, and `List<...>` values are not modelled by induction, so obligations that read them are `UNSUPPORTED`.

Trust assumptions, stated explicitly:

- Message fields carry values of their declared types (`Int` fields hold 32-bit integers). The runtimes decode messages and persisted state by declared type (sets arrive as sets, whole-number `Float`s as doubles), and coerce messages emitted to `External` as well as actor-to-actor deliveries. Both runtimes reject an agent emit that omits a required field or gives a field a value outside its declared type, including an undeclared enum member. Message contracts cover both the raw integer in an actor's outbox and its floating-point representation on delivery.
- Judge drivers return every declared question (values are unconstrained).
- Both runtimes check every `extern` result and every pre-commit `call Tool.op` result bound with `let` against its [declared return type](/language/declarations#checked-results). A result of the wrong type, such as the text `"false"` for a `Bool`, a non-finite `Float` or an undeclared enum member, fails the turn as a `RETURN_TYPE_VIOLATION` contract violation. Proofs therefore assume these results are well typed: `Float` results are finite and enum results are declared members. The runtimes don't check results of unrecognized types, so obligations that read one are `UNSUPPORTED`.

Some inputs are handled conservatively instead of trusted:

- Actor `emit`s are type-checked against the message declaration. If any actor emits a message with a missing argument or a mismatched field type, its guarantees are `UNSUPPORTED` and every handler of that message is untrusted.
- Proofs that read a `Set<...>` message field are `UNSUPPORTED`. The runtimes now deliver these fields as sets, but the prover hasn't been relaxed to rely on that.
- `task` responses from a role carry the key field, `role`, `hash`, `principal`, and the declared scalar response fields; set-valued or enum response fields remain `UNSUPPORTED`, and if an actor or agent shares a role's name, no role-task constraints are assumed.
- `-x` on a `Float` equal to `-2147483648` may yield either sign, as if the value had arrived as an `int`. The runtimes now deliver whole-number Floats as doubles, so this only costs precision.
- A predicate whose evaluation fails (overflow, a non-finite or non-numeric operand) does not hold.
- `migrate` blocks are not checked against invariants.

Everything else is an over-approximation of the runtime: turns that the runtime rolls back (failed `require`/`stash_until`/`ensures`, evaluation errors) leave the state unchanged and are pruned or replaced by unconstrained values. Set cardinalities are nonnegative `Int32` counts; inserting a distinct member at the maximum count cannot commit, rather than wrapping the count. Role-task response or timeout handlers with non-`Id`/`Str` actor keys are outside the fuzz-validated fragment, and induction does not model reads of those payload keys because they can also contain opaque routing strings. `AORG_SMT_LOG=<file>` records the raw interactive SMT-LIB2 session for debugging. For standalone problems with expected results, see [Checking SMT artifacts](/verification/unbounded-proofs#checking-smt-artifacts).

### Counterexamples to induction, strengthening, and real bugs

An invariant can be true but not inductive. `aorg prove` then prints a **counterexample to induction (CTI)**: a pre-state that satisfies every proven invariant, the message, and the violating post-state. It searches for strengthening lemmas (Houdini over candidate predicates built from the actor's fields and constants, minimized with unsat cores) and checks every one with the solver:

```text
[INDUCT] Machine.FiredOnlyWhenArmed: PROVED (with lemmas) Not inductive as stated, but proven for all reachable states with 1 solver-checked auxiliary lemma(s).
    counterexample to induction — on g: Disarm from Ext
      pre-state : armed=true, fired=true, locked=false
      message   : id="", g.id=""
      post-state: armed=false, fired=true, locked=false
    suggested lemmas (solver-checked):
      invariant FiredOnlyWhenArmed_Lemma1: forall m in Machine: m.fired implies m.locked
```

If strengthening fails, the prover searches from the initial state (unbounded payload values, `--depth` steps, default 3). For actor invariants, it replays a candidate trace on `OrgStepKernel`, using concrete inputs and simulated effect results, without calling providers. Replay supplies type-correct values for unused fields outside the encoding. If an abstract numeric string fails replay, the prover retries with concrete spellings constrained by the comparisons and lengths. This limited retry can find a witness, never prove safety.

A violation that replays on the actor's own turns is a **real bug** only if the whole org can produce its inputs. The prover replays the trace on the whole-org kernel. Every input must come from one of these:

- an external sender that external ingress accepts (role-task messages and internal principals are rejected there);
- an agent on a declared route;
- a timer or reminder the trace scheduled;
- a role answering a role task the trace assigned (with the task's bound hash);
- an actor that a concrete producer trace makes emit exactly that payload.

Producer traces are found by the same symbolic search over the sender (`--depth` steps, at most three producer levels) and must replay too. If a witness's inputs can't be delivered, the search tries up to four handler schedules before giving up:

```text
[INDUCT] PayoutGate.NeverOverpay: VIOLATED Real bug: reproduced end-to-end on the whole-org kernel in 3 turn(s) from world inputs, including 1 producer turn(s) (payload values unbounded).
    reachable trace from the initial state:
      step 1: Intake on m: PayoutRequested from Customer
        message: order_id="value3", m.order_id="value3", m.amount_usd=524288
      step 2: PayoutGate on m: PayoutReviewed from Intake
        message: order_id="value3", m.order_id="value3", m.amount_usd=524288
      step 3: PayoutGate on a: ApprovePayout from FinanceLead
        ...
```

If the local trace replays but the org cannot deliver one of its inputs, the result is `LOCALLY REACHABLE`, not `VIOLATED`. It is neither a proof nor a confirmed bug, and it does not fail `aorg build --backend induction` the way a violation does. The detail names the missing input and, where the receiver's constants suggest one, a bound for the sender to establish:

```text
[INDUCT] PayoutGate.NeverOverpay: LOCALLY REACHABLE Locally reachable: PayoutGate's own turns reach the violation in 2 step(s), but the trace is not reproduced end-to-end. No trace from world inputs makes Intake emit PayoutReviewed{order_id: "value3", amount_usd: 524288} within 3 step(s) per producer. If Intake must never send it, guard its `emit PayoutReviewed` so every payload satisfies `amount_usd <= 2500`; the inferred sender contract then rules this trace out. ...
```

A symbolic trace that cannot be reproduced even locally leaves reachability inconclusive, not proved. Otherwise the result is `NOT INDUCTIVE` with the CTI. Optional external proposers (for example an LLM) can add candidates with `--propose-cmd "<command>"`: the command receives the actor, its fields, the invariants and the CTI as JSON on stdin and prints one `.aorg` expression per line. The prover ignores proposals with syntax errors or unbound [proof references](/language/verification-and-enterprise#clauses-inside-verify) and reports why. It encodes and solver-checks the remaining proposals like every other candidate.

### Declaring suggested lemmas

`aorg prove <spec.aorg> --apply` turns the suggested lemmas of every proof that relied on them into explicit invariants. It prints a diff and does not change the file. `--apply --write` also writes it:

```text
[APPLY]  1 solver-checked lemma(s) for 1 proof(s) -> examples/learning-curve/01-hello-actor.aorg
@@ -43,2 +43,4 @@
     invariant NeverAutoApproveOver50: approved implies (amount > 0 && amount <= 50)
   }
+  // Solver-checked lemmas for LimitProof.NeverAutoApproveOver50 (aorg prove --apply).
+  invariant NeverAutoApproveOver50_Lemma1: forall self in ExpenseActor: !self.decided implies !self.approved
[APPLY]  Re-proved without lemma search: 2/2 obligation(s) prove directly.
[APPLY]  Dry run. Add --write to update examples/learning-curve/01-hello-actor.aorg.
```

Lemmas go in the `verify` block that declares the proved property. For a scoped invariant the generated `forall` goes outside the `for` block, as shown above. A guarantee's lemmas go to the block that holds invariants of the lemma's actor. Only whole lines are inserted, so existing formatting and comments are untouched. In a one-line block (`verify V { ... invariant P: ... }`), the text after the invariant moves to its own line below the lemmas. Lemmas that are already declared (same quantifier, actor and printed predicate) are skipped and names never collide, so a second run reports `Nothing to apply`.

Before writing anything, the command parses the patched spec, runs static analysis and proves it again **without lemma search**. Every previously proved obligation must now be `PROVED` directly and every added lemma must hold; otherwise the file is left unchanged and the command fails. A self-contained proof is also what `--emit-smt` and `--check-smt` require. `--apply` cannot be combined with `--json`, `--emit-smt` or `--check-smt`.

### Animating induction counterexamples

`aorg viz <spec.aorg> --prove` runs `aorg prove` after the bounded check. If BFS passes, the visualizer's **Counterexample** tab animates the prover's first reachable violation or, failing that, its first locally reachable trace. Otherwise it animates the first counterexample to induction, which may come from a proof that needed lemmas. `aorg prove` prints this command when an unproved obligation has a CTI or trace. The player is the one used for BFS counterexamples:

- A reachable trace starts from the actor's field defaults. Each step consumes the step's message from its sender and shows the state diff. Judge, extern and tool results appear in the step label.
- A locally reachable trace is animated the same way and labelled *locally reachable*: no sender trace reproduced its inputs end-to-end.
- A CTI has one step from the pre-state to the violating post-state. It is labelled *not inductive*, not *violated*, because the pre-state only satisfies the proven invariants and may be unreachable.

The prover reasons about one actor instance, so frames contain that instance only. Other actors, scheduling and guard evaluations are not shown. A BFS counterexample takes precedence.

### Boolean clause learning

Use `aorg prove <spec.aorg> --learn-clauses` (or `aorg verify <spec.aorg> --backend induction --learn-clauses`) when template search leaves a state invariant unproved. For example, if every pair of Boolean values is reachable but three flags can never be set together, pairwise implications cannot express the missing lemma. The search can learn `!r.a || !r.b || !r.c` without enumerating triples as templates.

This is a **single-frame, PDR-style heuristic**, not complete IC3. The solver looks for a transition into a violation of the target or an already excluded state. It chooses a predecessor in field declaration order, preferring `false`, and proposes excluding that combination of field values (a *cube*). It tries dropping each literal in reverse order, accepting a broader exclusion only if it holds initially and has no incoming transition from outside the cube under the current hypotheses. If an exact cube still has predecessors, the next query must account for them too.

Only non-reentrant actors with **1–12 state fields, all `Bool`**, and no reentrant handlers qualify. Payloads and handlers use the ordinary induction encoding. The CLI allows **16 clauses per target** and **256 discovery queries per actor**, shared across remaining targets in declaration order. This includes encoding sanity checks and predecessor selection, not final proof checks, unsat-core minimization or bug search. `InductionOptions.MaxBlockingQueries` sets the discovery budget in .NET (default `0`, disabled). `--timeout-ms` is per solver check, not a total time limit.

The prover evaluates each proposed clause on the concrete defaults, then requires the target and the entire strengthened set to survive a fresh Houdini preservation check. An initial-state conflict, unsupported search, exhausted budget, timeout or unknown result supplies no proof from that attempt. Ordinary bounded bug search still runs for unproved targets. The fuzz-validated fragment is unchanged. `--no-strengthen` disables learning, and `--emit-smt` / `--check-smt` still require direct proofs: add the suggested clauses as explicit invariants first.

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

- A **guarantee** is proven at every `emit` of the message by the domain's actors (with the actors' proven invariants as hypotheses). If an agent of the domain emits it, the guarantee is reported as violated: LLM payloads are unconstrained. When an actor's emit can break it, the counterexample starts from an arbitrary invariant-satisfying state, so the prover searches for that emit from the actor's initial state and classifies it like an invariant: `VIOLATED` only if reproduced end-to-end, `LOCALLY REACHABLE` if only the actor's own turns reach it, and otherwise `NOT INDUCTIVE`.
- An **assumption** constrains the payloads of imported messages in the consumer's proofs, but only for handlers whose every allowed sender lives in a peer domain that exports the message.
- An assumption is **discharged** when the proven guarantees of every peer domain exporting the message entail it (checked by the solver). Anything proven under an undischarged assumption is reported as `UNDISCHARGED`, not proven.
- Circular contracts are allowed: guarantees are per-message safety predicates, so mutual assumptions compose soundly by induction over message causality (machine-checked in `specs/tla/proofs/AssumeGuarantee.tla`; see [What is machine-proven about the verifier itself](/verification/external-and-assurance#what-is-machine-proven-about-the-verifier-itself)).

Legacy tag-only `assumes: [X]` / `guarantees: [X]` keep working for `aorg verify`; `aorg prove` treats `assumes: [X]` as the predicate of a peer `guarantee X: ...` when one exists, and otherwise reports the tag as not semantically checked.

### Inferred sender contracts

Without domains, an actor-to-actor message would reach the receiver's proof with arbitrary field values, even when the sender always validates them. `aorg prove` therefore infers what each sender guarantees about every message it emits to another actor, and assumes it at the receiver:

```text
[NOTE]   Inferred sender contract: Intake emits PayoutReviewed only with `m.amount_usd > 0 && m.amount_usd <= 2500` (1 emit site(s); assumed by PayoutGate).
```

- **Candidates** are generic payload atoms built from the message's declared field types and the constants and string literals in the sender's handlers and the receivers' handlers and invariants: bounds and (dis)equalities against those constants, Boolean fields, valid enum variants, non-empty strings and orderings between numeric fields. Nothing is specific to a spec.
- **Stratum 1** is a greatest fixpoint over every (sender, message) pair: each round assumes the surviving atoms on every gated input, and the solver drops every atom that some emit can falsify (under the same encoding as invariant proofs, including reentrant resumes). Any execution the encoding does not model faithfully (for example a `first` table with no matching row, which yields `null`) drops every atom of the handler's emits, whichever path it takes. At the fixpoint, every surviving atom holds at every emit under the surviving contracts. Circular contracts between actors, including a sender's own inputs, are sound by induction over message causality: the first violating message would have been emitted by a turn whose inputs all satisfied their contracts.
- **Stratum 2** rechecks the remaining atoms with the sender's declared invariants as hypotheses, proven under stratum 1 contracts only (reported as `using the sender's invariants`). It adds no circularity.
- **Gate.** A handler assumes contracts only if every allowed sender is a declared actor (not an agent, role or external name) with a contract for the message. It then assumes the disjunction of those senders' contracts. A sender that never emits the message contributes `false`. Agent, role and external inputs stay unconstrained.
- Inference never uses domain assumptions, so the contracts don't depend on their discharge. Messages some actor emits ill-typed are excluded. Artifact mode (`--emit-smt`/`--check-smt`) disables inference, like lemma search.

Proofs that used a contract say so (`Assumes inferred sender contract(s): Intake→PayoutReviewed`). The `InferredContracts` entries in `prove --json` list the readable `Predicate`, every proven conjunct in `Atoms`, the stratum, the emit sites and the receivers. Sender authenticity is the same trust assumption as for domain contracts: external ingress cannot use an internal principal's name. The rule is machine-checked together with domain contracts in `specs/tla/proofs/AssumeGuarantee.tla`, and the differential fuzzer checks every inferred contract on every payload the sender emits at runtime.

### Cross-actor conservation

`aorg prove examples/Conservation/transfer.aorg` checks this equation after **every logical kernel step**, not just when queues are empty:

```text
conservation Balanced: sum(Sender.debited) == sum(Receiver.credited) + in_transit(Credit.amount)
```

`sum` ranges over all materialized instances of one actor. `in_transit` sums one field of all outstanding **internal** envelopes of that message type, across destinations. It is ghost state, not another runtime counter. Each side is a nonempty `+`-separated list of these terms, with at least one actor field in the equation. The sums are mathematical integers. Keys, payload combinations, interleavings, pending counts and execution length have no exploration bound.

**Proof rule.** Begin with no pending envelopes. Each actor's defaults must independently contribute zero to left minus right, since keys can be created in any order. For each handler the solver chooses arbitrary Int32 fields and input, even values no producer can reach. All untouched keys and envelopes cancel. Compare the signed contribution of the old fields and one consumed message with the new fields and every emitted envelope. A guarded emit captures its arguments *at that statement*, once per target, including repeated targets. Forwarding replaces one envelope with another. The encoder uses checked Int32 `+`/`-`, runtime unary negation and short-circuit conditions; it sign-extends individual terms before computing the local sums. Unlike exploring a fixed mailbox, this argument also covers arbitrarily many transfers to the same key.

**Rejection matters.** A failed `require` or arithmetic error rolls back all writes and staged emits. Retaining the input is a stutter; even discarding it must preserve the equation. A receiver that simply adds the amount can overflow and lose a transfer. The example re-emits it instead. That can repeat forever: the claim proves neither settlement nor fairness. A satisfiable local counterexample is `NOT INDUCTIVE`, not necessarily a reachable bug. The proof does not assume other invariants, bounds or domain contracts.

`aorg prove examples/Conservation/transfer.aorg --emit-smt transfer-smt` exports one SAT/UNSAT pair per claim and handler, including the rollback branch. Replay with `--check-smt transfer-smt`. Replay regenerates the concrete default checks; they are not SMT derivations. A claim with no handler queries cannot be exported. See [Checking SMT artifacts](/verification/unbounded-proofs#checking-smt-artifacts) for the difference between solver replay and independent proof checking.

A block may also declare recurring response or message precedence under distinct names. `verify --backend induction` checks those monitors with whole-model BFS and conservation with induction. Only the bounded results carry trigger counts. `prove` lists unranked monitors as bounded-only; a [ranked response](/verification/unbounded-proofs#ranked-responses) has its own unbounded obligation and fairness assumption, which conservation does not use. A failed bounded monitor prevents certification even if conservation holds.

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

**Crash boundary:** the fence takes effect at inbox retirement, not at the earlier registry write. As in [API mode generally](/server), failed purges retry in memory on each replica. If all replicas restart before the purge commits, the old inbox may remain unpurged. A redeployment gets a distinct scope; it cannot drain the old one. Neither atomic cross-store deletion nor crash recovery of cleanup jobs is part of the proof.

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
  input Client: Start -> Job
  temporal Drains: forall j in Job: whenever j.remaining > 0 eventually j.remaining == 0
    decreases j.remaining under fair_delivery Tick
}
```

Run `aorg verify examples/RankedCountdown/countdown.aorg --backend induction`. The example accepts a positive `Start.count` while idle and queues a `Tick` for its own key. Each tick removes one unit of work and queues another tick if needed. BFS explores two keys and counts 0 and 3. The separate `[RANK]` proof covers **every** well-typed input (including `2147483647`), any number of keys and repeated starts, with no search depth or step deadline. It proves the response, not termination of the entire organization.

**Assumption.** `under fair_delivery Tick` means reliable delivery with weak fairness **per key**: a continuously enabled delivery of a fresh queued `Tick` for that key cannot be postponed forever. Commits atomically enqueue their outbox, envelopes have fresh identities, and undelivered messages persist until consumed. Other keys' deliveries do not count. This is stronger than BFS's default per-handler fairness. The ranking does not enable `fair_delivery_per_key` in BFS, and that bounded setting does not establish the ranking's assumption. The proof assumes serialized turns, stable code and state, and complete typed payloads. A deployment with message loss, a dropping `max_hops` limit, finite resource failures, or indefinite starvation does not meet this contract. Fairness gives no time or step bound; declare `within N steps` on a separate BFS claim.

**Proof rule.** Write `D = P && !Q`. The solver checks all of the following, independently of the bounded input samples:

1. Defaults satisfy every local invariant (across verify blocks) and `!D`. Every handler preserves the local invariants and `D => rank >= 0`. No turn can abort, including through checked Int32 overflow.
2. Opening `D` must emit a same-key progress message to the unique accepting self-handler. From `D`, every turn establishes `Q` or preserves `D` without increasing the signed rank. Losing `P` alone cannot erase a pending obligation.
3. A progress delivery from `D` must establish `Q` or strictly decrease the rank and enqueue another same-key message. No other turn can consume the queued message. Thus while pending there is always an enabled delivery. An infinite pending suffix would force infinitely many strict decreases of a natural number, which is impossible.

For non-vacuity the verifier additionally runs a real kernel turn from defaults using an `input` in the declared bounds. It must reach `D` with a matching queued message. No such one-input witness gives `UNKNOWN`, even if a longer prefix might work. A failed inductive check is `NOT INDUCTIVE`, not a reachable violation. Solver uncertainty is `UNKNOWN`. BFS still checks the original response and can report a concrete violation.

**Fragment.** One stateful, non-reentrant `Id`-keyed actor; no agents, roles or domains. Use `Int`/`Bool` state, scalar Boolean/comparison predicates, and one atomic handler per message. Inputs carry the key plus `Int`/`Bool` fields. The progress message carries only the key and is accepted only from the actor itself. Use field assignments, `if`, checked `+`/`-` and same-key self-emits of that message. `require`, stashing, other effects, timers, reminders, calls, reentrancy and unsupported expressions give `UNSUPPORTED` rather than assuming they succeed.

### Assurance matrix

`aorg verify` and `aorg prove` end with one line per declared property (verify-block clauses and domain contracts). Each line gives the strongest evidence for the property in that run:

| Level | Meaning |
| :--- | :--- |
| `unbounded (validated)` | Unbounded proof inside the fuzz-validated fragment. Counts toward `strict_formal`. |
| `unbounded (not counted)` | Unbounded proof outside the fragment, or one that holds only under extra assumptions (ranked responses, conservation, same-key relations). |
| `bounded-exhaustive` | Holds in every state of the declared finite model. |
| `vacuous` | The complete BFS never triggered the property. |
| `inconclusive` | Bounded exploration stopped before a verdict. |
| `unproven` | Induction ran but did not establish it, and no bounded result was produced in this run. |
| `bounded-only` | Only bounded model checking can check it, and it did not run (`aorg prove`). |
| `unsupported` | Induction does not support it, and no bounded result was produced in this run. |
| `not-checked` | No engine produced a result. |
| `violated` | A bounded counterexample or a reachable induction trace exists, or `aorg prove` reports a contract or effect obligation `VIOLATED` (one turn breaks it, possibly from an unreachable pre-state or an unconstrained emitter). |

Below any other level, an indented line gives the main reason and a fix:

```text
[MATRIX]   Assurance by declared property:
  unbounded (not counted) LimitProof.NeverAutoApproveOver50
                          ↳ message field ClaimDecided.verdict has type Verdict (+1 more). Fix: Model the value as Str constrained by `require x in {...}`, or accept bounded assurance for this spec.
                          ↳ Relies on solver-checked lemmas; `aorg prove --apply` declares them so the proof is self-contained.
  bounded-only            ConservationAndLiveness.EveryCancellationSettles
                          ↳ liveness (`eventually`) is checked by bounded model checking only. Fix: Run `aorg verify` for its finite result. Restate it as a ranked response (`whenever ... eventually ... decreases ...`) for an unbounded proof.
```

Fixes come from a fixed mapping of reason kinds (fragment exclusions such as `state-field-type`, `decision-policy` or `effect-contract`, induction statuses, and bounded-only property kinds), so they are generic advice, not changes to your spec. Fragment membership is decided per obligation, over the actors its proof depends on. The reason shown is one of that obligation's own exclusions, and `+N more` counts the rest; all of them must go before the proof counts. A `LOCALLY REACHABLE` result is `unproven` (or `bounded-exhaustive` when BFS ran). Its fix names the sender and the bound the prover suggested for its `emit`, which the inferred sender contract then uses to rule the trace out. An induction status the matrix does not recognize is shown by name as `unproven`. Properties with no unbounded attempt in a `verify` run are summarized in one line.

`aorg verify --json` prints only the matrix. In `aorg prove --json` it is the `AssuranceMatrix` field. Rows have `Property`, `Kind`, `Level`, `Engines`, `Assumptions` and, where applicable, `Reason`, `ReasonKind`, `Fix`, `OtherReasons` and `Hint`. Mission Control's **Assurance** page shows the same matrix for the loaded org's certificate and for a local bundle (see [Unbounded results](/verification/certificates-and-trust#unbounded-results-backend-induction)).

### Same-key relations

Most business rules span several actors that share a correlation key. Bind them with `same key`:

```aorg
verify Flow {
  input Client: Order -> Intake
  invariant Consistent: forall i in Intake, g in PayoutGate same key:
    in_flight(Approve) <= 1
    && (in_flight(Approve) == 1 implies i.approved && !g.paid && in_flight(Approve.amount) == i.approved_amount)
    && (g.paid implies i.approved && in_flight(Approve) == 0 && g.paid_amount == i.approved_amount)
    && (i.approved implies in_flight(Approve) == 1 || g.paid)
}
```

For every key, the instances of `Intake` and `PayoutGate` at that key (their defaults before they exist) satisfy the predicate. Qualify actor state fields with their bound variable, such as `i.approved`; unknown fields, names and `in_flight` references are rejected before solving. `in_flight(M)` counts the pending envelopes of `M` that a bound actor emitted to a bound actor at the same key; `in_flight(M.f)` sums their `Int` field `f`. Both are mathematical integers, so no count, key or interleaving is bounded. Without `same key`, a multi-actor `forall` is a parse error.

**Proof rule.** The bound instances at one key plus their in-flight envelopes form a closed system. The solver checks that the claim holds for a fresh key (defaults, nothing in flight) and that every handler of every bound actor preserves it: for any pre-state satisfying the claim and every proven per-actor invariant (proved without assume/guarantee contracts), any payload routed to that key, and the aggregates updated by the consumed envelope and the turn's emits. A delivery that can roll back may discard its envelope, which must also preserve the claim. Soundness for every interleaving is machine-checked in `specs/tla/proofs/KeyedRelationInduction.tla`. A failure is `NOT INDUCTIVE` with a counterexample-to-induction, not necessarily a reachable bug; a violation by a fresh key is `VIOLATED`.

**Fragment** (anything else is `UNSUPPORTED`, never proved):

- Bound actors are distinct, stateful, non-reentrant and keyed by an `Id` or `Str` field; no `migrate` blocks.
- `in_flight` appears only in comparisons of `Int` literals, `Int` fields of bound actors and `in_flight` terms combined with `+`, `-` and unary `-`, under `&&`, `||`, `!` and `implies`. The rest of the predicate is any expression the encoder supports.
- A tracked message (one `in_flight` reads) is accepted by bound actors only from bound actors. Every emit of it to a bound actor has an authorized route and carries the sender's key in the receiver's key field on every committed path (checked by the solver). External inputs must not claim an internal sender name.

The rule assumes reliable logical transport (one delivery per committed envelope, no loss), like conservation, and the [trust assumptions](#numeric-and-type-semantics) of per-actor induction: in particular, message fields carry values of their declared types (a missing or `null` field is not modelled). Relations are induction-only: BFS, TLA+, Apalache, Z3 and domain composition reject them, `aorg verify --backend induction` checks the rest with BFS and proves them, and the certificate records them as `kind: "key_invariant"`, `scope: "unbounded"`, `fuzzValidated: false`. They have no bounded evidence, so a spec with relations cannot be `strict_formal` (.NET and Python agree).

### What stays bounded

`aorg prove` reports global `invariant Name: <expr>` declarations over `correlation_cost`/`correlation_tokens`, plain `eventually`, unranked responses, deadlines and message precedence as bounded-only. Relations across actors of the same key are proved as [same-key relations](#same-key-relations). Invariants with unsupported constructs (for example `<var>.escalated`) are `UNSUPPORTED`, never proven.

### Solver

Standalone `aorg` releases for Windows x64, macOS Apple Silicon and glibc Linux x64/ARM64 include [Z3 4.15.4](https://github.com/Z3Prover/z3/releases/tag/z3-4.15.4). Run `aorg prove` or `aorg verify --backend z3` offline without installing Python or a solver. The first SMT check extracts the executable into a private, content-addressed cache under `AutoOrg/solvers` in the user's cache directory (LocalAppData on Windows, ~/Library/Caches on macOS, XDG_CACHE_HOME or ~/.cache on Linux). You can delete the cache between runs. The CLI verifies the executable before reuse. Set `AORG_SOLVER_CACHE` to an absolute, private directory if your default cache is read-only or forbids execution.

`AORG_SMT_SOLVER` takes precedence over the bundle. Use `none` to disable solving, or specify a path to Z3, cvc5 (induction and replay only), or Python with `z3-solver`. Source builds without a bundle still search PATH for Z3, cvc5, then Python with `z3-solver`. Without a solver, `aorg prove` fails with `UNAVAILABLE`. The verifier communicates with the child process using SMT-LIB2.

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

Artifact mode disables lemma search and sender contract inference, and rejects `--propose-cmd`. If an invariant needs strengthening, add the suggested lemmas as explicit invariants first. A failed, unknown, unsupported or query-free induction obligation prevents export; bounded-only properties and tag-only notes are outside the package. The artifact options also work with `verify --backend induction`. They do not change certificate policy or proof tiers. With `--json`, stdout remains the induction report; check the exit code and the `[SMT]` message on stderr for the artifact result.

**Independent UNSAT proof checking.** Put `cvc5` and `carcara` on `PATH` (tested with [cvc5 1.5.0](https://github.com/cvc5/cvc5/releases/tag/cvc5-1.5.0) and [Carcara 1.1.0](https://github.com/ufmg-smite/carcara/releases/tag/carcara-1.1.0) **with the `aorg` root check below**). Save this Boolean example as `latch.aorg`:

```aorg
org Latch version "1.0.0"

msg Close(id: Id, locked: Bool)
actor Gate[id: Id] {
  state { closed: Bool = true }
  on m: Close from Client { require m.locked closed = m.locked }
}
verify V {
  input Client: Close -> Gate
  invariant Safe: forall g in Gate: g.closed
}
```

```sh
aorg prove latch.aorg --emit-smt latch-smt --alethe
aorg prove latch.aorg --check-smt latch-smt --alethe
```

Use `aorg prove <spec.aorg> --check-smt <dir> --alethe`, **not Carcara 1.1.0 alone**. Even `--strict` in that release can count a contradiction local to a subproof as a refutation of the input. On both export and check, `aorg` accepts only flat `assume` and `step` commands, and requires the final command to conclude the empty clause at the root (`(step ID (cl) :rule ...)`). Anchors, quoted symbols, strings, comments, non-ASCII text and other commands are unsupported. Even valid nested derivations are rejected.

`--alethe` adds cvc5 proof production at export. Both commands require Carcara to exit zero and print exactly `valid` for each proof against the regenerated problem. A missing tool or proof, `holey` (even with exit zero), unsupported rule, timeout or mismatch fails; there is no fallback to replay. Many arithmetic, floating-point, array and even Boolean rewrites may not have complete Alethe support. Checking an existing proof requires Carcara and a replay solver, not necessarily cvc5. With `--alethe` alone, SAT is still solver replay only.

**Independent SAT witness checking.** Add `--sat-witness` to both commands to require a satisfying assignment for **every** regenerated premise query. For example, require independent evidence for both halves of the latch proof:

```sh
aorg prove latch.aorg --emit-smt latch-evidence --sat-witness --alethe
aorg prove latch.aorg --check-smt latch-evidence --sat-witness --alethe
```

Omit `--alethe` from both commands to check SAT witnesses without Carcara; UNSAT then relies on solver replay. All modes still run direct induction and replay with an SMT solver. The `[SMT]` line reports which evidence was checked. Neither independent check verifies the `.aorg` encoding, concrete initial-state evaluation, induction argument or runtime semantics, or changes proof tiers.

On export the solver proposes values for declared constants, not truth values for assertions. On both export and check, a local evaluator interprets the assignment against every regenerated assertion, including enabled hypotheses. It accepts Boolean literals, `not`, `and`, `or`, binary implication (`=>`), same-sort binary equality and `ite` over `Bool` and `AStr` (opaque values such as IDs). It checks both branches and limits nesting to 256 levels. Other declarations or operations, including numbers, arrays, functions and quantifiers, fail the entire package even if unused or in a dead branch. This restriction applies to the SAT premises, not to the additional violation assertion in the UNSAT query.

The `aorg-smt-v1` manifest uses mode `sat-witness` or `alethe+sat-witness`. Each SAT entry's `proof` and `proof_sha256` bind a file such as `0000-sat.witness.json` (`aorg-sat-witness-v1`) to the package. The witness records the IR digest, query filename and query digest, plus exactly one value per declared constant: JSON `booleans` and nonnegative integer labels in `atoms` for `AStr` equality classes. Checking does not compare against the replay solver's choice of model. Missing, duplicate, extra, ill-typed, stale or unsatisfying evidence fails, even if the manifest digest is recomputed.

---

