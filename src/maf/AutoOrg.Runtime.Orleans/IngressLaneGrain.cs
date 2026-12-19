using AutoOrg.Runtime;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Concurrency;
using Orleans.Placement;
using Orleans.Runtime;
using Orleans.Timers;

namespace AutoOrg.Runtime.Orleans;

/// <summary>Durable ingress inbox settings shared by the Orleans inbox grains (`[ingress]` plus the drain call timeout).</summary>
public sealed record OrleansInboxSettings(IngressInboxOptions Options, TimeSpan CallTimeout, string PodId = "");

/// <summary>How a lane head ended: <see cref="Failed"/> entries are not retried (target removed, ACL, contract, ensures, budget).</summary>
public sealed record IngressExecution(
    string Outcome,
    bool Failed = false,
    string? Error = null,
    string? ExecutedPod = null,
    bool OutputsComplete = true,
    Func<CancellationToken, Task>? DeferredFlush = null)
{
    public static IngressExecution Completed(string outcome, string? executedPod = null, bool outputsComplete = true)
        => new(outcome, ExecutedPod: executedPod, OutputsComplete: outputsComplete);
    public static IngressExecution HandedOff(string outcome, string? executedPod, Func<CancellationToken, Task> deferredFlush)
        => new(outcome, ExecutedPod: executedPod, OutputsComplete: false, DeferredFlush: deferredFlush);
    public static IngressExecution Fail(string outcome, string error) => new(outcome, Failed: true, Error: error);
}

/// <summary>
/// Delivers one lane head (registered by the host). Return an outcome from the shared vocabulary; throwing means a
/// retryable failure (transport, timeout, store), which keeps the head at the front of its lane with backoff.
/// </summary>
public interface IIngressLaneExecutor
{
    Task<IngressExecution> ExecuteAsync(InboxEntry entry, CancellationToken ct);
}

[GenerateSerializer]
public sealed class IngressLaneState
{
    /// <summary>
    /// `autoorg.ingress.v1` JSON without the envelope payload (which stays in the entry's receipt grain), oldest first,
    /// so the lane's size never depends on payload size. Holds open entries, a dead head that blocks the lane, and
    /// cancelled entries whose receipt has not acknowledged the cancellation yet.
    /// </summary>
    [Id(0)] public List<string> Entries { get; set; } = [];
    [Id(1)] public long TailSeq { get; set; }
    /// <summary>The head has finished (terminal or dead) but its receipt has not durably recorded that yet.</summary>
    [Id(2)] public bool HeadUnrecorded { get; set; }

    public IngressLaneState Copy() => new() { Entries = [.. Entries], TailSeq = TailSeq, HeadUnrecorded = HeadUnrecorded };
}

[GenerateSerializer]
public sealed class IngressEnqueueReply
{
    [Id(0)] public bool Accepted { get; set; }
    /// <summary>The stored entry without its payload.</summary>
    [Id(1)] public string? EntryJson { get; set; }
    [Id(2)] public long Position { get; set; }
    [Id(3)] public long Depth { get; set; }
}

/// <summary>
/// One FIFO lane of the durable ingress inbox (key <c>{scope}|{laneKey}</c>). The single activation stands in for the
/// lane lease: only it drains the head, in admission order. The FIFO lives in the <c>AutoOrgStore</c> grain storage.
/// </summary>
public interface IIngressLaneGrain : IGrainWithStringKey
{
    /// <summary>
    /// Appends at the tail (idempotent by envelope id) unless the lane holds <paramref name="maxLaneDepth"/> open entries.
    /// The receipt grain must already hold the full entry: the lane keeps it without its payload.
    /// </summary>
    Task<IngressEnqueueReply> EnqueueAsync(string entryJson, int maxLaneDepth);
    /// <summary>Zero-based position of an open entry (0 = head), or null.</summary>
    Task<long?> PositionAsync(string envelopeId);
    /// <summary>The lane's entries (open, a blocking dead head), without payloads.</summary>
    Task<List<string>> ListAsync();
    /// <summary>
    /// Marks a queued entry that is not in flight cancelled and returns it (without payload), or null. The marker stays
    /// in the lane until <see cref="AcknowledgeCancelAsync"/>, or until the lane records it on the receipt itself.
    /// </summary>
    Task<string?> CancelAsync(string envelopeId, TimeSpan retention);
    /// <summary>The receipt durably recorded the cancellation: drops the marker.</summary>
    Task AcknowledgeCancelAsync(string envelopeId);
    /// <summary>A dead blocking head is retried in place; any other dead entry re-joins the tail. Returns the queued entry (without payload).</summary>
    Task<string> RequeueAsync(string entryJson);
    Task<bool> RemoveBlockedHeadAsync(string envelopeId);
    Task<bool> IsBlockingHeadAsync(string envelopeId);
    /// <summary>Re-reports the lane's depth to its scope grain (a reactivated scope grain rebuilding its gauge).</summary>
    [OneWay] Task RefreshAsync();
}

