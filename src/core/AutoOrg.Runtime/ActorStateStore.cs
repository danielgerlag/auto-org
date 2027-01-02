using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    int DeliveredThrough = 0, int HopCount = 0)
{
    /// <summary>
    /// When the current effect first failed. A requeue keeps it, because that is how old the tool's
    /// idempotency key is.
    /// </summary>
    public DateTimeOffset? FirstFailedAtUtc { get; init; }
    /// <summary>Nobody delivers the batch before this time, on any replica.</summary>
    public DateTimeOffset? NextAttemptAtUtc { get; init; }
    /// <summary>How many of <see cref="Attempts"/> were <see cref="DeliveryFailureKind.Limited"/>.</summary>
    public int LimitedAttempts { get; init; }
    /// <summary>
    /// The last effect that failed. It is behind <see cref="DeliveredThrough"/> when the progress before it couldn't be stored.
    /// Storing that progress later must not make a call look new that was already tried.
    /// </summary>
    public int FailedEffect { get; init; }
    /// <summary>Every failure of the current effect came before its tool was reached, such as a budget that refused the call.</summary>
    public bool NeverSent { get; init; }

    public bool ContainsToolCall() => Effects.Any(e => e.Effect is InvokeIrreversibleToolOutbox);

    public bool HasPendingExternalOutput() => Effects.Skip(DeliveredThrough).Any(e => e.Effect is EmitMessageOutbox { Target: "External" });

    /// <summary>A live turn with an output still owns its place, including while an earlier effect retries; a dead turn only holds at its external effect.</summary>
    public bool OrdersExternalOutput() => HasPendingExternalOutput()
        && (!Dead || CurrentEffect is EmitMessageOutbox { Target: "External" });

    public bool IsDue(DateTimeOffset now) => !Dead && (NextAttemptAtUtc is not { } next || next <= now);

    /// <summary>The effect that failed, or else the one to deliver next. Null when it is a replay.</summary>
    public OutboxEffect? CurrentEffect => Effects.ElementAtOrDefault(CurrentIndex)?.Effect;

    /// <summary>Where <see cref="CurrentEffect"/> is. Everything before it was delivered, even if the stored cursor is behind.</summary>
    public int CurrentIndex => Math.Max(DeliveredThrough, FailedEffect);

    /// <summary>
    /// The tool call that a dead batch stopped at. Null when it stopped at something else, or when the call was never
    /// sent. Nothing after it needs its result: an irreversible call can't bind one (AORG012).
    /// </summary>
    public InvokeIrreversibleToolOutbox? FailedCall => Dead && FirstFailedAtUtc is not null && !NeverSent ? CurrentEffect as InvokeIrreversibleToolOutbox : null;

    /// <summary>What is delivered after the current effect: the other effects, then the messages that the turn released.</summary>
    public IEnumerable<OutboxEffect> EffectsAfterCurrent => Effects.Skip(CurrentIndex + 1).Select(e => e.Effect);
    /// <summary>The released message that is delivered next or that failed. Null when that is an effect.</summary>
    public OrgEnvelope? CurrentReplay => CurrentIndex < Effects.Count ? null : ReplayEnvelopes.ElementAtOrDefault(CurrentIndex - Effects.Count);
    public IEnumerable<OrgEnvelope> ReplaysAfterCurrent => ReplayEnvelopes.Skip(Math.Max(0, CurrentIndex + 1 - Effects.Count));

    /// <summary>A short name of what is delivered next or failed, for people and logs.</summary>
    public string CurrentName => CurrentEffect is { } effect ? NameOf(effect) : CurrentReplay is { } replay ? NameOf(replay) : "replay";
    public static string NameOf(OrgEnvelope replay) => $"replay {replay.MsgType}";
    public static string NameOf(OutboxEffect effect) => effect switch
    {
        InvokeIrreversibleToolOutbox tool => $"{tool.ToolName}.{tool.OpName}",
        EmitMessageOutbox emit => $"emit {emit.MsgType} -> {emit.Target}",
        RoleTaskOutbox task => $"assign {task.TaskName} -> {task.RoleName}",
        AppendMemoryOutbox append => $"append {append.MemoryName}",
        CurateMemoryOutbox curate => $"curate {curate.MemoryName}",
        _ => effect.GetType().Name
    };

    /// <summary>
    /// Changes when the batch isn't what somebody looked at any more: another of its effects is failing now, it was given up,
    /// or its retry window started again. Another failed attempt doesn't change it while it is still retried. A dead batch's
    /// version includes its last failure, so one that was sent again and died in another way is different.
    /// </summary>
    public string Version => string.Create(CultureInfo.InvariantCulture,
        $"{CurrentIndex}.{FirstFailedAtUtc?.ToUnixTimeMilliseconds()}.{(Dead ? $"dead.{Attempts}.{ActorStateCodec.Digest(LastError ?? "")[..16]}" : "retrying")}");

    /// <summary>Whether the batch is dead, or for false, whether it failed and is tried again by itself.</summary>
    public bool IsFailed(bool dead) => Dead == dead && (dead || FirstFailedAtUtc is not null);

    internal ActorDeliveryBatch Failed(BatchFailure failure) => this with
    {
        Attempts = Attempts + 1,
        LimitedAttempts = LimitedAttempts + (failure.Limited ? 1 : 0),
        LastError = failure.Error.Length > 1024 ? failure.Error[..1024] : failure.Error,
        Dead = Dead || failure.NextAttemptAtUtc is null,
        FirstFailedAtUtc = FirstFailedAtUtc ?? failure.FailedAtUtc,
        FailedEffect = Math.Max(FailedEffect, failure.Effect),
        // A failure of an earlier effect, which is repeated after a lost checkpoint, says nothing about this one.
        NeverSent = failure.Effect < CurrentIndex ? NeverSent
            : failure.NotSent && (NeverSent || FirstFailedAtUtc is null || failure.Effect > CurrentIndex),
        NextAttemptAtUtc = failure.NextAttemptAtUtc
    };

    internal ActorDeliveryBatch Requeued(bool restartWindow) => this with
    {
        Attempts = 0, LimitedAttempts = 0, LastError = null, Dead = false, NextAttemptAtUtc = null,
        FirstFailedAtUtc = restartWindow ? null : FirstFailedAtUtc,
        FailedEffect = restartWindow ? 0 : FailedEffect,
        NeverSent = !restartWindow && NeverSent
    };

    /// <summary>Once every effect that failed got through, the next one starts without any failures.</summary>
    public ActorDeliveryBatch Advanced(int deliveredThrough)
        => deliveredThrough <= DeliveredThrough ? this
            : deliveredThrough <= FailedEffect ? this with { DeliveredThrough = deliveredThrough }
            : this with
            {
                DeliveredThrough = deliveredThrough, FailedEffect = 0, NeverSent = false,
                Attempts = 0, LimitedAttempts = 0, LastError = null, FirstFailedAtUtc = null, NextAttemptAtUtc = null
            };

    /// <summary>
    /// Which of an actor's batches recovery should try now: old enough, due, and not behind a tool or external output
    /// batch that is dead or waits for its next attempt. Those couldn't be delivered, so claiming them would only cost store calls.
    /// </summary>
    public static IReadOnlyList<ActorDeliveryBatch> Recoverable(
        IReadOnlyList<ActorDeliveryBatch> pending, DateTimeOffset createdBefore, DateTimeOffset now)
    {
        var result = new List<ActorDeliveryBatch>();
        var toolsBlocked = false;
        var outputsBlocked = false;
        foreach (var batch in pending)
        {
            var isTool = batch.ContainsToolCall();
            var isOutput = batch.HasPendingExternalOutput();
            var due = batch.IsDue(now);
            if (due && batch.CreatedAtUtc <= createdBefore && !(isTool && toolsBlocked) && !(isOutput && outputsBlocked)) result.Add(batch);
            toolsBlocked |= isTool && !due;
            outputsBlocked |= batch.OrdersExternalOutput() && !due;
        }
        return result;
    }
}

