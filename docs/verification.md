---
title: Formal Verification
description: How auto-org proves safety and liveness across LLM agents, judges, tunables, and actors.
---

# Formal Verification

## How Do You Formally Verify an LLM Organization?

Instead of trying to model billions of floating-point neural weights, `auto-org` models every `agent` as a **bounded demonic non-deterministic process**:

- An `agent` may emit *any* value in its declared `emits` schemas, invoke *any* allowed tool op, or exhaust `max_turns` and escalate to `escalates_to`.
- A `judge` may return *any* symbolic threshold-interval cell (`Low`/`High` probability, any `choice` option, low `confidence`, or `Uncertain`).
- A human `role` may `approve`, `reject`, or hit `sla` `on_timeout`.

If a safety `invariant` holds under demonic exploration, **no prompt injection, jailbreak, hallucination, or model upgrade within the agent's declared capabilities can violate it**—because enforcement lives in deterministic actor topology and `OrgFabric` gates.

---

## Three Verification Layers

| Layer | Engine | What It Proves |
| :--- | :--- | :--- |
| **1. Static & Taint Analysis** | `AutoOrg.Core.StaticAnalyzer` | Policy tool firewalls (`AORG001`), `Restricted` memory non-interference (`AORG003`), two-phase irreversible return bans (`AORG012`), tool op arity checks (`AORG013`/`AORG014`). |
| **2. Continuous `tunable` & SMT Proofs** | `DecisionIntervalProver` (pure C#) + **Z3 SMT** (`autoorg.z3_verifier`) | Universal completeness and mutual exclusion across **every** real value inside `tunable(default, min..max)`, plus unbounded integer monotonicity & symbolic BMC (`(-∞, +∞)`). |
| **3. Exhaustive State-Space Model Checking** | `AutoOrg.Verify.OrgModelChecker` (BFS) + `TlaEmitter` (`.tla` + `.cfg`) | Safety (`invariant`), progress (`temporal`), race conditions, TOCTOU stale-approval slips, and causal `stash_until` ordering—emitting minimal step-by-step counterexample traces. |

---

## Example: Catching a Real Stale-Approval TOCTOU Bug in 10 ms

When `MergeGateActor` in `examples/MiniSoftwareFactory/flawed-factory.aorg` omits resetting `review_ok = false` on a new patch revision, `aorg verify` immediately produces a 5-step counterexample trace:

```text
VIOLATION: [SafetyInvariant] HashIntegrityInProd
  Step 1: [World:IssueReporter] emit InboundIssue(task_id=T1) -> CoderAgent
  Step 2: [Agent:CoderAgent] nondet emit PatchSubmitted(task_id=T1, diff_hash=H1) -> MergeGateActor
  Step 3: [MergeGateActor[T1]] on PatchSubmitted [run_dotnet_tests=>Passed] (ci_hash=H1)
  Step 4: [Agent:AdversarialReviewerAgent] nondet emit ReviewVerdict(diff_hash=H2, approved=True) -> MergeGateActor
  Step 5: [MergeGateActor[T1]] merged=True with merged_hash=H1 != reviewed_hash=H2
```

---

## Cross-Language Golden Conformance

To keep `.NET` and `Python` runtimes bit-for-bit identical without a heavyweight compiler:

```bash
# Export golden OrgStepKernel vectors from .NET
dotnet run --project src/core/AutoOrg.Cli -- conformance examples/SimpleSupportDesk/desk.aorg -o src/langgraph/tests/fixtures/desk.conformance.json

# Replay and assert identical state fields, outcomes, and idempotency keys in Python
cd src/langgraph && .venv/bin/pytest -v
```

---

## External TLA+ / TLC Verification (`--backend tlc`)

The repository pins **Temurin 21** via `mise.toml` so anyone can run the official TLA+ **TLC** model checker locally or in CI:

```bash
# 1. Install the pinned JDK (one-time) and download tla2tools.jar
mise install
mkdir -p ~/.aorg/tools
curl -fsSL https://github.com/tlaplus/tlaplus/releases/latest/download/tla2tools.jar -o ~/.aorg/tools/tla2tools.jar

# 2. Verify any .aorg spec with real TLC (or seal a ProofPolicy.StrictFormal OrgBundle!)
dotnet run --project src/core/AutoOrg.Cli -- verify examples/GitHubSoftwareFactory/github-factory.aorg --backend tlc
dotnet run --project src/core/AutoOrg.Cli -- build  examples/GitHubSoftwareFactory/github-factory.aorg --backend tlc

# 3. Verify auto-org's own core runtime protocol specs (`specs/tla/`)
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/TwoPhaseOutbox.cfg specs/tla/TwoPhaseOutbox.tla
mise exec -- java -cp ~/.aorg/tools/tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config specs/tla/StashAndApprovalGate.cfg specs/tla/StashAndApprovalGate.tla
```

- `specs/tla/TwoPhaseOutbox.tla` proves **exactly-once external effects** and **eventual outbox drain** under arbitrary actor crashes and at-least-once network redeliveries.
- `specs/tla/StashAndApprovalGate.tla` proves **no stale-hash approvals**, **causal `stash_until` replay**, and **eventual publish** under out-of-order message arrival.
