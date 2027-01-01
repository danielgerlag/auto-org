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
/// <see cref="IDeferredRoleTaskStore"/> over partitioned per-task <see cref="IOrgRoleTaskGrain"/> activations
/// and fixed <see cref="IOrgRoleTaskShardGrain"/> index shards.
/// </summary>
internal sealed class OrleansDeferredRoleTaskStore(IGrainFactory grains, OrgSpec spec) : IDeferredRoleTaskStore
{
    public bool CommitsDecisionBeforeDelivery => true;

    private IOrgRoleTaskGrain TaskGrain(string scope, string taskId)
        => grains.GetGrain<IOrgRoleTaskGrain>(OrgRoleTaskShards.TaskKey(scope, taskId));

    private IOrgRoleTaskShardGrain Shard(string scope, int index)
        => grains.GetGrain<IOrgRoleTaskShardGrain>(OrgRoleTaskShards.ShardKey(scope, index));

    public Task UpsertAsync(DeferredRoleTaskRecord record, CancellationToken ct)
        => TaskGrain(record.Scope, record.TaskId).UpsertAsync(ToDto(record));

    public async Task<IReadOnlyList<DeferredRoleTaskRecord>> ListAsync(string scope, CancellationToken ct)
    {
        var shardTasks = new Task<List<string>>[OrgRoleTaskShards.ShardCount];
        for (var i = 0; i < OrgRoleTaskShards.ShardCount; i++)
            shardTasks[i] = Shard(scope, i).ListIdsAsync();
        var shardIds = await Task.WhenAll(shardTasks).ConfigureAwait(false);

        var items = new List<(int ShardIndex, string TaskId)>();
        for (var i = 0; i < shardIds.Length; i++)
            foreach (var id in shardIds[i])
                items.Add((i, id));

        if (items.Count == 0) return [];

        var fetched = await Task.WhenAll(items.Select(async item =>
            (item.ShardIndex, item.TaskId, Gate: await TaskGrain(scope, item.TaskId).GetPendingAsync().ConfigureAwait(false)))).ConfigureAwait(false);

        var pending = new List<PendingRoleTaskDto>(fetched.Length);
        Dictionary<int, List<string>>? staleByShard = null;
        foreach (var (shardIndex, taskId, gate) in fetched)
        {
            if (gate is not null) pending.Add(gate);
            else
            {
                staleByShard ??= new Dictionary<int, List<string>>();
                if (!staleByShard.TryGetValue(shardIndex, out var list))
                    staleByShard[shardIndex] = list = [];
                list.Add(taskId);
            }
        }

        if (staleByShard is { Count: > 0 })
        {
            var pruneTasks = staleByShard.Select(async kv =>
            {
                try { await Shard(scope, kv.Key).RemoveManyAsync(kv.Value).ConfigureAwait(false); }
                catch { }
            });
            await Task.WhenAll(pruneTasks).ConfigureAwait(false);
        }

        return pending
            .OrderBy(g => g.RequestedAt)
            .ThenBy(g => g.TaskId, StringComparer.Ordinal)
            .Select(g => FromDto(scope, g, spec))
            .ToList();
    }

    public async Task<IReadOnlyList<DeferredRoleTaskRecord>> ListExpiredAsync(string scope, DateTimeOffset now, CancellationToken ct)
    {
        var pending = await ListAsync(scope, ct).ConfigureAwait(false);
        return pending
            .Where(g => !g.Resolving && g.ExpiresAt is { } exp && now >= exp)
            .OrderBy(g => g.ExpiresAt)
            .ToList();
    }

    public async Task<DeferredRoleTaskRecord?> FindAsync(string scope, string taskId, CancellationToken ct)
        => await TaskGrain(scope, taskId).FindAsync().ConfigureAwait(false) is { } g ? FromDto(scope, g, spec) : null;

    public async Task<DeferredRoleTaskRecord?> TryClaimAsync(string scope, string taskId, string responseJson, string principalId, CancellationToken ct)
        => await TaskGrain(scope, taskId).TryClaimAsync(responseJson, principalId).ConfigureAwait(false) is { } g ? FromDto(scope, g, spec) : null;

    public async Task<DeferredRoleTaskRecord?> TryResolveExpiredAsync(
        string scope, string taskId, DateTimeOffset now, DeferredRoleTaskRecord? replacement, CancellationToken ct)
        => await TaskGrain(scope, taskId).TryResolveExpiredAsync(now, replacement is null ? null : ToDto(replacement)).ConfigureAwait(false) is { } g
            ? FromDto(scope, g, spec)
            : null;

