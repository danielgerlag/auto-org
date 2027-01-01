---
title: .NET SDK — Hosting, Orleans & Mission Control
description: Configure bindings/aorg.<env>.toml, GitHub Copilot SDK, multi-node clustering, Microsoft Orleans grains, and Mission Control UI in .NET 10.
---

# .NET SDK: Hosting, Orleans & Mission Control

## 1. Configure `bindings/aorg.<env>.toml`

Model deployments, agent harnesses (Microsoft Foundry or GitHub Copilot SDK), wire protocols, memory backends, thread stores, declarative `[tools.*]` (`mcp`/`cli`), and `tunable` values all live outside `.aorg` in environment-specific TOML files:

```toml
[foundry]
endpoint = "${FOUNDRY_ENDPOINT}"

# Reasoning models (e.g. gpt-6.2-sol) use the Responses API; others use Chat Completions
[models.tiers."coding-frontier"]
provider = "foundry"
deployment = "gpt-6.2-sol"
protocol = "responses"

[models.tiers."support-llm"]
provider = "foundry"
deployment = "gpt-5.4-mini"
protocol = "chat_completions"

# Optional wildcard/default fallback for any tier name not explicitly listed
# (model tier fallback order: exact -> "*" -> "default" -> "default-llm";
#  decision tier fallback order: exact -> "*" -> "default" -> "default-judge")
[models.tiers."*"]
provider = "foundry"
deployment = "gpt-5.4-mini"
protocol = "chat_completions"
```

### Use the GitHub Copilot SDK (`provider = "copilot_sdk"`)

To use Copilot models with MAF's agent loop, see [GitHub Copilot models](/copilot).
The settings below select the Copilot SDK's agent loop instead.

The CLI and `aorg-server` include this harness. For a custom host, install the SDK package.
The SDK may download the Copilot CLI during the build. Foundry and direct GitHub Copilot
model packages can be installed independently without that download.

```bash
dotnet add package AutoOrg.Runtime.CopilotSdk --prerelease
```

If you previously used `AutoOrg.Runtime.Foundry` for `copilot_sdk`, add the new package
and import `AutoOrg.Runtime.CopilotSdk` for SDK types. Hosts that register drivers
explicitly must call `CopilotSdkModelDriver.Register()` before creating the engine.

Select the harness for a tier in the bindings file.

```toml
# Optional global Copilot SDK settings
[copilot]
cwd = "."                  # optional working directory for Copilot sessions
use_logged_in_user = true  # uses logged-in Copilot CLI auth, or set GITHUB_TOKEN / GH_TOKEN

[models.tiers."coding-frontier"]
provider = "copilot_sdk"
deployment = "gpt-5.3-codex"      # any Copilot-available model (e.g. claude-sonnet-5, gpt-5.3-codex)
reasoning_effort = "medium"       # optional: "low" | "medium" | "high"
system_message_mode = "replace"   # "replace" (default, strictest .aorg control) | "append"
# allow_builtin_tools = []        # omit/empty = strict .aorg capability jail (recommended!)
```

> **Capability jailing and formal guarantees.** By default (`allow_builtin_tools` omitted), `CopilotSdkAgentHost` locks down every Copilot SDK session so `.aorg`'s verified guarantees hold:
> - `SessionConfig.AvailableTools` exposes only the agent's `.aorg`-bound tools and typed `emit_*` routes.
> - `SessionConfig.OnPermissionRequest` fails closed on every unauthorized built-in shell, file read/write, URL, or MCP request unless opted in via `allow_builtin_tools` (for example, `["read", "write", "shell"]`).
> - `SessionHooks.OnPreToolUse` hard-stops tool loops at the `.aorg` `turns` ceiling.
> - Ambient Copilot CLI skill and config discovery is disabled so `.aorg`'s hash-pinned `SKILL.md` skills (`aorg.lock`) remain the single source of truth.

