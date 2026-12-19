# Machine-checked proofs about the verifier

These TLA+ modules prove the rules that auto-org's verification engines rely on. They don't model the `.aorg` language. Each one models the abstract structure a rule depends on (keyed actor states, turns, messages, state graphs) and states as explicit `ASSUME`s the facts the C# code establishes about it. The TLA+ Proof System (`tlapm`) checks every proof. Nothing here is a paper argument.

| Module | Obligations | Proves |
| :--- | ---: | :--- |
| `NumericPartition.tla` | 166 | Scalar comparison cells preserve every attainable set of matching rows |
| `PerKeyInduction.tla` | 91 | Per-key induction, including reentrant turns, is sound for every interleaving |
| `KeyedRelationInduction.tla` | 123 | Same-key relational induction with ghost in-flight counts and sums is sound for every interleaving |
| `AssumeGuarantee.tla` | 111 | Circular assume/guarantee contracts (domain and inferred sender contracts) are sound under the prover's conditions |
| `PartialOrderReduction.tla` | 330 | Ample sets per correlation key preserve safety verdicts |
| `SymmetrySafety.tla` | 59 | Exploring one state per `Id` renaming misses no safety violation |
| `FairSccWalks.tla` | 178 | Walk lemmas used by `FairSccLiveness` |
| `FairSccLiveness.tla` | 604 | The fair-SCC check reports a violation iff a weakly fair behaviour never satisfies P |
| `SymmetryLiveness.tla` | 291 | Fair behaviours lift between the symmetry quotient and the full graph |
| `LivenessVerdict.tla` | 93 | The BFS liveness verdict equals TLA+'s, with or without symmetry reduction |

## Running the proofs

