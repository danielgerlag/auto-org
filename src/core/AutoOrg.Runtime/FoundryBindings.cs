using AutoOrg.Core;

namespace AutoOrg.Runtime.Foundry;

public sealed record ModelTierBinding(
    string Deployment,
    string Protocol = "chat_completions", // "chat_completions" | "responses"
    string Provider = "foundry",          // "foundry" | "copilot_sdk"
    string? ReasoningEffort = null,
    IReadOnlyList<string>? AllowBuiltinTools = null,
    string? SystemMessageMode = null,
    double InputUsdPer1M = 0.0,
    double OutputUsdPer1M = 0.0);

public sealed record FoundryRuntimeConfig(
    string Endpoint,
    IReadOnlyDictionary<string, ModelTierBinding> ModelTiers,
    IReadOnlyDictionary<string, DecisionTierBinding> DecisionTiers,
    IReadOnlyDictionary<string, double>? TunableOverrides = null,
    IReadOnlyDictionary<string, MemoryBindingEntry>? MemoryBindings = null,
    string? BaseDirectory = null,
    ThreadStoreBindingEntry? ThreadBinding = null,
    IReadOnlyDictionary<string, ToolBindingEntry>? ToolBindings = null,
    IReadOnlyDictionary<string, SkillBindingEntry>? SkillBindings = null,
    CopilotBindingEntry? CopilotBinding = null,
    CompactionBindingEntry? ThreadCompaction = null,
    IReadOnlyDictionary<string, CompactionBindingEntry>? AgentCompactions = null,
    ActorStoreBindingEntry? ActorBinding = null,
    CheckpointerBindingEntry? CheckpointerBinding = null,
    TelemetryBindingEntry? TelemetryBinding = null,
    ShadowBindingEntry? ShadowBinding = null,
    IReadOnlyDictionary<string, ExternBindingEntry>? ExternBindings = null,
    ServerBindingEntry? ServerBinding = null,
    BedrockBindingEntry? Bedrock = null)
{
    public CompactionBindingEntry? ResolveCompaction(string agentName)
    {
        if (AgentCompactions is not null && AgentCompactions.TryGetValue(agentName, out var perAgent))
            return perAgent;
        return ThreadCompaction;
    }

    public static FoundryRuntimeConfig FromBindingsFile(string tomlPath, OrgSpec spec)
    {
        var parsed = OrgBindingsLoader.LoadFile(tomlPath);
        return FromParsed(parsed, spec, Path.GetDirectoryName(Path.GetFullPath(tomlPath)));
    }

    public static FoundryRuntimeConfig FromParsed(OrgBindingsConfig parsed, OrgSpec spec, string? baseDirectory)
    {
        OrgBindingsLoader.ValidateAgainstSpec(parsed, spec);
        return new FoundryRuntimeConfig(
            Endpoint: parsed.Endpoint,
            ModelTiers: parsed.ModelTiers.ToDictionary(
                kv => kv.Key,
                kv => new ModelTierBinding(
                    kv.Value.Deployment,
                    kv.Value.Protocol,
                    kv.Value.Provider,
                    kv.Value.ReasoningEffort,
                    kv.Value.AllowBuiltinTools,
                    kv.Value.SystemMessageMode,
                    kv.Value.InputUsdPer1M,
                    kv.Value.OutputUsdPer1M),
                StringComparer.Ordinal),
            DecisionTiers: parsed.DecisionTiers.ToDictionary(
                kv => kv.Key,
                kv => new DecisionTierBinding(kv.Value.Deployment, kv.Value.Mode, kv.Value.Provider),
                StringComparer.Ordinal),
            TunableOverrides: parsed.Tunables.Count > 0 ? parsed.Tunables : null,
            MemoryBindings: parsed.MemoryBindings.Count > 0 ? parsed.MemoryBindings : null,
            BaseDirectory: baseDirectory,
            ThreadBinding: parsed.Threads,
            ToolBindings: parsed.ToolBindings.Count > 0 ? parsed.ToolBindings : null,
            SkillBindings: parsed.SkillBindings.Count > 0 ? parsed.SkillBindings : null,
            CopilotBinding: parsed.Copilot,
            ThreadCompaction: parsed.ThreadCompaction,
            AgentCompactions: parsed.AgentCompactionBindings.Count > 0 ? parsed.AgentCompactionBindings : null,
            ActorBinding: parsed.Actors,
            CheckpointerBinding: parsed.Checkpointer,
            TelemetryBinding: parsed.Telemetry,
            ShadowBinding: parsed.Shadow,
            ExternBindings: parsed.ExternBindings.Count > 0 ? parsed.ExternBindings : null,
            ServerBinding: parsed.Server,
            Bedrock: parsed.Bedrock);
    }
}