```toml
# System-1 Judge: "native_decisions" (Microsoft-Decision-1.1) or "calibrated_logprobs"
[judges.decision_tiers."fast-judge"]
provider = "foundry"
deployment = "gpt-4.1-nano"
mode = "calibrated_logprobs"

# Amazon Bedrock alternative (no Foundry endpoint, AWS credential chain). See /bedrock.
# [bedrock]
# region = "us-east-1"
# [models.tiers."support-llm"]
# provider = "bedrock"
# deployment = "us.amazon.nova-lite-v1:0"
# protocol = "converse"
# [judges.decision_tiers."fast-judge"]
# provider = "bedrock"
# deployment = "us.amazon.nova-lite-v1:0"
# mode = "constrained_token"

# Google Vertex AI alternative (Gemini, Application Default Credentials or a Vertex AI API key). See /vertex.
# [vertex]
# project = "my-gcp-project"
# location = "global"
# [models.tiers."support-llm"]
# provider = "vertex"
# deployment = "gemini-3.5-flash"
# [judges.decision_tiers."fast-judge"]
# provider = "vertex"
# deployment = "gemini-3.5-flash-lite"
# mode = "constrained_token"

# Validated at boot against proven .aorg tunable(default, min..max) intervals!
[tunables]
"ScreenRoute#0" = 0.65

[memories.UserFacts]
backend = "json_kv"
path = "../data/user-facts.json"

[memories.EpisodicMemory]
backend = "foundry_embeddings"
deployment = "text-embedding-3-small"
path = "../data/episodic.vectors.json"

[threads]
backend = "json_dir"
path = "../data/threads"
```

---

## 2. Multi-node hosting: Rendezvous routing and Microsoft Orleans

Every `.NET 10` host runs the same verified `.orgir.json` `OrgBundle` through `OrgStepKernel`. For multi-node actor hosting, run `OrgFabricEngine` with `OrgClusterRouter` (Rendezvous) or pair MAF with Microsoft Orleans (`AutoOrg.Runtime.Orleans`) to host actors, role-task gates, and reminders as Orleans grains:

| Hosting option | Deterministic actors | AI agents, judges & memory | State & clustering |
| :--- | :--- | :--- | :--- |
| **`OrgFabricEngine` (single-node)** | Local in-process (`in_memory` or `json_dir`) | Auto-wired (`Foundry`, Copilot SDK, `ScopedMemoryBroker`, budgets) | Single replica |
| **`OrgFabricEngine` + `OrgClusterRouter`** | Routed by SHA-256 Rendezvous hash over Kubernetes Headless DNS | Auto-wired on calling pod (`[threads]` and `[memories.*]` in shared DB) | `PostgresActorStateStore` (`pg_advisory_lock` + `LoadOneAsync`) + 2s stale-outbox reaper |
| **MAF + `AutoOrg.Runtime.Orleans` (`OrgActorGrain`)** | Native Orleans virtual grains (`{ActorName}::{EntityKey}`) + durable `IRemindable` SLA timers | Bridged via your `IOrleansEffectHost` implementation (typically delegating to MAF / `OrgFabricEngine`) | Any Orleans persistence provider (`"AutoOrgStore"`) + Orleans clustering (Azure Table, Cosmos, ADO.NET) |

### Option A: Multi-node `OrgFabricEngine` with `OrgClusterRouter`

Wire `PostgresPersistence.Register()`, point `[actors]` at Postgres, attach `OrgClusterRouter` to `engine.ClusterActorForwarder`, expose `POST /internal/deliver`, and run a 2-second background reaper to recover outboxes if a peer pod is `SIGKILL`ed:

```csharp
PostgresPersistence.Register();
var router = new OrgClusterRouter(podIp, $"http://{podIp}:8080", headlessDnsHost, peerPort: 8080);

engine.ClusterActorForwarder = async (hop, ct) =>
{
    string? outcome = null;
    var (forwarded, executedOn) = await router.RouteOrForwardAsync(
        hop.ActorName, hop.Key, hop.Envelope, ingressPod, ct,
        receiverCommitOnly: hop.ReceiverCommitOnly, ingressRoot: hop.IngressRoot,
        onOutcome: reported => outcome = reported, awaitCascade: hop.AwaitCascade,
        inboxRoot: hop.InboxRoot, inboxRootEnvelopeId: hop.InboxRootEnvelopeId, hopCount: hop.HopCount);
    return forwarded ? new ActorForwardResult(outcome, executedOn) : null; // null runs the turn on this pod
};

// Background reaper: finishes any pending_outbox abandoned by a SIGKILLed peer pod
_ = Task.Run(async () =>
{
    while (!stoppingToken.IsCancellationRequested)
    {
        await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.FromSeconds(3), stoppingToken);
    }
});
```

