---
title: .NET SDK — Sandboxes & Custom Plugins
description: Run native C# tools inside portable sandboxes, attach custom thread compactors, and register custom memory, storage, sandbox, and model plugins.
---

# .NET SDK: Sandboxes & Custom Plugins

## Choose how to register a provider

| Who starts the engine? | How the provider becomes available |
| --- | --- |
| Your .NET application | Reference the provider package and register it before constructing the engine. The static calls below use the process-wide registry. For host-specific runtime stores, register them on a separate `RuntimeProviders` instance for each host and set `OrgRuntimeConfig.Plugins` to that instance. |
| `aorg-server` | The server builds its own registry from bundled and installed packages. Follow the [server plugin SDK](/sdk/server-plugins) to declare exports and package the entry type. The operator installs the ZIP and restarts the server. |

For example, an embedded app can call `GitHubCopilotModelDriver.Register()`.
The standard server already bundles that driver. Both select it with
`provider = "github_copilot"` in a model tier. A binding selects an available
provider and cannot install code.

## 1. Run custom tools inside a portable sandbox

When `[sandboxes]` is configured in `bindings/aorg.<env>.toml` (`local_dir`, `docker`, `k8s_agent_sandbox`, `aca_sandbox`, `e2b`, or `daytona`), register the provider before booting the engine and acquire a per-correlation sandbox from `engine.Sandboxes`:

```csharp
using AutoOrg.Sandbox.Docker;

// Register optional sandbox providers once at startup
DockerSandboxProviders.Register();

await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, config, tools, roleTaskHandler);

if (engine.Sandboxes is not null)
{
    var profile = config.ResolveSandboxProfile("BugFixerAgent")
        ?? engine.Sandboxes.Binding.ProfileMap.Values.First();

    // Inside your I*Tool adapter:
    var acq = await engine.Sandboxes.AcquireAsync("GitWorkspace", ctx.CorrelationId, profile, ct);
    var res = await acq.Sandbox.ExecAsync(new SandboxExecRequest("dotnet test", WorkingDirectory: "/workspace/repo"), ct);
}
```

For declarative `backend = "cli"` tools, set `sandbox_profile = "<name>"` directly in `[tools.<Name>]` so `CliToolAdapter` runs inside the sandbox automatically without custom C# code. See [Portable Agent Sandboxes](/sandboxes) for egress allowlists and zero-secret credential injection.

## 2. Custom thread compaction

For domain-specific context pruning beyond declarative `[threads.compaction]` (`prune_tools`, `sliding_window`, `summarize`, `max_tool_result_chars`), attach an `IThreadCompactor` directly on the engine:

```csharp
engine.ThreadCompactor = new MyDomainCompactor();
```

## 3. Custom memory, storage, sandbox, and model plugins

In an embedded app using the default registry, use these calls to make your own provider names available in `bindings/aorg.<env>.toml`.

| Extension point | Interface | Registration call |
| :--- | :--- | :--- |
| Memory store (`[memories.<Name>]`) | `IMemoryStoreBackend` | `MemoryBackendFactory.Register("redis_kv", (name, kind, entry, baseDir, embed) => new RedisMemoryBackend(entry))` |
| Actor state (`[actors]`) | `IActorStateStore` | `ActorStateStoreFactory.Register("dynamodb", (entry, baseDir) => new DynamoActorStore(entry))` |
| Agent threads (`[threads]`) | `IAgentThreadStore` | `AgentThreadStoreFactory.Register("redis_threads", (entry, baseDir) => new RedisThreadStore(entry))` |
| File attachments (`[files]`) | `IFileStore` (derive from `ObjectFileStore` for an object storage bucket) | `FileStoreFactory.Register("custom_blob", (entry, baseDir) => new MyFileStore(entry))` |
| Reminders / durable inbox | `IReminderStore`, `IInboxStore` | `ReminderStoreFactory.Register(...)`, `InboxStoreFactory.Register(...)` |
| Sandbox provider (`[sandboxes]`) | `IAgentSandboxProvider` | `AgentSandboxFactory.Register("firecracker", ctx => new FirecrackerSandboxProvider(ctx))` |
| Model / judge provider (`[models.tiers.*]`) | `IOrgModelDriverFactory` | `OrgModelDriverRegistry.Register(new MyModelDriverFactory())` |

