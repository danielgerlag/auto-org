using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoOrg.Runtime;

/// <summary>
/// Single-process inbox core shared by <see cref="InMemoryInboxStore"/> and <see cref="JsonDirInboxStore"/>. One lock
/// makes every operation atomic; subclasses persist the entries, lanes, outputs, and secrets each operation touched.
/// A lane record exists only while it holds open entries or a blocking dead head: the transition that empties it
/// deletes it, and the next admission recreates it after every sequence number its retained entries still use.
/// </summary>
public abstract class LocalInboxStore : IInboxStore
{
    protected sealed class Lane
    {
        public required string Scope { get; init; }
        public required string Key { get; init; }
        public long Head { get; set; } = 1;
        public long Tail { get; set; }
        public string? ClaimedBy { get; set; }
        public DateTimeOffset? ClaimedUntil { get; set; }
        public long Epoch { get; set; }
        public bool Blocked { get; set; }
        public long Depth => Head <= Tail ? Tail - Head + 1 : 0;
    }

    /// <summary>The outputs of a scope by number. <see cref="Purged"/> has the highest number that was removed of each kind of message, so a reader behind it missed something.</summary>
    private sealed class Feed
    {
        public long Last { get; set; }
        public Dictionary<string, long> Purged { get; set; } = new(StringComparer.Ordinal);
        public List<NumberedOutput> Outputs { get; } = [];
    }