    public async Task ApplyRoleSlasAsync(string scope, IReadOnlyDictionary<string, TimeSpan?> roleSlas, CancellationToken ct)
    {
        var shardTasks = new Task<List<string>>[OrgRoleTaskShards.ShardCount];
        for (var i = 0; i < OrgRoleTaskShards.ShardCount; i++)
            shardTasks[i] = Shard(scope, i).ListIdsAsync();
        var shardIds = await Task.WhenAll(shardTasks).ConfigureAwait(false);
        var slas = roleSlas.Where(p => p.Value.HasValue).ToDictionary(p => p.Key, p => p.Value!.Value, StringComparer.Ordinal);
        var ids = shardIds.SelectMany(list => list).ToList();
        if (ids.Count == 0) return;
        await Task.WhenAll(ids.Select(id => TaskGrain(scope, id).ApplyRoleSlasAsync(slas))).ConfigureAwait(false);
    }

    public Task ReleaseClaimAsync(string scope, string taskId, CancellationToken ct)
        => TaskGrain(scope, taskId).ReleaseClaimAsync();

    public async Task<DeferredRoleTaskRecord?> TryRemoveAsync(string scope, string taskId, CancellationToken ct)
        => await TaskGrain(scope, taskId).TryRemoveAsync().ConfigureAwait(false) is { } g ? FromDto(scope, g, spec) : null;

    internal static PendingRoleTaskDto ToDto(DeferredRoleTaskRecord r) => new()
    {
        TaskId = r.TaskId,
        CorrelationId = r.CorrelationId,
        ActorName = r.ActorName,
        ActorKey = r.ActorKey,
        KeyField = r.KeyField,
        RoleName = r.RoleName,
        TaskName = r.TaskName,
        BoundHash = r.BoundHash,
        ContextArgsJson = r.ContextArgs.ToDictionary(kv => kv.Key, kv => JsonSerializer.Serialize(kv.Value), StringComparer.Ordinal),
        ActorStateJson = r.ActorStateSnapshot.ToDictionary(kv => kv.Key, kv => JsonSerializer.Serialize(kv.Value), StringComparer.Ordinal),
        RequestedAt = r.RequestedAt,
        Resolving = r.Resolving,
        ClaimedResponseJson = r.ClaimedResponseJson,
        ClaimedPrincipalId = r.ClaimedPrincipalId,
        ExpiresAt = r.ExpiresAt,
        EffectId = r.EffectId,
        RootEnvelopeId = r.RootEnvelopeId
    };

    internal static DeferredRoleTaskRecord FromDto(string scope, PendingRoleTaskDto g, OrgSpec spec)
    {
        var taskDecl = spec.RoleTaskDecls.FirstOrDefault(t => t.Name == g.TaskName);
        var schema = taskDecl is null ? null : RoleTaskCodec.BuildSchema(spec, taskDecl);
        var context = g.ContextArgsJson.ToDictionary(kv => kv.Key, kv => ServerJsonHelpers.DeserializeScalar(kv.Value), StringComparer.Ordinal);
        return new(
            g.TaskId,
            scope,
            g.CorrelationId,
            g.ActorName,
            g.ActorKey,
            g.KeyField,
            g.RoleName,
            g.TaskName,
            g.BoundHash,
            taskDecl is null ? context : OrgValueTypes.CoerceFields(context, taskDecl.Params),
            schema,
            g.ActorStateJson.ToDictionary(kv => kv.Key, kv => ServerJsonHelpers.DeserializeScalar(kv.Value), StringComparer.Ordinal),
            g.RequestedAt,
            g.Resolving,
            g.ClaimedResponseJson,
            g.ClaimedPrincipalId,
            g.ExpiresAt,
            EffectId: g.EffectId,
            RootEnvelopeId: g.RootEnvelopeId);
    }
}

internal static class OrleansRoleTaskHttpErrors
{
    public static bool IsTransientOrleansFailure(Exception ex) => ex switch
    {
        InconsistentStateException => true,
        OrleansException => true,
        TimeoutException => true,
        AggregateException agg => agg.InnerExceptions.Any(IsTransientOrleansFailure),
        _ => ex.InnerException is not null && IsTransientOrleansFailure(ex.InnerException)
    };

    public static IResult ServiceUnavailable(HttpContext ctx, bool forRespond, Exception ex)
    {
        ctx.Response.Headers["Retry-After"] = "1";
        var reason = ex is InconsistentStateException
            ? "Role task store version conflict during cluster failover; retry the request."
            : "Orleans cluster failover or transient storage error; retry the request.";
        return forRespond
            ? Results.Json(new { resolved = false, retryable = true, error = reason }, statusCode: 503)
            : Results.Json(new { ok = false, retryable = true, error = reason }, statusCode: 503);
    }
}

internal sealed class OrleansRoleTaskGateway : IOrleansRoleTaskDeliverer
{
    private readonly OrgBundle _bundle;
    private readonly IGrainFactory _grains;
    private readonly bool _autoRespond;

    public OrleansRoleTaskGateway(OrgBundle bundle, IGrainFactory grains, OrgRuntimeConfig config, bool autoRespond)
    {
        _bundle = bundle;
        _grains = grains;
        _autoRespond = autoRespond;
        Inbox = new DeferredRoleTaskInbox(
            new OrleansDeferredRoleTaskStore(grains, bundle.Spec),
            bundle.Spec.Name,
            DeferredRoleTaskInbox.IdKeyFrom(config.ServerBinding),
            bundle.Spec.Roles);
    }

