using AutoOrg.Runtime;
using Orleans;
using Orleans.Concurrency;
using Orleans.Placement;
using Orleans.Runtime;
using Orleans.Timers;

namespace AutoOrg.Runtime.Orleans;

/// <summary>Durable ingress inbox settings shared by the Orleans inbox grains (`[ingress]` plus the drain call timeout).</summary>
public sealed record OrleansInboxSettings(IngressInboxOptions Options, TimeSpan CallTimeout, string PodId = "");

/// <summary>How a lane head ended: <see cref="Failed"/> entries are not retried (target removed, ACL, contract, ensures, budget).</summary>
public sealed record IngressExecution(string Outcome, bool Failed = false, string? Error = null, string? ExecutedPod = null)
{
    public static IngressExecution Completed(string outcome, string? executedPod = null) => new(outcome, ExecutedPod: executedPod);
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
    /// <summary>`autoorg.ingress.v1` JSON, oldest first. Holds open entries and a dead head that blocks the lane.</summary>
    [Id(0)] public List<string> Entries { get; set; } = [];
    [Id(1)] public long TailSeq { get; set; }
    /// <summary>The head has finished (terminal or dead) but its receipt has not durably recorded that yet.</summary>
    [Id(2)] public bool HeadUnrecorded { get; set; }
}

[GenerateSerializer]
public sealed class IngressEnqueueReply
{
    [Id(0)] public bool Accepted { get; set; }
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
    /// <summary>Appends at the tail (idempotent by envelope id) unless the lane holds <paramref name="maxLaneDepth"/> entries.</summary>
    Task<IngressEnqueueReply> EnqueueAsync(string entryJson, int maxLaneDepth);
    /// <summary>Zero-based position of an open entry (0 = head), or null.</summary>
    Task<long?> PositionAsync(string envelopeId);
    Task<List<string>> ListAsync();
    /// <summary>Removes a queued entry that is not in flight; returns it as cancelled, or null.</summary>
    Task<string?> CancelAsync(string envelopeId, TimeSpan retention);
    /// <summary>A dead blocking head is retried in place; any other dead entry re-joins the tail. Returns the queued entry.</summary>
    Task<string> RequeueAsync(string entryJson);
    Task<bool> RemoveBlockedHeadAsync(string envelopeId);
    Task<bool> IsBlockingHeadAsync(string envelopeId);
}

