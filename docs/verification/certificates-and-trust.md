---
title: Assurance Policies & Proof Certificates
description: Opt-in assurance policies, proof-carrying OrgBundle certificates, StrictFormal admission checks, canonical hashes, DSSE signing, and the proof trust chain (checked evidence, soundness advisories, transparency logs, runtime binding).
---

# Assurance policies & proof certificates

## Assurance policies

Declare **one** named `assurance` block in the root org to make requirements mandatory for `aorg verify`, `aorg build` and bundle admission. The name labels diagnostics; there is no profile switch. Omit the block to keep existing behavior. For example, save this as `jobs.aorg`:

```aorg
org Jobs version "1.0.0"

msg Start(id: Id)
actor Job[id: Id] {
  state { started: Bool = false }
  on s: Start from Client { started = true }
}
verify Lifecycle {
  bounds { Id: {"J1"} }
  input Client: Start -> Job
  temporal Starts: eventually forall j in Job: j.started
}
assurance Production {
  require verified liveness
  require no_vacuity
  require mutation_score >= 95%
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
| `require protected irreversible_effects` | Every declared `irreversible` operation must have a matching effect contract across the verify blocks. Calls in either branch must use the contract's actor, tool and operation; no direct agent grants. Each contract needs a bounded proof with positive triggers. Coverage counts committed triggers per contract, not visits to every source line. |
| `require no_vacuity` | No vacuous property, even an invariant otherwise discharged by induction. Unexercised handlers are reported separately. |
| `require mutation_score >= 95%` | Complete full-scope mutation evidence meeting a whole percentage from 0 to 100. |

Verify block names must be unique, and property names must be unique within each block across all property kinds, even without an assurance declaration. Check the per-property scope, bounds, limits reached, triggers and unprotected operations in the report. Non-`approved_by` effect contracts (`invariant` and `at_most_once`) and `effect_hash(...)` expressions lie inside `InductionFuzzFragment`, so `require protected irreversible_effects` and `require unbounded safety` can be combined on the same gatekeeper actors when their effect contracts do not use `approved_by`. `approved_by` depends on bounded approval history, not an unconditional SMT proof, so specs with `approved_by` fail closed under `require unbounded safety` or `--backend induction`. `aorg prove` and `aorg mutate` remain individual diagnostics, not policy certificates.

The report gives the number of distinct triggering actor keys for each recurring response and distinct matching tuples for each precedence property. Both need a positive trigger count and a proved finite result. Neither can be discharged by an unbounded invariant.

A ranking annotation provides additional evidence when induction runs. Its conclusion depends on reliable, weakly fair delivery of fresh self-messages **per key**. It is outside the fuzz-validated fragment, cannot replace the bounded response, and does not satisfy `unbounded safety`. With assurance enabled, a skipped or inconclusive requested rank blocks certification; a BFS-only run makes no rank claim. Both runtimes recheck the induction fragment over each fuzz-validated obligation's cone in the executing IR.

**Conservation and assurance cannot be combined.** A [conservation claim](/verification/unbounded-proofs#cross-actor-conservation) makes the whole spec ineligible for `strict_formal`, even if every bounded property passes. `verify` and `build` reject this combination rather than dropping the equation or lowering the admission policy. Use `aorg prove` to inspect the conditional kernel result separately. Python does not admit conservation bundles.

The policy is part of the IR, contract and law hashes. Changing it requires redeployment rather than a law-only hot swap. Even development and unsafe admission settings require trusted evidence when a policy is present. Deploy a sealed bundle, not raw source. Both runtimes evaluate the actual signed certificate, not its unsigned copy. .NET can instead use `--reverify` to regenerate **all** required evidence (including induction and mutation when requested); evidence from different attempts is never combined. Python needs a trusted signature. Keep the host's own strict policy for deployments that must reject unsigned bundles even when the incoming org declares no assurance.

## Proof-carrying bundles: certificates and trust

`aorg build` seals a **proof certificate** into every `OrgBundle`. Under `ProofPolicy.StrictFormal` a runtime never trusts an unsigned tier claim: it accepts a bundle only when either

1. the attestation's DSSE envelope is signed by a **trusted key** and the signed certificate proves *this exact bundle*, or
2. the runtime **re-verifies on load**: it re-runs exhaustive BFS and any additional checks the [assurance policy](/verification/certificates-and-trust#assurance-policies) requires and gets a certificate with zero blockers.

`ProofPolicy.DevBfs` still accepts the unsigned summary (`tier`, `passed`) for local development. If an unsigned certificate is present, it must name the bundle's own `contractSha256`/`lawSha256`.

`aorg build --backend bfs|tlc|apalache|z3|induction` runs the same pipeline as `aorg verify` (a failing check fails the build) and records each engine in the certificate.

### When is a proof `strict_formal`?

`--strict` requires exhaustive **finite** evidence. Even with `--backend induction`, a completed solver run can leave an invariant unproved. The CLI marks invariant coverage `FINITE ONLY` when none has a validated unbounded proof and `PARTIAL UNBOUNDED SAFETY` when only some do. Use `assurance Production { require unbounded safety }` to reject both cases.

The tier is derived, never chosen. A certificate is `strict_formal` only when every rule below holds. Runtimes re-check these rules from the signed fields (`.NET` `ProofCertificate.StrictFormalBlockers`, Python `strict_formal_blockers`), so a trusted signer can't sign its way past them:

| Rule | Why |
| :--- | :--- |
| `passed` and `exhaustive` are true. | Every `verify` block was explored to a fixpoint by an exhaustive engine. The BFS checker fails closed when it hits its state limit, so a truncated run never passes. |
| `coverage.verifyBlocks > 0` and `coverage.propertiesChecked > 0` | A spec with no `verify` block, or no `invariant`/`temporal`, is a **vacuous** proof. It still builds, but only as `dev_bfs`. |
| `coverage.truncated == false` | No partial exploration. |
| `coverage.vacuousProperties` is empty, except for invariants with a fuzz-validated unbounded proof | Vacuous results count toward `propertiesChecked`, not `propertiesProved`. Only an invariant can be discharged by induction (below). |
| Every legacy `temporal` result has `holdsInitially: false` | An `eventually` goal true at step zero is recorded as `vacuous`, even if later false. Older temporal certificates without this evidence must be rebuilt or reverified on load. |
| Each `response` or `precedence` result has `triggerCount > 0` | Strict admission requires exhaustive bounded BFS evidence matching the declared IR claims and certificate bounds. Never-triggered properties are vacuous; an inductive invariant cannot discharge them. |
| `coverage.decisionsProved == coverage.decisionsTotal`, `coverage.decisionsSkipped == 0`, and no engine skipped a table | Every declared `first` or `unique` table requires universal completeness. `unique` also requires universal mutual exclusion. An additional engine such as Z3 reports its own skips; these also block `strict_formal`. |
| Every bounded property is `proved` (or a discharged `vacuous`), and no unbounded result is `violated`. | Both runtimes derive the full list from the executing IR, even without `assurance`. Each invariant, `eventually`, response, precedence and effect needs its own bounded BFS result matching the block, kind and name, including multiplicity. The checked, proved and vacuous counts must agree. Unbounded results never replace missing bounded evidence. |
| Every requested engine (`engines[].required`) completed and passed. | `--backend z3` without an installed solver, `--backend induction` without an SMT solver, or a backend with nothing to check doesn't count as having run. |

`coverage.unreachableHandlers` lists handlers the bounded run never exercised. It is informational and doesn't block the tier.

Decision coverage counts **tables**, not rows, calls or individual obligations. A table counts as proved only when all of its obligations are proved. For `Judgment` and `Judgment<T>` parameters, an unconditional row (`true => ...` or a final `else` in `first`) establishes row coverage for all inputs; it does not prove that evaluating predicates or results is error-free. Only a table with at most one row establishes exclusion structurally. Other Judgment obligations are reported as `skipped` (bounded only), not as counterexamples. For example, calling a table only when `j.risk < 0.6` cannot rule out a gap at `0.6`. A passing bounded run can still produce a `dev_bfs` bundle, but `build --strict` and `assurance` reject it.

Older certificates that omitted a claim or a decision table must be rebuilt and signed again, or reverified on load in .NET. Reducing the coverage totals or changing the certificate bounds cannot remove an obligation from the IR.

**After a verifier soundness fix, rebuild and re-sign affected bundles** with the corrected verifier (`aorg build org.aorg --strict --sign-key local.key.pem`). Even a complete claim list can pass structural checks while carrying an old, incorrect result. Use `--min-verifier-version` only with a genuinely newer release containing the fix: SemVer ignores `+commit` build metadata. To reject exactly the affected builds (by version range, assembly hash or feature), publish a [soundness advisory](/verification/certificates-and-trust#verifier-soundness-advisories).

In .NET, `--reverify` is a fallback: a qualifying trusted signature wins first. To force a fresh local check without rebuilding, run `aorg verify-bundle org.orgir.json --reverify` with `AORG_PROOF_TRUSTED_KEYS` unset and no `--trusted-key` arguments. This checks the bundle but does not replace its certificate.

`--backend tlc` adds an exhaustive TLC run. `--backend apalache` runs bounded symbolic model checking (`apalache-mc check`, recorded with `exhaustive: false` so Apalache alone never mints `strict_formal`; see [Apalache](/verification/external-and-assurance#apalache-backend-apalache)).

### Unbounded results (`--backend induction`)

`aorg build --backend induction` runs `aorg prove` after the bounded checks and records an `induction` engine run plus one property result per obligation, with `scope: "unbounded"` and `engine: "induction"`. Invariant obligations are recorded under each `verify` block that declares the invariant, so they line up with the bounded results; contracts are recorded under their `Domain.Contract` name with kind `guarantee` or `assumption`.

- A `VIOLATED` obligation (a real bug: an invariant or guarantee broken by a trace reproduced end-to-end on the whole-org kernel, or a guarantee on a message an agent of the domain emits) fails the build. A `LOCALLY REACHABLE` obligation (the actor's own turns reach a violation, but no producer trace emits its inputs) is recorded as `skipped`, like a counterexample to induction.
- Unsupported, unknown, not-inductive and undischarged state, ranked response or message obligations are recorded as `skipped`. With induction requested, an unproved `effect` obligation prevents certification. [Conservation](/verification/unbounded-proofs#cross-actor-conservation) is induction-only: a missing or unproved claim fails the build.
- Proved invariants, non-`approved_by` effect contracts, guarantees and assumptions carry `fuzzValidated`: whether the obligation's cone of influence fits the structural allow-list used by the [differential soundness fuzzer](/verification/external-and-assurance#prover-soundness-fuzzing). This is **not** a claim that the particular spec was fuzzed or that testing proves the encoder sound. `fuzzValidatedFragment` is true when at least one obligation was proved and every proved obligation qualifies. The engine's `detail` lists exclusions.

`InductionFuzzFragment` covers one or more keyed or singleton actors (optionally reentrant), optional agent senders, enums, any number of `verify` blocks and domains (including assume/guarantee contracts, [inferred sender contracts](/verification/unbounded-proofs#inferred-sender-contracts), and non-`approved_by` irreversible `effect` contracts), explicit non-overlapping message sources, and timer and reminder handlers. State types are `Int`, `Float`, `Double`, `Bool`, `Str`, `Hash`, `Set<Str>`, `Set<Role>` and enums. Message fields are scalar (`Id`, `Int`, `Float`, `Double`, `Decimal`, `Int64`, `Bool`, `Str`, `Hash`) or enums; set-valued payloads remain outside the fragment. Expressions include `effect_hash(...)`, and the generator includes `first`, `unique`, `utility`, `collect` and `protocol` decisions. Membership is checked **per obligation** over its cone of influence: the invariant's or non-`approved_by` effect contract's actor (or the actors emitting a guaranteed or assumed message), transitively every actor emitting a message the cone handles, and the messages, decisions and externs they use. Both runtimes recompute the cone from the executing IR when they check `fuzzValidated`. Statements in the compiled IR are limited to `require`, assignment, `if`, decision calls, `judge`, `extern`, `call`, `emit`, `stash_until`, `assign`, `append`, `curate`, `escalate`, and scheduling or cancelling timers and reminders.

Only a proved, fuzz-validated inductive invariant discharges bounded vacuity of the same invariant. It cannot establish temporal progress or discharge a vacuous bounded `effect` contract. Unbounded results never replace a property's bounded result, and a violated result always blocks.

`ranked_response` results record `ranking: { "field": "remaining", "fairDelivery": "Tick" }` separately from the bounded `response` and its trigger count. Proved ranks carry `fuzzValidated: false`; they are informational, never a substitute for BFS evidence. The law, IR and abstraction hashes bind the annotation. Both runtimes check that completed induction results match the ranked declarations.

**Completed engines are not a list of successful obligations.** The fragment covers `Set<Role>` state, memory appends, `effect_hash(...)` and non-`approved_by` effect contracts, while `approved_by` remains bounded-only. `aorg build examples/SimpleSupportDesk/desk.aorg --strict` qualifies through exhaustive finite verification. Adding `--backend induction` fails because `approved_by` needs committed approval history; the other three obligations (`HighRefundRequiresManager`, `RefundMatchesRecord`, and `OneRefundPerTicket`) are proved unboundedly and fuzz-validated in `aorg prove`.

An `Int64` state field instead makes the invariant unsupported: `aorg prove` exits nonzero, but a strict build can still report `bfs+induction` with **zero unbounded proofs** if BFS qualifies. The certificate records `result: "skipped"` with `inductionStatus` and `detail` for diagnosis. A missing solver is different: the requested engine did not complete, so a strict build fails.

Mission Control's **Assurance** page classifies a certificate's results into the [assurance matrix](/verification/unbounded-proofs#assurance-matrix) shown by `aorg verify` and `aorg prove`. .NET hosts send the matrix computed from the loaded law as `attestation.assuranceMatrix`. For Python hosts and local bundles, the page derives it from the certificate alone. Certificates record the union of every obligation's fragment exclusions, and without the law the page cannot tell which belong to a given property, so its reason may differ from the CLI's. The matrix is an unsigned reading aid, not part of the certificate.

### Certificate format

The certificate is a JSON object (`predicateType` `https://auto-org.dev/proof-certificate/v1`):

