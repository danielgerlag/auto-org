using System.Globalization;
using AutoOrg.Runtime.Maf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

internal sealed record OutboxRouteTarget(OrgFabricEngine? Engine, IResult? Error)
{
    public static OutboxRouteTarget Of(OrgFabricEngine engine) => new(engine, null);
    public static OutboxRouteTarget Fail(IResult error) => new(null, error);
}

/// <summary>
/// Admin-only endpoints for dead outbox batches: list (`GET /v1/outbox/dead`),
/// requeue (`POST /v1/outbox/dead/{batchId}/requeue`), and discard (`DELETE /v1/outbox/dead/{batchId}`).
/// </summary>
internal static class OutboxHttp
{
    public const string OutboxRoute = "/v1/outbox/dead";
    public const string OrgOutboxRoute = "/v1/orgs/{orgId}/outbox/dead";

    public static void MapEndpoints(WebApplication app, OrgFabricEngine engine, ServerSecurityPolicy security)
    {
        var target = Task.FromResult(OutboxRouteTarget.Of(engine));
        MapEndpoints(app, OutboxRoute, _ => target, security);
    }

    public static void MapEndpoints(
        WebApplication app,
        string routePrefix,
        Func<HttpContext, Task<OutboxRouteTarget>> resolve,
        ServerSecurityPolicy hostSecurity)
    {
        async Task<(OrgFabricEngine? Engine, IResult? Denied)> AdminAsync(HttpContext ctx)
        {
            if (!hostSecurity.AuthorizeAdmin(ctx, allowSessionCookie: false))
                return (null, Results.Json(new { ok = false, error = ServerSecurityPolicy.AdminUnauthorizedError }, statusCode: 401));
            var resolved = await resolve(ctx).ConfigureAwait(false);
            return resolved.Error is { } err ? (null, err) : (resolved.Engine, null);
        }

        app.MapGet(routePrefix, async (HttpContext ctx) =>
        {
            var (engine, denied) = await AdminAsync(ctx).ConfigureAwait(false);
            if (denied is not null) return denied;
            var dead = await engine!.ListDeadOutboxBatchesAsync(ctx.RequestAborted).ConfigureAwait(false);
            return Results.Json(new
            {
                batches = dead.Select(d => new
                {
                    actorName = d.ActorName,
                    key = d.Key,
                    batchId = d.Batch.BatchId,
                    inputEnvelopeId = d.Batch.InputEnvelopeId,
                    correlationId = d.Batch.CorrelationId,
                    createdAtUtc = d.Batch.CreatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                    attempts = d.Batch.Attempts,
                    lastError = d.Batch.LastError,
                    effectCount = d.Batch.Effects.Count,
                    replayCount = d.Batch.ReplayEnvelopes.Count,
                })
            });
        });

        app.MapPost($"{routePrefix}/{{batchId}}/requeue", async (string batchId, HttpContext ctx) =>
        {
            var (engine, denied) = await AdminAsync(ctx).ConfigureAwait(false);
            if (denied is not null) return denied;
            var (changed, found, actorName, key) = await engine!.RequeueDeadOutboxBatchAsync(batchId, ctx.RequestAborted).ConfigureAwait(false);
            if (!found)
                return Results.Json(new { ok = false, error = $"Unknown outbox batch '{batchId}'." }, statusCode: 404);
            if (!changed)
                return Results.Json(new { ok = false, code = "invalid_status", error = "Only dead batches can be requeued." }, statusCode: 409);
            return Results.Json(new { ok = true, actorName, key, batchId, status = "pending" });
        });

        app.MapDelete($"{routePrefix}/{{batchId}}", async (string batchId, HttpContext ctx) =>
        {
            var (engine, denied) = await AdminAsync(ctx).ConfigureAwait(false);
            if (denied is not null) return denied;
            var (changed, found, actorName, key) = await engine!.DiscardDeadOutboxBatchAsync(batchId, ctx.RequestAborted).ConfigureAwait(false);
            if (!found)
                return Results.Json(new { ok = false, error = $"Unknown outbox batch '{batchId}'." }, statusCode: 404);
            if (!changed)
                return Results.Json(new { ok = false, code = "invalid_status", error = "Only dead batches can be discarded." }, statusCode: 409);
            return Results.Json(new { ok = true, actorName, key, batchId, discarded = true });
        });
    }
}