Install `tlapm` from the [tlapm releases](https://github.com/tlaplus/tlapm/releases) (the CI job uses the `1.6.0-pre` Linux build; these proofs were checked with build `3d9a552`). Then run:

```bash
scripts/check_tla_proofs.sh                      # every module
scripts/check_tla_proofs.sh PerKeyInduction.tla  # one module
TLAPM=/path/to/tlapm TLAPM_THREADS=8 scripts/check_tla_proofs.sh
```

The script fails if any obligation is unproved. On Windows, run it from WSL. A full run takes about four minutes on four threads. The `tlaps-proofs` CI job runs it whenever this folder changes.

## Theorem by theorem

### Scalar comparison cells

`NumericPartition.Complete` in `src/core/AutoOrg.Core/NumericPartition.cs` fills a possibly clipped interval of finite `double` values. `NumericPartition.tla` models any finite total order by consecutive ranks, with the two signed zeros at one rank. `Completeness` gives each input **one** in-range sample agreeing on **all** supported conditions simultaneously. `RowPatterns` proves equality of the sets of attainable matching-row sets, keeping distinct row indices even for identical guards. Thus neither gaps (no matches) nor overlaps (multiple matches) are lost or invented for those guards.

| Proof step | Implementation |
| :--- | :--- |
| `Bounds`, `Edges`, `Starts` | `Split` starts at the domain minimum and keeps in-range thresholds, their successors, and, when equality is enabled, the first equal value and the successor of the last equal value. The successor of the largest rank falls outside the domain. |
| `Cover`, `StartsOwnCell`, `FillWorks` | Induction finds the last start at or before each rank. Each cell contains its own start. `Fill` keeps existing samples and adds a point only to an empty cell. `Choice` requires only that a selection from a nonempty set belongs to it. |
| `EdgeTest`, `OrderTests`, `EqualityTests` | Crossing an edge within a cell is impossible. This fixes `<`, `<=`, `>`, `>=` at each threshold and `==`, `!=` for each supplied equality band. Reverse the order operator for a threshold on the left. |
| `Generated`, `Lift` | Conditions are sets of satisfying ranks. The least family containing the atoms and Boolean constants is closed under `!`, `&&`, `\|\|`, `implies`. Agreement on a cell is separately proved closed under these operations. |

`DecisionTableAnalysis.Check` in `src/core/AutoOrg.Core/DecisionTableAnalysis.cs` collects literal and tunable endpoint cuts in `Scan`. `Floats` seeds them and zero, then calls `Complete`. The theorem applies to **one** scalar with the other inputs fixed: tests independent of it are Boolean constants. For fixed threshold guards, apply it one coordinate at a time to the product enumerated by `Visit`. This application is not a mechanization of the table analyzer.

What stays trusted:

- `Bands` assumes `Equal(x,c)` holds exactly on the supplied inclusive interval. It does not assume cell coverage or comparison agreement. `EqualityEdge` must find both true endpoints of `ExprEvaluator.ValuesEqual` (`abs(x - c) < 1e-9` with binary64 subtraction), not just round `c +/- 1e-9`. Monotonicity on either side, the bit/rank conversion, successor/predecessor operations, and `Fill`'s rounding and clamping are implementation obligations. `tests/AutoOrg.Tests/NumericPartitionTests.cs` checks runtime comparison vectors on short exhaustive windows and adjacent transition pairs, plus a gap and overlap near zero.
- Finding all required cuts, translating expressions, `Integers`, and `Matches`' reduction of independent tunable occurrences to extrema are not proved. In particular, endpoint cuts do not by themselves represent comparisons against every fixed interior override. Neither the C# code nor general `ValueDomains` derivation is verified by this theorem.

### Per-key induction (`aorg prove`)

`PerKeyInduction.tla` proves `THEOREM Soundness == Spec => []AllInv`: every committed state of every key satisfies `Inv`, whatever the interleaving.

The rule it justifies is in `src/core/AutoOrg.Verify/Induction/InductiveInvariantProver.cs` (`AnalyzeActor`) and `SymbolicEncoder.cs` (`RunHandler`, the yield modelling). The prover checks three things:

- `InitInv`: `Inv` holds on the field defaults.
- `StartOK`: a handler segment that starts in an `Inv` state commits an `Inv` state.
- `ResumeOK`: after a suspension (`judge`, `extern`, pre-commit `call`), the remaining segment runs on `Rebase(r, w)` for an arbitrary `Inv` state `r` and commits an `Inv` state.

`SuspOK` is the set of suspension points the encoder's unrolling reaches. The encoder checks whole handler paths. That check is equivalent to the segment conditions because a resumed segment depends only on its continuation (remaining statements, locals, pending writes) and on the rebased draft.

The runtime model follows `OrgFabricEngine.ExecuteActorTurnAsync` and `OrgActorGrain`:

- Each segment runs under the per-key lock.
- A reentrant turn releases the lock while it awaits its effect.
- Other turns, on the same key or on other keys, commit in between.
- On resume the turn rebases onto the latest committed state.
- Rolled-back and duplicate turns change nothing.

Part 2 proves properties of the kernel's concrete rebase (`TurnSession.RebaseState` in `src/core/AutoOrg.Core/OrgStepKernel.cs`):

- `RebaseIdempotent`: re-applying the recorded writes at a later resume changes nothing.
- `RebaseFrame`: fields the turn didn't touch keep the interleaved turns' values.
- `RebaseNoLostAdd`: `+=` keeps both the interleaved and the turn's own additions.
- `RebaseWriteWins`: a plain write made before the yield wins.

`invariant` here means the conjunction of the invariants proven together (the Houdini survivors).

### Same-key relations (`aorg prove`)

`KeyedRelationInduction.tla` proves `THEOREM Soundness == Spec => []AllRel`: at every key, the bound actors' instances and the aggregates of the pending tracked envelopes addressed to them satisfy the relation, whatever the interleaving and however many keys and envelopes exist.

The rule is in `src/core/AutoOrg.Verify/Induction/CorrelationKeyProver.cs`. The prover checks:

- `InitOK`: the relation holds with every bound instance at its defaults and nothing in flight.
- `StepOK`: a committed turn of a bound actor at key `k` that consumes at most one pending tracked envelope `C` and emits envelopes `E` addressed to `k` preserves the relation, with each aggregate updated to `a - Delta(C) + Delta(E)`. The check may use any fact true of the aggregates of a finite pending set, and the proven per-actor invariants (`LocalInv`).
- `DiscardOK`: a delivery that can roll back may also discard its envelope; that must preserve the relation too.

Part 2 proves the ghost-state abstraction. `AggUpdate`: for any measure additive over disjoint finite sets, a turn at `k` changes key `k`'s aggregate by exactly `- Delta(C) + Delta(E)` and leaves every other key's aggregate unchanged. `CountIsAdditive`: `Cardinality` (`in_flight(M)`) is such a measure. `in_flight(M.f)` is a sum of an `Int` field, which is additive (`MuAdditive`).

What stays trusted is the mapping from runtime steps to `BoundTurn`, `Discard` and stutters. The C# checks it as fragment conditions: every handler of a tracked message on a bound actor accepts only bound actors; every tracked emit to a bound actor carries the sender's key in the receiver's `keyed_by` field on every path (solver-checked) and has an authorized route; untracked deliveries consume nothing tracked. Transport is assumed reliable and exactly-once per logical envelope, as for conservation.

### Circular assume/guarantee contracts

`AssumeGuarantee.tla` proves `THEOREM Soundness`: every committed state satisfies its actor's invariants, every message an actor sends satisfies its domain's proven guarantees, and every message a gated handler accepts satisfies the consumer's assumption. The proof is an induction over the set of all messages ever sent. That is the "induction over message causality" the prover cites. It assumes no acyclicity, so domains may assume each other's guarantees.

The conditions match `InductiveInvariantProver.cs` exactly:

| Assumption | Code |
| :--- | :--- |
| `Gate(h)`: an assumption constrains handler `h` | `ApplicableAssumptions`. The consumer domain imports the message and has an assumption on it. `h` has at least one allowed sender. Every allowed sender is a declared actor or agent whose `DomainOf` is a peer domain that exports the message. |
| `TurnOK`: invariants preserved, guarantees hold at every emit | `AnalyzeActor` and `ProveGuarantee`/`CheckEmits`, both under the handler's applicable assumptions |
| `AgentOK`: no agent of the domain emits a guaranteed message | `ProveGuarantee` reports the guarantee violated otherwise |
| `SGate(h)`: inferred sender contracts constrain handler `h` | `ContractGate` in `SenderContracts.cs`. `h` has at least one allowed sender, and every allowed sender is a declared actor (not an agent or role) with a contract for the message. The hypothesis is the disjunction of those contracts. |
| `TurnOK`, third conjunct: every emit of an actor satisfies its inferred contract | `FilterEmits`: the greatest fixpoint over all contracts (stratum 1), then stratum 2 under the sender's invariants proven with stratum 1 contracts. Take `Inv` as the intersection of those Houdini sets with the final ones, which is again inductive. |
| `Discharge`: every peer exporter has proven guarantees that entail the assumption | `DischargeAssumption`; `PropagateAssumptionFailures` downgrades any proof that rests on an assumption that isn't discharged |

What stays trusted is listed in the module header:

- Sender names are authentic: an external client can't send as an actor or agent.
- Agents emit only their declared routes (`OrgFabricEngine.BuildAgentCapabilityTools` only creates `emit_<Msg>_to_<Target>` tools for them).
- Payloads carry values of their declared types.

Timers, reminders and approvals fall under external senders: their handlers never pass the gate, so nothing is assumed about them. Reentrant turns are atomic in this model; `PerKeyInduction` covers them.

### Partial-order reduction

`PartialOrderReduction.tla` proves these theorems:

- `Completeness`: every reachable state is `Covered`: for each key `j`, some explored state has the same component for `j` and either the same shared summary or a summary that `j`'s steps can't tell apart.
- `Soundness`: every explored state is reachable.
- `InvariantPreserved`, `FailurePreserved`, `VerdictPreserved`: the reduced and full runs report a violation in exactly the same cases.

Each code condition maps to an assumption (`src/core/AutoOrg.Verify/OrgModelChecker.Reductions.cs`):

- `TryCreate` gives the product structure (`StepFrame`, `StepCommute`).
- `Select`'s checks (a) to (d) give `Insensitive` for the chosen key:
  - (a) no agent, world-input or approval step in the group;
  - (b) every successor keeps `PendingCount`;
  - (c) no pending approval for the key;
  - (d) no world input still possible for it.
- Check (e) (no ample successor already in `graph.Index`) gives the cycle proviso: ample successors get larger discovery indices.
- `OrgModelChecker.Explore.cs` checks failures on every successor of an explored state before `Select` runs. Invariants are per actor instance, so they depend on one key's component.

The shared summary covers `PendingCount`, the agent-step count and the fired world inputs. The last two only grow, so an agent step disabled by `MaxAgentSteps` stays disabled. This is proven, not assumed.

What stays trusted:

- The mapping from the C# checks to `Insensitive`, `Neutral` and `Ungated` is argued in the header, not mechanized.
- `StepCommute` treats `CorrelationCostUsd` addition as commutative, although `Math.Round` over doubles can differ in the last bit. POR is disabled when a budget meets priced tools, so no verdict reads that value.
- 128-bit fingerprints are assumed collision-free.

### Symmetry reduction

`SymmetrySafety.tla` proves `Completeness`: every reachable state has a renaming among the explored states. It also proves `NoMissedViolation` and `NoMissedFailure`.

The code is `SymmetricIds` in `OrgModelChecker.Reductions.cs` and `Fingerprint` in `OrgModelChecker.Explore.cs`. `Fingerprint` takes the least fingerprint over all renderings under the permutations of the `Id` bound. These facts are assumptions:

- Every renaming is an automorphism of the transition relation that preserves invariants and failures. `SymmetricIds` establishes this syntactically:
  - no literal, enum value, role, judge option, bound or derived domain names only some of the `Id` values;
  - the values have equal lengths and are not numbers or booleans;
  - only value-preserving builtins are called.

  The evaluator (`ExprEvaluator`) observes strings only through equality, `size`/`len`, and numeric parsing for `<`, `+` and similar operators, so these checks cover every way it can tell two `Id`s apart.
- Equal fingerprints mean equal orbits, which needs collision-free hashing and an injective rendering.

### Liveness and fair SCCs

`FairSccLiveness.tla` proves `FairSccCorrect`. It formalizes `FindLivenessWitness` from `OrgModelChecker.Explore.cs`, including `FairLoop` and `StronglyConnectedComponents`, and TLA+'s `WF_vars` semantics in two readings: per step pair, as TLA+ evaluates it, and with one label per step. The BFS check reports a violation exactly when either reading admits a fair behaviour along which P never holds. A violation is reported when one of these holds:

- (a) a P-false state, reachable through P-false states, has no fairness class enabled;
- (b) a nontrivial maximal SCC of those states has, for every class, either an in-SCC edge of that class or a member where the class is disabled.

`SymmetryLiveness.tla` proves `Lift` and `Project`:

- `Lift`: a fair labelled walk of the symmetry quotient gives a fair behaviour of the full graph, built by primitive recursion that carries the accumulated renaming.
- `Project`: a fair full behaviour maps to a fair walk of the quotient.

`LivenessVerdict.tla` instantiates `FairSccLiveness` with the graph the BFS builds. It proves `Verdict == Q!BfsCheck <=> ViolF`: the BFS liveness verdict equals TLA+'s, with symmetry reduction and (taking the identity as the only renaming) without it. Partial-order reduction is never used when there are temporal properties.

The models follow the TLA+ that `TlaEmitter` produces. That module flips `stepParity` on every step when the verify block has temporal properties, so no `Next` step stutters, even one that leaves the org state unchanged. Correspondingly, `Explore.cs` counts every edge, self-loops included, as enabling and taking its class.

Assumptions:

- The BFS completed (no `StateLimitExceeded`), so the graph is finite.
- On the shared fragment, BFS and `TlaEmitter` use the same classes: one per handler, drop, agent, role and fair world declaration. Optional inputs and timer losses are unlabelled by a fair class. BFS-only per-key message fairness uses concrete labels without symmetry; the emitter rejects it.
- P is a state predicate.

## Related model-checked spec

`specs/tla/ReentrantRebase.tla` is a TLC model, not a proof. It models the kernel's suspend → rebase → resume protocol and checks these properties:

- `NoLostAdd`
- `PreYieldWriteSurvives`
- `OutboxOnlyOnCommit`
- `NoDoubleApply`
- `AllTurnsFinish`

It runs with interleaved turns, concurrent redeliveries, turns with two suspension points and rollbacks. `scripts/verify_persistence_tla.py` requires TLC to refute five broken variants of the protocol.

## What these proofs don't cover

- The step from C# to model. Each assumption names the code that establishes it, but the C# isn't verified against the model.
- The SMT encoding itself, meaning that `SymbolicEncoder` encodes handler semantics faithfully. The differential fuzzers (`InductionDifferentialFuzzTests`, `EngineDifferentialFuzzTests`) test it against the runtime kernel instead.
- General domain derivation (`ValueDomains`), beyond the scalar partition rule above. The brute-force TLC oracle and the random runtime walker test it in the engine-differential fuzzer.
- The solver, `tlapm` and TLC themselves, and hash collisions.