    private readonly object _gate = new();
    private readonly Dictionary<(string Scope, string EnvelopeId), InboxEntry> _entries = [];
    private readonly Dictionary<(string Scope, string Receipt), string> _receipts = [];
    private readonly Dictionary<(string Scope, string LaneKey), Lane> _lanes = [];
    // Lane sequence numbers still used by stored entries (open or retained terminal), so a recreated lane never reuses one.
    private readonly Dictionary<(string Scope, string LaneKey), SortedDictionary<long, string>> _seqs = [];
    private readonly Dictionary<(string Scope, string LaneKey), long> _maxSeqs = [];
    private readonly Dictionary<string, long> _openCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Scope, string EnvelopeId), InboxOutput> _outputs = [];
    private readonly Dictionary<(string Scope, string CorrelationId), List<InboxOutput>> _outputsByCorr = [];
    private readonly Dictionary<string, Feed> _feeds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _secrets = new(StringComparer.Ordinal);
    private readonly List<Action<string>> _listeners = [];
    protected readonly TimeProvider Time;

    protected LocalInboxStore(TimeProvider? timeProvider) => Time = timeProvider ?? TimeProvider.System;

    public abstract string Capabilities { get; }
    public TimeSpan SafetyReconcileInterval => TimeSpan.FromMilliseconds(250);

    protected virtual void PersistEntry(InboxEntry entry) { }
    protected virtual void DeleteEntryFile(string scope, string envelopeId) { }
    protected virtual void PersistLane(string scope, string laneKey, long head, long tail, long epoch, bool blocked) { }
    protected virtual void DeleteLaneFile(string scope, string laneKey) { }
    protected virtual void PersistOutput(string scope, InboxOutput output) { }
    /// <summary>For a store that keeps the feed: <paramref name="seq"/> comes back through <see cref="RestoreFeeds"/>.</summary>
    protected virtual void PersistOutput(string scope, InboxOutput output, long seq) => PersistOutput(scope, output);
    protected virtual void DeleteOutputFile(string scope, string envelopeId) { }
    /// <summary>Written only when outputs are removed. Until then the highest stored number says where a feed ends.</summary>
    protected virtual void PersistFeed(string scope, long last, IReadOnlyDictionary<string, long> purged) { }
    protected virtual void PersistSecret(string scope, byte[] secret) { }
    protected virtual void DeleteSecretFile(string scope) { }

    private DateTimeOffset Now => InboxEntryCodec.Truncate(Time.GetUtcNow());

    /// <summary>Rebuilds the in-memory index from persisted state (json_dir startup). Claims never survive a restart.</summary>
    protected void Restore(IEnumerable<InboxEntry> entries, IEnumerable<(string Scope, string LaneKey, long Head, long Tail, long Epoch, bool Blocked)> lanes,
        IEnumerable<(string Scope, InboxOutput Output)> outputs, IEnumerable<(string Scope, byte[] Secret)> secrets)
    {
        lock (_gate)
        {
            foreach (var (scope, key, head, tail, epoch, blocked) in lanes)
                _lanes[(scope, key)] = new Lane { Scope = scope, Key = key, Head = head, Tail = tail, Epoch = epoch, Blocked = blocked };
            var all = entries.ToList();
            foreach (var e in all)
            {
                _entries[(e.Scope, e.EnvelopeId)] = e;
                if (InboxStatus.IsOpen(e.Status))
                    _openCounts[e.Scope] = _openCounts.GetValueOrDefault(e.Scope) + 1;
                _receipts[(e.Scope, e.ReceiptIdSha256)] = e.EnvelopeId;
                AddSeq(e);
            }
            // A crash between an admission's entry write and its lane write leaves an open entry without a lane record.
            foreach (var e in all.Where(e => InboxStatus.IsOpen(e.Status)).OrderBy(e => e.LaneSeq))
                if (!_lanes.ContainsKey((e.Scope, e.LaneKey)))
                    _lanes[(e.Scope, e.LaneKey)] = new Lane { Scope = e.Scope, Key = e.LaneKey, Head = e.LaneSeq };
            foreach (var lane in _lanes.Values.ToList())
            {
                // Only a dead head blocks a lane. A crash after the blocked lane was written but before its head was
                // dead-lettered (or after a requeue or delete wrote the head but not the lane) leaves it blocked otherwise.
                if (lane.Blocked && HeadEntry(lane)?.Status != InboxStatus.Dead) lane.Blocked = false;
                lane.Tail = Math.Max(lane.Tail, MaxSeq(lane.Scope, lane.Key));
                while (!lane.Blocked && lane.Head <= lane.Tail && !(HeadEntry(lane) is { } head && InboxStatus.IsOpen(head.Status)))
                    lane.Head++;
                DropIfEmpty(lane);
            }
            foreach (var (scope, output) in outputs)
            {
                _outputs[(scope, output.EnvelopeId)] = output;
                IndexOutput(scope, output);
            }
            foreach (var (scope, secret) in secrets) _secrets[scope] = secret;
        }
    }

    /// <summary>After <see cref="Restore"/>: the numbers of its outputs, and where each feed that lost outputs ends.</summary>
    protected void RestoreFeeds(IEnumerable<(string Scope, string EnvelopeId, long Seq)> numbers, IEnumerable<(string Scope, long Last, Dictionary<string, long> Purged)> ends)
    {
        lock (_gate)
        {
            foreach (var (scope, last, purged) in ends) (FeedFor(scope).Last, FeedFor(scope).Purged) = (last, purged);
            foreach (var (scope, id, seq) in numbers.OrderBy(n => n.Seq))
            {
                var feed = FeedFor(scope);
                feed.Outputs.Add(new(seq, _outputs[(scope, id)]));
                feed.Last = Math.Max(feed.Last, seq);
            }
        }
    }

    private Feed FeedFor(string scope) => _feeds.TryGetValue(scope, out var feed) ? feed : _feeds[scope] = new();

    private void IndexOutput(string scope, InboxOutput output)
    {
        var key = (scope, output.CorrelationId);
        if (!_outputsByCorr.TryGetValue(key, out var list)) _outputsByCorr[key] = list = [];
        list.Add(output);
    }

    private void UnindexOutput(string scope, InboxOutput output)
    {
        var key = (scope, output.CorrelationId);
        if (!_outputsByCorr.TryGetValue(key, out var list)) return;
        list.RemoveAll(o => o.EnvelopeId == output.EnvelopeId);
        if (list.Count == 0) _outputsByCorr.Remove(key);
    }

    private void AddSeq(InboxEntry e)
    {
        var k = (e.Scope, e.LaneKey);
        if (!_seqs.TryGetValue(k, out var seqs)) _seqs[k] = seqs = [];
        seqs[e.LaneSeq] = e.EnvelopeId;
        if (!_maxSeqs.TryGetValue(k, out var cur) || e.LaneSeq > cur) _maxSeqs[k] = e.LaneSeq;
    }

    private void RemoveSeq(InboxEntry e)
    {
        var k = (e.Scope, e.LaneKey);
        if (!_seqs.TryGetValue(k, out var seqs) || !seqs.TryGetValue(e.LaneSeq, out var id) || id != e.EnvelopeId) return;
        seqs.Remove(e.LaneSeq);
        if (seqs.Count == 0)
        {
            _seqs.Remove(k);
            _maxSeqs.Remove(k);
        }
        else if (_maxSeqs.TryGetValue(k, out var cur) && cur == e.LaneSeq)
        {
            _maxSeqs[k] = seqs.Keys.Max();
        }
    }

    private long MaxSeq(string scope, string key) => _maxSeqs.GetValueOrDefault((scope, key));

    /// <summary>The lane record, recreated after every sequence number a retained entry still uses when it was deleted.</summary>
    private Lane LaneFor(string scope, string key)
    {
        if (!_lanes.TryGetValue((scope, key), out var lane))
        {
            var tail = MaxSeq(scope, key);
            _lanes[(scope, key)] = lane = new Lane { Scope = scope, Key = key, Head = tail + 1, Tail = tail };
        }
        return lane;
    }

    private InboxEntry? HeadEntry(Lane lane)
        => _seqs.TryGetValue((lane.Scope, lane.Key), out var seqs) && seqs.TryGetValue(lane.Head, out var id)
            && _entries.TryGetValue((lane.Scope, id), out var e) && e.LaneKey == lane.Key ? e : null;

    /// <summary>Persists first, so a failed write never leaves the cache claiming a state the store does not hold.</summary>
    private void Put(InboxEntry e)
    {
        PersistEntry(e);
        var wasOpen = _entries.TryGetValue((e.Scope, e.EnvelopeId), out var prev) && InboxStatus.IsOpen(prev.Status);
        var isOpen = InboxStatus.IsOpen(e.Status);
        _entries[(e.Scope, e.EnvelopeId)] = e;
        if (wasOpen != isOpen)
            _openCounts[e.Scope] = Math.Max(0, _openCounts.GetValueOrDefault(e.Scope) + (isOpen ? 1 : -1));
    }

    private void SaveLane(Lane lane) => PersistLane(lane.Scope, lane.Key, lane.Head, lane.Tail, lane.Epoch, lane.Blocked);

    /// <summary>Deletes a lane that holds nothing (head past tail), is not blocked, and is not leased.</summary>
    private bool DropIfEmpty(Lane lane)
    {
        if (lane.Head <= lane.Tail || lane.Blocked || lane.ClaimedBy is not null) return false;
        _lanes.Remove((lane.Scope, lane.Key));
        DeleteLaneFile(lane.Scope, lane.Key);
        return true;
    }

    /// <summary>Moves the head past every entry that no longer waits for the lane.</summary>
    private void SkipPassed(Lane lane)
    {
        while (lane.Head <= lane.Tail)
        {
            var e = HeadEntry(lane);
            if (e is not null && e.Status == InboxStatus.Queued) break;
            lane.Head++;
        }
    }

    private void Advance(Lane lane)
    {
        lane.Head++;
        SkipPassed(lane);
        lane.ClaimedBy = null;
        lane.ClaimedUntil = null;
        if (!DropIfEmpty(lane)) SaveLane(lane);
    }

    private long OpenInScope(string scope) => _openCounts.GetValueOrDefault(scope);

    public Task<InboxAdmitResult> TryAdmitAsync(InboxEntry entry, InboxLimits limits, CancellationToken ct = default)
    {
        InboxAdmitResult result;
        lock (_gate)
        {
            var scopeDepth = OpenInScope(entry.Scope);
            if (_entries.TryGetValue((entry.Scope, entry.EnvelopeId), out var existing))
            {
                var decision = existing.Admission.BodySha256 == entry.Admission.BodySha256 ? InboxAdmitDecision.Duplicate : InboxAdmitDecision.Conflict;
                _lanes.TryGetValue((existing.Scope, existing.LaneKey), out var existingLane);
                return Task.FromResult(new InboxAdmitResult(decision, existing,
                    InboxStatus.IsOpen(existing.Status) && existingLane is not null ? existing.LaneSeq - existingLane.Head : -1,
                    existingLane?.Depth ?? 0, scopeDepth));
            }
            var laneDepth = _lanes.TryGetValue((entry.Scope, entry.LaneKey), out var current) ? current.Depth : 0;
            if (laneDepth >= limits.MaxLaneDepth)
                return Task.FromResult(new InboxAdmitResult(InboxAdmitDecision.LaneFull, null, -1, laneDepth, scopeDepth));
            if (scopeDepth >= limits.MaxDepth)
                return Task.FromResult(new InboxAdmitResult(InboxAdmitDecision.ScopeFull, null, -1, laneDepth, scopeDepth));

            var lane = LaneFor(entry.Scope, entry.LaneKey);
            if (lane.Head > lane.Tail) lane.Head = lane.Tail + 1;
            var stored = entry with { LaneSeq = lane.Tail + 1, Status = InboxStatus.Queued, Attempts = 0 };
            try { Put(stored); }
            catch
            {
                DropIfEmpty(lane);
                throw;
            }
            _receipts[(stored.Scope, stored.ReceiptIdSha256)] = stored.EnvelopeId;
            lane.Tail = stored.LaneSeq;
            AddSeq(stored);
            SaveLane(lane);
            result = new InboxAdmitResult(InboxAdmitDecision.Admitted, stored, stored.LaneSeq - lane.Head, lane.Depth, scopeDepth + 1);
        }
        Notify(entry.Scope);
        return Task.FromResult(result);
    }

    private InboxClaim? ClaimLocked(Lane lane, string owner, TimeSpan lease, DateTimeOffset now)
    {
        if (lane.Blocked || lane.Head > lane.Tail) return null;
        if (lane.ClaimedBy is not null && lane.ClaimedUntil > now) return null;
        var head = HeadEntry(lane);
        if (head is null || !InboxStatus.IsOpen(head.Status) || head.NextAttemptAtUtc > now) return null;
        lane.Epoch++;
        lane.ClaimedBy = owner;
        lane.ClaimedUntil = now + lease;
        var leased = head with { Status = InboxStatus.Leased, Attempts = head.Attempts + 1, NextAttemptAtUtc = null };
        Put(leased);
        SaveLane(lane);
        return new InboxClaim(lane.Scope, lane.Key, lane.Head, owner, lane.Epoch, leased);
    }

    public Task<IReadOnlyList<InboxClaim>> ClaimLaneHeadsAsync(string scope, string owner, int max, TimeSpan lease,
        IReadOnlyCollection<string>? excludedTargets = null, CancellationToken ct = default)
    {
        var claims = new List<InboxClaim>();
        if (max <= 0) return Task.FromResult<IReadOnlyList<InboxClaim>>(claims);
        lock (_gate)
        {
            var now = Now;
            var ready = _lanes.Values
                .Where(l => l.Scope == scope && !l.Blocked && l.Head <= l.Tail && (l.ClaimedBy is null || l.ClaimedUntil <= now))
                .Select(l => (Lane: l, Head: HeadEntry(l)))
                .Where(x => x.Head is not null && InboxStatus.IsOpen(x.Head.Status) && !(x.Head.NextAttemptAtUtc > now)
                    && (excludedTargets is null || !excludedTargets.Contains(x.Head.Envelope.Target)))
                .OrderBy(x => x.Head!.NextAttemptAtUtc ?? x.Head.Admission.AdmittedAtUtc)
                .ThenBy(x => x.Head!.Admission.AdmittedAtUtc)
                .Take(max)
                .ToList();
            foreach (var (lane, _) in ready)
                if (ClaimLocked(lane, owner, lease, now) is { } c) claims.Add(c);
        }
        return Task.FromResult<IReadOnlyList<InboxClaim>>(claims);
    }

    public Task<InboxClaim?> TryClaimLaneAsync(string scope, string laneKey, string owner, TimeSpan lease, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult(_lanes.TryGetValue((scope, laneKey), out var lane) ? ClaimLocked(lane, owner, lease, Now) : null);
    }

    private bool Holds(InboxClaim claim, out Lane lane, out InboxEntry head)
    {
        head = null!;
        if (!_lanes.TryGetValue((claim.Scope, claim.LaneKey), out lane!)) return false;
        if (lane.ClaimedBy != claim.Owner || lane.Epoch != claim.Epoch || lane.Head != claim.Seq) return false;
        var h = HeadEntry(lane);
        if (h is null || h.EnvelopeId != claim.Entry.EnvelopeId || h.Status != InboxStatus.Leased) return false;
        head = h;
        return true;
    }

    public Task<bool> RenewAsync(InboxClaim claim, TimeSpan lease, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!Holds(claim, out var lane, out _)) return Task.FromResult(false);
            lane.ClaimedUntil = Now + lease;
            return Task.FromResult(true);
        }
    }

    public Task<bool> TransitionAsync(InboxClaim claim, InboxTransition transition, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!Holds(claim, out var lane, out var head)) return Task.FromResult(false);
            var now = Now;
            switch (transition)
            {
                case InboxTransition.HandOff h:
                    Put(head with { Status = InboxStatus.HandedOff, Outcome = h.Outcome, ExecutedPod = h.ExecutedPod, HandedOffAtUtc = now, LastError = null });
                    Advance(lane);
                    break;
                case InboxTransition.Complete c:
                    Put(head with { Status = InboxStatus.Completed, Outcome = c.Outcome, ExecutedPod = c.ExecutedPod, HandedOffAtUtc = now,
                        CompletedAtUtc = now, ExpiresAtUtc = now + c.Retention, LastError = null });
                    Advance(lane);
                    break;
                case InboxTransition.Fail f:
                    Put(head with { Status = InboxStatus.Failed, Outcome = f.Outcome, OutputsComplete = f.OutputsComplete, LastError = f.Error, CompletedAtUtc = now, ExpiresAtUtc = now + f.Retention });
                    Advance(lane);
                    break;
                case InboxTransition.Retry r:
                    Put(head with { Status = InboxStatus.Queued, NextAttemptAtUtc = InboxEntryCodec.Truncate(r.NextAttemptAtUtc), LastError = r.Error });
                    lane.ClaimedBy = null;
                    lane.ClaimedUntil = null;
                    SaveLane(lane);
                    break;
                case InboxTransition.Dead d:
                    var dead = head with { Status = InboxStatus.Dead, Outcome = InboxOutcome.InternalError, LastError = d.Error, CompletedAtUtc = now, ExpiresAtUtc = now + d.Retention };
                    if (d.BlockLane)
                    {
                        // The blocked lane is written before the dead entry: a crash in between leaves a blocked lane
                        // whose head is still open, which Restore unblocks so the head is dead-lettered again.
                        lane.Blocked = true;
                        try
                        {
                            SaveLane(lane);
                            Put(dead);
                        }
                        catch
                        {
                            lane.Blocked = false;
                            throw;
                        }
                        lane.ClaimedBy = null;
                        lane.ClaimedUntil = null;
                    }
                    else
                    {
                        Put(dead);
                        Advance(lane);
                    }
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(transition));
            }
        }
        Notify(claim.Scope);
        return Task.FromResult(true);
    }

    public Task ReleaseAsync(InboxClaim claim, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!Holds(claim, out var lane, out var head)) return Task.CompletedTask;
            Put(head with { Status = InboxStatus.Queued });
            lane.ClaimedBy = null;
            lane.ClaimedUntil = null;
            SaveLane(lane);
        }
        Notify(claim.Scope);
        return Task.CompletedTask;
    }

    public Task<bool> CompleteAsync(string scope, string envelopeId, bool outputsComplete, TimeSpan retention, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue((scope, envelopeId), out var e) || e.Status != InboxStatus.HandedOff) return Task.FromResult(false);
            var now = Now;
            Put(e with { Status = InboxStatus.Completed, OutputsComplete = outputsComplete, NextAttemptAtUtc = null, CompletedAtUtc = now, ExpiresAtUtc = now + retention });
            return Task.FromResult(true);
        }
    }

    public Task<bool> RenewHandoffAsync(string scope, string envelopeId, TimeSpan lease, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue((scope, envelopeId), out var e) || e.Status != InboxStatus.HandedOff) return Task.FromResult(false);
            Put(e with { NextAttemptAtUtc = Now + lease });
            return Task.FromResult(true);
        }
    }

    public Task<InboxEntry?> GetAsync(string scope, string envelopeId, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_entries.GetValueOrDefault((scope, envelopeId)));
    }

    public Task<InboxEntry?> FindByReceiptAsync(string scope, string receiptIdSha256, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult(_receipts.TryGetValue((scope, receiptIdSha256), out var id) ? _entries.GetValueOrDefault((scope, id)) : null);
    }

    public Task<long?> LanePositionAsync(string scope, string envelopeId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue((scope, envelopeId), out var e) || !InboxStatus.IsOpen(e.Status)
                || !_lanes.TryGetValue((scope, e.LaneKey), out var lane)) return Task.FromResult<long?>(null);
            return Task.FromResult<long?>(e.LaneSeq - lane.Head);
        }
    }

    public Task<InboxStats> StatsAsync(string scope, int topLanes = 10, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var now = Now;
            var inScope = _entries.Values.Where(e => e.Scope == scope).ToList();
            var open = inScope.Where(e => InboxStatus.IsOpen(e.Status)).ToList();
            var oldest = open.Count == 0 ? 0 : Math.Max(0, (now - open.Min(e => e.Admission.AdmittedAtUtc)).TotalSeconds);
            var top = _lanes.Values.Where(l => l.Scope == scope && l.Depth > 0)
                .OrderByDescending(l => l.Depth).ThenBy(l => l.Key, StringComparer.Ordinal).Take(topLanes)
                .Select(l => new InboxLaneDepth(l.Key, l.Depth)).ToList();
            return Task.FromResult(new InboxStats(open.Count, oldest,
                inScope.Count(e => e.Status == InboxStatus.HandedOff), inScope.Count(e => e.Status == InboxStatus.Dead), top,
                _lanes.Keys.Count(k => k.Scope == scope)));
        }
    }

    public Task<InboxPage> ListAsync(string scope, string? status, string? cursor, int limit, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var page = _entries.Values
                .Where(e => e.Scope == scope && (status is null || e.Status == status)
                    && (cursor is null || string.CompareOrdinal(e.EnvelopeId, cursor) > 0))
                .OrderBy(e => e.EnvelopeId, StringComparer.Ordinal)
                .Take(limit + 1)
                .ToList();
            var next = page.Count > limit ? page[limit - 1].EnvelopeId : null;
            return Task.FromResult(new InboxPage(page.Take(limit).ToList(), next));
        }
    }

    public Task<bool> RequeueAsync(string scope, string envelopeId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue((scope, envelopeId), out var e) || e.Status != InboxStatus.Dead) return Task.FromResult(false);
            var lane = LaneFor(scope, e.LaneKey);
            if (lane.Blocked && lane.Head == e.LaneSeq)
            {
                Put(e with { Status = InboxStatus.Queued, Attempts = 0, NextAttemptAtUtc = null, Outcome = null, CompletedAtUtc = null, ExpiresAtUtc = null });
                lane.Blocked = false;
            }
            else
            {
                RemoveSeq(e);
                if (lane.Head > lane.Tail) lane.Head = lane.Tail + 1;
                lane.Tail++;
                var requeued = e with { LaneSeq = lane.Tail, Status = InboxStatus.Queued, Attempts = 0, NextAttemptAtUtc = null, Outcome = null, CompletedAtUtc = null, ExpiresAtUtc = null };
                Put(requeued);
                AddSeq(requeued);
            }
            SaveLane(lane);
        }
        Notify(scope);
        return Task.FromResult(true);
    }

    public Task<bool> CancelAsync(string scope, string envelopeId, TimeSpan retention, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue((scope, envelopeId), out var e) || e.Status != InboxStatus.Queued) return Task.FromResult(false);
            var lane = LaneFor(scope, e.LaneKey);
            if (lane.Head == e.LaneSeq && lane.ClaimedBy is not null && lane.ClaimedUntil > Now) return Task.FromResult(false);
            var now = Now;
            Put(e with { Status = InboxStatus.Cancelled, CompletedAtUtc = now, ExpiresAtUtc = now + retention });
            if (lane.Head == e.LaneSeq) Advance(lane);
        }
        Notify(scope);
        return Task.FromResult(true);
    }

    public Task<bool> DeleteAsync(string scope, string envelopeId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue((scope, envelopeId), out var e) || !InboxStatus.IsTerminal(e.Status)) return Task.FromResult(false);
            RemoveLocked(e);
            if (_lanes.TryGetValue((scope, e.LaneKey), out var lane) && lane.Blocked && lane.Head == e.LaneSeq)
            {
                lane.Blocked = false;
                Advance(lane);
            }
        }
        Notify(scope);
        return Task.FromResult(true);
    }

    private void RemoveLocked(InboxEntry e)
    {
        UnindexEntry(e);
        DeleteEntryFile(e.Scope, e.EnvelopeId);
    }

    private void UnindexEntry(InboxEntry e)
    {
        if (_entries.Remove((e.Scope, e.EnvelopeId), out var removed) && InboxStatus.IsOpen(removed.Status))
            _openCounts[e.Scope] = Math.Max(0, _openCounts.GetValueOrDefault(e.Scope) - 1);
        _receipts.Remove((e.Scope, e.ReceiptIdSha256));
        RemoveSeq(e);
    }

    public Task AppendOutputAsync(string scope, InboxOutput output, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_outputs.ContainsKey((scope, output.EnvelopeId))) return Task.CompletedTask;
            var feed = FeedFor(scope);
            PersistOutput(scope, output, feed.Last + 1);
            _outputs[(scope, output.EnvelopeId)] = output;
            IndexOutput(scope, output);
            feed.Outputs.Add(new(++feed.Last, output));
        }
        return Task.CompletedTask;
    }

    public Task<InboxOutputPage> ListOutputsAfterAsync(string scope, long? after, int limit, string? msgType = null, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        lock (_gate)
        {
            if (!_feeds.TryGetValue(scope, out var feed)) return Task.FromResult(new InboxOutputPage([], 0, false, after > 0));
            if (after is not { } from) return Task.FromResult(new InboxOutputPage([], feed.Last, false, false));
            // A place this feed never reached comes from data that was since restored from an older copy.
            if (from > feed.Last) return Task.FromResult(new InboxOutputPage([], feed.Last, false, true));
            var (low, high) = (0, feed.Outputs.Count);
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (feed.Outputs[middle].Seq <= from) low = middle + 1;
                else high = middle;
            }
            var page = new List<NumberedOutput>();
            var (more, length) = (false, 0L);
            for (; low < feed.Outputs.Count && !more; low++)
            {
                if (msgType is not null && feed.Outputs[low].Output.MsgType != msgType) continue;
                if (page.Count == limit || length >= InboxOutputPage.MaxLength) more = true;
                else
                {
                    page.Add(feed.Outputs[low]);
                    length += InboxEntryCodec.SerializeOutput(feed.Outputs[low].Output).Length;
                }
            }
            var purged = msgType is null ? feed.Purged.Values.DefaultIfEmpty().Max() : feed.Purged.GetValueOrDefault(msgType);
            return Task.FromResult(new InboxOutputPage(page, more ? page[^1].Seq : feed.Last, more, from < purged));
        }
    }

    public Task<IReadOnlyList<InboxOutput>> ListOutputsAsync(string scope, string correlationId, DateTimeOffset since, CancellationToken ct = default)
    {
        var from = InboxEntryCodec.Truncate(since);
        lock (_gate)
        {
            if (!_outputsByCorr.TryGetValue((scope, correlationId), out var list) || list.Count == 0)
                return Task.FromResult<IReadOnlyList<InboxOutput>>([]);
            var matched = new List<InboxOutput>(list.Count);
            for (int i = 0; i < list.Count; i++)
                if (list[i].EmittedAtUtc >= from) matched.Add(list[i]);
            if (matched.Count > 1)
                matched.Sort((a, b) =>
                {
                    var c = a.EmittedAtUtc.CompareTo(b.EmittedAtUtc);
                    return c != 0 ? c : StringComparer.Ordinal.Compare(a.EnvelopeId, b.EnvelopeId);
                });
            return Task.FromResult<IReadOnlyList<InboxOutput>>(matched);
        }
    }

    public Task<int> SweepHandedOffAsync(string scope, TimeSpan olderThan, TimeSpan retention, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var now = Now;
            var stuck = _entries.Values.Where(e => e.Scope == scope && e.Status == InboxStatus.HandedOff && e.HandedOffAtUtc <= now - olderThan
                && !(e.NextAttemptAtUtc > now)).ToList();
            foreach (var e in stuck)
                Put(e with { Status = InboxStatus.Completed, OutputsComplete = false, NextAttemptAtUtc = null, CompletedAtUtc = now, ExpiresAtUtc = now + retention });
            return Task.FromResult(stuck.Count);
        }
    }

    public Task<int> PurgeExpiredAsync(TimeSpan outputRetention, int max, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var now = Now;
            var expired = _entries.Values
                .Where(e => InboxStatus.IsTerminal(e.Status) && e.ExpiresAtUtc <= now
                    && !(e.Status == InboxStatus.Dead && _lanes.TryGetValue((e.Scope, e.LaneKey), out var l) && l.Blocked && l.Head == e.LaneSeq))
                .Take(max).ToList();
            foreach (var e in expired) RemoveLocked(e);
            var oldOutputs = _outputs.Where(kv => kv.Value.EmittedAtUtc <= now - outputRetention).Take(Math.Max(0, max - expired.Count)).ToList();
            var ids = oldOutputs.Select(o => o.Key).ToHashSet();
            foreach (var scope in ids.Select(k => k.Scope).Distinct())
            {
                if (!_feeds.TryGetValue(scope, out var feed)) continue;
                var gone = feed.Outputs.Where(o => ids.Contains((scope, o.Output.EnvelopeId))).ToList();
                if (gone.Count == 0) continue;
                var purged = new Dictionary<string, long>(feed.Purged, StringComparer.Ordinal);
                foreach (var o in gone) purged[o.Output.MsgType] = Math.Max(purged.GetValueOrDefault(o.Output.MsgType), o.Seq);
                // Before the files go: a restart in between must not hand out their numbers again, or call the gap complete.
                PersistFeed(scope, feed.Last, purged);
                feed.Purged = purged;
                feed.Outputs.RemoveAll(o => ids.Contains((scope, o.Output.EnvelopeId)));
            }
            foreach (var (key, val) in oldOutputs)
            {
                _outputs.Remove(key);
                UnindexOutput(key.Scope, val);
                DeleteOutputFile(key.Scope, key.EnvelopeId);
            }
            return Task.FromResult(expired.Count + oldOutputs.Count);
        }
    }

    protected virtual void DeleteScopeFiles(string scope, IEnumerable<string> entries, IEnumerable<string> lanes,
        IEnumerable<string> outputs)
    {
        foreach (var id in entries) DeleteEntryFile(scope, id);
        foreach (var key in lanes) DeleteLaneFile(scope, key);
        foreach (var id in outputs) DeleteOutputFile(scope, id);
        if (_secrets.ContainsKey(scope)) DeleteSecretFile(scope);
    }

    public Task<int> DeleteScopeAsync(string scope, CancellationToken ct = default)
    {
        int open;
        lock (_gate)
        {
            var entries = _entries.Values.Where(e => e.Scope == scope).ToList();
            var lanes = _lanes.Keys.Where(k => k.Scope == scope).ToList();
            var outputs = _outputs.Keys.Where(k => k.Scope == scope).ToList();
            // Keep every key indexed until all durable deletes succeed. Retrying a partial purge is idempotent.
            DeleteScopeFiles(scope, entries.Select(e => e.EnvelopeId), lanes.Select(k => k.LaneKey), outputs.Select(k => k.EnvelopeId));
            open = entries.Count(e => InboxStatus.IsOpen(e.Status));
            foreach (var e in entries) UnindexEntry(e);
            _openCounts.Remove(scope);
            foreach (var key in lanes) _lanes.Remove(key);
            foreach (var key in _seqs.Keys.Where(k => k.Scope == scope).ToList())
            {
                _seqs.Remove(key);
                _maxSeqs.Remove(key);
            }
            foreach (var key in outputs) _outputs.Remove(key);
            foreach (var key in _outputsByCorr.Keys.Where(k => k.Scope == scope).ToList()) _outputsByCorr.Remove(key);
            _feeds.Remove(scope);
            _secrets.Remove(scope);
        }
        Notify(scope);
        return Task.FromResult(open);
    }

    public Task<byte[]> GetScopeSecretAsync(string scope, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_secrets.TryGetValue(scope, out var secret))
            {
                secret = RandomNumberGenerator.GetBytes(32);
                PersistSecret(scope, secret);
                _secrets[scope] = secret;
            }
            return Task.FromResult(secret);
        }
    }

    public Task StartWakeupListenerAsync(Action<string> onReady, CancellationToken ct = default)
    {
        lock (_listeners) _listeners.Add(onReady);
        if (ct.CanBeCanceled) ct.Register(() => { lock (_listeners) _listeners.Remove(onReady); });
        return Task.CompletedTask;
    }

    private void Notify(string scope)
    {
        Action<string>[] snapshot;
        lock (_listeners) snapshot = [.. _listeners];
        foreach (var cb in snapshot)
        {
            try { cb(scope); } catch { }
        }
    }
}

