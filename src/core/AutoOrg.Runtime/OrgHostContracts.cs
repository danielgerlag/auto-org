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

    /// <summary>Whether results are always text, such as command output, so an actor's result is read as its declared type.</summary>
    bool ReturnsText => false;
}

public sealed record RoleTaskRequest(
    string CorrelationId,
    string ActorName,
    string RoleName,
    string TaskName,
    string BoundHash,
    IReadOnlyDictionary<string, object?> ContextArgs,
    RoleTaskSchema? Schema = null,
    string ActorKey = "__singleton__",
    string? KeyField = null,
    string? EffectId = null,
    DateTimeOffset? ExpiresAt = null,
    IReadOnlyDictionary<string, object?>? ActorStateSnapshot = null,
    string? RootEnvelopeId = null)
{
    /// <summary>
    /// Stable identity of this role task gate: the outbox effect id when known, otherwise a digest of the tuple.
    /// Redelivery of the same outbox effect yields the same id.
    /// </summary>
    public string GateId => !string.IsNullOrWhiteSpace(EffectId)
        ? EffectId
        : "rt_" + ActorStateCodec.Digest("autoorg.role_task.gate.v1", CorrelationId, ActorName, ActorKey, RoleName, TaskName, BoundHash)[..32];
}

public sealed record RoleTaskResponse(
    IReadOnlyDictionary<string, object?> Response,
    string PrincipalId,
    bool TimedOut = false,
    string? Reason = null)
{
    /// <summary>
    /// The task was recorded for a later signed response. The actor stays parked;
    /// this is not a timeout and does not deliver a response envelope yet.
    /// </summary>
    public bool Parked { get; init; }

    /// <summary>
    /// The role that ultimately resolved the task (may differ from the requested role after an SLA escalation).
    /// </summary>
    public string? ResolvedRole { get; init; }
}

public interface IRoleTaskHandler
{
    Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest request, CancellationToken ct = default);
}

public sealed class AutoRespondRoleTaskHandler(
    OrgSpec? spec = null,
    bool preferAuthorize = true,
    string principal = "auto-responder@local") : IRoleTaskHandler
{
    public Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest request, CancellationToken ct = default)
    {
        Dictionary<string, object?> response;
        if (spec is not null && spec.RoleTaskDecls.FirstOrDefault(t => t.Name == request.TaskName) is { } taskDecl)
        {
            response = RoleTaskCodec.BuildDefaultResponse(spec, taskDecl, preferAuthorize);
        }
        else if (request.Schema is { } schema)
        {
            response = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var f in schema.ResponseFields)
            {
                if (f.Optional && f.DefaultValue is not null)
                    response[f.Name] = f.DefaultValue;
                else
                    response[f.Name] = f.Type switch
                    {
                        "Bool" => preferAuthorize,
                        "Int" => preferAuthorize ? 1 : 0,
                        "Float" => preferAuthorize ? 1.0 : 0.0,
                        "Str" => "auto",
                        _ when f.Options is { Count: > 0 } opts => preferAuthorize ? opts[0] : opts[^1],
                        _ => "auto"
                    };
            }
        }
        else
        {
            response = new Dictionary<string, object?>(StringComparer.Ordinal) { ["approved"] = preferAuthorize };
        }
        return Task.FromResult(new RoleTaskResponse(response, principal, TimedOut: false, Reason: $"Auto-responded {request.RoleName}.{request.TaskName} for {request.CorrelationId}"));
    }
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
    IRoleTaskHandler? CreateRoleTaskHandler(IReadOnlyDictionary<string, string> options) => null;
    IReadOnlyList<OrgPayloadPreset> GetPresets(IReadOnlyDictionary<string, string> options) => [];
    void AttachSandboxes(AgentSandboxManager sandboxes, SandboxProfileEntry? defaultProfile) { }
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