Call `Register(...)` once at process startup before constructing `OrgFabricEngine`.

### Writing a model driver

- **Retries:** the runtime repeats failed calls of an agent turn as `IOrgModelDriver.Retry` says: by default 3 times, for HTTP `429` and `503`. Turn off your SDK's own retries of the errors that policy covers, or the two multiply. For a client built on `System.ClientModel`, such as OpenAI's, set `RetryPolicy = new HostRetriedClientPolicy()` in its options. Set `AllTransient` if your SDK then retries nothing at all.
- **Failures:** the runtime reads the HTTP status of `HttpRequestException` and `ClientResultException` to decide whether an outbox batch may run the turn again later. If your SDK throws something else, throw an exception that implements `ITransientModelError` instead.
- **Built-in tools:** a driver that runs its own tool loop reports calls of its own tools in `HarnessBudgetSnapshot.BuiltInToolCalls`. A turn that called a tool never runs again.

### Writing an actor store

In `IActorStateStore`, a member that affects delivery or reporting has no default. A store or wrapper that leaves one out does not compile.

| Required members | What they must do |
| :--- | :--- |
| `IsDistributed` | Return `true` if several processes write to the store. The engine then reloads the actor on every turn, and hosts recover batches left by other processes. |
| `Capabilities` | Describe the store's guarantees for operators. |
| `LoadAllAsync`, `LoadOneAsync`, `CommitAsync` | Read actors. Write state and a new batch atomically, and keep older batches. |
| `AcquireDistributedLockAsync` | Exclude other writers for one turn. With a single writer process, return `NoopAsyncDisposable.Instance`. If commits must use the session that owns the lock, return an `IActorTurn`. |
| `TryClaimBatchAsync`, `ReleaseBatchClaimAsync` | Lease a batch to one deliverer. Use `BatchLeaseTable` for a single process, or `ConditionalBatchLeases` for a store with ETags. |
| `TryCheckpointBatchAsync`, `TryAcknowledgeBatchAsync`, `RecordClaimedBatchFailureAsync`, `RequeueClaimedBatchAsync` | Change the batch only while the caller holds a live lease, in one atomic step. Otherwise change nothing and return `false` or `null`. Acknowledging also removes a dead batch that an operator gave up. A requeue first moves the cursor to `deliveredThrough`, with `ActorDeliveryBatch.Advanced`. |
| `AcknowledgeAsync`, `RecordBatchFailureAsync` | Make the same changes whoever holds the lease. |
| `GetPendingOutboxStatsAsync` | Count the batches in the outbox, including dead ones, and report the age of the oldest. |

`LoadPendingBatchAsync`, `LoadToolBatchHeadAsync`, `LoadStalePendingOutboxesAsync` and `OpenTurnAsync` have defaults built from the required members. They are correct for every store. An override of `LoadStalePendingOutboxesAsync` must return only what `ActorDeliveryBatch.Recoverable` would, so that nothing is tried before its next attempt. The three load methods read whole actors, so override them if your store can read less. A wrapper should forward all four. Otherwise it bypasses the inner store's overrides.

## Full API Reference

See the auto-generated [.NET SDK API Reference](/api/) for every public class, interface, and method across [`AutoOrg.Core`](/api/dotnet/autoorg-core), [`AutoOrg.Runtime`](/api/dotnet/autoorg-runtime), [`AutoOrg.Runtime.Maf`](/api/dotnet/autoorg-runtime-maf), and the provider/Orleans packages.