When replicas scale up or down, headless DNS updates the peer ring. Rendezvous hashing reassigns only `~K/N` keys, and the new owner pod acquires a `pg_advisory_lock`, reloads fresh state from Postgres via `LoadOneAsync`, executes, delivers remote emits outside the lock, and clears `pending_outbox` atomically via `jsonb_set`. See `infra/scale-test/dotnet-host/Program.cs` for a complete working host.

### Option B: Microsoft Orleans (`AutoOrg.Runtime.Orleans`)

For native virtual-actor placement, single-activation cluster guarantees without DB row locks, and multi-day role SLA timers (`sla 8h timeout expire`), host deterministic actors on the generic `OrgActorGrain`.

`OrgActorGrain` binds to `[PersistentState("orgActor", "AutoOrgStore")] IPersistentState<OrleansActorRecord>`, so **any** official Orleans persistence provider works with zero grain code changes (`AddAzureTableGrainStorage`, `AddAzureBlobGrainStorage`, `AddCosmosGrainStorage`, `AddAdoNetGrainStorage`, or `AddMemoryGrainStorage`):

```csharp
builder.UseOrleans(silo =>
{
    silo.UseAzureStorageClustering(o => o.TableServiceClient = tableClient)
        .AddAzureTableGrainStorage("AutoOrgStore", o => o.TableServiceClient = tableClient)
        .UseAzureTableReminderService(o => o.TableServiceClient = tableClient);
});

var proofTrust = ProofTrustOptions.FromEnvironment(); // AORG_PROOF_TRUSTED_KEYS and the other AORG_PROOF_* settings
var bundle = OrgBundle.FromManifestJson(manifestJson, ProofPolicy.StrictFormal, proofTrust);
var config = OrgRuntimeConfig.FromBindingsFile("bindings/aorg.prod.toml", bundle.Spec);
builder.Services.AddOrgActorGrains(new OrleansActorSettings(bundle, config, ProofPolicy.StrictFormal, proofTrust));
builder.Services.AddSingleton<IOrleansEffectHost, MyOrleansEffectHost>();
```

`AddOrgActorGrains` registers the settings and lets exceptions of every library travel between silos. Without that, Orleans replaces most of them with a serialization error, and a grain can't tell why another silo refused its message or whether trying again can help.