/// <summary>A failed delivery attempt, as its deliverer judged it.</summary>
/// <param name="NextAttemptAtUtc">When to try again. Null parks the batch as dead.</param>
/// <param name="Limited">Counts towards <see cref="OutboxRetryPolicy.MaxAttempts"/>.</param>
/// <param name="Effect">The index of the effect that failed, counting the replays after the effects.</param>
/// <param name="NotSent">It failed before its tool was reached.</param>
public sealed record BatchFailure(
    string Error, DateTimeOffset FailedAtUtc, DateTimeOffset? NextAttemptAtUtc, bool Limited = false, int Effect = 0, bool NotSent = false);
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

public interface IActorTurn : IAsyncDisposable
{
    Task CommitAsync(ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default);
}

internal sealed class ActorTurn(IActorStateStore store, string name, string key, IAsyncDisposable handle) : IActorTurn
{
    public Task CommitAsync(ActorInstanceState state, ActorDeliveryBatch? batch, CancellationToken ct)
        => store.CommitAsync(name, key, state, batch, ct);
    public ValueTask DisposeAsync() => handle.DisposeAsync();
}

/// <summary>
/// Durable actor state and its pending outbox. A member that affects delivery or reporting has no default, so a
/// store or wrapper that leaves one out does not compile. The members with a default compose required members and
/// give the right answer for every store. Override them to do less work, and forward them from wrappers.
/// </summary>
public interface IActorStateStore
{
    /// <summary>
    /// True when several processes write to this store. The engine then reloads the actor on every turn, and hosts
    /// recover batches that other processes left behind.
    /// </summary>
    bool IsDistributed { get; }
    /// <summary>Durability, turn coordination, leases and delivery. Start with <c>durable</c> only if committed
    /// state and pending outbox batches survive restart. Broker outputs require this capability.</summary>
    string Capabilities { get; }
    Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(IReadOnlyDictionary<string, ActorDecl> actors, CancellationToken ct = default);
    Task<ActorPersistedEntry?> LoadOneAsync(string actorName, string key, ActorDecl actor, CancellationToken ct = default);
    /// <summary>
    /// Reads a single live (non-dead) pending outbox batch without deserializing the actor's state or processed IDs.
    /// Stores that can project a single batch override this to avoid full-entry deserialization on every delivery.
    /// </summary>
    async Task<ActorDeliveryBatch?> LoadPendingBatchAsync(string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
    {
        var current = await LoadOneAsync(actorName, key, actor, ct).ConfigureAwait(false);
        return current?.PendingBatches.FirstOrDefault(b => b.BatchId == batchId && !b.Dead);
    }
    /// <summary>
    /// For a live tool batch, returns the first tool-bearing batch in persistent append order, including a
    /// dead-lettered head. Returns null if the requested batch itself is gone or dead. Both checks must use
    /// the same snapshot, not a reaper's filtered list (it may omit leased or dead predecessors).
    /// </summary>
    async Task<ActorDeliveryBatch?> LoadToolBatchHeadAsync(string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
    {
        var current = await LoadOneAsync(actorName, key, actor, ct).ConfigureAwait(false);
        if (current is null || !current.PendingBatches.Any(b => b.BatchId == batchId && !b.Dead)) return null;
        return current.PendingBatches.FirstOrDefault(b => b.ContainsToolCall());
    }
    /// <summary>
    /// For a batch with an external output, returns the first earlier batch that orders outputs, including a dead output.
    /// Returns the requested live batch itself when it no longer has an output to deliver; null when it is gone or dead.
    /// </summary>
    async Task<ActorDeliveryBatch?> LoadExternalOutputBatchHeadAsync(string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
    {
        var current = await LoadOneAsync(actorName, key, actor, ct).ConfigureAwait(false);
        return current is null ? null : FindExternalOutputBatchHead(current.PendingBatches, batchId);
    }

    static ActorDeliveryBatch? FindExternalOutputBatchHead(IReadOnlyList<ActorDeliveryBatch> pending, string batchId)
    {
        var requested = pending.FirstOrDefault(b => b.BatchId == batchId && !b.Dead);
        if (requested is null || !requested.HasPendingExternalOutput()) return requested;
        foreach (var batch in pending)
        {
            if (batch.BatchId == batchId) break;
            if (batch.OrdersExternalOutput()) return batch;
        }
        return requested;
    }

    /// <summary>
    /// Holds the actor's turn against every other writer until the handle is disposed. A store with one writer
    /// process returns <see cref="NoopAsyncDisposable.Instance"/>, because the engine already serializes turns there.
    /// Return an <see cref="IActorTurn"/> when commits must go through the session that owns the lock.
    /// </summary>
    Task<IAsyncDisposable> AcquireDistributedLockAsync(string actorName, string key, CancellationToken ct = default);
    /// <summary>
    /// Locks the actor and returns the turn to commit through: the lock handle itself when it is an
    /// <see cref="IActorTurn"/>, otherwise one that calls <see cref="CommitAsync"/> while the lock is held.
    /// </summary>
    async Task<IActorTurn> OpenTurnAsync(string actorName, string key, CancellationToken ct = default)
    {
        var handle = await AcquireDistributedLockAsync(actorName, key, ct).ConfigureAwait(false);
        return handle as IActorTurn ?? new ActorTurn(this, actorName, key, handle);
    }
    /// <summary>
    /// Finds the <see cref="ActorDeliveryBatch.Recoverable"/> batches older than <paramref name="minAge"/>. This is discovery only: a result may be
    /// leased to another deliverer, and <see cref="TryClaimBatchAsync"/> decides who delivers it. Override this to
    /// avoid a full scan or to skip batches under a live lease.
    /// </summary>
    async Task<IReadOnlyList<ActorPersistedEntry>> LoadStalePendingOutboxesAsync(
        IReadOnlyDictionary<string, ActorDecl> actors, TimeSpan minAge, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        return (await LoadAllAsync(actors, ct)).Select(e => e with
        {
            PendingBatches = ActorDeliveryBatch.Recoverable(e.PendingBatches, now - minAge, now)
        }).Where(e => e.PendingBatches.Count > 0).ToArray();
    }
    Task CommitAsync(string actorName, string key, ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default);
    /// <summary>
    /// Removes a batch and any delivery lease on it, whoever holds the lease. Deliverers use
    /// <see cref="TryAcknowledgeBatchAsync"/>.
    /// </summary>
    Task AcknowledgeAsync(string actorName, string key, string batchId, CancellationToken ct = default);
    /// <summary>
    /// Removes a delivered batch, or a dead one that is given up, and its lease, only while <paramref name="owner"/> holds a live lease on it. The
    /// check and the removal must be one atomic step. Returns false without mutating when the lease expired or was
    /// claimed by another deliverer.
    /// </summary>
    Task<bool> TryAcknowledgeBatchAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default);
    /// <summary>
    /// Counts a failed attempt, and stores its error and the time of the next one. Without a next one the batch is parked
    /// as <c>dead</c>. Returns the updated batch, or <c>null</c> if it was already acknowledged. This ignores leases. Deliverers use
    /// <see cref="RecordClaimedBatchFailureAsync"/>.
    /// </summary>
    Task<ActorDeliveryBatch?> RecordBatchFailureAsync(
        string actorName, string key, string batchId, BatchFailure failure, CancellationToken ct = default);
    /// <summary>
    /// <see cref="RecordBatchFailureAsync"/> fenced by the same live lease as <see cref="TryAcknowledgeBatchAsync"/>.
    /// Returns <c>null</c> without mutating when <paramref name="owner"/> no longer holds it.
    /// </summary>
    Task<ActorDeliveryBatch?> RecordClaimedBatchFailureAsync(
        string actorName, string key, string batchId, string owner, BatchFailure failure, CancellationToken ct = default);
    /// <summary>
    /// Makes a batch due now, with a new count of attempts. False when it isn't in the state that <paramref name="dead"/>
    /// expects, or when <paramref name="owner"/> no longer holds a live lease on it. Both are checked in the same atomic step.
    /// </summary>
    /// <param name="dead">True for a dead batch, false for one that failed and is tried again by itself.</param>
    /// <param name="restartWindow">Also forget when it first failed, because someone checked that repeating it is safe.</param>
    /// <param name="deliveredThrough">
    /// Moves the cursor there first, with <see cref="ActorDeliveryBatch.Advanced"/>, because someone found that what comes
    /// before it is done. 0 leaves it where it is.
    /// </param>
    Task<bool> RequeueClaimedBatchAsync(string actorName, string key, string batchId, string owner, bool dead, bool restartWindow, int deliveredThrough, CancellationToken ct = default);
    /// <summary>
    /// Leases a pending batch to one deliverer until <paramref name="lease"/> elapses. Succeeds when the batch is
    /// unclaimed, its lease expired, or <paramref name="owner"/> already holds it (renewal). Every process that can
    /// see the store must see the lease. <see cref="BatchLeaseTable"/> is enough when only one process can.
    /// </summary>
    Task<bool> TryClaimBatchAsync(string actorName, string key, string batchId, string owner, TimeSpan lease, CancellationToken ct = default);
    /// <summary>Drops <paramref name="owner"/>'s lease so another deliverer can retry the batch immediately.</summary>
    Task ReleaseBatchClaimAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default);
    /// <summary>
    /// Lease-fenced conditional cursor write: advances <c>delivered_through</c> to at least
    /// <paramref name="deliveredThrough"/> only while <paramref name="owner"/> holds a live lease on the batch.
    /// Returns false without mutating when the lease expired or was claimed by another deliverer.
    /// </summary>
    Task<bool> TryCheckpointBatchAsync(string actorName, string key, string batchId, string owner, int deliveredThrough, CancellationToken ct = default);
    /// <summary>
    /// Backlog summary (count + oldest batch age, dead batches included) for metrics and `/healthz`. Avoid reading whole
    /// actors where the backend allows it.
    /// When <paramref name="actorPrefix"/> is non-null, only actors whose stored name starts with that prefix are counted.
    /// </summary>
    Task<OutboxBacklogStats> GetPendingOutboxStatsAsync(string? actorPrefix = null, CancellationToken ct = default);
}

/// <summary>
/// Process-local batch leases for stores that only one process mutates.
/// </summary>
public sealed class BatchLeaseTable
{
    private readonly Dictionary<(string Actor, string Key, string Batch), (string Owner, DateTimeOffset Until)> _leases = new();
    /// <summary>Batches that their holder is changing, and in how many calls. Nobody else can claim them meanwhile.</summary>
    private readonly Dictionary<(string Actor, string Key, string Batch), int> _changing = new();

