using System.Collections.Concurrent;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Orleans;
using Microsoft.AspNetCore.Http;
using Orleans;
using Orleans.Runtime;
using Orleans.Storage;

namespace AutoOrg.Server;

/// <summary>
/// <see cref="IDeferredApprovalStore"/> over partitioned per-gate <see cref="IOrgApprovalGateGrain"/> activations
/// and fixed <see cref="IOrgApprovalShardGrain"/> index shards, so park and decide scale horizontally across silos
/// and approved decisions commit as a durable outbox before delivery.
/// </summary>
internal sealed class OrleansDeferredApprovalStore(IGrainFactory grains) : IDeferredApprovalStore
{
    private readonly ConcurrentDictionary<string, byte> _migratedScopes = new(StringComparer.Ordinal);

    public bool CommitsDecisionBeforeDelivery => true;

    private IOrgApprovalGateGrain Gate(string scope, string requestId)
        => grains.GetGrain<IOrgApprovalGateGrain>(OrgApprovalShards.GateKey(scope, requestId));

    private IOrgApprovalShardGrain Shard(string scope, int index)
        => grains.GetGrain<IOrgApprovalShardGrain>(OrgApprovalShards.ShardKey(scope, index));

    private async Task EnsureLegacyMigratedAsync(string scope)
    {
        if (_migratedScopes.ContainsKey(scope)) return;
        await grains.GetGrain<IOrgApprovalInboxGrain>(scope).MigrateToPartitionedAsync().ConfigureAwait(false);
        _migratedScopes.TryAdd(scope, 0);
    }

    public Task UpsertAsync(DeferredApprovalRecord record, CancellationToken ct)
        => Gate(record.Scope, record.RequestId).UpsertAsync(ToDto(record));

    public async Task<IReadOnlyList<DeferredApprovalRecord>> ListAsync(string scope, CancellationToken ct)
    {
        await EnsureLegacyMigratedAsync(scope).ConfigureAwait(false);

        // Snapshot IDs from shards first, then hydrate gate grains outside the shard turn to prevent deadlock cycles.
        var shardTasks = new Task<List<string>>[OrgApprovalShards.ShardCount];
        for (var i = 0; i < OrgApprovalShards.ShardCount; i++)
            shardTasks[i] = Shard(scope, i).ListIdsAsync();
        var shardIds = await Task.WhenAll(shardTasks).ConfigureAwait(false);

        var items = new List<(int ShardIndex, string RequestId)>();
        for (var i = 0; i < shardIds.Length; i++)
            foreach (var id in shardIds[i])
                items.Add((i, id));

        if (items.Count == 0) return [];

        var fetched = await Task.WhenAll(items.Select(async item =>
            (item.ShardIndex, item.RequestId, Gate: await Gate(scope, item.RequestId).GetPendingAsync().ConfigureAwait(false)))).ConfigureAwait(false);

        var pending = new List<PendingApprovalGateDto>(fetched.Length);
        Dictionary<int, List<string>>? staleByShard = null;
        foreach (var (shardIndex, requestId, gate) in fetched)
        {
            if (gate is not null) pending.Add(gate);
            else
            {
                staleByShard ??= new Dictionary<int, List<string>>();
                if (!staleByShard.TryGetValue(shardIndex, out var list))
                    staleByShard[shardIndex] = list = [];
                list.Add(requestId);
            }
        }

        if (staleByShard is { Count: > 0 })
        {
            var pruneTasks = staleByShard.Select(async kv =>
            {
                try { await Shard(scope, kv.Key).RemoveManyAsync(kv.Value).ConfigureAwait(false); }
                catch { /* lazy prune is best-effort */ }
            });
            await Task.WhenAll(pruneTasks).ConfigureAwait(false);
        }

        return pending
            .OrderBy(g => g.RequestedAt)
            .ThenBy(g => g.RequestId, StringComparer.Ordinal)
            .Select(g => FromDto(scope, g))
            .ToList();
    }

    public async Task<IReadOnlyList<DeferredApprovalRecord>> ListExpiredAsync(string scope, DateTimeOffset now, CancellationToken ct)
    {
        var pending = await ListAsync(scope, ct).ConfigureAwait(false);
        return pending
            .Where(g => !g.Resolving && g.ExpiresAt is { } exp && now >= exp)
            .OrderBy(g => g.ExpiresAt)
            .ToList();
    }

    public async Task<DeferredApprovalRecord?> FindAsync(string scope, string requestId, CancellationToken ct)
    {
        await EnsureLegacyMigratedAsync(scope).ConfigureAwait(false);
        return await Gate(scope, requestId).FindAsync().ConfigureAwait(false) is { } g ? FromDto(scope, g) : null;
    }

