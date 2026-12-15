using AutoOrg.Runtime;
using Orleans;
using Orleans.Concurrency;
using Orleans.Placement;
using Orleans.Runtime;
using Orleans.Timers;

namespace AutoOrg.Runtime.Orleans;

[GenerateSerializer]
public sealed class IngressReceiptState
{
    /// <summary>The latest `autoorg.ingress.v1` snapshot of the entry, or null before admission and after purge.</summary>
    [Id(0)] public string? EntryJson { get; set; }
}

[GenerateSerializer]
public sealed class IngressAdmitReply
{
    [Id(0)] public int Decision { get; set; }
    [Id(1)] public string? EntryJson { get; set; }
    [Id(2)] public long LanePosition { get; set; }
    [Id(3)] public long LaneDepth { get; set; }
}

/// <summary>
/// The receipt of one admitted envelope (key <c>{scope}|{envelopeId}</c>): idempotent admission by body hash, the
/// entry's status as last recorded by its lane, and retention through a reminder. Not reentrant, so concurrent
/// submissions of one envelope id are admitted exactly once.
/// </summary>
public interface IIngressReceiptGrain : IGrainWithStringKey
{
    Task<IngressAdmitReply> AdmitAsync(string entryJson, int maxLaneDepth);
    Task RecordAsync(string entryJson);
    Task<string?> GetAsync();
    Task<bool> RequeueAsync();
    Task<bool> CancelAsync(TimeSpan retention);
    Task<bool> DeleteAsync();
}

