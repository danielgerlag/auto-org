---
title: Roadmap
description: Planned work for auto-org across production durability, closed-loop learning, and compositional verification.
---

# `auto-org` roadmap

The goal is straightforward: define an autonomous organization, including its System-1 neural judges, deterministic actor invariants, multi-vendor AI agents, compartmentalized memories, and human governance, in one formally verified `.aorg` specification that runs identically on Microsoft Agent Framework with Orleans and on LangGraph.

---

## Shipped: v1.0 foundation (Done)

- **Language and compiler (`src/core/AutoOrg.Core`).** `.aorg` parser, AST, `StaticAnalyzer`, proof-carrying `OrgBundle`, and the Sans-I/O two-phase `OrgStepKernel` (`envelope_id` dedup, `stash_until`, `ensures` rollback, and post-commit idempotent outbox).
- **Three cognitive tiers.** System-1 `judge` (`noul`, `choice`, `score`, `box`), pure `decision` (`first`, `unique`, `collect`, `utility`, `protocol(daci)`) with continuous `tunable` bounds, and capability-jailed agents with optional thread keys (`agent Chat[session_id]`).
- **Formal verification.** Exhaustive BFS model checker with demonic agents, `DecisionIntervalProver`, `.tla` and `.cfg` emission, cross-runtime golden conformance, and Python Z3 SMT proofs.
- **Dual runtime parity (`src/maf/` and `src/langgraph/`).** Live execution on Microsoft Agent Framework, Foundry, and Orleans (.NET 10) and on LangGraph (Python 3.12), sharing the same `OrgBundle` and TOML bindings.
- **Concrete memory and tooling.** `private_memory`, overlapping `group`s, `propose` quarantine, `Restricted` taint walls, the `aorg` CLI, the real-time SVG visualizer, the VS Code extension, a progressive learning curve (`01` to `06`), and 4 dual MAF and LangGraph examples.

---

## Phase 1: v1.1 production durability and developer ergonomics (Done)

- **Persistent cloud storage and checkpointers (Done).** Declarative Postgres and SQLite LangGraph `[checkpointer]`, durable `[actors]` two-phase outbox persistence, modular `.NET` packages (`AutoOrg.Persistence.AzureStorage`, `AutoOrg.Persistence.Postgres`, `AutoOrg.Persistence.Cosmos`) and Python extras (`[azure]`, `[postgres]`, `[sqlite]`, `[cosmos]`), thread `ttl_hours`, and full-stack Dockerized emulator + MCP E2E verification (`./infra/run-e2e.sh`).
- **OpenTelemetry and time-travel replay (Done).** W3C distributed tracing (`org.turn`, `org.judge`, `org.agent`, `org.outbox`, `org.human_gate`) via `AutoOrg.Telemetry.Otlp` / `autoorg-langgraph[otel]` and `[telemetry] replay_log` JSONL export feeding directly into `aorg replay`.
- **Enterprise ingress, egress, and signed approvals (Done).** Turnkey HTTP/Webhook ingress (`OrgHttpIngressHost` / `OrgHttpIngressServer`), HMAC-signed `WebhookEgressDispatcher`, role-bound `SignedApprovalVerifier`, and async Slack/Teams/Webhook approval brokers.
- **VS Code `.aorg` LSP (Done).** Zero-dependency stdio Language Server (`aorg lsp`) wired into `editors/vscode-aorg` for live static/SMT diagnostics, go-to-definition, hover cards, outline symbols, and completions.
- **LangGraph visualizer parity (Done).** `AutoOrgVisualizerServer` (`python -m autoorg.visualizer`) serves the shared real-time SVG visualizer over SSE with in-browser Approve and Reject buttons resuming LangGraph `interrupt()` checkpoints.

---

## Phase 2: v1.2 closed-loop `learn` and quarantine curation (Completed)

- **Quarantine curation (`aorg curate` and in-spec `curate`).** In-spec `curate <Memory>(<entry>)` actor statement checked by `AORG021`, durable atomic local quarantine documents across `.NET` and `Python`, `aorg curate` CLI with closest-canonical diff previews, and per-entry Promote/Discard controls in both visualizers.
- **Bounded `learn` loops.** Declarative `learn` blocks with anti-wireheading rules (`AORG018`-`AORG020`), offline counterfactual replay inside formally proven `[min..max]` intervals (`aorg learn` and `autoorg.optimize_tunables`), and approval-gated `[tunables]` promotion.
- **Shadow and canary bundles.** `[shadow]` evaluation in both `.NET` and `Python` reusing pre-commit `effectResults` with zero extra LLM calls and zero shadow side effects, `org.shadow` OpenTelemetry spans, and `aorg shadow-report`. See [Learning, curation, and shadow mode](/learning-and-curation).

