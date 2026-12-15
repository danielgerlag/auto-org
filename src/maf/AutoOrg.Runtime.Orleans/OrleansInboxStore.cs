using System.Collections.Concurrent;
using AutoOrg.Runtime;
using Orleans;

namespace AutoOrg.Runtime.Orleans;

/// <summary>
/// The durable ingress inbox on Orleans grains, behind the same <see cref="IInboxStore"/> contract as every other
/// backend so <see cref="IngressInbox"/> and the HTTP contract are unchanged. Admission goes through the receipt grain
/// (dedup by body hash) to the lane grain (exact lane depth, FIFO). Lanes drain themselves (<c>self-drain</c>): the
/// claim/lease half of the contract is inert, and the single lane activation stands in for the lease. Scope depth is
/// soft (the scope grain's cached gauge plus local admissions, refreshed about once a second).
/// </summary>
/// <remarks>
/// The admin list covers open entries (from the lanes) and dead ones (from the scope's dead index); completed, failed,
/// and cancelled receipts stay readable by receipt id until retention but are not enumerable. Retention runs on each
/// receipt's reminder and on each correlation's output-log reminder, so <see cref="PurgeExpiredAsync"/> and the handed-off sweep have nothing to do.
/// </remarks>
public sealed class OrleansInboxStore(IGrainFactory grains, OrleansInboxSettings settings) : IInboxStore
{
    private static readonly TimeSpan DepthRefresh = TimeSpan.FromSeconds(1);

    private readonly ConcurrentDictionary<string, (long Depth, DateTimeOffset At)> _depth = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte[]> _secrets = new(StringComparer.Ordinal);

    public string Capabilities => "durable;multi-writer;self-drain;fifo:strict";
    /// <summary>Sync waiters poll their receipt grain at this interval.</summary>
    public TimeSpan SafetyReconcileInterval => TimeSpan.FromMilliseconds(100);

    private IIngressReceiptGrain Receipt(string scope, string envelopeId) => grains.GetGrain<IIngressReceiptGrain>(OrleansInboxKeys.Join(scope, envelopeId));
    private IIngressLaneGrain Lane(string scope, string laneKey) => grains.GetGrain<IIngressLaneGrain>(OrleansInboxKeys.Join(scope, laneKey));
    private IIngressScopeGrain ScopeGrain(string scope) => grains.GetGrain<IIngressScopeGrain>(scope);

    private static InboxEntry? Parse(string? json) => json is null ? null : InboxEntryCodec.Parse(json);

    private async Task<long> SoftDepthAsync(string scope)
    {
        var now = DateTimeOffset.UtcNow;
        if (_depth.TryGetValue(scope, out var cached) && now - cached.At < DepthRefresh) return cached.Depth;
        var stats = await ScopeGrain(scope).GetStatsAsync(0).ConfigureAwait(false);
        _depth[scope] = (stats.Depth, now);
        return stats.Depth;
    }

    public async Task<InboxAdmitResult> TryAdmitAsync(InboxEntry entry, InboxLimits limits, CancellationToken ct = default)
    {
        var receipt = Receipt(entry.Scope, entry.EnvelopeId);
        var scopeDepth = await SoftDepthAsync(entry.Scope).ConfigureAwait(false);
        // A full scope still answers duplicates with their receipt.
        if (scopeDepth >= limits.MaxDepth && await receipt.GetAsync().ConfigureAwait(false) is null)
            return new InboxAdmitResult(InboxAdmitDecision.ScopeFull, null, -1, 0, scopeDepth);
        var reply = await receipt.AdmitAsync(InboxEntryCodec.Serialize(entry), limits.MaxLaneDepth).ConfigureAwait(false);
        var decision = (InboxAdmitDecision)reply.Decision;
        if (decision == InboxAdmitDecision.Admitted)
        {
            _depth.AddOrUpdate(entry.Scope, _ => (1, DateTimeOffset.MinValue), (_, c) => (c.Depth + 1, c.At));
            scopeDepth++;
        }
        return new InboxAdmitResult(decision, Parse(reply.EntryJson), reply.LanePosition, reply.LaneDepth, scopeDepth);
    }