[PreferLocalPlacement]
public sealed class IngressReceiptGrain(
    [PersistentState("ingressReceipt", "AutoOrgStore")] IPersistentState<IngressReceiptState> storage,
    IReminderRegistry reminders)
    : Grain, IIngressReceiptGrain, IRemindable
{
    public const string ExpireReminder = "ingress-expire";
    private static readonly TimeSpan MinReminder = TimeSpan.FromMinutes(1);

    private string Scope => OrleansInboxKeys.Split(this.GetPrimaryKeyString()).Scope;
    private string EnvelopeId => OrleansInboxKeys.Split(this.GetPrimaryKeyString()).Id;
    private InboxEntry? Entry => storage.State.EntryJson is { } json ? InboxEntryCodec.Parse(json) : null;

    private IIngressLaneGrain Lane(string laneKey) => GrainFactory.GetGrain<IIngressLaneGrain>(OrleansInboxKeys.Join(Scope, laneKey));
    private IIngressReceiptIndexGrain Index(string receiptSha) => GrainFactory.GetGrain<IIngressReceiptIndexGrain>(OrleansInboxKeys.Join(Scope, receiptSha));
    private IIngressScopeGrain ScopeGrain => GrainFactory.GetGrain<IIngressScopeGrain>(Scope);

    public async Task<IngressAdmitReply> AdmitAsync(string entryJson, int maxLaneDepth)
    {
        var incoming = InboxEntryCodec.Parse(entryJson);
        if (Entry is { } existing)
        {
            var position = InboxStatus.IsOpen(existing.Status) ? await Lane(existing.LaneKey).PositionAsync(existing.EnvelopeId) : null;
            return new IngressAdmitReply
            {
                Decision = (int)(existing.Admission.BodySha256 == incoming.Admission.BodySha256 ? InboxAdmitDecision.Duplicate : InboxAdmitDecision.Conflict),
                EntryJson = storage.State.EntryJson,
                LanePosition = position ?? -1
            };
        }
        await Index(incoming.ReceiptIdSha256).SetAsync(incoming.EnvelopeId);
        var reply = await Lane(incoming.LaneKey).EnqueueAsync(entryJson, maxLaneDepth);
        if (!reply.Accepted)
            return new IngressAdmitReply { Decision = (int)InboxAdmitDecision.LaneFull, LanePosition = -1, LaneDepth = reply.Depth };
        storage.State.EntryJson = reply.EntryJson;
        await storage.WriteStateAsync();
        return new IngressAdmitReply
        {
            Decision = (int)InboxAdmitDecision.Admitted, EntryJson = storage.State.EntryJson, LanePosition = reply.Position, LaneDepth = reply.Depth
        };
    }

    public async Task RecordAsync(string entryJson)
    {
        var previousJson = storage.State.EntryJson;
        var previous = Entry;
        var entry = InboxEntryCodec.Parse(entryJson);
        storage.State.EntryJson = entryJson;
        try { await storage.WriteStateAsync(); }
        catch
        {
            // Readers must never see a status that is not durable; the lane retries the record.
            storage.State.EntryJson = previousJson;
            throw;
        }
        if (InboxStatus.IsTerminal(entry.Status)) await ScheduleExpiryAsync(entry);
        if ((previous?.Status == InboxStatus.Dead) != (entry.Status == InboxStatus.Dead))
            _ = ScopeGrain.ReportDeadAsync(entry.EnvelopeId, entry.Status == InboxStatus.Dead);
    }

    public Task<string?> GetAsync() => Task.FromResult(storage.State.EntryJson);

    public async Task<bool> RequeueAsync()
    {
        if (Entry is not { Status: InboxStatus.Dead } dead) return false;
        storage.State.EntryJson = await Lane(dead.LaneKey).RequeueAsync(storage.State.EntryJson!);
        await storage.WriteStateAsync();
        await StopExpiryAsync();
        _ = ScopeGrain.ReportDeadAsync(dead.EnvelopeId, false);
        return true;
    }

    public async Task<bool> CancelAsync(TimeSpan retention)
    {
        if (Entry is not { Status: InboxStatus.Queued } queued) return false;
        if (await Lane(queued.LaneKey).CancelAsync(queued.EnvelopeId, retention) is not { } cancelled) return false;
        storage.State.EntryJson = cancelled;
        await storage.WriteStateAsync();
        await ScheduleExpiryAsync(InboxEntryCodec.Parse(cancelled));
        return true;
    }

    public async Task<bool> DeleteAsync()
    {
        if (Entry is not { } entry || !InboxStatus.IsTerminal(entry.Status)) return false;
        if (entry.Status == InboxStatus.Dead) await Lane(entry.LaneKey).RemoveBlockedHeadAsync(entry.EnvelopeId);
        await PurgeAsync(entry);
        return true;
    }

    public async Task ReceiveReminder(string reminderName, TickStatus status)
    {
        if (reminderName != ExpireReminder) return;
        if (Entry is not { } entry || !InboxStatus.IsTerminal(entry.Status))
        {
            await StopExpiryAsync();
            return;
        }
        if (entry.ExpiresAtUtc > DateTimeOffset.UtcNow) return;
        // A dead head that blocks its lane stays until an admin requeues or deletes it.
        if (entry.Status == InboxStatus.Dead && await Lane(entry.LaneKey).IsBlockingHeadAsync(entry.EnvelopeId)) return;
        await PurgeAsync(entry);
    }

    private async Task PurgeAsync(InboxEntry entry)
    {
        await Index(entry.ReceiptIdSha256).ClearAsync();
        if (entry.Status == InboxStatus.Dead) _ = ScopeGrain.ReportDeadAsync(entry.EnvelopeId, false);
        await storage.ClearStateAsync();
        storage.State.EntryJson = null;
        await StopExpiryAsync();
        DeactivateOnIdle();
    }

    private async Task ScheduleExpiryAsync(InboxEntry entry)
    {
        var remaining = (entry.ExpiresAtUtc ?? DateTimeOffset.UtcNow) - DateTimeOffset.UtcNow;
        var due = remaining < MinReminder ? MinReminder : remaining;
        await reminders.RegisterOrUpdateReminder(this.GetGrainId(), ExpireReminder, due, due);
    }

    private async Task StopExpiryAsync()
    {
        var existing = await reminders.GetReminder(this.GetGrainId(), ExpireReminder);
        if (existing is not null) await reminders.UnregisterReminder(this.GetGrainId(), existing);
    }
}

[GenerateSerializer]
public sealed class IngressReceiptIndexState
{
    [Id(0)] public string? EnvelopeId { get; set; }
}