public sealed record DecisionTierBinding(
    string Deployment,
    string Mode = "calibrated_logprobs", // "calibrated_logprobs" | "native_decisions" | "constrained_token"
    string Provider = "foundry");        // "foundry" | "bedrock"

public interface IOrgExternDispatcher
{
    Task<object?> InvokeAsync(string externName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default);
}

public interface IOrgToolAdapter
{
    string ToolName { get; }
    Task<object?> InvokeAsync(
        string opName,
        OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct = default);
}

public sealed record HumanApprovalRequest(
    string CorrelationId,
    string ActorName,
    string RoleName,
    string BoundHash,
    IReadOnlyDictionary<string, object?> ActorStateSnapshot);

public sealed record HumanApprovalDecision(bool Approved, string PrincipalId, string Reason);

public interface IHumanApprovalHandler
{
    Task<HumanApprovalDecision> RequestApprovalAsync(HumanApprovalRequest request, CancellationToken ct = default);
}

public sealed class AutoApproveHumanHandler(string principal = "auto-approver@local") : IHumanApprovalHandler
{
    public Task<HumanApprovalDecision> RequestApprovalAsync(HumanApprovalRequest request, CancellationToken ct = default)
        => Task.FromResult(new HumanApprovalDecision(true, principal, $"Auto-approved {request.RoleName} for {request.CorrelationId}"));
}

public sealed record OrgPayloadPreset(
    string Id,
    string Title,
    string Description,
    string ExternalSender,
    string TargetActor,
    string MsgType,
    Dictionary<string, object?> Payload);

/// <summary>
/// Generic Plane 3 plugin discovered by `aorg viz --tools-assembly &lt;path.dll&gt;` and `aorg run --tools-assembly &lt;path.dll&gt;`.
/// Keeps CLI/visualizer plumbing completely out of example entrypoints (`Program.cs`).
/// </summary>
public interface IOrgToolModule
{
    IReadOnlyList<IOrgToolAdapter> CreateTools(IReadOnlyDictionary<string, string> options);
    IOrgExternDispatcher? CreateExterns(IReadOnlyDictionary<string, string> options) => null;
    IHumanApprovalHandler? CreateApprovalHandler(IReadOnlyDictionary<string, string> options) => null;
    IReadOnlyList<OrgPayloadPreset> GetPresets(IReadOnlyDictionary<string, string> options) => [];
    Task<Dictionary<string, object?>> PrepareInboundPayloadAsync(
        string msgType,
        Dictionary<string, object?> payload,
        IReadOnlyDictionary<string, string> options,
        CancellationToken ct = default) => Task.FromResult(payload);
}

public sealed record FlightEvent(
    DateTimeOffset Timestamp,
    string CorrelationId,
    string Principal,
    string EventKind,
    string Detail,
    long LatencyMs = 0,
    int InputTokens = 0,
    int OutputTokens = 0);

public sealed record ExternalOutputEvent(
    DateTimeOffset Timestamp,
    string EnvelopeId,
    string CorrelationId,
    string Sender,
    string MsgType,
    IReadOnlyDictionary<string, object?> Payload);

public sealed record RealtimeOrgSignal(
    string Type, // "packet" | "node_status" | "actor_state" | "memory_state" | "flight"
    string CorrelationId,
    object Data);