/// <summary>Process-local inbox (`[actors] backend = "in_memory"`): strict FIFO lanes, not durable across restarts.</summary>
public sealed class InMemoryInboxStore(TimeProvider? timeProvider = null) : LocalInboxStore(timeProvider)
{
    public override string Capabilities => $"single-process;push-wakeup;fifo:strict;{IInboxStore.OrderedOutputs}";
}

/// <summary>
/// Single-writer durable inbox under <c>&lt;actors path&gt;/_inbox/</c> (`[actors] backend = "json_dir"`). Each entry,
/// lane, output, and scope secret is one file written atomically (temp file + rename); lanes are reconciled from the
/// entries on startup, so a crash between an entry write and its lane write loses nothing.
/// </summary>
public sealed class JsonDirInboxStore : LocalInboxStore
{
    private readonly string _root;

    public override string Capabilities => $"durable;single-writer;push-wakeup;fifo:strict;{IInboxStore.OrderedOutputs}";

    public JsonDirInboxStore(string directory, TimeProvider? timeProvider = null) : base(timeProvider)
    {
        _root = Path.GetFullPath(directory);
        foreach (var sub in new[] { "entries", "lanes", "outputs", "feeds", "secrets" })
            Directory.CreateDirectory(Path.Combine(_root, sub));

        var entries = Directory.EnumerateFiles(Path.Combine(_root, "entries"), "*.json")
            .Select(f => InboxEntryCodec.Parse(AtomicFileIO.ReadAllText(f))).ToList();
        var lanes = Directory.EnumerateFiles(Path.Combine(_root, "lanes"), "*.json").Select(f =>
        {
            using var doc = JsonDocument.Parse(AtomicFileIO.ReadAllText(f));
            var r = doc.RootElement;
            return (r.GetProperty("scope").GetString()!, r.GetProperty("laneKey").GetString()!, r.GetProperty("head").GetInt64(),
                r.GetProperty("tail").GetInt64(), r.GetProperty("epoch").GetInt64(), r.GetProperty("blocked").GetBoolean());
        }).ToList();
        var outputs = Directory.EnumerateFiles(Path.Combine(_root, "outputs"), "*.json").Select(f =>
        {
            using var doc = JsonDocument.Parse(AtomicFileIO.ReadAllText(f));
            return (Scope: doc.RootElement.GetProperty("scope").GetString()!, Output: InboxEntryCodec.ParseOutput(doc.RootElement.GetProperty("output").GetRawText()),
                Seq: doc.RootElement.TryGetProperty("seq", out var seq) ? seq.GetInt64() : (long?)null);
        }).ToList();
        var feeds = Directory.EnumerateFiles(Path.Combine(_root, "feeds"), "*.json").Select(f =>
        {
            using var doc = JsonDocument.Parse(AtomicFileIO.ReadAllText(f));
            return (doc.RootElement.GetProperty("scope").GetString()!, doc.RootElement.GetProperty("last").GetInt64(),
                doc.RootElement.GetProperty("purged").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt64(), StringComparer.Ordinal));
        }).ToList();
        var secrets = Directory.EnumerateFiles(Path.Combine(_root, "secrets"), "*.json").Select(f =>
        {
            using var doc = JsonDocument.Parse(AtomicFileIO.ReadAllText(f));
            return (doc.RootElement.GetProperty("scope").GetString()!, Convert.FromBase64String(doc.RootElement.GetProperty("secret").GetString()!));
        }).ToList();
        Restore(entries, lanes, outputs.Select(o => (o.Scope, o.Output)), secrets);
        RestoreFeeds(outputs.Where(o => o.Seq is not null).Select(o => (o.Scope, o.Output.EnvelopeId, o.Seq!.Value)), feeds);
    }

    private string FileFor(string kind, params string[] identity)
        => Path.Combine(_root, kind, InboxEntryCodec.Sha256Hex(Core.IngressLane.EncodeLengthPrefixed(identity))[..40] + ".json");

    protected override void DeleteScopeFiles(string scope, IEnumerable<string> entries, IEnumerable<string> lanes,
        IEnumerable<string> outputs)
    {
        foreach (var id in entries) AtomicFileIO.Delete(FileFor("entries", scope, id));
        foreach (var key in lanes) AtomicFileIO.Delete(FileFor("lanes", scope, key));
        foreach (var id in outputs) AtomicFileIO.Delete(FileFor("outputs", scope, id));
        AtomicFileIO.Delete(FileFor("feeds", scope));
        AtomicFileIO.Delete(FileFor("secrets", scope));
    }

    private static void WriteAtomic(string path, string json) => AtomicFileIO.WriteAllText(path, json, flush: false);

    protected override void PersistEntry(InboxEntry entry)
        => WriteAtomic(FileFor("entries", entry.Scope, entry.EnvelopeId), InboxEntryCodec.Serialize(entry));

    protected override void DeleteEntryFile(string scope, string envelopeId)
    {
        try { AtomicFileIO.Delete(FileFor("entries", scope, envelopeId)); } catch (IOException) { }
    }

    protected override void PersistLane(string scope, string laneKey, long head, long tail, long epoch, bool blocked)
        => WriteAtomic(FileFor("lanes", scope, laneKey), new JsonObject
        {
            ["scope"] = scope, ["laneKey"] = laneKey, ["head"] = head, ["tail"] = tail, ["epoch"] = epoch, ["blocked"] = blocked
        }.ToJsonString());

    protected override void DeleteLaneFile(string scope, string laneKey)
    {
        try { AtomicFileIO.Delete(FileFor("lanes", scope, laneKey)); } catch (IOException) { }
    }

    protected override void PersistOutput(string scope, InboxOutput output, long seq)
        => WriteAtomic(FileFor("outputs", scope, output.EnvelopeId), new JsonObject
        {
            ["scope"] = scope, ["seq"] = seq, ["output"] = JsonNode.Parse(InboxEntryCodec.SerializeOutput(output))
        }.ToJsonString());

    protected override void PersistFeed(string scope, long last, IReadOnlyDictionary<string, long> purged)
        => WriteAtomic(FileFor("feeds", scope), new JsonObject { ["scope"] = scope, ["last"] = last, ["purged"] = JsonSerializer.SerializeToNode(purged) }.ToJsonString());

    protected override void DeleteOutputFile(string scope, string envelopeId)
    {
        try { AtomicFileIO.Delete(FileFor("outputs", scope, envelopeId)); } catch (IOException) { }
    }

    protected override void PersistSecret(string scope, byte[] secret)
        => WriteAtomic(FileFor("secrets", scope), new JsonObject
        {
            ["scope"] = scope, ["secret"] = Convert.ToBase64String(secret)
        }.ToJsonString());

    protected override void DeleteSecretFile(string scope)
    {
        try { AtomicFileIO.Delete(FileFor("secrets", scope)); } catch (IOException) { }
    }
}
