using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.Orleans;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AutoOrg.Server;

/// <summary>Why an ingress request was turned away before anything ran.</summary>
internal sealed record IngressRefusal(int Status, string Error, string? Code = null);

/// <summary>What a synchronous delivery reports back; null members are left out of the response.</summary>
internal sealed record IngressDelivery(string? Outcome = null, IReadOnlyList<ExternalOutputEvent>? Outputs = null);

/// <summary>Runs one admitted envelope to the point where the host can answer the caller.</summary>
internal delegate Task<IngressDelivery> IngressDeliver(OrgEnvelope envelope, CancellationToken ct);

/// <summary>The deployed org an API-mode request addressed. Hosts that serve a single org have none.</summary>
/// <param name="Generation">Read when a response is built, because an upgrade can finish while the request is under way.</param>
internal sealed record IngressOrg(string OrgId, Func<long> Generation);

/// <summary>Everything that differs between the hosts: which org a request addresses and how its envelope is delivered.</summary>
internal sealed record IngressHost
{
    /// <summary>Owns the org's active spec, its files and its admission limits.</summary>
    public required OrgFabricEngine Engine { get; init; }
    public required ServerSecurityPolicy Security { get; init; }
    /// <summary>The synchronous delivery, used when the org has no <see cref="Inbox"/>.</summary>
    public required IngressDeliver DeliverAsync { get; init; }
    public IngressInbox? Inbox { get; init; }
    /// <summary>The org is paused but still accepts into its inbox, so there is nothing to wait for.</summary>
    public bool AnswerAtOnce { get; init; }
    public IngressOrg? Org { get; init; }

    /// <summary>Scope of an envelope id derived from a keyless signed request.</summary>
    public string Scope => Org?.OrgId ?? Engine.ActiveBundle.Spec.Name;
}

/// <summary>
/// Public ingress (<c>POST {prefix}/{target}/{msgType}</c>) for every host. The order is part of the contract: size and
/// parse, signature (401), sender (403), target (404), then the durable inbox, or admission (429) and a synchronous delivery.
/// </summary>
internal static class IngressHttp
{
    public const string Route = "/v1/ingress";
    public const string AliasRoute = "/ingress";
    public const string OrgRoute = "/v1/orgs/{orgId}/ingress";

    /// <param name="resolve">Finds the org a request addresses, or the response that says why there is none.</param>
    public static void MapEndpoint(
        WebApplication app, string routePrefix, string podIp, Func<HttpContext, ValueTask<(IngressHost? Host, IResult? Error)>> resolve)
        => app.MapPost($"{routePrefix}/{{target}}/{{msgType}}", async (string target, string msgType, HttpContext ctx) =>
        {
            var (host, error) = await resolve(ctx);
            return host is null ? error! : await HandleAsync(ctx, host, target, msgType, podIp, app.Logger);
        });

    /// <summary>Delivers through the org's engine and collects the outputs the synchronous cascade produced.</summary>
    /// <param name="limitKeyWaiters">Applies <c>max_waiters_per_key</c>, which can refuse the request with a 429.</param>
    public static IngressDeliver ToEngine(OrgFabricEngine engine, bool limitKeyWaiters = true) => async (env, ct) =>
    {
        var priorOutputs = engine.GetExternalOutputs(env.CorrelationId).Count;
        await engine.SubmitExternalAsync(env.CorrelationId, env.Sender, env.Target, env.MsgType,
            new Dictionary<string, object?>(env.Payload, StringComparer.Ordinal), env.EnvelopeId, ct, ingressRoot: limitKeyWaiters);
        return new IngressDelivery(Outputs: engine.GetExternalOutputs(env.CorrelationId).Skip(priorOutputs).ToList());
    };

