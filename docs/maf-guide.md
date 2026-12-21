---
title: MAF (.NET 10) Integration Guide
description: Step-by-step tutorial for wiring tools, extern functions, human approvals, HTTP/Service Bus ingress, Foundry bindings, and Orleans hosting in .NET 10.
---

# MAF (`.NET 10`) integration guide

This guide walks through turning a verified `.aorg` specification into a `.NET 10` service using Microsoft Agent Framework (`AutoOrg.Runtime.Foundry`) and Microsoft Orleans (`AutoOrg.Runtime.Orleans`).

> **Working reference apps.** `examples/SimpleSupportDesk/maf`, `examples/RememberingChatBot/maf`, `examples/MemoryCompartments/maf`, and `examples/MiniSoftwareFactory/maf`.

---

## 1. Project setup and Plane 2 contract generation

Install the NuGet packages into your `.NET 10` project along with the optional Plane 2 Roslyn Source Generator (`AutoOrg.Contracts.Generator`):

```bash
dotnet add package AutoOrg.Runtime.Foundry --prerelease
dotnet add package AutoOrg.Contracts.Generator --prerelease
# Optional: Microsoft Orleans virtual-grain hosting
dotnet add package AutoOrg.Runtime.Orleans --prerelease
```

Keep your `.aorg` spec and `bindings/aorg.<env>.toml` at the app root and pass the `.aorg` file into Roslyn via `<AdditionalFiles>` in your `.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="AutoOrg.Runtime.Foundry" Version="0.1.0-preview.5" />
    <PackageReference Include="AutoOrg.Contracts.Generator" Version="0.1.0-preview.5" PrivateAssets="all" />
  </ItemGroup>

  <!-- Feeds desk.aorg into the Roslyn generator at compile time -->
  <ItemGroup>
    <AdditionalFiles Include="..\desk.aorg" />
  </ItemGroup>
</Project>
```
In-repo examples reference the local projects under `src/` directly instead of NuGet packages.

At build time, Roslyn emits zero-logic C# contracts under `<OrgName>.Contracts` (for example, `SimpleSupportDesk.Contracts`):
- Message DTO records (`CustomerTicket`, `TicketResolved`, ...)
- Enums (`RiskLevel`, ...)
- Typed tool interfaces (`IPaymentApiTool`, ...)
- Name constants (`SimpleSupportDeskNames.Actors.RefundGateActor`, ...)

---

## 2. Wire your tools (`I*Tool` and idempotency)

For every `tool` block in `.aorg`:

```aorg
irreversible tool PaymentApi {
  issue_refund(ticket_id: Id, amount_usd: Int) -> Str
}
```

Implement the generated `IPaymentApiTool` interface. Look at `OrgCallContext ctx`. For `irreversible` tools, `OrgStepKernel` commits actor state first and then flushes the call from the post-commit outbox with a deterministic `ctx.IdempotencyKey`. Pass that key directly to Stripe, Adyen, SQL, or your downstream API so crash-replays never double-charge:

```csharp
using AutoOrg.Core;
using SimpleSupportDesk.Contracts;

public sealed class StripePaymentApiTool(HttpClient http) : IPaymentApiTool
{
    public async Task<string> IssueRefundAsync(
        OrgCallContext ctx,
        string ticketId,
        int amountUsd,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/refunds");
        // Deterministic key: "<Org>:<Actor>:<EntityKey>:<EnvelopeId>:<OutboxSeq>"
        req.Headers.Add("Idempotency-Key", ctx.IdempotencyKey);
        req.Content = JsonContent.Create(new { ticketId, amountCents = amountUsd * 100 });

        var res = await http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        return $"Refunded ${amountUsd} for {ticketId}";
    }
}
```

Register it with `TypedContractBridge.AdaptTool<T>()`:

```csharp
var tools = new IOrgToolAdapter[]
{
    TypedContractBridge.AdaptTool<IPaymentApiTool>(new StripePaymentApiTool(httpClient))
};
```

