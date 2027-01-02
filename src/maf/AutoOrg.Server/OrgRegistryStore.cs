using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Server;

public sealed class InMemoryOrgRegistryStore : IOrgRegistryStore
{
    private readonly object _lock = new();
    private readonly Dictionary<string, OrgDeploymentRecord> _orgs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<OrgDeploymentHistoryEntry>> _history = new(StringComparer.Ordinal);
    private readonly List<Func<string, long, Task>> _listeners = [];

    public string BackendDescription => "in_memory";
    public bool SupportsConditionalDelete => true;
    public bool SupportsAtomicConservationSave => true;

    public Task<IReadOnlyList<OrgDeploymentRecord>> ListAsync(CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<OrgDeploymentRecord>>(_orgs.Values.OrderBy(o => o.OrgId, StringComparer.Ordinal).ToList());
    }

    public Task<OrgDeploymentRecord?> GetAsync(string orgId, CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult(_orgs.TryGetValue(orgId, out var r) ? r : null);
    }

    public Task<IReadOnlyList<OrgDeploymentHistoryEntry>> GetHistoryAsync(string orgId, CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<OrgDeploymentHistoryEntry>>(
            _history.TryGetValue(orgId, out var list) ? list.ToList() : []);
    }

    public async Task<OrgDeploymentRecord> SaveAsync(OrgDeploymentRecord record, string action, CancellationToken ct = default)
    {
        OrgIdValidator.ThrowIfInvalid(record.OrgId);
        OrgDeploymentRecord saved;
        List<Func<string, long, Task>> listeners;
        lock (_lock)
        {
            var found = _orgs.TryGetValue(record.OrgId, out var existing);
            record.ValidateSave(existing, action);
            saved = record with
            {
                Generation = found ? existing!.Generation + 1 : 1, UpdatedAt = DateTimeOffset.UtcNow,
                Incarnation = found ? existing!.Incarnation : OrgDeploymentRecord.NewIncarnation(record.OrgId)
            };
            _orgs[record.OrgId] = saved;
            if (!_history.TryGetValue(record.OrgId, out var hist))
                hist = _history[record.OrgId] = [];
            hist.Add(new OrgDeploymentHistoryEntry(saved.Generation, saved.OrgVersion, saved.ContractSha256, saved.LawSha256, action, saved.UpdatedAt));
            listeners = _listeners.ToList();
        }
        foreach (var l in listeners)
        {
            try { await l(saved.OrgId, saved.Generation).ConfigureAwait(false); } catch { }
        }
        return saved;
    }

    public Task<bool> DeleteAsync(string orgId, CancellationToken ct = default) => DeleteCoreAsync(orgId, null);
    public Task<bool> DeleteIfCurrentAsync(OrgDeploymentRecord expected, CancellationToken ct = default)
        => DeleteCoreAsync(expected.OrgId, expected);

    private async Task<bool> DeleteCoreAsync(string orgId, OrgDeploymentRecord? expected)
    {
        bool removed;
        List<Func<string, long, Task>> listeners;
        lock (_lock)
        {
            if (expected is not null && (!_orgs.TryGetValue(orgId, out var current) ||
                current.Generation != expected.Generation || current.Incarnation != expected.Incarnation))
                throw new DeploymentConflictException();
            removed = _orgs.Remove(orgId);
            _history.Remove(orgId);
            listeners = _listeners.ToList();
        }
        if (removed)
        {
            foreach (var l in listeners)
            {
                try { await l(orgId, -1).ConfigureAwait(false); } catch { }
            }
        }
        return removed;
    }

    public Task StartChangeListenerAsync(Func<string, long, Task> onOrgChanged, CancellationToken ct = default)
    {
        lock (_lock) _listeners.Add(onOrgChanged);
        return Task.CompletedTask;
    }

    public void Dispose() { }
}

public sealed class JsonDirOrgRegistryStore : IOrgRegistryStore
{
    private sealed record PersistedEnvelope(OrgDeploymentRecord Current, List<OrgDeploymentHistoryEntry> History);
    private readonly string _dir;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public string BackendDescription => $"json_dir ({_dir})";
    public bool SupportsConditionalDelete => true;
    public bool SupportsAtomicConservationSave => true;

