---
title: Roadmap
description: Where auto-org is heading — from v1.0 foundation to production durability, closed-loop learning, and enterprise-scale compositional verification.
---

# `auto-org` Roadmap

> **North Star**: Define an entire autonomous organization—from System-1 neural judges and deterministic actor invariants to multi-vendor AI agents, compartmentalized memories, and human governance—in a single formally verified `.aorg` specification that runs identically across Microsoft Agent Framework / Orleans and LangGraph.

---

## Shipped — v1.0 Foundation (`Done`)

- **Language & Compiler (`src/core/AutoOrg.Core`)**: `.aorg` parser, AST, `StaticAnalyzer`, proof-carrying `OrgBundle`, and pure Sans-I/O two-phase `OrgStepKernel` (`envelope_id` dedup, `stash_until`, `ensures` rollback, post-commit idempotent Outbox).
- **Three Cognitive Tiers**: System-1 `judge` (`noul`, `choice`, `score`, `box`), pure `decision` (`table`, `utility`, `protocol(daci)`) with continuous `tunable` bounds, and capability-jailed `agent`s with `thread_by`.
- **Formal Verification**: Exhaustive BFS model checker (demonic agents), `DecisionIntervalProver`, `.tla` + `.cfg` emission, cross-runtime golden conformance, and Python Z3 SMT proofs.
- **Dual Runtime Parity (`src/maf/` & `src/langgraph/`)**: Full live execution on Microsoft Agent Framework / Foundry / Orleans (`.NET 10`) and LangGraph (`Python 3.12`) with shared `OrgBundle`s and TOML bindings.
- **Concrete Memory & DX**: `private_memory`, overlapping `memory_group`s, `propose` quarantine, `Restricted` taint walls, `aorg` CLI, real-time SVG visualizer, VS Code extension, progressive learning curve (`01`–`06`), and 4 dual MAF + LangGraph examples.

---

## Phase 1 — v1.1 Production Durability & Developer Ergonomics (`Next`)

- **Persistent Cloud Storage & Checkpointers**: Postgres/SQLite LangGraph checkpointers; Cosmos DB (`kv`), Foundry IQ / AI Search (`semantic`), Blob Storage (`artifact`), and immutable ledger (`log`) backends; durable thread stores with retention policies.
- **OpenTelemetry & Time-Travel Replay**: W3C distributed tracing (`org.turn`, `org.judge`, `org.agent`, `org.outbox`, `org.human_gate`) and JSONL flight-log export directly into `aorg replay`.
- **Enterprise Ingress/Egress & AuthZ**: Turnkey HTTP/Webhook/Service Bus adapters, Entra ID/OIDC role binding with signed `ApprovalGranted` proofs, and Teams/Slack/GitHub async approval brokers.
- **VS Code `.aorg` LSP**: Live static diagnostics, go-to-definition, hover types, and inline proof status.
- **LangGraph Visualizer Parity**: SSE flight telemetry from `AutoOrgLangGraphEngine` into the shared real-time SVG visualizer.

---

## Phase 2 — v1.2 Closed-Loop `learn` & Quarantine Curation (`Planned`)

- **Quarantine Curation (`aorg curate`)**: CLI and UI workflow to review, diff, and promote staged `propose` memories into canonical stores.
- **Bounded `learn` Loops ("Plasticity Inside Proof")**: Offline replay + counterfactual tuning of `[tunables]` strictly within formally proven `[min..max]` intervals, gated by `aorg diff` and regression proofs.
- **Shadow & Canary Bundles**: Evaluate candidate `law_sha256` bundles against live traffic before promotion.

---

## Phase 3 — v2.0 Enterprise-Scale Verification & Composition (`Future`)

- **Multi-File Modules & Assume-Guarantee Proofs**: Split whole-company orgs into `import`able department specs and verify them compositionally without state-space explosion.
- **CI Formal Verification & World Simulation**: Native TLC/Apalache/Z3 GitHub Actions runners plus stochastic `world` simulations for SLA, cost, and human-escalation forecasting.
- **Zero-Downtime Bundle Migration**: Versioned state migrations and safe in-flight draining for Orleans grains and LangGraph checkpoints when upgrading `law_sha256`.
- **Formally Verified Cost & Token Budgets**: First-class `budget` constraints checked both statically/formally and at runtime.

---

## Phase 4 — v3.0 Ecosystem & Inter-Org Protocols (`Exploratory`)

- **Inter-Org Federation**: Mutually attested `.aorg` organizations transacting over verified protocol contracts.
- **Additional Plane 1 Targets**: TypeScript / Durable Objects and Temporal runtimes validated against the shared golden conformance suite.
- **Automated Judge Calibration**: Calibrate `judge` thresholds (`Microsoft-Decision-1.1`, OpenAI Decisions, local SLMs) against golden eval sets during `aorg verify`.
