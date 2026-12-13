---
title: Persistence & Crash Recovery
description: How actor state, two-phase outboxes, agent threads, and organizational memory persist across MAF, Orleans, and LangGraph.
---

# Persistence and crash recovery

Every `auto-org` deployment manages four distinct kinds of state. Separating them lets you keep `.aorg` specs storage-agnostic and pick the right durability tier per environment in `bindings/aorg.<env>.toml`.

---

## State layers at a glance

| State layer | What lives here | MAF standalone (`.NET 10`) | MAF + Orleans (`.NET 10`) | LangGraph (`Python 3.12`) |
| :--- | :--- | :--- | :--- | :--- |
| Deterministic actor state & outbox | Actor fields, processed envelope IDs, stashed envelopes, pending post-commit outbox | `[actors]` (`in_memory`, `json_dir`, `postgres`, `azure_table`, `cosmos`) or custom `IActorStateStore` | `[PersistentState("orgActor", "AutoOrgStore")]` in Orleans grain storage | `[actors]` (`in_memory`, `json_dir`, `sqlite`, `postgres`, `azure_table`, `cosmos`) |
| Agent conversation threads (`thread_by`) | Serialized multi-turn LLM sessions, `ttl_hours` expiration, and compacted history | `[threads]` (`in_memory`, `json_dir`, `postgres`, `azure_table`, `cosmos`) via `IAgentThreadStore` | Same `IAgentThreadStore` | `[threads]` (`in_memory`, `json_dir`, `postgres`, `azure_table`, `cosmos`) via `ThreadStore` |
| Shared & private memory (`memory`, `private_memory`) | KV stores, SHA-256 hash-chained logs, content-addressed artifacts, `pgvector` / Foundry embeddings + quarantine | `[memories.*]` (`json_kv`, `jsonl_hash_log`, `artifact_dir`, `foundry_embeddings`, `postgres_*`, `azure_blob`, `azure_table`, `cosmos_kv`) | Same `IMemoryStoreBackend` | Same `[memories.*]` backends via `MemoryBackendBase` |
| Human approval pauses & SLA timers | In-flight approval requests and SLA timeouts | In-process `IHumanApprovalHandler` (or `InteractiveApprovalBroker` in `aorg viz`) | Durable Orleans `IRemindable` timers + grain state | Declarative `[checkpointer]` (`memory`, `sqlite`, `postgres`) persisting native LangGraph `interrupt()` |

---

## Modular optional packages

Core runtimes (`AutoOrg.Runtime.Foundry` and `autoorg-langgraph`) stay lean with zero cloud DB SDK dependencies. Add only the persistence or telemetry package you need:

| Backend family | .NET 10 NuGet package | One-line registration | Python 3.12 extra |
| :--- | :--- | :--- | :--- |
| Azure Blob & Table Storage | `AutoOrg.Persistence.AzureStorage` | `AzureStoragePersistence.Register();` | `autoorg-langgraph[azure]` |
| PostgreSQL & `pgvector` | `AutoOrg.Persistence.Postgres` | `PostgresPersistence.Register();` | `autoorg-langgraph[postgres]` |
| Azure Cosmos DB | `AutoOrg.Persistence.Cosmos` | `CosmosPersistence.Register();` | `autoorg-langgraph[cosmos]` |
| LangGraph SQLite checkpointer | (built-in `json_dir` in MAF) | n/a | `autoorg-langgraph[sqlite]` |
| OpenTelemetry OTLP exporter | `AutoOrg.Telemetry.Otlp` | `AutoOrgOtlpTelemetry.StartFromBindings(...)` | `autoorg-langgraph[otel]` |

All string values in `bindings/aorg.<env>.toml` support `${ENV_VAR}` expansion so connection strings and keys never need to be committed to source control.

---

## 1. Deterministic actor state and two-phase outbox (`[actors]`)

Every deterministic actor runs inside the pure Sans-I/O kernel (`OrgStepKernel` in .NET, `PythonOrgStepKernel` in Python). Every turn executes in two phases so an actor never fires an irreversible side effect without first recording state:

