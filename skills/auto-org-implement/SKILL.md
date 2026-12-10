---
name: auto-org-implement
description: Implement Plane 3 leaf adapters (`tool` adapters, `extern fn` hooks, `external_impl` agent subgraphs, and `aorg.<env>.toml` bindings) against a verified `.aorg` organization and its Plane 2 contracts. USE FOR wiring an `.aorg` spec to Microsoft Agent Framework / Foundry / Orleans or Python LangGraph without modifying generated law.
---

# `auto-org` Plane 3 Implementation Skill

## Three-Plane Boundary Rule
- **NEVER hand-code actor state machines, approval counters, or routing ACLs in C# or Python.** Those live in `*.aorg` and execute through Plane 1's verified `OrgStepKernel`.
- **Implement ONLY Plane 3 leaves** against Plane 2 zero-logic contracts:
  1. **Tool Adapters**: Implement Roslyn-generated `I<Tool>Tool` (.NET) or `aorg contracts --lang python` `<Tool>Tool(Protocol)` (Python).
     - For `external_irreversible` tools, **always deduplicate using `ctx.IdempotencyKey`** (provided deterministically by Plane 1's post-commit Outbox).
  2. **`extern fn` Leaf Functions**: Implement `I<Org>Externs` / `<Org>Externs`; respect the `.aorg` `ensures` postcondition (Plane 1 rolls back the actor turn if violated).
  3. **Declarative Bindings (`bindings/aorg.<env>.toml`)**: Map `[foundry].endpoint`, `[models.tiers."..."]` (`protocol = "responses" | "chat_completions"`), `[judges.decision_tiers."..."]` (`mode = "native_decisions" | "calibrated_logprobs"`), and `[tunables]` (must stay inside `.aorg` `[min..max]`).
  4. **Optional `external_impl` Custom Agents**: Only wrap `agent`s (never `actor`s) inside `AgentCapabilityShell` / `CapabilityShell` so org-wide TLA+ safety proofs stay intact.

## Standard Workflow
1. Run `aorg verify specs/<org>.aorg` and `aorg build specs/<org>.aorg -o specs/<org>.orgir.json`.
2. For Python: run `aorg contracts specs/<org>.aorg --lang python -o contracts.py`. (For .NET: add `<AdditionalFiles Include="specs/<org>.aorg" />` to `.csproj`.)
3. Implement tool adapters and `bindings/aorg.dev.toml`.
4. Run `aorg diff old.aorg new.aorg` before rolling out updates (`HOT_SWAP_SAFE` vs `REDEPLOY_REQUIRED`).