/// <summary>
/// Per-silo dispatch capacity shared by every lane activation: at most `dispatch_concurrency` lane heads run at once,
/// and at most `[ingress.targets.X] max_concurrency` of them for target X. A lane waiting for a slot keeps its head.
/// </summary>
public sealed class IngressLaneCapacity(OrleansInboxSettings settings)
{
    private readonly SemaphoreSlim _all = new(Math.Max(1, settings.Options.DispatchConcurrency));
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _targets = new(StringComparer.Ordinal);
    private int _running;
    private int _maxRunning;

    /// <summary>Lane heads running now, and the most ever at once on this silo.</summary>
    public (int Running, int MaxRunning) Usage => (Volatile.Read(ref _running), Volatile.Read(ref _maxRunning));

    /// <summary>Waits for a slot for <paramref name="target"/> (its own limit first, then the silo-wide one) and returns its release.</summary>
    public async Task<IDisposable> AcquireAsync(string target)
    {
        var perTarget = settings.Options.TargetMaxConcurrency.TryGetValue(target, out var max) && max > 0
            ? _targets.GetOrAdd(target, _ => new SemaphoreSlim(max))
            : null;
        if (perTarget is not null) await perTarget.WaitAsync().ConfigureAwait(false);
        try { await _all.WaitAsync().ConfigureAwait(false); }
        catch
        {
            perTarget?.Release();
            throw;
        }
        var now = Interlocked.Increment(ref _running);
        int seen;
        while ((seen = Volatile.Read(ref _maxRunning)) < now && Interlocked.CompareExchange(ref _maxRunning, now, seen) != seen) { }
        return new Slot(this, perTarget);
    }

    private sealed class Slot(IngressLaneCapacity owner, SemaphoreSlim? perTarget) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            Interlocked.Decrement(ref owner._running);
            owner._all.Release();
            perTarget?.Release();
        }
    }
}