---

## Phase 3: v2.0 enterprise-scale verification and composition (Completed)

- **Multi-file modules and assume-guarantee proofs.** Split whole-company orgs into `domain <Name> from "./path.aorg"` modules checked by `AORG023`/`AORG024` and verified compositionally by `CompositionalVerifier`.
- **CI formal verification and world simulation.** `aorg verify --backend bfs|tlc|apalache|z3` plus deterministic Monte Carlo `world` simulations (`aorg simulate` and `autoorg.simulate_world`) for latency, SLA, cost, and human-queue forecasting.
- **Zero-downtime bundle migration.** Declarative `migrate from "<version>"` rules (`AORG025`), `MIGRATION_SAFE` classification in `aorg diff`, and `MigrateInPlace` / `DrainInFlight` upgrades in MAF, Orleans, and LangGraph, certified in TCK Suite 10.
- **Formally verified cost and token budgets.** First-class `budget` blocks checked by `AORG022`, verified formally via `correlation_cost <= ...`, and enforced by `CorrelationBudgetTracker` in `.NET` and `Python`. See [Enterprise-scale verification and composition](/enterprise-scale).
- **Horizontal clustering, `git_memory_graph`, and runtime protocol TLA+ proofs.** Multi-node Rendezvous `OrgClusterRouter`, distributed Postgres `pg_advisory_lock` + `SIGKILL`-safe outbox recovery, AKS + Microsoft Orleans 10.4.2 chaos-verified hosting, native `git_memory_graph` memory backend with GitHub remote sync, and 7 TLC-verified runtime protocol specs (`specs/tla/`).

---

## Phase 4: v2.1 no-code `aorg-server` host (Done)

A single `.NET 10` server binary and chiseled container image (`aorg-server`) that runs any `.aorg` spec or sealed `.orgir.json` `OrgBundle` without writing host code. Reuses the existing `.NET 10` compiler, `OrgFabricEngine`, `AutoOrg.Runtime.Orleans`, `OrgClusterRouter`, declarative `[tools.*]` drivers (`http`, `mcp`, `cli`), persistence plugins, OTLP telemetry, and embedded Visualizer UI. See [No-code server (`aorg-server`)](/server).

### Phase 4A: Appliance mode (Done)

Immutable single-org server (`src/maf/AutoOrg.Server`) configured statically at startup via `--spec` / `--bundle` and `--bindings`:

- **Zero-dependency dev workflow.** `aorg-server --mode appliance --spec company.aorg --bindings aorg.dev.toml --ui --watch` auto-compiles and BFS-verifies on boot, hot-reloads on file edits (via `HotSwapBundle` / `UpgradeBundleAsync`), defaults to `in_memory` / `json_dir`, and serves the live Visualizer UI plus an interactive Approval Inbox on one port.
- **Immutable production container.** `aorg-server --mode appliance --bundle company.orgir.json --bindings aorg.prod.toml` enforces `ProofPolicy.Production` / `StrictFormal`, rejects unverified specs, and binds all `tool` declarations to declarative MCP, HTTP, OpenAPI, or A2A backends in TOML.
- **Turnkey horizontal scaling.** Supports `--cluster none | rendezvous | orleans`:
  - `rendezvous`: Kubernetes Headless DNS + `OrgClusterRouter` + `PostgresActorStateStore` (`pg_advisory_lock` + `LoadOneAsync`) + 2-second autonomous stale-outbox reaper.
  - `orleans`: Native Microsoft Orleans 10.4.2 silo mesh with configurable `"AutoOrgStore"` persistence (Azure Table, Cosmos DB, ADO.NET/Postgres), tuned Kubernetes membership probes, and durable `IRemindable` human SLA timers.