/// <summary>Maps a receipt capability hash to its envelope id (key <c>{scope}|{receiptIdSha256}</c>).</summary>
public interface IIngressReceiptIndexGrain : IGrainWithStringKey
{
    Task SetAsync(string envelopeId);
    Task<string?> GetAsync();
    Task ClearAsync();
}

public sealed class IngressReceiptIndexGrain(
    [PersistentState("ingressReceiptIndex", "AutoOrgStore")] IPersistentState<IngressReceiptIndexState> storage)
    : Grain, IIngressReceiptIndexGrain
{
    public async Task SetAsync(string envelopeId)
    {
        if (storage.State.EnvelopeId == envelopeId) return;
        storage.State.EnvelopeId = envelopeId;
        await storage.WriteStateAsync();
    }

    public Task<string?> GetAsync() => Task.FromResult(storage.State.EnvelopeId);

    public async Task ClearAsync()
    {
        await storage.ClearStateAsync();
        storage.State.EnvelopeId = null;
    }
}

[GenerateSerializer]
public sealed class IngressScopeState
{
    [Id(0)] public byte[]? Secret { get; set; }
    /// <summary>Dead entries, so the admin list can find them without a lane.</summary>
    [Id(1)] public HashSet<string> Dead { get; set; } = new(StringComparer.Ordinal);
}

[GenerateSerializer]
public sealed class IngressScopeStats
{
    [Id(0)] public long Depth { get; set; }
    [Id(1)] public long OldestAdmittedUtcTicks { get; set; }
    [Id(2)] public long Dead { get; set; }
    [Id(3)] public long Lanes { get; set; }
    [Id(4)] public List<string> TopLaneKeys { get; set; } = [];
    [Id(5)] public List<long> TopLaneDepths { get; set; } = [];
}

/// <summary>
/// Per-scope soft statistics (key: scope). Lanes report their depth one-way after every change, so admission reads a
/// cached gauge instead of one hot counter per org; the receipt secret and the dead-entry index persist. There is no
/// grain that serializes a whole org.
/// </summary>
public interface IIngressScopeGrain : IGrainWithStringKey
{
    Task<byte[]> GetSecretAsync();
    [OneWay] Task ReportLaneAsync(string laneKey, long depth, long oldestAdmittedUtcTicks, bool blocked);
    [OneWay] Task ReportDeadAsync(string envelopeId, bool dead);
    Task<IngressScopeStats> GetStatsAsync(int topLanes);
    Task<List<string>> ListLanesAsync();
    Task<List<string>> ListDeadAsync();
}

public sealed class IngressScopeGrain(
    [PersistentState("ingressScope", "AutoOrgStore")] IPersistentState<IngressScopeState> storage)
    : Grain, IIngressScopeGrain
{
    private readonly Dictionary<string, (long Depth, long OldestTicks, bool Blocked)> _lanes = new(StringComparer.Ordinal);

    public async Task<byte[]> GetSecretAsync()
    {
        if (storage.State.Secret is null)
        {
            storage.State.Secret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            await storage.WriteStateAsync();
        }
        return storage.State.Secret;
    }

    public Task ReportLaneAsync(string laneKey, long depth, long oldestAdmittedUtcTicks, bool blocked)
    {
        if (depth == 0 && !blocked) _lanes.Remove(laneKey);
        else _lanes[laneKey] = (depth, oldestAdmittedUtcTicks, blocked);
        return Task.CompletedTask;
    }

    public async Task ReportDeadAsync(string envelopeId, bool dead)
    {
        if (dead ? storage.State.Dead.Add(envelopeId) : storage.State.Dead.Remove(envelopeId))
            await storage.WriteStateAsync();
    }

    public Task<IngressScopeStats> GetStatsAsync(int topLanes)
    {
        var withOpen = _lanes.Where(kv => kv.Value.Depth > 0).ToList();
        var top = withOpen.OrderByDescending(kv => kv.Value.Depth).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(topLanes).ToList();
        return Task.FromResult(new IngressScopeStats
        {
            Depth = withOpen.Sum(kv => kv.Value.Depth),
            OldestAdmittedUtcTicks = withOpen.Select(kv => kv.Value.OldestTicks).Where(t => t > 0).DefaultIfEmpty(0).Min(),
            Dead = storage.State.Dead.Count,
            Lanes = _lanes.Count,
            TopLaneKeys = top.Select(kv => kv.Key).ToList(),
            TopLaneDepths = top.Select(kv => kv.Value.Depth).ToList()
        });
    }

    public Task<List<string>> ListLanesAsync() => Task.FromResult(_lanes.Keys.ToList());
    public Task<List<string>> ListDeadAsync() => Task.FromResult(storage.State.Dead.ToList());
}