    public bool TryClaim(string actorName, string key, string batchId, string owner, TimeSpan lease, DateTimeOffset now)
    {
        lock (_leases)
        {
            var id = (actorName, key, batchId);
            var isHeld = _leases.TryGetValue(id, out var held);
            if (isHeld && held.Owner != owner && held.Until > now) return false;
            if (_changing.ContainsKey(id) && !(isHeld && held.Owner == owner)) return false;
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

    /// <summary>
    /// Runs <paramref name="action"/> if the owner's lease is live, and keeps others from taking the batch until it returns.
    /// Other batches aren't blocked, because the action can have to wait for a file.
    /// </summary>
    public bool RunIfHeldBy(string actorName, string key, string batchId, string owner, DateTimeOffset now, Func<bool> action)
    {
        var id = (actorName, key, batchId);
        lock (_leases)
        {
            if (!_leases.TryGetValue(id, out var held) || held.Owner != owner || held.Until <= now) return false;
            _changing[id] = _changing.GetValueOrDefault(id) + 1;
        }
        try { return action(); }
        finally
        {
            lock (_leases)
                if (--_changing[id] == 0) _changing.Remove(id);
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
        var now = _time.GetUtcNow();
        var result = new List<ActorPersistedEntry>();
        foreach (var entry in entries)
        {
            var open = new List<ActorDeliveryBatch>();
            foreach (var batch in ActorDeliveryBatch.Recoverable(entry.PendingBatches, now - minAge, now))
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
    private sealed class StoredRecord(ActorInstanceState state, List<ActorDeliveryBatch> pendingBatches)
    {
        public ActorInstanceState State { get; set; } = state;
        public List<ActorDeliveryBatch> PendingBatches { get; } = pendingBatches;
    }

    private readonly object _gate = new();
    private readonly Dictionary<(string, string), StoredRecord> _store = new();
    private readonly Dictionary<(string Actor, string Key, string BatchId), DateTimeOffset> _pendingBatches = new();
    private readonly BatchLeaseTable _leases = new();
    public bool IsDistributed => false;
    public string Capabilities => "volatile; single-writer turns; atomic state/batch mutation; at-least-once delivery";

    public Task<IAsyncDisposable> AcquireDistributedLockAsync(string actorName, string key, CancellationToken ct = default)
        => Task.FromResult<IAsyncDisposable>(NoopAsyncDisposable.Instance);

    public Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(IReadOnlyDictionary<string, ActorDecl> actors, CancellationToken ct = default)
    {
        var result = new List<ActorPersistedEntry>();
        lock (_gate)
        {
            foreach (var ((actorName, key), rec) in _store)
            {
                if (actors.TryGetValue(actorName, out var actor))
                    result.Add(CloneEntry(actorName, key, rec, actor));
            }
        }
        return Task.FromResult<IReadOnlyList<ActorPersistedEntry>>(result);
    }

    public Task<ActorPersistedEntry?> LoadOneAsync(string actorName, string key, ActorDecl actor, CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_store.TryGetValue((actorName, key), out var rec)
                ? CloneEntry(actorName, key, rec, actor)
                : null);
        }
    }

    public Task<ActorDeliveryBatch?> LoadPendingBatchAsync(string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_store.TryGetValue((actorName, key), out var rec)) return Task.FromResult<ActorDeliveryBatch?>(null);
            for (int i = 0; i < rec.PendingBatches.Count; i++)
            {
                var b = rec.PendingBatches[i];
                if (b.BatchId == batchId && !b.Dead)
                    return Task.FromResult<ActorDeliveryBatch?>(ActorStateCodec.CloneBatch(b));
            }
            return Task.FromResult<ActorDeliveryBatch?>(null);
        }
    }

    public Task<ActorDeliveryBatch?> LoadToolBatchHeadAsync(string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_store.TryGetValue((actorName, key), out var rec)
                || !rec.PendingBatches.Any(b => b.BatchId == batchId && !b.Dead))
                return Task.FromResult<ActorDeliveryBatch?>(null);
            var head = rec.PendingBatches.FirstOrDefault(b => b.ContainsToolCall());
            return Task.FromResult(head is null ? null : ActorStateCodec.CloneBatch(head));
        }
    }