1. **Phase 1 (Pre-commit).** Evaluate `require` guards, `stash_until`, System-1 `judge` calls, `read_only` tools, and `extern fn` helpers against a cloned draft state. If a guard fails or an exception occurs, the draft is discarded with zero side effects.
2. **Phase 2A (Durable commit).** Persist the committed actor fields, the envelope's `envelope_id` (for idempotent deduplication), any `stashed` envelopes, and the **pending post-commit outbox** (`InvokeIrreversibleToolOutbox`, `EmitMessageOutbox`, `RequestApprovalOutbox`, `AppendMemoryOutbox`) **before** executing side effects.
3. **Phase 2B (Outbox flush & clear).** Execute each pending outbox item (passing its deterministic `IdempotencyKey` to `external_irreversible` tools), then clear `PendingOutbox`.

If a process crashes between Phase 2A and Phase 2B, calling recovery on startup replays every uncommitted outbox item safely with the exact same `IdempotencyKey`.

### Standalone MAF (`.NET 10`)

Enable file-backed atomic actor persistence in `bindings/aorg.<env>.toml`:

```toml
[actors]
backend = "json_dir"
path = "../data/actors"
```

`JsonDirActorStateStore` writes each `<ActorName>/<key>.actor.json` atomically via temp-file plus `File.Move`. On startup, `OrgFabricEngine` hydrates all persisted actor states automatically. Call `RecoverPendingOutboxesAsync()` right after construction to flush any outbox interrupted by a prior crash:

```csharp
await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, foundry, tools, approvalHandler);
int recovered = await engine.RecoverPendingOutboxesAsync();
```

For Postgres, SQL Server, Cosmos DB, or Redis in a single-node MAF app without Orleans, implement `IActorStateStore` and pass it into `new OrgFabricEngine(..., actorStateStore: myStore)`.

### MAF + Microsoft Orleans (`.NET 10`)

When you need multi-node scale, single-writer cluster guarantees, and durable human SLA timers, host deterministic actors on `AutoOrg.Runtime.Orleans`.

`OrgActorGrain` is a single generic grain keyed by `"{ActorName}::{EntityKey}"`. It persists `OrleansActorRecord` (`FieldsJson`, `ProcessedEnvelopeIds`, `StashedEnvelopes`, `PendingOutbox`) via `[PersistentState("orgActor", "AutoOrgStore")]`:

```csharp
siloBuilder
    .AddAzureTableGrainStorage("AutoOrgStore", opts => { /* or Cosmos / Postgres / ADO.NET */ })
    .UseAzureTableReminderService(opts => { /* durable SLA timeouts */ });
```

Because `storage.WriteStateAsync()` runs before `FlushPendingOutboxAsync()`, grain crash recovery replays pending outbox calls automatically and Orleans Reminders fire `on_timeout -> default_reject | escalate` even if the silo restarts while waiting for a human role.

### LangGraph (`Python 3.12`)

`AutoOrgLangGraphEngine` wires `[actors]` and `[checkpointer]` directly from `bindings/aorg.<env>.toml` so both actor state and paused LangGraph `interrupt()` human gates survive restarts with zero boilerplate:

```toml
[actors]
backend = "postgres"     # "in_memory" | "json_dir" | "sqlite" | "postgres" | "azure_table" | "cosmos"
connection_string = "${POSTGRES_CONN}"

[checkpointer]
backend = "postgres"     # "memory" | "sqlite" | "postgres"
connection_string = "${POSTGRES_CONN}"
```

On startup, `AutoOrgLangGraphEngine` reloads all saved actor states and dedup sets. Call `recover_pending_outboxes()` to replay any interrupted outbox items, and use a context manager (`with AutoOrgLangGraphEngine.from_files(...) as engine:`) so checkpointer and OTLP connections flush cleanly on exit:

```python
with AutoOrgLangGraphEngine.from_files(
    bundle_path="company.orgir.json",
    bindings_path="bindings/aorg.prod.toml",
    tools=tools,
) as engine:
    engine.recover_pending_outboxes()
```

For thread expiration, add `ttl_hours = 24` under `[threads]` in both `.NET` and `Python`. For OTLP tracing and `aorg replay`, see [OpenTelemetry and deterministic replay](/observability).

### Multi-node distributed locking and `SIGKILL` outbox recovery

When multiple pods share a `postgres` actor store (`.NET` or `Python`):