> **Escape hatch.** If you prefer dynamic dispatch without the Roslyn generator, implement `IOrgToolAdapter` directly (`string ToolName`, `Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct)`).

---

## 3. Wire `extern` (deterministic host functions)

If your `.aorg` spec declares a pure host function with a runtime-checked `ensures` postcondition:

```aorg
extern calc_prorated_refund(captured_usd: Int, elapsed_days: Int) -> Int
  ensures result >= 0 && result <= captured_usd
```

Implement `IOrgExternDispatcher` and pass it to `OrgFabricEngine`. If your C# code returns a value that violates `ensures`, `OrgStepKernel` rolls back the actor turn before anything reaches the outbox:

```csharp
public sealed class BillingExterns : IOrgExternDispatcher
{
    public Task<object?> InvokeAsync(
        string fnName,
        OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct = default) => fnName switch
    {
        "calc_prorated_refund" => Task.FromResult<object?>(
            Math.Max(0, Convert.ToInt32(args["captured_usd"]) - Convert.ToInt32(args["elapsed_days"]) * 5)),
        _ => throw new KeyNotFoundException($"Unknown extern '{fnName}'")
    };
}
```

---

## 4. Wire role tasks (`IRoleTaskHandler`)

When an actor executes `assign ApproveRefund(ticket_id, pending_usd) -> Manager for PaymentApi.issue_refund(ticket_id, pending_usd)`, `OrgFabricEngine` calls your `IRoleTaskHandler`:

```csharp
public sealed class TeamsOrWebhookRoleTaskHandler(IRoleTaskInbox inbox) : IRoleTaskHandler
{
    public async Task<RoleTaskResponse> AssignRoleTaskAsync(
        RoleTaskRequest req,
        CancellationToken ct = default)
    {
        // 1. Send an Adaptive Card / Slack / Email link using req.Schema, req.ContextArgs, and req.BoundHash
        // 2. Await the signed typed response from an authenticated member of req.RoleName
        var reply = await inbox.WaitForSignedResponseAsync(
            role: req.RoleName,
            taskName: req.TaskName,
            correlationId: req.CorrelationId,
            boundHash: req.BoundHash,
            ct);

        return new RoleTaskResponse(
            Response: reply.Fields,
            PrincipalId: reply.EntraUserPrincipalName,
            Reason: reply.Comment);
    }
}
```

For local interactive development, drop in `InteractiveRoleTaskBroker` from `AutoOrg.Visualizer` to respond to role tasks live in your browser.

---

## 5. Boot `OrgFabricEngine` and wire ingress / egress (ASP.NET Core)

Load your verified `OrgBundle` (or verify at startup), load `bindings/aorg.<env>.toml`, register `OnExternalOutput` to receive `emit ... -> External` messages, and expose an HTTP or Service Bus endpoint that calls `SubmitExternalAsync`:

```csharp
var builder = WebApplication.CreateBuilder(args);

var aorgSource = await File.ReadAllTextAsync("../desk.aorg");
var spec = AorgParser.Parse(aorgSource);
var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
if (!proof.Passed) throw new InvalidOperationException($"Proof failed: {proof.ViolatedProperty}");

var bundle = OrgBundle.Build(spec, aorgSource, new ProofAttestation(
    "dev_bfs", true, proof.ExploredStates, proof.TransitionsExplored,
    spec.Verifications[0].Invariants.Select(i => i.Name).ToList(), "AutoOrg.Verify/1.0"));

var config = OrgRuntimeConfig.FromBindingsFile("../bindings/aorg.dev.toml", spec);
var engine = new OrgFabricEngine(
    bundle,
    ProofPolicy.DevBfs,
    config,
    toolAdapters: [TypedContractBridge.AdaptTool<IPaymentApiTool>(new StripePaymentApiTool(new HttpClient()))],
    roleTaskHandler: roleTaskHandler);

// Egress: subscribe to every `emit ... -> External` from any actor
var latestReplies = new ConcurrentDictionary<string, ExternalOutputEvent>();
engine.OnExternalOutput += ev => latestReplies[ev.CorrelationId] = ev;

var app = builder.Build();

// Ingress: external callers submit typed domain messages
app.MapPost("/api/tickets", async (CustomerTicket ticket, CancellationToken ct) =>
{
    await engine.SubmitExternalAsync(
        correlationId: ticket.TicketId,
        externalSender: "Customer",
        target: SimpleSupportDeskNames.Actors.RefundGateActor,
        msgType: SimpleSupportDeskNames.Messages.CustomerTicket,
        payload: new Dictionary<string, object?>
        {
            ["ticket_id"] = ticket.TicketId,
            ["body"] = ticket.Body
        },
        ct: ct);

    return latestReplies.TryGetValue(ticket.TicketId, out var reply)
        ? Results.Ok(reply.Payload)
        : Results.Accepted($"/api/tickets/{ticket.TicketId}");
});

app.Run();
```

