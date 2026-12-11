---
title: MAF (.NET 10) Integration Guide
description: Step-by-step tutorial for wiring tools, extern functions, human approvals, HTTP/Service Bus ingress, Foundry bindings, and Orleans hosting in .NET 10.
---

# MAF (`.NET 10`) Integration Guide

This tutorial walks through turning any verified `.aorg` specification into a production `.NET 10` service using **Microsoft Agent Framework (`AutoOrg.Runtime.Foundry`)** and **Microsoft Orleans (`AutoOrg.Runtime.Orleans`)**.

> **Working reference apps**: `examples/SimpleSupportDesk/maf`, `examples/RememberingChatBot/maf`, `examples/MemoryCompartments/maf`, and `examples/MiniSoftwareFactory/maf`.

---

## 1. Project Setup & Plane 2 Contract Generation

Keep your `.aorg` spec and `bindings/aorg.<env>.toml` at the app root, and point your `.csproj` at the Plane 1 runtime packages plus the optional **Plane 2 Roslyn Source Generator** (`AutoOrg.Contracts.Generator`):

```xml
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>

  <ItemGroup>
    <ProjectReference Include="...\src\core\AutoOrg.Core\AutoOrg.Core.csproj" />
    <ProjectReference Include="...\src\core\AutoOrg.Verify\AutoOrg.Verify.csproj" />
    <ProjectReference Include="...\src\maf\AutoOrg.Runtime.Foundry\AutoOrg.Runtime.Foundry.csproj" />
    <ProjectReference Include="...\src\maf\AutoOrg.Contracts.Generator\AutoOrg.Contracts.Generator.csproj"
                      OutputItemType="Analyzer"
                      ReferenceOutputAssembly="false" />
  </ItemGroup>

  <!-- Feeds desk.aorg into the Roslyn generator at compile time -->
  <ItemGroup>
    <AdditionalFiles Include="..\desk.aorg" />
  </ItemGroup>
</Project>
```

At build time, Roslyn generates zero-logic C# contracts under `<OrgName>.Contracts` (for example `SimpleSupportDesk.Contracts`):
- Message DTO records (`CustomerTicket`, `TicketResolved`, ...)
- Enums (`RiskLevel`, ...)
- Typed tool interfaces (`IPaymentApiTool`, ...)
- Name constants (`SimpleSupportDeskNames.Actors.RefundGateActor`, ...)

---

## 2. Wiring Your Tools (`I*Tool` + Idempotency)

For every `tool` block in `.aorg`:

```aorg
tool PaymentApi {
  effect: external_irreversible
  op issue_refund(ticket_id: Id, amount_usd: Int) -> Str
}
```

Implement the generated `IPaymentApiTool` interface. Notice `OrgCallContext ctx`—for `external_irreversible` tools, `OrgStepKernel` commits actor state *first* and then flushes the call from the post-commit Outbox with a **deterministic `ctx.IdempotencyKey`**. Pass that key directly to Stripe, Adyen, SQL, or your downstream API so crash-replays never double-charge:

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

> **Escape hatch**: If you prefer dynamic dispatch without the Roslyn generator, implement `IOrgToolAdapter` directly (`string ToolName`, `Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct)`).

---

## 3. Wiring `extern fn` (Deterministic Host Functions)

If your `.aorg` spec declares a pure host function with a runtime-checked `ensures` postcondition:

```aorg
extern fn calc_prorated_refund(captured_usd: Int, elapsed_days: Int) -> Int
  ensures result >= 0 && result <= captured_usd
```

Implement `IOrgExternDispatcher` and pass it to `OrgFabricEngine`. If your C# code ever returns a value violating `ensures`, `OrgStepKernel` automatically rolls back the actor turn before anything reaches the Outbox:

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
        _ => throw new KeyNotFoundException($"Unknown extern fn '{fnName}'")
    };
}
```

---

## 4. Wiring Human Approvals (`IHumanApprovalHandler`)

When an actor executes `request_approval {Manager} on_hash current_hash`, `OrgFabricEngine` calls your `IHumanApprovalHandler`:

```csharp
public sealed class TeamsOrWebhookApprovalHandler(IApprovalInbox inbox) : IHumanApprovalHandler
{
    public async Task<HumanApprovalDecision> RequestApprovalAsync(
        HumanApprovalRequest req,
        CancellationToken ct = default)
    {
        // 1. Send an Adaptive Card / Slack / Email link containing req.CorrelationId & req.BoundHash
        // 2. Await the signed decision from an authenticated Entra ID member of req.RoleName
        var decision = await inbox.WaitForSignedDecisionAsync(
            role: req.RoleName,
            correlationId: req.CorrelationId,
            boundHash: req.BoundHash,
            ct);

        return new HumanApprovalDecision(
            Approved: decision.Approved,
            PrincipalId: decision.EntraUserPrincipalName,
            Reason: decision.Comment);
    }
}
```

For local interactive development, drop in `InteractiveApprovalBroker` from `AutoOrg.Visualizer` to approve/reject live in your browser.

---

## 5. Booting `OrgFabricEngine` & Wiring Ingress / Egress (ASP.NET Core)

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

var foundry = FoundryRuntimeConfig.FromBindingsFile("../bindings/aorg.dev.toml", spec);
var engine = new OrgFabricEngine(
    bundle,
    ProofPolicy.DevBfs,
    foundry,
    toolAdapters: [TypedContractBridge.AdaptTool<IPaymentApiTool>(new StripePaymentApiTool(new HttpClient()))],
    approvalHandler: approvalHandler);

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

### Customizing a Single Agent (`RegisterExternalAgent`)

Want full imperative control over one complex agent while keeping every `.aorg` capability jail, `max_turns` ceiling, and memory scope enforced? Register an `AIAgent` factory for that agent:

```csharp
engine.RegisterExternalAgent("ResearchAgent", shell =>
    myCustomChatClient.AsAIAgent(
        name: shell.AgentName,
        instructions: shell.CompiledInstructions,
        tools: shell.BoundTools)); // Automatically capability-jailed by OrgFabric!
