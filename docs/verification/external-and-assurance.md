---
title: External Verifiers & Verifier Assurance
description: External TLA+/TLC and Apalache backends, cross-language golden conformance, engine & prover fuzzing, and machine-proven verifier theorems.
---

# External verifiers & verifier assurance

## External TLA+ and TLC verification (`--backend tlc`)

The repository pins Temurin 21 in `mise.toml` so you can run the official TLA+ TLC model checker locally or in CI.

For `--backend tlc`, `TlaEmitter` compiles the spec to a module in which `mailboxes` is a bag (`Bags` module) of `[src, dst, type, key, payload]` records. `key` follows the runtime's routing rule: the string form of the payload's key field, or `"__singleton__"`. Each `actor_<A>` maps instance keys to states and, like the BFS checker, starts with the bounded keys and gains an instance the first time a message, tick or resume addresses a new key, so a message keyed by any value is handled. `Spec == Init /\ [][Next]_vars /\ Fairness`, where `Fairness` is weak fairness per class (see [Fairness](/language/verification-and-enterprise#fairness)). The `.cfg` always checks `Inv_MailboxLimitExceeded`, which is the TLC counterpart of the BFS checker's `MailboxLimitExceeded`. As in the kernel, a failed `require` consumes the message and changes nothing else (only `stash_until` leaves it pending).

The runtime records agent escalations under the envelope's correlation ID. BFS and TLC infer that ID from the first declared `Id` field of the inbound agent message, or use `global` if that field is absent or empty. Replay uses the same inference to map its synthetic runtime correlation ID back to the instance checked by `<var>.escalated`. The mailbox routing key is separate.

Turns follow `OrgStepKernel`: pre-commit tool spend stays charged even if the message is stashed. The `stashed` bag returns all matching envelopes to the mailbox only when the same actor instance commits. `irreversible` calls are staged in the outbox and charged only on commit. A suspended reentrant turn keeps its outbox, plain field writes and set additions. On resume, writes and additions are rebased onto the latest state, and the outbox is applied only if the turn commits. `Inv_SuspensionLimitExceeded` rejects schedules exceeding `max_suspended_turns` (default `4`) rather than silently omitting them.

TLA+ numbers are TLC's 32-bit integers, so values are typed statically. `Int` values stay as is, `Float`, tunable, judge, and utility values use milli-units (×1000), and correlation cost uses cents. Mixed `Int`/`Float` operations rescale to the finer unit, an `Int` stored in a `Float` field is scaled, and `is_empty`/`len`/`size` pick string or set operations by argument type.

The emitter enforces exactness instead of silently rounding:

- A constant that is not a whole number of milli-units (or cents for costs), or falls outside TLC's 32-bit integers, makes the emitter refuse the spec.
- A derived representative is rounded only when no spec constant lies between it and the rounded value.
- A `utility` term outside milli-units, or any TLC arithmetic overflow, stops TLC.
- Runtime IEEE-754 rounding is not modeled (`0.1 + 0.2` is exactly `0.3` here).

In all of these cases, `aorg verify` prints `TLC BACKEND ERROR` (`TlcRunResult.BackendError`) instead of a verdict. TLC parse, semantic, and evaluation errors are never reported as property violations or counterexamples. Use the BFS checker for specs that hit these limits.

`TlcRunner` runs TLC with `-lncheck final`, so like the BFS checker it reports a reachable safety violation before any temporal one. Both report shortest safety counterexamples (TLC only with `workers: 1`; the BFS checker checks invariants when it first reaches a state). TLC's error trace is mapped back to `.aorg` steps (see [TLC counterexamples](/verification/model-checking#tlc-counterexamples)). `--emit-tla <dir>` writes the `.tla` and `.cfg` files.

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
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/StashAndRoleTaskGate.cfg specs/tla/StashAndRoleTaskGate.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -config specs/tla/ClusterOutboxProtocol.cfg specs/tla/ClusterOutboxProtocol.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/LiveBundleUpgrade.cfg specs/tla/LiveBundleUpgrade.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/RoleTaskSlaRace.cfg specs/tla/RoleTaskSlaRace.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/DistributedBudget.cfg specs/tla/DistributedBudget.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/ThreadAndQuarantine.cfg specs/tla/ThreadAndQuarantine.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/ServerEndpointSecurity.cfg specs/tla/ServerEndpointSecurity.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/RoleTaskBrokerProtocol.cfg specs/tla/RoleTaskBrokerProtocol.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/MultiOrgControlPlane.cfg specs/tla/MultiOrgControlPlane.tla

# 4. The kernel's reentrant suspend -> rebase -> resume protocol, plus the broken variants TLC must refute
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/ReentrantRebase.cfg specs/tla/ReentrantRebase.tla
python scripts/verify_persistence_tla.py --model ReentrantRebase
```

- `specs/tla/TwoPhaseOutbox.tla` proves exactly-once external effects and eventual outbox drain under arbitrary actor crashes and at-least-once network redeliveries.
- `specs/tla/StashAndRoleTaskGate.tla` proves no stale-hash role-task responses, causal `stash_until` replay, and eventual publish under out-of-order message arrival.
- `specs/tla/ClusterOutboxProtocol.tla` proves linearizable actor commits (`NoSplitBrainOrLostUpdate`), deadlock freedom, exactly-once captures, `NoOutboxClearedBeforeDelivery`, and eventual end-to-end delivery across `ScaleUp`, `ScaleDown`, `SigkillPod`, stale Headless DNS ring skew, `pg_advisory_lock`, post-delivery `jsonb_set` outbox clearing, and autonomous stale-outbox reaper recovery.
- `specs/tla/LiveBundleUpgrade.tla` proves zero-downtime `v1 -> v2 -> v3` `MigrateInPlace` and `DrainInFlight` upgrades never mismatch handler vs. state schema (`NoSchemaVersionMismatch`), preserve `TryAdd` pins and pending outboxes, and never wedge the upgrade gate.
- `specs/tla/RoleTaskSlaRace.tla` proves mutual exclusion between `task` responses and Orleans `IRemindable` SLA timeouts across silo crashes, duplicate clicks, stale hashes, and duplicate reminder ticks (`ResponseAndTimeoutMutuallyExclusive`, `EventualSingleTerminalResolution`).
- `specs/tla/DistributedBudget.tla` proves cross-pod budget reservation/reconciliation with `SIGKILL` lease expiry never exceeds `MaxBudget` (`BudgetCeilingNeverExceeded`, `LedgerConservativeBound`).
- `specs/tla/ThreadAndQuarantine.tla` proves zero lost turns under multi-pod `[thread_field]` serialization (`NoLostThreadTurn`), no double-promotion during curation (`NoDoublePromotion`), strict `Restricted -> Public` taint non-interference (`RestrictedNeverLeaksToPublic`), and monotonic `git_memory_graph` sync.
- `specs/tla/ServerEndpointSecurity.tla` models an active Dolev-Yao network attacker against `aorg-server`'s `--admin-port` isolation, timestamped ingress HMAC replay window, `/internal/deliver` cluster secret, and role-bound JWT/HMAC approvals (`AdminNeverReachableOnPublicPort`, `NoUnauthenticatedMutation`, `NoExpiredReplayAccepted`, `NoDoubleApplyUnderReplay`, `NoUnauthorizedApproval`).
- `specs/tla/RoleTaskBrokerProtocol.tla` proves single-winner mutual exclusion (`SingleWinningOutcome`), stale-hash rejection (`NoStaleHashResolution`), and zero `_pending` map leaks (`NoPendingMapLeak`, `EventualResolutionAndCleanup`) under racing responders, SLA timeout, and HTTP caller disconnects.
- `specs/tla/MultiOrgControlPlane.tla` proves strict cross-tenant isolation (`StrictTenantIsolation`), pre-turn and pre-claim version fencing (`NoStaleBundleCommitAfterFence`), pause/delete enforcement for synchronous turns and queued inbox entries (`NoTurnExecutedWhilePausedOrDeleted`), that a paused backlog is never lost (`NoAcceptedLost`) and drains in order on resume (`LaneFifo`, `ResumedBacklogDrains`), that a deleted deployment incarnation's inbox is eventually purged even when purges fail and are retried (`DeletedScopePurged`), that a redeploy after delete never dispatches the old incarnation's entries (`NoStaleIncarnationDispatch`) while a late purge never touches the new one (`NoAcceptedLost`), and eventual cluster convergence (`EventualMultiOrgConvergence`) across Postgres `LISTEN/NOTIFY` drops + background registry polling (71,284 distinct states). `scripts/verify_persistence_tla.py` also requires a counterexample for each fence removed (`no_status_fence`, `no_gen_fence`), for skipping the purge on delete, for dropping the backlog on pause, and for scoping the inbox by the bare org id instead of the incarnation (`org_scope`).
- `specs/tla/ReentrantRebase.tla` models `TurnSession`'s suspend → rebase → resume protocol for reentrant turns, with interleaved turns, concurrent redeliveries of the same envelope, turns with up to two suspension points and rollbacks at any segment. It proves that no `+=` is lost (`NoLostAdd`), plain writes made before a suspension are applied by the commit (`PreYieldWriteSurvives`), the staged outbox is released only by the commit, exactly once (`OutboxOnlyOnCommit`), no envelope is applied twice (`NoDoubleApply`), and every suspended turn finishes (`AllTurnsFinish`). `scripts/verify_persistence_tla.py` also requires TLC to refute five broken variants: resuming on the stale draft, rebasing without the recorded `+=` additions, forgetting writes recorded before an earlier suspension, skipping the processed-id check on rebase, and releasing the outbox at a suspension point.

### Apalache (`--backend apalache`)

`SymbolicBackends.EmitTypedTlaModule` emits a Snowcat-typed TLA+ module (`--emit-tla <dir> --backend apalache`): `mailboxes` is a record of per-message-type bag channels (plus dedicated approval and timer/reminder tick channels), agent activation turns are tracked in a top-level `turn: Int` envelope field instead of patching `_ao_turn` into payloads, reentrant `suspended` turns are split per yield point with uniform outbox records, and every `VARIABLE` carries a Snowcat `\* @type:` annotation. Snowcat has no untyped null, so an absent optional string (`Str?`, `Id?` or an optional enum) is a reserved string that differs from every string literal in the module, and the module explores it as TLC does. An optional field of any other type (`Int?`, `Float?`, `Bool?` or a collection) cannot be absent in a typed module, so its emission is refused with a pointer to `--backend tlc`, which explores null for every type. The emitted module uses only standard TLA+ and is differentially fuzzed against BFS and TLC in `EngineDifferentialFuzzTests`. `aorg verify --backend apalache` and `aorg build --backend apalache` invoke `apalache-mc check` when installed on `PATH` (and fail closed when `apalache-mc` is missing). Because `apalache-mc check` performs bounded symbolic model checking (default `--length`), Apalache runs are always recorded with `exhaustive: false` in proof certificates and never mint `strict_formal` alone.

---

## Cross-language golden conformance

To keep the .NET and Python runtimes bit-for-bit identical without maintaining two compilers:

```bash
# Export golden OrgStepKernel vectors from .NET
aorg conformance examples/SimpleSupportDesk/desk.aorg -o src/langgraph/tests/fixtures/desk.conformance.json

# Replay and assert identical state fields, outcomes, and idempotency keys in Python
cd src/langgraph && .venv/bin/pytest -v
```

Every proof certificate also carries these vectors for its own IR, with the verifier kernel's outputs. A runtime started with `--require-runtime-conformance` (or `AORG_PROOF_REQUIRE_RUNTIME_CONFORMANCE`) replays them on its own kernel before admitting the bundle. See [Runtime binding](/verification/certificates-and-trust#runtime-binding).

---

## Testing the verifiers

### Engine differential fuzzing

`tests/AutoOrg.Tests/Fuzz` generates small random specs (seeded and deterministic) and checks that the BFS checker with and without reductions, TLC, and the runtime replay agree on each: same verdict, same violated property, and the same counterexample length. When two properties are violated, each engine must also fail the other's property checked alone. A safety counterexample that doesn't reproduce on the runtime has to be explained by a documented replay difference (see [Replaying counterexamples on the runtime](/verification/model-checking#replaying-counterexamples-on-the-runtime): a voluntary agent escalation after emitting, or another actor invariant's live guard rolling back an earlier turn). `EngineDifferentialFuzzTests` runs a fixed set of seeds; set `AORG_FUZZ_SEEDS=<count>` (optionally `AORG_FUZZ_START` and `AORG_FUZZ_REPORT=<absolute path>`) to run more:

```bash
AORG_FUZZ_SEEDS=1000 dotnet test tests/AutoOrg.Tests --filter FullyQualifiedName~EngineDifferentialFuzzTests.EnvironmentSeeds
```

`Unrepresentable` records an expected TLA+ exactness or integer-range refusal separately from `Agree`. Neither this nor a state-budget `Skipped` result is evidence of agreement between engines. A conflicting verdict or a failed runtime replay still counts as `Disagree`.

TLC explores the same derived value domains as the BFS checker, so agreement between them can't reveal a domain that skips a reachable violation. Many generated specs therefore carry a *domain probe*: a condition built from constructs whose domains are easy to get wrong (two values compared with an offset, `size`/`len`/`count`, `abs`, a judge output compared with a state field, a tight extern `ensures`, Bool/enum/Hash bounds). When BFS passes a spec, `RandomRuntimeWalker` runs random concrete executions on `OrgStepKernel` with values drawn independently of the derived domains (the spec's literals and their neighbours, small and large numbers, strings of many lengths) while staying inside the verified scope; none of them may break an invariant. Walks resolve decisions with each `tunable` fixed at one of its envelope points, charge pre-commit and irreversible tool spend (so `correlation_cost` invariants are checked too), follow guard-blocked turns, and park reentrant turns at a pre-commit effect to resume them later rebased onto the latest state. Under `auto_domains: false` they draw explicitly bounded payload fields from their bounds only. Generated specs may also carry a TLA+ *parity block* (`SpecFuzzer.ParityBlock`): an actor keyed by a `Str` field mixing `Int`/`Float` arithmetic, table decisions with tunables, `utility` scores, string operations, large `Float` values, irreversible spend before a guard, and reentrant set updates. A *type probe* (`SpecFuzzer.TypeProbe`) adds value-representation cases: `Float` regions narrower than a micro-unit, string literals equal to the domains' placeholder names, an `Int` emitted into a `Float` field, and an `Int` bound beyond int32. BFS and TLC must agree on every construct; the only TLC result accepted without a verdict is its refusal (an exactness or 32-bit range error) of a type probe whose values TLA+ can't represent. Walks also send `Int` payloads beyond int32 now and then, which the runtime boundary must reject.

#### Brute-force TLC oracle

A second independent oracle runs TLC with *brute-force domains* (`BruteForceDomains`, passed as an `ITlaValueDomains`) built from a plain scan of the spec's literals rather than `ValueDomains`:

- **`Int`**: `-3..3`, every numeric literal rounded down and up with ±1 neighbours, and the int32 edges (`min+1`, `min+2`, `max-1`, `max`; omitted on rerun if TLC's 32-bit arithmetic overflows).
- **`Float`**: multiples of `0.25` in `-2..2`, plus every literal and its ±0.001 neighbours.
- **`Str`**: `""`, `"a"`, `"b"`, `"ab"`, `"ba"`, `"abc"`, `"aaaa"`, every string literal, and strings of each length named by a non-negative integer literal ±1.
- **`Bool`, enums, `Hash`, and judges**: all `Bool` and enum values, `H1`–`H3` for `Hash`, and judge probabilities at multiples of `0.1` plus each literal in `[0, 1]` and its ±0.001 neighbours.

These domains stay inside the verified scope just like the random walks. `Id` fields and actor keys keep the checker's key universe, `bounds` values are included, `auto_domains: false` fields use only their bounds, and extern results include `ensures` boundary neighbours.

To keep TLC finishing, the oracle picks the widest of four range levels whose payload and judge-cell sets stay at or below 160 elements. A TLC timeout (`AORG_FUZZ_ORACLE_TIMEOUT`, default 60 s) falls back to the narrowest level; specs that still do not fit are skipped. If BFS passes a spec and this TLC run finds a violation, that is a false pass. `BruteForceOracle` greedily shrinks the spec while keeping the divergence and prints the minimized spec with TLC's counterexample. Violations caused only because no brute-force extern result satisfies `ensures` are marked inconclusive.

The fixed seeds always run this oracle with a 10 s TLC budget (`AORG_FUZZ_BRUTEFORCE=0` disables it). Set `AORG_FUZZ_BRUTEFORCE=1` to enable it on environment seeds:

```bash
AORG_FUZZ_BRUTEFORCE=1 AORG_FUZZ_SEEDS=1000 AORG_FUZZ_REPORT=$PWD/fuzz.txt dotnet test tests/AutoOrg.Tests --filter FullyQualifiedName~EngineDifferentialFuzzTests.EnvironmentSeeds
```

### Prover soundness fuzzing

`tests/AutoOrg.Tests/InductionDifferentialFuzzTests.cs` checks `aorg prove` against the real runtime kernel:

1. It generates random specs inside the fuzz-validated fragment (`InductionFuzzFragment`): one or more keyed or singleton, optionally reentrant actors, enum and `Hash` state and message fields, optional agents as senders, timers and reminders (`on timer`/`on reminder`, `timer`/`cancel timer`, `reminder`/`cancel reminder`), multi-domain assume/guarantee contracts (including cyclic A/G), guards, `Int` arithmetic at the int32 edges, `Float`/`Double` arithmetic up to overflow to ±∞, `Double`/`Decimal`/`Int64` message fields, strings and bools used as numbers, defaults that don't match their declared type, actors sometimes listed under a domain's `agents:`, first/unique/utility/collect/protocol decisions with tunables, judges, externs with `ensures`, pre-commit and irreversible tool calls, `stash_until`, approvals and actor-to-actor, actor-to-agent, and external emits.
2. It runs `aorg prove` on each spec.
3. Every invariant, suggested lemma, guarantee, discharged assumption and inferred sender contract reported as proven is checked against many random executions of `OrgStepKernel`. Those runs use worst-case payloads (all delivered envelopes, external, agent-emitted, and actor-to-actor, coerced by declared type at the runtime boundary), scheduled timer/reminder ticks, judge, extern, and tool results, random tunable overrides, stash replays, duplicate envelopes, and reentrant interleavings rebased just like the engine. The kernel runs without its own invariant rollback, so proofs cannot lean on it.
4. A break is a false proof. It is shrunk to a minimal spec and printed with the runtime trace.

The generator mixes memory writes, escalations and role-set updates into random handlers. A focused generated family checks proved invariants across repeated approvals by two roles. The fuzzer samples arbitrary approval requests and uses the runtime's `ActorStateCodec.Materialize` to construct the replies. Tests observe committed `append`, `curate` and `escalate` entries on both branches, compare `size`/`len`/`count` on strings and sets against concrete lengths and distinct counts, and exercise `is_empty`/`non_empty`/`not_empty`. Both the solver and the kernel must refute deliberately false zero-size and single-approver claims.

This checks actor state around outbox effects, **not** downstream memory persistence, escalation delivery or the synthetic correlation-level `escalated` flag. The solver models string length as an arbitrary nonnegative integer, not exact string contents. Skipped or inconclusive obligations are not evidence of agreement.

The test runs whenever a solver is available. The budget is set with `AORG_FUZZ_SPECS` (default 24), `AORG_FUZZ_SEED`, `AORG_FUZZ_RUNS` (executions per spec, default 150), `AORG_FUZZ_STEPS`, `AORG_FUZZ_PARALLEL` and `AORG_FUZZ_REPORT`:

```bash
AORG_FUZZ_SPECS=2000 AORG_FUZZ_SEED=11 dotnet test tests/AutoOrg.Tests --filter InductionDifferentialFuzz
```

### Per-spec translation validation

The fragment above says which *kinds* of spec the fuzzer exercises; it says nothing about the spec being proved. `aorg prove` therefore also validates the encoding of the **actual handlers** behind each proved obligation (see [Translation validation](/verification/unbounded-proofs#translation-validation)): real `OrgStepKernel` turns on random, boundary and solver-generated inputs must be outcomes the SMT encoding admits on exactly those inputs. A mismatch is reported as a likely encoder bug and the obligation stops counting as fuzz-validated. `TranslationValidationTests.GeneratedSpecs_KernelTurnsStayInsideTheEncoding` runs the same check on the fuzzer's generated specs (`AORG_TV_SPECS`, `AORG_TV_SEED`, `AORG_TV_FIRST`; `AORG_TV_DUMP=<dir>` writes the specs).

It is sampling evidence, not a proof. A divergence on inputs no sample reaches, for example a `>` that should be `>=` exactly at the boundary, can go unnoticed. It does not replace or relax the static fragment for `strict_formal`; it can only withdraw `fuzzValidated`.

---

## What is machine-proven about the verifier itself

The fuzzers above test the engines against each other and against the runtime. The reasoning rules the engines rely on are also proven in TLA+ and checked by the TLA+ Proof System (`tlapm`) in `specs/tla/proofs/`. The `tlaps-proofs` CI job reruns the checks whenever a proof changes. Each module models the abstract structure a rule depends on, not the `.aorg` language, and states as explicit assumptions what the C# code establishes. [`specs/tla/proofs/README.md`](https://github.com/danielgerlag/auto-org/blob/main/specs/tla/proofs/README.md) maps every theorem to the code and lists its assumptions.

| Rule | Used by | Theorem |
| :--- | :--- | :--- |
| Given exact threshold and equality-band boundaries, sampling each scalar cell preserves all matching-row patterns for Boolean combinations of those comparisons | `NumericPartition.Complete` in `DecisionTableAnalysis.Floats` | `NumericPartition.Completeness`, `NumericPartition.RowPatterns` |
| Per-key induction: if every turn, split at its suspension points and resumed on an arbitrary invariant state with its writes rebased, preserves `Inv`, every interleaving does | `aorg prove` | `PerKeyInduction.Soundness`, plus `RebaseIdempotent`, `RebaseFrame` and `RebaseNoLostAdd` for `TurnSession.RebaseState` |
| Same-key relations: if fresh keys satisfy the relation and every committed turn (and every discarded rolled-back delivery) at a key preserves it, with ghost in-flight counts and sums updated by that turn's consumption and same-key emissions, every interleaving does | `aorg prove` | `KeyedRelationInduction.Soundness`, `AggUpdate`, `CountIsAdditive` |
| Circular assume/guarantee, under exactly the prover's gates (every allowed sender is an actor or agent of a peer domain exporting the message; or, for inferred sender contracts, every allowed sender is an actor with a contract for the message), agent check and discharge | `aorg prove` | `AssumeGuarantee.Soundness` |
| Ample sets per correlation key (safety only, pending-count-neutral steps only, cycle proviso) preserve verdicts | BFS checker | `PartialOrderReduction.VerdictPreserved` |
| One state per renaming of interchangeable `Id`s preserves safety and liveness verdicts | BFS checker | `SymmetrySafety.NoMissedViolation`, `NoMissedFailure`, `SymmetryLiveness.Lift`/`Project` |
| The fair-SCC check reports a violation of `eventually P` iff the TLA+ spec with per-class weak fairness admits a fair behaviour that never satisfies P | BFS checker | `FairSccLiveness.FairSccCorrect`, `LivenessVerdict.Verdict` |

The kernel's suspend → rebase → resume protocol is model-checked with TLC in `specs/tla/ReentrantRebase.tla` (see [External TLA+ and TLC verification](/verification/external-and-assurance#external-tla-and-tlc-verification-backend-tlc)).

What remains trusted:

- **The step from C# to model.** Each assumption names the code that establishes it, for example `Select`'s checks for partial-order reduction or `SymmetricIds`' syntactic checks for symmetry. The C# itself is not proven to meet them.
- **The symbolic encoding.** That `SymbolicEncoder` encodes handler semantics faithfully is tested by prover soundness fuzzing and per-spec translation validation, not proven.
- **Derived value domains.** The scalar proof covers one finite ordered interval with supplied cuts. It does not prove cut discovery, binary64 equality-boundary computation, integer sampling, tunable optimization or `ValueDomains` as a whole. The random runtime walker and the brute-force TLC oracle test domain derivation independently.
- **Runtime facts the contracts rest on.** Sender names are authentic, agents emit only their declared routes, and payloads carry values of their declared types.
- **The tools themselves.** The SMT solver, TLC and `tlapm` are trusted, and 128-bit state fingerprints are assumed not to collide.

Certificates can reduce what a *deployment* trusts. [Checked evidence](/verification/certificates-and-trust#checkable-evidence-and-checked-formal) lets a loader re-derive each unbounded invariant proof from the IR and discharge it with its own solver, or with Carcara for an embedded Alethe proof, instead of trusting the signer. The encoder remains trusted. [Soundness advisories](/verification/certificates-and-trust#verifier-soundness-advisories) revoke certificates from builds later found unsound. [Transparency logs](/verification/certificates-and-trust#transparency-logs) make every signed certificate publicly auditable.