```json
{
  "schema": "https://auto-org.dev/proof-certificate/v1",
  "orgName": "CertDesk", "orgVersion": "1.0.0",
  "contractSha256": "…", "lawSha256": "…",
  "irSha256": "…",            // canonical hash of the whole `ir` object
  "abstractionSha256": "…",   // canonical hash of `ir.verifications` (bounds, inputs, properties)
  "tier": "strict_formal", "engine": "bfs", "exhaustive": true, "passed": true,
  "verifier": { "tool": "aorg-verify", "version": "0.1.0+<commit>", "assemblySha256": "…" },
  "bounds": [ { "verify": "PayProof", "bounds": { "amount": ["10", "200"], "MaxMailboxes": ["3"] },
                "externalEmits": ["Client:Pay->PayActor"], "invariants": ["NonNeg"], "temporals": [],
                "assumptions": { "worldInputs": ["Client:Pay->PayActor (fair)"],
                  "delivery": "reliable unordered mailbox; fresh inputs, no transport loss or duplication; ephemeral timers may be lost",
                  "fairness": "not used for safety" },
                "autoDomains": true, "derivedDomains": { "msg:Pay.amount": "{…}" },
                "reductions": [], "limitsHit": [] } ],
  "coverage": { "verifyBlocks": 1, "propertiesChecked": 1, "propertiesProved": 1, "exploredStates": 10,
                "transitionsExplored": 14, "decisionsTotal": 1, "decisionsProved": 1, "decisionsSkipped": 0,
                "truncated": false, "vacuousProperties": [], "unreachableHandlers": [] },
  "properties": [ { "verify": "PayProof", "name": "NonNeg", "kind": "invariant", "result": "proved", "engine": "bfs" },
                  { "verify": "", "name": "Route.UniversalCompleteness", "kind": "decision", "result": "proved", "engine": "decision-interval" } ],
  "engines": [ { "name": "bfs", "required": true, "completed": true, "passed": true, "exhaustive": true,
                 "statesExplored": 10, "transitionsExplored": 14, "decisionsChecked": 0, "decisionsSkipped": 0, "detail": "…" },
               { "name": "decision-interval", "required": false, "completed": true, "passed": true, "exhaustive": false,
                 "statesExplored": 0, "transitionsExplored": 0, "decisionsChecked": 1, "decisionsSkipped": 0, "detail": "…" } ],
  "issuedAt": "2026-12-14T19:00:00.0000000+00:00"
}
```

