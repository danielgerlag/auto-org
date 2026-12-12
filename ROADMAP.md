# `auto-org` Roadmap

> **North Star**: Define an entire autonomous organization—from System-1 neural judges and deterministic actor invariants to multi-vendor AI agents, compartmentalized memories, and human governance—in a single formally verified `.aorg` specification that runs identically across Microsoft Agent Framework / Orleans and LangGraph.

---

## Shipped — v1.0 Foundation (`Done`)

- [x] **Language & Compiler (`src/core/AutoOrg.Core`)**: `.aorg` parser, AST, `StaticAnalyzer` (taint walls, capability firewalls, two-phase side-effect checks), `OrgBundle` (`contract_sha256` + `law_sha256` + polymorphic JSON IR), pure Sans-I/O two-phase `OrgStepKernel` (`envelope_id` dedup, `stash_until`, `ensures` rollback, post-commit idempotent Outbox).
- [x] **Three Cognitive Tiers**: System-1 `judge` (`noul`, `choice`, `score`, `box`), deterministic `decision` (`by table(unique|first|collect)`, `by utility`, `by protocol(daci)`) with continuous `tunable(default, min..max)`, and capability-jailed System-2 `agent`s with `thread_by`.
- [x] **Formal Verification (`src/core/AutoOrg.Verify` + Z3)**: Exhaustive BFS model checker with demonic-agent non-determinism, `DecisionIntervalProver`, `.tla` + `.cfg` emission, cross-runtime golden conformance vectors, and Python Z3 SMT proofs.
- [x] **Dual Runtime Parity (`src/maf/` & `src/langgraph/`)**:
  - **MAF (`.NET 10`)**: Microsoft Agent Framework (`ResponsesClient` + `ChatClientAgent`), `OrgHarnessEnforcingChatClient`, `FoundryJudgeDriver`, Roslyn Plane 2 `AutoOrg.Contracts.Generator`, Orleans `OrgActorGrain` + SLA Reminders, and real-time SVG `AutoOrg.Visualizer`.
  - **LangGraph (`Python 3.12`)**: `PythonOrgStepKernel`, `AutoOrgLangGraphEngine` (`StateGraph` + native `interrupt()` human gates), live Foundry drivers (`chat_completions` + `responses`), concrete memory backends, and disk-persisted threads.
- [x] **Compartmentalized Memory & Concrete Backends**: `private_memory`, overlapping `memory_group`s, `propose` quarantine, `Restricted` taint walls, and declarative TOML bindings (`json_kv`, `jsonl_hash_log`, `artifact_dir`, `foundry_embeddings`).
- [x] **Developer Experience**: `aorg` CLI (`verify`, `build`, `contracts`, `diff`, `conformance`, `replay`, `run`, `viz`, `init`), VS Code syntax extension (`editors/vscode-aorg`), progressive learning curve (`01`–`06`), 4 dual MAF+LangGraph live examples, authoring skills, and GitHub Pages docs.

---

## Phase 1 — v1.1 Production Durability & Developer Ergonomics (`Done`)

Goal: Make deploying a real department-sized `.aorg` service into cloud production boring, observable, and crash-safe on both runtimes.

- [x] **Persistent Checkpointing & Cloud Memory Backends**
  - LangGraph: declarative `[checkpointer]` (`memory` / `sqlite` / `postgres`) wired from `bindings/aorg.<env>.toml` for cross-restart `interrupt()` longevity, plus durable `[actors]` (`json_dir` / `sqlite` / `postgres` / `azure_table` / `cosmos`) with two-phase outbox crash recovery.
  - Modular `.NET` packages (`AutoOrg.Persistence.AzureStorage`, `AutoOrg.Persistence.Postgres`, `AutoOrg.Persistence.Cosmos`) and Python extras (`[azure]`, `[postgres]`, `[sqlite]`, `[cosmos]`) with `${ENV_VAR}` expansion and local emulator E2E verification (`infra/docker-compose.emulators.yml`).
  - Thread store backends (`IAgentThreadStore` / `ThreadStore`) across `json_dir`, Postgres, Azure Table, and Cosmos DB with `ttl_hours` expiration.
- [x] **OpenTelemetry & Distributed Flight Recording**
  - Standard W3C TraceContext spans (`org.turn`, `org.judge`, `org.agent`, `org.outbox`, `org.human_gate`) correlated by `correlation_id`, `envelope_id`, and `law_sha256` across both `.NET` (`ActivitySource` + `AutoOrg.Telemetry.Otlp`) and `Python` (`[otel]`), verified end-to-end against Jaeger OTLP.
  - Replay-ready JSONL flight export (`[telemetry] replay_log`) compatible directly with `aorg replay` for deterministic offline time-travel debugging.
- [x] **Real-World Ingress / Egress & Human Gate Adapters**
  - Turnkey HTTP/Webhook ingress (`OrgHttpIngressHost` in `.NET`, `OrgHttpIngressServer` in `Python`) with HMAC-SHA256 verification and `WebhookEgressDispatcher` subscribing to external outputs with retry.
  - Role-to-principal authorization and cryptographic HMAC-SHA256 `SignedApprovalVerifier` across both `.NET` and `Python` (canonical cross-runtime signing format).
  - Async out-of-band `WebhookHumanApprovalBroker` supporting Slack Block Kit, Teams Adaptive Cards, and generic webhook callbacks with SLA timeout.
- [x] **VS Code Language Server (LSP)**
  - Zero-dependency stdio JSON-RPC 2.0 Language Server (`aorg lsp`) powered by `AorgParser`, `StaticAnalyzer`, and `DecisionIntervalProver`, wired into `editors/vscode-aorg` (`extension.js`) for live diagnostics, go-to-definition, hover type/capability cards, outline symbols, and completions.
