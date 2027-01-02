using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AutoOrg.Server;

/// <summary>
/// Takes deliveries that a rendezvous peer forwards to the node that owns the target. Peers prove themselves with the
/// cluster secret and may forward from any sender.
/// </summary>
internal static class ClusterHttp
{
    public const string Route = "/internal/deliver";
    public const string OrgRoute = "/internal/orgs/{orgId}/deliver";

    /// <summary>Finds the node that owns a key and forwards to it.</summary>
    public static OrgClusterRouter CreateRouter(AutoOrgServerOptions options, ServerBindingEntry? server) => new(
        options.PodIp,
        $"http://{options.PodIp}:{options.EffectivePeerPort}",
        options.HeadlessDnsHost,
        options.EffectivePeerPort,
        options.StaticPeers,
        clusterSecret: string.IsNullOrWhiteSpace(options.ClusterSecret) ? null : options.ClusterSecret,
        forwardTimeout: server?.ClusterForwardTimeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null);

    /// <param name="find">Finds the org the delivery is for, once the body is here, or the response that says why it can't take it.</param>
    /// <param name="ownerCascade">Limits the committed batches that are delivered after the reply.</param>
    /// <param name="currentIngressPod">Set while the delivery runs, so whatever it forwards keeps naming where it entered the cluster.</param>
    public static void MapEndpoint(WebApplication app, string route, AutoOrgServerOptions options, SemaphoreSlim ownerCascade,
        AsyncLocal<string> currentIngressPod, Func<HttpContext, ValueTask<(ServedOrg? Org, IResult? Error)>> find)
        => app.MapPost(route, async (HttpContext ctx) =>
        {
            if (!string.IsNullOrWhiteSpace(options.ClusterSecret)
                && !ServerSecurityPolicy.FixedTimeEquals(ctx.Request.Headers["X-AutoOrg-Cluster-Secret"].FirstOrDefault(), options.ClusterSecret))
                return GuardedRoutes.Refused(StatusCodes.Status401Unauthorized, "Invalid or missing X-AutoOrg-Cluster-Secret.");

            var rawBody = await ctx.ReadBodyAsync();
            var (org, error) = await find(ctx);
            if (org is null) return error!;
            if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var body, out var parseError))
                return GuardedRoutes.Refused(StatusCodes.Status400BadRequest, parseError);
            if (ReadEnvelope(body!) is not { } envelope)
                return GuardedRoutes.Refused(StatusCodes.Status400BadRequest, "Missing required envelope fields.");

            currentIngressPod.Value = body!["ingressPod"]?.GetValue<string>() ?? options.PodIp;
            return await DeliverAsync(app, ctx, org, envelope, body, options, ownerCascade);
        });

    private static OrgEnvelope? ReadEnvelope(JsonObject body)
    {
        string? Field(string name) => body[name]?.GetValue<string>() is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;
        return Field("envelopeId") is { } id && Field("correlationId") is { } correlationId && Field("sender") is { } sender
            && Field("target") is { } target && Field("msgType") is { } msgType
                ? new OrgEnvelope(id, correlationId, sender, target, msgType, ServerJsonHelpers.ConvertPayload(body["payload"]?.AsObject()))
                : null;
    }

    private static async Task<IResult> DeliverAsync(
        WebApplication app, HttpContext ctx, ServedOrg org, OrgEnvelope envelope, JsonObject body, AutoOrgServerOptions options, SemaphoreSlim ownerCascade)
    {
        void NamePod() => ctx.Response.Headers["X-AutoOrg-Executed-Pod"] = options.PodIp;
        var correlation = ("correlationId", (object?)envelope.CorrelationId);
        try
        {
            await ClusterDeliverHop.RunAsync(org.Engine, org.Inbox, envelope, new Dictionary<string, object?>(envelope.Payload, StringComparer.Ordinal), body,
                ctx, ownerCascade, app.Lifetime.ApplicationStopping, app.Logger);
        }
        catch (IngressBackpressureException ex)
        {
            NamePod();
            return ServerJsonHelpers.Backpressure(ctx, ex, envelope.CorrelationId, org.OrgId);
        }
        catch (OrgSecurityViolationException ex)
        {
            if (ex is ToolBudgetExceededException)
                ctx.Response.Headers["X-AutoOrg-Outcome"] = InboxOutcome.BudgetExceeded;
            return Results.Json(org.Body(("ok", false), ("error", ex.Message), correlation), statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        // A payload its declared types can't hold (e.g. an Int beyond int32) is the client's error.
        catch (OrgValueTypeException ex)
        {
            return Results.Json(org.Body(("ok", false), ("code", "invalid_payload"), ("error", ex.Message), correlation), statusCode: StatusCodes.Status400BadRequest);
        }
        catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ctx, ex, out var retryAfter))
        {
            app.Logger.LogWarning(ex, "Transient store error on internal delivery for scope={Scope} correlationId={CorrelationId} envelopeId={EnvelopeId} target={Target} msgType={MsgType}",
                org.OrgId ?? org.Spec.Name, envelope.CorrelationId, envelope.EnvelopeId, envelope.Target, envelope.MsgType);
            NamePod();
            return StoreErrorHttp.UnavailableResult(ctx, retryAfter, envelope.CorrelationId, org.OrgId);
        }
        // The sender's outbox repeats a 503 for its whole retry window, and other failures only a few times.
        catch (Exception ex) when (!ctx.RequestAborted.IsCancellationRequested && DeliveryFailures.KindOf(ex) == DeliveryFailureKind.Temporary)
        {
            app.Logger.LogWarning(ex, "Temporary failure on internal delivery for scope={Scope} correlationId={CorrelationId} envelopeId={EnvelopeId} target={Target} msgType={MsgType}",
                org.OrgId ?? org.Spec.Name, envelope.CorrelationId, envelope.EnvelopeId, envelope.Target, envelope.MsgType);
            NamePod();
            return StoreErrorHttp.UnavailableResult(ctx, 1, envelope.CorrelationId, org.OrgId, "The receiver is temporarily unavailable.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ctx.RequestAborted.IsCancellationRequested)
        {
            app.Logger.LogError(ex, "Unhandled internal delivery error for scope={Scope} correlationId={CorrelationId} envelopeId={EnvelopeId} target={Target} msgType={MsgType}",
                org.OrgId ?? org.Spec.Name, envelope.CorrelationId, envelope.EnvelopeId, envelope.Target, envelope.MsgType);
            NamePod();
            return Results.Json(org.Body(("ok", false), ("code", "internal_error"), ("error", "Internal server error."), correlation,
                ("envelopeId", envelope.EnvelopeId), ("executedPod", options.PodIp)), statusCode: StatusCodes.Status500InternalServerError);
        }
        NamePod();
        return Results.Json(org.Body(("ok", true), ("executedPod", options.PodIp), ("executedPodName", options.PodName)));
    }
}
