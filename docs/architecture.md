---
title: Three-Plane Architecture
description: How auto-org separates Verified Law, Zero-Logic Contracts, and Developer Leaves.
---

# The Three-Plane Architecture

> **Compile the Law into a Verified Executable Bundle; Generate Only Optional Zero-Logic Contracts; Let Humans and Coding Agents Write the Leaves Inside the Sandbox.**

Rather than transpiling `.aorg` into thousands of lines of brittle, SDK-coupled C# and Python orchestration code, `auto-org` aligns its execution boundary 1-to-1 with its **formal verification boundary**.

---

## Overview of the Three Planes

| Plane | What Lives Here | Mechanism | Ownership |
| :--- | :--- | :--- | :--- |
| **Plane 1: Law** | `actor` state machines, `decision` tables/utilities/protocols, `judge` schemas, routing & `memory_group` ACLs, `policy` firewalls, harness ceilings, `tunable` bounds, live invariants | Proof-carrying **`OrgBundle`** (`*.orgir.json`) executed by native runtime libraries over the pure Sans-I/O **`OrgStepKernel`** | Compiler / Runtime |
| **Plane 2: Contracts** *(Optional)* | Message DTOs, `enum`s, typed `I*Tool` / `Protocol` interfaces, `I*Externs`, entity name constants | Roslyn `IIncrementalGenerator` (`AutoOrg.Contracts.Generator`) or `aorg contracts --lang python` — **zero logic, zero framework imports** | Compiler-projected |
| **Plane 3: Leaves** | Tool adapters, `extern fn` math, bespoke `external_impl` **agent** subgraphs, declarative `aorg.<env>.toml` bindings | Normal hand-written or coding-agent-written C# / Python code jailed by Plane 1 | Developers & Coding Agents |

---

## Plane 1 Deep Dive

### 1. Proof-Carrying `OrgBundle` & Dual-Hash Hot-Swap
`aorg build` seals a canonical JSON bundle containing the structured polymorphic AST (`ir`), proof attestation (`dev_bfs` or `strict_formal`), and **two cryptographic hashes**:

- **`contract_sha256`**: Hashes enums, message schemas, typed tool ops, and `extern fn` signatures.
- **`law_sha256`**: Hashes actor transitions, decisions, `tunable` ranges, ACLs, policies, directives, and invariants.

Zero-rebuild hot-swapping (`engine.HotSwapBundle(nextBundle)`) is allowed **if and only if `contract_sha256` is unchanged** and the new bundle passes `ProofPolicy`. Changing a tool op or message schema changes `contract_sha256`, causing `aorg diff` to report `REDEPLOY_REQUIRED`.

### 2. Sans-I/O Two-Phase `OrgStepKernel` / `PythonOrgStepKernel`
Every deterministic actor turn runs through the same pure, zero-I/O state machine in both `.NET` (`AutoOrg.Core.OrgStepKernel`) and `Python` (`autoorg.kernel.PythonOrgStepKernel`):

1. **At-Least-Once Deduplication**: Checks `ProcessedEnvelopeIds` before executing so duplicate deliveries over Orleans Streams, Service Bus, NATS, or Dapr cannot double-increment counters.
2. **Causal Ordering (`stash_until`)**: If a `stash_until <cond>` guard is false, returns `Stashed` and defers the envelope cleanly until a later commit replays it.
3. **Phase 1 (Pre-Commit Copy-on-Write Draft)**: Yields `NeedPreCommitEffect` only for `judge`, `pure`/`read_only`/`sandboxed_mutating` tools, and `extern fn` calls. If an `extern fn` violates `ensures` or a local invariant fails, the draft is discarded with zero leaked side effects.
4. **Phase 2 (Atomic Commit + Durable Outbox)**: Commits `NewState`, `EnvelopeId`, and `PendingOutbox` atomically, then flushes `external_irreversible` calls with deterministic idempotency keys (`"{Org}:{Actor}:{Key}:{EnvelopeId}:{Seq}"`), outbound `emit`s, `request_approval`s, and `append` memory entries.

---

## Plane 2 & Plane 3: Clean Customization Without Touching Generated Logic

### Declarative Bindings (`bindings/aorg.dev.toml`)
Swap models, wire protocols (`responses` vs `chat_completions`), judge modes (`native_decisions` vs `calibrated_logprobs`), and `tunable` overrides across environments without touching `.aorg` or code:

```toml
[foundry]
endpoint = "https://your-foundry-account.cognitiveservices.azure.com"

[models.tiers."coding-frontier"]
provider = "foundry"
deployment = "gpt-6.2-sol"
protocol = "responses"

[judges.decision_tiers."fast-judge"]
provider = "foundry"
deployment = "microsoft-decision-1-1"
mode = "native_decisions"

[tunables]
"ScreenRoute#0" = 0.65   # Validated against .aorg [min..max] at boot!
```

### Safe Role for `external_impl`
- **Agents (`external_impl`):** Safe—TLA+ *already* models agents demonically inside their capability boundary (`AgentCapabilityShell`).
- **Actors:** Keep actor transitions in `.aorg` and push imperative compute into `extern fn ... ensures` so exhaustive formal verification stays intact.
