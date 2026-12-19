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
public sealed class PendingRoleTaskDto
{
    [Id(0)] public string TaskId { get; set; } = "";
    [Id(1)] public string CorrelationId { get; set; } = "";
    [Id(2)] public string ActorName { get; set; } = "";
    [Id(3)] public string ActorKey { get; set; } = "";
    [Id(4)] public string? KeyField { get; set; }
    [Id(5)] public string RoleName { get; set; } = "";
    [Id(6)] public string TaskName { get; set; } = "";
    [Id(7)] public string BoundHash { get; set; } = "";
    [Id(8)] public Dictionary<string, string> ContextArgsJson { get; set; } = new(StringComparer.Ordinal);
    [Id(9)] public Dictionary<string, string> ActorStateJson { get; set; } = new(StringComparer.Ordinal);
    [Id(10)] public DateTimeOffset RequestedAt { get; set; }
    [Id(11)] public bool Resolving { get; set; }
    [Id(12)] public string? ClaimedResponseJson { get; set; }
    [Id(13)] public string? ClaimedPrincipalId { get; set; }
    [Id(14)] public DateTimeOffset? ExpiresAt { get; set; }
    [Id(15)] public string? EffectId { get; set; }
    [Id(16)] public string? RootEnvelopeId { get; set; }

    public PendingRoleTaskDto Copy() => new()
    {
        TaskId = TaskId,
        CorrelationId = CorrelationId,
        ActorName = ActorName,
        ActorKey = ActorKey,
        KeyField = KeyField,
        RoleName = RoleName,
        TaskName = TaskName,
        BoundHash = BoundHash,
        ContextArgsJson = new Dictionary<string, string>(ContextArgsJson, StringComparer.Ordinal),
        ActorStateJson = new Dictionary<string, string>(ActorStateJson, StringComparer.Ordinal),
        RequestedAt = RequestedAt,
        Resolving = Resolving,
        ClaimedResponseJson = ClaimedResponseJson,
        ClaimedPrincipalId = ClaimedPrincipalId,
        ExpiresAt = ExpiresAt,
        EffectId = EffectId,
        RootEnvelopeId = RootEnvelopeId
    };
}

/// <summary>
/// Delivers a durably committed role task response envelope (registered by the host),
/// so <see cref="OrgRoleTaskGrain"/> can complete outbox delivery from its reminder after a silo failover.
/// </summary>
public interface IOrleansRoleTaskDeliverer
{
    Task DeliverResponseAsync(PendingRoleTaskDto task, CancellationToken ct);
}

/// <summary>
/// Deterministic partitioning of Orleans role tasks across per-task grains and fixed shard index grains.
/// </summary>
public static class OrgRoleTaskShards
{
    public const int ShardCount = 16;

    public static int ShardIndex(string taskId)
    {
        uint hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(taskId))
        {
            hash ^= b;
            hash *= 16777619u;
        }
        return (int)(hash % ShardCount);
    }

    public static string ShardKey(string scope, int shardIndex) => $"{scope}|rtshard:{shardIndex}";
    public static string ShardKeyFor(string scope, string taskId) => ShardKey(scope, ShardIndex(taskId));
    public static string TaskKey(string scope, string taskId) => OrleansInboxKeys.Join(scope, taskId);
}

[GenerateSerializer]
public sealed class RoleTaskGateState
{
    [Id(0)] public PendingRoleTaskDto? Task { get; set; }
    [Id(1)] public bool Decided { get; set; }
    [Id(2)] public bool DeliveryPending { get; set; }
    [Id(3)] public DateTimeOffset? DecidedAtUtc { get; set; }
    [Id(4)] public bool NeedsReindex { get; set; }

    public RoleTaskGateState Copy() => new()
    {
        Task = Task?.Copy(),
        Decided = Decided,
        DeliveryPending = DeliveryPending,
        DecidedAtUtc = DecidedAtUtc,
        NeedsReindex = NeedsReindex
    };
}

[GenerateSerializer]
public sealed class RoleTaskShardState
{
    [Id(0)] public Dictionary<string, long> PendingIds { get; set; } = new(StringComparer.Ordinal);

    public RoleTaskShardState Copy() => new()
    {
        PendingIds = new Dictionary<string, long>(PendingIds, StringComparer.Ordinal)
    };
}

public interface IOrgRoleTaskGrain : IGrainWithStringKey
{
    Task UpsertAsync(PendingRoleTaskDto task);
    Task<PendingRoleTaskDto?> FindAsync();
    Task<PendingRoleTaskDto?> GetPendingAsync();
    Task<PendingRoleTaskDto?> TryClaimAsync(string responseJson, string principalId);
    Task<PendingRoleTaskDto?> TryResolveExpiredAsync(DateTimeOffset now, PendingRoleTaskDto? replacement);
    Task ApplyRoleSlasAsync(Dictionary<string, TimeSpan> roleSlas);
    Task ReleaseClaimAsync();
    Task<PendingRoleTaskDto?> TryRemoveAsync();
}