`OrleansActorSettings` gives the grains the bundle they start from, the `[tunables]` overrides they decide with and the [`[delivery]` limits](/server/clustering-and-security#delivery-on-orleans) they share on a silo. It throws `OrgBindingsValidationException` for a `[delivery]` setting that grains can't apply. A silo doesn't start without it, or when an override isn't declared by the bundle or is outside its proven range. `MigrateStateAsync` checks the overrides against the next bundle and leaves the grain unchanged when they don't fit, as `UpgradeBundleAsync` does for a whole engine. A grain can also come back with a stored bundle that newly deployed overrides don't fit. It then rejects messages with `OrgBindingsValidationException` until it is migrated or the overrides are changed.

The proof policy and trust options are the minimum for every bundle a grain runs. Pass the same values as to `OrgFabricEngine`. The constructor throws `OrgBundleIntegrityException` when `bundle` doesn't meet them, and so does `MigrateStateAsync` for the next bundle. A stored bundle is checked again when its grain activates.

#### A grain whose stored bundle is refused

A stored bundle can stop meeting the policy, for example because you moved from `DevBfs` to `StrictFormal`, removed a trusted key, or the stored record was changed. The grain then stops. It never switches to the silo's bundle, because its state may not match.

- **Turns, timeouts and reminders** don't run. Calls fail with `ActorBundleRejectedException`, which names the actor, the key and the reason. Reminders stay registered, so their next tick after recovery runs. The activation logs the same reason as an error.
- **The outbox is held**, not delivered and not dead-lettered, and no attempts are used up. Its effects were decided by a program without accepted proof, and an irreversible tool call can't be taken back. Order matters too, so the harmless effects wait with the others.
- **`InspectStateAsync`** still works.
- **Senders give up after their usual retries.** Another actor's emit to the stopped grain is dead-lettered in the sender after `failure_max_attempts`, about 2 minutes with the default waits. A durable inbox entry is dead-lettered after `max_attempts`, and you can requeue it later. A role-task response stays recorded and is retried once a minute. It wins over a deadline that passes in the meantime.

To recover:

1. Read `PendingOutbox` with `InspectStateAsync` or `GET /v1/state/{actor}/{key}`. Remove each effect that must not happen with `AcknowledgeOutboxItemAsync(itemId)`.
2. Call `MigrateStateAsync` with an accepted bundle that has the same contract. The same program works once it is signed, and needs no `migrate` block. The grain then runs again and **delivers the effects that are still pending**.

Instead of step 2, you can make the host accept the stored bundle, for example by trusting its key again, and restart the silos. A silo remembers its answer for a bundle until it restarts. If the stored bundle can't be read at all, restore the grain's record from a backup.

Implement `IOrleansEffectHost` to bridge pre-commit effects, post-commit outbox dispatch (tools, memories, emits to downstream `IOrgActorGrain`s or AI agents), and SLA escalations:

```csharp
public sealed class MyOrleansEffectHost(
    OrleansActorSettings settings, // settings.Bundle is the bundle the grains start from
    IGrainFactory grains,
    IMemoryStoreBackend auditLog) : IOrleansEffectHost
{
    public Task<object?> ExecutePreCommitAsync(string corrId, string actor, string key, PreCommitEffect effect, CancellationToken ct = default)
        => /* invoke read-only tools, extern, or judge driver */;

    public async Task DispatchOutboxItemAsync(string corrId, string actor, string key, PendingOutboxItemDto item, CancellationToken ct = default)
    {
        // Switch on item.Kind: "irreversible_tool", "append_memory", "emit", "assign_role_task"
        // For "emit" targeting another actor, call OrleansOrgRouter.DeliverAsync(grains, target, targetKey, ...)
        // with HopCount = item.HopCount + 1, FromOutbox = item.ItemId != Guid.Empty and IsRetry = item.IsRetry.
        // Let ActorBusyException through: the grain then sends the emit again without counting a failure.
        // Pass item.FirstFailedAtUtc on too. After the retry window, a receiver then doesn't repeat its tool calls.
    }

    public Task RecordSlaEscalationAsync(string corrId, string actor, string key, string role, string outcome, CancellationToken ct = default)
        => /* notify escalation channel */;
}
```

`key` is the grain's entity key. For actors declared with a key, pass it as `OrgCallContext.CallerKey`: tools with `sandbox_scope = "entity"` use it to pick their sandbox. To run and record turns exactly as MAF does, delegate to `OrgFabricEngine`:

- `ExecutePreCommitAsync`: call `ExecutePreCommitEffectAsync` for judges, read-only tools and externs.
- `DispatchOutboxItemAsync`: convert the item to an `ActorDeliveryBatch` with one effect and pass it to `engine.Outbox.DispatchAsync`, with an `IOutboxHost` that sends emits to grains and parks role tasks. The dispatcher runs tools, memory writes and escalations, and enforces `[delivery] max_hops`.
- `KindOf`: return `OrgFabricEngine.KindOfDeliveryFailure(error)`. It decides [how long a failed effect is repeated](/persistence#failed-deliveries). The default knows the same errors, except those of model providers.
- `OnOutboxEvent`: call `RecordOutboxEvent` for the `OUTBOX_BATCH_*` flight events. When a message to an agent is dead, also call `RecordUndeliveredAgentMessage`, so that the agent escalates.
- `OnTurnDecided`: call `RecordActorDecision` for `[telemetry] replay_log` and `[shadow]`. For a stateless actor, also call `RecordActorTurn` with `turn.Elapsed` here, before effect delivery can fail.
- For stateful actors, call `RecordActorTurnStarted` in `OnTurnStarted` and `RecordActorTurn` in `OnTurnExecutedAsync` after commit. The grain records the `org.turn` span itself.

`aorg-server --cluster orleans` does this in `DeclarativeOrleansEffectHost`.

Every keyed `.aorg` actor maps to grain key `"{ActorName}::{EntityKey}"` (for example, `RefundGateActor::T-250`, or `MetricsActor::__singleton__` for unkeyed actors):
1. `OrgActorGrain` runs `OrgStepKernel` in memory, writes `{FieldsJson, ProcessedEnvelopeIds, StashedEnvelopes, PendingOutbox}` atomically via `storage.WriteStateAsync()`, and only then flushes irreversible tool calls and downstream emits.
2. Shared/private `[memories.*]` and AI agent `[threads]` stay on `auto-org`'s own `IMemoryStoreBackend` / `IAgentThreadStore` backends; `"AutoOrgStore"` stores only per-actor grain state.
3. When the outbox delivers an `assign`, the grain registers an Orleans Reminder for the role's `sla` duration so `timeout` fires reliably across restarts and silo migrations.

See `infra/scale-test/orleans-host/Program.cs` for a complete clustered AKS host.

### How AI agents behave across multiple nodes

- **Stateless agents** (no `[thread_field]`) have no per-instance state and run on whichever pod handles the turn, reading and writing shared `[memories.*]`.
- **Stateful agents (`[key_field]`)** load and save conversation history in `[threads]` (`PostgresAgentThreadStore`, `AzureTable`, or `Cosmos`) on every turn, so subsequent turns move freely across pods.
- **Concurrent same-key turns:** Agents run on the calling pod. The PostgreSQL thread store serializes each `(AgentName, threadKey)` across pods and [fences writes](/persistence) on the lock session. For stores without distributed coordination, route each thread to a single writer.

---

## 3. Attach Mission Control UI

You can attach the same [Mission Control](/server#mission-control) SPA (`/mission`) used by `aorg-server` directly to a custom .NET SDK app by referencing `AutoOrg.Visualizer`.

### Standalone loopback port

The quickest way to expose Mission Control alongside your `OrgFabricEngine` is `AutoOrgVisualizerHost.BuildApp`, which mounts `/mission`, `/api/stream` (SSE), `/api/bootstrap`, `/api/telemetry`, `/api/flights`, `/api/correlations`, `/api/state/{actor}/keys`, and `/api/role-tasks/*`:

```csharp
using AutoOrg.Visualizer;

var roleTaskBroker = new InteractiveRoleTaskBroker(); // pass as IRoleTaskHandler to OrgFabricEngine
var vizApp = AutoOrgVisualizerHost.BuildApp(new VisualizerOptions(
    Spec: bundle.Spec,
    RawAorgSource: File.ReadAllText("org.aorg"),
    EmittedTlaSource: "",
    VerifyReport: null,
    CounterexampleDemoReport: null,
    Engine: engine,
    FoundryConfig: config,
    RoleTaskBroker: roleTaskBroker,
    PresetScenarios: [],
    Port: 5179,
    AllowAnonymousLoopback: true)); // local development only; see Access control

await vizApp.StartAsync();
// Open http://127.0.0.1:5179/mission
```

#### Access control

Every visualizer, Mission Control, SSE and sandbox route is authorized. `AuthorizeRead` gates reads, `AuthorizeWrite` gates `POST`s (dispatch, role-task responses, mode, memory curation), and `AuthorizeAdmin` gates sandbox snapshot, revoke and destroy (falling back to `AuthorizeWrite`). When a callback is omitted, the route is denied with `401`.

For local development, `AllowAnonymousLoopback: true` (which `aorg viz` sets) lets anonymous *direct loopback* requests through: the peer address is loopback, the `Host` header is `localhost`, `127.0.0.1` or `[::1]` (blocking DNS rebinding), and no `Forwarded`, `X-Forwarded-For`, `X-Forwarded-Host` or `X-Real-IP` header is present. Cross-site browser writes are always rejected. A local TCP port forward (for example `kubectl port-forward` or `ssh -L`) or a reverse proxy that strips forwarding headers is indistinguishable from direct access, so anyone who can reach that forward is treated as local. Never enable `AllowAnonymousLoopback` behind such a forward; supply the callbacks (plus TLS) before exposing the visualizer beyond the local machine.

### Mounting onto an existing ASP.NET Core app

To serve Mission Control on your existing `WebApplication` instead of a second port, call `AutoOrgVisualizerHost.MapVisualizerEndpoints` and `MissionHost.Map`. Pass `AuthorizeRead` and `AuthorizeWrite` when exposed beyond loopback; without them, every route is denied (see [Access control](#access-control)):

```csharp
AutoOrgVisualizerHost.MapVisualizerEndpoints(app, vizOptions, uiPath: "/ui");
MissionHost.Map(
    app,
    mode: "visualizer",
    authMode: "none",
    nodeName: Environment.MachineName,
    capabilities: ["bootstrap", "dispatch", "approvals", "approvalQueue", "state", "flights", "memories", "stream"],
    authorizeRead: vizOptions.AuthorizeRead);
```

To compare multiple custom SDK services or `aorg-server` instances in one read-only Fleet view, run `aorg ui --connect http://127.0.0.1:5179 --connect http://127.0.0.1:8080`.
