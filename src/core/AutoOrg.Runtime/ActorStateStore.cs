using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public sealed class UnknownEmitTargetException(string target, string sender, string msgType, string? correlationId = null)
    : InvalidOperationException($"Emit target '{target}' does not exist (from '{sender}', msg '{msgType}').")
{
    public string Target { get; } = target;
    public string Sender { get; } = sender;
    public string MsgType { get; } = msgType;
    public string? CorrelationId { get; } = correlationId;
}

public sealed record ActorDeliveryEffect(string EffectId, OutboxEffect Effect, OrgEnvelope? Envelope = null);
public sealed record ActorDeliveryBatch(
    string BatchId, string InputEnvelopeId, string CorrelationId, DateTimeOffset CreatedAtUtc,
    string LawSha256, IReadOnlyList<string> MemoryGroups, IReadOnlyDictionary<string, object?> ApprovalFields,
    IReadOnlyList<ActorDeliveryEffect> Effects, IReadOnlyList<OrgEnvelope> ReplayEnvelopes,
    int Attempts = 0, string? LastError = null, bool Dead = false,
    int DeliveredThrough = 0, int HopCount = 0);
public sealed record ActorPersistedEntry(
    string ActorName, string Key, ActorInstanceState State, IReadOnlyList<ActorDeliveryBatch> PendingBatches);

public readonly record struct OutboxBacklogStats(long PendingBatches, double OldestPendingAgeSeconds);

public interface IOutboxStatsSource
{
    string OrgName { get; }
    bool IsDisposed { get; }
    OutboxBacklogStats CachedOutboxStats { get; }
}

public sealed class NoopAsyncDisposable : IAsyncDisposable
{
    public static readonly NoopAsyncDisposable Instance = new();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public interface IActorStateStore
{
    bool IsDistributed => false;
    string Capabilities => "single-writer turns; atomic state/batch mutation; at-least-once delivery";
    Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(IReadOnlyDictionary<string, ActorDecl> actors, CancellationToken ct = default);
    Task<ActorPersistedEntry?> LoadOneAsync(string actorName, string key, ActorDecl actor, CancellationToken ct = default);
    Task<IAsyncDisposable> AcquireDistributedLockAsync(string actorName, string key, CancellationToken ct = default)
        => Task.FromResult<IAsyncDisposable>(NoopAsyncDisposable.Instance);
    async Task<IReadOnlyList<ActorPersistedEntry>> LoadStalePendingOutboxesAsync(
        IReadOnlyDictionary<string, ActorDecl> actors, TimeSpan minAge, CancellationToken ct = default)
    {
        var cutoff = DateTimeOffset.UtcNow - minAge;
        return (await LoadAllAsync(actors, ct)).Select(e => e with
        {
            PendingBatches = e.PendingBatches.Where(b => !b.Dead && b.CreatedAtUtc <= cutoff).ToArray()
        }).Where(e => e.PendingBatches.Count > 0).ToArray();
    }
    Task CommitAsync(string actorName, string key, ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default);
    /// <summary>
    /// Removes a delivered batch and any delivery lease on it.
    /// </summary>
    Task AcknowledgeAsync(string actorName, string key, string batchId, CancellationToken ct = default);
    /// <summary>
    /// Increments the batch's attempt counter, records <paramref name="error"/>, and parks it as <c>dead</c> when
    /// <paramref name="permanent"/> is true or attempts reach <paramref name="maxAttempts"/>. Returns the updated
    /// batch, or <c>null</c> if the batch was already acknowledged.
    /// </summary>
    Task<ActorDeliveryBatch?> RecordBatchFailureAsync(
        string actorName, string key, string batchId, string error, int maxAttempts, bool permanent = false, CancellationToken ct = default)
        => Task.FromResult<ActorDeliveryBatch?>(null);
    /// <summary>Resets a dead batch to pending (attempts = 0, last_error = null) so the reaper delivers it again.</summary>
    Task<bool> RequeueDeadBatchAsync(string actorName, string key, string batchId, CancellationToken ct = default)
        => Task.FromResult(false);
    /// <summary>Explicitly discards a dead batch (admin action).</summary>
    Task<bool> DiscardDeadBatchAsync(string actorName, string key, string batchId, CancellationToken ct = default)
        => Task.FromResult(false);
    /// <summary>
    /// Leases a pending batch to one deliverer until <paramref name="lease"/> elapses. Succeeds when the batch is
    /// unclaimed, its lease expired, or <paramref name="owner"/> already holds it (renewal). Stores shared across
    /// processes must implement this; the default only suits stores that a single process can see.
    /// </summary>
    Task<bool> TryClaimBatchAsync(string actorName, string key, string batchId, string owner, TimeSpan lease, CancellationToken ct = default)
        => Task.FromResult(true);
    /// <summary>Drops <paramref name="owner"/>'s lease so another deliverer can retry the batch immediately.</summary>
    Task ReleaseBatchClaimAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        => Task.CompletedTask;
    /// <summary>
    /// Lease-fenced conditional cursor write: advances <c>delivered_through</c> to at least
    /// <paramref name="deliveredThrough"/> only while <paramref name="owner"/> holds a live lease on the batch.
    /// Returns false without mutating when the lease expired or was claimed by another deliverer.
    /// </summary>
    Task<bool> TryCheckpointBatchAsync(string actorName, string key, string batchId, string owner, int deliveredThrough, CancellationToken ct = default)
        => Task.FromResult(false);
    /// <summary>
    /// Cheap backlog summary (count + oldest pending batch age) for metrics and `/healthz` without running a full JSON scan.
    /// When <paramref name="actorPrefix"/> is non-null, only actors whose stored name starts with that prefix are counted.
    /// </summary>
    Task<OutboxBacklogStats> GetPendingOutboxStatsAsync(string? actorPrefix = null, CancellationToken ct = default)
        => Task.FromResult(default(OutboxBacklogStats));
}

/// <summary>
/// Process-local batch leases for stores that only one process mutates.
/// </summary>
public sealed class BatchLeaseTable
{
    private readonly Dictionary<(string Actor, string Key, string Batch), (string Owner, DateTimeOffset Until)> _leases = new();

