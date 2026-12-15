using System.Text;
using AutoOrg.Core;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Placement;
using Orleans.Runtime;
using Orleans.Storage;
using Orleans.Timers;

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

    public PendingApprovalGateDto Copy() => new()
    {
        RequestId = RequestId,
        CorrelationId = CorrelationId,
        ActorName = ActorName,
        ActorKey = ActorKey,
        KeyField = KeyField,
        RoleName = RoleName,
        BoundHash = BoundHash,
        ActorStateJson = new Dictionary<string, string>(ActorStateJson, StringComparer.Ordinal),
        RequestedAt = RequestedAt,
        Resolving = Resolving,
        ClaimedDecision = ClaimedDecision,
        ExpiresAt = ExpiresAt
    };
}

/// <summary>
/// Delivers <c>ApprovalGranted</c> for a durably committed approval decision (registered by the host),
/// so <see cref="OrgApprovalGateGrain"/> can complete outbox delivery from its reminder after a silo failover.
/// </summary>
public interface IOrleansApprovalDeliverer
{
    Task DeliverGrantedAsync(PendingApprovalGateDto gate, CancellationToken ct);
}

/// <summary>
/// Deterministic partitioning of Orleans approval gates across per-request gate grains and fixed shard index grains.
/// </summary>
public static class OrgApprovalShards
{
    public const int ShardCount = 16;

    /// <summary>Stable FNV-1a 32-bit shard index (process-independent, unlike <see cref="string.GetHashCode()"/>).</summary>
    public static int ShardIndex(string requestId)
    {
        uint hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(requestId))
        {
            hash ^= b;
            hash *= 16777619u;
        }
        return (int)(hash % ShardCount);
    }

    public static string ShardKey(string scope, int shardIndex) => $"{scope}|shard:{shardIndex}";
    public static string ShardKeyFor(string scope, string requestId) => ShardKey(scope, ShardIndex(requestId));
    public static string GateKey(string scope, string requestId) => OrleansInboxKeys.Join(scope, requestId);
}

