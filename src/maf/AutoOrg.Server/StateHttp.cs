using AutoOrg.Core;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Visualizer;

namespace AutoOrg.Server;

/// <summary>State of every actor, the keys of one, and one instance.</summary>
internal static class StateHttp
{
    public static void MapEndpoints(OrgRoutes routes)
    {
        routes.MapRead("/state", async (ctx, org) =>
        {
            await org.RefreshAsync(ctx.RequestAborted);
            return Results.Json(org.Engine.GetAllActorStates());
        });

        routes.MapRead("/state/{actor}/keys", async (ctx, org) =>
        {
            await org.RefreshAsync(ctx.RequestAborted);
            return MissionHost.QueryActorKeys(ctx, org.Engine, ctx.RouteValue("actor"));
        });

        MapInstance(routes, async (org, actor, key, ct) =>
        {
            if (!org.Engine.ActorStore.IsDistributed)
                return org.Engine.GetActorState(actor.Name, key) is { } held
                    ? Results.Json(org.Body(("actor", actor.Name), ("key", key), ("fields", held)))
                    : NoState(actor, key);
            return await org.Engine.ActorStore.LoadOneAsync(actor.Name, key, actor, ct) is { State: var state }
                ? Results.Json(org.Body(("actor", actor.Name), ("key", key), ("fields", state.SnapshotForSerialization()), ("processedCount", state.ProcessedEnvelopeIds.Count)))
                : NoState(actor, key);
        });
    }

    /// <summary>Orleans: each instance's state lives in its own grain, so there is nothing to list.</summary>
    public static void MapGrainEndpoints(OrgRoutes routes, IGrainFactory grains, OrleansActorSettings settings)
    {
        MapGrainInstance(routes, grains, settings);
        routes.MapAdmin("POST", "/state/{actor}/{key}/outbox/dead/{itemId}/requeue", async (ctx, org) =>
        {
            var confirmed = string.Equals(ctx.Request.Query["confirm"], "true", StringComparison.OrdinalIgnoreCase);
            return await ChangeAsync(ctx, org, "pending", "Only dead items can be requeued.", (grain, id) => grain.RequeueDeadOutboxAsync(id, confirmed));
        });
        routes.MapAdmin("POST", "/state/{actor}/{key}/outbox/dead/{itemId}/release", (ctx, org)
            => ChangeAsync(ctx, org, "dead", "Only the item holding back later tool turns or external outputs can be released.", (grain, id) => grain.ReleaseDeadToolHoldAsync(id)));
        routes.MapAdmin("POST", "/state/{actor}/{key}/outbox/retrying/{itemId}/retry", (ctx, org)
            => ChangeAsync(ctx, org, "pending", "Only retrying items can be retried now.", (grain, id) => grain.RetryOutboxItemNowAsync(id)));
        routes.MapAdmin("POST", "/state/{actor}/{key}/outbox/retrying/{itemId}/stop", (ctx, org)
            => ChangeAsync(ctx, org, "dead", "Only retrying items can be stopped.", (grain, id) => grain.StopRetryingOutboxItemAsync(id)));

        async Task<IResult> ChangeAsync(HttpContext ctx, ServedOrg org, string status, string wrongStatus, Func<IOrgActorGrain, Guid, Task<OutboxItemResult>> change)
        {
            var (name, key, itemId) = (ctx.RouteValue("actor"), ctx.RouteValue("key"), ctx.RouteValue("itemId"));
            if (org.Spec.Actors.FirstOrDefault(a => a.Name == name) is not { IsStateless: false } actor)
                return GuardedRoutes.Refused(404, $"Unknown stateful actor '{name}'.");
            var result = Guid.TryParse(itemId, out var id) ? await change(OrleansOrgRouter.GetStatefulActor(grains, actor, key), id) : new(OutboxItemChange.NotFound);
            return result.Change switch
            {
                OutboxItemChange.Done => Results.Json(new { ok = true, actorName = name, key, itemId = id, status, items = result.Items }),
                OutboxItemChange.NotFound => GuardedRoutes.Refused(404, $"{name}[{key}] has no outbox item '{itemId}'."),
                OutboxItemChange.NeedsConfirmation => OutboxHttp.NeedsConfirmation("item"),
                OutboxItemChange.Delivering => OutboxHttp.Delivering("item"),
                _ => Results.Json(new { ok = false, code = "invalid_status", error = wrongStatus }, statusCode: 409)
            };
        }
    }

    private static void MapGrainInstance(OrgRoutes routes, IGrainFactory grains, OrleansActorSettings settings) => MapInstance(routes, async (org, actor, key, _) =>
    {
        if (actor.IsStateless) return Results.NotFound(new { error = $"Actor '{actor.Name}' is stateless and holds no persisted state." });
        var state = await OrleansOrgRouter.GetStatefulActor(grains, actor, key).InspectStateAsync();
        if (!state.Initialized) return NoState(actor, key);
        return Results.Json(org.Body(
            ("actor", actor.Name),
            ("key", key),
            ("fields", state.FieldsJson.ToDictionary(kv => kv.Key, kv => ServerJsonHelpers.DeserializeScalar(kv.Value), StringComparer.Ordinal)),
            ("processedCount", state.ProcessedEnvelopeIds.Count),
            ("heldToolItemId", state.HeldToolItemId),
            ("heldExternalItemId", state.HeldExternalItemId),
            ("pendingOutbox", state.PendingOutbox.Select(item => OutboxView(item, settings))),
            ("deadOutbox", state.DeadOutbox.Select(item => OutboxView(item, settings, dead: true)))));
    });

    private static void MapInstance(OrgRoutes routes, Func<ServedOrg, ActorDecl, string, CancellationToken, Task<IResult>> read)
        => routes.MapRead("/state/{actor}/{key}", async (ctx, org) =>
        {
            var name = ctx.RouteValue("actor");
            return org.Spec.Actors.FirstOrDefault(a => a.Name == name) is { } actor
                ? await read(org, actor, ctx.RouteValue("key"), ctx.RequestAborted)
                : Results.NotFound(new { error = $"Unknown actor '{name}'." });
        });

    private static IResult NoState(ActorDecl actor, string key) => Results.NotFound(new { error = $"No state for {actor.Name}::{key}." });

    private static object OutboxView(PendingOutboxItemDto item, OrleansActorSettings settings, bool dead = false) => new
    {
        item.ItemId,
        item.TurnEnvelopeId,
        item.Kind,
        item.IdempotencyKey,
        item.TargetOrTool,
        item.OpOrMsgType,
        item.CorrelationId,
        item.InboxRootEnvelopeId,
        item.Attempts,
        item.Deferrals,
        item.LastError,
        item.FirstFailedAtUtc,
        item.NextAttemptAtUtc,
        givesUpAtUtc = dead ? null : item.FirstFailedAtUtc + settings.OutboxRetry.Window,
        needsConfirmation = settings.NeedsConfirmation(item)
    };
}
