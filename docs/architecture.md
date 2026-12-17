---
title: Three-Plane Architecture
description: How auto-org separates Verified Law, Zero-Logic Contracts, and Developer Leaves.
---

# The three-plane architecture

Compile organizational law into a verified bundle, project optional zero-logic contracts, and write normal application code inside the sandboxed leaves.

Instead of transpiling `.aorg` into thousands of lines of SDK-coupled C# and Python orchestration code, `auto-org` aligns its execution boundary 1-to-1 with its formal verification boundary.

<OrgWorkflowDiagram />

---

## Overview of the three planes

| Plane | What lives here | Mechanism | Ownership |
| :--- | :--- | :--- | :--- |
| Plane 1: Law | `actor` state machines, `decision` tables/utilities/protocols, `judge` schemas, routing and `memory_group` ACLs, `policy` firewalls, harness ceilings, `tunable` bounds, live invariants | Proof-carrying `OrgBundle` (`*.orgir.json`) executed by native runtime libraries over the Sans-I/O `OrgStepKernel` | Compiler / Runtime |
| Plane 2: Contracts (optional) | Message DTOs, `enum`s, typed `I*Tool` / `Protocol` interfaces, `I*Externs`, entity name constants | Roslyn `IIncrementalGenerator` (`AutoOrg.Contracts.Generator`) or `aorg contracts --lang python`, with no logic and no framework imports | Compiler-projected |
| Plane 3: Leaves | Tool adapters, `extern fn` math, custom `external_impl` agent subgraphs, declarative `aorg.<env>.toml` bindings | Normal C# or Python code written by developers or coding agents, constrained by Plane 1 | Developers and coding agents |

---

## Inside Plane 1

### 1. Proof-carrying `OrgBundle` and dual-hash hot-swap

`aorg build` seals a canonical JSON bundle containing the structured polymorphic AST (`ir`), proof attestation (`dev_bfs` or `strict_formal`), and two cryptographic hashes:

- `contract_sha256` hashes enums, message schemas, typed tool ops, and `extern fn` signatures.
- `law_sha256` hashes actor transitions, decisions, `tunable` ranges, ACLs, policies, directives, and invariants.

Zero-rebuild hot-swapping (`engine.HotSwapBundle(nextBundle)`) is allowed only when `contract_sha256` is unchanged and the new bundle satisfies `ProofPolicy`. Changing a tool op or message schema changes `contract_sha256`, so `aorg diff` reports `REDEPLOY_REQUIRED`.

### 2. Sans-I/O two-phase `OrgStepKernel` and `PythonOrgStepKernel`

Every deterministic actor turn runs through the same pure, zero-I/O state machine in both .NET (`AutoOrg.Core.OrgStepKernel`) and Python (`autoorg.kernel.PythonOrgStepKernel`):

1. **At-least-once deduplication.** Checks `ProcessedEnvelopeIds` before running a handler so duplicate deliveries over Orleans Streams, Service Bus, NATS, or Dapr cannot double-increment counters.
2. **Causal ordering (`stash_until`).** When a `stash_until <cond>` guard evaluates to false, returns `Stashed` and defers the envelope until a later commit replays it.
3. **Phase 1 (pre-commit copy-on-write draft).** Yields `NeedPreCommitEffect` only for `judge`, `pure`/`read_only`/`sandboxed_mutating` tools, and `extern fn` calls. If an `extern fn` violates `ensures` or a local invariant fails, the kernel discards the draft without leaking side effects.
4. **Phase 2 (atomic commit and durable outbox).** Commits `NewState`, `EnvelopeId`, and `PendingOutbox` atomically, then flushes `external_irreversible` calls with deterministic idempotency keys (`"{Org}:{Actor}:{Key}:{EnvelopeId}:{Seq}"`), outbound `emit`s, `assign` role tasks, and `append` memory entries.

### 3. Durable ingress inbox (on by default)

Every hop after the first receiver commit is already durable through the outbox. With the ingress inbox on (the default; `[ingress] inbox = "off"` turns it off), the first hop is too: ingress writes each external envelope to an `IInboxStore` lane keyed by the receiver's serialization key (`IngressLane`), and a leased `IngressDispatcher` runs lane heads in FIFO order through `SubmitExternalWithHandoffAsync`, releasing the lane at the receiver's commit while the outbox delivers the rest. Clients get today's synchronous response or a `202` receipt. See `docs/server.md` ("Durable ingress inbox"), `docs/persistence.md` ("Durable ingress inbox"), and `specs/tla/IngressInbox.tla`.

---

## Plane 2 and Plane 3 customization

### Declarative bindings (`bindings/aorg.dev.toml`)

Swap models, wire protocols (`responses` vs `chat_completions`), judge modes (`native_decisions` vs `calibrated_logprobs`), and `tunable` overrides across environments without editing `.aorg` or application code:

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
"ScreenRoute#0" = 0.65   # Validated against .aorg [min..max] at boot
```

### Safe uses for `external_impl`

- **Agents (`external_impl`).** Safe to implement externally. TLA+ already models agents demonically inside their capability boundary (`AgentCapabilityShell`), so custom agent graphs cannot bypass verification guarantees.
- **Actors.** Keep actor transitions in `.aorg` and push imperative compute into `extern fn ... ensures` so exhaustive formal verification stays intact.
