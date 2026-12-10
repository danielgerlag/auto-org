using AutoOrg.Core;

namespace AutoOrg.Runtime.Foundry;

public sealed record ModelTierBinding(
    string Deployment,
    string Protocol = "chat_completions"); // "chat_completions" | "responses"

public sealed record FoundryRuntimeConfig(
    string Endpoint,
    IReadOnlyDictionary<string, ModelTierBinding> ModelTiers,
    IReadOnlyDictionary<string, DecisionTierBinding> DecisionTiers,
    IReadOnlyDictionary<string, double>? TunableOverrides = null,
    IReadOnlyDictionary<string, MemoryBindingEntry>? MemoryBindings = null,
    string? BaseDirectory = null,
    ThreadStoreBindingEntry? ThreadBinding = null)
{
    public static FoundryRuntimeConfig FromBindingsFile(string tomlPath, OrgSpec spec)
    {
        var parsed = OrgBindingsLoader.LoadFile(tomlPath);
        OrgBindingsLoader.ValidateAgainstSpec(parsed, spec);
        return new FoundryRuntimeConfig(
            Endpoint: parsed.Endpoint,
            ModelTiers: parsed.ModelTiers.ToDictionary(kv => kv.Key, kv => new ModelTierBinding(kv.Value.Deployment, kv.Value.Protocol), StringComparer.Ordinal),
            DecisionTiers: parsed.DecisionTiers.ToDictionary(kv => kv.Key, kv => new DecisionTierBinding(kv.Value.Deployment, kv.Value.Mode), StringComparer.Ordinal),
            TunableOverrides: parsed.Tunables.Count > 0 ? parsed.Tunables : null,
            MemoryBindings: parsed.MemoryBindings.Count > 0 ? parsed.MemoryBindings : null,
            BaseDirectory: Path.GetDirectoryName(Path.GetFullPath(tomlPath)),
            ThreadBinding: parsed.Threads);
    }
}

public sealed record DecisionTierBinding(
    string Deployment,
    string Mode = "calibrated_logprobs"); // "calibrated_logprobs" | "native_decisions"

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