[GenerateSerializer]
public sealed class ApprovalInboxRecord
{
    [Id(0)] public Dictionary<string, PendingApprovalGateDto> Gates { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Legacy per-org approval inbox grain kept for one-time migration of gates parked before partitioning (#101).
/// </summary>
public interface IOrgApprovalInboxGrain : IGrainWithStringKey
{
    Task<int> MigrateToPartitionedAsync();
}

public sealed class OrgApprovalInboxGrain(
    [PersistentState("approvalInbox", "AutoOrgStore")] IPersistentState<ApprovalInboxRecord> storage)
    : Grain, IOrgApprovalInboxGrain
{
    public async Task<int> MigrateToPartitionedAsync()
    {
        if (storage.State.Gates.Count == 0)
        {
            DeactivateOnIdle();
            return 0;
        }
        var scope = this.GetPrimaryKeyString();
        var gates = storage.State.Gates.Values.ToList();
        foreach (var gate in gates)
        {
            await GrainFactory
                .GetGrain<IOrgApprovalGateGrain>(OrgApprovalShards.GateKey(scope, gate.RequestId))
                .UpsertAsync(gate.Copy());
        }
        await storage.ClearStateAsync();
        storage.State = new ApprovalInboxRecord();
        DeactivateOnIdle();
        return gates.Count;
    }
}

[GenerateSerializer]
public sealed class ApprovalGateState
{
    [Id(0)] public PendingApprovalGateDto? Gate { get; set; }
    [Id(1)] public bool Decided { get; set; }
    [Id(2)] public bool? DecidedApproved { get; set; }
    [Id(3)] public bool DeliveryPending { get; set; }
    [Id(4)] public DateTimeOffset? DecidedAtUtc { get; set; }
    [Id(5)] public bool NeedsReindex { get; set; }

    public ApprovalGateState Copy() => new()
    {
        Gate = Gate?.Copy(),
        Decided = Decided,
        DecidedApproved = DecidedApproved,
        DeliveryPending = DeliveryPending,
        DecidedAtUtc = DecidedAtUtc,
        NeedsReindex = NeedsReindex
    };
}

[GenerateSerializer]
public sealed class ApprovalShardState
{
    [Id(0)] public Dictionary<string, long> PendingIds { get; set; } = new(StringComparer.Ordinal);

    public ApprovalShardState Copy() => new()
    {
        PendingIds = new Dictionary<string, long>(PendingIds, StringComparer.Ordinal)
    };
}

/// <summary>
/// One parked human approval gate (grain key = <c>{scope}|{requestId}</c>). Stores a single gate record so
/// park and decide scale horizontally across silos with O(1) state size, and commits approved decisions as a
/// durable outbox backed by a reminder so failover never leaves a ghost pending gate.
/// </summary>
public interface IOrgApprovalGateGrain : IGrainWithStringKey
{
    Task UpsertAsync(PendingApprovalGateDto gate);
    /// <summary>Returns the gate if it is pending or awaiting outbox delivery completion, or null once decided and delivered.</summary>
    Task<PendingApprovalGateDto?> FindAsync();
    /// <summary>Returns the gate only while it is still pending (never after a decision has been committed).</summary>
    Task<PendingApprovalGateDto?> GetPendingAsync();
    Task<PendingApprovalGateDto?> TryClaimAsync(bool approved);
    Task<PendingApprovalGateDto?> TryResolveExpiredAsync(DateTimeOffset now, PendingApprovalGateDto? replacement);
    Task BackfillExpiresAtAsync(Dictionary<string, TimeSpan> roleSlas);
    Task ReleaseClaimAsync();
    Task<PendingApprovalGateDto?> TryRemoveAsync();
}

/// <summary>
/// One shard of the pending-approval index for an org (grain key = <c>{scope}|shard:{0..15}</c>).
/// Holds only request IDs and timestamps; <see cref="IOrgApprovalGateGrain"/> remains the source of truth.
/// Never calls back into gate grains, avoiding non-reentrant deadlock cycles.
/// </summary>
public interface IOrgApprovalShardGrain : IGrainWithStringKey
{
    Task AddAsync(string requestId, long requestedAtUtcTicks);
    Task RemoveAsync(string requestId);
    Task RemoveManyAsync(List<string> requestIds);
    Task<List<string>> ListIdsAsync();
}

internal static class ApprovalStateConflictRetry
{
    public const int MaxAttempts = 4;

    public static async Task<T> RunAsync<TState, T>(
        IPersistentState<TState> storage,
        Func<TState, TState> clone,
        Func<TState, (bool Dirty, T Result)> mutate)
    {
        for (var attempt = 0; ; attempt++)
        {
            var before = clone(storage.State);
            var (dirty, result) = mutate(storage.State);
            if (!dirty) return result;
            try
            {
                await storage.WriteStateAsync();
                return result;
            }
            catch (InconsistentStateException) when (attempt + 1 < MaxAttempts)
            {
                storage.State = before;
                await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)));
                await storage.ReadStateAsync();
            }
            catch
            {
                storage.State = before;
                throw;
            }
        }
    }
}