    public Task<ActorDeliveryBatch?> LoadExternalOutputBatchHeadAsync(string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var head = _store.TryGetValue((actorName, key), out var rec)
                ? IActorStateStore.FindExternalOutputBatchHead(rec.PendingBatches, batchId) : null;
            return Task.FromResult(head is null ? null : ActorStateCodec.CloneBatch(head));
        }
    }

    public Task CommitAsync(string actorName, string key, ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default)
    {
        var clonedState = ActorStateCodec.CloneState(state);
        var clonedBatch = batch is null ? null : ActorStateCodec.CloneBatch(batch);
        lock (_gate)
        {
            if (_store.TryGetValue((actorName, key), out var rec))
            {
                rec.State = clonedState;
                if (clonedBatch is not null && !rec.PendingBatches.Any(b => b.BatchId == clonedBatch.BatchId))
                    rec.PendingBatches.Add(clonedBatch);
            }
            else
            {
                var pending = clonedBatch is null ? new List<ActorDeliveryBatch>() : new List<ActorDeliveryBatch>(1) { clonedBatch };
                _store[(actorName, key)] = new StoredRecord(clonedState, pending);
            }
            if (clonedBatch is not null)
                _pendingBatches[(actorName, key, clonedBatch.BatchId)] = clonedBatch.CreatedAtUtc;
        }
        return Task.CompletedTask;
    }

    public Task AcknowledgeAsync(string actorName, string key, string batchId, CancellationToken ct = default)
    {
        Acknowledge(actorName, key, batchId);
        return Task.CompletedTask;
    }

    public Task<bool> TryAcknowledgeBatchAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        => Task.FromResult(_leases.RunIfHeldBy(actorName, key, batchId, owner, DateTimeOffset.UtcNow, () =>
        {
            Acknowledge(actorName, key, batchId);
            return true;
        }));

    private void Acknowledge(string actorName, string key, string batchId)
    {
        lock (_gate)
        {
            if (_store.TryGetValue((actorName, key), out var rec))
                rec.PendingBatches.RemoveAll(b => b.BatchId == batchId);
            _pendingBatches.Remove((actorName, key, batchId));
        }
        _leases.Release(actorName, key, batchId);
    }

    public Task<ActorDeliveryBatch?> RecordBatchFailureAsync(
        string actorName, string key, string batchId, BatchFailure failure, CancellationToken ct = default)
        => Task.FromResult(RecordFailure(actorName, key, batchId, failure));

    public Task<ActorDeliveryBatch?> RecordClaimedBatchFailureAsync(
        string actorName, string key, string batchId, string owner, BatchFailure failure, CancellationToken ct = default)
    {
        ActorDeliveryBatch? result = null;
        _leases.RunIfHeldBy(actorName, key, batchId, owner, DateTimeOffset.UtcNow, () =>
        {
            result = RecordFailure(actorName, key, batchId, failure);
            return result is not null;
        });
        return Task.FromResult(result);
    }

    private ActorDeliveryBatch? RecordFailure(string actorName, string key, string batchId, BatchFailure failure)
    {
        ActorDeliveryBatch? updated = null;
        lock (_gate)
        {
            if (_store.TryGetValue((actorName, key), out var rec))
            {
                for (int i = 0; i < rec.PendingBatches.Count; i++)
                {
                    var b = rec.PendingBatches[i];
                    if (b.BatchId == batchId)
                    {
                        updated = b.Failed(failure);
                        rec.PendingBatches[i] = updated;
                        break;
                    }
                }
            }
        }
        if (updated?.Dead == true) _leases.Release(actorName, key, batchId);
        return updated is null ? null : ActorStateCodec.CloneBatch(updated);
    }

    public Task<bool> RequeueClaimedBatchAsync(string actorName, string key, string batchId, string owner, bool dead, bool restartWindow, int deliveredThrough, CancellationToken ct = default)
        => Task.FromResult(_leases.RunIfHeldBy(actorName, key, batchId, owner, DateTimeOffset.UtcNow, () =>
        {
            bool requeued = false;
            lock (_gate)
            {
                if (_store.TryGetValue((actorName, key), out var rec))
                {
                    for (int i = 0; i < rec.PendingBatches.Count; i++)
                    {
                        var b = rec.PendingBatches[i];
                        if (b.BatchId == batchId && b.IsFailed(dead))
                        {
                            rec.PendingBatches[i] = b.Advanced(deliveredThrough).Requeued(restartWindow);
                            requeued = true;
                            break;
                        }
                    }
                }
            }
            return requeued;
        }));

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
                if (!_store.TryGetValue((actorName, key), out var rec)) return false;
                for (int i = 0; i < rec.PendingBatches.Count; i++)
                {
                    var b = rec.PendingBatches[i];
                    if (b.BatchId == batchId)
                    {
                        rec.PendingBatches[i] = b.Advanced(deliveredThrough);
                        return true;
                    }
                }
                return false;
            }
        }));
    }

    private static ActorPersistedEntry CloneEntry(string actorName, string key, StoredRecord rec, ActorDecl actor)
    {
        var cloned = ActorStateCodec.CloneState(rec.State);
        var typed = OrgValueTypes.CoerceFields(cloned.Fields, actor.StateFields);
        foreach (var (name, value) in typed) cloned.Fields[name] = value;
        var batches = rec.PendingBatches.Count == 0
            ? Array.Empty<ActorDeliveryBatch>()
            : rec.PendingBatches.Select(ActorStateCodec.CloneBatch).ToArray();
        return new ActorPersistedEntry(actorName, key, cloned, batches);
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
    // Share mutation locks across store instances without retaining every path ever written.
    private static readonly object[] Gates = Enumerable.Range(0, 4096).Select(_ => new object()).ToArray();
    private static object Gate(string path) => Gates[(uint)StringComparer.Ordinal.GetHashCode(path) % Gates.Length];

    private static ActorPersistedEntry? ReadEntry(string path, Func<string, ActorPersistedEntry?> decode)
    {
        var json = AtomicFileIO.ReadAllText(path);
        try { return decode(json); }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException
            or KeyNotFoundException or ArgumentException or OverflowException)
        {
            throw new InvalidDataException($"Invalid actor state in '{path}': {ex.Message}", ex);
        }
    }
    private static readonly ConcurrentDictionary<string, BatchLeaseTable> Leases = new(StringComparer.Ordinal);
    private BatchLeaseTable LeaseTable => Leases.GetOrAdd(_rootDir, _ => new());
    public bool IsDistributed => false;
    public string Capabilities => "durable atomic file replacement; same-process mutation gates; single-writer turns; at-least-once delivery";
    /// <summary>Maximum committed actor payloads cached per engine. The key index remains available for queries and upgrades.</summary>
    public int CachedActorLimit { get; init; } = 2048;

    public JsonDirActorStateStore(string rootDir)
    {
        _rootDir = Path.GetFullPath(rootDir);
        Directory.CreateDirectory(_rootDir);
    }
    public Task<IAsyncDisposable> AcquireDistributedLockAsync(string actorName, string key, CancellationToken ct = default)
        => Task.FromResult<IAsyncDisposable>(NoopAsyncDisposable.Instance);
    public Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(IReadOnlyDictionary<string, ActorDecl> actors, CancellationToken ct = default)
    {
        var entries = new List<ActorPersistedEntry>();
        foreach (var file in Directory.EnumerateFiles(_rootDir, "*.actor.json", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            lock (Gate(file))
            {
                if (ReadEntry(file, json => ActorStateCodec.DeserializeEntry(json, actors)) is { } entry) entries.Add(entry);
            }
        }
        return Task.FromResult<IReadOnlyList<ActorPersistedEntry>>(entries);
    }
    public Task<ActorPersistedEntry?> LoadOneAsync(string actorName, string key, ActorDecl actor, CancellationToken ct = default)
    {
        var path = FilePath(actorName, key);
        lock (Gate(path))
            return Task.FromResult(File.Exists(path) ? ReadEntry(path, json => ActorStateCodec.DeserializeEntry(json, actor)) : null);
    }
    public Task CommitAsync(string actorName, string key, ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default)
    {
        var path = FilePath(actorName, key);
        lock (Gate(path))
        {
            var raw = File.Exists(path) ? AtomicFileIO.ReadAllText(path) : null;
            AtomicFileIO.WriteAllText(path, ActorStateCodec.Merge(raw, actorName, key, state, batch));
        }
        return Task.CompletedTask;
    }
    public Task AcknowledgeAsync(string actorName, string key, string batchId, CancellationToken ct = default)
    {
        Acknowledge(actorName, key, batchId);
        return Task.CompletedTask;
    }

    public Task<bool> TryAcknowledgeBatchAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        => Task.FromResult(LeaseTable.RunIfHeldBy(actorName, key, batchId, owner, DateTimeOffset.UtcNow, () =>
        {
            Acknowledge(actorName, key, batchId);
            return true;
        }));

    private void Acknowledge(string actorName, string key, string batchId)
    {
        var path = FilePath(actorName, key);
        lock (Gate(path))
            if (File.Exists(path)) AtomicFileIO.WriteAllText(path, ActorStateCodec.RemoveBatch(AtomicFileIO.ReadAllText(path), batchId));
        LeaseTable.Release(actorName, key, batchId);
    }
    public Task<ActorDeliveryBatch?> RecordBatchFailureAsync(
        string actorName, string key, string batchId, BatchFailure failure, CancellationToken ct = default)
        => Task.FromResult(RecordFailure(actorName, key, batchId, failure));

    public Task<ActorDeliveryBatch?> RecordClaimedBatchFailureAsync(
        string actorName, string key, string batchId, string owner, BatchFailure failure, CancellationToken ct = default)
    {
        ActorDeliveryBatch? result = null;
        LeaseTable.RunIfHeldBy(actorName, key, batchId, owner, DateTimeOffset.UtcNow, () =>
        {
            result = RecordFailure(actorName, key, batchId, failure);
            return result is not null;
        });
        return Task.FromResult(result);
    }

    private ActorDeliveryBatch? RecordFailure(string actorName, string key, string batchId, BatchFailure failure)
    {
        ActorDeliveryBatch? updated = null;
        var path = FilePath(actorName, key);
        lock (Gate(path))
        {
            if (File.Exists(path))
            {
                var next = ActorStateCodec.RecordBatchFailure(AtomicFileIO.ReadAllText(path), batchId, failure, out updated);
                if (updated is not null) AtomicFileIO.WriteAllText(path, next);
            }
        }
        if (updated?.Dead == true) LeaseTable.Release(actorName, key, batchId);
        return updated;
    }
    public Task<bool> RequeueClaimedBatchAsync(string actorName, string key, string batchId, string owner, bool dead, bool restartWindow, int deliveredThrough, CancellationToken ct = default)
        => Task.FromResult(LeaseTable.RunIfHeldBy(actorName, key, batchId, owner, DateTimeOffset.UtcNow, () =>
        {
            bool requeued = false;
            var path = FilePath(actorName, key);
            lock (Gate(path))
            {
                if (File.Exists(path))
                {
                    var next = ActorStateCodec.RequeueBatch(AtomicFileIO.ReadAllText(path), batchId, dead, restartWindow, deliveredThrough, out requeued);
                    if (requeued) AtomicFileIO.WriteAllText(path, next);
                }
            }
            return requeued;
        }));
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
            lock (Gate(path))
            {
                if (!File.Exists(path)) return false;
                var updated = ActorStateCodec.AdvanceBatchCursor(AtomicFileIO.ReadAllText(path), batchId, deliveredThrough);
                if (updated is null) return false;
                AtomicFileIO.WriteAllText(path, updated);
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
            lock (Gate(file)) raw = AtomicFileIO.ReadAllText(file);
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
    private static string BatchId(string orgName, string actor, string key, string inputId)
        => "batch_" + Digest("autoorg.batch.v1", orgName, actor, key, inputId);

    private static string EffectDigest(string batchId, int index)
        => Digest("autoorg.effect.v1", batchId, index.ToString(CultureInfo.InvariantCulture));

    public static string EmitEnvelopeId(string orgName, string actor, string key, string inputId, int index)
        => "emit_" + EffectDigest(BatchId(orgName, actor, key, inputId), index);

    public static ActorDeliveryBatch Materialize(string orgName, ActorDecl actor, string key, OrgEnvelope input,
        string lawSha256, IReadOnlyList<string> memoryGroups, ActorInstanceState state,
        IReadOnlyList<OutboxEffect> effects, IReadOnlyList<OrgEnvelope> replays, int hopCount = 0)
    {
        var id = BatchId(orgName, actor.Name, key, input.EnvelopeId);
        var rootId = input.RootEnvelopeId;
        var materialized = new ActorDeliveryEffect[effects.Count];
        for (int index = 0; index < effects.Count; index++)
        {
            var effect = effects[index];
            var digest = EffectDigest(id, index);
            OrgEnvelope? envelope = null;
            OutboxEffect clonedEffect = effect;
            switch (effect)
            {
                case EmitMessageOutbox emit:
                    clonedEffect = new EmitMessageOutbox(emit.Target, emit.MsgType, CloneDict(emit.Payload));
                    envelope = new OrgEnvelope("emit_" + digest, input.CorrelationId, actor.Name, emit.Target, emit.MsgType, CloneDict(emit.Payload), rootId);
                    break;
                case InvokeIrreversibleToolOutbox tool:
                    clonedEffect = new InvokeIrreversibleToolOutbox(tool.IdempotencyKey, tool.ToolName, tool.OpName, CloneDict(tool.NamedArgs));
                    break;
                case RoleTaskOutbox rt:
                    clonedEffect = new RoleTaskOutbox(rt.RoleName, rt.TaskName, CloneDict(rt.ContextArgs), rt.BoundHash);
                    envelope = new OrgEnvelope("rt_" + digest, input.CorrelationId, rt.RoleName, actor.Name,
                        rt.TaskName, new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            [actor.KeyBy?.Name ?? "task_id"] = key, ["role"] = rt.RoleName, ["hash"] = rt.BoundHash
                        }, rootId);
                    break;
            }
            materialized[index] = new ActorDeliveryEffect("effect_" + digest, clonedEffect, envelope);
        }
        var clonedReplays = replays.Count == 0 ? [] : new OrgEnvelope[replays.Count];
        for (int i = 0; i < replays.Count; i++)
            clonedReplays[i] = CloneEnvelope(replays[i]);

        return new ActorDeliveryBatch(
            id,
            input.EnvelopeId,
            input.CorrelationId,
            DateTimeOffset.UtcNow,
            lawSha256,
            memoryGroups.Count == 0 ? [] : memoryGroups.ToArray(),
            CloneDict(state.SnapshotForSerialization()),
            materialized,
            clonedReplays,
            DeliveredThrough: 0,
            HopCount: hopCount);
    }

    internal static ActorInstanceState CloneState(ActorInstanceState state)
    {
        var fieldsCopy = new Dictionary<string, object?>(state.Fields.Count, StringComparer.Ordinal);
        foreach (var (k, v) in state.Fields)
            fieldsCopy[k] = v is HashSet<string> hs ? new HashSet<string>(hs, StringComparer.Ordinal) : CloneValue(v);

        var stashedCopy = new List<OrgEnvelope>(state.StashedEnvelopes.Count);
        for (int i = 0; i < state.StashedEnvelopes.Count; i++)
            stashedCopy.Add(CloneEnvelope(state.StashedEnvelopes[i]));

        return new ActorInstanceState(
            fieldsCopy,
            new HashSet<string>(state.ProcessedEnvelopeIds, StringComparer.Ordinal),
            stashedCopy,
            state.EffectLedger.Count == 0 ? null : new HashSet<string>(state.EffectLedger, StringComparer.Ordinal))
            { ActorVersion = state.ActorVersion };
    }

    internal static ActorDeliveryBatch CloneBatch(ActorDeliveryBatch batch)
    {
        var effects = new ActorDeliveryEffect[batch.Effects.Count];
        for (int i = 0; i < batch.Effects.Count; i++)
        {
            var delivery = batch.Effects[i];
            OutboxEffect clonedEffect = delivery.Effect switch
            {
                EmitMessageOutbox emit => new EmitMessageOutbox(emit.Target, emit.MsgType, CloneDict(emit.Payload)),
                InvokeIrreversibleToolOutbox tool => new InvokeIrreversibleToolOutbox(tool.IdempotencyKey, tool.ToolName, tool.OpName, CloneDict(tool.NamedArgs)),
                RoleTaskOutbox rt => new RoleTaskOutbox(rt.RoleName, rt.TaskName, CloneDict(rt.ContextArgs), rt.BoundHash),
                var other => other
            };
            var clonedEnv = delivery.Envelope is null ? null : CloneEnvelope(delivery.Envelope);
            effects[i] = new ActorDeliveryEffect(delivery.EffectId, clonedEffect, clonedEnv);
        }

        var replays = batch.ReplayEnvelopes.Count == 0 ? [] : new OrgEnvelope[batch.ReplayEnvelopes.Count];
        for (int i = 0; i < batch.ReplayEnvelopes.Count; i++)
            replays[i] = CloneEnvelope(batch.ReplayEnvelopes[i]);

        return batch with
        {
            MemoryGroups = batch.MemoryGroups.Count == 0 ? [] : batch.MemoryGroups.ToArray(),
            ApprovalFields = CloneDict(batch.ApprovalFields),
            Effects = effects,
            ReplayEnvelopes = replays
        };
    }

    private static OrgEnvelope CloneEnvelope(OrgEnvelope e)
        => e with { Payload = CloneDict(e.Payload) };

    private static Dictionary<string, object?> CloneDict(IReadOnlyDictionary<string, object?> src)
    {
        var dst = new Dictionary<string, object?>(src.Count, StringComparer.Ordinal);
        foreach (var (k, v) in src)
            dst[k] = CloneValue(v);
        return dst;
    }

    private static Dictionary<string, object?> CloneNonGenericDict(System.Collections.IDictionary src)
    {
        var dst = new Dictionary<string, object?>(src.Count, StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in src)
            dst[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? ""] = CloneValue(entry.Value);
        return dst;
    }

    private static object? CloneValue(object? v) => v switch
    {
        null or string or bool or int or long or decimal
            or byte or sbyte or short or ushort or uint or ulong or char
            or Guid or DateTime or DateTimeOffset or TimeSpan => v,
        double d => RequireFinite(d),
        float f => RequireFinite(f),
        JsonElement je => OrgValueTypes.FromJson(je),
        JsonNode node => CloneJsonNode(node),
        HashSet<string> hs => hs.Order(StringComparer.Ordinal).ToArray(),
        HashSet<object?> items => new HashSet<object?>(items.Select(CloneValue), items.Comparer),
        string[] sa => (string[])sa.Clone(),
        object?[] arr => CloneArray(arr),
        IReadOnlyDictionary<string, object?> map => CloneDict(map),
        System.Collections.IDictionary dict => CloneNonGenericDict(dict),
        IList<object?> list => CloneList(list),
        Array arr => CloneTypedArray(arr),
        System.Collections.IEnumerable seq when !IsReadOnlyDictionaryType(seq.GetType()) => CloneEnumerable(seq),
        _ => v.GetType().IsValueType ? v : OrgValueTypes.FromJson(JsonSerializer.SerializeToElement(v, v.GetType()))
    };

    private static double RequireFinite(double d) =>
        double.IsFinite(d) ? d : throw new ArgumentException($"Non-finite double value '{d}' cannot be persisted as JSON.");

    private static float RequireFinite(float f) =>
        float.IsFinite(f) ? f : throw new ArgumentException($"Non-finite float value '{f}' cannot be persisted as JSON.");

    private static JsonNode CloneJsonNode(JsonNode node)
    {
        ValidateJsonNodeFinite(node);
        return node.DeepClone();
    }

    private static void ValidateJsonNodeFinite(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var kv in obj) ValidateJsonNodeFinite(kv.Value);
                break;
            case JsonArray arr:
                foreach (var item in arr) ValidateJsonNodeFinite(item);
                break;
            case JsonValue val:
                if (val.TryGetValue<double>(out var d)) RequireFinite(d);
                else if (val.TryGetValue<float>(out var f)) RequireFinite(f);
                break;
        }
    }

    private static object CloneTypedArray(Array arr)
    {
        if (arr is double[] da)
        {
            for (int i = 0; i < da.Length; i++) RequireFinite(da[i]);
            return (double[])da.Clone();
        }
        if (arr is float[] fa)
        {
            for (int i = 0; i < fa.Length; i++) RequireFinite(fa[i]);
            return (float[])fa.Clone();
        }
        var elemType = arr.GetType().GetElementType();
        if (elemType is not null && (elemType.IsPrimitive || elemType.IsEnum || elemType == typeof(decimal)))
            return (Array)arr.Clone();
        var dst = new List<object?>(arr.Length);
        foreach (var item in arr) dst.Add(CloneValue(item));
        return dst;
    }

    private static List<object?> CloneEnumerable(System.Collections.IEnumerable seq)
    {
        var dst = new List<object?>();
        foreach (var item in seq) dst.Add(CloneValue(item));
        return dst;
    }

    private static bool IsReadOnlyDictionaryType(Type t)
    {
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>))
            return true;
        foreach (var iface in t.GetInterfaces())
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>))
                return true;
        return false;
    }

    private static List<object?> CloneList(IList<object?> src)
    {
        var dst = new List<object?>(src.Count);
        for (int i = 0; i < src.Count; i++) dst.Add(CloneValue(src[i]));
        return dst;
    }

    private static object?[] CloneArray(object?[] src)
    {
        var dst = new object?[src.Length];
        for (int i = 0; i < src.Length; i++) dst[i] = CloneValue(src[i]);
        return dst;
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
            return b.Advanced(deliveredThrough);
        }).ToArray();
        return found ? SerializeEntry(entry with { PendingBatches = updated }) : null;
    }
    public static string RecordBatchFailure(
        string current, string batchId, BatchFailure failure, out ActorDeliveryBatch? updated)
    {
        var entry = DeserializeEntry(current);
        updated = null;
        var next = new ActorDeliveryBatch[entry.PendingBatches.Count];
        for (int i = 0; i < entry.PendingBatches.Count; i++)
        {
            var b = entry.PendingBatches[i];
            if (b.BatchId == batchId)
            {
                b = b.Failed(failure);
                updated = b;
            }
            next[i] = b;
        }
        return updated is null ? current : SerializeEntry(entry with { PendingBatches = next });
    }
    public static string RequeueBatch(string current, string batchId, bool dead, bool restartWindow, int deliveredThrough, out bool requeued)
    {
        var entry = DeserializeEntry(current);
        requeued = false;
        var next = new ActorDeliveryBatch[entry.PendingBatches.Count];
        for (int i = 0; i < entry.PendingBatches.Count; i++)
        {
            var b = entry.PendingBatches[i];
            if (b.BatchId == batchId && b.IsFailed(dead))
            {
                b = b.Advanced(deliveredThrough).Requeued(restartWindow);
                requeued = true;
            }
            next[i] = b;
        }
        return requeued ? SerializeEntry(entry with { PendingBatches = next }) : current;
    }
    public static string SerializeEntry(ActorPersistedEntry entry)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("schema_version", 1);
            w.WriteString("actor_name", entry.ActorName);
            w.WriteString("key", entry.Key);

            w.WriteStartObject("state");
            if (entry.State.ActorVersion is { } version) w.WriteString("actor_version", version);
            w.WriteStartObject("fields");
            List<string>? setFields = null;
            foreach (var (k, v) in entry.State.Fields)
            {
                w.WritePropertyName(k);
                if (v is HashSet<string> or HashSet<object?>)
                {
                    setFields ??= [];
                    setFields.Add(k);
                    if (v is HashSet<string> set) WriteSortedStrings(w, set);
                    else WriteJsonValue(w, OrgValueTypes.OrderedMembers((HashSet<object?>)v));
                }
                else
                {
                    WriteJsonValue(w, v);
                }
            }
            w.WriteEndObject();

            w.WriteStartArray("set_fields");
            if (setFields is not null)
            {
                setFields.Sort(StringComparer.Ordinal);
                for (int i = 0; i < setFields.Count; i++) w.WriteStringValue(setFields[i]);
            }
            w.WriteEndArray();

            w.WritePropertyName("processed_ids");
            WriteSortedStrings(w, entry.State.ProcessedEnvelopeIds);

            w.WriteStartArray("stashed_envelopes");
            for (int i = 0; i < entry.State.StashedEnvelopes.Count; i++)
                WriteEnvelope(w, entry.State.StashedEnvelopes[i]);
            w.WriteEndArray();

            if (entry.State.EffectLedger.Count > 0)
            {
                w.WritePropertyName("effect_ledger");
                WriteSortedStrings(w, entry.State.EffectLedger);
            }
            w.WriteEndObject();

            w.WriteStartArray("pending_batches");
            for (int i = 0; i < entry.PendingBatches.Count; i++)
                WriteBatch(w, entry.PendingBatches[i]);
            w.WriteEndArray();

            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteSortedStrings(Utf8JsonWriter w, HashSet<string> set)
    {
        w.WriteStartArray();
        if (set.Count > 0)
        {
            var arr = new string[set.Count];
            set.CopyTo(arr);
            if (arr.Length > 1) Array.Sort(arr, StringComparer.Ordinal);
            for (int i = 0; i < arr.Length; i++) w.WriteStringValue(arr[i]);
        }
        w.WriteEndArray();
    }

    private static string Utc(DateTimeOffset time) => time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static void WriteBatch(Utf8JsonWriter w, ActorDeliveryBatch b)
    {
        w.WriteStartObject();
        w.WriteString("batch_id", b.BatchId);
        w.WriteString("input_envelope_id", b.InputEnvelopeId);
        w.WriteString("correlation_id", b.CorrelationId);
        w.WriteString("created_at_utc", Utc(b.CreatedAtUtc));
        w.WriteString("law_sha256", b.LawSha256);

        w.WriteStartArray("memory_groups");
        for (int i = 0; i < b.MemoryGroups.Count; i++) w.WriteStringValue(b.MemoryGroups[i]);
        w.WriteEndArray();

        w.WritePropertyName("approval_fields");
        WriteDict(w, b.ApprovalFields);

        w.WriteStartArray("effects");
        for (int i = 0; i < b.Effects.Count; i++) WriteEffect(w, b.Effects[i]);
        w.WriteEndArray();

        w.WriteStartArray("replay_envelopes");
        for (int i = 0; i < b.ReplayEnvelopes.Count; i++) WriteEnvelope(w, b.ReplayEnvelopes[i]);
        w.WriteEndArray();

        if (b.Attempts > 0) w.WriteNumber("attempts", b.Attempts);
        if (b.LastError is not null) w.WriteString("last_error", b.LastError);
        if (b.Dead) w.WriteBoolean("dead", true);
        if (b.DeliveredThrough > 0) w.WriteNumber("delivered_through", b.DeliveredThrough);
        if (b.HopCount > 0) w.WriteNumber("hop_count", b.HopCount);
        if (b.LimitedAttempts > 0) w.WriteNumber("limited_attempts", b.LimitedAttempts);
        if (b.FailedEffect > b.DeliveredThrough) w.WriteNumber("failed_effect", b.FailedEffect);
        if (b.NeverSent) w.WriteBoolean("never_sent", true);
        if (b.FirstFailedAtUtc is { } first) w.WriteString("first_failed_at_utc", Utc(first));
        if (b.NextAttemptAtUtc is { } nextAttempt) w.WriteString("next_attempt_at_utc", Utc(nextAttempt));
        w.WriteEndObject();
    }

    private static void WriteEnvelope(Utf8JsonWriter w, OrgEnvelope e)
    {
        w.WriteStartObject();
        w.WriteString("envelope_id", e.EnvelopeId);
        w.WriteString("correlation_id", e.CorrelationId);
        w.WriteString("sender", e.Sender);
        w.WriteString("target", e.Target);
        w.WriteString("msg_type", e.MsgType);
        w.WritePropertyName("payload");
        WriteDict(w, e.Payload);
        if (e.RootEnvelopeId is not null) w.WriteString("root_envelope_id", e.RootEnvelopeId);
        w.WriteEndObject();
    }

    private static void WriteEffect(Utf8JsonWriter w, ActorDeliveryEffect delivery)
    {
        w.WriteStartObject();
        w.WriteString("effect_id", delivery.EffectId);
        switch (delivery.Effect)
        {
            case InvokeIrreversibleToolOutbox tool:
                w.WriteString("kind", "invoke_tool");
                w.WriteString("idempotency_key", tool.IdempotencyKey);
                w.WriteString("tool_name", tool.ToolName);
                w.WriteString("op_name", tool.OpName);
                w.WritePropertyName("args");
                WriteDict(w, tool.NamedArgs);
                break;
            case EmitMessageOutbox:
                w.WriteString("kind", "emit");
                w.WritePropertyName("envelope");
                WriteEnvelope(w, delivery.Envelope ?? throw new JsonException("Missing emit envelope."));
                break;
            case RoleTaskOutbox rt:
                w.WriteString("kind", "assign_role_task");
                w.WriteString("role_name", rt.RoleName);
                w.WriteString("task_name", rt.TaskName);
                w.WriteString("bound_hash", rt.BoundHash);
                w.WritePropertyName("context_args");
                WriteDict(w, rt.ContextArgs);
                w.WritePropertyName("response_envelope");
                WriteEnvelope(w, delivery.Envelope ?? throw new JsonException("Missing role_task envelope."));
                break;
            case EscalateOutbox escalate:
                w.WriteString("kind", "escalate");
                w.WriteString("role_name", escalate.RoleName);
                w.WriteString("reason", escalate.Reason);
                break;
            case AppendMemoryOutbox memory:
                w.WriteString("kind", "append_memory");
                w.WriteString("memory_name", memory.MemoryName);
                w.WriteString("entry", memory.Entry);
                break;
            case CurateMemoryOutbox memory:
                w.WriteString("kind", "curate_memory");
                w.WriteString("memory_name", memory.MemoryName);
                w.WriteString("entry", memory.Entry);
                break;
            case ScheduleTimerOutbox timer:
                w.WriteString("kind", "schedule_timer");
                w.WriteString("timer_name", timer.TimerName);
                w.WriteString("after_duration", timer.AfterDuration);
                if (timer.EveryDuration is not null) w.WriteString("every_duration", timer.EveryDuration);
                else w.WriteNull("every_duration");
                break;
            case CancelTimerOutbox timer:
                w.WriteString("kind", "cancel_timer");
                w.WriteString("timer_name", timer.TimerName);
                break;
            case ScheduleReminderOutbox reminder:
                w.WriteString("kind", "schedule_reminder");
                w.WriteString("reminder_name", reminder.ReminderName);
                w.WriteString("after_duration", reminder.AfterDuration);
                if (reminder.EveryDuration is not null) w.WriteString("every_duration", reminder.EveryDuration);
                else w.WriteNull("every_duration");
                break;
            case CancelReminderOutbox reminder:
                w.WriteString("kind", "cancel_reminder");
                w.WriteString("reminder_name", reminder.ReminderName);
                break;
            default:
                throw new JsonException("Unknown actor effect.");
        }
        w.WriteEndObject();
    }

    private static void WriteDict(Utf8JsonWriter w, IReadOnlyDictionary<string, object?> dict)
    {
        w.WriteStartObject();
        foreach (var (k, v) in dict)
        {
            w.WritePropertyName(k);
            WriteJsonValue(w, v);
        }
        w.WriteEndObject();
    }

    private static void WriteJsonValue(Utf8JsonWriter w, object? v)
    {
        switch (v)
        {
            case null: w.WriteNullValue(); break;
            case string s: w.WriteStringValue(s); break;
            case bool b: w.WriteBooleanValue(b); break;
            case int i: w.WriteNumberValue(i); break;
            case long l: w.WriteNumberValue(l); break;
            case double d: w.WriteNumberValue(d); break;
            case float f: w.WriteNumberValue(f); break;
            case decimal m: w.WriteNumberValue(m); break;
            case JsonElement je: je.WriteTo(w); break;
            case JsonNode node: node.WriteTo(w); break;
            case IReadOnlyDictionary<string, object?> map: WriteDict(w, map); break;
            case System.Collections.IDictionary dict:
                w.WriteStartObject();
                foreach (System.Collections.DictionaryEntry entry in dict)
                {
                    w.WritePropertyName(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "");
                    WriteJsonValue(w, entry.Value);
                }
                w.WriteEndObject();
                break;
            case string[] sa:
                w.WriteStartArray();
                for (int i = 0; i < sa.Length; i++) w.WriteStringValue(sa[i]);
                w.WriteEndArray();
                break;
            case System.Collections.IEnumerable seq when !IsReadOnlyDictionaryType(seq.GetType()):
                w.WriteStartArray();
                foreach (var item in seq) WriteJsonValue(w, item);
                w.WriteEndArray();
                break;
            default:
                JsonSerializer.Serialize(w, v, v.GetType());
                break;
        }
    }

    public static ActorDeliveryBatch DeserializeBatch(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return ParseBatch(doc.RootElement);
    }

    // Check only structural records. Application fields, payloads and arguments retain their own casing.
    private static void CheckActorKeys(JsonElement record)
    {
        foreach (var key in record.EnumerateObject())
            if (key.NameEquals("processed_envelope_ids") || key.Name.AsSpan().IndexOfAnyInRange('A', 'Z') >= 0)
                throw new JsonException($"Unsupported actor key '{key.Name}'. Use snake_case and state.processed_ids.");
    }

    private static ActorDeliveryBatch ParseBatch(JsonElement b)
    {
        CheckActorKeys(b);
        return new(
            S(b, "batch_id"), S(b, "input_envelope_id"), S(b, "correlation_id"),
            DateTimeOffset.Parse(S(b, "created_at_utc"), CultureInfo.InvariantCulture), S(b, "law_sha256"),
            b.GetProperty("memory_groups").EnumerateArray().Select(s => s.GetString()!).ToArray(),
            Map(b.GetProperty("approval_fields")), b.GetProperty("effects").EnumerateArray().Select(Effect).ToArray(),
            b.GetProperty("replay_envelopes").EnumerateArray().Select(Envelope).ToArray(),
            OptionalNonNegativeInt(b, "attempts"), OptionalNullableString(b, "last_error"), OptionalBool(b, "dead"),
            OptionalNonNegativeInt(b, "delivered_through"), OptionalNonNegativeInt(b, "hop_count"))
        {
            LimitedAttempts = OptionalNonNegativeInt(b, "limited_attempts"),
            FailedEffect = OptionalNonNegativeInt(b, "failed_effect"),
            NeverSent = b.TryGetProperty("never_sent", out var neverSent) && neverSent.ValueKind == JsonValueKind.True,
            FirstFailedAtUtc = OptionalTime(b, "first_failed_at_utc"),
            NextAttemptAtUtc = OptionalTime(b, "next_attempt_at_utc")
        };
    }

    public static ActorPersistedEntry DeserializeEntry(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        CheckActorKeys(root);
        if (root.GetProperty("schema_version").GetInt32() != 1) throw new JsonException("Unsupported actor schema version.");
        var state = root.GetProperty("state");
        CheckActorKeys(state);
        var fields = Map(state.GetProperty("fields"));
        foreach (var setField in state.GetProperty("set_fields").EnumerateArray())
        {
            var name = setField.GetString()!;
            var members = state.GetProperty("fields").GetProperty(name).EnumerateArray().Select(OrgValueTypes.FromJson).ToList();
            fields[name] = members.All(x => x is null or string)
                ? members.Cast<string?>().ToHashSet(StringComparer.Ordinal)
                : members.ToHashSet();
        }
        return new(S(root, "actor_name"), S(root, "key"),
            new(fields, state.GetProperty("processed_ids").EnumerateArray().Select(s => s.GetString()!).ToHashSet(StringComparer.Ordinal),
                state.GetProperty("stashed_envelopes").EnumerateArray().Select(Envelope).ToList(),
                state.TryGetProperty("effect_ledger", out var ledger)
                    ? ledger.EnumerateArray().Select(s => s.GetString() ?? throw new JsonException("Invalid effect ledger entry.")).ToHashSet(StringComparer.Ordinal)
                    : null) { ActorVersion = state.TryGetProperty("actor_version", out var version) ? version.GetString() : null },
            root.GetProperty("pending_batches").EnumerateArray().Select(ParseBatch).ToArray());
    }
    public static ActorPersistedEntry? DeserializeEntry(string json, IReadOnlyDictionary<string, ActorDecl> actors)
    {
        var entry = DeserializeEntry(json);
        return actors.TryGetValue(entry.ActorName, out var actor) ? WithDeclaredStateTypes(entry, actor) : null;
    }
    /// <summary>Decodes an entry and restores its state fields to the types <paramref name="actor"/> declares.</summary>
    public static ActorPersistedEntry DeserializeEntry(string json, ActorDecl actor) => WithDeclaredStateTypes(DeserializeEntry(json), actor);
    public static ActorPersistedEntry WithDeclaredStateTypes(ActorPersistedEntry entry, ActorDecl actor)
    {
        var typed = OrgValueTypes.CoerceFields(entry.State.Fields, actor.StateFields);
        foreach (var (name, value) in typed) entry.State.Fields[name] = value;
        return entry;
    }
    private static ActorDeliveryEffect Effect(JsonElement e)
    {
        CheckActorKeys(e);
        OrgEnvelope? envelope = null;
        var kind = S(e, "kind");
        OutboxEffect effect = kind switch
        {
            "invoke_tool" => new InvokeIrreversibleToolOutbox(S(e, "idempotency_key"), S(e, "tool_name"), S(e, "op_name"), Map(e.GetProperty("args"))),
            "emit" => Emit(envelope = Envelope(e.GetProperty("envelope"))),
            "assign_role_task" => RoleTask(e, envelope = Envelope(e.GetProperty("response_envelope"))),
            "escalate" => new EscalateOutbox(S(e, "role_name"), S(e, "reason")),
            "append_memory" => new AppendMemoryOutbox(S(e, "memory_name"), S(e, "entry")),
            "curate_memory" => new CurateMemoryOutbox(S(e, "memory_name"), S(e, "entry")),
            "schedule_timer" => new ScheduleTimerOutbox(S(e, "timer_name"), S(e, "after_duration"), OptionalString(e, "every_duration")),
            "cancel_timer" => new CancelTimerOutbox(S(e, "timer_name")),
            "schedule_reminder" => new ScheduleReminderOutbox(S(e, "reminder_name"), S(e, "after_duration"), OptionalString(e, "every_duration")),
            "cancel_reminder" => new CancelReminderOutbox(S(e, "reminder_name")),
            _ => throw new JsonException($"Unknown actor effect kind '{kind}'.")
        };
        return new(S(e, "effect_id"), effect, envelope);
    }
    private static OutboxEffect Emit(OrgEnvelope e) => new EmitMessageOutbox(e.Target, e.MsgType, new(e.Payload, StringComparer.Ordinal));
    private static OutboxEffect RoleTask(JsonElement e, OrgEnvelope _) => new RoleTaskOutbox(
        S(e, "role_name"), S(e, "task_name"), Map(e.GetProperty("context_args")), S(e, "bound_hash"));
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
    private static DateTimeOffset? OptionalTime(JsonElement e, string name)
        => OptionalNullableString(e, name) is { } text ? DateTimeOffset.Parse(text, CultureInfo.InvariantCulture) : null;
    private static bool OptionalBool(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var prop)) return false;
        if (prop.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new JsonException($"Batch {name} must be a boolean.");
        return prop.GetBoolean();
    }
    private static OrgEnvelope Envelope(JsonElement e)
    {
        CheckActorKeys(e);
        return new(S(e, "envelope_id"), S(e, "correlation_id"), S(e, "sender"), S(e, "target"), S(e, "msg_type"), Map(e.GetProperty("payload")),
            e.TryGetProperty("root_envelope_id", out var r) && r.ValueKind != JsonValueKind.Null ? S(e, "root_envelope_id") : null);
    }
    private static Dictionary<string, object?> Map(JsonElement e)
        => e.EnumerateObject().ToDictionary(p => p.Name, p => Value(p.Value), StringComparer.Ordinal);
    private static object? Value(JsonElement e) => OrgValueTypes.FromJson(e);
}