public interface IOrgRoleTaskShardGrain : IGrainWithStringKey
{
    Task AddAsync(string taskId, long requestedAtUtcTicks);
    Task RemoveAsync(string taskId);
    Task RemoveManyAsync(List<string> taskIds);
    Task<List<string>> ListIdsAsync();
}

internal static class RoleTaskStateConflictRetry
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
public sealed class OrgRoleTaskGrain(
    [PersistentState("roleTask", "AutoOrgStore")] IPersistentState<RoleTaskGateState> storage,
    IReminderRegistry reminders,
    IServiceProvider services)
    : Grain, IOrgRoleTaskGrain, IRemindable
{
    public const string DeliverReminder = "roletask-deliver";
    private static readonly TimeSpan DeliverPeriod = TimeSpan.FromMinutes(1);

    private string Scope => OrleansInboxKeys.Split(this.GetPrimaryKeyString()).Scope;
    private string TaskId => OrleansInboxKeys.Split(this.GetPrimaryKeyString()).Id;
    private IOrgRoleTaskShardGrain Shard => GrainFactory.GetGrain<IOrgRoleTaskShardGrain>(OrgRoleTaskShards.ShardKeyFor(Scope, TaskId));

    public async Task UpsertAsync(PendingRoleTaskDto task)
    {
        var indexed = await RoleTaskStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
        {
            if (s.Decided) return (false, false);
            if (s.Task is not null) return (false, true);
            s.Task = task.Copy();
            return (true, true);
        });
        if (indexed)
            await Shard.AddAsync(task.TaskId, task.RequestedAt.UtcTicks);
    }

    public Task<PendingRoleTaskDto?> FindAsync()
        => Task.FromResult(storage.State.Task is { } g && (!storage.State.Decided || storage.State.DeliveryPending) ? g.Copy() : null);

    public Task<PendingRoleTaskDto?> GetPendingAsync()
        => Task.FromResult(!storage.State.Decided && storage.State.Task is { } g ? g.Copy() : null);

    public async Task<PendingRoleTaskDto?> TryClaimAsync(string responseJson, string principalId)
    {
        if (storage.State.Task is not null && (!storage.State.Decided || storage.State.DeliveryPending))
            await reminders.RegisterOrUpdateReminder(this.GetGrainId(), DeliverReminder, DeliverPeriod, DeliverPeriod);

        var claimed = await RoleTaskStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
        {
            if (s.Task is null || (s.Decided && !s.DeliveryPending))
                return (false, (PendingRoleTaskDto?)null);
            if (s.Task.Resolving && (!string.Equals(s.Task.ClaimedResponseJson, responseJson, StringComparison.Ordinal)
                || !string.Equals(s.Task.ClaimedPrincipalId, principalId, StringComparison.Ordinal)))
                return (false, (PendingRoleTaskDto?)null);
            s.Task.Resolving = true;
            s.Task.ClaimedResponseJson = responseJson;
            s.Task.ClaimedPrincipalId = principalId;
            s.Decided = true;
            s.DeliveryPending = true;
            s.NeedsReindex = false;
            s.DecidedAtUtc ??= DateTimeOffset.UtcNow;
            return (true, s.Task.Copy());
        });

        if (claimed is null && !storage.State.NeedsReindex)
            await TryStopReminderAsync(DeliverReminder);
        else if (claimed is not null)
            await TryRemoveFromShardAsync();

        return claimed;
    }

    public async Task<PendingRoleTaskDto?> TryResolveExpiredAsync(DateTimeOffset now, PendingRoleTaskDto? replacement)
    {
        var sameIdReplacement = replacement is not null && string.Equals(replacement.TaskId, TaskId, StringComparison.Ordinal);
        var expired = await RoleTaskStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
        {
            if (s.Decided || s.Task is not { Resolving: false, ExpiresAt: { } exp } task || now < exp)
                return (false, (PendingRoleTaskDto?)null);
            var previous = task.Copy();
            if (sameIdReplacement)
            {
                s.Task = replacement!.Copy();
                s.NeedsReindex = false;
            }
            else
            {
                s.Task = null;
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
            await Shard.AddAsync(replacement!.TaskId, replacement.RequestedAt.UtcTicks);
            return expired;
        }

        await TryStopReminderAsync(DeliverReminder);
        await TryRemoveFromShardAsync();
        if (replacement is not null)
        {
            await GrainFactory
                .GetGrain<IOrgRoleTaskGrain>(OrgRoleTaskShards.TaskKey(Scope, replacement.TaskId))
                .UpsertAsync(replacement.Copy());
        }
        DeactivateOnIdle();
        return expired;
    }

    public Task ApplyRoleSlasAsync(Dictionary<string, TimeSpan> roleSlas)
        => RoleTaskStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
        {
            if (s.Decided || s.Task is not { ExpiresAt: null } task) return (false, false);
            if (!roleSlas.TryGetValue(task.RoleName, out var sla)) return (false, false);
            task.ExpiresAt = task.RequestedAt + sla;
            return (true, true);
        });

    public async Task ReleaseClaimAsync()
    {
        if (storage.State.Task is not null && (!storage.State.Decided || storage.State.DeliveryPending))
            await reminders.RegisterOrUpdateReminder(this.GetGrainId(), DeliverReminder, DeliverPeriod, DeliverPeriod);

        var restored = await RoleTaskStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
        {
            if (s.Task is null || (s.Decided && !s.DeliveryPending)) return (false, (PendingRoleTaskDto?)null);
            s.Task.Resolving = false;
            s.Task.ClaimedResponseJson = null;
            s.Task.ClaimedPrincipalId = null;
            s.Decided = false;
            s.DeliveryPending = false;
            s.DecidedAtUtc = null;
            s.NeedsReindex = true;
            return (true, s.Task.Copy());
        });
        if (restored is not null)
            await TryCompleteReindexAsync(restored);
        else if (!storage.State.DeliveryPending && !storage.State.NeedsReindex)
            await TryStopReminderAsync(DeliverReminder);
    }

    public async Task<PendingRoleTaskDto?> TryRemoveAsync()
    {
        var removed = await RoleTaskStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
        {
            if (s.Task is null && s.Decided && !s.DeliveryPending && !s.NeedsReindex) return (false, (PendingRoleTaskDto?)null);
            var previous = s.Task?.Copy();
            s.Task = null;
            s.Decided = true;
            s.DeliveryPending = false;
            s.NeedsReindex = false;
            s.DecidedAtUtc ??= DateTimeOffset.UtcNow;
            return (true, previous);
        });
        await TryStopReminderAsync(DeliverReminder);
        await TryRemoveFromShardAsync();
        DeactivateOnIdle();
        return removed;
    }

    public async Task ReceiveReminder(string reminderName, TickStatus status)
    {
        if (reminderName != DeliverReminder) return;

        if (storage.State.NeedsReindex && !storage.State.Decided && storage.State.Task is { } pending)
        {
            await TryCompleteReindexAsync(pending.Copy());
            return;
        }

        if (!storage.State.DeliveryPending || storage.State.Task is null)
        {
            await TryStopReminderAsync(DeliverReminder);
            if (storage.State.Decided || storage.State.Task is null)
                await TryRemoveFromShardAsync();
            return;
        }

        var deliverer = services.GetService<IOrleansRoleTaskDeliverer>();
        if (deliverer is null) return;
        try
        {
            await deliverer.DeliverResponseAsync(storage.State.Task.Copy(), CancellationToken.None);
            await TryRemoveAsync();
        }
        catch (OrgSecurityViolationException)
        {
            await TryRemoveAsync();
        }
        catch
        {
            // Transient error: keep DeliverReminder registered for the next tick.
        }
    }

    private async Task TryCompleteReindexAsync(PendingRoleTaskDto restored)
    {
        try
        {
            await Shard.AddAsync(restored.TaskId, restored.RequestedAt.UtcTicks);
            await RoleTaskStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
            {
                if (!s.NeedsReindex) return (false, false);
                s.NeedsReindex = false;
                return (true, true);
            });
            if (!storage.State.DeliveryPending)
                await TryStopReminderAsync(DeliverReminder);
        }
        catch { }
    }

    private async Task TryRemoveFromShardAsync()
    {
        try { await Shard.RemoveAsync(TaskId); }
        catch { }
    }

    private async Task TryStopReminderAsync(string name)
    {
        try
        {
            var existing = await reminders.GetReminder(this.GetGrainId(), name);
            if (existing is not null) await reminders.UnregisterReminder(this.GetGrainId(), existing);
        }
        catch { }
    }
}

[PreferLocalPlacement]
public sealed class OrgRoleTaskShardGrain(
    [PersistentState("roleTaskShard", "AutoOrgStore")] IPersistentState<RoleTaskShardState> storage)
    : Grain, IOrgRoleTaskShardGrain
{
    public Task AddAsync(string taskId, long requestedAtUtcTicks)
        => RoleTaskStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
        {
            if (s.PendingIds.ContainsKey(taskId)) return (false, 0);
            s.PendingIds[taskId] = requestedAtUtcTicks;
            return (true, 0);
        });

    public Task RemoveAsync(string taskId)
        => RoleTaskStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
        {
            if (!s.PendingIds.Remove(taskId)) return (false, 0);
            return (true, 0);
        });

    public Task RemoveManyAsync(List<string> taskIds)
        => RoleTaskStateConflictRetry.RunAsync(storage, s => s.Copy(), s =>
        {
            var dirty = false;
            foreach (var id in taskIds) dirty |= s.PendingIds.Remove(id);
            return (dirty, 0);
        });

    public Task<List<string>> ListIdsAsync()
        => Task.FromResult(storage.State.PendingIds.OrderBy(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key).ToList());
}