- [x] **LangGraph Visualizer Parity**
  - `AutoOrgVisualizerServer` (`python -m autoorg.visualizer`) serves the shared interactive SVG network UI (`viz_ui.html`) over SSE with live packets, actor/memory snapshots, and in-browser Approve/Reject buttons resuming native LangGraph `interrupt()` checkpoints.

---

## Phase 2 — v1.2 Closed-Loop `learn` & Quarantine Curation (`Completed`)

Goal: Close the safe self-improvement loop ("Plasticity Inside Proof") without sacrificing formal guarantees or risking wireheading.

- [x] **Quarantine Curation Workflow (`aorg curate` + in-spec `curate`)**
  - Durable `.staged.json` quarantine sidecars across `.NET` and `Python` file-backed stores, in-spec `curate <Memory>(<entry>)` actor statement enforced by `AORG021`, `aorg curate` CLI (`--list` with closest-canonical diff preview, `--approve`, `--reject`), and per-entry Promote/Discard controls in both visualizers.
- [x] **Bounded `learn` Loop Execution (`aorg learn` + `autoorg.optimize_tunables`)**
  - Declarative `learn` blocks with anti-wireheading static rules (`AORG018`-`AORG020` requiring `frozen("...")` evaluators and valid tunables/roles), offline counterfactual replay strictly inside proven `[min..max]` intervals with zero LLM calls, and approval-gated `[tunables]` promotion (`--apply --approved-by <Role>`).
- [x] **Canary & Shadow Evaluation Mode (`[shadow]` + `aorg shadow-report`)**
  - Zero-side-effect shadow evaluation in both `OrgFabricEngine` (`.NET`) and `AutoOrgLangGraphEngine` (`Python`) reusing pre-commit `effectResults` (zero extra LLM/judge calls, zero shadow outbox execution), emitting `org.shadow` OpenTelemetry spans and cross-runtime divergence JSONL summarized by `aorg shadow-report`.

---

## Phase 3 — v2.0 Enterprise-Scale Verification & Composition (`Completed`)

Goal: Scale `.aorg` from single-department workflows to an entire multi-department autonomous enterprise (Product, Engineering, Sales, Legal, Finance).

- [x] **Multi-File Modules & Org Composition (`import` / `department`)**
  - Split large organizations across versioned `.aorg` modules (`department <Name> from "./path.aorg"`) with explicit `exports`/`imports` message contracts, `exports_memory` boundaries (`AORG024` blocks `Restricted` memory exports), and visualizer `departments` cluster metadata.
  - **Assume-Guarantee Compositional Verification (`CompositionalVerifier`)**: Proves each department in isolation against stubbed peer imports and verifies that all `assume` clauses are discharged by peer `guarantee` contracts (`AORG023`).
- [x] **CI-Grade Formal Verification Backends & World Simulation**
  - First-class `aorg verify --backend bfs|tlc|apalache|z3` and `aorg build --backend ...` runners (Snowcat-typed TLA+ emission for Apalache plus JVM-free Z3 symbolic interval + compositional verification).
  - Deterministic Monte Carlo world simulation (`world` stochastic profiles + `aorg simulate` + `autoorg_core.simulate_world`) measuring p50/p95/p99 latency, SLA breach rates, cost curves, and human-escalation queue load before launch.
- [x] **Zero-Downtime Bundle Migration (`migrate` + `UpgradeBundle`)**
  - Declarative `migrate from "<version>"` blocks (`map`, `init`, `drop` checked by `AORG025`), `MIGRATION_SAFE` classification in `aorg diff`, and `MigrateInPlace` + `DrainInFlight` upgrade policies across `.NET` MAF (`OrgFabricEngine.UpgradeBundleAsync`), `.NET` Orleans (`OrgActorGrain.MigrateStateAsync`), and `Python` LangGraph (`AutoOrgLangGraphEngine.upgrade_bundle`), certified in TCK Suite 10.
- [x] **Cost, Token & Latency Budgets as First-Class Law (`budget`)**
  - Formal `budget { max_usd_per_correlation, max_tokens_per_correlation, max_latency_ms, on_exceeded }` constraints checked statically (`AORG022`), verified formally (`always correlation_cost <= ...` in `OrgModelChecker`), and enforced per correlation at runtime by `CorrelationBudgetTracker` in both `.NET` and `Python`.

---

## Phase 4 — v3.0 Ecosystem & Inter-Org Protocols (`Exploratory`)

- [ ] **Inter-Org Federation**: Two independent `.aorg` organizations transacting over verified protocol contracts (e.g., Autonomous Vendor ↔ Autonomous Procurement Desk) with mutually attested `OrgBundle` proofs.
- [ ] **Additional Compilation Targets**: Explore TypeScript/Cloudflare Durable Objects and Temporal as Plane 1 execution targets validated by the exact same golden conformance test suite.
- [ ] **Model-Router & Eval Calibration**: Automated calibration of `judge` logprob thresholds (`Microsoft-Decision-1.1`, OpenAI Decisions, local SLMs) against labeled golden datasets during `aorg verify`.

---

## Guiding Principles

1. **Zero Logic Codegen**: All runtimes execute the verified Plane 1 `OrgBundle` through a conformant Sans-I/O `OrgStepKernel`.
2. **Domain Isolation**: Generic core/runtime/skill code never hard-codes concrete business domains; every concrete scenario lives under `examples/`.
3. **Proof Before Runtime**: Any new language feature (`learn`, `budget`, `import`, federation) ships with static/formal verification semantics at the same time as runtime execution.
