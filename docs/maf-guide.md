---
title: MAF (.NET 10) Integration Guide
description: Step-by-step tutorial for wiring tools, extern functions, human approvals, HTTP/Service Bus ingress, Foundry bindings, and Orleans hosting in .NET 10.
---

# MAF (`.NET 10`) integration guide

This guide walks through turning a verified `.aorg` specification into a `.NET 10` service using the provider-neutral Microsoft Agent Framework host (`AutoOrg.Runtime.Maf`), a model provider driver (such as `AutoOrg.Runtime.Foundry`, `AutoOrg.Runtime.Bedrock`, `AutoOrg.Runtime.Vertex`, `AutoOrg.Runtime.OpenRouter`, `AutoOrg.Runtime.GitHubCopilot`, or `AutoOrg.Runtime.CopilotSdk`), and optionally Microsoft Orleans (`AutoOrg.Runtime.Orleans`).

> **Working reference apps.** `examples/SimpleSupportDesk/maf`, `examples/SecurityScanner/maf`, `examples/MemoryCompartments/maf`, and `examples/GitHubSoftwareFactory/maf`.

---

## 1. Project setup and Plane 2 contract generation

Install the provider-neutral MAF host (`AutoOrg.Runtime.Maf`), the model provider package(s) you use, and the optional Plane 2 Roslyn Source Generator (`AutoOrg.Contracts.Generator`). Add `AutoOrg.Verify` if your app checks the spec at startup, as step 5 does. The runtime packages do not bring it in:

```bash
dotnet add package AutoOrg.Runtime.Maf --prerelease
dotnet add package AutoOrg.Runtime.Foundry --prerelease   # or Bedrock / Vertex / OpenRouter / GitHubCopilot / CopilotSdk
dotnet add package AutoOrg.Contracts.Generator --prerelease
# Optional: model checker and proof tools, to verify a spec inside your app
dotnet add package AutoOrg.Verify --prerelease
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
    <PackageReference Include="AutoOrg.Runtime.Maf" Version="0.1.0-preview.14" />
    <PackageReference Include="AutoOrg.Runtime.Foundry" Version="0.1.0-preview.14" />
    <PackageReference Include="AutoOrg.Verify" Version="0.1.0-preview.14" />
    <PackageReference Include="AutoOrg.Contracts.Generator" Version="0.1.0-preview.14" PrivateAssets="all" />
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

Implement the generated `IPaymentApiTool` interface. For `irreversible` tools, `OrgStepKernel` commits actor state first and then flushes the call from the post-commit outbox with a deterministic `ctx.IdempotencyKey`. Pass that key to Stripe, Adyen, SQL, or your downstream API. Delivery is at least once, so the adapter or downstream API must deduplicate retries with that key to prevent a repeated charge:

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
        msgType: nameof(CustomerTicket),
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

Pass a nonblank correlation ID and a non-null payload dictionary to
`SubmitExternalAsync`. The engine checks supplied fields before dispatch
and raises `OrgValueTypeException` for invalid field values. Use the exact
spelling of an enum member and a nonblank string for each `Id`. Only an
optional `Int` return type allows an extern to return null.

Await `DisposeAsync()` when the engine is no longer needed. Repeated calls
share the same shutdown task. New submissions are rejected with
`ObjectDisposedException` naming `OrgFabricEngine` once shutdown starts.
The engine waits up to five seconds for active deliveries to finish; if any
remain, it cancels them. An adapter that ignores cancellation can keep its
call in flight, but that delivery cannot continue after it returns.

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

## Next steps

- **[Hosting, Orleans & Mission Control](/sdk/dotnet-hosting):** Configure `bindings/aorg.<env>.toml`, GitHub Copilot SDK, multi-node clustering / Microsoft Orleans, and Mission Control UI.
- **[Sandboxes & Custom Plugins](/sdk/dotnet-extensibility):** Run custom C# tools inside portable sandboxes, attach custom thread compactors, and register custom memory/storage/model plugins.
- **[.NET SDK API Reference](/api/):** Auto-generated reference for every public class, interface, and method.

### Local actor state and event retention

The Fabric engine keeps the last 10,000 flight events and 10,000 external outputs in memory. With the local `json_dir` store, it keeps up to 2,048 committed actor states per engine in insertion order. Set `JsonDirActorStateStore.CachedActorLimit` when constructing a store to change that limit (minimum 1). Eviction leaves the actor key indexed for queries and upgrades. A later turn or state query reads the committed state from disk. Full state queries can therefore involve disk reads for many keys.

These limits cover recent events and actor payloads. Durable inbox retention, pending approvals, active timers, and the index of known keys still depend on the workload.