/// <summary>
/// `[Reentrant]` so admissions never wait behind a drain; a local async lock serializes state changes and their
/// <c>WriteStateAsync</c>. The drain calls the executor off the grain scheduler with an explicit timeout
/// (<see cref="OrleansInboxSettings.CallTimeout"/>), and a durable reminder resumes it after a silo loss. Orleans v1
/// releases the lane when the target grain call returns, which is after the receiver's outbox flush (design §12, Q6),
/// so every entry goes straight to <c>completed</c>. A finished head (terminal or dead) leaves the lane only after its
/// receipt durably records it (<see cref="IngressLaneState.HeadUnrecorded"/>), so a receipt never stays non-terminal.
/// </summary>
[Reentrant]
[PreferLocalPlacement]
public sealed class IngressLaneGrain(
    [PersistentState("ingressLane", "AutoOrgStore")] IPersistentState<IngressLaneState> storage,
    IReminderRegistry reminders,
    IIngressLaneExecutor executor,
    OrleansInboxSettings settings)
    : Grain, IIngressLaneGrain, IRemindable
{
    public const string DrainReminder = "ingress-drain";
    private static readonly TimeSpan ReminderPeriod = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private bool _draining;
    private bool _reminderOn;
    private IGrainTimer? _kickTimer;

    private string Scope => OrleansInboxKeys.Split(this.GetPrimaryKeyString()).Scope;
    private string LaneKey => OrleansInboxKeys.Split(this.GetPrimaryKeyString()).Id;
    private List<string> Entries => storage.State.Entries;
    private static DateTimeOffset Now => InboxEntryCodec.Truncate(DateTimeOffset.UtcNow);

    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        if (Entries.Count > 0) ScheduleKick(TimeSpan.Zero);
        return base.OnActivateAsync(cancellationToken);
    }

    public async Task<IngressEnqueueReply> EnqueueAsync(string entryJson, int maxLaneDepth)
    {
        var incoming = InboxEntryCodec.Parse(entryJson);
        await _lock.WaitAsync();
        try
        {
            for (var i = 0; i < Entries.Count; i++)
                if (InboxEntryCodec.Parse(Entries[i]).EnvelopeId == incoming.EnvelopeId)
                    return new IngressEnqueueReply { Accepted = true, EntryJson = Entries[i], Position = i, Depth = Entries.Count };
            if (Entries.Count >= maxLaneDepth)
                return new IngressEnqueueReply { Accepted = false, Position = -1, Depth = Entries.Count };
            var stored = incoming with { LaneSeq = ++storage.State.TailSeq, Status = InboxStatus.Queued, Attempts = 0 };
            var json = InboxEntryCodec.Serialize(stored);
            Entries.Add(json);
            await storage.WriteStateAsync();
            await EnsureReminderAsync();
            Report();
            Kick();
            return new IngressEnqueueReply { Accepted = true, EntryJson = json, Position = Entries.Count - 1, Depth = Entries.Count };
        }
        finally { _lock.Release(); }
    }

    public Task<long?> PositionAsync(string envelopeId)
    {
        for (var i = 0; i < Entries.Count; i++)
        {
            var e = InboxEntryCodec.Parse(Entries[i]);
            if (e.EnvelopeId == envelopeId) return Task.FromResult<long?>(InboxStatus.IsOpen(e.Status) ? i : null);
        }
        return Task.FromResult<long?>(null);
    }

    public Task<List<string>> ListAsync() => Task.FromResult(Entries.ToList());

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
            Entries.RemoveAt(i);
            await storage.WriteStateAsync();
            Report();
            Kick();
            var now = Now;
            return InboxEntryCodec.Serialize(e with { Status = InboxStatus.Cancelled, CompletedAtUtc = now, ExpiresAtUtc = now + retention });
        }
        finally { _lock.Release(); }
    }

    public async Task<string> RequeueAsync(string entryJson)
    {
        var e = InboxEntryCodec.Parse(entryJson);
        await _lock.WaitAsync();
        try
        {
            var reset = e with { Status = InboxStatus.Queued, Attempts = 0, NextAttemptAtUtc = null, Outcome = null, CompletedAtUtc = null, ExpiresAtUtc = null };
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
            await storage.WriteStateAsync();
            await EnsureReminderAsync();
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
            Entries.RemoveAt(0);
            storage.State.HeadUnrecorded = false;
            await storage.WriteStateAsync();
            if (Entries.Count > 0) await EnsureReminderAsync();
            Report();
            Kick();
            return true;
        }
        finally { _lock.Release(); }
    }

    public Task<bool> IsBlockingHeadAsync(string envelopeId) => Task.FromResult(IsBlockingHead(envelopeId));

    public async Task ReceiveReminder(string reminderName, TickStatus status)
    {
        if (reminderName != DrainReminder) return;
        if (Entries.Count == 0) await StopReminderAsync();
        else Kick();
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
                    if (!finished)
                    {
                        var now = Now;
                        if (head.NextAttemptAtUtc is { } next && next > now)
                        {
                            ScheduleKick(next - now);
                            return;
                        }
                        head = head with { Status = InboxStatus.Leased, Attempts = head.Attempts + 1, NextAttemptAtUtc = null };
                        Entries[0] = InboxEntryCodec.Serialize(head);
                        await storage.WriteStateAsync();
                    }
                }
                finally { _lock.Release(); }

                if (finished)
                {
                    await ReleaseFinishedHeadAsync(head);
                    continue;
                }

                await RecordAsync(head);
                var final = await RunHeadAsync(head);

                // The finished head stays in the lane, flagged, until its receipt durably records it.
                await _lock.WaitAsync();
                try
                {
                    if (Entries.Count > 0 && InboxEntryCodec.Parse(Entries[0]).EnvelopeId == head.EnvelopeId)
                    {
                        Entries[0] = InboxEntryCodec.Serialize(final);
                        storage.State.HeadUnrecorded = final.Status != InboxStatus.Queued;
                        await storage.WriteStateAsync();
                    }
                }
                finally { _lock.Release(); }
                // A retry's receipt is best effort: its next attempt records it again.
                if (final.Status == InboxStatus.Queued) await RecordAsync(final);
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

    private async Task ReleaseFinishedHeadAsync(InboxEntry head)
    {
        await RecordDurablyAsync(head);
        await _lock.WaitAsync();
        try
        {
            // An admin requeue or delete in between already cleared the flag and owns the head.
            if (storage.State.HeadUnrecorded && Entries.Count > 0 && InboxEntryCodec.Parse(Entries[0]).EnvelopeId == head.EnvelopeId)
            {
                storage.State.HeadUnrecorded = false;
                var blocksLane = head.Status == InboxStatus.Dead && settings.Options.BlockLaneOnPoison;
                if (!blocksLane) Entries.RemoveAt(0);
                await storage.WriteStateAsync();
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
                await GrainFactory.GetGrain<IIngressReceiptGrain>(OrleansInboxKeys.Join(Scope, entry.EnvelopeId)).RecordAsync(InboxEntryCodec.Serialize(entry));
                return;
            }
            catch when (attempt < 3)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt));
            }
        }
    }

    private async Task<InboxEntry> RunHeadAsync(InboxEntry head)
    {
        var o = settings.Options;
        if (head.Attempts > o.MaxAttempts)
            return Dead(head, head.LastError ?? "The lane activation was lost on every attempt.");
        try
        {
            var exec = await Task.Run(() => executor.ExecuteAsync(head, CancellationToken.None)).WaitAsync(settings.CallTimeout);
            var now = Now;
            return exec.Failed
                ? head with { Status = InboxStatus.Failed, Outcome = exec.Outcome, LastError = exec.Error, CompletedAtUtc = now, ExpiresAtUtc = now + o.DedupRetention }
                : head with
                {
                    Status = InboxStatus.Completed, Outcome = exec.Outcome, ExecutedPod = exec.ExecutedPod ?? settings.PodId, LastError = null,
                    OutputsComplete = true, HandedOffAtUtc = now, CompletedAtUtc = now, ExpiresAtUtc = now + o.DedupRetention
                };
        }
        catch (Exception ex)
        {
            var error = ex is TimeoutException ? $"No answer within {settings.CallTimeout.TotalSeconds:0.###}s." : ex.Message;
            if (head.Attempts >= o.MaxAttempts) return Dead(head, error);
            // Full jitter: uniform in [0, min(max, min × 2^(attempt-1))].
            var cap = Math.Min(o.RetryBackoffMax.TotalSeconds, o.RetryBackoffMin.TotalSeconds * Math.Pow(2, Math.Max(0, head.Attempts - 1)));
            return head with { Status = InboxStatus.Queued, NextAttemptAtUtc = Now + TimeSpan.FromSeconds(Random.Shared.NextDouble() * cap), LastError = error };
        }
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
            await GrainFactory.GetGrain<IIngressReceiptGrain>(OrleansInboxKeys.Join(Scope, entry.EnvelopeId)).RecordAsync(InboxEntryCodec.Serialize(entry));
        }
        catch { /* the receipt self-heals on the next transition; the lane is authoritative for open entries */ }
    }

    private void Report()
    {
        var open = Entries.Select(InboxEntryCodec.Parse).ToList();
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