/// <summary>
/// `[Reentrant]` so admissions never wait behind a drain; a local async lock serializes state changes and their
/// <c>WriteStateAsync</c>, and a failed write restores the state it replaced, so memory never runs ahead of storage.
/// The drain takes a slot from the silo's <see cref="IngressLaneCapacity"/>, then runs the executor off the grain
/// scheduler. It waits <see cref="OrleansInboxSettings.CallTimeout"/> at a time for the result; an execution still
/// running after that keeps the head leased (never retried or released while it runs) and is checked again shortly.
/// A durable reminder resumes the drain after a silo loss. Orleans releases the lane when the target grain call
/// returns (at receiver commit for stateful actor grains, whose outbox flushes asynchronously on its own turn so
/// <see cref="InboxEntry.OutputsComplete"/> is <c>false</c> for stateful actor roots). A finished head (terminal or dead)
/// leaves the lane only after its receipt durably records it
/// (<see cref="IngressLaneState.HeadUnrecorded"/>), and a cancelled entry only after its receipt acknowledged it, so a
/// receipt never stays non-terminal. The lane holds entries without payloads; the head's payload is read from its receipt.
/// </summary>
[Reentrant]
[PreferLocalPlacement]
public sealed class IngressLaneGrain(
    [PersistentState("ingressLane", "AutoOrgStore")] IPersistentState<IngressLaneState> storage,
    IReminderRegistry reminders,
    IIngressLaneExecutor executor,
    OrleansInboxSettings settings,
    IngressLaneCapacity capacity,
    ILogger<IngressLaneGrain>? logger = null)
    : Grain, IIngressLaneGrain, IRemindable
{
    public const string DrainReminder = "ingress-drain";
    private static readonly TimeSpan ReminderPeriod = TimeSpan.FromMinutes(1);
    private static readonly IReadOnlyDictionary<string, object?> NoPayload = new Dictionary<string, object?>(StringComparer.Ordinal);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private bool _draining;
    private bool _reminderOn;
    private IGrainTimer? _kickTimer;
    private IGrainTimer? _markerTimer;
    private Task? _markers;
    /// <summary>The head's execution, kept across drains until it finishes, so a slow one is never started twice.</summary>
    private (string EnvelopeId, Task<IngressExecution> Run)? _inflight;

    private string Scope => OrleansInboxKeys.Split(this.GetPrimaryKeyString()).Scope;
    private string LaneKey => OrleansInboxKeys.Split(this.GetPrimaryKeyString()).Id;
    private List<string> Entries => storage.State.Entries;
    private static DateTimeOffset Now => InboxEntryCodec.Truncate(DateTimeOffset.UtcNow);
    private TimeSpan StillRunningPoll => settings.CallTimeout < TimeSpan.FromSeconds(1) ? settings.CallTimeout : TimeSpan.FromSeconds(1);

    private IIngressReceiptGrain Receipt(string envelopeId) => GrainFactory.GetGrain<IIngressReceiptGrain>(OrleansInboxKeys.Join(Scope, envelopeId));

    /// <summary>The entry as the lane stores it: without its payload, which its receipt keeps.</summary>
    public static InboxEntry WithoutPayload(InboxEntry e) => e.Envelope.Payload.Count == 0 ? e : e with { Envelope = e.Envelope with { Payload = NoPayload } };

    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        if (Entries.Count > 0) ScheduleKick(TimeSpan.Zero);
        return base.OnActivateAsync(cancellationToken);
    }

    /// <summary>Writes the mutated state; on failure restores <paramref name="before"/> so a retry sees what storage holds.</summary>
    private async Task PersistAsync(IngressLaneState before)
    {
        try { await storage.WriteStateAsync(); }
        catch
        {
            storage.State = before;
            throw;
        }
    }

    private static bool IsCancelMarker(InboxEntry e) => e.Status == InboxStatus.Cancelled;

    private List<InboxEntry> Parsed() => Entries.Select(InboxEntryCodec.Parse).ToList();

    public async Task<IngressEnqueueReply> EnqueueAsync(string entryJson, int maxLaneDepth)
    {
        var incoming = InboxEntryCodec.Parse(entryJson);
        await _lock.WaitAsync();
        try
        {
            var entries = Parsed();
            var open = entries.Where(e => !IsCancelMarker(e)).ToList();
            if (entries.Find(e => e.EnvelopeId == incoming.EnvelopeId) is { } held)
            {
                // A retried admission: whatever failed after the write the first time (the reminder, the kick) happens now.
                await EnsureReminderAsync();
                Kick();
                return new IngressEnqueueReply
                {
                    Accepted = true, EntryJson = InboxEntryCodec.Serialize(held), Position = open.FindIndex(e => e.EnvelopeId == held.EnvelopeId), Depth = open.Count
                };
            }
            if (open.Count >= maxLaneDepth)
                return new IngressEnqueueReply { Accepted = false, Position = -1, Depth = open.Count };
            // Register the durable drain reminder before persisting the entry so a silo loss right after WriteStateAsync
            // can never leave a queued entry without a reminder to resume it.
            await EnsureReminderAsync();
            var before = storage.State.Copy();
            var stored = WithoutPayload(incoming) with { LaneSeq = storage.State.TailSeq + 1, Status = InboxStatus.Queued, Attempts = 0 };
            var json = InboxEntryCodec.Serialize(stored);
            storage.State.TailSeq++;
            Entries.Add(json);
            await PersistAsync(before);
            Report();
            Kick();
            return new IngressEnqueueReply { Accepted = true, EntryJson = json, Position = open.Count, Depth = open.Count + 1 };
        }
        finally { _lock.Release(); }
    }

    public Task<long?> PositionAsync(string envelopeId)
    {
        var open = Parsed().Where(e => !IsCancelMarker(e)).ToList();
        var i = open.FindIndex(e => e.EnvelopeId == envelopeId);
        return Task.FromResult<long?>(i >= 0 && InboxStatus.IsOpen(open[i].Status) ? i : null);
    }

    public Task<List<string>> ListAsync()
        => Task.FromResult(Parsed().Where(e => !IsCancelMarker(e)).Select(InboxEntryCodec.Serialize).ToList());

    public async Task<string?> CancelAsync(string envelopeId, TimeSpan retention)
    {
        await _lock.WaitAsync();
        try
        {
            var i = IndexOf(envelopeId);
            if (i < 0) return null;
            var e = InboxEntryCodec.Parse(Entries[i]);
            // A leased head is in flight; the drain marks it leased under this lock before running it.
            if (e.Status != InboxStatus.Queued) return null;
            var now = Now;
            var cancelled = e with { Status = InboxStatus.Cancelled, CompletedAtUtc = now, ExpiresAtUtc = now + retention };
            await EnsureReminderAsync();
            var before = storage.State.Copy();
            Entries[i] = InboxEntryCodec.Serialize(cancelled);
            await PersistAsync(before);
            Report();
            // Normally the receipt acknowledges at once; if it does not, the lane records the cancellation itself.
            _markerTimer?.Dispose();
            _markerTimer = this.RegisterGrainTimer(_ => RecordCancelMarkersAsync(),
                new GrainTimerCreationOptions { DueTime = TimeSpan.FromSeconds(1), Period = Timeout.InfiniteTimeSpan, Interleave = true });
            Kick();
            return Entries[i];
        }
        finally { _lock.Release(); }
    }

    public async Task AcknowledgeCancelAsync(string envelopeId)
    {
        await _lock.WaitAsync();
        try { await DropCancelMarkerAsync(envelopeId); }
        finally { _lock.Release(); }
    }

    /// <summary>Under the lock: removes the cancel marker of <paramref name="envelopeId"/>, if any.</summary>
    private async Task DropCancelMarkerAsync(string envelopeId)
    {
        var i = IndexOf(envelopeId);
        if (i < 0 || !IsCancelMarker(InboxEntryCodec.Parse(Entries[i]))) return;
        var before = storage.State.Copy();
        Entries.RemoveAt(i);
        await PersistAsync(before);
    }

    public async Task<string> RequeueAsync(string entryJson)
    {
        var e = WithoutPayload(InboxEntryCodec.Parse(entryJson));
        await _lock.WaitAsync();
        try
        {
            var reset = e with { Status = InboxStatus.Queued, Attempts = 0, NextAttemptAtUtc = null, Outcome = null, CompletedAtUtc = null, ExpiresAtUtc = null };
            await EnsureReminderAsync();
            var before = storage.State.Copy();
            InboxEntry requeued;
            if (Entries.Count > 0 && InboxEntryCodec.Parse(Entries[0]) is { Status: InboxStatus.Dead } head && head.EnvelopeId == e.EnvelopeId)
            {
                requeued = reset with { LaneSeq = head.LaneSeq };
                Entries[0] = InboxEntryCodec.Serialize(requeued);
                storage.State.HeadUnrecorded = false;
            }
            else
            {
                requeued = reset with { LaneSeq = ++storage.State.TailSeq };
                Entries.Add(InboxEntryCodec.Serialize(requeued));
            }
            await PersistAsync(before);
            Report();
            Kick();
            return InboxEntryCodec.Serialize(requeued);
        }
        finally { _lock.Release(); }
    }

    public async Task<bool> RemoveBlockedHeadAsync(string envelopeId)
    {
        await _lock.WaitAsync();
        try
        {
            if (!IsBlockingHead(envelopeId)) return false;
            var before = storage.State.Copy();
            Entries.RemoveAt(0);
            storage.State.HeadUnrecorded = false;
            await PersistAsync(before);
            if (Entries.Count > 0) await EnsureReminderAsync();
            Report();
            Kick();
            return true;
        }
        finally { _lock.Release(); }
    }

    public Task<bool> IsBlockingHeadAsync(string envelopeId) => Task.FromResult(IsBlockingHead(envelopeId));

    public async Task RefreshAsync()
    {
        if (Entries.Count > 0)
        {
            try { await EnsureReminderAsync(); }
            catch { /* Kick still drains this activation */ }
            Kick();
        }
        Report();
    }

    public async Task ReceiveReminder(string reminderName, TickStatus status)
    {
        if (reminderName != DrainReminder) return;
        if (Entries.Count == 0)
        {
            await StopReminderAsync();
            Report();
        }
        else
        {
            Report();
            Kick();
        }
    }

    private bool IsBlockingHead(string envelopeId)
        => Entries.Count > 0 && InboxEntryCodec.Parse(Entries[0]) is { Status: InboxStatus.Dead } head && head.EnvelopeId == envelopeId;

    private int IndexOf(string envelopeId)
    {
        for (var i = 0; i < Entries.Count; i++)
            if (InboxEntryCodec.Parse(Entries[i]).EnvelopeId == envelopeId) return i;
        return -1;
    }

    private void Kick()
    {
        if (_draining) return;
        _draining = true;
        _ = DrainAsync();
    }

    private void ScheduleKick(TimeSpan delay)
    {
        _kickTimer?.Dispose();
        _kickTimer = this.RegisterGrainTimer(_ =>
        {
            Kick();
            return Task.CompletedTask;
        }, new GrainTimerCreationOptions { DueTime = delay, Period = Timeout.InfiniteTimeSpan, Interleave = true });
    }

    private async Task DrainAsync()
    {
        // The drain outlives the call that started it; it must not carry that caller's request context.
        RequestContext.Clear();
        try
        {
            while (true)
            {
                if (Parsed().Any(IsCancelMarker))
                {
                    await RecordCancelMarkersAsync();
                    continue;
                }

                InboxEntry head;
                bool finished;
                await _lock.WaitAsync();
                try
                {
                    finished = Entries.Count > 0 && storage.State.HeadUnrecorded;
                    if (!finished && (Entries.Count == 0 || InboxEntryCodec.Parse(Entries[0]).Status == InboxStatus.Dead))
                    {
                        // Empty, or parked behind a dead head until an admin requeues or deletes it.
                        await StopReminderAsync();
                        Report();
                        return;
                    }
                    head = InboxEntryCodec.Parse(Entries[0]);
                }
                finally { _lock.Release(); }

                // Re-arm the safety-net reminder after reactivation so a second silo loss still resumes this lane.
                if (!_reminderOn)
                {
                    try { await EnsureReminderAsync(); }
                    catch { /* drain continues; next retry or scope reconciliation re-arms it */ }
                }

                if (finished)
                {
                    await ReleaseFinishedHeadAsync(head);
                    continue;
                }

                if (_inflight is not { } inflight || inflight.EnvelopeId != head.EnvelopeId)
                {
                    if (head.NextAttemptAtUtc is { } next && next > Now)
                    {
                        ScheduleKick(next - Now);
                        return;
                    }
                    if (await StartHeadAsync(head) is not { } started) continue;
                    inflight = started;
                }

                if (await Task.WhenAny(inflight.Run, Task.Delay(settings.CallTimeout)) != inflight.Run)
                {
                    // Still running: the head stays leased and in place; never retried or released while it runs.
                    ScheduleKick(StillRunningPoll);
                    return;
                }
                _inflight = null;
                var (final, deferredFlush) = Finish(LeasedHead(head), inflight.Run);

                // The finished head stays in the lane, flagged, until its receipt durably records it.
                await _lock.WaitAsync();
                try
                {
                    if (Entries.Count > 0 && InboxEntryCodec.Parse(Entries[0]).EnvelopeId == head.EnvelopeId)
                    {
                        var before = storage.State.Copy();
                        Entries[0] = InboxEntryCodec.Serialize(final);
                        storage.State.HeadUnrecorded = final.Status != InboxStatus.Queued;
                        await PersistAsync(before);
                    }
                }
                finally { _lock.Release(); }
                // A retry's receipt is best effort: its next attempt records it again.
                if (final.Status == InboxStatus.Queued) await RecordAsync(final);
                if (deferredFlush is not null)
                {
                    var envelopeId = final.EnvelopeId;
                    var receipt = Receipt(envelopeId);
                    var retention = settings.Options.DedupRetention;
                    var released = false;
                    try
                    {
                        await ReleaseFinishedHeadAsync(final);
                        released = true;
                    }
                    finally
                    {
                        _ = Task.Run(async () =>
                        {
                            var ok = false;
                            try
                            {
                                await deferredFlush(CancellationToken.None);
                                ok = true;
                            }
                            catch (Exception ex)
                            {
                                // Flush failed; outbox remains durable in grain state for retry/reaper.
                                logger?.LogWarning(ex,
                                    "Deferred outbox flush failed for inbox envelope {EnvelopeId} on lane {LaneKey}; the durable outbox will retry",
                                    envelopeId, LaneKey);
                            }
                            if (!released) return;
                            for (var attempt = 1; attempt <= 3; attempt++)
                            {
                                try
                                {
                                    await receipt.CompleteAsync(ok, retention);
                                    break;
                                }
                                catch when (attempt < 3)
                                {
                                    await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt));
                                }
                                catch
                                {
                                    // Durable HandedOffReminder on the receipt grain sweeps it if all retries fail.
                                }
                            }
                        });
                    }
                    continue;
                }
                Report();
            }
        }
        catch (Exception)
        {
            // Storage conflict or outage: reload and retry shortly; the reminder covers a lost activation.
            try { await storage.ReadStateAsync(); } catch { }
            ScheduleKick(TimeSpan.FromSeconds(1));
        }
        finally
        {
            _draining = false;
        }
    }

    /// <summary>
    /// Cancellations the receipt has not acknowledged: records each on its receipt, then drops the marker. One pass at a
    /// time, shared by the drain and the marker timer (which runs even while the drain waits on a slow head).
    /// </summary>
    private Task RecordCancelMarkersAsync()
    {
        if (_markers is { IsCompleted: false } running) return running;
        return _markers = RecordAll();

        async Task RecordAll()
        {
            while (Parsed().FirstOrDefault(IsCancelMarker) is { } cancelled)
            {
                await RecordDurablyAsync(cancelled);
                await _lock.WaitAsync();
                try { await DropCancelMarkerAsync(cancelled.EnvelopeId); }
                finally { _lock.Release(); }
                Report();
            }
        }
    }

    /// <summary>The head as it is leased: the persisted lane entry once <see cref="StartHeadAsync"/> wrote it.</summary>
    private InboxEntry LeasedHead(InboxEntry head)
        => Entries.Count > 0 && InboxEntryCodec.Parse(Entries[0]) is { } current && current.EnvelopeId == head.EnvelopeId ? current : head;

    /// <summary>
    /// Waits for a capacity slot (the lane keeps its head meanwhile), leases the head durably, and starts it with the
    /// payload its receipt holds. Null when the head changed while waiting (an admin requeue or cancel).
    /// </summary>
    private async Task<(string EnvelopeId, Task<IngressExecution> Run)?> StartHeadAsync(InboxEntry head)
    {
        var slot = await capacity.AcquireAsync(head.Envelope.Target);
        try
        {
            InboxEntry leased;
            await _lock.WaitAsync();
            try
            {
                if (Entries.Count == 0 || storage.State.HeadUnrecorded || InboxEntryCodec.Parse(Entries[0]) is not { } current
                    || current.EnvelopeId != head.EnvelopeId || !InboxStatus.IsOpen(current.Status))
                {
                    slot.Dispose();
                    return null;
                }
                leased = current with { Status = InboxStatus.Leased, Attempts = current.Attempts + 1, NextAttemptAtUtc = null };
                var before = storage.State.Copy();
                Entries[0] = InboxEntryCodec.Serialize(leased);
                await PersistAsync(before);
            }
            finally { _lock.Release(); }

            await RecordAsync(leased);
            Task<IngressExecution> run;
            if (leased.Attempts > settings.Options.MaxAttempts)
                run = Task.FromException<IngressExecution>(new LaneActivationLostException(leased.LastError ?? "The lane activation was lost on every attempt."));
            else
            {
                var stored = await Receipt(leased.EnvelopeId).GetAsync();
                var payload = stored is null ? leased.Envelope : InboxEntryCodec.Parse(stored).Envelope;
                var full = leased with { Envelope = payload };
                run = Task.Run(() => executor.ExecuteAsync(full, CancellationToken.None));
            }
            var owned = slot;
            _ = run.ContinueWith(_ => owned.Dispose(), TaskScheduler.Default);
            slot = null;
            _inflight = (leased.EnvelopeId, run);
            return _inflight;
        }
        finally { slot?.Dispose(); }
    }

    private sealed class LaneActivationLostException(string message) : Exception(message);

    private async Task ReleaseFinishedHeadAsync(InboxEntry head)
    {
        await RecordDurablyAsync(head);
        await _lock.WaitAsync();
        try
        {
            // An admin requeue or delete in between already cleared the flag and owns the head.
            if (storage.State.HeadUnrecorded && Entries.Count > 0 && InboxEntryCodec.Parse(Entries[0]).EnvelopeId == head.EnvelopeId)
            {
                var before = storage.State.Copy();
                storage.State.HeadUnrecorded = false;
                var blocksLane = head.Status == InboxStatus.Dead && settings.Options.BlockLaneOnPoison;
                if (!blocksLane) Entries.RemoveAt(0);
                await PersistAsync(before);
            }
        }
        finally { _lock.Release(); }
        Report();
    }

    /// <summary>Retries briefly, then throws so the drain backs off and the reminder resumes it.</summary>
    private async Task RecordDurablyAsync(InboxEntry entry)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await Receipt(entry.EnvelopeId).RecordAsync(InboxEntryCodec.Serialize(entry));
                return;
            }
            catch when (attempt < 3)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt));
            }
        }
    }

    /// <summary>The lane entry after <paramref name="run"/> (finished) ended: completed, handed off, failed, a retry, or dead.</summary>
    private (InboxEntry Entry, Func<CancellationToken, Task>? DeferredFlush) Finish(InboxEntry head, Task<IngressExecution> run)
    {
        var o = settings.Options;
        if (run.IsCompletedSuccessfully)
        {
            var exec = run.Result;
            var now = Now;
            if (exec.Failed)
                return (head with { Status = InboxStatus.Failed, Outcome = exec.Outcome, LastError = exec.Error, CompletedAtUtc = now, ExpiresAtUtc = now + o.DedupRetention }, null);
            if (exec.DeferredFlush is not null)
                return (head with
                {
                    Status = InboxStatus.HandedOff, Outcome = exec.Outcome, ExecutedPod = exec.ExecutedPod ?? settings.PodId, LastError = null,
                    OutputsComplete = false, HandedOffAtUtc = now
                }, exec.DeferredFlush);
            return (head with
            {
                Status = InboxStatus.Completed, Outcome = exec.Outcome, ExecutedPod = exec.ExecutedPod ?? settings.PodId, LastError = null,
                OutputsComplete = exec.OutputsComplete, HandedOffAtUtc = now, CompletedAtUtc = now, ExpiresAtUtc = now + o.DedupRetention
            }, null);
        }
        var ex = UnwrapAggregate(run.Exception) ?? new OperationCanceledException();
        if (ex is OrgConfigurationException or NotSupportedException)
        {
            logger?.LogError(ex, "Permanent configuration error on inbox lane {LaneKey} envelope {EnvelopeId} (target={Target}, msgType={MsgType})",
                LaneKey, head.EnvelopeId, head.Envelope.Target, head.Envelope.MsgType);
            var now = Now;
            return (head with
            {
                Status = InboxStatus.Failed, Outcome = InboxOutcome.InternalError, LastError = ex.Message,
                CompletedAtUtc = now, ExpiresAtUtc = now + o.DedupRetention
            }, null);
        }
        if (ex is LaneActivationLostException)
        {
            logger?.LogError(ex, "Dead-lettering inbox envelope {EnvelopeId} on lane {LaneKey} after repeated activation loss: {Error}",
                head.EnvelopeId, LaneKey, ex.Message);
            return (Dead(head, ex.Message), null);
        }
        var error = ex is TimeoutException ? $"No answer within {settings.CallTimeout.TotalSeconds:0.###}s." : ex.Message;
        if (head.Attempts >= o.MaxAttempts)
        {
            logger?.LogError(ex, "Dead-lettering inbox envelope {EnvelopeId} on lane {LaneKey} after {Attempts} attempts (target={Target}, msgType={MsgType}): {Error}",
                head.EnvelopeId, LaneKey, head.Attempts, head.Envelope.Target, head.Envelope.MsgType, error);
            return (Dead(head, error), null);
        }
        logger?.LogWarning(ex, "Inbox envelope {EnvelopeId} on lane {LaneKey} attempt {Attempt}/{MaxAttempts} failed (target={Target}, msgType={MsgType}); scheduling retry: {Error}",
            head.EnvelopeId, LaneKey, head.Attempts, o.MaxAttempts, head.Envelope.Target, head.Envelope.MsgType, error);
        // Full jitter: uniform in [0, min(max, min × 2^(attempt-1))].
        var cap = Math.Min(o.RetryBackoffMax.TotalSeconds, o.RetryBackoffMin.TotalSeconds * Math.Pow(2, Math.Max(0, head.Attempts - 1)));
        return (head with { Status = InboxStatus.Queued, NextAttemptAtUtc = Now + TimeSpan.FromSeconds(Random.Shared.NextDouble() * cap), LastError = error }, null);
    }

    private static Exception? UnwrapAggregate(AggregateException? agg)
    {
        if (agg is null) return null;
        var flat = agg.Flatten();
        return flat.InnerExceptions.Count > 0 ? flat.InnerExceptions[0] : flat;
    }

    private InboxEntry Dead(InboxEntry head, string error)
    {
        var now = Now;
        return head with
        {
            Status = InboxStatus.Dead, Outcome = InboxOutcome.InternalError, LastError = error,
            CompletedAtUtc = now, ExpiresAtUtc = now + settings.Options.DeadRetention
        };
    }

    private async Task RecordAsync(InboxEntry entry)
    {
        try
        {
            await Receipt(entry.EnvelopeId).RecordAsync(InboxEntryCodec.Serialize(entry));
        }
        catch { /* the receipt self-heals on the next transition; the lane is authoritative for open entries */ }
    }

    private void Report()
    {
        var open = Parsed().Where(e => !IsCancelMarker(e)).ToList();
        var oldest = open.Where(e => InboxStatus.IsOpen(e.Status)).Select(e => e.Admission.AdmittedAtUtc.UtcTicks).DefaultIfEmpty(0).Min();
        var blocked = open.Count > 0 && open[0].Status == InboxStatus.Dead;
        try
        {
            _ = GrainFactory.GetGrain<IIngressScopeGrain>(Scope).ReportLaneAsync(LaneKey, open.Count(e => InboxStatus.IsOpen(e.Status)), oldest, blocked);
        }
        catch { /* soft stats */ }
    }

    private async Task EnsureReminderAsync()
    {
        if (_reminderOn) return;
        await reminders.RegisterOrUpdateReminder(this.GetGrainId(), DrainReminder, ReminderPeriod, ReminderPeriod);
        _reminderOn = true;
    }

    private async Task StopReminderAsync()
    {
        var existing = await reminders.GetReminder(this.GetGrainId(), DrainReminder);
        if (existing is not null) await reminders.UnregisterReminder(this.GetGrainId(), existing);
        _reminderOn = false;
    }
}

/// <summary>Grain keys of the inbox grains: <c>{scope}|{id}</c>. Scopes are org names, which never contain <c>|</c>.</summary>
public static class OrleansInboxKeys
{
    public static string Join(string scope, string id) => $"{scope}|{id}";

    public static (string Scope, string Id) Split(string key)
    {
        var i = key.IndexOf('|');
        return i < 0 ? (key, "") : (key[..i], key[(i + 1)..]);
    }
}