    private static async Task<IResult> HandleAsync(
        HttpContext ctx, IngressHost host, string target, string msgType, string podIp, ILogger logger)
    {
        var engine = host.Engine;
        var (parsed, unreadable) = await FilesHttp.TryReadIngressAsync(
            ctx, engine.ActiveBundle.Spec, msgType, engine.Files, engine.FileScope, host.Security, ctx.RequestAborted);
        if (parsed is null) return Refused(host, unreadable!);

        var (env, explicitId) = ReadEnvelope(ctx, host, parsed, target, msgType);
        if (Check(ctx, host, parsed, env) is { } refusal)
        {
            await FilesHttp.CleanupAsync(engine.Files, engine.FileScope, parsed.UploadedFileIds);
            return Refused(host, refusal);
        }

        if (host.Inbox is not null)
            return await InboxHttp.SubmitAsync(ctx, host.Inbox, env, parsed.RawEnvelopeJson, explicitId,
                host.Security.HasIngressSecret ? "hmac" : "none", podIp,
                receiptBase: host.Org is null ? InboxHttp.ReceiptRoute : InboxHttp.OrgReceiptBase(host.Org.OrgId),
                answerAtOnce: host.AnswerAtOnce,
                extra: host.Org is null ? null
                    : new Dictionary<string, object?> { ["orgId"] = host.Org.OrgId, ["generation"] = host.Org.Generation() });

        return await DeliverAsync(ctx, host, env, podIp, logger);
    }

    private static (OrgEnvelope Envelope, bool ExplicitId) ReadEnvelope(
        HttpContext ctx, IngressHost host, FilesHttp.ParsedIngressBody parsed, string target, string msgType)
    {
        var obj = parsed.EnvelopeObject;
        var idempotencyKey = Header("X-Idempotency-Key");
        var altIdempotencyKey = Header("Idempotency-Key");

        var correlationId = Field("correlationId") ?? Header("X-Correlation-Id") ?? $"corr_{Guid.NewGuid():N}"[..16];
        var sender = Field("sender") ?? Header("X-Sender") ?? "External";
        var envelopeId = Field("envelopeId") ?? idempotencyKey ?? altIdempotencyKey
            ?? host.Security.KeylessIngressEnvelopeId(ctx, parsed.RawEnvelopeJson, host.Scope);
        var explicitId = obj["envelopeId"] is not null
            || !string.IsNullOrEmpty(idempotencyKey) || !string.IsNullOrEmpty(altIdempotencyKey);

        return (new OrgEnvelope(envelopeId, correlationId, sender, target, msgType, parsed.Payload), explicitId);

        string? Field(string name) => obj[name]?.GetValue<string>();
        string? Header(string name) => ctx.Request.Headers[name].FirstOrDefault();
    }

    private static IngressRefusal? Check(HttpContext ctx, IngressHost host, FilesHttp.ParsedIngressBody parsed, OrgEnvelope env)
    {
        // Read only now: an upgrade during a slow upload can turn an outside sender's name into an internal one.
        var spec = host.Engine.ActiveBundle.Spec;
        if (!host.Security.VerifyIngress(ctx, parsed.RawEnvelopeJson, out var signatureError))
            return new IngressRefusal(StatusCodes.Status401Unauthorized, signatureError);
        if (!ServerSecurityPolicy.ValidateExternalIngressEnvelope(spec, env.Sender, env.MsgType, out var senderError))
            return new IngressRefusal(StatusCodes.Status403Forbidden, senderError);
        if (!ExternalIngressGuard.ValidateTarget(spec, env.Target, out var targetError))
            return new IngressRefusal(StatusCodes.Status404NotFound, targetError);
        if (string.IsNullOrWhiteSpace(env.CorrelationId))
            return new IngressRefusal(StatusCodes.Status400BadRequest, "Expected a nonempty correlation ID.", "invalid_payload");
        try { OrgValueTypes.ValidateIngressPayload(spec, env.MsgType, env.Payload); }
        catch (OrgValueTypeException ex)
        {
            return new IngressRefusal(StatusCodes.Status400BadRequest, ex.Message, "invalid_payload");
        }
        return null;
    }