public static class ActorStateStoreFactory
{
    private static readonly ConcurrentDictionary<string, Func<ActorStoreBindingEntry, string?, IActorStateStore>> Registry = new(StringComparer.OrdinalIgnoreCase);
    public static void Register(string backendName, Func<ActorStoreBindingEntry, string?, IActorStateStore> factory) => Registry[backendName] = factory;
    public static IActorStateStore Create(ActorStoreBindingEntry? binding, string? baseDirectory)
        => Create(binding, baseDirectory, null);

    public static IActorStateStore Create(ActorStoreBindingEntry? binding, string? baseDirectory, RuntimeProviders? plugins)
    {
        if (binding is null || string.Equals(binding.Backend, "in_memory", StringComparison.OrdinalIgnoreCase)) return new InMemoryActorStateStore();
        if ((plugins?.Actor.GetValueOrDefault(binding.Backend) ?? Registry.GetValueOrDefault(binding.Backend)) is { } factory) return factory(binding, baseDirectory);
        if (string.Equals(binding.Backend, "json_dir", StringComparison.OrdinalIgnoreCase))
        {
            var path = string.IsNullOrWhiteSpace(binding.Path) ? "data/actors" : binding.Path;
            return new JsonDirActorStateStore(Path.IsPathRooted(path) ? path : Path.Combine(baseDirectory ?? Directory.GetCurrentDirectory(), path));
        }
        throw new NotSupportedException($"Actor store backend '{binding.Backend}' is not registered.");
    }
}
