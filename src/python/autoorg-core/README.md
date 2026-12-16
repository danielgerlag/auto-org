# autoorg-core

Framework-agnostic Plane 1 runtime core for `auto-org` (`.aorg`) in pure Python 3.11+ with zero mandatory third-party dependencies.

Shared by `autoorg-langgraph` and designed to be reused directly by future Python targets such as Google ADK (`autoorg-adk`), CrewAI, or custom engines.

## Included modules

- `kernel`: Sans-I/O `PythonOrgStepKernel`, expressions, all 5 decision modes, idempotency keys, invariants.
- `effects`: Checks `verify` effect assertions against irreversible calls and final actor state before commit. `approved_by` requires the current grant for a prior `effect_hash` request. The actor store commits the gate and `at_most_once` ledger with the outbox; delivery retries still use the original idempotency key.
- `bundle`: Canonical `contractSha256` verification, `ProofPolicy`, and `can_hot_swap`. A non-null `ir.assurance` is part of the contract and always requires `strict_formal`, even under `dev_bfs` or `unsafe_unverified`. Configure `trusted_keys` or `AORG_PROOF_TRUSTED_KEYS`. Admission checks the signed DSSE certificate against every declared property and the requested induction, liveness, irreversible-effect, vacuity, and mutation requirements. The unsigned certificate copy is ignored.
- `bindings`: TOML loader, `${ENV_VAR}` expansion, and eager section + tunable interval validation.
- `actor_store`, `thread_store`, `memory_backends`, `backends`: Crash-safe two-phase actor persistence, thread stores with TTL and `delete()`, scoped memory ACLs, `.staged.json` quarantine curation, and optional cloud plugins (`[postgres]`, `[azure]`, `[cosmos]`).
- `compaction`, `tool_drivers`, `telemetry`, `ingress`, `learn`, `shadow`, `visualizer`, and optional `z3_verifier` (`[z3]`).