    private static async Task<IResult> DeliverAsync(HttpContext ctx, IngressHost host, OrgEnvelope env, string podIp, ILogger logger)
    {
        var orgId = host.Org?.OrgId;
        try
        {
            using var admitted = host.Engine.IngressAdmission.Admit();
            var delivery = await host.DeliverAsync(env, ctx.RequestAborted);

            ctx.Response.Headers["X-AutoOrg-Ingress-Pod"] = podIp;
            var body = new Dictionary<string, object?>(StringComparer.Ordinal) { ["ok"] = true };
            if (host.Org is { } org)
            {
                body["orgId"] = org.OrgId;
                body["generation"] = org.Generation();
            }
            if (delivery.Outcome is not null) body["outcome"] = delivery.Outcome;
            body["correlationId"] = env.CorrelationId;
            body["envelopeId"] = env.EnvelopeId;
            body["ingressPod"] = podIp;
            if (delivery.Outputs is not null)
                body["externalOutputs"] = delivery.Outputs.Select(o => new { o.Sender, o.MsgType, o.Payload });
            return Results.Json(body);
        }
        catch (IngressBackpressureException ex)
        {
            return ServerJsonHelpers.Backpressure(ctx, ex, env.CorrelationId, orgId);
        }
        catch (OrgSecurityViolationException ex)
        {
            return Failed(host, env, StatusCodes.Status422UnprocessableEntity, ex.Message);
        }
        // A payload its declared types can't hold (e.g. an Int beyond int32) is the client's error.
        catch (OrgValueTypeException ex)
        {
            return Failed(host, env, StatusCodes.Status400BadRequest, ex.Message, "invalid_payload");
        }
        // Retrying doesn't help until an operator migrates the actor. The log has the proof error.
        catch (ActorBundleRejectedException ex)
        {
            logger.LogError(ex, "Ingress to a stopped actor for scope={Scope} correlationId={CorrelationId} envelopeId={EnvelopeId} target={Target} msgType={MsgType}",
                host.Scope, env.CorrelationId, env.EnvelopeId, env.Target, env.MsgType);
            return Failed(host, env, StatusCodes.Status409Conflict,
                $"This {env.Target} is stopped, because its stored bundle does not meet the server's proof policy.", "bundle_rejected");
        }
        catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ctx, ex, out var retryAfter))
        {
            logger.LogWarning(ex, "Transient store error on ingress for scope={Scope} correlationId={CorrelationId} envelopeId={EnvelopeId} target={Target} msgType={MsgType}",
                host.Scope, env.CorrelationId, env.EnvelopeId, env.Target, env.MsgType);
            ctx.Response.Headers["X-AutoOrg-Ingress-Pod"] = podIp;
            return StoreErrorHttp.UnavailableResult(ctx, retryAfter, env.CorrelationId, orgId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ctx.RequestAborted.IsCancellationRequested)
        {
            logger.LogError(ex, "Unhandled ingress error for scope={Scope} correlationId={CorrelationId} envelopeId={EnvelopeId} target={Target} msgType={MsgType}",
                host.Scope, env.CorrelationId, env.EnvelopeId, env.Target, env.MsgType);
            ctx.Response.Headers["X-AutoOrg-Ingress-Pod"] = podIp;
            var body = ErrorBody(host, "Internal server error.", "internal_error");
            body["correlationId"] = env.CorrelationId;
            body["envelopeId"] = env.EnvelopeId;
            body["ingressPod"] = podIp;
            return Results.Json(body, statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static IResult Refused(IngressHost host, IngressRefusal refusal)
        => Results.Json(ErrorBody(host, refusal.Error, refusal.Code), statusCode: refusal.Status);

    private static IResult Failed(IngressHost host, OrgEnvelope env, int status, string error, string? code = null)
    {
        var body = ErrorBody(host, error, code);
        body["correlationId"] = env.CorrelationId;
        return Results.Json(body, statusCode: status);
    }

    private static Dictionary<string, object?> ErrorBody(IngressHost host, string error, string? code)
    {
        var body = new Dictionary<string, object?>(StringComparer.Ordinal) { ["ok"] = false };
        if (code is not null) body["code"] = code;
        body["error"] = error;
        if (host.Org is { } org) body["orgId"] = org.OrgId;
        return body;
    }
}
