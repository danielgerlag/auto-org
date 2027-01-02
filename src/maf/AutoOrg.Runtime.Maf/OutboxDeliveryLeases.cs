using System.Collections.Concurrent;
using System.Diagnostics;
using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Maf;

/// <summary>
/// Owns the lifecycle of a persisted outbox batch for both normal delivery and recovery. The fabric
/// engine owns turn execution, adapter invocation and scheduling. A lease never takes a turn lock.
/// </summary>
internal sealed class OutboxDeliveryLeases(
    IActorStateStore store, string owner, string orgName, TimeProvider clock,
    Func<TimeSpan> duration, Action<string, string, string, string> recordFlight)
{
    private readonly CancellationTokenSource _closing = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _deliveringBatches = new(StringComparer.Ordinal);
    private readonly IActorStateStore _store = store;
    private readonly string _owner = owner;
    private readonly string _orgName = orgName;
    private readonly TimeProvider _clock = clock;
    private readonly Func<TimeSpan> _duration = duration;
    private readonly Action<string, string, string, string> _recordFlight = recordFlight;

    public TimeSpan WaitTimeout => _duration();

    private static string LocalId(string actorName, string key, string batchId) => $"{actorName}\n{key}\n{batchId}";

    private void ReleaseLocal(string localId)
    {
        if (_deliveringBatches.TryRemove(localId, out var done)) done.TrySetResult();
    }

    /// <summary>
    /// Gives up every lease that is still held, without waiting for its delivery. A call that hangs can't be stopped, but its
    /// lease then expires, so that another engine can deliver the batch.
    /// </summary>
    public void Close() => _closing.Cancel();

    /// <summary>
    /// Takes exclusive delivery of a persisted batch: skips it when this engine is already flushing it or another
    /// deliverer holds a live lease, and re-reads the store after claiming so a batch acknowledged since it was
    /// loaded is never flushed again and any persisted <c>delivered_through</c> cursor is observed.
    /// </summary>
    public async Task<Lease?> TryAcquireAsync(ActorDecl actor, string key, ActorDeliveryBatch batch, CancellationToken ct)
    {
        var localId = LocalId(actor.Name, key, batch.BatchId);
        if (!_deliveringBatches.TryAdd(localId, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))) return null;
        bool claimed = false;
        try
        {
            claimed = await _store.TryClaimBatchAsync(actor.Name, key, batch.BatchId, _owner, _duration(), ct).ConfigureAwait(false);
            if (claimed)
            {
                // Batches append atomically with the turn. A tool or external output at the head can fence later
                // batches independently; a dead head stays in place until an operator requeues or discards it.
                var tool = batch.ContainsToolCall()
                    ? await _store.LoadToolBatchHeadAsync(actor.Name, key, actor, batch.BatchId, ct).ConfigureAwait(false) : null;
                var output = batch.HasPendingExternalOutput()
                    ? await _store.LoadExternalOutputBatchHeadAsync(actor.Name, key, actor, batch.BatchId, ct).ConfigureAwait(false) : null;
                if (output is not null && output.BatchId != batch.BatchId
                    && !_deliveringBatches.ContainsKey(LocalId(actor.Name, key, output.BatchId)))
                {
                    // The head may have acknowledged between the store read and the local lookup. Recheck before
                    // reporting an incomplete inbox cascade; another pod's still-pending head remains a normal deferral.
                    output = await _store.LoadExternalOutputBatchHeadAsync(actor.Name, key, actor, batch.BatchId, ct).ConfigureAwait(false);
                }
                var head = tool ?? output;
                if (head is null && !batch.ContainsToolCall() && !batch.HasPendingExternalOutput())
                    head = await _store.LoadPendingBatchAsync(actor.Name, key, actor, batch.BatchId, ct).ConfigureAwait(false);
                var now = _clock.GetUtcNow();
                if (head is not null && head.IsDue(now)
                    && (tool is null || tool.IsDue(now)) && (output is null || output.IsDue(now))
                    && (!batch.ContainsToolCall() || tool is not null)
                    && (!batch.HasPendingExternalOutput() || output is not null))
                {
                    var toolBlocked = tool is not null && tool.BatchId != batch.BatchId;
                    var outputBlocked = output is not null && output.BatchId != batch.BatchId;
                    var reason = toolBlocked ? "earlier_tool_batch" : outputBlocked ? "earlier_external_output_batch" : null;
                    var fresh = reason is null ? head : batch;
                    var earlierOutput = outputBlocked && _deliveringBatches.TryGetValue(LocalId(actor.Name, key, output!.BatchId), out var running)
                        ? running.Task : null;
                    return new Lease(this, actor.Name, key, fresh, localId, reason, earlierOutput, ct);
                }
                await _store.ReleaseBatchClaimAsync(actor.Name, key, batch.BatchId, _owner, CancellationToken.None).ConfigureAwait(false);
            }
            ReleaseLocal(localId);
            return null;
        }
        catch
        {
            if (claimed)
            {
                try { await _store.ReleaseBatchClaimAsync(actor.Name, key, batch.BatchId, _owner, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
            ReleaseLocal(localId);
            throw;
        }
    }

    /// <summary>
    /// Changes a batch for an operator while nobody delivers it. <paramref name="change"/> gets the stored batch, or null when it
    /// is gone, and the owner to write as. Returns null when an attempt is running: it would record its result over the change,
    /// and may still succeed.
    /// </summary>
    public async Task<T?> TryChangeAsync<T>(
        ActorDecl actor, string key, string batchId, Func<ActorDeliveryBatch?, string, Task<T?>> change, CancellationToken ct) where T : struct
    {
        // Not the engine's own identity: that would take over the lease of a delivery in this process.
        var caller = $"operator:{Guid.NewGuid():N}";
        if (!await _store.TryClaimBatchAsync(actor.Name, key, batchId, caller, _duration(), ct).ConfigureAwait(false)) return null;
        try
        {
            var stored = await _store.LoadOneAsync(actor.Name, key, actor, ct).ConfigureAwait(false);
            return await change(stored?.PendingBatches.FirstOrDefault(b => b.BatchId == batchId), caller).ConfigureAwait(false);
        }
        finally { await _store.ReleaseBatchClaimAsync(actor.Name, key, batchId, caller, CancellationToken.None).ConfigureAwait(false); }
    }

    internal sealed class Lease : IAsyncDisposable
    {
        private readonly OutboxDeliveryLeases _leases;
        private readonly string _actorName, _key, _localId;
        private readonly CancellationTokenSource _stopRenewal = new();
        private readonly CancellationTokenSource _delivery;
        private readonly Task _renewal;
        private readonly CancellationTokenRegistration _onClose;
        private readonly long _acquiredAt = Stopwatch.GetTimestamp();
        private bool _acknowledged;
        private volatile bool _lost;

        internal Lease(OutboxDeliveryLeases leases, string actorName, string key, ActorDeliveryBatch batch, string localId,
            string? deferredReason, Task? earlierExternalOutput, CancellationToken ct)
        {
            _delivery = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _leases = leases;
            _actorName = actorName;
            _key = key;
            Batch = batch;
            DeferredReason = deferredReason;
            EarlierExternalOutput = earlierExternalOutput;
            _localId = localId;
            _renewal = RenewAsync(_stopRenewal.Token);
            _onClose = leases._closing.Token.Register(() =>
            {
                _lost = true;
                _stopRenewal.Cancel();
                _delivery.Cancel();
            });
        }

        public ActorDeliveryBatch Batch { get; }
        public string? DeferredReason { get; }
        public Task? EarlierExternalOutput { get; }
        public CancellationToken Token => _delivery.Token;
        public bool Lost => _lost;

        public Task<bool> TryCheckpointAsync(int cursor)
            => _leases._store.TryCheckpointBatchAsync(_actorName, _key, Batch.BatchId, _leases._owner, cursor, Token);

        public Task<ActorDeliveryBatch?> LoadExternalHeadAsync(ActorDecl actor)
            => _leases._store.LoadExternalOutputBatchHeadAsync(_actorName, _key, actor, Batch.BatchId, Token);

        public Task? LocalHead(string batchId)
            => _leases._deliveringBatches.TryGetValue(LocalId(_actorName, _key, batchId), out var running) ? running.Task : null;

        public Task<ActorDeliveryBatch?> RecordFailureAsync(BatchFailure failure)
            => _leases._store.RecordClaimedBatchFailureAsync(
                _actorName, _key, Batch.BatchId, _leases._owner, failure, CancellationToken.None);

        public async Task<bool> TryAcknowledgeAsync()
        {
            // Stop renewals before removing the claim so a racing renewal cannot recreate it.
            _stopRenewal.Cancel();
            await _renewal.ConfigureAwait(false);
            Token.ThrowIfCancellationRequested();
            _acknowledged = await _leases._store.TryAcknowledgeBatchAsync(
                _actorName, _key, Batch.BatchId, _leases._owner, Token).ConfigureAwait(false);
            return _acknowledged;
        }

        private async Task RenewAsync(CancellationToken stop)
        {
            var period = TimeSpan.FromTicks(Math.Max(TimeSpan.FromMilliseconds(100).Ticks, _leases._duration().Ticks / 3));
            try
            {
                while (true)
                {
                    await Task.Delay(period, _leases._clock, stop).ConfigureAwait(false);
                    bool held;
                    try
                    {
                        held = await _leases._store.TryClaimBatchAsync(
                            _actorName, _key, Batch.BatchId, _leases._owner, _leases._duration(), stop).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                    catch { continue; }
                    if (!held)
                    {
                        _lost = true;
                        OrgTelemetry.OutboxRecovered.Add(1,
                            new KeyValuePair<string, object?>("org.name", _leases._orgName),
                            new KeyValuePair<string, object?>("reason", "lease_lost"));
                        _leases._recordFlight(Batch.CorrelationId, $"{_actorName}[{_key}]", "OUTBOX_LEASE_LOST",
                            $"batch {Batch.BatchId} lease was taken by another deliverer; stopping delivery");
                        _delivery.Cancel();
                        return;
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        public async ValueTask DisposeAsync()
        {
            await _onClose.DisposeAsync().ConfigureAwait(false);
            _stopRenewal.Cancel();
            await _renewal.ConfigureAwait(false);
            _stopRenewal.Dispose();
            _delivery.Dispose();
            OrgTelemetry.DeliveryLeaseHold.Record(Stopwatch.GetElapsedTime(_acquiredAt).TotalSeconds,
                new KeyValuePair<string, object?>("org.name", _leases._orgName));
            try
            {
                if (!_acknowledged && !_lost)
                    await _leases._store.ReleaseBatchClaimAsync(_actorName, _key, Batch.BatchId, _leases._owner, CancellationToken.None).ConfigureAwait(false);
            }
            catch { /* the lease expires on its own */ }
            finally
            {
                _leases.ReleaseLocal(_localId);
            }
        }
    }
}
