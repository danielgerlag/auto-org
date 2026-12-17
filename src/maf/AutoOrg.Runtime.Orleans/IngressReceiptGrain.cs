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
    Task<bool> CompleteAsync(bool outputsComplete, TimeSpan retention);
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
    public const string HandedOffReminder = "ingress-handoff-sweep";
    private static readonly TimeSpan MinReminder = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan HandedOffSweepDelay = TimeSpan.FromMinutes(5);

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
            var duplicate = existing.Admission.BodySha256 == incoming.Admission.BodySha256;
            // A queued receipt may predate its lane step (a crash, or a failed write or reminder registration in the lane):
            // the lane's enqueue is idempotent and re-arms its drain, so a retried submission completes the admission.
            if (duplicate && existing.Status == InboxStatus.Queued) return await EnqueueAsync(existing, maxLaneDepth, InboxAdmitDecision.Duplicate);
            var position = InboxStatus.IsOpen(existing.Status) ? await Lane(existing.LaneKey).PositionAsync(existing.EnvelopeId) : null;
            return new IngressAdmitReply
            {
                Decision = (int)(duplicate ? InboxAdmitDecision.Duplicate : InboxAdmitDecision.Conflict),
                EntryJson = storage.State.EntryJson,
                LanePosition = position ?? -1
            };
        }
        await Index(incoming.ReceiptIdSha256).SetAsync(incoming.EnvelopeId);
        // The full entry is durable here before the lane (which keeps it without its payload) can run it.
        await WriteAsync(entryJson);
        return await EnqueueAsync(incoming, maxLaneDepth, InboxAdmitDecision.Admitted);
    }

    /// <summary>The lane step of an admission whose full entry this receipt already holds.</summary>
    private async Task<IngressAdmitReply> EnqueueAsync(InboxEntry entry, int maxLaneDepth, InboxAdmitDecision decision)
    {
        var reply = await Lane(entry.LaneKey).EnqueueAsync(InboxEntryCodec.Serialize(IngressLaneGrain.WithoutPayload(entry)), maxLaneDepth);
        if (!reply.Accepted)
        {
            await storage.ClearStateAsync();
            storage.State = new IngressReceiptState();
            return new IngressAdmitReply { Decision = (int)InboxAdmitDecision.LaneFull, LanePosition = -1, LaneDepth = reply.Depth };
        }
        var stored = InboxEntryCodec.Serialize(WithPayloadOf(InboxEntryCodec.Parse(reply.EntryJson!), entry));
        if (stored != storage.State.EntryJson) await WriteAsync(stored);
        var open = InboxStatus.IsOpen(InboxEntryCodec.Parse(stored).Status);
        return new IngressAdmitReply
        {
            Decision = (int)decision, EntryJson = storage.State.EntryJson, LanePosition = open ? reply.Position : -1, LaneDepth = reply.Depth
        };
    }

    /// <summary>The lane keeps entries without payloads; the receipt's copy is the one with the envelope as admitted.</summary>
    private static InboxEntry WithPayloadOf(InboxEntry entry, InboxEntry? stored)
        => stored is not null && stored.EnvelopeId == entry.EnvelopeId ? entry with { Envelope = stored.Envelope } : entry;

    /// <summary>Writes the entry; on failure restores the previous state, so readers never see a status that is not durable.</summary>
    private async Task WriteAsync(string entryJson)
    {
        var previousJson = storage.State.EntryJson;
        storage.State.EntryJson = entryJson;
        try { await storage.WriteStateAsync(); }
        catch
        {
            storage.State.EntryJson = previousJson;
            throw;
        }
    }

    public async Task RecordAsync(string entryJson)
    {
        var previous = Entry;
        var entry = WithPayloadOf(InboxEntryCodec.Parse(entryJson), previous);
        // The lane retries a failed record.
        await WriteAsync(InboxEntryCodec.Serialize(entry));
        if (entry.Status == InboxStatus.HandedOff) await ScheduleHandedOffSweepAsync();
        else if (InboxStatus.IsTerminal(entry.Status))
        {
            await StopHandedOffSweepAsync();
            await ScheduleExpiryAsync(entry);
        }
        if ((previous?.Status == InboxStatus.Dead) != (entry.Status == InboxStatus.Dead))
            _ = ScopeGrain.ReportDeadAsync(entry.EnvelopeId, entry.Status == InboxStatus.Dead);
    }

    public async Task<bool> CompleteAsync(bool outputsComplete, TimeSpan retention)
    {
        if (Entry is not { Status: InboxStatus.HandedOff } current) return false;
        var now = InboxEntryCodec.Truncate(DateTimeOffset.UtcNow);
        var completed = current with
        {
            Status = InboxStatus.Completed,
            OutputsComplete = outputsComplete,
            CompletedAtUtc = now,
            ExpiresAtUtc = now + retention
        };
        await WriteAsync(InboxEntryCodec.Serialize(completed));
        await StopHandedOffSweepAsync();
        await ScheduleExpiryAsync(completed);
        return true;
    }

    public Task<string?> GetAsync() => Task.FromResult(storage.State.EntryJson);

    public async Task<bool> RequeueAsync()
    {
        if (Entry is not { Status: InboxStatus.Dead } dead) return false;
        var requeued = InboxEntryCodec.Parse(await Lane(dead.LaneKey).RequeueAsync(InboxEntryCodec.Serialize(IngressLaneGrain.WithoutPayload(dead))));
        await WriteAsync(InboxEntryCodec.Serialize(WithPayloadOf(requeued, dead)));
        await StopExpiryAsync();
        _ = ScopeGrain.ReportDeadAsync(dead.EnvelopeId, false);
        return true;
    }

    public async Task<bool> CancelAsync(TimeSpan retention)
    {
        if (Entry is not { Status: InboxStatus.Queued } queued) return false;
        // The lane keeps a cancellation marker until this receipt acknowledges it, and records it here itself if this
        // write fails, so the cancellation is never lost between the two grains.
        if (await Lane(queued.LaneKey).CancelAsync(queued.EnvelopeId, retention) is not { } marker) return false;
        var cancelled = WithPayloadOf(InboxEntryCodec.Parse(marker), queued);
        await WriteAsync(InboxEntryCodec.Serialize(cancelled));
        await ScheduleExpiryAsync(cancelled);
        await Lane(queued.LaneKey).AcknowledgeCancelAsync(queued.EnvelopeId);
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
        if (reminderName == HandedOffReminder)
        {
            if (Entry is { Status: InboxStatus.HandedOff })
                await CompleteAsync(outputsComplete: false, TimeSpan.FromHours(24));
            else
                await StopHandedOffSweepAsync();
            return;
        }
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
        storage.State = new IngressReceiptState();
        await StopExpiryAsync();
        DeactivateOnIdle();
    }

    private async Task ScheduleExpiryAsync(InboxEntry entry)
    {
        var remaining = (entry.ExpiresAtUtc ?? DateTimeOffset.UtcNow) - DateTimeOffset.UtcNow;
        var due = remaining < MinReminder ? MinReminder : remaining;
        await reminders.RegisterOrUpdateReminder(this.GetGrainId(), ExpireReminder, due, due);
    }

    private async Task ScheduleHandedOffSweepAsync()
        => await reminders.RegisterOrUpdateReminder(this.GetGrainId(), HandedOffReminder, HandedOffSweepDelay, HandedOffSweepDelay);

    private async Task StopHandedOffSweepAsync()
    {
        var existing = await reminders.GetReminder(this.GetGrainId(), HandedOffReminder);
        if (existing is not null) await reminders.UnregisterReminder(this.GetGrainId(), existing);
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
    /// <summary>
    /// Lanes that hold entries, so stats, the admin list, and `max_depth` survive a deactivation. Written only when a
    /// lane joins or leaves the set; depths are rebuilt by asking each lane to report again.
    /// </summary>
    [Id(2)] public HashSet<string> Lanes { get; set; } = new(StringComparer.Ordinal);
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
    /// <summary>Asks lanes whose last report is older than <paramref name="maxAge"/> to refresh depth and resume draining.</summary>
    Task<int> ReconcileStaleLanesAsync(TimeSpan maxAge);
}