    public async Task<DeferredApprovalRecord?> TryClaimAsync(string scope, string requestId, bool approved, CancellationToken ct)
    {
        await EnsureLegacyMigratedAsync(scope).ConfigureAwait(false);
        return await Gate(scope, requestId).TryClaimAsync(approved).ConfigureAwait(false) is { } g ? FromDto(scope, g) : null;
    }

    public async Task<DeferredApprovalRecord?> TryResolveExpiredAsync(
        string scope, string requestId, DateTimeOffset now, DeferredApprovalRecord? replacement, CancellationToken ct)
    {
        await EnsureLegacyMigratedAsync(scope).ConfigureAwait(false);
        return await Gate(scope, requestId).TryResolveExpiredAsync(now, replacement is null ? null : ToDto(replacement)).ConfigureAwait(false) is { } g
            ? FromDto(scope, g)
            : null;
    }

    public async Task BackfillExpiresAtAsync(string scope, IReadOnlyDictionary<string, TimeSpan> roleSlas, CancellationToken ct)
    {
        await EnsureLegacyMigratedAsync(scope).ConfigureAwait(false);
        var shardTasks = new Task<List<string>>[OrgApprovalShards.ShardCount];
        for (var i = 0; i < OrgApprovalShards.ShardCount; i++)
            shardTasks[i] = Shard(scope, i).ListIdsAsync();
        var shardIds = await Task.WhenAll(shardTasks).ConfigureAwait(false);
        var slas = new Dictionary<string, TimeSpan>(roleSlas, StringComparer.Ordinal);
        var ids = shardIds.SelectMany(list => list).ToList();
        if (ids.Count == 0) return;
        await Task.WhenAll(ids.Select(id => Gate(scope, id).BackfillExpiresAtAsync(slas))).ConfigureAwait(false);
    }

    public Task ReleaseClaimAsync(string scope, string requestId, CancellationToken ct)
        => Gate(scope, requestId).ReleaseClaimAsync();

    public async Task<DeferredApprovalRecord?> TryRemoveAsync(string scope, string requestId, CancellationToken ct)
        => await Gate(scope, requestId).TryRemoveAsync().ConfigureAwait(false) is { } g ? FromDto(scope, g) : null;

    internal static PendingApprovalGateDto ToDto(DeferredApprovalRecord r) => new()
    {
        RequestId = r.RequestId,
        CorrelationId = r.CorrelationId,
        ActorName = r.ActorName,
        ActorKey = r.ActorKey,
        KeyField = r.KeyField,
        RoleName = r.RoleName,
        BoundHash = r.BoundHash,
        ActorStateJson = r.ActorStateSnapshot.ToDictionary(kv => kv.Key, kv => JsonSerializer.Serialize(kv.Value), StringComparer.Ordinal),
        RequestedAt = r.RequestedAt,
        Resolving = r.Resolving,
        ClaimedDecision = r.ClaimedDecision,
        ExpiresAt = r.ExpiresAt
    };

    internal static DeferredApprovalRecord FromDto(string scope, PendingApprovalGateDto g) => new(
        g.RequestId,
        scope,
        g.CorrelationId,
        g.ActorName,
        g.ActorKey,
        g.KeyField,
        g.RoleName,
        g.BoundHash,
        g.ActorStateJson.ToDictionary(kv => kv.Key, kv => ServerJsonHelpers.DeserializeScalar(kv.Value), StringComparer.Ordinal),
        g.RequestedAt,
        g.Resolving,
        g.ClaimedDecision,
        g.ExpiresAt);
}

internal static class OrleansApprovalHttpErrors
{
    public static bool IsTransientOrleansFailure(Exception ex) => ex switch
    {
        InconsistentStateException => true,
        OrleansException => true,
        TimeoutException => true,
        AggregateException agg => agg.InnerExceptions.Any(IsTransientOrleansFailure),
        _ => ex.InnerException is not null && IsTransientOrleansFailure(ex.InnerException)
    };

    public static IResult ServiceUnavailable(HttpContext ctx, bool forDecide, Exception ex)
    {
        ctx.Response.Headers["Retry-After"] = "1";
        var reason = ex is InconsistentStateException
            ? "Approval store version conflict during cluster failover; retry the request."
            : "Orleans cluster failover or transient storage error; retry the request.";
        return forDecide
            ? Results.Json(new { resolved = false, retryable = true, error = reason }, statusCode: 503)
            : Results.Json(new { ok = false, retryable = true, error = reason }, statusCode: 503);
    }
}

