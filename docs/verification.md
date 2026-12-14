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

## Three verification layers

| Layer | Engine | What it proves |
| :--- | :--- | :--- |
| 1. Static and taint analysis | `AutoOrg.Core.StaticAnalyzer` | Policy tool firewalls (`AORG001`), `Restricted` memory non-interference (`AORG003`), two-phase irreversible return bans (`AORG012`), and tool op arity checks (`AORG013`/`AORG014`). |
| 2. Continuous `tunable` and SMT proofs | `DecisionIntervalProver` (C#) and Z3 SMT (`autoorg.z3_verifier`) | Universal completeness and mutual exclusion across every real value inside `tunable(default, min..max)`, plus unbounded integer monotonicity and symbolic BMC over `(-∞, +∞)`. |
| 3. Exhaustive state-space model checking | `AutoOrg.Verify.OrgModelChecker` (BFS) and `TlaEmitter` (`.tla` + `.cfg`) | Safety (`invariant`), progress (`temporal`), race conditions, TOCTOU stale-approval slips, and causal `stash_until` ordering, emitting minimal step-by-step counterexample traces. |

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