    public JsonDirOrgRegistryStore(string directory)
    {
        _dir = Path.GetFullPath(directory);
        Directory.CreateDirectory(_dir);
    }

    internal FileStream AcquireConservationOwner()
        => new(Path.Combine(_dir, ".conservation-owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static async Task<PersistedEnvelope?> ReadAsync(string path, CancellationToken ct)
    {
        try { return JsonSerializer.Deserialize<PersistedEnvelope>(await AtomicFileIO.ReadAllTextAsync(path, ct).ConfigureAwait(false)); }
        catch (JsonException ex) { throw new InvalidDataException($"{path} is damaged and can't be read. Restore it from a backup.", ex); }
    }

    private string FileFor(string orgId)
    {
        OrgIdValidator.ThrowIfInvalid(orgId);
        return Path.Combine(_dir, $"{orgId}.org.json");
    }

    private async Task<FileStream> AcquireWriterAsync(CancellationToken ct)
    {
        // Lock a stable file: atomic replacement changes the identity of the record itself.
        var path = Path.Combine(_dir, ".registry-writer.lock");
        for (int retry = 0; ; retry++)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            // Sharing violations: Windows, Linux, macOS.
            catch (IOException ex) when (retry < 100 && (ex.HResult & 0xffff) is 32 or 11 or 35)
            {
                await Task.Delay(20, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task<IReadOnlyList<OrgDeploymentRecord>> ListAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = new List<OrgDeploymentRecord>();
            foreach (var path in Directory.EnumerateFiles(_dir, "*.org.json"))
            {
                // One damaged file must not take the other organizations down with it.
                try { if (await ReadAsync(path, ct).ConfigureAwait(false) is { } env) list.Add(env.Current); }
                catch (InvalidDataException ex) { Console.Error.WriteLine($"[aorg-server] skipped an organization: {ex.Message}"); }
            }
            return list.OrderBy(o => o.OrgId, StringComparer.Ordinal).ToList();
        }
        finally { _gate.Release(); }
    }

    public async Task<OrgDeploymentRecord?> GetAsync(string orgId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = FileFor(orgId);
            if (!File.Exists(path)) return null;
            var env = await ReadAsync(path, ct).ConfigureAwait(false);
            return env?.Current.OrgId == orgId ? env.Current : null;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<OrgDeploymentHistoryEntry>> GetHistoryAsync(string orgId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = FileFor(orgId);
            if (!File.Exists(path)) return [];
            var env = await ReadAsync(path, ct).ConfigureAwait(false);
            return env?.Current.OrgId == orgId ? env.History : [];
        }
        finally { _gate.Release(); }
    }

    public async Task<OrgDeploymentRecord> SaveAsync(OrgDeploymentRecord record, string action, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = FileFor(record.OrgId);
            using var writer = await AcquireWriterAsync(ct).ConfigureAwait(false);
            PersistedEnvelope? existing = File.Exists(path)
                ? await ReadAsync(path, ct).ConfigureAwait(false)
                : null;
            // Some disks ignore case, so two ids can name the same file.
            if (existing is not null && existing.Current.OrgId != record.OrgId)
                throw new InvalidOperationException($"'{record.OrgId}' differs from the existing organization '{existing.Current.OrgId}' only in letter case. Choose another id.");
            record.ValidateSave(existing?.Current, action);
            var saved = record with
            {
                Generation = existing is not null ? existing.Current.Generation + 1 : 1, UpdatedAt = DateTimeOffset.UtcNow,
                Incarnation = existing is not null ? existing.Current.Incarnation : OrgDeploymentRecord.NewIncarnation(record.OrgId)
            };
            var hist = existing?.History ?? [];
            hist.Add(new OrgDeploymentHistoryEntry(saved.Generation, saved.OrgVersion, saved.ContractSha256, saved.LawSha256, action, saved.UpdatedAt));
            var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
                {
                    await JsonSerializer.SerializeAsync(stream, new PersistedEnvelope(saved, hist), cancellationToken: ct).ConfigureAwait(false);
                    // Otherwise a power cut can keep the new name and lose what is in it.
                    stream.Flush(flushToDisk: true);
                }
                await AtomicFileIO.ReplaceAsync(tmp, path, ct).ConfigureAwait(false);
            }
            catch
            {
                AtomicFileIO.TryDelete(tmp);
                throw;
            }
            return saved;
        }
        finally { _gate.Release(); }
    }

    public Task<bool> DeleteAsync(string orgId, CancellationToken ct = default) => DeleteCoreAsync(orgId, null, ct);
    public Task<bool> DeleteIfCurrentAsync(OrgDeploymentRecord expected, CancellationToken ct = default)
        => DeleteCoreAsync(expected.OrgId, expected, ct);

    private async Task<bool> DeleteCoreAsync(string orgId, OrgDeploymentRecord? expected, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = FileFor(orgId);
            using var writer = await AcquireWriterAsync(ct).ConfigureAwait(false);
            var current = File.Exists(path) ? await ReadAsync(path, ct).ConfigureAwait(false) : null;
            if (current?.Current.OrgId != orgId)
            {
                if (expected is not null) throw new DeploymentConflictException();
                return false;
            }
            if (expected is not null)
            {
                if (current.Current.Generation != expected.Generation || current.Current.Incarnation != expected.Incarnation)
                    throw new DeploymentConflictException();
            }
            await AtomicFileIO.DeleteAsync(path, ct).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    public void Dispose() => _gate.Dispose();
}


/// <summary>
/// Strict multi-tenant `{orgId}::` namespacing wrapper over any `IActorStateStore`
/// (isolating actor rows, `pg_advisory_lock` keys, and stale-outbox recovery across orgs).
/// </summary>
public sealed class NamespacedActorStateStore(string orgId, IActorStateStore inner) : IActorStateStore
{
    internal TurnShare? Share { get; init; }
    private readonly string _prefix = $"{orgId}::";
    public bool IsDistributed => inner.IsDistributed;

    private string Prefix(string actorName) => $"{_prefix}{actorName}";

    private IReadOnlyDictionary<string, ActorDecl> PrefixMap(IReadOnlyDictionary<string, ActorDecl> actors)
    {
        var map = new Dictionary<string, ActorDecl>(StringComparer.Ordinal);
        foreach (var (name, decl) in actors)
            map[Prefix(name)] = decl;
        return map;
    }

    private ActorPersistedEntry Unprefix(ActorPersistedEntry entry)
        => entry.ActorName.StartsWith(_prefix, StringComparison.Ordinal)
            ? entry with { ActorName = entry.ActorName[_prefix.Length..] }
            : entry;

    public async Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(IReadOnlyDictionary<string, ActorDecl> actors, CancellationToken ct = default)
    {
        var all = await inner.LoadAllAsync(PrefixMap(actors), ct).ConfigureAwait(false);
        return all.Where(e => e.ActorName.StartsWith(_prefix, StringComparison.Ordinal)).Select(Unprefix).ToList();
    }

    public async Task<ActorPersistedEntry?> LoadOneAsync(string actorName, string key, ActorDecl actor, CancellationToken ct = default)
    {
        var entry = await inner.LoadOneAsync(Prefix(actorName), key, actor, ct).ConfigureAwait(false);
        return entry is null ? null : Unprefix(entry);
    }

    public Task<ActorDeliveryBatch?> LoadPendingBatchAsync(string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
        => inner.LoadPendingBatchAsync(Prefix(actorName), key, actor, batchId, ct);

    public async Task<IAsyncDisposable> AcquireDistributedLockAsync(string actorName, string key, CancellationToken ct = default)
        => await OpenTurnAsync(actorName, key, ct).ConfigureAwait(false);

    public Task<IActorTurn> OpenTurnAsync(string actorName, string key, CancellationToken ct = default)
        => Share is null ? inner.OpenTurnAsync(Prefix(actorName), key, ct)
            : SharedTurns.OpenAsync(Share, () => inner.OpenTurnAsync(Prefix(actorName), key, ct), ct);

    public async Task<IReadOnlyList<ActorPersistedEntry>> LoadStalePendingOutboxesAsync(IReadOnlyDictionary<string, ActorDecl> actors, TimeSpan minAge, CancellationToken ct = default)
    {
        var all = await inner.LoadStalePendingOutboxesAsync(PrefixMap(actors), minAge, ct).ConfigureAwait(false);
        return all.Where(e => e.ActorName.StartsWith(_prefix, StringComparison.Ordinal)).Select(Unprefix).ToList();
    }

    public string Capabilities => inner.Capabilities;
    public Task CommitAsync(string actorName, string key, ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default)
        => inner.CommitAsync(Prefix(actorName), key, state, batch, ct);

    public Task<ActorDeliveryBatch?> LoadToolBatchHeadAsync(string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
        => inner.LoadToolBatchHeadAsync(Prefix(actorName), key, actor, batchId, ct);

    public Task<ActorDeliveryBatch?> LoadExternalOutputBatchHeadAsync(string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
        => inner.LoadExternalOutputBatchHeadAsync(Prefix(actorName), key, actor, batchId, ct);

    public Task AcknowledgeAsync(string actorName, string key, string batchId, CancellationToken ct = default)
        => inner.AcknowledgeAsync(Prefix(actorName), key, batchId, ct);

    public Task<bool> TryAcknowledgeBatchAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        => inner.TryAcknowledgeBatchAsync(Prefix(actorName), key, batchId, owner, ct);

    public Task<ActorDeliveryBatch?> RecordClaimedBatchFailureAsync(
        string actorName, string key, string batchId, string owner, BatchFailure failure, CancellationToken ct = default)
        => inner.RecordClaimedBatchFailureAsync(Prefix(actorName), key, batchId, owner, failure, ct);

    public Task<ActorDeliveryBatch?> RecordBatchFailureAsync(
        string actorName, string key, string batchId, BatchFailure failure, CancellationToken ct = default)
        => inner.RecordBatchFailureAsync(Prefix(actorName), key, batchId, failure, ct);

    public Task<bool> RequeueClaimedBatchAsync(string actorName, string key, string batchId, string owner, bool dead, bool restartWindow, int deliveredThrough, CancellationToken ct = default)
        => inner.RequeueClaimedBatchAsync(Prefix(actorName), key, batchId, owner, dead, restartWindow, deliveredThrough, ct);

    public Task<bool> TryClaimBatchAsync(string actorName, string key, string batchId, string owner, TimeSpan lease, CancellationToken ct = default)
        => inner.TryClaimBatchAsync(Prefix(actorName), key, batchId, owner, lease, ct);

    public Task ReleaseBatchClaimAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        => inner.ReleaseBatchClaimAsync(Prefix(actorName), key, batchId, owner, ct);

    public Task<bool> TryCheckpointBatchAsync(string actorName, string key, string batchId, string owner, int deliveredThrough, CancellationToken ct = default)
        => inner.TryCheckpointBatchAsync(Prefix(actorName), key, batchId, owner, deliveredThrough, ct);

    public Task<OutboxBacklogStats> GetPendingOutboxStatsAsync(string? actorPrefix = null, CancellationToken ct = default)
        => inner.GetPendingOutboxStatsAsync(actorPrefix is null ? _prefix : Prefix(actorPrefix), ct);
}

public sealed class NamespacedReminderStore(string orgId, IReminderStore inner) : IReminderStore
{
    private readonly string _prefix = $"{orgId}::";
    private string Prefix(string actorName) => $"{_prefix}{actorName}";
    public TimeSpan SafetyReconcileInterval => inner.SafetyReconcileInterval;
    public TimeSpan LeaseDuration { get => inner.LeaseDuration; set => inner.LeaseDuration = value; }

    public Task ScheduleAsync(string actorName, string key, string reminderName, string correlationId, TimeSpan after, TimeSpan? every = null, CancellationToken ct = default)
        => inner.ScheduleAsync(Prefix(actorName), key, reminderName, correlationId, after, every, ct);

    public Task CancelAsync(string actorName, string key, string reminderName, CancellationToken ct = default)
        => inner.CancelAsync(Prefix(actorName), key, reminderName, ct);

    public Task<DateTimeOffset?> PeekNextDueAsync(string? actorPrefix = null, CancellationToken ct = default)
        => inner.PeekNextDueAsync(actorPrefix is null ? _prefix : $"{_prefix}{actorPrefix}", ct);

    public async Task<IReadOnlyList<DueReminderTick>> ClaimDueAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        var effectivePrefix = actorPrefix is null ? _prefix : $"{_prefix}{actorPrefix}";
        var all = await inner.ClaimDueAsync(effectivePrefix, ct).ConfigureAwait(false);
        return all.Where(t => t.ActorName.StartsWith(_prefix, StringComparison.Ordinal))
            .Select(t => t with { ActorName = t.ActorName[_prefix.Length..] })
            .ToList();
    }

    public Task CompleteAsync(DueReminderTick tick, CancellationToken ct = default)
        => inner.CompleteAsync(tick with { ActorName = Prefix(tick.ActorName) }, ct);

    public async Task<IReadOnlyList<ScheduledReminderInfo>> ListActiveAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        var effectivePrefix = actorPrefix is null ? _prefix : $"{_prefix}{actorPrefix}";
        var all = await inner.ListActiveAsync(effectivePrefix, ct).ConfigureAwait(false);
        return all.Where(t => t.ActorName.StartsWith(_prefix, StringComparison.Ordinal))
            .Select(t => t with { ActorName = t.ActorName[_prefix.Length..] })
            .ToList();
    }

    public Task StartWakeupListenerAsync(Action<DateTimeOffset?> onEarlierDue, CancellationToken ct = default)
        => inner.StartWakeupListenerAsync(onEarlierDue, ct);
}

/// <summary>
/// Pins every inbox operation of one mounted org to its deployment incarnation's storage scope (<see
/// cref="OrgDeploymentRecord.InboxScope"/>; the bare <c>orgId</c> when none is given), whatever scope the caller passes,
/// so a mounted org can never admit into, claim from, read, or purge another org's inbox, or another incarnation of its
/// own, on the shared host-level store. Entries and claims it returns carry <c>orgId</c> as their scope.
/// </summary>
public sealed class NamespacedInboxStore(string orgId, IInboxStore inner, string? incarnation = null, bool retireOnDelete = false) : IInboxStore
{
    private readonly string _scope = incarnation ?? orgId;
    private readonly IFencedInboxStore? _fenced = retireOnDelete ? inner as IFencedInboxStore : null;

    public string Capabilities => inner.Capabilities;
    public TimeSpan SafetyReconcileInterval => inner.SafetyReconcileInterval;
    /// <summary>The storage scope this org's operations are pinned to.</summary>
    public string StorageScope => _scope;

    private InboxClaim Pin(InboxClaim claim) => claim.Scope == _scope ? claim : claim with { Scope = _scope, Entry = Pin(claim.Entry) };
    private InboxEntry Pin(InboxEntry entry) => entry.Scope == _scope ? entry : entry with { Scope = _scope };
    private InboxEntry? Unpin(InboxEntry? entry) => entry is null || entry.Scope == orgId ? entry : entry with { Scope = orgId };
    private InboxClaim? Unpin(InboxClaim? claim) => claim is null ? null : claim with { Scope = orgId, Entry = Unpin(claim.Entry)! };

    public async Task<InboxAdmitResult> TryAdmitAsync(InboxEntry entry, InboxLimits limits, CancellationToken ct = default)
    {
        var result = _fenced is null
            ? await inner.TryAdmitAsync(Pin(entry), limits, ct).ConfigureAwait(false)
            : await _fenced.TryAdmitToActiveScopeAsync(Pin(entry), limits, ct).ConfigureAwait(false);
        return result with { Entry = Unpin(result.Entry) };
    }

    public async Task<IReadOnlyList<InboxClaim>> ClaimLaneHeadsAsync(string scope, string owner, int max, TimeSpan lease,
        IReadOnlyCollection<string>? excludedTargets = null, CancellationToken ct = default)
        => (await inner.ClaimLaneHeadsAsync(_scope, owner, max, lease, excludedTargets, ct).ConfigureAwait(false)).Select(c => Unpin(c)!).ToList();

    public async Task<InboxClaim?> TryClaimLaneAsync(string scope, string laneKey, string owner, TimeSpan lease, CancellationToken ct = default)
        => Unpin(await inner.TryClaimLaneAsync(_scope, laneKey, owner, lease, ct).ConfigureAwait(false));

    public Task<bool> RenewAsync(InboxClaim claim, TimeSpan lease, CancellationToken ct = default) => inner.RenewAsync(Pin(claim), lease, ct);
    public Task<bool> TransitionAsync(InboxClaim claim, InboxTransition transition, CancellationToken ct = default) => inner.TransitionAsync(Pin(claim), transition, ct);
    public Task ReleaseAsync(InboxClaim claim, CancellationToken ct = default) => inner.ReleaseAsync(Pin(claim), ct);

    public Task<bool> CompleteAsync(string scope, string envelopeId, bool outputsComplete, TimeSpan retention, CancellationToken ct = default)
        => inner.CompleteAsync(_scope, envelopeId, outputsComplete, retention, ct);
    public Task<bool> RenewHandoffAsync(string scope, string envelopeId, TimeSpan lease, CancellationToken ct = default)
        => inner.RenewHandoffAsync(_scope, envelopeId, lease, ct);
    public async Task<InboxEntry?> GetAsync(string scope, string envelopeId, CancellationToken ct = default)
        => Unpin(await inner.GetAsync(_scope, envelopeId, ct).ConfigureAwait(false));
    public async Task<InboxEntry?> FindByReceiptAsync(string scope, string receiptIdSha256, CancellationToken ct = default)
        => Unpin(await inner.FindByReceiptAsync(_scope, receiptIdSha256, ct).ConfigureAwait(false));
    public Task<long?> LanePositionAsync(string scope, string envelopeId, CancellationToken ct = default) => inner.LanePositionAsync(_scope, envelopeId, ct);
    public Task<InboxStats> StatsAsync(string scope, int topLanes = 10, CancellationToken ct = default) => inner.StatsAsync(_scope, topLanes, ct);
    public async Task<InboxPage> ListAsync(string scope, string? status, string? cursor, int limit, CancellationToken ct = default)
    {
        var page = await inner.ListAsync(_scope, status, cursor, limit, ct).ConfigureAwait(false);
        return page with { Entries = page.Entries.Select(e => Unpin(e)!).ToList() };
    }
    public Task<bool> RequeueAsync(string scope, string envelopeId, CancellationToken ct = default) => inner.RequeueAsync(_scope, envelopeId, ct);
    public Task<bool> CancelAsync(string scope, string envelopeId, TimeSpan retention, CancellationToken ct = default) => inner.CancelAsync(_scope, envelopeId, retention, ct);
    public Task<bool> DeleteAsync(string scope, string envelopeId, CancellationToken ct = default) => inner.DeleteAsync(_scope, envelopeId, ct);
    public Task AppendOutputAsync(string scope, InboxOutput output, CancellationToken ct = default)
        => _fenced?.AppendOutputToActiveScopeAsync(_scope, output, ct) ?? inner.AppendOutputAsync(_scope, output, ct);
    public Task<IReadOnlyList<InboxOutput>> ListOutputsAsync(string scope, string correlationId, DateTimeOffset since, CancellationToken ct = default)
        => inner.ListOutputsAsync(_scope, correlationId, since, ct);
    public Task<InboxOutputPage> ListOutputsAfterAsync(string scope, long? after, int limit, string? msgType = null, CancellationToken ct = default)
        => inner.ListOutputsAfterAsync(_scope, after, limit, msgType, ct);
    public Task<int> SweepHandedOffAsync(string scope, TimeSpan olderThan, TimeSpan retention, CancellationToken ct = default)
        => inner.SweepHandedOffAsync(_scope, olderThan, retention, ct);
    /// <summary>Retention is not scope-specific; every mounted org's dispatcher sweeps the shared store.</summary>
    public Task<int> PurgeExpiredAsync(TimeSpan outputRetention, int max, CancellationToken ct = default) => inner.PurgeExpiredAsync(outputRetention, max, ct);
    public Task<int> DeleteScopeAsync(string scope, CancellationToken ct = default)
        => _fenced?.RetireScopeAsync(_scope, ct) ?? inner.DeleteScopeAsync(_scope, ct);
    public Task<byte[]> GetScopeSecretAsync(string scope, CancellationToken ct = default) => inner.GetScopeSecretAsync(_scope, ct);

    public Task StartWakeupListenerAsync(Action<string> onReady, CancellationToken ct = default)
        => inner.StartWakeupListenerAsync(scope => { if (scope == _scope) onReady(orgId); }, ct);
}