public sealed class IngressScopeGrain(
    [PersistentState("ingressScope", "AutoOrgStore")] IPersistentState<IngressScopeState> storage)
    : Grain, IIngressScopeGrain
{
    private static readonly TimeSpan StaleLaneThreshold = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReconcileThrottle = TimeSpan.FromSeconds(15);

    private readonly Dictionary<string, (long Depth, long OldestTicks, bool Blocked, DateTimeOffset ReportedAtUtc)> _lanes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastReconciledUtc = new(StringComparer.Ordinal);
    private IGrainTimer? _reconcileTimer;

    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        // A reactivation knows which lanes hold entries but not their depths: each lane reports again.
        foreach (var laneKey in storage.State.Lanes)
        {
            _lanes[laneKey] = (0, 0, false, now);
            _ = GrainFactory.GetGrain<IIngressLaneGrain>(OrleansInboxKeys.Join(this.GetPrimaryKeyString(), laneKey)).RefreshAsync();
        }
        EnsureReconcileTimer();
        return base.OnActivateAsync(cancellationToken);
    }

    public async Task<byte[]> GetSecretAsync()
    {
        if (storage.State.Secret is null)
        {
            storage.State.Secret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            try { await storage.WriteStateAsync(); }
            catch
            {
                // Never hand out a secret that is not durable: receipts derived from it would not survive a restart.
                storage.State.Secret = null;
                throw;
            }
        }
        return storage.State.Secret;
    }

    public async Task ReportLaneAsync(string laneKey, long depth, long oldestAdmittedUtcTicks, bool blocked)
    {
        var holds = depth > 0 || blocked;
        var now = DateTimeOffset.UtcNow;
        if (holds) _lanes[laneKey] = (depth, oldestAdmittedUtcTicks, blocked, now);
        else
        {
            _lanes.Remove(laneKey);
            _lastReconciledUtc.Remove(laneKey);
        }
        EnsureReconcileTimer();
        await RoleTaskStateConflictRetry.RunAsync(storage,
            s => new IngressScopeState { Secret = s.Secret, Dead = new(s.Dead, StringComparer.Ordinal), Lanes = new(s.Lanes, StringComparer.Ordinal) },
            s =>
            {
                var changed = holds ? s.Lanes.Add(laneKey) : s.Lanes.Remove(laneKey);
                return (changed, changed);
            });
    }

    public async Task ReportDeadAsync(string envelopeId, bool dead)
    {
        await RoleTaskStateConflictRetry.RunAsync(storage,
            s => new IngressScopeState { Secret = s.Secret, Dead = new(s.Dead, StringComparer.Ordinal), Lanes = new(s.Lanes, StringComparer.Ordinal) },
            s =>
            {
                var changed = dead ? s.Dead.Add(envelopeId) : s.Dead.Remove(envelopeId);
                return (changed, changed);
            });
    }

    public Task<IngressScopeStats> GetStatsAsync(int topLanes)
    {
        ReconcileStaleLanesCore(StaleLaneThreshold, respectThrottle: true);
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

    public Task<int> ReconcileStaleLanesAsync(TimeSpan maxAge)
        => Task.FromResult(ReconcileStaleLanesCore(maxAge, respectThrottle: false));

    private void EnsureReconcileTimer()
    {
        if (_lanes.Count == 0)
        {
            _reconcileTimer?.Dispose();
            _reconcileTimer = null;
            return;
        }
        if (_reconcileTimer is not null) return;
        _reconcileTimer = this.RegisterGrainTimer(_ =>
        {
            ReconcileStaleLanesCore(StaleLaneThreshold, respectThrottle: true);
            if (_lanes.Count == 0) EnsureReconcileTimer();
            return Task.CompletedTask;
        }, new GrainTimerCreationOptions { DueTime = StaleLaneThreshold, Period = StaleLaneThreshold, Interleave = true });
    }

    private int ReconcileStaleLanesCore(TimeSpan maxAge, bool respectThrottle)
    {
        var now = DateTimeOffset.UtcNow;
        var probed = 0;
        var scope = this.GetPrimaryKeyString();
        foreach (var (laneKey, info) in _lanes)
        {
            // Every entry in _lanes is either non-empty/blocked or an unreported persisted placeholder from OnActivateAsync
            // (empty lanes are removed by ReportLaneAsync), so probe all entries whose last report is stale.
            if (now - info.ReportedAtUtc < maxAge) continue;
            if (respectThrottle && _lastReconciledUtc.TryGetValue(laneKey, out var last) && now - last < ReconcileThrottle)
                continue;
            _lastReconciledUtc[laneKey] = now;
            probed++;
            _ = GrainFactory.GetGrain<IIngressLaneGrain>(OrleansInboxKeys.Join(scope, laneKey)).RefreshAsync();
        }
        return probed;
    }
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
        if (storage.State.Outputs.Any(o => o.EnvelopeId == envelopeId)) return;
        var before = new IngressOutputState { Outputs = [.. storage.State.Outputs], RetentionTicks = storage.State.RetentionTicks };
        storage.State.RetentionTicks = retention.Ticks;
        Prune();
        storage.State.Outputs.Add(new IngressOutputRecord { EnvelopeId = envelopeId, EmittedUtcTicks = emittedUtcTicks, Json = outputJson });
        try { await storage.WriteStateAsync(); }
        catch
        {
            // A retried append must persist the output, not find it already listed in memory.
            storage.State = before;
            throw;
        }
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