    public bool TryClaim(string actorName, string key, string batchId, string owner, TimeSpan lease, DateTimeOffset now)
    {
        lock (_leases)
        {
            var id = (actorName, key, batchId);
            if (_leases.TryGetValue(id, out var held) && held.Owner != owner && held.Until > now)
                return false;
            _leases[id] = (owner, now + lease);
            return true;
        }
    }

    public bool IsHeldBy(string actorName, string key, string batchId, string owner, DateTimeOffset now)
    {
        lock (_leases)
            return _leases.TryGetValue((actorName, key, batchId), out var held)
                   && held.Owner == owner && held.Until > now;
    }

    public bool RunIfHeldBy(string actorName, string key, string batchId, string owner, DateTimeOffset now, Func<bool> action)
    {
        lock (_leases)
        {
            if (!_leases.TryGetValue((actorName, key, batchId), out var held)
                || held.Owner != owner || held.Until <= now)
                return false;
            return action();
        }
    }

    public void Release(string actorName, string key, string batchId, string? owner = null)
    {
        lock (_leases)
        {
            var id = (actorName, key, batchId);
            if (_leases.TryGetValue(id, out var held) && (owner is null || held.Owner == owner))
                _leases.Remove(id);
        }
    }
}

/// <summary>One stored batch lease and the version token that guards its next conditional write.</summary>
public sealed record BatchLeaseRecord(string Owner, DateTimeOffset Until, string ETag);

/// <summary>
/// Lease records in a store with optimistic concurrency (Cosmos item ETags, Azure Table entity ETags).
/// </summary>
public interface IBatchLeaseRecords
{
    Task<BatchLeaseRecord?> ReadAsync(string actorName, string key, string batchId, CancellationToken ct);
    /// <summary>Inserts a lease; false when a record for the batch already exists.</summary>
    Task<bool> TryCreateAsync(string actorName, string key, string batchId, string owner, DateTimeOffset until, CancellationToken ct);
    /// <summary>Replaces a lease if it still carries <paramref name="etag"/>; false when it changed or vanished.</summary>
    Task<bool> TryReplaceAsync(string actorName, string key, string batchId, string owner, DateTimeOffset until, string etag, CancellationToken ct);
    /// <summary>Deletes a lease, only if it still carries <paramref name="etag"/> when one is given. Missing records are ignored.</summary>
    Task DeleteAsync(string actorName, string key, string batchId, string? etag, CancellationToken ct);
}

/// <summary>
/// Cross-process batch leases over <see cref="IBatchLeaseRecords"/>, with the semantics of the Postgres
/// <c>autoorg_outbox_claims</c> upsert: a claim succeeds when no lease exists, the lease expired, or the caller
/// already holds it (renewal). Every write is conditional, so two deliverers racing for one batch cannot both win.
/// Expiry uses the local clock of each process, so pods need loosely synchronized clocks relative to the lease length.
/// </summary>
public sealed class ConditionalBatchLeases(IBatchLeaseRecords records, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public async Task<bool> TryClaimAsync(string actorName, string key, string batchId, string owner, TimeSpan lease, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var until = now + (lease < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : lease);
        var current = await records.ReadAsync(actorName, key, batchId, ct).ConfigureAwait(false);
        if (current is null)
            return await records.TryCreateAsync(actorName, key, batchId, owner, until, ct).ConfigureAwait(false);
        if (current.Owner != owner && current.Until > now)
            return false;
        return await records.TryReplaceAsync(actorName, key, batchId, owner, until, current.ETag, ct).ConfigureAwait(false);
    }

    public async Task ReleaseAsync(string actorName, string key, string batchId, string owner, CancellationToken ct)
    {
        var current = await records.ReadAsync(actorName, key, batchId, ct).ConfigureAwait(false);
        if (current is not null && current.Owner == owner)
            await records.DeleteAsync(actorName, key, batchId, current.ETag, ct).ConfigureAwait(false);
    }

    /// <summary>Drops whatever lease the batch has; called once the batch is acknowledged.</summary>
    public Task ForgetAsync(string actorName, string key, string batchId, CancellationToken ct)
        => records.DeleteAsync(actorName, key, batchId, null, ct);

    public Task<BatchLeaseRecord?> ReadAsync(string actorName, string key, string batchId, CancellationToken ct)
        => records.ReadAsync(actorName, key, batchId, ct);

    public async Task<bool> IsHeldAsync(string actorName, string key, string batchId, CancellationToken ct)
        => await records.ReadAsync(actorName, key, batchId, ct).ConfigureAwait(false) is { } current && current.Until > _time.GetUtcNow();

    public async Task<bool> IsHeldByAsync(string actorName, string key, string batchId, string owner, CancellationToken ct)
        => await records.ReadAsync(actorName, key, batchId, ct).ConfigureAwait(false) is { } current
           && current.Owner == owner && current.Until > _time.GetUtcNow();

    /// <summary>
    /// Stale-outbox scan for a store with conditional leases: batches older than <paramref name="minAge"/> whose
    /// lease is absent or expired, so the reaper leaves batches a live deliverer is still renewing alone.
    /// </summary>
    public async Task<IReadOnlyList<ActorPersistedEntry>> FilterUnleasedStaleAsync(
        IReadOnlyList<ActorPersistedEntry> entries, TimeSpan minAge, CancellationToken ct)
    {
        var cutoff = _time.GetUtcNow() - minAge;
        var result = new List<ActorPersistedEntry>();
        foreach (var entry in entries)
        {
            var open = new List<ActorDeliveryBatch>();
            foreach (var batch in entry.PendingBatches.Where(b => !b.Dead && b.CreatedAtUtc <= cutoff))
                if (!await IsHeldAsync(entry.ActorName, entry.Key, batch.BatchId, ct).ConfigureAwait(false))
                    open.Add(batch);
            if (open.Count > 0)
                result.Add(entry with { PendingBatches = open });
        }
        return result;
    }
}

public sealed class InMemoryActorStateStore : IActorStateStore
{
    private readonly object _gate = new();
    private readonly Dictionary<(string, string), string> _store = new();
    private readonly Dictionary<(string Actor, string Key, string BatchId), DateTimeOffset> _pendingBatches = new();
    private readonly BatchLeaseTable _leases = new();
    public string Capabilities => "volatile; single-writer turns; atomic state/batch mutation; at-least-once delivery";
    public Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(IReadOnlyDictionary<string, ActorDecl> actors, CancellationToken ct = default)
    {
        string[] snapshot;
        lock (_gate) snapshot = [.. _store.Values];
        return Task.FromResult<IReadOnlyList<ActorPersistedEntry>>(snapshot.Select(s => ActorStateCodec.DeserializeEntry(s, actors))
            .OfType<ActorPersistedEntry>().ToArray());
    }
    public Task<ActorPersistedEntry?> LoadOneAsync(string actorName, string key, ActorDecl actor, CancellationToken ct = default)
    {
        string? raw;
        lock (_gate) _store.TryGetValue((actorName, key), out raw);
        return Task.FromResult(raw is not null ? ActorStateCodec.DeserializeEntry(raw, actor) : null);
    }
    public Task CommitAsync(string actorName, string key, ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _store[(actorName, key)] = _store.TryGetValue((actorName, key), out var raw)
                ? ActorStateCodec.Merge(raw, actorName, key, state, batch)
                : ActorStateCodec.SerializeEntry(new(actorName, key, state, batch is null ? [] : [batch]));
            if (batch is not null)
                _pendingBatches[(actorName, key, batch.BatchId)] = batch.CreatedAtUtc;
        }
        return Task.CompletedTask;
    }
    public Task AcknowledgeAsync(string actorName, string key, string batchId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_store.TryGetValue((actorName, key), out var raw))
                _store[(actorName, key)] = ActorStateCodec.RemoveBatch(raw, batchId);
            _pendingBatches.Remove((actorName, key, batchId));
        }
        _leases.Release(actorName, key, batchId);
        return Task.CompletedTask;
    }
    public Task<ActorDeliveryBatch?> RecordBatchFailureAsync(
        string actorName, string key, string batchId, string error, int maxAttempts, bool permanent = false, CancellationToken ct = default)
    {
        ActorDeliveryBatch? updated = null;
        lock (_gate)
        {
            if (_store.TryGetValue((actorName, key), out var raw))
            {
                var next = ActorStateCodec.RecordBatchFailure(raw, batchId, error, maxAttempts, permanent, out updated);
                if (updated is not null) _store[(actorName, key)] = next;
            }
        }
        if (updated?.Dead == true) _leases.Release(actorName, key, batchId);
        return Task.FromResult(updated);
    }
    public Task<bool> RequeueDeadBatchAsync(string actorName, string key, string batchId, CancellationToken ct = default)
    {
        bool requeued = false;
        lock (_gate)
        {
            if (_store.TryGetValue((actorName, key), out var raw))
            {
                var next = ActorStateCodec.RequeueDeadBatch(raw, batchId, out requeued);
                if (requeued) _store[(actorName, key)] = next;
            }
        }
        return Task.FromResult(requeued);
    }
    public Task<bool> DiscardDeadBatchAsync(string actorName, string key, string batchId, CancellationToken ct = default)
    {
        bool discarded = false;
        lock (_gate)
        {
            if (_store.TryGetValue((actorName, key), out var raw))
            {
                var next = ActorStateCodec.DiscardDeadBatch(raw, batchId, out discarded);
                if (discarded)
                {
                    _store[(actorName, key)] = next;
                    _pendingBatches.Remove((actorName, key, batchId));
                }
            }
        }
        if (discarded) _leases.Release(actorName, key, batchId);
        return Task.FromResult(discarded);
    }
    public Task<bool> TryClaimBatchAsync(string actorName, string key, string batchId, string owner, TimeSpan lease, CancellationToken ct = default)
        => Task.FromResult(_leases.TryClaim(actorName, key, batchId, owner, lease, DateTimeOffset.UtcNow));
    public Task ReleaseBatchClaimAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
    {
        _leases.Release(actorName, key, batchId, owner);
        return Task.CompletedTask;
    }
    public Task<bool> TryCheckpointBatchAsync(string actorName, string key, string batchId, string owner, int deliveredThrough, CancellationToken ct = default)
    {
        if (deliveredThrough < 0) throw new ArgumentOutOfRangeException(nameof(deliveredThrough));
        return Task.FromResult(_leases.RunIfHeldBy(actorName, key, batchId, owner, DateTimeOffset.UtcNow, () =>
        {
            lock (_gate)
            {
                if (!_store.TryGetValue((actorName, key), out var raw)) return false;
                var updated = ActorStateCodec.AdvanceBatchCursor(raw, batchId, deliveredThrough);
                if (updated is null) return false;
                _store[(actorName, key)] = updated;
                return true;
            }
        }));
    }
    public OutboxBacklogStats GetPendingOutboxStatsSnapshot(string? actorPrefix = null)
    {
        long count = 0;
        DateTimeOffset? oldest = null;
        lock (_gate)
        {
            foreach (var (k, created) in _pendingBatches)
            {
                if (actorPrefix is not null && !k.Actor.StartsWith(actorPrefix, StringComparison.Ordinal))
                    continue;
                count++;
                if (oldest is null || created < oldest.Value) oldest = created;
            }
        }
        double age = oldest is { } ts ? Math.Max(0, (DateTimeOffset.UtcNow - ts).TotalSeconds) : 0;
        return new OutboxBacklogStats(count, age);
    }
    public Task<OutboxBacklogStats> GetPendingOutboxStatsAsync(string? actorPrefix = null, CancellationToken ct = default)
        => Task.FromResult(GetPendingOutboxStatsSnapshot(actorPrefix));
}