### Customize a single agent (`RegisterExternalAgent`)

If you want imperative control over one complex agent while keeping `.aorg` capability jails, `turns` ceilings, and memory scopes enforced, register an `AIAgent` factory for that agent:

```csharp
engine.RegisterExternalAgent("ResearchAgent", shell =>
    myCustomChatClient.AsAIAgent(
        name: shell.AgentName,
        instructions: shell.CompiledInstructions,
        tools: shell.BoundTools)); // Automatically capability-jailed by OrgFabric!
```

---

## 6. Configure `bindings/aorg.<env>.toml`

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

`AutoOrg.Runtime.Foundry` includes `Microsoft.Agents.AI.GitHub.Copilot` support, so any `.aorg` agent tier can run on the GitHub Copilot SDK without changing `.aorg` or C# code:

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

## 7. Multi-node hosting: `OrgFabricEngine` vs. Microsoft Orleans

Every `.NET 10` host executes the same verified `.orgir.json` `OrgBundle` through the same pure `OrgStepKernel`. Choose the hosting model that matches your scale and timer requirements:

| Hosting option | Deterministic actors | AI agents, judges & memory | State & clustering |
| :--- | :--- | :--- | :--- |
| **`OrgFabricEngine` (single-node)** | Local in-process (`in_memory` or `json_dir`) | Auto-wired (`Foundry`, Copilot SDK, `ScopedMemoryBroker`, budgets) | Single replica |
| **`OrgFabricEngine` + `OrgClusterRouter`** | Routed by SHA-256 Rendezvous hash over Kubernetes Headless DNS | Auto-wired on calling pod (`[threads]` and `[memories.*]` in shared DB) | `PostgresActorStateStore` (`pg_advisory_lock` + `LoadOneAsync`) + 2s stale-outbox reaper |
| **`AutoOrg.Runtime.Orleans` (`OrgActorGrain`)** | Native Orleans virtual grains (`{ActorName}::{EntityKey}`) + durable `IRemindable` SLA timers | Bridged via your `IOrleansEffectHost` implementation | Any Orleans persistence provider (`"AutoOrgStore"`) + Orleans clustering (Azure Table, Cosmos, ADO.NET) |

### Option A: Multi-node `OrgFabricEngine` with `OrgClusterRouter`

Wire `PostgresPersistence.Register()`, point `[actors]` at Postgres, attach `OrgClusterRouter` to `engine.ClusterActorForwarder`, expose `POST /internal/deliver`, and run a 2-second background reaper to recover outboxes if a peer pod is `SIGKILL`ed:

```csharp
PostgresPersistence.Register();
var router = new OrgClusterRouter(podIp, $"http://{podIp}:8080", headlessDnsHost, peerPort: 8080);

engine.ClusterActorForwarder = async (actorName, key, env, ct) =>
{
    var (forwarded, _) = await router.RouteOrForwardAsync(actorName, key, env, ingressPod, ct);
    return forwarded;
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

builder.Services.AddSingleton(bundle);
builder.Services.AddSingleton<IOrleansEffectHost, MyOrleansEffectHost>();
```

