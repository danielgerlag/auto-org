using Orleans;
using Orleans.Runtime;

namespace AutoOrg.Runtime.Orleans;

[GenerateSerializer]
public sealed class PendingApprovalGateDto
{
    [Id(0)] public string RequestId { get; set; } = "";
    [Id(1)] public string CorrelationId { get; set; } = "";
    [Id(2)] public string ActorName { get; set; } = "";
    [Id(3)] public string ActorKey { get; set; } = "";
    [Id(4)] public string? KeyField { get; set; }
    [Id(5)] public string RoleName { get; set; } = "";
    [Id(6)] public string BoundHash { get; set; } = "";
    [Id(7)] public Dictionary<string, string> ActorStateJson { get; set; } = new(StringComparer.Ordinal);
    [Id(8)] public DateTimeOffset RequestedAt { get; set; }
    [Id(9)] public bool Resolving { get; set; }
    [Id(10)] public bool? ClaimedDecision { get; set; }
    [Id(11)] public DateTimeOffset? ExpiresAt { get; set; }
}

[GenerateSerializer]
public sealed class ApprovalInboxRecord
{
    [Id(0)] public Dictionary<string, PendingApprovalGateDto> Gates { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Cluster-wide inbox of parked human approval gates for one org (grain key = org scope).
/// Mirrors the deferred approval store contract: a claimed gate stays listed until removed,
/// so a retried decision with the same outcome can resubmit its deterministic <c>ApprovalGranted</c>.
/// </summary>
public interface IOrgApprovalInboxGrain : IGrainWithStringKey
{
    Task UpsertAsync(PendingApprovalGateDto gate);
    Task<List<PendingApprovalGateDto>> ListAsync();
    Task<List<PendingApprovalGateDto>> ListExpiredAsync(DateTimeOffset now);
    Task<PendingApprovalGateDto?> FindAsync(string requestId);
    Task<PendingApprovalGateDto?> TryClaimAsync(string requestId, bool approved);
    Task<PendingApprovalGateDto?> TryResolveExpiredAsync(string requestId, DateTimeOffset now, PendingApprovalGateDto? replacement);
    Task BackfillExpiresAtAsync(Dictionary<string, TimeSpan> roleSlas);
    Task ReleaseClaimAsync(string requestId);
    Task<PendingApprovalGateDto?> TryRemoveAsync(string requestId);
}

public sealed class OrgApprovalInboxGrain(
    [PersistentState("approvalInbox", "AutoOrgStore")] IPersistentState<ApprovalInboxRecord> storage)
    : Grain, IOrgApprovalInboxGrain
{
    public async Task UpsertAsync(PendingApprovalGateDto gate)
    {
        // Preserve original RequestedAt/ExpiresAt on outbox redelivery.
        if (storage.State.Gates.ContainsKey(gate.RequestId)) return;
        storage.State.Gates[gate.RequestId] = gate;
        await storage.WriteStateAsync();
    }

    public Task<List<PendingApprovalGateDto>> ListAsync()
        => Task.FromResult(storage.State.Gates.Values.OrderBy(g => g.RequestedAt).ToList());

    public Task<List<PendingApprovalGateDto>> ListExpiredAsync(DateTimeOffset now)
        => Task.FromResult(storage.State.Gates.Values
            .Where(g => !g.Resolving && g.ExpiresAt is { } exp && now >= exp)
            .OrderBy(g => g.ExpiresAt)
            .ToList());

    public Task<PendingApprovalGateDto?> FindAsync(string requestId)
        => Task.FromResult(storage.State.Gates.GetValueOrDefault(requestId));

    public async Task<PendingApprovalGateDto?> TryClaimAsync(string requestId, bool approved)
    {
        if (!storage.State.Gates.TryGetValue(requestId, out var gate)) return null;
        if (gate.Resolving && gate.ClaimedDecision != approved) return null;
        gate.Resolving = true;
        gate.ClaimedDecision = approved;
        await storage.WriteStateAsync();
        return gate;
    }

    public async Task<PendingApprovalGateDto?> TryResolveExpiredAsync(
        string requestId, DateTimeOffset now, PendingApprovalGateDto? replacement)
    {
        if (!storage.State.Gates.TryGetValue(requestId, out var gate)) return null;
        if (gate.Resolving || gate.ExpiresAt is not { } exp || now < exp) return null;
        if (replacement is not null && string.Equals(replacement.RequestId, requestId, StringComparison.Ordinal))
        {
            storage.State.Gates[requestId] = replacement;
        }
        else
        {
            storage.State.Gates.Remove(requestId);
            if (replacement is not null && !storage.State.Gates.ContainsKey(replacement.RequestId))
                storage.State.Gates[replacement.RequestId] = replacement;
        }
        await storage.WriteStateAsync();
        return gate;
    }

    public async Task BackfillExpiresAtAsync(Dictionary<string, TimeSpan> roleSlas)
    {
        bool changed = false;
        foreach (var gate in storage.State.Gates.Values)
        {
            if (gate.ExpiresAt is not null) continue;
            if (!roleSlas.TryGetValue(gate.RoleName, out var sla)) continue;
            gate.ExpiresAt = gate.RequestedAt + sla;
            changed = true;
        }
        if (changed)
            await storage.WriteStateAsync();
    }

    public async Task ReleaseClaimAsync(string requestId)
    {
        if (!storage.State.Gates.TryGetValue(requestId, out var gate)) return;
        gate.Resolving = false;
        gate.ClaimedDecision = null;
        await storage.WriteStateAsync();
    }

    public async Task<PendingApprovalGateDto?> TryRemoveAsync(string requestId)
    {
        if (!storage.State.Gates.Remove(requestId, out var gate)) return null;
        await storage.WriteStateAsync();
        return gate;
    }
}