/// <summary>
/// Human approval gates for <c>--cluster orleans</c>. A grain's <c>request_approval</c> outbox item parks the gate
/// in its per-gate grain; a decision commits durably and delivers <c>ApprovalGranted</c> to the gated actor grain.
/// <c>auto</c> mode decides each gate as soon as it is parked.
/// </summary>
internal sealed class OrleansApprovalGateway : IOrleansApprovalDeliverer
{
    private readonly OrgBundle _bundle;
    private readonly IGrainFactory _grains;
    private readonly bool _autoApprove;

    public OrleansApprovalGateway(OrgBundle bundle, IGrainFactory grains, OrgRuntimeConfig config, bool autoApprove)
    {
        _bundle = bundle;
        _grains = grains;
        _autoApprove = autoApprove;
        Inbox = new DeferredApprovalInbox(
            new OrleansDeferredApprovalStore(grains), bundle.Spec.Name, DeferredApprovalInbox.IdKeyFrom(config.ServerBinding), bundle.Spec.Roles);
    }

    public DeferredApprovalInbox Inbox { get; }

    public async Task ParkAsync(HumanApprovalRequest request, CancellationToken ct)
    {
        await Inbox.RequestApprovalAsync(request, ct).ConfigureAwait(false);
        if (!_autoApprove) return;
        var requestId = DeferredApprovalInbox.RequestIdFor(
            _bundle.Spec.Name, request.CorrelationId, request.ActorName, request.ActorKey, request.RoleName,
            request.BoundHash, request.EffectId, Inbox.IdKey);
        // Runs outside the grain turn that parked the gate; delivering into that same grain inline would deadlock.
        _ = Task.Run(async () =>
        {
            try
            {
                var gate = await Inbox.ClaimAsync(requestId, approved: true, CancellationToken.None).ConfigureAwait(false);
                if (gate is null) return;
                await SubmitGrantedAsync(gate, DeferredApprovalInbox.GrantedEnvelopeId(gate.RequestId), DeferredApprovalInbox.GrantedPayload(gate), CancellationToken.None).ConfigureAwait(false);
                await Inbox.RemoveAsync(requestId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OrgSecurityViolationException)
            {
                try { await Inbox.ReleaseClaimAsync(requestId, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
            catch
            {
                // Committed decision stays in the gate's durable outbox for reminder retry.
            }
        });
    }

    public Task DeliverGrantedAsync(PendingApprovalGateDto gate, CancellationToken ct)
    {
        var record = OrleansDeferredApprovalStore.FromDto(_bundle.Spec.Name, gate);
        return SubmitGrantedAsync(
            record,
            DeferredApprovalInbox.GrantedEnvelopeId(record.RequestId),
            DeferredApprovalInbox.GrantedPayload(record),
            ct);
    }

    public async Task SubmitGrantedAsync(DeferredApprovalRecord gate, string envelopeId, Dictionary<string, object?> payload, CancellationToken ct)
    {
        var actor = _bundle.Spec.Actors.FirstOrDefault(a => a.Name == gate.ActorName)
            ?? throw new OrgSecurityViolationException($"Unknown actor '{gate.ActorName}' for approval '{gate.RequestId}'.");
        var dto = new OrleansEnvelopeDto
        {
            EnvelopeId = envelopeId,
            CorrelationId = gate.CorrelationId,
            Sender = gate.RoleName,
            Target = gate.ActorName,
            MsgType = "ApprovalGranted",
            PayloadJson = payload.ToDictionary(kv => kv.Key, kv => JsonSerializer.Serialize(kv.Value), StringComparer.Ordinal)
        };
        var outcome = await OrleansOrgRouter.DeliverAsync(_grains, actor, gate.ActorKey, dto).ConfigureAwait(false);
        if (outcome == "ApprovalGateExpired")
            throw new OrgSecurityViolationException($"Approval gate '{gate.RequestId}' already expired by its role SLA.");
    }

    public Task HandleReminderTimeoutAsync(
        string correlationId, string actorName, string actorKey, string roleName, CancellationToken ct = default)
        => Inbox.ResolveTimedOutMatchesAsync(correlationId, actorName, actorKey, roleName, ct);

    public async Task NotifyActorTimeoutAsync(DeferredApprovalTimeoutEvent ev)
    {
        var actor = _bundle.Spec.Actors.FirstOrDefault(a => a.Name == ev.ExpiredGate.ActorName);
        if (actor is null || actor.IsStateless) return;
        try
        {
            await OrleansOrgRouter.ResolveSlaTimeoutAsync(
                _grains, actor, ev.ExpiredGate.ActorKey,
                ev.ExpiredGate.RoleName, ev.ExpiredGate.CorrelationId, ev.ExpiredGate.BoundHash).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[approvals] Orleans actor SLA sync failed for {ev.ExpiredGate.ActorName}[{ev.ExpiredGate.ActorKey}]: {ex.Message}");
        }
    }
}
