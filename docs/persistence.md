---
title: Persistence & Crash Recovery
description: How actor state, two-phase outboxes, agent threads, and organizational memory persist across .NET (MAF standalone and MAF + Orleans) and Python (LangGraph).
---

# Persistence and crash recovery

Every `auto-org` deployment manages four distinct kinds of state. Separating them lets you keep `.aorg` specs storage-agnostic and pick the right durability tier per environment in `bindings/aorg.<env>.toml`.

---

## State layers at a glance

| State layer | What lives here | MAF standalone (`.NET 10`) | MAF + Orleans (`.NET 10`) | LangGraph (`Python 3.12`) |
| :--- | :--- | :--- | :--- | :--- |
| Deterministic actor state & outbox | Actor fields, processed envelope IDs, stashed envelopes, pending post-commit outbox | `[actors]` (`in_memory`, `json_dir`, `postgres`, `azure_table`, `cosmos`) or custom `IActorStateStore` | `[PersistentState("orgActor", "AutoOrgStore")]` in Orleans grain storage | `[actors]` (`in_memory`, `json_dir`, `sqlite`, `postgres`, `azure_table`, `cosmos`) |
| Agent conversation threads (`[thread_field]`) | Serialized multi-turn LLM sessions, `ttl_hours` expiration, and compacted history | `[threads]` (`in_memory`, `json_dir`, `postgres`, `azure_table`, `cosmos`) via `IAgentThreadStore` | Same `IAgentThreadStore` | `[threads]` (`in_memory`, `json_dir`, `postgres`, `azure_table`, `cosmos`) via `ThreadStore` |
| Shared & private memory (`memory`, `private_memory`) | KV stores, SHA-256 hash-chained logs, content-addressed artifacts, `pgvector` / Foundry embeddings + quarantine | `[memories.*]` (`json_kv`, `jsonl_hash_log`, `artifact_dir`, `foundry_embeddings`, `postgres_*`, `azure_blob`, `azure_table`, `cosmos_kv`) | Same `IMemoryStoreBackend` | Same `[memories.*]` backends via `MemoryBackendBase` |
| Durable actor reminders (`reminder` / `on reminder`) | Crash-safe one-shot & repeating actor reminders with `schedule_id` + `tick_seq` dedup | `[actors]` via `ReminderStoreFactory` (`in_memory`, `json_dir`, `postgres` `LISTEN/NOTIFY`, `azure_table`, `cosmos`) + `ReminderScheduler` | Native Orleans `IRemindable` (`UseAzureTableReminderService` / Postgres / etc.) | `[actors]` via `resolve_reminder_store` (`in_memory`, `json_dir`, `postgres` `LISTEN/NOTIFY`, `azure_table`, `cosmos`) + `ReminderScheduler` |
| Role task pauses & SLA timers | In-flight role tasks and SLA timeouts | In-process `IRoleTaskHandler` (or `InteractiveRoleTaskBroker` in `aorg viz`) | Durable Orleans `IRemindable` timers + grain state | Declarative `[checkpointer]` (`memory`, `sqlite`, `postgres`) persisting native LangGraph `interrupt()` |
| Agent sandboxes & workspaces (`[sandboxes]`) | Per-`(agent, thread_key)` isolated `/workspace` files, installed toolchains, snapshots, and migration leases | `[sandboxes]` (`local_dir`, `docker`, `k8s_agent_sandbox`, `aca_sandbox`, `daytona`, `e2b`) + leases in `[threads]` + optional archives in `[files]` | Same `AgentSandboxManager` (survives grain migration) | Same `[sandboxes]` backends via `AgentSandboxManager` + DeepAgents `AutoOrgSandboxBackend` |

See [Portable Agent Sandboxes](/sandboxes) for profile image baking, workspace-scoped toolchains, zero-secret egress credential injection, and Mission Control workspace inspection.

---

## Modular optional packages

Core runtimes (`AutoOrg.Runtime.Foundry` and `autoorg-langgraph`) stay lean with zero cloud DB SDK dependencies. Add only the persistence or telemetry package you need:

| Backend family | .NET 10 NuGet package | One-line registration | Python 3.12 extra |
| :--- | :--- | :--- | :--- |
| Azure Blob & Table Storage | `AutoOrg.Persistence.AzureStorage` | `AzureStoragePersistence.Register();` | `autoorg-langgraph[azure]` |
| Google Cloud Storage (`[files]`) | `AutoOrg.Persistence.Gcs` | `GcsPersistence.Register();` | `autoorg-core[gcs]` |
| Amazon S3 (`[files]`) | `AutoOrg.Persistence.S3` | `S3Persistence.Register();` | `autoorg-core[s3]` |
| PostgreSQL & `pgvector` | `AutoOrg.Persistence.Postgres` | `PostgresPersistence.Register();` | `autoorg-langgraph[postgres]` |
| Azure Cosmos DB | `AutoOrg.Persistence.Cosmos` | `CosmosPersistence.Register();` | `autoorg-langgraph[cosmos]` |
| LangGraph SQLite checkpointer | (built-in `json_dir` in MAF) | n/a | `autoorg-langgraph[sqlite]` |
| OpenTelemetry OTLP exporter | `AutoOrg.Telemetry.Otlp` | `AutoOrgOtlpTelemetry.StartFromBindings(...)` | `autoorg-langgraph[otel]` |

All string values in `bindings/aorg.<env>.toml` support `${ENV_VAR}` expansion so connection strings and keys never need to be committed to source control.

### Azure Storage authentication (Shared Key vs. Entra ID / Managed Identity)

Both .NET (`AutoOrg.Persistence.AzureStorage`) and Python (`autoorg-core` / `autoorg-langgraph[azure]`) support Shared Key / SAS via `connection_string` **and** passwordless Microsoft Entra ID / Managed Identity authentication (`DefaultAzureCredential`) for Storage Accounts with `allowSharedKeyAccess = false`:

- **Table Storage** (`[actors]`, `[threads]`, `[memories.*]` with `backend = "azure_table"`, plus its reminder and inbox stores): supply `connection_string`, **or** one of `table_endpoint`, `account_url`, or `account_name` (derives `https://<account_name>.table.core.windows.net`).
- **Blob Storage** (`[memories.*]` with `backend = "azure_blob"`, plus `[files]` with `backend = "azure_blob"` on .NET): supply `connection_string`, **or** one of `blob_endpoint`, `account_url`, or `account_name` (derives `https://<account_name>.blob.core.windows.net`).
- **User-assigned Managed Identity**: optionally set `managed_identity_client_id` (or `azure_managed_identity_client_id`) to pass `ManagedIdentityClientId` to `DefaultAzureCredential`; omit it for system-assigned Managed Identity, workload identity, or `AZURE_CLIENT_ID`.

```toml
[actors]
backend = "azure_table"
table_endpoint = "https://mystorageaccount.table.core.windows.net"
managed_identity_client_id = "${AZURE_CLIENT_ID}"

# .NET only (Python supports in_memory, local and optional s3 or gcs for [files])
[files]
backend = "azure_blob"
blob_endpoint = "https://mystorageaccount.blob.core.windows.net"
container = "autoorg-files"
```

---

## 1. Deterministic actor state and two-phase outbox (`[actors]`)

Every stateful actor runs inside the pure Sans-I/O kernel (`OrgStepKernel` in .NET, `PythonOrgStepKernel` in Python). Every turn executes in two phases so an actor never fires an irreversible side effect without first recording state:

1. **Phase 1 (Pre-commit).** Evaluate `require` guards, `stash_until`, System-1 `judge` calls, `readonly` tools, and `extern` helpers against a cloned draft state. If a guard fails or an exception occurs, the draft is discarded with zero side effects.
2. **Phase 2A (Durable commit).** Persist the committed actor fields, the envelope's `envelope_id` (for idempotent deduplication), any `stashed` envelopes, and the **pending post-commit outbox** (`InvokeIrreversibleToolOutbox`, `EmitMessageOutbox`, `RequestApprovalOutbox`, `AppendMemoryOutbox`) **before** executing side effects.
3. **Phase 2B (Delivery & acknowledgement).** Deliver the committed batch using its recorded identities and context, then acknowledge that batch only. Acknowledgement does not write actor state or remove another turn's work.

Each turn appends an immutable, identified batch to the actor's `pending_batches` in the same atomic write as the complete state. Later turns, stashed-input saves, and state upgrades preserve older undelivered batches. Batch creation time, correlation, emitted envelope IDs, and approval context do not change when newer state is saved. Unstashed envelopes are recorded for replay in the same commit that removes them from the stash.