    public DeferredRoleTaskInbox Inbox { get; }

    public async Task ParkAsync(RoleTaskRequest request, CancellationToken ct)
    {
        await Inbox.AssignRoleTaskAsync(request, ct).ConfigureAwait(false);
        if (!_autoRespond) return;
        var taskId = DeferredRoleTaskInbox.TaskIdFor(
            _bundle.Spec.Name, request.CorrelationId, request.ActorName, request.ActorKey, request.RoleName,
            request.TaskName, request.BoundHash, request.EffectId, Inbox.IdKey);
        var taskDecl = _bundle.Spec.RoleTaskDecls.FirstOrDefault(t => t.Name == request.TaskName);
        var autoResp = taskDecl is not null
            ? RoleTaskCodec.BuildDefaultResponse(_bundle.Spec, taskDecl, preferAuthorize: true)
            : new Dictionary<string, object?>(StringComparer.Ordinal);
        var respJson = JsonSerializer.Serialize(autoResp);
        _ = Task.Run(async () =>
        {
            try
            {
                var gate = await Inbox.ClaimAsync(taskId, respJson, "auto-responder@local", CancellationToken.None).ConfigureAwait(false);
                if (gate is null) return;
                var payload = DeferredRoleTaskInbox.BuildResponsePayload(_bundle.Spec, gate, autoResp, "auto-responder@local");
                await SubmitResponseAsync(gate, DeferredRoleTaskInbox.ResponseEnvelopeId(gate.TaskId), payload, CancellationToken.None).ConfigureAwait(false);
                await Inbox.RemoveAsync(taskId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OrgSecurityViolationException)
            {
                try { await Inbox.ReleaseClaimAsync(taskId, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
            catch { }
        });
    }

    public Task DeliverResponseAsync(PendingRoleTaskDto task, CancellationToken ct)
    {
        var record = OrleansDeferredRoleTaskStore.FromDto(_bundle.Spec.Name, task, _bundle.Spec);
        var respDict = string.IsNullOrWhiteSpace(record.ClaimedResponseJson)
            ? new Dictionary<string, object?>(StringComparer.Ordinal)
            : DeferredRoleTaskInbox.DeserializeResponseDict(record.ClaimedResponseJson);
        var payload = DeferredRoleTaskInbox.BuildResponsePayload(_bundle.Spec, record, respDict, record.ClaimedPrincipalId ?? "operator");
        return SubmitResponseAsync(record, DeferredRoleTaskInbox.ResponseEnvelopeId(record.TaskId), payload, ct);
    }

    public async Task SubmitResponseAsync(DeferredRoleTaskRecord gate, string envelopeId, Dictionary<string, object?> payload, CancellationToken ct)
    {
        var actor = _bundle.Spec.Actors.FirstOrDefault(a => a.Name == gate.ActorName)
            ?? throw new OrgSecurityViolationException($"Unknown actor '{gate.ActorName}' for role task '{gate.TaskId}'.");
        var dto = new OrleansEnvelopeDto
        {
            EnvelopeId = envelopeId,
            CorrelationId = gate.CorrelationId,
            Sender = gate.RoleName,
            Target = gate.ActorName,
            MsgType = gate.TaskName,
            PayloadJson = payload.ToDictionary(kv => kv.Key, kv => JsonSerializer.Serialize(kv.Value), StringComparer.Ordinal),
            InboxRootEnvelopeId = gate.RootEnvelopeId
        };
        var outcome = await OrleansOrgRouter.DeliverAsync(_grains, actor, gate.ActorKey, dto).ConfigureAwait(false);
        if (outcome == "RoleTaskGateExpired")
            throw new OrgSecurityViolationException($"Role task '{gate.TaskId}' already expired by its role SLA.");
    }

    public Task HandleReminderTimeoutAsync(
        string correlationId, string actorName, string actorKey, string roleName, string? taskName = null, CancellationToken ct = default)
        => Inbox.ResolveTimedOutMatchesAsync(correlationId, actorName, actorKey, roleName, taskName, ct);

    public async Task NotifyActorTimeoutAsync(DeferredRoleTaskTimeoutEvent ev)
    {
        var actor = _bundle.Spec.Actors.FirstOrDefault(a => a.Name == ev.ExpiredTask.ActorName);
        if (actor is null || actor.IsStateless) return;
        try
        {
            await OrleansOrgRouter.ResolveSlaTimeoutAsync(
                _grains, actor, ev.ExpiredTask.ActorKey,
                ev.ExpiredTask.RoleName, ev.ExpiredTask.TaskName, ev.ExpiredTask.CorrelationId, ev.ExpiredTask.BoundHash).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[role-tasks] Orleans actor SLA sync failed for {ev.ExpiredTask.ActorName}[{ev.ExpiredTask.ActorKey}]: {ex.Message}");
        }
    }
}