[PreferLocalPlacement]
public sealed class OrgApprovalGateGrain(
    [PersistentState("approvalGate", "AutoOrgStore")] IPersistentState<ApprovalGateState> storage,
    IReminderRegistry reminders,
    IServiceProvider services)
    : Grain, IOrgApprovalGateGrain, IRemindable
{
    public const string DeliverReminder = "approval-deliver";
    private static readonly TimeSpan DeliverPeriod = TimeSpan.FromMinutes(1);

    private string Scope => OrleansInboxKeys.Split(this.GetPrimaryKeyString()).Scope;
    private string RequestId => OrleansInboxKeys.Split(this.GetPrimaryKeyString()).Id;
    private IOrgApprovalShardGrain Shard => GrainFactory.GetGrain<IOrgApprovalShardGrain>(OrgApprovalShards.ShardKeyFor(Scope, RequestId));

    public async Task UpsertAsync(PendingApprovalGateDto gate)
    {
        var indexed = await ApprovalStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
        {
            if (s.Decided) return (false, false);
            // Preserve original RequestedAt/ExpiresAt on outbox redelivery.
            if (s.Gate is not null) return (false, true);
            s.Gate = gate.Copy();
            return (true, true);
        });
        if (indexed)
            await Shard.AddAsync(gate.RequestId, gate.RequestedAt.UtcTicks);
    }

    public Task<PendingApprovalGateDto?> FindAsync()
        => Task.FromResult(storage.State.Gate is { } g && (!storage.State.Decided || storage.State.DeliveryPending) ? g.Copy() : null);

    public Task<PendingApprovalGateDto?> GetPendingAsync()
        => Task.FromResult(!storage.State.Decided && storage.State.Gate is { } g ? g.Copy() : null);

    public async Task<PendingApprovalGateDto?> TryClaimAsync(bool approved)
    {
        if (approved && storage.State.Gate is not null && (!storage.State.Decided || storage.State.DeliveryPending))
            await reminders.RegisterOrUpdateReminder(this.GetGrainId(), DeliverReminder, DeliverPeriod, DeliverPeriod);

        var claimed = await ApprovalStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
        {
            if (s.Gate is null || (s.Decided && !s.DeliveryPending))
                return (false, (PendingApprovalGateDto?)null);
            if (s.Gate.Resolving && s.Gate.ClaimedDecision != approved)
                return (false, (PendingApprovalGateDto?)null);
            s.Gate.Resolving = true;
            s.Gate.ClaimedDecision = approved;
            if (approved)
            {
                s.Decided = true;
                s.DecidedApproved = true;
                s.DeliveryPending = true;
                s.NeedsReindex = false;
                s.DecidedAtUtc ??= DateTimeOffset.UtcNow;
            }
            return (true, s.Gate.Copy());
        });

        if (claimed is null && approved && !storage.State.NeedsReindex)
            await TryStopReminderAsync(DeliverReminder);
        else if (claimed is not null && approved)
            await TryRemoveFromShardAsync();

        return claimed;
    }

    public async Task<PendingApprovalGateDto?> TryResolveExpiredAsync(DateTimeOffset now, PendingApprovalGateDto? replacement)
    {
        var sameIdReplacement = replacement is not null && string.Equals(replacement.RequestId, RequestId, StringComparison.Ordinal);
        var expired = await ApprovalStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
        {
            if (s.Decided || s.Gate is not { Resolving: false, ExpiresAt: { } exp } gate || now < exp)
                return (false, (PendingApprovalGateDto?)null);
            var previous = gate.Copy();
            if (sameIdReplacement)
            {
                s.Gate = replacement!.Copy();
                s.NeedsReindex = false;
            }
            else
            {
                s.Gate = null;
                s.Decided = true;
                s.DeliveryPending = false;
                s.NeedsReindex = false;
                s.DecidedAtUtc ??= now;
            }
            return (true, previous);
        });

        if (expired is null) return null;

        if (sameIdReplacement)
        {
            await Shard.AddAsync(replacement!.RequestId, replacement.RequestedAt.UtcTicks);
            return expired;
        }

        await TryStopReminderAsync(DeliverReminder);
        await TryRemoveFromShardAsync();
        if (replacement is not null)
        {
            await GrainFactory
                .GetGrain<IOrgApprovalGateGrain>(OrgApprovalShards.GateKey(Scope, replacement.RequestId))
                .UpsertAsync(replacement.Copy());
        }
        DeactivateOnIdle();
        return expired;
    }

    public Task BackfillExpiresAtAsync(Dictionary<string, TimeSpan> roleSlas)
        => ApprovalStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
        {
            if (s.Decided || s.Gate is not { ExpiresAt: null } gate) return (false, false);
            if (!roleSlas.TryGetValue(gate.RoleName, out var sla)) return (false, false);
            gate.ExpiresAt = gate.RequestedAt + sla;
            return (true, true);
        });

    public async Task ReleaseClaimAsync()
    {
        if (storage.State.Gate is not null && (!storage.State.Decided || storage.State.DeliveryPending))
            await reminders.RegisterOrUpdateReminder(this.GetGrainId(), DeliverReminder, DeliverPeriod, DeliverPeriod);

        var restored = await ApprovalStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
        {
            if (s.Gate is null || (s.Decided && !s.DeliveryPending)) return (false, (PendingApprovalGateDto?)null);
            s.Gate.Resolving = false;
            s.Gate.ClaimedDecision = null;
            s.Decided = false;
            s.DecidedApproved = null;
            s.DeliveryPending = false;
            s.DecidedAtUtc = null;
            s.NeedsReindex = true;
            return (true, s.Gate.Copy());
        });
        if (restored is not null)
        {
            await TryCompleteReindexAsync(restored);
        }
        else if (!storage.State.DeliveryPending && !storage.State.NeedsReindex)
        {
            await TryStopReminderAsync(DeliverReminder);
        }
    }

    public async Task<PendingApprovalGateDto?> TryRemoveAsync()
    {
        var removed = await ApprovalStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
        {
            if (s.Gate is null && s.Decided && !s.DeliveryPending && !s.NeedsReindex) return (false, (PendingApprovalGateDto?)null);
            var previous = s.Gate?.Copy();
            s.Gate = null;
            s.Decided = true;
            s.DeliveryPending = false;
            s.NeedsReindex = false;
            s.DecidedAtUtc ??= DateTimeOffset.UtcNow;
            return (true, previous);
        });
        await TryStopReminderAsync(DeliverReminder);
        await TryRemoveFromShardAsync();
        // Retain the lightweight Decided tombstone durably so delayed request_approval outbox retries can never resurrect it.
        DeactivateOnIdle();
        return removed;
    }

    public async Task ReceiveReminder(string reminderName, TickStatus status)
    {
        if (reminderName != DeliverReminder) return;

        if (storage.State.NeedsReindex && !storage.State.Decided && storage.State.Gate is { } pending)
        {
            await TryCompleteReindexAsync(pending.Copy());
            return;
        }

        if (!storage.State.DeliveryPending || storage.State.Gate is null)
        {
            await TryStopReminderAsync(DeliverReminder);
            // Only prune the shard index when the gate is actually decided or absent; never prune a live undecided gate.
            if (storage.State.Decided || storage.State.Gate is null)
                await TryRemoveFromShardAsync();
            return;
        }

        var deliverer = services.GetService<IOrleansApprovalDeliverer>();
        if (deliverer is null) return;
        try
        {
            await deliverer.DeliverGrantedAsync(storage.State.Gate.Copy(), CancellationToken.None);
            await TryRemoveAsync();
        }
        catch (OrgSecurityViolationException)
        {
            // Gate already expired by role SLA; finalize tombstone so it never lingers.
            await TryRemoveAsync();
        }
        catch
        {
            // Transient error: keep DeliverReminder registered for the next tick.
        }
    }

    private async Task TryCompleteReindexAsync(PendingApprovalGateDto restored)
    {
        try
        {
            await Shard.AddAsync(restored.RequestId, restored.RequestedAt.UtcTicks);
            await ApprovalStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
            {
                if (!s.NeedsReindex) return (false, false);
                s.NeedsReindex = false;
                return (true, true);
            });
            if (!storage.State.DeliveryPending)
                await TryStopReminderAsync(DeliverReminder);
        }
        catch
        {
            // Keep NeedsReindex + DeliverReminder active so the next reminder tick retries reindexing.
        }
    }

    private async Task TryRemoveFromShardAsync()
    {
        try { await Shard.RemoveAsync(RequestId); }
        catch { /* shard lazily prunes decided IDs on ListAsync */ }
    }

    private async Task TryStopReminderAsync(string name)
    {
        try
        {
            var existing = await reminders.GetReminder(this.GetGrainId(), name);
            if (existing is not null) await reminders.UnregisterReminder(this.GetGrainId(), existing);
        }
        catch { /* reminder tick is idempotent */ }
    }
}

[PreferLocalPlacement]
public sealed class OrgApprovalShardGrain(
    [PersistentState("approvalShard", "AutoOrgStore")] IPersistentState<ApprovalShardState> storage)
    : Grain, IOrgApprovalShardGrain
{
    public Task AddAsync(string requestId, long requestedAtUtcTicks)
        => ApprovalStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
        {
            if (s.PendingIds.TryGetValue(requestId, out var existing) && existing == requestedAtUtcTicks)
                return (false, true);
            s.PendingIds[requestId] = requestedAtUtcTicks;
            return (true, true);
        });

    public Task RemoveAsync(string requestId)
        => ApprovalStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
            s.PendingIds.Remove(requestId) ? (true, true) : (false, false));

    public Task RemoveManyAsync(List<string> requestIds)
        => ApprovalStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
        {
            var changed = false;
            foreach (var id in requestIds)
                changed |= s.PendingIds.Remove(id);
            return (changed, changed);
        });

    public Task<List<string>> ListIdsAsync()
        => Task.FromResult(storage.State.PendingIds.Keys.ToList());
}