.NET (both standalone MAF and MAF + Orleans) and Python apply the same payload validation to `stash_until` replays as to new messages. An invalid payload, such as an `Int` outside the signed 32-bit range, fails validation before the replay handler runs. A failed replay is not acknowledged as delivered.

Recovery is **at least once**, not exactly once. It reuses recorded envelope IDs and the kernel's existing tool `IdempotencyKey`; receiving actors deduplicate processed input IDs. An external tool without effective idempotency, ordinary memory appends, or a nonpersistent human approval handler can observe retries. Merely enqueueing work in process memory is not durable delivery.

Actor files and database payloads use the same versioned schema in both runtimes, including explicit set-field metadata, processed IDs, stashed envelopes, and pending batches. Unknown schema versions or effect kinds are errors, not empty state. This is an unreleased format: there are no legacy readers or automatic migrations.

For [committed effect contracts](/verification/model-checking#committed-effect-contracts), preserve `state.effect_ledger` (an optional array of strings) in the same atomic write as state and outbox. Missing means empty; never clear this history when acknowledging a delivery. Use one serialized writer per actor key. The embedded Python test graph requires that key as its `thread_id` and serial invocations on the same checkpoint history. Use `AutoOrgLangGraphEngine` with a durable actor store for production.

**Canonical actor instance keys.** Both runtimes format key values with one shared canonical key function (`OrgStepKernel.ResolveEntityKey` / `IngressLane.CanonicalKey` in .NET, `actor_instance_key` / `canonical_key` in Python; golden vectors in `tests/fixtures/ingress/lane-vectors.json`) across actor state stores, advisory locks, Orleans grain IDs, rendezvous routing, and ingress lanes: booleans serialize as `true`/`false` and floats use invariant .NET round-trip (`"R"`) form (`1.0` -> `1`, `1e20` -> `1E+20`). If an existing database holds pre-unification rows keyed by `True`/`False` or non-canonical float strings (for example `1.0`), update both `actor_key` and the embedded `payload_json.key` in `autoorg_actors` as well as `actor_key` in `autoorg_outbox_claims` and `autoorg_reminders` before upgrading; for `json_dir`, update the embedded `key` inside actor and reminder JSON files and regenerate their hash-qualified filenames using the store's path naming.

### Tool delivery order

In standalone MAF and LangGraph, each **stateful actor instance** delivers batches containing irreversible tool calls in commit order. The same rule applies during startup recovery, background retries and lease takeover. A worker claims a batch and checks the current persisted queue, since a scan may have omitted a leased or dead predecessor. Another turn can commit while the tool is running. Batches with no irreversible calls, including independent callbacks, do not wait behind a slow tool.

- A keyed actor orders calls separately for each key. A singleton orders all its calls under its own `__singleton__` key. Other actors and keys can proceed.
- A tool batch that is dead or waits for its next attempt holds its position. See [Failed deliveries](#failed-deliveries). Requeue a dead one to retry with the original operation IDs. If its call took effect after all, [confirm the call](/server/http-api#failed-outbox-deliveries) (.NET only): it counts as done, and the rest of the batch is delivered. Discarding a batch also permits later writes, but it drops the failed call and everything after it in the batch. Discard cannot undo a call already applied. An inbox skip alone leaves the committed batch intact. With automatic recovery disabled, run outbox recovery after operator intervention.
- Stateless workers can run in parallel even with `lane_release = "completed"`. They use transient batches. After a crash, a durable input may be retried from the beginning. Use a stateful actor and a persistent store for restartable tool delivery.

A Python store implementing `acknowledge(..., owner=...)` must return `True` only when it removes the pending batch under the owner's live lease. If ownership changes, return `False` and keep the successor's claim intact. LangGraph reports incomplete output when this check fails. During recovery, failed approval handlers count toward the retry limit while the worker still owns the batch.

A tool acknowledgement must mean that the destination applied the write or durably sequenced it. A service that queues requests for asynchronous processing can still reorder them. Use idempotency keys for ambiguous responses and versions for replaceable values.

On Orleans, a tool turn waiting for retry or dead-lettered holds back later tool turns on the same key. This includes turns whose tool already ran before a later effect failed. The hold survives restarts. Other turns can proceed unless they schedule or cancel a reminder whose name is waiting on an earlier operation.

Use `GET /v1/state/{actor}/{key}` to find `heldToolItemId`. [Requeue](/server/http-api#failed-deliveries-on-orleans) the held turn to resume in order, or explicitly release the hold to allow overtaking. A released turn stays dead and any later requeue joins the tail.

### Failed deliveries

When a delivery fails, the actor's state already says that the work was done. So a call that can still succeed is repeated for a long time before it needs a person:

```toml
[delivery]
failure_backoff_sec = [1, 300]  # the first and the longest wait between attempts; the wait doubles
failure_window_hours = 23       # how long after its first failure a delivery is repeated
failure_max_attempts = 8        # the limit for failures that don't look temporary
```

| Failure | What happens |
| :--- | :--- |
| Lost or refused connection, timeout, HTTP `408`, `425`, `429` or `5xx`, a transient database or storage error, a saturated connection pool | Repeated until `failure_window_hours` is over |
| HTTP `401`, `403`, `404`, `407`, `409`, `423` or a redirect, a CLI tool's exit code, an error that an MCP server returns, any other exception | At most `failure_max_attempts`, about 2 minutes with the default waits. Temporary failures in between don't count |
| An agent's turn whose model call failed | The same, because every attempt can cost tokens. Then the agent escalates. A turn that already had a side effect is never repeated |
| Any other HTTP `4xx`, such as `400` or `422`, `501`, `505`, a target that doesn't exist, a denied memory write, an exceeded tool budget | Not repeated |

After the last attempt the batch is **dead-lettered**. A tool adapter of your own decides by what it throws:

- **.NET:** an `HttpRequestException` with a status code, a `TimeoutException`, or any exception that implements `ITemporaryFailure`. For an SDK's own exceptions, register a check with `DeliveryFailures.RecognizeTemporary`.
- **Python:** a `ConnectionError`, a `TimeoutError`, an exception with an HTTP status (`status_code`, `code` or `response.status_code`), or `autoorg_core.outbox_retry.TemporaryFailure`. The connection errors of `httpx`, `openai`, `botocore`, `psycopg` and the Azure SDK are recognized too.

The count and the window belong to one effect. When it gets through and a later effect of the batch fails, they start again. The time of the next attempt is stored with the batch, so a restart or another replica doesn't try earlier. The recovery sweep makes the attempts, so on a server they can start about 2 seconds late. `aorg-server` always runs the sweep. `OrgHttpIngressHost` in .NET and `OrgHttpIngressServer` in Python run it with their durable inbox, which is on by default. **If you set `[ingress] inbox = "off"`, your `[actors]` store is a plugin without an inbox store, or you host the engine yourself, nothing is tried again until you call `RecoverStaleDistributedOutboxesAsync` (`recover_stale_distributed_outboxes` in Python)**, for example every 2 seconds. [Orleans grains](#failed-deliveries-on-orleans) need no sweep. A busy receiver isn't a failure: it uses `retry_backoff_ms` and no attempts.

Meanwhile, later tool calls of the same actor instance wait. To see what is waiting, and to retry now or stop, use the [outbox endpoints](/server/http-api#failed-outbox-deliveries). The server also logs a warning after the 5th failed attempt, about 15 seconds in, and then about every hour, with an `OUTBOX_BATCH_RETRYING` flight event. The first warning also counts in the `aorg.delivery.batch_late` metric, and the desktop app notifies the owner, who can [retry or stop it](/ai-apps/approvals#when-work-keeps-failing) there.

**Idempotency keys expire.** Many services remember a key for 24 hours. If the first attempt took effect but its answer was lost, a repeat after that can pay twice. This is why the default window is 23 hours.

- If one of your tools forgets keys sooner, make the window shorter than that. The window applies to all tools of the organization.
- If the host was down when the window ended, the call isn't sent again. The batch is dead-lettered with that reason.
- A requeue keeps the time of the first failure. Within the window it works at once. After it, requeueing a call that can have taken effect needs `?confirm=true`. Check with the service first. Confirming starts a new window.
- If the process crashed during the very first attempt, no failure was recorded, so recovery sends the call again whatever its age. After a host was down for longer than a tool remembers its keys, check that tool's last calls before you start the host.

In .NET, give the calls of a custom tool a timeout. A sweep doesn't wait for a call that hangs, so other actors are still retried. But the call blocks its own actor instance until it returns or the host restarts, and one engine retries at most 8 actor instances at once.

#### Reconciling a lost tool response in LangGraph

If a payment times out, look it up at the provider using its idempotency key. Pass the version you reviewed from `engine.list_dead_outbox_batches()`. A changed version means you must inspect the new failure before deciding.

- If the provider verifies success and `canConfirmCall` is true, use `engine.confirm_dead_outbox_call(batch_id, version=version, decided_by="reviewer")` or admin `POST /outbox/dead/{batchId}/confirm-call?version=...`. The next recovery delivers the remaining effects without repeating the payment.
- If repeating is safe, `engine.requeue_dead_outbox_batch(batch_id, confirmed=True, version=version)` authorizes a retry with the same key and a new retry window.
- If the result is uncertain, leave it parked. Discarding with `engine.discard_dead_outbox_batch(batch_id, version=version, decided_by="reviewer")` drops the remaining work too.

#### Migrating an appliance to Orleans

Call `OrleansActorSettings.ValidateDeployment(bundle.Spec, config, watch, roleTaskMode)` with the resolved settings during deployment validation. Appliance startup runs the same check before creating brokers. Portable runtime certification does not cover grain placement, queues, reminders or migration. Exercise the Orleans provider profile on the intended storage backend.

1. Inventory actor keys, outstanding approvals, timers and pending deliveries. Quiesce writers, reconcile or drain work and back up the source. Configure durable grain storage named `AutoOrgStore` and durable reminders. Grain records include Orleans-specific outbox and activation state. Never copy portable actor-v1 files into the provider. For an existing deployment, rehearse a domain-specific import or replay into an isolated cluster with external effects disabled. Verify state and duplicate protection before switching traffic.
2. A timer lives only for the activation. Durable reminders survive reactivation and require both `after` and any `every` to be at least one minute. Use `reminder wake after 1m` if the business deadline permits it. Keep an embedded host for durable sub-minute schedules. Reconcile old short reminder items before upgrading.
3. Remove `max_waiters_per_key` from both `[ingress]` and `[delivery]`. Orleans owns its queue. Use `[ingress] max_inflight` for host admission or delivery target concurrency limits. Keep an embedded host if exact per-key shedding is essential.
4. Choose `--role-tasks deferred` for assignments. List pending decisions at `GET /v1/role-tasks/pending` and respond at `POST /v1/role-tasks/{taskId}/respond`. Webhook mode requires a different host for these assignments. Replace `--watch` with a rolling deployment of compatible silos or plan explicit `OrgActorGrain.MigrateStateAsync` calls for existing grains.
5. For a warning naming `Desk` and key `A`, inspect `GET /v1/state/Desk/A`. Match the item ID in `pendingOutbox` or `deadOutbox` and check the external result before authorizing another attempt. A later turn may already have delivered other work.

#### Failed deliveries on Orleans

Grains use the same settings, kinds of failures, window and warnings. These things differ:

- Each effect is an outbox item of its own, with its own count and window. If it can't be delivered, the rest of its turn is dead-lettered with it.
- While an item waits, the rest of its turn waits, and so do later turns with a tool call if its turn has one. Other turns are delivered, so their effects can overtake it.
- A grain wakes itself with a timer for its next attempt. If it was deactivated or its silo stopped, the durable `aorg-outbox` reminder activates it again, on any silo, within about a minute. The time of the next attempt is stored, so moving doesn't make it earlier.
- There is no list of all failed items. Alert on `aorg.delivery.batch_late` and `aorg.delivery.batch_dead_lettered`. The warning in the log and the `OUTBOX_BATCH_RETRYING` flight event name the actor and the key. Then use the [routes of that actor](/server/http-api#failed-deliveries-on-orleans).

#### Maintaining delivery leases

MAF's `OutboxDeliveryLeases` and LangGraph's `autoorg.outbox_leases.OutboxDeliveryLeases` own the claim, queue recheck, renewal, cursor, failure, acknowledgement and release operations. In both runtimes `ActorTurnRunner` executes actor turns, `OutboxDispatcher` invokes adapters, and `BatchDelivery` decides when to checkpoint, defer, retry or acknowledge a batch. A parked approval keeps its operation identity across recovery. MAF waits on an asynchronous handler. LangGraph parks the graph thread at an interrupt and keeps the batch leased until resume, takeover or shutdown. The checkpoint of a parked thread holds its queued deliveries as plain data and never a lease, so a resumed thread must claim its batches again.

A shared store must fence each mutation against the live owner in the same transaction or conditional write. In .NET, `IActorStateStore` requires every claim, checkpoint, acknowledgement and failure method, so a store that leaves one out does not compile. In Python, implement `_write_claimed_batch` for distributed claims. Its local fallback assumes one process controls delivery. `load_stale_pending_outboxes` must return only what `autoorg_core.outbox_retry.recoverable` would, so that nothing is tried before its next attempt. Run the lease takeover, stale snapshot and duplicate approval tests before changing the lifecycle.

### Standalone MAF (`.NET 10`)

Enable file-backed atomic actor persistence in `bindings/aorg.<env>.toml`:

```toml
[actors]
backend = "json_dir"
path = "../data/actors"
```

`JsonDirActorStateStore` uses hash-qualified actor directories and key filenames, so names such as `a/b` and `a_b` remain distinct. It replaces each actor document atomically through a temporary file in the same directory. File stores require a single writer process; atomic replacement is not distributed turn coordination. On startup, `OrgFabricEngine` hydrates persisted actor states. Call `RecoverPendingOutboxesAsync()` right after construction to deliver batches interrupted by a prior crash:

```csharp
await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, foundry, tools, roleTaskHandler);
int recovered = await engine.RecoverPendingOutboxesAsync();
```

Companion packages supply PostgreSQL, Azure Table, and Cosmos actor stores; register the selected package as shown above. A custom store for another service must atomically commit state plus a new batch, preserve existing batches on state-only writes, and acknowledge only the specified batch without rewriting state. See [Writing an actor store](/sdk/dotnet-extensibility#writing-an-actor-store) for the members you must implement.

### MAF + Microsoft Orleans (`.NET 10`)

When you need multi-node scale, single-writer cluster guarantees, and durable human SLA timers, host deterministic actors on `AutoOrg.Runtime.Orleans`.

`OrgActorGrain` is a single generic grain keyed by `"{ActorName}::{EntityKey}"`. It persists `OrleansActorRecord` (`FieldsJson`, `ProcessedEnvelopeIds`, `StashedEnvelopes`, `PendingOutbox`) via `[PersistentState("orgActor", "AutoOrgStore")]`:

```csharp
siloBuilder
    .AddAzureTableGrainStorage("AutoOrgStore", opts => { /* or Cosmos / Postgres / ADO.NET */ })
    .UseAzureTableReminderService(opts => { /* durable SLA timeouts */ });
```

`WriteStateAsync()` moves released stashed envelopes into `PendingOutbox` in the same write that removes them from the stash. The grain replays them after the releasing turn's effects. If an effect exhausts its retries or can't succeed, such as an `append` that the bundle no longer allows, the remaining effects and replays from that turn go to `DeadOutbox` with it. Effects of other turns are still delivered. `RequeueDeadOutboxAsync(itemId)` queues the failed effect and the rest of its turn again, in order and with their idempotency keys. After the retry window it needs `confirmed: true` if a tool call can have taken effect. Effects delivered before the failure don't run twice. Each replay retains its original input and correlation. If a condition is still false, the grain restores the envelope to the stash and removes its pending replay in one write.

Ingress handoffs, reminders, and recovery share one outbox drain per grain. A slow delivery does not prevent another turn from committing. Explicit `escalate` actions produce the same `ESCALATED` event as standalone MAF, and the grain persists the escalation with its outbox acknowledgement.

An interleaving grain timer flushes the outbox asynchronously so actor emit cycles (`A→A` and `A→B→A`) do not block the grain turn. `OnActivateAsync` resumes pending work, and a durable `aorg-outbox` reminder wakes idle grains. Ephemeral timers do not survive deactivation; scheduling the same timer again creates a new schedule ID so its first tick is not mistaken for a duplicate. A grain starts and cancels timers when the turn commits, not through the outbox, so a dead-lettered effect doesn't stop a timer that its turn started.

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

On .NET, a password that contains `;`, `=`, quotes, or spaces must not be interpolated into `connection_string`. Set `host`, `port`, `database`, `username`, and `password` (or `password_file`) instead. The server builds the Npgsql string with `NpgsqlConnectionStringBuilder`. The same keys work on `[actors]`, `[threads]`, `[memories.*]` postgres backends, and reminder stores. When those keys are omitted and `connection_string` is also omitted, the server fills them from `AORG_PG_HOST`, `AORG_PG_PORT`, `AORG_PG_DATABASE`, `AORG_PG_USER`, `AORG_PG_PASSWORD` (then the `PG_*` names). `ssl_mode` sets Npgsql's `SSL Mode` (`Require` encrypts without verifying the server certificate; `VerifyFull` checks the CA and hostname). `trust_server_certificate = true` with no `ssl_mode` selects `Require`. `trust_server_certificate = false` with no `ssl_mode` selects `VerifyFull`. Npgsql 9 ignores the old `Trust Server Certificate` keyword.

`password_file` (or `AORG_PG_PASSWORD_FILE` / `PG_PASSWORD_FILE`) is re-read for every new physical connection. The file is either the raw password or a JSON object with a `password` string (the RDS / Secrets Manager shape). `password_refresh_sec` (default 60, minimum 1) is how long Npgsql keeps the last password before reading the file again. A rotated password therefore applies to new connections without a process restart. Connections that are already open, including a Postgres `LISTEN` socket, keep their login until that session ends and reconnects. A password injected only as an environment variable is fixed for the life of the process; point `password_file` at a file that a secret mount refreshes. When the file is set, it replaces any password embedded in `connection_string`.

To bound per-process database connections and shed load cleanly under saturation, `[actors]` (and any Postgres binding) supports:

- `max_pool_size` (or `AORG_PG_MAX_POOL_SIZE` / `PG_MAX_POOL_SIZE`, default `24`, or an explicit `Maximum Pool Size` in `connection_string`): hard cap on physical connections in the shared `NpgsqlDataSource` (including long-lived `LISTEN` sockets). Advisory locks are capped at `max(1, (max_pool_size - 2) / 2)` so queries and inbox admits retain headroom alongside listeners.
- `pool_timeout_sec` (or `AORG_PG_POOL_TIMEOUT_SEC` / `PG_POOL_TIMEOUT_SEC`, default `5`, or an explicit `Timeout` in `connection_string`): seconds a caller waits for a pool slot before failing transiently.
- `max_pool_waiters` (or `AORG_PG_MAX_POOL_WAITERS` / `PG_MAX_POOL_WAITERS`, default `max(16, 2 * max_pool_size)`; `0` disables the cap): maximum callers concurrently queued to open a connection before new callers shed immediately with `PostgresPoolSaturatedException` (mapped to HTTP `503 store_unavailable` + `Retry-After`).

On startup, `AutoOrgLangGraphEngine` reloads all saved actor states and dedup sets. Call `recover_pending_outboxes()` to replay any interrupted outbox items, and use a context manager (`with AutoOrgLangGraphEngine.from_files(...) as engine:`) so checkpointer and OTLP connections flush cleanly on exit:

```python
with AutoOrgLangGraphEngine.from_files(
    bundle_path="company.orgir.json",
    bindings_path="bindings/aorg.prod.toml",
    tools=tools,
) as engine:
    engine.recover_pending_outboxes()
```

    LangGraph recovery routes pending approval requests through the human gate before dispatching queued acknowledgements. A batch remains pending while any of its approval decisions are outstanding, including batches containing multiple requests.

For thread expiration, add `ttl_hours = 24` under `[threads]` in both `.NET` and `Python`. For OTLP tracing and `aorg replay`, see [OpenTelemetry and deterministic replay](/observability).

### Multi-node distributed locking and `SIGKILL` outbox recovery

When multiple pods share a `postgres` actor store (`.NET` or `Python`):

**Session fencing.** Actor turns write state and pending batches on the PostgreSQL session that owns the lock. Agent turns likewise use their thread lock session for history and processed IDs. If that session dies, the old turn cannot reconnect to write over a successor. This does not undo external effects or resolve an ambiguous commit if the response was lost. Use direct connections or session pooling, never transaction pooling or Npgsql multiplexing. Upgrade all writers for this guarantee.

For custom callers, use `IActorStateStore.OpenTurnAsync` / `IAgentThreadStore.OpenTurnAsync` and write through the returned turn in .NET. In Python, use the same store inside `with store.acquire_distributed_lock(name, key):` in the same execution context. Standalone store writes are not fenced. Compare `aorg.db.lock_wait` and `aorg.db.lock_hold` by `lock.kind` (`actor` or `thread`) with `aorg.db.pool_wait` to distinguish long turns from connection pressure.

**Distributed upgrades.** Both runtimes persist the org version as `state.actor_version` in distributed actor records, separate from the wire format's `schema_version`. Use a distinct version for each migration and upgrade in place before serving the new version. Under the actor lock, a replica that finds the target version refreshes its cache without applying the migration again. Legacy records without a marker use the source version. A turn with a different version from the persisted record fails instead of overwriting it. No database DDL is required.

**Thread recovery.** PostgreSQL commits conversation history, processed envelope IDs and the messages the agent emitted for them in one short transaction after the model returns, before those messages are delivered. If either write fails, both roll back. A redelivered envelope then sends the saved messages instead of running the model again. Other stores write the conversation first and the processed list second. The conversation also carries its last envelope and what the agent emitted for it, so a crash between the two writes loses nothing. The Azure Table stores of both runtimes split a conversation or processed list over several properties, up to the 1 MiB entity limit. External tool calls and model requests are outside this transaction and may still repeat on retry.

1. **Distributed lock and fresh load.** `PostgresActorStateStore` sets `IsDistributed = true` (`is_distributed = True`), acquires a session-level `pg_advisory_lock(hashtext('autoorg:actor:' || actor || ':' || key))` per turn, and reloads the latest row via `LoadOneAsync` / `load_one` so pod-local caches never serve stale state after a scale event.
2. **Batch-specific post-delivery acknowledgement.** Commit appends the batch while preserving older pending work. Delivery happens outside the source actor lock, allowing a remote A → B → A callback. Acknowledgement removes only the delivered batch from the current record, preserving newer state and other batches. Deterministic message identities include the originating input ID and effect ordinal, so two identical emits are distinct while replay remains stable.
3. **Periodic stale-batch reaper.** If a pod is killed after commit and before delivery finishes, surviving pods can recover its pending batches. Eligibility uses each batch's original creation time, not the actor row's last update; fresh turns cannot hide old work. Run the existing recovery API from a background loop:

```csharp
// .NET 10 background reaper on every cluster pod
await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.FromSeconds(3), stoppingToken);
```

```python
# Python 3.12 background reaper on every cluster pod
engine.recover_stale_distributed_outboxes(min_age_seconds=3.0)
```

Scans are discovery; delivery is leased per batch. Before flushing, a deliverer claims the batch with an owner and expiry, renews the claim while delivery runs, and drops it on acknowledgement, and the reaper skips batches under a live claim. `postgres` stores claims in `autoorg_outbox_claims`. `cosmos` and `azure_table` store a claim item/entity beside the actor record (same partition) and only create or replace it with an ETag condition, so two pods racing for a batch cannot both win; expiry uses each pod's clock, so keep pod clocks synchronized well within the 30-second lease. `in_memory` and `json_dir` lease within one process. Downstream idempotency still matters when a lease expires mid-delivery.

### Value types across JSON

JSON cannot distinguish `2.0` from `2` or a set from a list, so both runtimes decode by declaration, not token shape. Persisted actor state is restored to the actor's declared state-field types on load; message payloads (ingress, outbox emits, stash/replay envelopes, recovered batches) are restored to the message's declared field types when delivered to an actor; persisted irreversible-tool arguments are restored to the op's parameter types before the call. `Float` values become floating point even when written without a fraction, `Int` values stay integers, and `Set<T>` values become sets whose members compare the way the kernel's `in`, `+=`, `subset_of`, and `==` expect. Payload fields a message does not declare are passed through unchanged.

### Backend guarantees and limits

| Actor backend | Survives process restart | Whole-turn coordination | Recovery scope |
| :--- | :---: | :--- | :--- |
| `in_memory` | No | Process-local | Process lifetime only |
| `json_dir` | Yes, on retained storage | Single writer process | Startup pending batches |
| `sqlite` (Python only) | Yes, on retained storage | Single writer deployment | Startup pending batches |
| `postgres` | Yes | Distributed advisory actor locks | Startup and per-batch stale recovery |
| `azure_table` | Yes | .NET: single writer deployment. Python: renewable ETag lease lock per actor key | Startup pending batches |
| `cosmos` | Yes | .NET: single writer deployment. Python: renewable `_etag` lease lock per actor key | Startup pending batches |

Table/Cosmos conditional record mutations protect batch append/acknowledgement races; on their own they do **not** make concurrent actor execution across pods safe. The Python Table/Cosmos stores add a lease lock document per actor key (30 s lease, renewed while the turn runs) so replicas serialize turns; .NET deployments still need a single writer. Python warns when a plugin actor store has no distributed lock. Check the concrete store's capabilities rather than inferring coordination from shared storage.

Pending batches remain inside the actor document. Azure Table property/entity limits, Cosmos item limits, and local/database capacity therefore bound backlog. Oversize writes fail rather than truncating pending work or splitting an atomic commit across objects. Mounted-volume and database durability still depend on the chosen filesystem/service configuration.

### Capacity of a long-lived actor key

Each stateful actor keeps its processed envelope IDs for its entire lifetime.
Expiring inbox receipts leaves that history intact. Even with an empty outbox,
one busy key can outgrow a backend's record limit.

Run `python scripts/benchmark_actor_history.py` from the repository root with
Python 3.12. For each size the script seeds a single counter with one fewer
processed ID, times one more commit, then reopens the store and loads the
record. It checks that every ID survived. The release verification summary
records median times over five trials for `json_dir` and `sqlite`. It also shows
how many bytes the stored payload gained or lost relative to the table below
at commit `2ec2a44e`. The measurement uses the JSON file size or the byte
length of SQLite's stored JSON, excluding database pages and indexes. Compare
runs on similar hardware and storage. Reopening a store here uses the OS
cache and excludes interpreter startup and actor execution.

| Unique 32-character IDs | Complete JSON record in either Python store (UTF-8 bytes) |
| ---: | ---: |
| 1,000 | 36,177 |
| 10,000 | 360,178 |
| 100,000 | 3,600,179 |

These sizes include one integer field, the actor name, key and record metadata.
Budget additional space for real fields, longer IDs, pending batches and provider
encoding. For example, the Python Azure Table actor store writes one UTF-16
string property with a 64 KiB limit. Even the 1,000-ID example would require
72,354 bytes there. The 100,000-ID example already exceeds the Cosmos DB
2 MiB item limit before wrapping the JSON in a document. Measure the largest
expected key on the target store before deployment. Dropping old IDs can
repeat side effects on delayed redelivery.

### Durable actor reminders (`IReminderStore` & `ReminderScheduler`)

Actor reminders (`reminder` / `cancel reminder` / `on reminder`) automatically follow the `[actors]` backend via `ReminderStoreFactory` (`.NET`) and `resolve_reminder_store` (`Python`), requiring no separate reminder daemon. Ephemeral timers (`timer`) stay in-process inside a single min-heap `ActorTimerScheduler` (`TimeProvider` in `.NET`, `heapq` + `Condition` in `Python`). See [SLA Reminder Desk](/sla-reminder-desk) for a runnable restart-recovery example.

`ReminderScheduler` avoids busy-polling: it calls `PeekNextDueAsync()` to sleep until the exact next due timestamp, and wakes immediately when `StartWakeupListenerAsync()` delivers a push wakeup (or after `SafetyReconcileInterval` for stores without server-side push). Multi-org `aorg-server --mode api` isolates each tenant's reminders via `NamespacedReminderStore` (`{orgId}::` prefix).

In both .NET (`IReminderStore.ClaimDueAsync` / `CompleteAsync`) and Python (`claim_due()` / `complete(tick)`), claiming leases a due reminder (default 60 s) by pushing its due timestamp forward instead of consuming it; completion deletes a one-shot reminder or advances a repeating one only after dispatch succeeds, fenced on `(schedule_id, tick_seq - 1)`. A crash or failed dispatch before completion leaves the row leased until expiry and redelivers it with the same `tick_seq`, so the actor still deduplicates it.

| Reminder backend | Claim concurrency | Wakeup mechanism | Optional `[actors]` config keys |
| :--- | :--- | :--- | :--- |
| `in_memory` | Process-local lock | Immediate in-process callback | — |
| `json_dir` | Single-writer atomic SHA-256-suffixed files under `<path>/_reminders/` | Immediate in-process callback | `path` |
| `postgres` | `FOR UPDATE SKIP LOCKED` + `pg_advisory_xact_lock` cold-boot DDL | Shared `LISTEN/NOTIFY autoorg_reminder_changed` fan-out | `connection_string` |
| `azure_table` | ETag-conditional lease and completion + OData `NextDueEpochMs le <ms>L` | Exact-deadline sleep + safety reconcile | `connection_string` or `table_endpoint` / `account_url` / `account_name` (+ optional `managed_identity_client_id`), `reminders_table` (default `AutoOrgReminders`) |
| `cosmos` | `_etag`-conditional lease and completion + `nextDueEpochMs` query | Exact-deadline sleep + safety reconcile | `connection_string` or `endpoint` (+ optional `managed_identity_client_id`), `database`, `reminders_container` (default `autoorg-reminders`) |

**Cosmos DB Entra ID / Managed Identity.** Both .NET (`AutoOrg.Persistence.Cosmos`) and Python (`autoorg-core[cosmos]` / `autoorg-langgraph[cosmos]`) support key-based `connection_string` as well as Microsoft Entra ID (`DefaultAzureCredential`) via `endpoint` (and optional `managed_identity_client_id` for user-assigned managed identities) across `[actors]`, `[threads]`, `[memories.*]` (`cosmos_kv`), reminders, and inbox:

```toml
[actors]
backend = "cosmos"
endpoint = "https://<account>.documents.azure.com:443/"
# managed_identity_client_id = "${AZURE_CLIENT_ID}"   # optional, for user-assigned MI
database = "autoorg"
```

When authenticating via `endpoint` against accounts with `disableLocalAuth: true`, pre-provision the database and containers (partition key `/pk`; enable TTL with `defaultTtl = -1` on the threads container) via ARM/Bicep/Terraform and assign the identity `Cosmos DB Built-in Data Contributor` (`00000000-0000-0000-0000-000000000002`); the backend binds directly to the containers without invoking control-plane `CreateDatabaseIfNotExists` / `CreateContainerIfNotExists`.

### Durable ingress inbox (`IInboxStore`)

With the durable ingress inbox on (the default; see [Durable ingress inbox](/server/http-api#durable-ingress-inbox-ingress-inbox)) admitted external envelopes are stored before any actor runs. The store follows `[actors]` through `InboxStoreFactory` (.NET) and `create_inbox_store` (Python), like reminders. The contract is receiver-centric: entries are keyed by `(scope, envelopeId)` and ordered in *lanes* keyed by the receiver's serialization key, so a later internal mailbox can reuse it; ingress is its first producer. Every backend is lease-then-complete: a claim never deletes an entry, every transition after a claim is fenced on the lane's `(owner, epoch)`, and only the lane head can be claimed.

| Inbox backend | Admission and claim | FIFO | Wakeup | Durability |
| :--- | :--- | :--- | :--- | :--- |
| `in_memory` | One process lock | Strict | In-process callback | Process lifetime |
| `json_dir` | One process lock; one atomically written file per entry, lane, output, and scope secret under `<path>/_inbox/` (the same file layout in both runtimes); lanes are rebuilt from entries on startup | Strict | In-process callback | Durable, single writer (like `json_dir` actors) |
| `sqlite` (Python) | One process lock; each operation's writes commit in one SQLite transaction in the `[actors]` database (`autoorg_inbox_*` tables); the index is rebuilt from the tables on startup | Strict | In-process callback | Durable, single writer |
| `postgres` | Lane row `FOR UPDATE` on admit (exact lane depth); claim `FOR UPDATE SKIP LOCKED` over ready lanes; scope depth is a count cached for 1 s (soft) | Strict | `LISTEN/NOTIFY autoorg_inbox_ready` + 1 s reconcile | Durable, multi-writer |
| Orleans grains (`--cluster orleans`, .NET) | Receipt grain per envelope (dedup by body hash), lane grain per lane (exact depth; its single activation is the lane lease and drains its own head), soft scope depth from a stats grain | Strict | Lane self-drain + durable reminder | The `AutoOrgStore` grain storage provider |
| `azure_table`, `cosmos` | Shard partition per scope and lane group: lane document, slots, and entries change in one ETag-conditional batch (entity group transaction / transactional batch), so lane depth is exact; scope depth is the sum of lane depths, cached for 1 s (soft) | Strict | In-process callback + 1 s claim poll over the shards' ready lanes | Durable, multi-writer |

Plugin `[actors]` backends get an inbox through `InboxStoreFactory.Register` / `register_inbox_store`. Without one, `inbox = "auto"` logs a warning and keeps the synchronous path, and `inbox = "on"` fails at startup.

In `--mode api` every mounted org shares one store per `[actors]` backend, and `NamespacedInboxStore` pins each org's operations to the scope `orgId`. Deleting an org calls `DeleteScopeAsync`, which removes the scope's entries, lanes, outputs, and receipt secret at once.

**Entry format** `autoorg.ingress.v1` (fixture `tests/fixtures/persistence/ingress-v1.json`): `scope`, `envelope { envelopeId, correlationId, sender, target, msgType, payload, rootEnvelopeId? }`, `lane { key, seq }`, `admission { admittedAtUtc, ingressPod, bodySha256, lawSha256, contractSha256, generation, traceparent, authenticated, responseMode }`, `receiptIdSha256`, `status` (`queued`, `leased`, `handed_off`, `completed`, `failed`, `dead`, `cancelled`), `attempts`, `nextAttemptAtUtc`, `outcome`, `lastError`, `executedPod`, `outputsComplete`, `handedOffAtUtc`, `completedAtUtc`, `expiresAtUtc`. Timestamps are UTC with millisecond precision (`2026-12-14T10:00:00.123Z`). Payload numbers keep their type: integers stay integers, floating-point values always carry a fraction or exponent. An unknown `schema` is an error. Persisted actor envelopes (`stashed_envelopes` and `pending_batches` in `actor-v1.json`) carry an optional `root_envelope_id` field (omitted when null for backwards compatibility) so cross-pod and reaper-recovered outputs retain exact request lineage.

**PostgreSQL schema** (created with `IF NOT EXISTS` at startup; the table prefix is `autoorg_inbox_`). Both runtimes use the same tables and the same claim and fencing statements, so .NET and Python replicas can admit and dispatch entries in one shared inbox:

```sql
autoorg_inbox_entries (scope, envelope_id PK, lane_key, lane_seq, target, correlation_id, receipt_sha256, body_sha256,
                       status, attempts, next_attempt_at, entry_json JSONB, admitted_at, handed_off_at, completed_at, expires_at;
                       UNIQUE (scope, lane_key, lane_seq), UNIQUE (scope, receipt_sha256))
autoorg_inbox_lanes   (scope, lane_key PK, head_seq, tail_seq, ready_at, blocked, claimed_by, claimed_until, epoch)
autoorg_inbox_outputs (scope, envelope_id PK, correlation_id, output_json JSONB, emitted_at, root_envelope_id NULL)
-- only with orderedOutputs, which also adds seq, msg_type and size to autoorg_inbox_outputs
autoorg_inbox_feeds   (scope PK, last_seq, purged)
autoorg_inbox_scopes  (scope PK, secret BYTEA, retired BOOLEAN DEFAULT FALSE)
```

Both runtimes create the current PostgreSQL schema directly. Use a fresh schema for older preview databases; startup does not upgrade existing tables. The one exception is the ordered feed below, whose columns are added to an existing table.

`entry_json` is the full canonical document; the other entry columns mirror it for queries. An output's `root_envelope_id` (also `rootEnvelopeId` in `output_json` and in every store's output record) is the inbox entry whose cascade emitted it; receipts return only their own entry's outputs. It is indexed by `autoorg_inbox_outputs_root (scope, root_envelope_id)`. For a `handed_off` entry, `nextAttemptAtUtc` (`next_attempt_at`) is the lease deadline of the worker draining its cascade, renewed every `lease_sec / 3`. `ready_at` is null when a lane is empty or blocked, so claiming is an index scan over ready lanes. `autoorg_inbox_lanes_depth (scope, (tail_seq - head_seq + 1) DESC, lane_key)` serves the deepest-lanes query of `GET /v1/inbox/stats`.

**Azure Table and Cosmos DB inbox layout.** `DocumentInboxStore` (.NET `AutoOrg.Runtime`, Python `autoorg_core.inbox_documents`) runs the inbox on any partitioned store with ETag-conditional single-partition batches; `AzureTableInboxDocumentStore` and `CosmosInboxDocumentStore` are its adapters. Both runtimes write the same documents, so .NET and Python replicas share one inbox (`scripts/verify_inbox_interop.py --backend azure_table|cosmos`). Storage: one Azure Table (`inbox_table`, default `AutoOrgInbox`) or one Cosmos container (`inbox_container`, default `autoorg-inbox`, partition key `/pk`), both under the `[actors]` connection. A document is a flat set of `string` / `Int64` / `bool` fields: Table properties (strings over 30,000 UTF-16 code units continue in `{field}__1`, `{field}__2`, …, never split inside a surrogate pair) or Cosmos item fields beside `id` and `pk`. Stored JSON (`json`, payload chunks) escapes only what JSON requires (`UnsafeRelaxedJsonEscaping` in .NET, the same bytes in Python), so CJK and HTML-heavy text is not inflated by `\uXXXX` escapes.

`H(x)` is the first 32 hex characters of SHA-256 over UTF-8 `x`; `S = H(scope)`.

| Partition key | Document id | Fields | Purpose |
| :--- | :--- | :--- | :--- |
| `S\|s00` … `S\|s15` (shard = first hex digit of SHA-256(laneKey)) | `l:H(laneKey)` | `kind="lane", scope, laneKey, head, tail, epoch, blocked, claimedBy, claimedUntilMs, readyAtMs, headId` | Lane record; deleted once empty, unblocked, and unclaimed. `readyAtMs > 0` marks a claimable head, so each shard's lane documents are its ready index |
| same shard | `q:H(laneKey):{(2^63-1) - seq, 19 digits}` | `kind="slot", scope, laneKey, seq, envelopeId, open` | One per retained entry, sorted by descending `seq`: the first slot is the lane's highest sequence (used when a deleted lane is recreated), and the next head is the lowest open slot after the current one |
| same shard | `e:H(envelopeId)` | `kind="entry", scope, envelopeId, laneKey, laneSeq, correlationId, target, status, receiptSha256, bodySha256, admittedAtMs, handedOffAtMs, expiresAtMs, payloadHash, payloadChunks, json` | `json` is the canonical `autoorg.ingress.v1` document; the other fields mirror it for queries. When the payload's JSON exceeds 32,768 UTF-16 code units, `json` carries an empty `envelope.payload`, `payloadHash = H(payload JSON)` and `payloadChunks = n` name its chunks, and readers reassemble and verify it; otherwise `payloadHash = ""`, `payloadChunks = 0` |
| `S\|p\|H(envelopeId)` | `p:{payloadHash}:{index, 4 digits}` | `kind="payload", scope, envelopeId, payloadHash, index, createdAtMs, data` | Out-of-line payload: the payload JSON in pieces of at most 131,072 UTF-16 code units (256 KiB in a Table entity, under 1 MB as Cosmos JSON), never split inside a surrogate pair. Content-addressed, so retries rewrite the same chunks |
| `S\|e\|H(envelopeId)` | `env` | `kind="env", scope, envelopeId, laneKey, bodySha256, receiptSha256, createdAtMs, owner` | Envelope-id dedup: created before the lane batch, so the same id with another body is a `409`. `owner` is a random token per admission call |
| `S\|r\|H(receiptSha256)` | `rcpt` | `kind="rcpt", scope, envelopeId, laneKey, receiptSha256, owner` | Receipt lookup |
| `S\|o\|H(correlationId)` | `o:H(envelopeId)` | `kind="output", scope, envelopeId, correlationId, emittedAtMs, payloadHash, payloadChunks, json` | Output log, created once per output envelope. `json` is the output document; a payload over 32,768 UTF-16 code units goes out of line exactly like an entry's (empty `payload` in `json`, chunks named by `payloadHash`/`payloadChunks`) |
| `S\|op\|H(envelopeId)` | `p:{payloadHash}:{index, 4 digits}` | `kind="payload", scope, envelopeId, correlationId, output=true, payloadHash, index, createdAtMs, data` | Out-of-line output payload, same chunking as an entry payload; written before its output document |
| `S\|k` | `secret` | `kind="secret", scope, secret` (base64) | Per-scope receipt secret |

- **Admission** reads the envelope document (an existing entry is a duplicate or conflict), checks exact lane depth and soft scope depth, upserts any payload chunks, reserves the envelope document under its own `owner` token (creating it, or taking over a same-body or stale reservation with an ETag-conditional replace), upserts the receipt document, then commits lane + entry + slot in one batch conditioned on the lane's ETag (or on its absence). The lane batch stays small whatever the payload size, so every body up to the 1 MiB ingress cap fits both stores. A lost race reruns from the start; a crash before the lane batch leaves only an envelope reservation, which the retried request completes (a different body gets `409` until the reservation is 5 minutes old). A capacity rejection (`429`/`503`) deletes only a reservation its own call still owns, ETag-conditionally and receipt first, so it never removes the index of a concurrent admission of the same envelope id.
- **Claims and transitions** are single-shard batches conditioned on the lane's and the entry's ETags: a claim bumps `epoch` and sets `claimedBy`/`claimedUntilMs`; hand-off, complete, fail, and dead advance `head` to the next open slot or delete the lane; retry sets `readyAtMs` to the next attempt. Every transition re-reads the lane and checks `(claimedBy, epoch, head)` first.
- **Wakeup** is an in-process callback plus a one-second poll (`SafetyReconcileInterval`) that queries the 16 shards for lanes with `0 < readyAtMs ≤ now` and an expired or absent claim, oldest first.
- **Retention.** `PurgeExpiredAsync` deletes terminal entries (and their slot, index, and payload documents) past `expiresAtMs` (the envelope and receipt documents only at the versions read before the entry was deleted, so a same-id readmission that took the reservation over in between keeps them), outputs (and their payload chunks) older than the retention, and payload chunks older than an hour that no stored entry or output references (left by an admission that lost a conflict or crashed); on Table this is a filtered table scan, on Cosmos an indexed cross-partition query. Org deletion (`DeleteScopeAsync`) deletes every document whose partition key starts with `S|`.
- Lane depth and stats need no cross-partition counters: depth is `tail - head + 1` on the lane document, and stats read the 16 shard partitions.

**Lane records are garbage-collected** in every store. The transition that empties a lane (head past tail, not leased, not blocked) deletes its record in the same atomic step, so free lanes (one per stateless-actor or plain-agent envelope) do not accumulate and dispatchers scan only live lanes. The next admission to that lane recreates it after the highest `lane_seq` its retained terminal entries still use, so `UNIQUE (scope, lane_key, lane_seq)`, FIFO order, and envelope-id dedup survive recreation; its lease epoch restarts, and fencing also checks the leased head sequence and envelope id. On Postgres an admission locks the lane row with `INSERT … ON CONFLICT DO NOTHING` then `SELECT … FOR UPDATE`, and retries when a concurrent transition deleted the row in between. `json_dir` deletes the lane file and rebuilds missing or stale lane files from the entries on startup. `GET /v1/inbox/stats` reports the live lane count as `lanes`.

**Retention.** Terminal entries keep their row until `expires_at`: `dedup_retention_hours` after completion (so client retries still dedupe), `dead_retention_hours` for dead entries. A dead entry that blocks its lane (`on_poison = "block_lane"`) is never purged automatically. Output-log rows are purged after `dedup_retention_hours`. Each dispatcher sweeps every 30 s; entries stuck in `handed_off` whose cascade worker's lease expired (it crashed mid-cascade) are completed with `outputsComplete = false`, and the stale-batch reaper delivers their batches. A live cascade renews that lease, so it is never swept however long it runs. Hosts without their own reaper (`OrgHttpIngressHost`, `aorg viz`, the Python ingress server and visualizer) let the inbox run startup outbox recovery and the reaper's 2 s / 3 s cadence; `aorg-server` and API mode run the reaper themselves.

**Ordered feed of outputs (.NET).** A store that announces the capability `ordered-outputs` can return every output of a scope after a number, in the order they were stored, whichever entry caused them (`ListOutputsAfterAsync(scope, after, limit, msgType)`). The hosts for [AI apps](/ai-apps/how-it-works#let-your-app-react) read it. HTTP ingress and receipts don't. `in_memory` and `json_dir` always keep it. `PostgresInboxStore` keeps it only with `orderedOutputs: true`, which the hosted profile sets. Other hosts don't, because the appends of one scope then wait for each other's commits. Set it on every host of a database or on none, and don't share that database with Python replicas: outputs that they add have no number, and those that they purge leave no mark. The same goes for hosts of a version without the feed, so stop them all before the first one with it starts.

On Postgres an append increments `autoorg_inbox_feeds.last_seq` in the same statement. That row stays locked until the commit, so a reader can't pass a number that is still being written. Numbers can have holes, because a repeated append uses one up. `purged` has the highest number that retention removed of each kind of message. It is written before the rows go, so a reader behind it is told that it missed something, unless it reads another kind. `json_dir` keeps the number in each output file, and writes `_inbox/feeds/` only when outputs are purged. Outputs from before the upgrade have no number and stay out of the feed.

**Crash safety, agent idempotency, and dedup horizon.** `in_memory`, `json_dir`, and `sqlite` change their in-process cache only after the write succeeded (`sqlite` reloads the cache when a transaction or its commit rolls back). A `block_lane` dead letter writes the blocked lane before the dead entry, and startup unblocks any lane whose head is not dead, so a crash between the two writes retries the head instead of skipping it. Both .NET and Python engines also persist a durable per-agent/thread processed-envelope set in `IAgentThreadStore` / `AgentThreadStore` (under the internal `__agent_processed__:<agent>` namespace) so a lease takeover or replay after inbox retention does not re-run the model. It delivers the messages the agent emitted the first time again, under the same envelope IDs. For actors, inbox `dedup_retention_hours` is the documented client-facing dedup horizon, while per-actor `ProcessedEnvelopeIds` remains full-history until a future major release opts into horizon-bounded pruning aligned with `dedup_retention_hours`. Set `[ingress] exact_depth = true` when multi-tenant `--mode api` deployments require exact `max_depth` quota enforcement (supported on `in_memory`, `json_dir`, `sqlite`, and `postgres` via a per-scope transaction advisory lock; rejected on partitioned document stores `azure_table` and `cosmos`).

---

## 2. Agent conversation threads (`[threads]` and compaction)

Agents marked `[key_field]` retain multi-turn conversation history across turns and restarts. Bind storage in `bindings/aorg.<env>.toml`:

```toml
[threads]
backend = "json_dir"   # "in_memory" | "json_dir"
path = "../data/threads"

[threads.compaction]
strategy = "sliding_window"   # "none" | "sliding_window" | "summarize"
trigger_tokens = 60000
keep_last_turns = 6
```

- **MAF (`.NET`) agents** serialize `AgentSession` via `IAgentThreadStore` (`JsonDirAgentThreadStore` writes `<path>/<Agent>/<key>.thread.json`).
- **MAF Copilot SDK agents** persist their Copilot session ID in `<path>/<Agent>/<key>.session.json` and resume with `ResumeSessionAsync` (with native `InfiniteSessions` compaction).
- **LangGraph / Deep Agents** persist message history in `JsonDirThreadStore` and compact with `compact_messages` or `SummarizationMiddleware`.

PostgreSQL thread stores in both runtimes hold a distributed thread lock across fresh load, compaction, agent/tool execution, and save. Local driver locks alone do not serialize different pods. Other thread backends retain their single-writer coordination scope. In-memory Python threads copy nested messages on both save and load; mutating a returned history does not implicitly save it.

Thread/session payloads remain framework-specific: a portable actor document does not make a MAF `AgentSession`, Copilot session ID, and LangGraph message history interchangeable.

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

The local `json_kv`, `artifact_dir`, and `foundry_embeddings` formats share atomic `Canonical`/`Staged` documents across .NET and Python. Azure Blob KV entries share a JSON payload and stable promotion identity. Either runtime can open and curate the other's writes after the writer closes; this does not add multi-process locking or make framework-specific thread payloads portable.

---

## Choosing a persistence topology

| Deployment shape | Recommended setup |
| :--- | :--- |
| Local dev, CI tests, `aorg viz` | Default `in_memory` actors (or `json_dir`), `json_dir` threads, local `json_kv` / `jsonl_hash_log` memories |
| [AI apps on one computer](/ai-apps) (`aorg-server mcp`) | Managed for you: `json_dir` actors, threads, inbox and approvals, plus flight history |
| Single container / App Service (`.NET` MAF) | `[actors] backend = "json_dir"` on mounted volume, or a companion cloud adapter, plus `RecoverPendingOutboxesAsync()` on boot |
| Single container / FastAPI (`Python` LangGraph) | `[actors] backend = "sqlite"` + LangGraph `SqliteSaver` or `PostgresSaver` checkpointer + `recover_pending_outboxes()` on boot |
| Multi-node `.NET` or `Python` Rendezvous cluster (AKS) | `[actors] backend = "postgres"` + `OrgClusterRouter` over Kubernetes Headless DNS + 2s background stale-outbox reaper |
| Multi-node `.NET` Orleans cluster (AKS) | `AutoOrg.Runtime.Orleans` (`OrgActorGrain` + Azure Table `AutoOrgStore` + clustering & durable SLA Reminders) |

## Actor document v1

The complete example in `tests/fixtures/persistence/actor-v1.json` round-trips through both codecs. The top level contains `schema_version` (integer 1), `actor_name`, `key`, `state` and `pending_batches`. In `state`, `set_fields` identifies arrays in `fields` that represent sets. Keep `processed_ids`, `stashed_envelopes` and any `effect_ledger` and `actor_version` together. In-memory names such as Python’s `processed_envelope_ids` differ from the wire contract.

For a noncanonical export, stop writers and back it up. Convert structural names such as `SchemaVersion` to `schema_version` and `PendingBatches` to `pending_batches`. Rename `state.processed_envelope_ids` to `state.processed_ids` and change effect kind `emit_message` to `emit` only after checking its envelope. Preserve application keys in fields, payloads and arguments, all identities, ordering and retry metadata. If two spellings coexist, reconcile them against the authoritative history before importing. Both readers reject aliases even alongside canonical keys and reject unknown effect kinds. Verify a round trip on a copy before resuming delivery.

## Verifying persistence contracts

The full provider job runs six PostgreSQL takeover cases in a disposable schema. Both MAF and LangGraph start as owner, die after commit, during an unacknowledged call or after a partial checkpoint, then restart with duplicate input after the peer recovers. A local receiver records every attempt and deduplicates applications by key. The partial case loses another response on the peer to check the original retry window.

To reproduce just these cases, install the persistence dependencies below, set `AUTOORG_PERSISTENCE_POSTGRES` (Npgsql) and `AUTOORG_PERSISTENCE_POSTGRES_DSN` (psycopg) for the same disposable database and run `aorg certify --interop --builtin dotnet --adapter "python -m autoorg.tck_adapter" --store postgres --report-dir /tmp/new-takeover-run`. Use a fresh directory. The first target is left and the second is right. Match the writer and interruption point under `actor-takeover/` to inspect the manifest, requests and canonical snapshots in `trace.jsonl`. Worker output is discarded because provider diagnostics can expose credentials.

Run the dedicated provider contracts without a live model, Jaeger, or cloud account:

```bash
python -m pip install -e "src/python/autoorg-core[dev,postgres,azure,cosmos]" -e "src/langgraph[dev,sqlite,postgres,azure]"
python scripts/verify_persistence.py
```

The script requires Docker and the .NET 10 SDK. It starts isolated PostgreSQL/pgvector and Azurite containers on random loopback ports, runs the .NET and Python provider suites (including an agent turn whose failed delivery is sent again after a restart), verifies that cases actually executed without skips, and stops its own containers. It also runs `scripts/verify_memory_interop.py`: fresh .NET/Python processes alternate writes, reopening and curation for all three local memory formats and live Blob KV, including cross-runtime retries after staging deletion fails. It then runs `scripts/verify_inbox_interop.py` on Postgres and Azure Table: .NET admits and Python dispatches, then the reverse, on one shared inbox. `--with-cosmos` also starts a pinned Linux Cosmos DB emulator and adds the .NET Cosmos actor and reminder contracts, the .NET and Python Cosmos inbox contracts, and the Cosmos inbox interop. Use `--only dotnet` or `--only python` to select one runtime (omitting the cross-runtime sequence), and `--report-dir <directory>` to retain TRX/JUnit results. CI runs the full sequence with `--with-cosmos` in the dedicated `persistence-contracts` job.

Shared actor and memory fixtures live under `tests/fixtures/persistence/`. Local tests cover memory/file stores and Python SQLite; provider tests exercise PostgreSQL and Azurite, and the Cosmos emulator covers inboxes and .NET actors and reminders with `--with-cosmos`. The shared inbox contract also runs on the in-memory document store (`InMemoryInboxDocumentStore`) in the regular .NET and Python suites.

### TLA+ protocol verification

```bash
python scripts/verify_persistence_tla.py --include-existing --report-dir /tmp/autoorg-persistence-tla
```

Java and `tla2tools.jar` are required; the runner uses `JAVA_HOME`, the repository's mise Java tool, or `PATH`, and `TLA2TOOLS_JAR` or `~/.aorg/tools/tla2tools.jar`. Missing tools, timeouts, parse errors and incomplete explorations fail the command rather than skipping it. Each case retains its TLC log, configuration and source/configuration hashes. CI requires the new models and negative controls; `--include-existing` also runs all existing standalone runtime protocol models.

| Model | Checked behavior | Implementation boundary |
| :--- | :--- | :--- |
| `PersistenceBatches` | An acknowledgement between load and commit cannot resurrect old work; acknowledging one batch cannot erase another or roll back state; state-only saves preserve batches and original context; newer row updates cannot hide stale batches | `ActorStateCodec.Merge` / `RemoveBatch`, Python actor-store `_mutate`, provider atomic append/ack mutations and per-batch stale scans |
| `ReceiverCommitHandoff` | A → B → A callback with two distinct same-payload emits; source acknowledgement requires durable receiver commits, not descendant drain; root handoff completes even with a permanently failed descendant sink | `.NET BatchDelivery` / `EnvelopeRouter`, Python delivery queue/ack markers, cluster `receiverCommitOnly` |
| `DurableStashReplay` | Stash removal and replay recording commit together; crash before enqueue or after replay commit loses no input; original envelope identity/context survives retry; acknowledgement follows replay commits | Kernel unstash result, batch `replay_envelopes`, engine replay delivery and batch acknowledgement |
| `CurationCrashRetry` | Predicate/embedding/write/delete failures and crashes retain proposals; canonical-first retry creates no duplicate promotion; logical stores do not overwrite each other; explicit rejection never promotes | Atomic curation transactions/documents and single-writer, stable-key canonical-first cloud/sidecar curation |
| `IngressInbox` | Every 2xx is durable; one entry per envelope id and no conflicting body accepted; admitted entries are never lost; the lane is released only at the durable receiver point; one head in flight per lane, handoffs in lane order; only the current-epoch holder transitions; the actor applies each entry once across crash, lease expiry, and redelivery; bounded lane depth; empty lanes are deleted and recreated without reusing a retained sequence number or stranding a waiting entry; every admitted entry eventually completes or dead-letters. Counterexamples: `ack_before_persist`, `no_admission_dedup`, `delete_on_claim`, `release_before_commit`, `claim_non_head`, `no_fencing`, `fresh_id_on_retry`, `reset_seq_on_recreate`, `delete_nonempty_lane` | `IInboxStore` backends, `IngressDispatcher`, `OrgFabricEngine.SubmitExternalWithHandoffAsync` |
| `MultiOrgControlPlane` | API mode: no synchronous turn or queued inbox entry starts while its org is paused or deleted, or against a stale generation, despite dropped NOTIFYs; a paused backlog is kept and drains in lane order on resume; a deleted deployment incarnation's inbox is eventually purged, however often the purge fails; a redeploy never dispatches the deleted incarnation's entries, and no late purge touches a live incarnation; pods converge on the registry; a reconciliation sweep purges only an org the registry confirms deleted. Counterexamples: `no_status_fence`, `no_gen_fence`, `no_purge_on_delete`, `drop_while_paused`, `stale_snapshot_purge`, `org_scope` (inbox scoped by the bare org id) | `OrgMounts` (`ClaimFenceAsync`, `PurgeDeletedOrgAsync`, `PurgePendingAsync`, `MountedOrg.Status`/`Incarnation`), `OrgDeploymentRecord.Incarnation`, `NamespacedInboxStore`, `IngressDispatcher.Paused` / `ClaimFence` |

These are exhaustive **finite-state protocol checks**, not a machine-checked refinement proof of either runtime. The new model bounds are two batches, four handoff events across two actors, two stashed inputs, and two proposals in each of two stores; each run permits one crash, and curation additionally permits one transient operation failure. Both healthy/blocked descendant sinks and atomic/non-atomic curation are checked. Liveness assumes fair scheduling/retry, eventual recovery, stable curation decisions during retries and, for full descendant drain only, a healthy sink. At-least-once delivery does not imply exactly-once external side effects.

Terminal-state deadlock reports are disabled because completed and deliberately blocked-sink states are valid outcomes. The named temporal properties check required progress instead, including upstream acknowledgement despite blocked descendants.

The runner also requires counterexamples for deliberately broken append/ack, context, age, emit identity, receiver handoff, replay, namespace and curation variants. Provider atomicity, collision-resistant IDs, JSON/codec conformance, authorization decisions and storage service behavior remain assumptions at this abstraction level; executable contracts above check the implementation side. Existing `ThreadAndQuarantine`, `LiveBundleUpgrade` and other models remain relevant abstractions, not new implementation-refinement proofs.

### LangGraph SQLite reminder restart timing

On orderly shutdown the scheduler returns claimed SQLite ticks that have yet to start dispatch. They are due immediately on restart. If a worker disappears after claiming a tick or dispatch fails with uncertain delivery, the lease remains. The same schedule ID and tick sequence become eligible 60 seconds after claim by default. Actual delivery also requires a running scheduler and an available actor. Completion removes a one-shot tick or advances a periodic tick. Rescheduling creates a fresh identity.
