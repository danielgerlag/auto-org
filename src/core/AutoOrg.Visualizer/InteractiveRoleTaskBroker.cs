using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Visualizer;

public sealed record PendingUiRoleTask(
    string TaskId,
    string CorrelationId,
    string ActorName,
    string RoleName,
    string TaskName,
    string BoundHash,
    IReadOnlyDictionary<string, object?> ContextArgs,
    RoleTaskSchema? Schema,
    IReadOnlyDictionary<string, object?> ActorStateSnapshot,
    DateTimeOffset RequestedAt,
    string ActorKey = "__singleton__",
    string? RootEnvelopeId = null);

public sealed class InteractiveRoleTaskBroker : IRoleTaskHandler
{
    private readonly IRoleTaskHandler? _autoFallback;
    private readonly ConcurrentDictionary<string, (PendingUiRoleTask Info, TaskCompletionSource<RoleTaskResponse> Tcs)> _pending = new(StringComparer.Ordinal);

    public bool InteractiveMode { get; set; } = true;
    public event Action<PendingUiRoleTask>? OnRoleTaskPending;
    public event Action<string, RoleTaskResponse>? OnRoleTaskResolved;

    public InteractiveRoleTaskBroker(IRoleTaskHandler? autoFallback = null, bool interactiveByDefault = true)
    {
        _autoFallback = autoFallback;
        InteractiveMode = interactiveByDefault;
    }

    public IReadOnlyList<PendingUiRoleTask> GetPending()
        => _pending.Values.Select(v => v.Info).OrderBy(p => p.RequestedAt).ThenBy(p => p.TaskId, StringComparer.Ordinal).ToList();

    public async Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest request, CancellationToken ct = default)
    {
        if (!InteractiveMode && _autoFallback is not null)
        {
            await Task.Delay(750, ct);
            return await _autoFallback.AssignRoleTaskAsync(request, ct);
        }

        var taskId = TaskIdFor(request);
        var info = new PendingUiRoleTask(
            taskId,
            request.CorrelationId,
            request.ActorName,
            request.RoleName,
            request.TaskName,
            request.BoundHash,
            request.ContextArgs,
            request.Schema,
            request.ActorStateSnapshot ?? new Dictionary<string, object?>(StringComparer.Ordinal),
            DateTimeOffset.UtcNow,
            request.ActorKey,
            request.RootEnvelopeId);

        var tcs = new TaskCompletionSource<RoleTaskResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var existing = _pending.GetOrAdd(taskId, (info, tcs));
        if (!ReferenceEquals(existing.Tcs, tcs))
            return await existing.Tcs.Task.WaitAsync(ct);
        OnRoleTaskPending?.Invoke(info);

        using var reg = ct.Register(() =>
        {
            if (_pending.TryRemove(taskId, out var removed))
                removed.Tcs.TrySetCanceled(ct);
        });

        return await tcs.Task;
    }

    /// <summary>Task id for a role task; stable across redeliveries of the same outbox effect.</summary>
    public static string TaskIdFor(RoleTaskRequest request)
        => "rt_" + ActorStateCodec.Digest("autoorg.ui_role_task.v1", request.GateId)[..24];

    public bool TryResolve(string taskId, IReadOnlyDictionary<string, object?> response, string principalId, string? reason = null)
    {
        if (!_pending.TryRemove(taskId, out var entry))
            return false;

        var res = new RoleTaskResponse(response, principalId, TimedOut: false, Reason: reason);
        entry.Tcs.TrySetResult(res);
        OnRoleTaskResolved?.Invoke(taskId, res);
        return true;
    }
}