1. **Distributed lock and fresh load.** `PostgresActorStateStore` sets `IsDistributed = true` (`is_distributed = True`), acquires a session-level `pg_advisory_lock(hashtext('autoorg:actor:' || actor || ':' || key))` per turn, and reloads the latest row via `LoadOneAsync` / `load_one` so pod-local caches never serve stale state after a scale event.
2. **Post-delivery outbox clearing.** In clustered mode (`ClusterActorForwarder` / `cluster_actor_forwarder` set), the engine persists `pending_outbox` in Phase 2A, flushes irreversible tools and memory appends, releases the actor lock, delivers remote `emit` envelopes with deterministic SHA-256 `emit_*` IDs, and only then clears `pending_outbox` atomically via `jsonb_set(payload_json, '{pending_outbox}', '[]'::jsonb)`. Clearing via `jsonb_set` never overwrites concurrent state updates on the same actor.
3. **Periodic stale-outbox reaper.** If a pod is killed with `SIGKILL` after Phase 2A and before remote `emit` delivery finishes, surviving pods recover the abandoned work autonomously by running a background loop (every 2 seconds) that sweeps rows with non-empty `pending_outbox` older than 3 seconds:

```csharp
// .NET 10 background reaper on every cluster pod
await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.FromSeconds(3), stoppingToken);
```

```python
# Python 3.12 background reaper on every cluster pod
engine.recover_stale_distributed_outboxes(min_age_seconds=3.0)
```

---

## 2. Agent conversation threads (`[threads]` and compaction)

Agents marked `thread_by(key_field)` retain multi-turn conversation history across turns and restarts. Bind storage in `bindings/aorg.<env>.toml`:

```toml
[threads]
backend = "json_dir"   # "in_memory" | "json_dir"
path = "../data/threads"

[threads.compaction]
strategy = "sliding_window"   # "none" | "sliding_window" | "summarize"
trigger_tokens = 60000
keep_last_turns = 6
```

- **MAF Foundry agents** serialize `AgentSession` via `IAgentThreadStore` (`JsonDirAgentThreadStore` writes `<path>/<Agent>/<key>.thread.json`).
- **MAF Copilot SDK agents** persist their Copilot session ID in `<path>/<Agent>/<key>.session.json` and resume with `ResumeSessionAsync` (with native `InfiniteSessions` compaction).
- **LangGraph / Deep Agents** persist message history in `JsonDirThreadStore` and compact with `compact_messages` or `SummarizationMiddleware`.

---

## 3. Organizational and private memory (`[memories.*]`)

Shared `memory` stores and per-agent `private_memory` stores are bound independently of actor state:

```toml
[memories.ProductKnowledge]
backend = "json_kv"
path = "../data/product-knowledge.json"

[memories.BrandGuidelines]
backend = "foundry_embeddings"
deployment = "text-embedding-3-small"
path = "../data/brand-guidelines.vectors.json"

[memories.OrgAuditLog]
backend = "jsonl_hash_log"
path = "../data/org-audit.jsonl"

[memories."EngineerAgent.dev_notes"]
backend = "json_kv"
path = "../data/private/engineer-notes.json"
```

See [Memory and concrete bindings](/memory) for compartment isolation, `propose` quarantine curation, and `Restricted` taint walls.

---

## Choosing a persistence topology

| Deployment shape | Recommended setup |
| :--- | :--- |
| Local dev, CI tests, `aorg viz` | Default `in_memory` actors (or `json_dir`), `json_dir` threads, local `json_kv` / `jsonl_hash_log` memories |
| Single container / App Service (`.NET` MAF) | `[actors] backend = "json_dir"` (or custom SQL/Cosmos `IActorStateStore`) on mounted volume + `RecoverPendingOutboxesAsync()` on boot |
| Single container / FastAPI (`Python` LangGraph) | `[actors] backend = "sqlite"` + LangGraph `SqliteSaver` or `PostgresSaver` checkpointer + `recover_pending_outboxes()` on boot |
| Multi-node `.NET` or `Python` Rendezvous cluster (AKS) | `[actors] backend = "postgres"` + `OrgClusterRouter` over Kubernetes Headless DNS + 2s background stale-outbox reaper |
| Multi-node `.NET` Orleans cluster (AKS) | `AutoOrg.Runtime.Orleans` (`OrgActorGrain` + Azure Table `AutoOrgStore` + clustering & durable SLA Reminders) |