```

---

## 6. Configuring `bindings/aorg.<env>.toml`

All model deployments, agent harnesses (Microsoft Foundry or GitHub Copilot SDK), wire protocols, memory backends, thread stores, declarative `[tools.*]` (`mcp`/`cli`), and `tunable` values live outside `.aorg` in environment-specific TOML files:

```toml
[foundry]
endpoint = "https://my-foundry-resource.cognitiveservices.azure.com"

# Reasoning models (e.g. gpt-6.2-sol) use the Responses API; others use Chat Completions
[models.tiers."coding-frontier"]
provider = "foundry"
deployment = "gpt-6.2-sol"
protocol = "responses"

[models.tiers."support-llm"]
provider = "foundry"
deployment = "gpt-5.4-mini"
protocol = "chat_completions"
```

### Using the GitHub Copilot SDK (`provider = "copilot_sdk"`)

`AutoOrg.Runtime.Foundry` includes first-class **`Microsoft.Agents.AI.GitHub.Copilot`** support so any `.aorg` agent tier can run on the GitHub Copilot SDK harness **without changing a single line of `.aorg` or C#**:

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

> **Capability Jailing & Formal Guarantees:** By default (`allow_builtin_tools` omitted), `CopilotSdkAgentHost` locks down every Copilot SDK session so `.aorg`'s verified guarantees hold:
> - `SessionConfig.AvailableTools` exposes **only** the agent's `.aorg`-bound tools (and typed `emit_*` routes).
> - `SessionConfig.OnPermissionRequest` fails closed on every unauthorized built-in shell, file read/write, URL, or MCP request unless explicitly opted in via `allow_builtin_tools` (e.g. `["read", "write", "shell"]`).
> - `SessionHooks.OnPreToolUse` hard-stops tool loops at the `.aorg` `max_turns` ceiling.
> - Ambient Copilot CLI skill/config discovery is disabled so `.aorg`'s hash-pinned `SKILL.md` skills (`aorg.lock`) remain the single source of truth.
> - If all agents in an org use `provider = "copilot_sdk"` (and no Foundry judges/embeddings are needed), `[foundry].endpoint` can be omitted completely.

```toml
# System-1 Judge: "native_decisions" (Microsoft-Decision-1.1) or "calibrated_logprobs"
[judges.decision_tiers."fast-judge"]
provider = "foundry"
deployment = "gpt-4.1-nano"
mode = "calibrated_logprobs"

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

## 7. Production Durability with Microsoft Orleans (`AutoOrg.Runtime.Orleans`)

For multi-replica scale, crash-safe outbox replay, and durable multi-day human SLA timers (`sla: 8h on_timeout -> default_reject`), host actors on the single domain-agnostic **`OrgActorGrain`**:

```csharp
builder.UseOrleans(silo =>
{
    silo.UseAzureStorageClustering(...)
        .AddAzureTableGrainStorage("org-actors", ...)
        .UseAzureTableReminderService(...);
});

builder.Services.AddSingleton(bundle);
builder.Services.AddSingleton<IOrleansEffectHost, FoundryOrleansEffectHost>();
```

Every keyed `.aorg` actor automatically addresses grain key `"{ActorName}::{EntityKey}"` (e.g., `RefundGateActor::T-250`):
1. `OrgActorGrain` runs `OrgStepKernel` in memory, writes `{FieldsJson, ProcessedEnvelopeIds, PendingOutbox}` atomically via `WriteStateAsync()`, and only then flushes irreversible tool calls.
2. If the pod crashes mid-outbox, the next activation resumes pending outbox items using the exact same `IdempotencyKey`.
3. `request_approval` registers a real **Orleans Reminder** for the role's `sla` duration so `on_timeout` fires reliably even across restarts.
