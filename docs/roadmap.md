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

- **Multi-file modules and assume-guarantee proofs.** Split whole-company orgs into `domain <Name> from "./path.aorg"` modules checked by `AORG023`/`AORG024` and verified compositionally by `CompositionalVerifier`.
- **CI formal verification and world simulation.** `aorg verify --backend bfs|tlc|apalache|z3` plus deterministic Monte Carlo `world` simulations (`aorg simulate` and `autoorg.simulate_world`) for latency, SLA, cost, and human-queue forecasting.
- **Zero-downtime bundle migration.** Declarative `migrate from "<version>"` rules (`AORG025`), `MIGRATION_SAFE` classification in `aorg diff`, and `MigrateInPlace` / `DrainInFlight` upgrades in MAF, Orleans, and LangGraph, certified in TCK Suite 10.
- **Formally verified cost and token budgets.** First-class `budget` blocks checked by `AORG022`, verified formally via `always correlation_cost <= ...`, and enforced by `CorrelationBudgetTracker` in `.NET` and `Python`. See [Enterprise-scale verification and composition](/enterprise-scale).
- **Horizontal clustering, `git_memory_graph`, and runtime protocol TLA+ proofs.** Multi-node Rendezvous `OrgClusterRouter`, distributed Postgres `pg_advisory_lock` + `SIGKILL`-safe outbox recovery, AKS + Microsoft Orleans 10.4.2 chaos-verified hosting, native `git_memory_graph` memory backend with GitHub remote sync, and 7 TLC-verified runtime protocol specs (`specs/tla/`).

---

## Phase 4: v2.1 no-code `aorg-server` host (In Progress)

A single `.NET 10` server binary and chiseled container image (`aorg-server`) that runs any `.aorg` spec or sealed `.orgir.json` `OrgBundle` without writing host code. Reuses the existing `.NET 10` compiler, `OrgFabricEngine`, `AutoOrg.Runtime.Orleans`, `OrgClusterRouter`, declarative `[tools.*]` drivers (`http`, `mcp`, `cli`), persistence plugins, OTLP telemetry, and embedded Visualizer UI. See [No-code server (`aorg-server`)](/server).

### Phase 4A: Appliance mode (Done)

Immutable single-org server (`src/maf/AutoOrg.Server`) configured statically at startup via `--spec` / `--bundle` and `--bindings`:

- **Zero-dependency dev workflow.** `aorg-server --mode appliance --spec company.aorg --bindings aorg.dev.toml --ui --watch` auto-compiles and BFS-verifies on boot, hot-reloads on file edits (via `HotSwapLawBundle` / `UpgradeBundleAsync`), defaults to `in_memory` / `json_dir`, and serves the live Visualizer UI plus an interactive Approval Inbox on one port.
- **Immutable production container.** `aorg-server --mode appliance --bundle company.orgir.json --bindings aorg.prod.toml` enforces `ProofPolicy.Production` / `StrictFormal`, rejects unverified specs, and binds all `tool` declarations to declarative MCP, HTTP, OpenAPI, or A2A backends in TOML.
- **Turnkey horizontal scaling.** Supports `--cluster none | rendezvous | orleans`:
  - `rendezvous`: Kubernetes Headless DNS + `OrgClusterRouter` + `PostgresActorStateStore` (`pg_advisory_lock` + `LoadOneAsync`) + 2-second autonomous stale-outbox reaper.
  - `orleans`: Native Microsoft Orleans 10.4.2 silo mesh with configurable `"AutoOrgStore"` persistence (Azure Table, Cosmos DB, ADO.NET/Postgres), tuned Kubernetes membership probes, and durable `IRemindable` human SLA timers.
- **Built-in ingress, egress, and human gates.** Declarative `[ingress]` HTTP webhook endpoints and queue consumers (Azure Service Bus / Kafka), HMAC-signed webhook egress, and built-in Approval Inbox REST/UI + Teams/Slack webhook notifications with Entra ID role checks.
- **No-code `extern fn` bindings (HTTP).** Bind `.aorg` `extern fn` declarations to external HTTP endpoints (`[externs.<name>] provider = "http"`) while keeping runtime `ensures` postcondition rollback intact.

### Phase 4B: Control-plane / API mode (multi-org managed host)

Shared horizontally scalable server (`--mode api`) that hosts and manages multiple `.aorg` organizations dynamically over REST and UI:

- **Durable multi-org registry.** Persist deployed org metadata, sealed `OrgBundle`s, version history, and encrypted/Key Vault-referenced bindings in PostgreSQL (`autoorg_orgs`, `autoorg_bundles`) so all scaled pods share one authoritative catalog.
- **Control-plane and data-plane REST API.**
  - Control plane: `POST /v1/orgs/{orgId}/deploy` (accepts `.aorg` for server-side verify+build or sealed `.orgir.json`), `POST /v1/orgs/{orgId}/upgrade` (`MigrateInPlace` or `DrainInFlight`), `GET /v1/orgs/{orgId}/diff`, pause/drain/delete endpoints.
  - Data plane: `POST /v1/orgs/{orgId}/ingress/{target}/{msgType}`, `GET /v1/orgs/{orgId}/state/{actor}/{key}`, `/approvals`, `/flight-log`, and `/replay`.
- **Cluster-wide multi-org isolation and live upgrade fan-out.** Namespace all actor keys, advisory locks, Orleans grain keys, memory stores, and outbox rows by `{orgId}::` (`{orgId}::{ActorName}::{EntityKey}`). Propagate deploy/upgrade events across all replicas via PostgreSQL `LISTEN/NOTIFY` with version-check fencing before each turn, backed by a TLA+ spec extending `LiveBundleUpgrade.tla`.
- **Sandboxed WASM `extern fn` execution.** Add `[externs.<name>] provider = "wasm"` (via `Wasmtime`) so teams can ship deterministic `extern fn` modules compiled from Rust, Go, or TypeScript without rebuilding `aorg-server` or making network hops.
- **Multi-org Visualizer UI and RBAC.** Add an org switcher, deployment/version history view, and cross-org Approval Inbox to `AutoOrg.Visualizer`, with separate Entra ID / token roles for Control Plane deployers, Data Plane callers, and Human Approvers.
- **Distributed budget and `thread_by` hardening.** Implement Postgres atomic budget reservations (from `specs/tla/DistributedBudget.tla`) and distributed `thread_by` serialization / routing (from `specs/tla/ThreadAndQuarantine.tla`) across pods.

---

## Phase 5: v3.0 ecosystem and inter-org protocols (Exploratory)

- **Inter-org federation.** Mutually attested `.aorg` organizations transacting over verified protocol contracts.
- **Additional Plane 1 targets.** TypeScript / Durable Objects and Temporal runtimes validated against the shared golden conformance suite.
- **Automated judge calibration.** Calibrate `judge` thresholds (`Microsoft-Decision-1.1`, OpenAI Decisions, local SLMs) against golden eval sets during `aorg verify`.

---

## Guiding principles

1. **Zero logic codegen.** All runtimes execute the verified Plane 1 `OrgBundle` through a conformant Sans-I/O `OrgStepKernel`.
2. **Domain isolation.** Generic core, runtime, and skill code never hard-codes concrete business domains; every concrete scenario lives under `examples/`.
3. **Proof before runtime.** Every new language or runtime feature ships with static/formal verification semantics alongside runtime execution.
