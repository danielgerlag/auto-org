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

## Three verification layers

| Layer | Engine | What it proves |
| :--- | :--- | :--- |
| 1. Static and taint analysis | `AutoOrg.Core.StaticAnalyzer` | Policy tool firewalls (`AORG001`), `Restricted` memory non-interference (`AORG003`), two-phase irreversible return bans (`AORG012`), and tool op arity checks (`AORG013`/`AORG014`). |
| 2. Continuous `tunable` and SMT proofs | `DecisionIntervalProver` (C#) and Z3 SMT (`autoorg.z3_verifier`) | Universal completeness and mutual exclusion across every real value inside `tunable(default, min..max)`, plus unbounded integer monotonicity and symbolic BMC over `(-∞, +∞)`. |
| 3. Bounded state-space model checking | `AutoOrg.Verify.OrgModelChecker` (BFS) and `TlaEmitter` (`.tla` + `.cfg`) | Safety (`invariant`), progress (`temporal`), race conditions, TOCTOU stale-approval slips, and causal `stash_until` ordering within the verified scope, emitting minimal step-by-step counterexample traces plus a coverage and vacuity report. |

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