[GenerateSerializer]
public sealed class IngressOutputRecord
{
    [Id(0)] public string EnvelopeId { get; set; } = "";
    [Id(1)] public long EmittedUtcTicks { get; set; }
    [Id(2)] public string Json { get; set; } = "";
}

[GenerateSerializer]
public sealed class IngressOutputState
{
    [Id(0)] public List<IngressOutputRecord> Outputs { get; set; } = [];
    [Id(1)] public long RetentionTicks { get; set; }
}

/// <summary>
/// The durable output log of one correlation (key <c>{scope}|{correlationId}</c>), idempotent by envelope id. A retention
/// reminder prunes expired records and clears the grain's state once the log is empty.
/// </summary>
public interface IIngressOutputGrain : IGrainWithStringKey
{
    Task AppendAsync(string envelopeId, long emittedUtcTicks, string outputJson, TimeSpan retention);
    Task<List<string>> ListAsync(long sinceUtcTicks);
}

public sealed class IngressOutputGrain(
    [PersistentState("ingressOutputs", "AutoOrgStore")] IPersistentState<IngressOutputState> storage,
    IReminderRegistry reminders)
    : Grain, IIngressOutputGrain, IRemindable
{
    public const string ExpireReminder = "ingress-output-expire";
    private static readonly TimeSpan MinReminder = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MaxReminder = TimeSpan.FromHours(1);

    private bool _reminderOn;

    public async Task AppendAsync(string envelopeId, long emittedUtcTicks, string outputJson, TimeSpan retention)
    {
        var outputs = storage.State.Outputs;
        if (outputs.Any(o => o.EnvelopeId == envelopeId)) return;
        storage.State.RetentionTicks = retention.Ticks;
        Prune();
        outputs.Add(new IngressOutputRecord { EnvelopeId = envelopeId, EmittedUtcTicks = emittedUtcTicks, Json = outputJson });
        await storage.WriteStateAsync();
        if (!_reminderOn)
        {
            var period = retention < MinReminder ? MinReminder : retention > MaxReminder ? MaxReminder : retention;
            await reminders.RegisterOrUpdateReminder(this.GetGrainId(), ExpireReminder, period, period);
            _reminderOn = true;
        }
    }

    public Task<List<string>> ListAsync(long sinceUtcTicks)
        => Task.FromResult(storage.State.Outputs
            .Where(o => o.EmittedUtcTicks >= sinceUtcTicks)
            .OrderBy(o => o.EmittedUtcTicks).ThenBy(o => o.EnvelopeId, StringComparer.Ordinal)
            .Select(o => o.Json).ToList());

    public async Task ReceiveReminder(string reminderName, TickStatus status)
    {
        if (reminderName != ExpireReminder) return;
        var pruned = Prune();
        if (storage.State.Outputs.Count == 0)
        {
            await storage.ClearStateAsync();
            storage.State = new IngressOutputState();
            if (await reminders.GetReminder(this.GetGrainId(), ExpireReminder) is { } reminder)
                await reminders.UnregisterReminder(this.GetGrainId(), reminder);
            _reminderOn = false;
            DeactivateOnIdle();
        }
        else if (pruned > 0)
            await storage.WriteStateAsync();
    }

    private int Prune()
    {
        var cutoff = (DateTimeOffset.UtcNow - TimeSpan.FromTicks(storage.State.RetentionTicks)).UtcTicks;
        return storage.State.Outputs.RemoveAll(o => o.EmittedUtcTicks < cutoff);
    }
}
