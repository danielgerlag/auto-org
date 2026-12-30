---
title: Formal Verification
description: How auto-org proves safety and liveness across probabilistic agents, judges, tunables, and deterministic actors.
---

# Formal verification

## How do you formally verify a system with probabilistic agents?

You cannot formally verify billions of neural network weights. Instead, `auto-org` assumes every `agent` will do the worst thing the runtime allows it to do:

- **Agents.** An `agent` activation can emit one or more messages on any of its declared `emits` routes, with any payload value from the derived domains. It can also notify the role named by `escalates`, as the runtime does when an agent finishes without emitting. Correlation `Id` fields that match the inbound message stay pinned, because the runtime rejects emits that change them (`PinAgentCorrelationKeys` / `pin_agent_correlation_keys`, on by default; opt out in models with `agent_key_pinning: false`). Each modeled emit and each priced tool call uses one of the activation's `turns`. Before each emit the checker considers every reachable spend, including zero, repeated calls and mixtures of differently priced tools.
- **Judges.** A `judge` can return any threshold region your spec branches on. Every threshold its outputs reach (directly, through local variables, or through decision parameters) splits the probability range. The checker tries every `choice` option, every `confidence` region, and both `Ok` and `Uncertain` statuses. Runtime judge drivers return `Uncertain` on provider errors.
- **Human roles.** A role can approve or reject a request, and the checker also explores its timeout action. This includes roles without an `sla`: role-task hosts apply a default timeout to them (30 minutes for the .NET webhook broker and the Python broker, 1 minute for Orleans), so a pending task can still expire. `aorg-server`'s deferred inbox is the exception: it never expires a task whose role has no `sla`. The checker explores the timeout anyway so the result holds on every host, and labels the step `host default timeout` in the trace.

If a safety `invariant` holds under those rules, no prompt injection, jailbreak, hallucination, or model swap can break it **within the verified scope**. That scope is the derived value domains plus the count bounds (`max_agent_steps`, `max_world_inputs_per_key`, `max_agent_emits_per_activation`, `max_mailboxes`, and keys in `Id`). Safety comes from the deterministic actor topology and `OrgFabric` gates, not from prompt wording. [`aorg prove`](/verification/unbounded-proofs) removes the bounds for per-actor invariants.

### What a PASS does and doesn't mean

- **Value domains are finite samples.** The checker uses constants in your spec to choose representatives. For example, `amount_usd: {25, 500}` still tests the `(50, 100]` region when both thresholds appear in comparisons. Joint conditions, repeated inputs and arithmetic can distinguish values within a region. Inspect `--show-domains` and add critical combinations explicitly. `auto_domains: false` uses only the listed values for explicitly bounded fields. See [Bounds and auto-derived domains](/language/verification-and-enterprise#bounds-and-auto-derived-domains).
- **Bounded checks stop at your limits.** Longer input sequences, more agent steps, or more keys than the declared scope are not explored. Whenever a scope limit actually cuts off exploration, `aorg verify` prints a `Bound:` warning.
- **Non-`Id` actor keys.** An actor keyed by a non-`Id` field (such as `[name: Str]`) gets one instance per value in that field's derived domain. Cross-instance and global invariants like `correlation_cost` only hold for that key count. Use `Keys_<Actor>: { ... }` in `bounds` to set an explicit key universe, just like `Id: { ... }`. `[COVER]`, `--show-domains`, and the certificate's `bounds[].actorKeyCounts` report the exact key count used.
- **Watch for vacuous passes.** A property passes vacuously if its trigger never fires, or if an `eventually` goal is already true at step zero. `aorg verify` warns about unexercised handlers, branches, decision rows, and vacuous properties. Pass `--fail-on-vacuity` in CI so vacuous passes fail the build.
- **Shared model across checkers.** The built-in BFS checker and the TLA+ emitter share the same domains, agent model, default bounds, key-based routing, and [fairness classes](/language/verification-and-enterprise#fairness). Only the BFS checker prints the coverage report.

The model provider is not part of the proof. `contract_sha256` and `law_sha256` hash the `.aorg` spec, including the tier *name*, while `provider`, `deployment`, region, and judge `mode` live in `bindings/aorg.<env>.toml`. Swapping a tier from Foundry to Bedrock does not change the sealed bundle or require a new proof. Bedrock's `constrained_token` judge returns values inside the same domain the checker already tests (`0` or `1` for noul, one declared choice, or one score index).

---

## Four verification layers

| Layer | Engine | What it proves |
| :--- | :--- | :--- |
| 1. Static and taint analysis | `AutoOrg.Core.StaticAnalyzer` | Tool firewalls (`AORG001`), transitive agent/memory taint isolation up to deterministic actor declassification boundaries (`AORG003`), two-phase irreversible return bans (`AORG012`), and tool op arity checks (`AORG013`/`AORG014`). |
| 2. Decision table & tunable proofs | `DecisionIntervalProver` (C#) and Z3 SMT (`--backend z3`, `autoorg_core.z3_verifier`) | Completeness (`first` and `unique`) and mutual exclusion (`unique`) for supported scalar tables across every runtime value of each tunable interval. For `Judgment` tables, an unconditional row such as a final `else` in `first` proves row coverage; bounded calls alone do not establish [universal decision obligations](/verification/certificates-and-trust#when-is-a-proof-strict-formal). |
| 3. Bounded state-space model checking (`aorg verify`) | `AutoOrg.Verify.OrgModelChecker` (BFS) and `TlaEmitter` (`.tla` + `.cfg`, checked by TLC) | Safety (`invariant`), progress (`temporal`), race conditions, stale-approval TOCTOU bugs, and `stash_until` ordering **within the verified scope**, with minimal counterexample traces and a coverage report. |
| 4. Unbounded inductive proofs (`aorg prove`) | `AutoOrg.Verify.Induction.InductiveInvariantProver` + an SMT solver | Per-actor `invariant`s for **all keys, all payload values, and all interleavings** with no `bounds`, plus assume/guarantee contracts between domains, solver-checked strengthening lemmas, and real-bug traces from the initial state. |

---

## Pages in this section

| Page | Covers |
| :--- | :--- |
| [Bounded Model Checking & Testing](/verification/model-checking) | `aorg verify` BFS checker, TOCTOU example, counterexample replay, committed effect contracts, spec mutation testing, invariant discovery |
| [Unbounded Proofs (`aorg prove`)](/verification/unbounded-proofs) | Inductive proofs over all keys and payloads, CTIs & lemma strengthening, assume/guarantee, cross-actor conservation, ranked responses, SMT artifacts |
| [Assurance Policies & Proof Certificates](/verification/certificates-and-trust) | `assurance` declarations, `strict_formal` vs `dev_bfs`, proof-carrying bundles, `StrictFormal` runtime checks, canonical hashes, DSSE signing & key trust |
| [External Verifiers & Verifier Assurance](/verification/external-and-assurance) | External TLA+/TLC and Apalache backends, cross-language golden conformance, differential & soundness fuzzing, machine-proven verifier theorems |