Implement `IOrleansEffectHost` to bridge pre-commit effects, post-commit outbox dispatch (tools, memories, emits to downstream `IOrgActorGrain`s or AI agents), and SLA escalations:

```csharp
public sealed class MyOrleansEffectHost(
    OrgBundle bundle,
    IGrainFactory grains,
    IMemoryStoreBackend auditLog) : IOrleansEffectHost
{
    public Task<object?> ExecutePreCommitAsync(string corrId, string actor, PreCommitEffect effect, CancellationToken ct = default)
        => /* invoke read-only tools, extern, or judge driver */;

    public async Task DispatchOutboxItemAsync(string corrId, string actor, string key, PendingOutboxItemDto item, CancellationToken ct = default)
    {
        // Switch on item.Kind: "irreversible_tool", "append_memory", "emit", "assign_role_task"
        // For "emit" targeting another actor, call grains.GetGrain<IOrgActorGrain>($"{target}::{targetKey}").ReceiveEnvelopeAsync(...)
    }

    public Task RecordSlaEscalationAsync(string corrId, string actor, string key, string role, string outcome, CancellationToken ct = default)
        => /* notify escalation channel */;
}
```

Every keyed `.aorg` actor maps to grain key `"{ActorName}::{EntityKey}"` (for example, `RefundGateActor::T-250`, or `MetricsActor::__singleton__` for unkeyed actors):
1. `OrgActorGrain` runs `OrgStepKernel` in memory, writes `{FieldsJson, ProcessedEnvelopeIds, StashedEnvelopes, PendingOutbox}` atomically via `storage.WriteStateAsync()`, and only then flushes irreversible tool calls and downstream emits.
2. Shared/private `[memories.*]` and AI agent `[threads]` stay on `auto-org`'s own `IMemoryStoreBackend` / `IAgentThreadStore` backends; `"AutoOrgStore"` stores only per-actor grain state.
3. `assign` registers an Orleans Reminder for the role's `sla` duration so `timeout` fires reliably across restarts and silo migrations.

See `infra/scale-test/orleans-host/Program.cs` for a complete clustered AKS host.

### How AI agents behave across multiple nodes

- **Stateless agents** (no `[thread_field]`) have no per-instance state and run on whichever pod handles the turn, reading and writing shared `[memories.*]`.
- **Stateful agents (`[key_field]`)** load and save conversation history in `[threads]` (`PostgresAgentThreadStore`, `AzureTable`, or `Cosmos`) on every turn, so subsequent turns move freely across pods.
- **Concurrent same-key turns:** Agents run on the calling pod. The PostgreSQL thread store serializes each `(AgentName, threadKey)` across pods and [fences writes](./persistence.md) on the lock session. For stores without distributed coordination, route each thread to a single writer.

## 8. Attach Mission Control UI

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
    Port: 5179));

await vizApp.StartAsync();
// Open http://127.0.0.1:5179/mission
```

### Mounting onto an existing ASP.NET Core app

To serve Mission Control on your existing `WebApplication` instead of a second port, call `AutoOrgVisualizerHost.MapVisualizerEndpoints` and `MissionHost.Map` (passing `AuthorizeRead` and `AuthorizeWrite` when exposed beyond loopback):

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

---

## 9. Run custom tools inside a portable sandbox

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

### Custom thread compaction

For domain-specific context pruning beyond declarative `[threads.compaction]` (`prune_tools`, `sliding_window`, `summarize`, `max_tool_result_chars`), attach an `IThreadCompactor` directly on the engine:

```csharp
engine.ThreadCompactor = new MyDomainCompactor();
```

---

## Full API Reference

See the auto-generated [.NET SDK API Reference](/api/) for every public class, interface, and method across [`AutoOrg.Core`](/api/dotnet/autoorg-core), [`AutoOrg.Runtime`](/api/dotnet/autoorg-runtime), [`AutoOrg.Runtime.Maf`](/api/dotnet/autoorg-runtime-maf), and the provider/Orleans packages.