public sealed class JsonDirActorStateStore : IActorStateStore
{
    private readonly string _rootDir;
    private static readonly ConcurrentDictionary<string, object> Gates = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, BatchLeaseTable> Leases = new(StringComparer.Ordinal);
    private BatchLeaseTable LeaseTable => Leases.GetOrAdd(_rootDir, _ => new());
    public string Capabilities => "durable atomic file replacement; same-process mutation gates; single-writer turns; at-least-once delivery";
    public JsonDirActorStateStore(string rootDir)
    {
        _rootDir = Path.GetFullPath(rootDir);
        Directory.CreateDirectory(_rootDir);
    }
    public Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(IReadOnlyDictionary<string, ActorDecl> actors, CancellationToken ct = default)
    {
        var entries = new List<ActorPersistedEntry>();
        foreach (var file in Directory.EnumerateFiles(_rootDir, "*.actor.json", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            lock (Gates.GetOrAdd(file, _ => new()))
            {
                if (ActorStateCodec.DeserializeEntry(File.ReadAllText(file), actors) is { } entry) entries.Add(entry);
            }
        }
        return Task.FromResult<IReadOnlyList<ActorPersistedEntry>>(entries);
    }
    public Task<ActorPersistedEntry?> LoadOneAsync(string actorName, string key, ActorDecl actor, CancellationToken ct = default)
    {
        var path = FilePath(actorName, key);
        lock (Gates.GetOrAdd(path, _ => new()))
            return Task.FromResult(File.Exists(path) ? ActorStateCodec.DeserializeEntry(File.ReadAllText(path), actor) : null);
    }
    public Task CommitAsync(string actorName, string key, ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default)
    {
        var path = FilePath(actorName, key);
        lock (Gates.GetOrAdd(path, _ => new()))
        {
            var raw = File.Exists(path) ? File.ReadAllText(path) : null;
            AtomicFileIO.WriteAllTextAtomic(path, ActorStateCodec.Merge(raw, actorName, key, state, batch));
        }
        return Task.CompletedTask;
    }
    public Task AcknowledgeAsync(string actorName, string key, string batchId, CancellationToken ct = default)
    {
        var path = FilePath(actorName, key);
        lock (Gates.GetOrAdd(path, _ => new()))
            if (File.Exists(path)) AtomicFileIO.WriteAllTextAtomic(path, ActorStateCodec.RemoveBatch(File.ReadAllText(path), batchId));
        LeaseTable.Release(actorName, key, batchId);
        return Task.CompletedTask;
    }
    public Task<ActorDeliveryBatch?> RecordBatchFailureAsync(
        string actorName, string key, string batchId, string error, int maxAttempts, bool permanent = false, CancellationToken ct = default)
    {
        ActorDeliveryBatch? updated = null;
        var path = FilePath(actorName, key);
        lock (Gates.GetOrAdd(path, _ => new()))
        {
            if (File.Exists(path))
            {
                var next = ActorStateCodec.RecordBatchFailure(File.ReadAllText(path), batchId, error, maxAttempts, permanent, out updated);
                if (updated is not null) AtomicFileIO.WriteAllTextAtomic(path, next);
            }
        }
        if (updated?.Dead == true) LeaseTable.Release(actorName, key, batchId);
        return Task.FromResult(updated);
    }
    public Task<bool> RequeueDeadBatchAsync(string actorName, string key, string batchId, CancellationToken ct = default)
    {
        bool requeued = false;
        var path = FilePath(actorName, key);
        lock (Gates.GetOrAdd(path, _ => new()))
        {
            if (File.Exists(path))
            {
                var next = ActorStateCodec.RequeueDeadBatch(File.ReadAllText(path), batchId, out requeued);
                if (requeued) AtomicFileIO.WriteAllTextAtomic(path, next);
            }
        }
        return Task.FromResult(requeued);
    }
    public Task<bool> DiscardDeadBatchAsync(string actorName, string key, string batchId, CancellationToken ct = default)
    {
        bool discarded = false;
        var path = FilePath(actorName, key);
        lock (Gates.GetOrAdd(path, _ => new()))
        {
            if (File.Exists(path))
            {
                var next = ActorStateCodec.DiscardDeadBatch(File.ReadAllText(path), batchId, out discarded);
                if (discarded) AtomicFileIO.WriteAllTextAtomic(path, next);
            }
        }
        if (discarded) LeaseTable.Release(actorName, key, batchId);
        return Task.FromResult(discarded);
    }
    public Task<bool> TryClaimBatchAsync(string actorName, string key, string batchId, string owner, TimeSpan lease, CancellationToken ct = default)
        => Task.FromResult(LeaseTable.TryClaim(actorName, key, batchId, owner, lease, DateTimeOffset.UtcNow));
    public Task ReleaseBatchClaimAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
    {
        LeaseTable.Release(actorName, key, batchId, owner);
        return Task.CompletedTask;
    }
    public Task<bool> TryCheckpointBatchAsync(string actorName, string key, string batchId, string owner, int deliveredThrough, CancellationToken ct = default)
    {
        if (deliveredThrough < 0) throw new ArgumentOutOfRangeException(nameof(deliveredThrough));
        var path = FilePath(actorName, key);
        return Task.FromResult(LeaseTable.RunIfHeldBy(actorName, key, batchId, owner, DateTimeOffset.UtcNow, () =>
        {
            lock (Gates.GetOrAdd(path, _ => new()))
            {
                if (!File.Exists(path)) return false;
                var updated = ActorStateCodec.AdvanceBatchCursor(File.ReadAllText(path), batchId, deliveredThrough);
                if (updated is null) return false;
                AtomicFileIO.WriteAllTextAtomic(path, updated);
                return true;
            }
        }));
    }
    public Task<OutboxBacklogStats> GetPendingOutboxStatsAsync(string? actorPrefix = null, CancellationToken ct = default)
    {
        long count = 0;
        DateTimeOffset? oldest = null;
        foreach (var file in Directory.EnumerateFiles(_rootDir, "*.actor.json", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            string raw;
            lock (Gates.GetOrAdd(file, _ => new())) raw = File.ReadAllText(file);
            ActorStateCodec.AccumulatePendingBatchStats(raw, actorPrefix, ref count, ref oldest);
        }
        double age = oldest is { } o ? Math.Max(0, (DateTimeOffset.UtcNow - o).TotalSeconds) : 0;
        return Task.FromResult(new OutboxBacklogStats(count, age));
    }
    private string FilePath(string actor, string key)
        => Path.Combine(_rootDir, ActorStateCodec.Digest(actor), ActorStateCodec.Digest(actor, key) + ".actor.json");
}

public static class ActorStateCodec
{
    public static void AccumulatePendingBatchStats(string rawJson, string? actorPrefix, ref long count, ref DateTimeOffset? oldest)
    {
        using var doc = JsonDocument.Parse(rawJson);
        if (actorPrefix is not null
            && (!doc.RootElement.TryGetProperty("actor_name", out var an)
                || an.ValueKind != JsonValueKind.String
                || !(an.GetString()?.StartsWith(actorPrefix, StringComparison.Ordinal) ?? false)))
            return;
        if (!doc.RootElement.TryGetProperty("pending_batches", out var pb) || pb.ValueKind != JsonValueKind.Array)
            return;
        foreach (var b in pb.EnumerateArray())
        {
            count++;
            if (b.TryGetProperty("created_at_utc", out var c) && c.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(c.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var ts))
            {
                if (oldest is null || ts < oldest.Value) oldest = ts;
            }
        }
    }

    public static string Digest(params string[] values)
    {
        using var stream = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (var value in values)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            BinaryPrimitives.WriteUInt32BigEndian(length, checked((uint)bytes.Length));
            stream.Write(length);
            stream.Write(bytes);
        }
        return Convert.ToHexString(SHA256.HashData(stream.ToArray())).ToLowerInvariant();
    }
    public static ActorDeliveryBatch Materialize(string orgName, ActorDecl actor, string key, OrgEnvelope input,
        string lawSha256, IReadOnlyList<string> memoryGroups, ActorInstanceState state,
        IReadOnlyList<OutboxEffect> effects, IReadOnlyList<OrgEnvelope> replays, int hopCount = 0)
    {
        var id = "batch_" + Digest("autoorg.batch.v1", orgName, actor.Name, key, input.EnvelopeId);
        var rootId = input.RootEnvelopeId;
        var materialized = effects.Select((effect, index) =>
        {
            var digest = Digest("autoorg.effect.v1", id, index.ToString(CultureInfo.InvariantCulture));
            var envelope = effect switch
            {
                EmitMessageOutbox emit => new OrgEnvelope("emit_" + digest, input.CorrelationId, actor.Name, emit.Target, emit.MsgType, emit.Payload, rootId),
                RequestApprovalOutbox approval => new OrgEnvelope("approval_" + digest, input.CorrelationId, approval.RoleName, actor.Name,
                    "ApprovalGranted", new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [actor.KeyBy?.Name ?? "task_id"] = key, ["role"] = approval.RoleName, ["payload_hash"] = approval.BoundHash
                    }, rootId),
                _ => null
            };
            return new ActorDeliveryEffect("effect_" + digest, effect, envelope);
        }).ToArray();
        var batch = new ActorDeliveryBatch(id, input.EnvelopeId, input.CorrelationId, DateTimeOffset.UtcNow, lawSha256,
            memoryGroups, state.SnapshotForSerialization(), materialized, replays, DeliveredThrough: 0, HopCount: hopCount);
        return DeserializeEntry(SerializeEntry(new(actor.Name, key, state, [batch]))).PendingBatches[0];
    }
    public static string Merge(string? current, string actor, string key, ActorInstanceState state, ActorDeliveryBatch? batch)
    {
        var pending = current is null ? new List<ActorDeliveryBatch>() : DeserializeEntry(current).PendingBatches.ToList();
        if (batch is not null && pending.All(b => b.BatchId != batch.BatchId)) pending.Add(batch);
        return SerializeEntry(new(actor, key, state, pending));
    }
    public static string RemoveBatch(string current, string batchId)
    {
        var entry = DeserializeEntry(current);
        return SerializeEntry(entry with { PendingBatches = entry.PendingBatches.Where(b => b.BatchId != batchId).ToArray() });
    }
    public static string? AdvanceBatchCursor(string current, string batchId, int deliveredThrough)
    {
        var entry = DeserializeEntry(current);
        bool found = false;
        var updated = entry.PendingBatches.Select(b =>
        {
            if (b.BatchId != batchId) return b;
            found = true;
            return deliveredThrough > b.DeliveredThrough ? b with { DeliveredThrough = deliveredThrough } : b;
        }).ToArray();
        return found ? SerializeEntry(entry with { PendingBatches = updated }) : null;
    }
    public static string RecordBatchFailure(
        string current, string batchId, string error, int maxAttempts, bool permanent, out ActorDeliveryBatch? updated)
    {
        var entry = DeserializeEntry(current);
        updated = null;
        var limit = Math.Max(1, maxAttempts);
        var trimmed = error.Length > 1024 ? error[..1024] : error;
        var next = new ActorDeliveryBatch[entry.PendingBatches.Count];
        for (int i = 0; i < entry.PendingBatches.Count; i++)
        {
            var b = entry.PendingBatches[i];
            if (b.BatchId == batchId)
            {
                var attempts = b.Attempts + 1;
                var dead = permanent || b.Dead || attempts >= limit;
                b = b with { Attempts = attempts, LastError = trimmed, Dead = dead };
                updated = b;
            }
            next[i] = b;
        }
        return updated is null ? current : SerializeEntry(entry with { PendingBatches = next });
    }
    public static string RequeueDeadBatch(string current, string batchId, out bool requeued)
    {
        var entry = DeserializeEntry(current);
        requeued = false;
        var next = new ActorDeliveryBatch[entry.PendingBatches.Count];
        for (int i = 0; i < entry.PendingBatches.Count; i++)
        {
            var b = entry.PendingBatches[i];
            if (b.BatchId == batchId && b.Dead)
            {
                b = b with { Attempts = 0, LastError = null, Dead = false };
                requeued = true;
            }
            next[i] = b;
        }
        return requeued ? SerializeEntry(entry with { PendingBatches = next }) : current;
    }
    public static string DiscardDeadBatch(string current, string batchId, out bool discarded)
    {
        var entry = DeserializeEntry(current);
        discarded = entry.PendingBatches.Any(b => b.BatchId == batchId && b.Dead);
        if (!discarded) return current;
        return SerializeEntry(entry with { PendingBatches = entry.PendingBatches.Where(b => b.BatchId != batchId).ToArray() });
    }
    public static string SerializeEntry(ActorPersistedEntry entry)
    {
        var state = new Dictionary<string, object?>
        {
            ["fields"] = entry.State.Fields.ToDictionary(p => p.Key, p => p.Value is HashSet<string> set ? (object)set.Order(StringComparer.Ordinal).ToArray() : p.Value),
            ["set_fields"] = entry.State.Fields.Where(p => p.Value is HashSet<string>).Select(p => p.Key).Order(StringComparer.Ordinal).ToArray(),
            ["processed_ids"] = entry.State.ProcessedEnvelopeIds.Order(StringComparer.Ordinal).ToArray(),
            ["stashed_envelopes"] = entry.State.StashedEnvelopes.Select(EnvelopeWire).ToArray()
        };
        if (entry.State.EffectLedger.Count > 0)
            state["effect_ledger"] = entry.State.EffectLedger.Order(StringComparer.Ordinal).ToArray();
        return JsonSerializer.Serialize(new
        {
            schema_version = 1, actor_name = entry.ActorName, key = entry.Key,
            state,
            pending_batches = entry.PendingBatches.Select(BatchWire).ToArray()
        });
    }
    private static Dictionary<string, object?> BatchWire(ActorDeliveryBatch b)
    {
        var wire = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["batch_id"] = b.BatchId,
            ["input_envelope_id"] = b.InputEnvelopeId,
            ["correlation_id"] = b.CorrelationId,
            ["created_at_utc"] = b.CreatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["law_sha256"] = b.LawSha256,
            ["memory_groups"] = b.MemoryGroups,
            ["approval_fields"] = b.ApprovalFields,
            ["effects"] = b.Effects.Select(EffectWire).ToArray(),
            ["replay_envelopes"] = b.ReplayEnvelopes.Select(EnvelopeWire).ToArray(),
        };
        if (b.Attempts > 0) wire["attempts"] = b.Attempts;
        if (b.LastError is not null) wire["last_error"] = b.LastError;
        if (b.Dead) wire["dead"] = true;
        if (b.DeliveredThrough > 0) wire["delivered_through"] = b.DeliveredThrough;
        if (b.HopCount > 0) wire["hop_count"] = b.HopCount;
        return wire;
    }
    private static object EnvelopeWire(OrgEnvelope e)
    {
        var wire = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["envelope_id"] = e.EnvelopeId,
            ["correlation_id"] = e.CorrelationId,
            ["sender"] = e.Sender,
            ["target"] = e.Target,
            ["msg_type"] = e.MsgType,
            ["payload"] = e.Payload
        };
        if (e.RootEnvelopeId is not null) wire["root_envelope_id"] = e.RootEnvelopeId;
        return wire;
    }
    private static object EffectWire(ActorDeliveryEffect delivery)
    {
        var e = new Dictionary<string, object?> { ["effect_id"] = delivery.EffectId };
        switch (delivery.Effect)
        {
            case InvokeIrreversibleToolOutbox tool:
                e["kind"] = "invoke_tool"; e["idempotency_key"] = tool.IdempotencyKey;
                e["tool_name"] = tool.ToolName; e["op_name"] = tool.OpName; e["args"] = tool.NamedArgs; break;
            case EmitMessageOutbox:
                e["kind"] = "emit"; e["envelope"] = EnvelopeWire(delivery.Envelope ?? throw new JsonException("Missing emit envelope.")); break;
            case RequestApprovalOutbox approval:
                e["kind"] = "request_approval"; e["role_name"] = approval.RoleName; e["bound_hash"] = approval.BoundHash;
                e["approved_envelope"] = EnvelopeWire(delivery.Envelope ?? throw new JsonException("Missing approval envelope.")); break;
            case EscalateOutbox escalate:
                e["kind"] = "escalate"; e["role_name"] = escalate.RoleName; e["reason"] = escalate.Reason; break;
            case AppendMemoryOutbox memory:
                e["kind"] = "append_memory"; e["memory_name"] = memory.MemoryName; e["entry"] = memory.Entry; break;
            case CurateMemoryOutbox memory:
                e["kind"] = "curate_memory"; e["memory_name"] = memory.MemoryName; e["entry"] = memory.Entry; break;
            case ScheduleTimerOutbox timer:
                e["kind"] = "schedule_timer"; e["timer_name"] = timer.TimerName;
                e["after_duration"] = timer.AfterDuration; e["every_duration"] = timer.EveryDuration; break;
            case CancelTimerOutbox timer:
                e["kind"] = "cancel_timer"; e["timer_name"] = timer.TimerName; break;
            case ScheduleReminderOutbox reminder:
                e["kind"] = "schedule_reminder"; e["reminder_name"] = reminder.ReminderName;
                e["after_duration"] = reminder.AfterDuration; e["every_duration"] = reminder.EveryDuration; break;
            case CancelReminderOutbox reminder:
                e["kind"] = "cancel_reminder"; e["reminder_name"] = reminder.ReminderName; break;
            default: throw new JsonException("Unknown actor effect.");
        }
        return e;
    }
    public static ActorPersistedEntry DeserializeEntry(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.GetProperty("schema_version").GetInt32() != 1) throw new JsonException("Unsupported actor schema version.");
        var state = root.GetProperty("state");
        var fields = Map(state.GetProperty("fields"));
        foreach (var setField in state.GetProperty("set_fields").EnumerateArray())
        {
            var name = setField.GetString()!;
            fields[name] = state.GetProperty("fields").GetProperty(name).EnumerateArray().Select(s => s.GetString() ?? throw new JsonException("Invalid set member."))
                .ToHashSet(StringComparer.Ordinal);
        }
        return new(S(root, "actor_name"), S(root, "key"),
            new(fields, state.GetProperty("processed_ids").EnumerateArray().Select(s => s.GetString()!).ToHashSet(StringComparer.Ordinal),
                state.GetProperty("stashed_envelopes").EnumerateArray().Select(Envelope).ToList(),
                state.TryGetProperty("effect_ledger", out var ledger)
                    ? ledger.EnumerateArray().Select(s => s.GetString() ?? throw new JsonException("Invalid effect ledger entry.")).ToHashSet(StringComparer.Ordinal)
                    : null),
            root.GetProperty("pending_batches").EnumerateArray().Select(b => new ActorDeliveryBatch(
                S(b, "batch_id"), S(b, "input_envelope_id"), S(b, "correlation_id"),
                DateTimeOffset.Parse(S(b, "created_at_utc"), CultureInfo.InvariantCulture), S(b, "law_sha256"),
                b.GetProperty("memory_groups").EnumerateArray().Select(s => s.GetString()!).ToArray(),
                Map(b.GetProperty("approval_fields")), b.GetProperty("effects").EnumerateArray().Select(Effect).ToArray(),
                b.GetProperty("replay_envelopes").EnumerateArray().Select(Envelope).ToArray(),
                OptionalNonNegativeInt(b, "attempts"), OptionalNullableString(b, "last_error"), OptionalBool(b, "dead"),
                OptionalNonNegativeInt(b, "delivered_through"), OptionalNonNegativeInt(b, "hop_count"))).ToArray());
    }
    public static ActorPersistedEntry? DeserializeEntry(string json, IReadOnlyDictionary<string, ActorDecl> actors)
    {
        var entry = DeserializeEntry(json);
        return actors.TryGetValue(entry.ActorName, out var actor) ? WithDeclaredStateTypes(entry, actor) : null;
    }
    /// <summary>Decodes an entry and restores its state fields to the types <paramref name="actor"/> declares.</summary>
    public static ActorPersistedEntry DeserializeEntry(string json, ActorDecl actor) => WithDeclaredStateTypes(DeserializeEntry(json), actor);
    private static ActorPersistedEntry WithDeclaredStateTypes(ActorPersistedEntry entry, ActorDecl actor)
    {
        var typed = OrgValueTypes.CoerceFields(entry.State.Fields, actor.StateFields);
        foreach (var (name, value) in typed) entry.State.Fields[name] = value;
        return entry;
    }
    private static ActorDeliveryEffect Effect(JsonElement e)
    {
        OrgEnvelope? envelope = null;
        OutboxEffect effect = S(e, "kind") switch
        {
            "invoke_tool" => new InvokeIrreversibleToolOutbox(S(e, "idempotency_key"), S(e, "tool_name"), S(e, "op_name"), Map(e.GetProperty("args"))),
            "emit" => Emit(envelope = Envelope(e.GetProperty("envelope"))),
            "request_approval" => Approval(e, envelope = Envelope(e.GetProperty("approved_envelope"))),
            "escalate" => new EscalateOutbox(S(e, "role_name"), S(e, "reason")),
            "append_memory" => new AppendMemoryOutbox(S(e, "memory_name"), S(e, "entry")),
            "curate_memory" => new CurateMemoryOutbox(S(e, "memory_name"), S(e, "entry")),
            "schedule_timer" => new ScheduleTimerOutbox(S(e, "timer_name"), S(e, "after_duration"), OptionalString(e, "every_duration")),
            "cancel_timer" => new CancelTimerOutbox(S(e, "timer_name")),
            "schedule_reminder" => new ScheduleReminderOutbox(S(e, "reminder_name"), S(e, "after_duration"), OptionalString(e, "every_duration")),
            "cancel_reminder" => new CancelReminderOutbox(S(e, "reminder_name")),
            _ => throw new JsonException("Unknown actor effect kind.")
        };
        return new(S(e, "effect_id"), effect, envelope);
    }
    private static OutboxEffect Emit(OrgEnvelope e) => new EmitMessageOutbox(e.Target, e.MsgType, new(e.Payload, StringComparer.Ordinal));
    private static OutboxEffect Approval(JsonElement e, OrgEnvelope _) => new RequestApprovalOutbox(S(e, "role_name"), S(e, "bound_hash"));
    private static string S(JsonElement e, string name) => e.GetProperty(name).GetString() ?? throw new JsonException($"Missing string {name}.");
    private static string? OptionalString(JsonElement e, string name)
        => e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : S(e, name);
    private static int OptionalNonNegativeInt(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null) return 0;
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out var val) || val < 0)
            throw new JsonException($"Batch {name} must be a non-negative integer.");
        return val;
    }
    private static string? OptionalNullableString(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null) return null;
        if (prop.ValueKind != JsonValueKind.String) throw new JsonException($"Batch {name} must be a string or null.");
        return prop.GetString();
    }
    private static bool OptionalBool(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var prop)) return false;
        if (prop.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new JsonException($"Batch {name} must be a boolean.");
        return prop.GetBoolean();
    }
    private static OrgEnvelope Envelope(JsonElement e)
        => new(S(e, "envelope_id"), S(e, "correlation_id"), S(e, "sender"), S(e, "target"), S(e, "msg_type"), Map(e.GetProperty("payload")),
            e.TryGetProperty("root_envelope_id", out var r) && r.ValueKind != JsonValueKind.Null ? S(e, "root_envelope_id") : null);
    private static Dictionary<string, object?> Map(JsonElement e)
        => e.EnumerateObject().ToDictionary(p => p.Name, p => Value(p.Value), StringComparer.Ordinal);
    private static object? Value(JsonElement e) => OrgValueTypes.FromJson(e);
}

public static class ActorStateStoreFactory
{
    private static readonly ConcurrentDictionary<string, Func<ActorStoreBindingEntry, string?, IActorStateStore>> Registry = new(StringComparer.OrdinalIgnoreCase);
    public static void Register(string backendName, Func<ActorStoreBindingEntry, string?, IActorStateStore> factory) => Registry[backendName] = factory;
    public static IActorStateStore Create(ActorStoreBindingEntry? binding, string? baseDirectory)
    {
        if (binding is null || string.Equals(binding.Backend, "in_memory", StringComparison.OrdinalIgnoreCase)) return new InMemoryActorStateStore();
        if (Registry.TryGetValue(binding.Backend, out var factory)) return factory(binding, baseDirectory);
        if (string.Equals(binding.Backend, "json_dir", StringComparison.OrdinalIgnoreCase))
        {
            var path = string.IsNullOrWhiteSpace(binding.Path) ? "data/actors" : binding.Path;
            return new JsonDirActorStateStore(Path.IsPathRooted(path) ? path : Path.Combine(baseDirectory ?? Directory.GetCurrentDirectory(), path));
        }
        throw new NotSupportedException($"Actor store backend '{binding.Backend}' is not registered.");
    }
}