    public Task<IReadOnlyList<InboxClaim>> ClaimLaneHeadsAsync(string scope, string owner, int max, TimeSpan lease,
        IReadOnlyCollection<string>? excludedTargets = null, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<InboxClaim>>([]);

    public Task<InboxClaim?> TryClaimLaneAsync(string scope, string laneKey, string owner, TimeSpan lease, CancellationToken ct = default)
        => Task.FromResult<InboxClaim?>(null);

    public Task<bool> RenewAsync(InboxClaim claim, TimeSpan lease, CancellationToken ct = default) => Task.FromResult(false);
    public Task<bool> TransitionAsync(InboxClaim claim, InboxTransition transition, CancellationToken ct = default) => Task.FromResult(false);
    public Task ReleaseAsync(InboxClaim claim, CancellationToken ct = default) => Task.CompletedTask;
    public Task<bool> CompleteAsync(string scope, string envelopeId, bool outputsComplete, TimeSpan retention, CancellationToken ct = default)
        => Receipt(scope, envelopeId).CompleteAsync(outputsComplete, retention);

    public Task<bool> RenewHandoffAsync(string scope, string envelopeId, TimeSpan lease, CancellationToken ct = default)
        => Task.FromResult(false);

    public async Task<InboxEntry?> GetAsync(string scope, string envelopeId, CancellationToken ct = default)
        => Parse(await Receipt(scope, envelopeId).GetAsync().ConfigureAwait(false));

    public async Task<InboxEntry?> FindByReceiptAsync(string scope, string receiptIdSha256, CancellationToken ct = default)
    {
        var envelopeId = await grains.GetGrain<IIngressReceiptIndexGrain>(OrleansInboxKeys.Join(scope, receiptIdSha256)).GetAsync().ConfigureAwait(false);
        return envelopeId is null ? null : await GetAsync(scope, envelopeId, ct).ConfigureAwait(false);
    }

    public async Task<long?> LanePositionAsync(string scope, string envelopeId, CancellationToken ct = default)
    {
        var entry = await GetAsync(scope, envelopeId, ct).ConfigureAwait(false);
        return entry is not null && InboxStatus.IsOpen(entry.Status)
            ? await Lane(scope, entry.LaneKey).PositionAsync(envelopeId).ConfigureAwait(false)
            : null;
    }

    public async Task<InboxStats> StatsAsync(string scope, int topLanes = 10, CancellationToken ct = default)
    {
        var s = await ScopeGrain(scope).GetStatsAsync(topLanes).ConfigureAwait(false);
        _depth[scope] = (s.Depth, DateTimeOffset.UtcNow);
        var oldest = s.OldestAdmittedUtcTicks > 0 ? Math.Max(0, (DateTimeOffset.UtcNow - new DateTimeOffset(s.OldestAdmittedUtcTicks, TimeSpan.Zero)).TotalSeconds) : 0;
        return new InboxStats(s.Depth, oldest, 0, s.Dead, s.TopLaneKeys.Zip(s.TopLaneDepths, (k, d) => new InboxLaneDepth(k, d)).ToList(), s.Lanes);
    }

    public async Task<InboxPage> ListAsync(string scope, string? status, string? cursor, int limit, CancellationToken ct = default)
    {
        var found = new Dictionary<string, InboxEntry>(StringComparer.Ordinal);
        if (status is null || InboxStatus.IsOpen(status) || status == InboxStatus.Dead)
            foreach (var laneKey in await ScopeGrain(scope).ListLanesAsync().ConfigureAwait(false))
                foreach (var json in await Lane(scope, laneKey).ListAsync().ConfigureAwait(false))
                {
                    // The lane's status, with the payload its receipt keeps.
                    var e = InboxEntryCodec.Parse(json);
                    found[e.EnvelopeId] = Parse(await Receipt(scope, e.EnvelopeId).GetAsync().ConfigureAwait(false)) is { } stored && stored.EnvelopeId == e.EnvelopeId
                        ? e with { Envelope = stored.Envelope }
                        : e;
                }
        if (status is null || status == InboxStatus.Dead)
            foreach (var id in await ScopeGrain(scope).ListDeadAsync().ConfigureAwait(false))
                if (await GetAsync(scope, id, ct).ConfigureAwait(false) is { } e)
                    found[e.EnvelopeId] = e;
        var page = found.Values
            .Where(e => (status is null || e.Status == status) && (cursor is null || string.CompareOrdinal(e.EnvelopeId, cursor) > 0))
            .OrderBy(e => e.EnvelopeId, StringComparer.Ordinal)
            .Take(limit + 1)
            .ToList();
        var next = page.Count > limit ? page[limit - 1].EnvelopeId : null;
        return new InboxPage(page.Take(limit).ToList(), next);
    }

    public Task<bool> RequeueAsync(string scope, string envelopeId, CancellationToken ct = default) => Receipt(scope, envelopeId).RequeueAsync();
    public Task<bool> CancelAsync(string scope, string envelopeId, TimeSpan retention, CancellationToken ct = default) => Receipt(scope, envelopeId).CancelAsync(retention);
    public Task<bool> DeleteAsync(string scope, string envelopeId, CancellationToken ct = default) => Receipt(scope, envelopeId).DeleteAsync();

    public Task AppendOutputAsync(string scope, InboxOutput output, CancellationToken ct = default)
        => grains.GetGrain<IIngressOutputGrain>(OrleansInboxKeys.Join(scope, output.CorrelationId))
            .AppendAsync(output.EnvelopeId, output.EmittedAtUtc.UtcTicks, InboxEntryCodec.SerializeOutput(output), settings.Options.DedupRetention);

    public async Task<IReadOnlyList<InboxOutput>> ListOutputsAsync(string scope, string correlationId, DateTimeOffset since, CancellationToken ct = default)
    {
        var list = await grains.GetGrain<IIngressOutputGrain>(OrleansInboxKeys.Join(scope, correlationId))
            .ListAsync(InboxEntryCodec.Truncate(since).UtcTicks).ConfigureAwait(false);
        return list.Select(InboxEntryCodec.ParseOutput).ToList();
    }

    public Task<int> SweepHandedOffAsync(string scope, TimeSpan olderThan, TimeSpan retention, CancellationToken ct = default) => Task.FromResult(0);
    public Task<int> PurgeExpiredAsync(TimeSpan outputRetention, int max, CancellationToken ct = default) => Task.FromResult(0);

    public Task<int> DeleteScopeAsync(string scope, CancellationToken ct = default)
        => throw new NotSupportedException("An Orleans cluster hosts one org; its inbox scope is never deleted.");

    public async Task<byte[]> GetScopeSecretAsync(string scope, CancellationToken ct = default)
    {
        if (_secrets.TryGetValue(scope, out var cached)) return cached;
        var secret = await ScopeGrain(scope).GetSecretAsync().ConfigureAwait(false);
        return _secrets.GetOrAdd(scope, secret);
    }

    public Task StartWakeupListenerAsync(Action<string> onReady, CancellationToken ct = default) => Task.CompletedTask;
}
