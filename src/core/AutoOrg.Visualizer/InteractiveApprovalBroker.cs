using System.Collections.Concurrent;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;

namespace AutoOrg.Visualizer;

public sealed record PendingUiApproval(
    string RequestId,
    string CorrelationId,
    string ActorName,
    string RoleName,
    string BoundHash,
    IReadOnlyDictionary<string, object?> ActorStateSnapshot,
    DateTimeOffset RequestedAt,
    string ActorKey = "__singleton__");

public sealed class InteractiveApprovalBroker : IHumanApprovalHandler
{
    private readonly IHumanApprovalHandler? _autoFallback;
    private readonly ConcurrentDictionary<string, (PendingUiApproval Info, TaskCompletionSource<HumanApprovalDecision> Tcs)> _pending = new(StringComparer.Ordinal);

    public bool InteractiveMode { get; set; } = true;
    public event Action<PendingUiApproval>? OnApprovalPending;
    public event Action<string, HumanApprovalDecision>? OnApprovalResolved;

    public InteractiveApprovalBroker(IHumanApprovalHandler? autoFallback = null, bool interactiveByDefault = true)
    {
        _autoFallback = autoFallback;
        InteractiveMode = interactiveByDefault;
    }

    public IReadOnlyList<PendingUiApproval> GetPending()
        => _pending.Values.Select(v => v.Info).OrderBy(p => p.RequestedAt).ToList();

    public async Task<HumanApprovalDecision> RequestApprovalAsync(HumanApprovalRequest request, CancellationToken ct = default)
    {
        if (!InteractiveMode && _autoFallback is not null)
        {
            await Task.Delay(750, ct); // Brief visual beat so packet animation is clearly visible
            return await _autoFallback.RequestApprovalAsync(request, ct);
        }

        var reqId = RequestIdFor(request);
        var info = new PendingUiApproval(
            reqId,
            request.CorrelationId,
            request.ActorName,
            request.RoleName,
            request.BoundHash,
            request.ActorStateSnapshot,
            DateTimeOffset.UtcNow,
            request.ActorKey);

        var tcs = new TaskCompletionSource<HumanApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        // A redelivered outbox effect asks for the same gate again: share the pending entry instead of listing it twice.
        var existing = _pending.GetOrAdd(reqId, (info, tcs));
        if (!ReferenceEquals(existing.Tcs, tcs))
            return await existing.Tcs.Task.WaitAsync(ct);
        OnApprovalPending?.Invoke(info);

        using var reg = ct.Register(() =>
        {
            if (_pending.TryRemove(reqId, out var removed))
                removed.Tcs.TrySetCanceled(ct);
        });

        return await tcs.Task;
    }

    /// <summary>Request id for a gate; stable across redeliveries of the same outbox effect.</summary>
    public static string RequestIdFor(HumanApprovalRequest request)
        => "apr_" + ActorStateCodec.Digest("autoorg.ui_approval.v1", request.GateId)[..24];

    public bool TryResolve(string requestId, bool approved, string principalId, string reason)
    {
        if (!_pending.TryRemove(requestId, out var entry))
            return false;

        var decision = new HumanApprovalDecision(approved, principalId, reason);
        entry.Tcs.TrySetResult(decision);
        OnApprovalResolved?.Invoke(requestId, decision);
        return true;
    }
}
