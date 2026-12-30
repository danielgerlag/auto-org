using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>
/// Admin-only endpoints for dead outbox batches: list (`GET /v1/outbox/dead`),
/// requeue (`POST /v1/outbox/dead/{batchId}/requeue`), and discard (`DELETE /v1/outbox/dead/{batchId}`).
/// </summary>
internal static class OutboxHttp
{
    public static void MapEndpoints(OrgRoutes routes)
    {
        routes.MapAdmin("GET", "/outbox/dead", async (ctx, org) =>
        {
            var dead = await org.Engine.ListDeadOutboxBatchesAsync(ctx.RequestAborted).ConfigureAwait(false);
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

        routes.MapAdmin("POST", "/outbox/dead/{batchId}/requeue", async (ctx, org) =>
        {
            var batchId = ctx.RouteValue("batchId");
            var (changed, found, actorName, key) = await org.Engine.RequeueDeadOutboxBatchAsync(batchId, ctx.RequestAborted).ConfigureAwait(false);
            if (!found)
                return Results.Json(new { ok = false, error = $"Unknown outbox batch '{batchId}'." }, statusCode: 404);
            if (!changed)
                return Results.Json(new { ok = false, code = "invalid_status", error = "Only dead batches can be requeued." }, statusCode: 409);
            return Results.Json(new { ok = true, actorName, key, batchId, status = "pending" });
        });

        routes.MapAdmin("DELETE", "/outbox/dead/{batchId}", async (ctx, org) =>
        {
            var batchId = ctx.RouteValue("batchId");
            var (changed, found, actorName, key) = await org.Engine.DiscardDeadOutboxBatchAsync(batchId, ctx.RequestAborted).ConfigureAwait(false);
            if (!found)
                return Results.Json(new { ok = false, error = $"Unknown outbox batch '{batchId}'." }, statusCode: 404);
            if (!changed)
                return Results.Json(new { ok = false, code = "invalid_status", error = "Only dead batches can be discarded." }, statusCode: 409);
            return Results.Json(new { ok = true, actorName, key, batchId, discarded = true });
        });
    }
}
