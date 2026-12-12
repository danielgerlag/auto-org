---
title: Roadmap
description: Planned work for auto-org across production durability, closed-loop learning, and compositional verification.
---

# `auto-org` roadmap

The goal is straightforward: define an autonomous organization, including its System-1 neural judges, deterministic actor invariants, multi-vendor AI agents, compartmentalized memories, and human governance, in one formally verified `.aorg` specification that runs identically on Microsoft Agent Framework with Orleans and on LangGraph.

---

## Shipped: v1.0 foundation (Done)

- **Language and compiler (`src/core/AutoOrg.Core`).** `.aorg` parser, AST, `StaticAnalyzer`, proof-carrying `OrgBundle`, and the Sans-I/O two-phase `OrgStepKernel` (`envelope_id` dedup, `stash_until`, `ensures` rollback, and post-commit idempotent outbox).
- **Three cognitive tiers.** System-1 `judge` (`noul`, `choice`, `score`, `box`), pure `decision` (`table`, `utility`, `protocol(daci)`) with continuous `tunable` bounds, and capability-jailed `agent`s with `thread_by`.
- **Formal verification.** Exhaustive BFS model checker with demonic agents, `DecisionIntervalProver`, `.tla` and `.cfg` emission, cross-runtime golden conformance, and Python Z3 SMT proofs.
- **Dual runtime parity (`src/maf/` and `src/langgraph/`).** Live execution on Microsoft Agent Framework, Foundry, and Orleans (.NET 10) and on LangGraph (Python 3.12), sharing the same `OrgBundle` and TOML bindings.
- **Concrete memory and tooling.** `private_memory`, overlapping `memory_group`s, `propose` quarantine, `Restricted` taint walls, the `aorg` CLI, the real-time SVG visualizer, the VS Code extension, a progressive learning curve (`01` to `06`), and 4 dual MAF and LangGraph examples.

---

## Phase 1: v1.1 production durability and developer ergonomics (Done)

- **Persistent cloud storage and checkpointers (Done).** Declarative Postgres and SQLite LangGraph `[checkpointer]`, durable `[actors]` two-phase outbox persistence, modular `.NET` packages (`AutoOrg.Persistence.AzureStorage`, `AutoOrg.Persistence.Postgres`, `AutoOrg.Persistence.Cosmos`) and Python extras (`[azure]`, `[postgres]`, `[sqlite]`, `[cosmos]`), thread `ttl_hours`, and full-stack Dockerized emulator + MCP E2E verification (`./infra/run-e2e.sh`).
- **OpenTelemetry and time-travel replay (Done).** W3C distributed tracing (`org.turn`, `org.judge`, `org.agent`, `org.outbox`, `org.human_gate`) via `AutoOrg.Telemetry.Otlp` / `autoorg-langgraph[otel]` and `[telemetry] replay_log` JSONL export feeding directly into `aorg replay`.
- **Enterprise ingress, egress, and signed approvals (Done).** Turnkey HTTP/Webhook ingress (`OrgHttpIngressHost` / `OrgHttpIngressServer`), HMAC-signed `WebhookEgressDispatcher`, role-bound `SignedApprovalVerifier`, and async Slack/Teams/Webhook approval brokers.
- **VS Code `.aorg` LSP (Done).** Zero-dependency stdio Language Server (`aorg lsp`) wired into `editors/vscode-aorg` for live static/SMT diagnostics, go-to-definition, hover cards, outline symbols, and completions.
- **LangGraph visualizer parity (Done).** `AutoOrgVisualizerServer` (`python -m autoorg.visualizer`) serves the shared real-time SVG visualizer over SSE with in-browser Approve and Reject buttons resuming LangGraph `interrupt()` checkpoints.

---

## Phase 2: v1.2 closed-loop `learn` and quarantine curation (Completed)

- **Quarantine curation (`aorg curate` and in-spec `curate`).** In-spec `curate <Memory>(<entry>)` actor statement checked by `AORG021`, durable `.staged.json` sidecars across `.NET` and `Python`, `aorg curate` CLI with closest-canonical diff previews, and per-entry Promote/Discard controls in both visualizers.
- **Bounded `learn` loops.** Declarative `learn` blocks with anti-wireheading rules (`AORG018`-`AORG020`), offline counterfactual replay inside formally proven `[min..max]` intervals (`aorg learn` and `autoorg.optimize_tunables`), and approval-gated `[tunables]` promotion.
- **Shadow and canary bundles.** `[shadow]` evaluation in both `.NET` and `Python` reusing pre-commit `effectResults` with zero extra LLM calls and zero shadow side effects, `org.shadow` OpenTelemetry spans, and `aorg shadow-report`. See [Learning, curation, and shadow mode](/learning-and-curation).

---

## Phase 3: v2.0 enterprise-scale verification and composition (Completed)

- **Multi-file modules and assume-guarantee proofs.** Split whole-company orgs into `department <Name> from "./path.aorg"` modules checked by `AORG023`/`AORG024` and verified compositionally by `CompositionalVerifier`.
- **CI formal verification and world simulation.** `aorg verify --backend bfs|tlc|apalache|z3` plus deterministic Monte Carlo `world` simulations (`aorg simulate` and `autoorg.simulate_world`) for latency, SLA, cost, and human-queue forecasting.
- **Zero-downtime bundle migration.** Declarative `migrate from "<version>"` rules (`AORG025`), `MIGRATION_SAFE` classification in `aorg diff`, and `MigrateInPlace` / `DrainInFlight` upgrades in MAF, Orleans, and LangGraph, certified in TCK Suite 10.
- **Formally verified cost and token budgets.** First-class `budget` blocks checked by `AORG022`, verified formally via `always correlation_cost <= ...`, and enforced by `CorrelationBudgetTracker` in `.NET` and `Python`. See [Enterprise-scale verification and composition](/enterprise-scale).

---

## Phase 4: v3.0 ecosystem and inter-org protocols (Exploratory)

- **Inter-org federation.** Mutually attested `.aorg` organizations transacting over verified protocol contracts.
- **Additional Plane 1 targets.** TypeScript / Durable Objects and Temporal runtimes validated against the shared golden conformance suite.
- **Automated judge calibration.** Calibrate `judge` thresholds (`Microsoft-Decision-1.1`, OpenAI Decisions, local SLMs) against golden eval sets during `aorg verify`.
