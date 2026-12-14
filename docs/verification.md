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