- **Built-in ingress, egress, and human gates.** HTTP ingress (`POST /v1/ingress/{target}/{msgType}`), HMAC-signed webhook egress, and built-in Approval Inbox REST/UI + Teams/Slack webhook notifications with Entra ID role checks. Declarative `[ingress]` webhook endpoints and queue consumers (Azure Service Bus / Kafka) are planned, not implemented.
- **No-code `extern` bindings (HTTP).** Bind `.aorg` `extern` declarations to external HTTP endpoints (`[externs.<name>] backend = "http"`) while keeping runtime `ensures` postcondition rollback intact.

### Phase 4B: Control-plane / API mode (Done)

Shared horizontally scalable server (`--mode api`) that hosts and manages multiple `.aorg` organizations dynamically over REST and UI:

- **Durable multi-org registry (`OrgRegistryStore.cs`).** Persists deployed org metadata, sealed `OrgBundle`s, and monotonic generations across `InMemoryOrgRegistryStore`, `JsonDirOrgRegistryStore` (`--registry-dir`), and `PostgresOrgRegistryStore` (`--registry-postgres`, `autoorg_orgs` + `LISTEN/NOTIFY`).
- **Control-plane and data-plane REST API (`ControlPlaneHostBuilder.cs`).**
  - Control plane (isolated to `--admin-port` when set): `GET /v1/orgs`, `POST /v1/orgs/{orgId}/deploy`, `POST /v1/orgs/{orgId}/diff`, `POST /v1/orgs/{orgId}/upgrade` (`migrate_in_place` or `drain_in_flight`), `POST /v1/orgs/{orgId}/pause|resume`, `DELETE /v1/orgs/{orgId}`.
  - Data plane: `POST /v1/orgs/{orgId}/ingress/{target}/{msgType}`, `POST /internal/orgs/{orgId}/deliver`, `GET /v1/orgs/{orgId}/state*`, `/memories/*`, `/flights`, `/approvals/*`, and cross-org `GET /v1/approvals/pending`.
- **Cluster-wide multi-org isolation and live upgrade fan-out.** `NamespacedActorStateStore` prefixes all actor keys, directories, `pg_advisory_lock` keys, and Rendezvous consistent-hash keys by `{orgId}::`. Propagates deploy/upgrade/pause/delete events across pods via Postgres `LISTEN/NOTIFY` + 5-second background reconciliation + pre-turn `generation` fencing, exhaustively proved in `specs/tla/MultiOrgControlPlane.tla`.
- **Sandboxed WASM `extern` execution (`WasmExternDispatcher.cs`).** `[externs.<name>] backend = "wasm"` executes deterministic WebAssembly modules in a zero-capability, fuel-limited `Wasmtime` sandbox while preserving `.aorg` `ensures` rollback.
- **Multi-org Visualizer UI & admin-port isolation.** Embedded `/ui` multi-org dashboard with live org selector, status/generation view, and cross-org Approval Inbox, isolated on `--admin-port` alongside Bearer/OIDC JWT auth.
- **Distributed budget and `[thread_field]` hardening.** `PostgresDistributedBudgetLedger` (`autoorg_budget_ledger` + `autoorg_budget_reservations` `SELECT ... FOR UPDATE`, matching `specs/tla/DistributedBudget.tla`) and `IAgentThreadStore.AcquireDistributedLockAsync` (`pg_advisory_lock` on `autoorg:thread:<agent>:<key>`, matching `specs/tla/ThreadAndQuarantine.tla`).

### Phase 4C: Durable ingress inbox (Done)

- **Durable, per-org ingress inbox, on by default (`[ingress] inbox = "auto"`).** External requests are admitted to FIFO lanes keyed by the receiver's serialization key, deduplicated by envelope id, bounded (`429`/`503`), and dispatched by leased, epoch-fenced workers that release a lane at the first durable receiver point. The store follows `[actors]` in both runtimes (`in_memory`, `json_dir`, Python `sqlite`, `postgres`, `azure_table`, `cosmos`; grains on `--cluster orleans`), and .NET and Python replicas share one layout per backend. Covers the appliance (all cluster modes), `--mode api`, the standalone hosts, and the visualizer's dispatch; receipts at `/v1/inbox/{receiptId}`; `specs/tla/IngressInbox.tla` and TCK Suite 12. `inbox = "off"` keeps the synchronous path. See `docs/server.md`, "Durable ingress inbox".
- **Next: internal-delivery hardening.** Give actor-to-actor and agent deliveries (the outbox hops after the first receiver commit) the same receiver-centric mailboxes, lane ordering, and backpressure that ingress now has, reusing `IInboxStore`.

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
