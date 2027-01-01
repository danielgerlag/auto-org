using System.Globalization;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>
/// Admin-only endpoints for outbox batches that failed. A retrying batch (`/v1/outbox/retrying`) is tried again by itself: try
/// it now, or stop it. A dead one (`/v1/outbox/dead`) needs a person: requeue it, confirm that its call took effect, or discard it.
/// </summary>
internal static class OutboxHttp
{
    public static void MapEndpoints(OrgRoutes routes)
    {
        routes.MapAdmin("GET", "/outbox/retrying", async (ctx, org) => List(await org.Engine.ListRetryingOutboxBatchesAsync(ctx.RequestAborted).ConfigureAwait(false)));
        routes.MapAdmin("GET", "/outbox/dead", async (ctx, org) => List(await org.Engine.ListDeadOutboxBatchesAsync(ctx.RequestAborted).ConfigureAwait(false)));

        routes.MapAdmin("POST", "/outbox/retrying/{batchId}/retry", async (ctx, org) =>
        {
            var batchId = ctx.RouteValue("batchId");
            return Answer(batchId, "pending", "Only retrying batches can be retried now.",
                await org.Engine.RetryOutboxBatchNowAsync(batchId, VersionIn(ctx), ctx.RequestAborted).ConfigureAwait(false));
        });

        routes.MapAdmin("POST", "/outbox/retrying/{batchId}/stop", async (ctx, org) =>
        {
            var batchId = ctx.RouteValue("batchId");
            return Answer(batchId, "dead", "Only retrying batches can be stopped.",
                await org.Engine.StopRetryingOutboxBatchAsync(batchId, VersionIn(ctx), ctx.RequestAborted).ConfigureAwait(false));
        });

        routes.MapAdmin("POST", "/outbox/dead/{batchId}/requeue", async (ctx, org) =>
        {
            var batchId = ctx.RouteValue("batchId");
            var confirmed = string.Equals(ctx.Request.Query["confirm"], "true", StringComparison.OrdinalIgnoreCase);
            return Answer(batchId, "pending", "Only dead batches can be requeued.",
                await org.Engine.RequeueDeadOutboxBatchAsync(batchId, confirmed, VersionIn(ctx), ctx.RequestAborted).ConfigureAwait(false));
        });

        routes.MapAdmin("POST", "/outbox/dead/{batchId}/confirm-call", async (ctx, org) =>
        {
            var batchId = ctx.RouteValue("batchId");
            return Answer(batchId, "pending", "Only a call in a dead batch can be confirmed.",
                await org.Engine.ConfirmDeadOutboxCallAsync(batchId, VersionIn(ctx), DecidedBy(ctx), ctx.RequestAborted).ConfigureAwait(false));
        });

        routes.MapAdmin("DELETE", "/outbox/dead/{batchId}", async (ctx, org) =>
        {
            var batchId = ctx.RouteValue("batchId");
            return Answer(batchId, "discarded", "Only dead batches can be discarded.",
                await org.Engine.DiscardDeadOutboxBatchAsync(batchId, VersionIn(ctx), DecidedBy(ctx), ctx.RequestAborted).ConfigureAwait(false));
        });
    }

    /// <summary>`?version=`, for a caller that decided by what a list said.</summary>
    private static string? VersionIn(HttpContext ctx) => ctx.Request.Query["version"].FirstOrDefault();

    private static string DecidedBy(HttpContext ctx) => OwnerGate.IsForOwner(ctx) ? "owner" : "operator";

    private static IResult List(IReadOnlyList<OrgFabricEngine.FailedOutboxBatchInfo> batches) => Results.Json(new
    {
        batches = batches.Select(info => new
        {
            actorName = info.ActorName,
            key = info.Key,
            batchId = info.Batch.BatchId,
            version = info.Batch.Version,
            inputEnvelopeId = info.Batch.InputEnvelopeId,
            correlationId = info.Batch.CorrelationId,
            createdAtUtc = Time(info.Batch.CreatedAtUtc),
            effect = info.Batch.CurrentName,
            attempts = info.Batch.Attempts,
            lastError = info.Batch.LastError,
            firstFailedAtUtc = Time(info.Batch.FirstFailedAtUtc),
            nextAttemptAtUtc = Time(info.Batch.NextAttemptAtUtc),
            givesUpAtUtc = info.Batch.Dead ? null : Time(info.GivesUpAtUtc),
            needsConfirmation = info.NeedsConfirmation,
            effectCount = info.Batch.Effects.Count,
            replayCount = info.Batch.ReplayEnvelopes.Count,
        })
    });

    private static IResult Answer(string batchId, string status, string wrongStatus, OrgFabricEngine.OutboxBatchResult result) => result.Change switch
    {
        OrgFabricEngine.OutboxBatchChange.Done => Results.Json(new { ok = true, actorName = result.ActorName, key = result.Key, batchId, status }),
        OrgFabricEngine.OutboxBatchChange.NotFound => Results.Json(new { ok = false, error = $"Unknown outbox batch '{batchId}'." }, statusCode: 404),
        OrgFabricEngine.OutboxBatchChange.NeedsConfirmation => NeedsConfirmation("batch"),
        OrgFabricEngine.OutboxBatchChange.Changed => Results.Json(new
        {
            ok = false, code = "changed", error = "The batch isn't in that version any more. Look at it again."
        }, statusCode: 409),
        OrgFabricEngine.OutboxBatchChange.NoFailedCall => Results.Json(new
        {
            ok = false, code = "no_failed_call", error = "The batch didn't stop at a tool call that was sent, so there is none to confirm. Requeue it, or discard it."
        }, statusCode: 409),
        OrgFabricEngine.OutboxBatchChange.Delivering => Delivering("batch"),
        _ => Results.Json(new { ok = false, code = "invalid_status", error = wrongStatus }, statusCode: 409)
    };

    internal static IResult NeedsConfirmation(string what) => Results.Json(new
    {
        ok = false, code = "confirmation_required",
        error = "The retry window is over, so the receiver may have forgotten the idempotency key and could repeat the call. "
            + $"Check whether it took effect. Then requeue the {what} with '?confirm=true', or leave it."
    }, statusCode: 409);

    internal static IResult Delivering(string what) => Results.Json(new
    {
        ok = false, code = "delivering", error = $"The {what} is being delivered right now. Try again when this attempt is over."
    }, statusCode: 409);

    private static string? Time(DateTimeOffset? time) => time?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
