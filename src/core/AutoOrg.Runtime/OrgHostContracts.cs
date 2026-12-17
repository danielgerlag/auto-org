using AutoOrg.Core;

namespace AutoOrg.Runtime;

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
    IReadOnlyDictionary<string, object?> ActorStateSnapshot,
    string ActorKey = "__singleton__",
    string? KeyField = null,
    string? EffectId = null,
    DateTimeOffset? ExpiresAt = null)
{
    /// <summary>
    /// Stable identity of this gate: the outbox effect id when known, otherwise a digest of the gate tuple.
    /// Redelivery of the same outbox effect yields the same id.
    /// </summary>
    public string GateId => !string.IsNullOrWhiteSpace(EffectId)
        ? EffectId
        : "gate_" + ActorStateCodec.Digest("autoorg.gate.v1", CorrelationId, ActorName, ActorKey, RoleName, BoundHash)[..32];
}

public sealed record HumanApprovalDecision(bool Approved, string PrincipalId, string Reason)
{
    /// <summary>
    /// The gate was recorded for a later signed decision. The actor stays parked;
    /// this is not a rejection and does not inject <c>ApprovalGranted</c>.
    /// </summary>
    public bool Parked { get; init; }

    /// <summary>
    /// The role that ultimately resolved the gate (may differ from the requested role after an SLA escalation).
    /// </summary>
    public string? ResolvedRole { get; init; }
}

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
    int OutputTokens = 0,
    double? CostUsd = null);

/// <summary>An `emit … -> External`. <see cref="RootEnvelopeId"/> is the durable inbox entry whose cascade emitted it, when known.</summary>
public sealed record ExternalOutputEvent(
    DateTimeOffset Timestamp,
    string EnvelopeId,
    string CorrelationId,
    string Sender,
    string MsgType,
    IReadOnlyDictionary<string, object?> Payload,
    string? RootEnvelopeId = null);

public sealed record RealtimeOrgSignal(
    string Type, // "packet" | "node_status" | "actor_state" | "memory_state" | "flight"
    string CorrelationId,
    object Data);