Each `bounds` record states the abstraction its `verify` block was checked under: the declared bounds, `autoDomains` (`false` in bounds-only mode), the `derivedDomains` actually explored, optional `refinedBounds` (values added by `--refine-domains`), the `actorKeyCounts` (instances explored per actor), the `reductions` applied, the scope limits the exploration reached (`limitsHit`, the `Bound:` warnings), and optional `domainApproximations` (informational transparency notes when derived domains are approximate—such as arithmetic accumulation or capped string/collection sizes; omitted when none were reported and surfaced by `aorg build` and `aorg verify-bundle`, without blocking `strict_formal`). `assumptions` records delivery, scheduling granularity and each input's mode in declaration order. Older certificates omit `assumptions`, `refinedBounds`, and `domainApproximations` and remain valid. Explicit `fair` and an omitted suffix produce identical IR; `optional` and `fair_delivery_per_key` are bound by the IR and abstraction hashes.

Two optional fields support the [proof trust chain](/verification/certificates-and-trust#the-proof-trust-chain): `evidence` (checkable evidence for unbounded results) and `runtime` (golden kernel conformance vectors). Neither is consulted by the `strict_formal` rules above. Certificates without them stay valid.

With `--backend induction`, `properties` also holds unbounded results such as `{ "verify": "PayProof", "name": "NonNeg", "kind": "inductive_invariant", "result": "proved", "engine": "induction", "scope": "unbounded", "fuzzValidated": true }`, and `engines` an `induction` run with `fuzzValidatedFragment`.

The manifest carries it as `attestation.certificate`, an unsigned, readable copy that `StrictFormal` ignores. It also carries `attestation.envelope`, a [DSSE](https://github.com/secure-systems-lab/dsse) envelope (`payloadType: application/vnd.in-toto+json`) whose payload is an [in-toto Statement v1](https://github.com/in-toto/attestation). The statement's subjects are `<org>@<version>/ir`, `/contract`, and `/law` with their SHA-256 digests, and its `predicate` is the certificate. Signatures are ECDSA P-256 over SHA-256 of the DSSE pre-authentication encoding, DER-encoded. `keyid` is the SHA-256 of the signer's DER SubjectPublicKeyInfo.

### What a runtime checks under `StrictFormal`

1. Recompute `contractSha256` (and, in `.NET`, `lawSha256`) from the IR.
2. Verify a DSSE signature against a trusted key, then read only the signed payload.
3. Require the signed certificate's `contractSha256`, `lawSha256`, `irSha256`, and `abstractionSha256` to match the bundle. `irSha256` covers everything the runtime executes, so editing the IR and recomputing `contractSha256`/`lawSha256` still fails. `abstractionSha256` covers the `verify` bounds, which `law_sha256` intentionally excludes. Widening or narrowing a bound invalidates the certificate without changing the law hash used for hot-swap.
4. Require `tier == "strict_formal"` and zero blockers (table above).
5. Apply any configured [trust-chain](/verification/certificates-and-trust#the-proof-trust-chain) requirements: transparency-log inclusion of the signed payload, soundness advisories, kernel conformance and checked evidence. A signed certificate that fails them falls back to on-load re-verification when that is enabled.

With on-load re-verification instead of a signature (steps 2 and 3), the .NET runtime derives the certificate from the spec it is about to execute, after step 1 has checked the claimed hashes against that spec. The certificate binds to the recomputed hashes, so an older manifest whose `ir` spells a whole-number double as `0` rather than `0.0` can still re-verify. Re-verification cannot override a contract or law hash mismatch.

A manifest with duplicate top-level properties is rejected so the hashed `ir` is the executed `ir`.

### Canonical hashes

`irSha256` and `abstractionSha256` use a canonical JSON form that both runtimes compute identically:

- Object keys are sorted by UTF-16 code units, and duplicate keys are rejected.
- Strings use minimal escaping (`\" \\ \b \f \n \r \t`, other control characters as `\u00xx`).
- Integer literals are written as plain integers.
- Every other number, including a whole-number float such as `2.0`, is written as `<shortest-round-trip digits>e<exponent>`: `0.1` → `1e-1`, `2.0` → `2e0` (distinct from `2`).

Bundle manifests write every double with a fraction (`2.0`, never `2`), and both runtimes read `2` as an `Int` and `2.0` as a `Float`, so a `Float` literal or bound keeps its type through a bundle. The law hash likewise renders a whole-number `Float` literal as `5.0`. Hashes changed only for specs with whole-number `Float` literals or `Float` bounds.

Windows source files are supported. The parser normalizes source text to LF before tokenizing, including multi-line directives. Canonical contract and law lines and manifest formatting use LF on every platform.

Neither runtime accepts a CRLF contract hash or substitutes CRLF directives when checking a signed `irSha256`. .NET also rejects CRLF law hashes. Rebuild affected preview bundles with `aorg build` and sign again if required. A running deployment can hot-swap to a verified rebuild with the same contract: the runtime compares the candidate's verified contract hash with the contract computed from the active IR.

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
| `.NET` library | `OrgBundle.FromManifestJson(json, ProofPolicy.StrictFormal, new ProofTrustOptions { TrustedKeys = … })`, `OrgFabricEngine(..., proofTrust: …)`, `new OrleansActorSettings(bundle, config, policy, trust)` | `ProofTrustOptions.MinVerifierVersion` or `AORG_PROOF_MIN_VERIFIER_VERSION` | `ProofTrustOptions.None.WithReverification()` (`AutoOrg.Verify`) |
| Python | `verify_bundle_integrity(bundle, "strict_formal", trusted_keys=[pem, …])`, `AutoOrgLangGraphEngine(..., proof_trusted_keys=[…])` | `min_verifier_version="…"` / `proof_min_verifier_version="…"` or `AORG_PROOF_MIN_VERIFIER_VERSION` | Not available. Python runtimes need a signed certificate. |

The trust-chain options in the next section are configured the same way in each runtime.

The policy a host starts with also applies to every later upgrade, and the caller of an upgrade can't weaken it: `UpgradeBundleAsync` in .NET, `upgrade_bundle` and `hot_swap_bundle` in Python, and `MigrateStateAsync` on Orleans grains. A grain that stored a bundle checks it again when it activates, and [stops if the host refuses it](/sdk/dotnet-hosting#a-grain-whose-stored-bundle-is-refused). With re-verification on load, each silo proves each stored bundle once. If that takes longer than the Orleans activation timeout, calls fail until it is done, so prefer signed bundles.

In tests, build a strict bundle with `ProofCertifier.Seal(spec, src, ProofCertifier.Certify(spec).Certificate!, testKey)` and trust `testKey`'s public key. Don't hand-construct `ProofAttestation("strict_formal", …)`, because `StrictFormal` ignores it.

---

## The proof trust chain

A signed certificate is an **attestation**: it says what a trusted verifier build reported. The trust chain adds four independent, optional checks. Each narrows what the signer and the executing runtime are trusted for. None weakens `strict_formal`.

| Check | Removes trust in | Still trusted |
| :--- | :--- | :--- |
| [Checked evidence](#checkable-evidence-and-checked_formal) (`checked_formal`) | The signer's unbounded induction results | The `.aorg` SMT encoder, concrete base-case evaluation, and either the SMT solver (replay) or Carcara (Alethe proofs). Bounded BFS results still rest on the signature or on-load re-verification. |
| [Soundness advisories](#verifier-soundness-advisories) | Builds with known soundness bugs | Whoever publishes or pins the advisory list |
| [Transparency log](#transparency-logs) | A signer that signs privately | The log's key. A single inclusion proof does not prove the log is append-only; monitors must compare checkpoints. |
| [Runtime binding](#runtime-binding) | The executing kernel agreeing with the verifier's kernel | One sample input per message handler; a match is parity on those inputs, not semantic equivalence |

| Setting | `aorg verify-bundle` | `aorg-server` | Environment | .NET `ProofTrustOptions` | Python `verify_bundle_integrity` |
| :--- | :--- | :--- | :--- | :--- | :--- |
| Require `checked_formal` | `--require-checked` (`--check-evidence` reports only) | `--require-checked-evidence` | `AORG_PROOF_REQUIRE_CHECKED=true` | `RequireCheckedEvidence`, `.WithEvidenceChecking()` | `require_checked_evidence=True` **always rejects** |
| Advisory list | `--advisories <file>`, `--advisory-key <pem>`, `--advisories-sha256 <hex>` | `--proof-advisories <file>` | `AORG_PROOF_ADVISORIES`, `AORG_PROOF_ADVISORY_KEYS`, `AORG_PROOF_ADVISORIES_SHA256` | `Advisories = ProofAdvisoryList.Load(…)` | `advisories=` (dict or path) |
| Transparency log keys | `--tlog-key <pem>` | `--tlog-key <pem>` | `AORG_PROOF_TLOG_KEYS` | `TransparencyLogKeys` | `transparency_log_keys=` |
| Require a log entry | `--require-tlog` | `--require-tlog` | `AORG_PROOF_REQUIRE_TLOG=true` | `RequireTransparency` | `require_transparency=True` |
| Require kernel conformance | `--require-runtime-conformance` | `--require-runtime-conformance` | `AORG_PROOF_REQUIRE_RUNTIME_CONFORMANCE=true` | `RequireRuntimeConformance` | `require_runtime_conformance=True` |

All settings apply under `ProofPolicy.StrictFormal`, to whichever certificate admission is evaluating. A signed certificate that fails them is rejected, and the runtime falls back to on-load re-verification when enabled. A configured advisory list or key file that cannot be loaded or verified rejects the bundle. `aorg verify-bundle` prints what each check established.

### Checkable evidence and `checked_formal`

`aorg build --backend induction` records `certificate.evidence` for each actor whose proved invariants form a self-contained inductive set:

```json
{
  "evidence": {
    "format": "https://auto-org.dev/proof-evidence/v1",
    "encoder": { "tool": "aorg-induction-encoder", "version": "…", "smtFormat": "aorg-smt-v1", "assemblySha256": "…" },
    "obligations": [ {
      "kind": "inductive_step", "subject": "Machine", "covers": ["V.FiredOnlyWhenArmed"],
      "invariants": [ { "verify": "V", "name": "FiredOnlyWhenArmed" },
                      { "lemma": "forall m in Machine: m.fired implies m.locked" } ],
      "queries": [ { "expected": "sat", "sha256": "…" },
                   { "expected": "unsat", "sha256": "…", "proof": { "format": "alethe", "sha256": "…", "text": "…" } } ]
    } ]
  }
}
```

`invariants` is the set the proof actually used: declared invariants by reference, and auxiliary lemmas the prover found, by text. The `sat` query checks that the premises (the encoding and every member on the pre-state) are consistent. The `unsat` query asserts that some handler falsifies some member. Its unsatisfiability, with every member holding initially, makes the set inductive. `--alethe-evidence` adds a cvc5 Alethe proof of the `unsat` query when cvc5 can produce a flat one (it cannot for every encoding, for example `Set` state); otherwise the evidence is solver-replayable only.

The loader-side checker (`ProofCertifier.CheckEvidence`, enabled by `--check-evidence`, `--require-checked` or `.WithEvidenceChecking()`) trusts nothing in the obligation except what it re-derives:

1. Declared members are read from the **executing IR** by `verify` block and name; each must be an invariant over the subject actor. Lemmas are parsed and bound against the IR.
2. Every member must hold in the actor's initial state by concrete evaluation, as in `aorg prove`.
3. The encoder re-derives both queries from the IR and the set. Their SHA-256 digests must equal the recorded ones; a different IR or encoder build fails here.
4. The `sat` query is replayed with the local SMT solver. The `unsat` query is checked by Carcara against the re-derived problem when an Alethe proof is present and `carcara` is on PATH (mode `alethe (carcara)`), otherwise by solver replay (mode `solver (…)`).
5. Every claim in `covers` must resolve in the IR to invariants whose predicates are members of the set.

An obligation whose proof depended on domain assumptions is not evidenced; it is conditional on other obligations. Unknown evidence kinds are reported and never checked.

**`checked_formal`** is an admission outcome, not a tier the certifier mints. It holds when the accepted certificate is `strict_formal`, has **at least one** fuzz-validated unbounded proof, and **every** fuzz-validated unbounded proof is an `inductive_invariant` covered by a checked obligation. Guarantees, assumptions, ranked responses, conservation and effects are not evidenced yet, so a spec relying on validated contract proofs cannot reach `checked_formal`. Checking takes one solver call per actor plus, with Alethe, one Carcara run; it never runs BFS.

**Bounded BFS evidence is not checkable this way.** A finite exploration has no compact certificate. Under `checked_formal` the BFS results still rest on the trusted signature, or on on-load re-verification, which re-runs BFS. The CLI prints this caveat whenever it reports evidence.

Python cannot run the encoder or an SMT solver, so `require_checked_evidence=True` (or `AORG_PROOF_REQUIRE_CHECKED`) always **rejects** in Python rather than accepting unchecked evidence.

### Verifier soundness advisories

An advisory list names verifier builds with known soundness bugs. Admission rejects any certificate, signed **or re-derived on load**, produced by an affected build.

```json
{
  "schema": "https://auto-org.dev/proof-advisories/v1",
  "advisories": [
    { "id": "AORG-2027-0001", "summary": "partial-order reduction missed a commuting emit",
      "versions": [ { "introduced": "0.1.0", "fixed": "0.3.2" } ],
      "assemblySha256": ["…"],
      "features": ["engine:bfs"] }
  ]
}
```

A certificate is affected when its `verifier.tool` equals `tool` (default `aorg-verify`), its version lies in a range (`introduced` ≤ v < `fixed`, or ≤ `lastAffected`) **or** its `assemblySha256` is listed, and, if `features` is non-empty, it uses one of them. Features are derived from the certificate: `engine:<name>` for each completed engine, `kind:<kind>` for each property kind, `scope:unbounded`, and `evidence`. A version that is not valid SemVer is treated as affected by any version range. Each advisory must name versions or hashes.

The list is trusted configuration. Distribute it either as a DSSE envelope (`payloadType` `application/vnd.aorg.proof-advisories+json`) signed by a key in `AORG_PROOF_ADVISORY_KEYS`, or as a plain file pinned with `AORG_PROOF_ADVISORIES_SHA256`. When advisory keys are configured, an unsigned file is rejected. Sign one with `aorg advisories sign advisories.json --sign-key advisories.key.pem`.

### Transparency logs

A transparency log makes signing public: a signer cannot issue a certificate that monitors never see. `attestation.transparency` carries a Rekor-shaped entry for the DSSE envelope. It sits outside the signed payload because it is about the payload:

```json
{
  "transparency": {
    "logId": "<sha256 of the log's public key>", "logIndex": 3, "integratedTime": 1797700000,
    "body": "<base64 dsse entry: spec.payloadHash = sha256 of the DSSE payload>",
    "inclusionProof": { "logIndex": 3, "treeSize": 4, "rootHash": "…", "hashes": ["…"],
                        "checkpoint": "aorg-tlog/ci\n4\n<base64 root>\n\n— aorg-tlog/ci <base64 keyhint+signature>\n" }
  }
}
```

Verification is offline. The entry body must be a `dsse` entry whose `payloadHash` is the SHA-256 of this certificate's DSSE payload. The RFC 6962 inclusion proof must lead from the leaf (`SHA-256(0x00 ‖ body)`) to `rootHash`. The checkpoint, a signed note, must be signed by a trusted log key (ECDSA P-256, key hint = first 4 bytes of the SHA-256 of its SubjectPublicKeyInfo) over the same tree size and root.

When log keys are configured, a present entry must verify. With `--require-tlog`, a signature without a verified entry is rejected. The requirement applies to signatures only: a certificate re-derived on load needs no log.

For offline and air-gapped deployments, `aorg` includes a local file log:

```bash
aorg tlog init ci/tlog --origin aorg-tlog/ci              # ci/tlog/log.pub.pem is the key runtimes trust
aorg build org.aorg --strict --sign-key ci/aorg-proof.key.pem --tlog ci/tlog
aorg tlog append other.orgir.json --log ci/tlog            # log an already signed bundle
aorg verify-bundle org.orgir.json --trusted-key ci/aorg-proof.pub.pem --tlog-key ci/tlog/log.pub.pem --require-tlog
```

Each entry proves inclusion in the tree head its checkpoint signs. The local log does not provide consistency proofs between heads, witnesses or gossip; publish checkpoints and have monitors compare them. The entry format follows Rekor's `dsse` kind and `inclusionProof` shape, but compatibility with the public Sigstore Rekor instance (key hints, entry canonicalization) has not been tested.

### Runtime binding

`certificate.runtime` records golden conformance vectors: the same shape as `aorg conformance`, one sample payload per message handler, with the outcome, state fields and irreversible idempotency keys computed by the **verifier's** kernel.

```json
{
  "runtime": { "suite": "https://auto-org.dev/kernel-conformance/v1", "kernel": "aorg-step-kernel",
               "vectorsSha256": "…", "vectors": [ { "name": "PayActor_on_Pay", "actorName": "PayActor", "…": "…",
                 "expectedOutcome": "committed", "expectedFields": { "tags": ["paid"], "total": 40 } } ] }
}
```

With `--require-runtime-conformance`, admission replays every vector's inputs through the **executing** kernel (`OrgStepKernel` in .NET, `PythonOrgStepKernel` in Python) and requires the canonical digest of the results to equal `vectorsSha256`. A certificate without a binding, or without a vector for every message handler in the executing IR, is rejected. Outputs compare by value: set fields are sorted, and a whole-number result is written as an integer, because runtimes may box an `Int` result as a double. A certificate minted by the .NET verifier is therefore checked against the kernel that will actually run it, including the Python kernel. Coverage is one input per message handler; timer and reminder handlers have no vectors. This is evidence of parity on those inputs, not a proof that the kernels are equivalent.

