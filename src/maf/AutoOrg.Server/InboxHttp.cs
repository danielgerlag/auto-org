using System.Diagnostics;
using System.Globalization;
using System.Text;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>
/// Outcome of <see cref="InboxHttp.SubmitCoreAsync"/>: the status and body an HTTP client would get, the headers to send,
/// and the admitted entry (null when the request was refused before admission). <see cref="ClientGone"/> means the caller
/// disconnected while waiting; the admitted work continues.
/// </summary>
internal sealed record InboxSubmitResult(
    int StatusCode,
    Dictionary<string, object?>? Body,
    Dictionary<string, string> Headers,
    IngressAdmitted? Admission,
    InboxEntry? Entry,
    bool ClientGone = false)
{
    public bool Admitted => Admission is not null;

    public static InboxSubmitResult Of(int status, Dictionary<string, object?> body) =>
        new(status, body, new Dictionary<string, string>(StringComparer.Ordinal), null, null);

    public static InboxSubmitResult Gone(IngressAdmitted admitted) =>
        new(0, null, new Dictionary<string, string>(StringComparer.Ordinal), admitted, admitted.Entry, ClientGone: true);

    public IResult ToHttp(HttpContext ctx)
    {
        if (ClientGone) return Results.Empty;
        foreach (var (k, v) in Headers) ctx.Response.Headers[k] = v;
        return Results.Json(Body, statusCode: StatusCode);
    }
}

/// <summary>The inbox a receipt or admin request addresses, the policy that verifies its ingress signatures, or the error to return.</summary>
internal sealed record InboxRouteTarget(IngressInbox? Inbox, ServerSecurityPolicy? IngressSecurity, IResult? Error)
{
    public static InboxRouteTarget Of(IngressInbox inbox, ServerSecurityPolicy ingressSecurity) => new(inbox, ingressSecurity, null);
    public static InboxRouteTarget Fail(IResult error) => new(null, null, error);
}

/// <summary>
/// HTTP contract of the durable ingress inbox (`docs/server.md`, "Durable ingress inbox"): submission responses,
/// receipts at `GET /v1/inbox/{receiptId}` (`/v1/orgs/{orgId}/inbox/{receiptId}` in API mode), and the admin-only
/// list/stats/requeue/cancel/delete endpoints under the same prefix.
/// </summary>
internal static class InboxHttp
{
    public const string ReceiptRoute = "/v1/inbox";
    public const string OrgReceiptRoute = "/v1/orgs/{orgId}/inbox";

    public static string OrgReceiptBase(string orgId) => $"/v1/orgs/{Uri.EscapeDataString(orgId)}/inbox";

    /// <summary>
    /// Admits an ingress request that already passed the edge checks (size, parse, HMAC, spoof guard, target), then
    /// waits per `Prefer` / `[ingress] mode` / `sync_wait_sec`. The wait follows the client; the work never does.
    /// </summary>
    /// <remarks>
    /// <paramref name="receiptBase"/> is the receipt route the `Location` header points at. <paramref name="answerAtOnce"/>
    /// admits without waiting (a paused API-mode org that buffers: nothing drains until it resumes).
    /// <paramref name="extra"/> adds host fields (API mode: <c>orgId</c>, <c>generation</c>) to every body.
    /// </remarks>
    public static async Task<IResult> SubmitAsync(
        HttpContext ctx, IngressInbox inbox, OrgEnvelope env, string rawBody, bool explicitEnvelopeId, string authenticated, string ingressPod,
        string receiptBase = ReceiptRoute, bool answerAtOnce = false, IReadOnlyDictionary<string, object?>? extra = null)
    {
        var (wait, applied) = inbox.Options.ResolveWait(ctx.Request.Headers["Prefer"].ToString());
        if (answerAtOnce) wait = TimeSpan.Zero;
        var result = await SubmitCoreAsync(inbox, env, rawBody, explicitEnvelopeId, authenticated, ingressPod, wait, receiptBase, extra, ctx.RequestAborted)
            .ConfigureAwait(false);
        if (result.Admitted && applied is not null) result.Headers["Preference-Applied"] = applied;
        return result.ToHttp(ctx);
    }

    /// <summary>
    /// The transport-neutral half of <see cref="SubmitAsync"/>: idempotency-key policy, route preflight, durable
    /// admission, the bounded wait (<paramref name="wait"/> null = until terminal, zero = answer at once) and the
    /// response body/headers. HTTP ingress and the MCP gateway both run exactly this path.
    /// </summary>
    public static async Task<InboxSubmitResult> SubmitCoreAsync(
        IngressInbox inbox, OrgEnvelope env, string rawBody, bool explicitEnvelopeId, string authenticated, string ingressPod,
        TimeSpan? wait, string receiptBase = ReceiptRoute, IReadOnlyDictionary<string, object?>? extra = null,
        CancellationToken clientAborted = default)
    {
        var corrId = env.CorrelationId;
        if (inbox.Options.RequireIdempotencyKey && !explicitEnvelopeId)
            return InboxSubmitResult.Of(400, Body(extra, ("ok", false), ("code", "idempotency_key_required"),
                ("error", "An envelopeId or Idempotency-Key is required."), ("correlationId", corrId)));
        if (!ExternalIngressGuard.ValidateRoute(inbox.Engine.ActiveBundle.Spec, env.Target, env.Sender, env.MsgType, out var routeErr))
            return InboxSubmitResult.Of(422, Body(extra, ("ok", false), ("error", routeErr), ("correlationId", corrId)));

        IngressAdmitted admitted;
        try
        {
            admitted = await inbox.AdmitAsync(new IngressSubmission(
                env, InboxEntryCodec.Sha256Hex(Encoding.UTF8.GetBytes(rawBody)), ingressPod, authenticated,
                wait == TimeSpan.Zero ? "async" : "sync", Activity.Current?.Id), CancellationToken.None).ConfigureAwait(false);
        }
        catch (IngressRejectedException ex)
        {
            return RejectedResult(ex, corrId, extra);
        }

        var headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-AutoOrg-Ingress-Pod"] = ingressPod };
        if (admitted.Duplicate) headers["X-AutoOrg-Idempotent-Replay"] = "true";

        var entry = admitted.Entry;
        if (!InboxStatus.IsTerminal(entry.Status) && wait != TimeSpan.Zero)
        {
            try { entry = await inbox.WaitForTerminalAsync(entry.EnvelopeId, wait, clientAborted).ConfigureAwait(false) ?? entry; }
            catch (OperationCanceledException) when (clientAborted.IsCancellationRequested) { return InboxSubmitResult.Gone(admitted); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[ingress] wait failed after admission for {inbox.Scope}/{entry.EnvelopeId}; returning 202 receipt: {ex.Message}");
                return AcceptedReceiptResult(inbox, entry, admitted, admitted.LanePosition, receiptBase, extra, headers);
            }
        }
        try
        {
            return await EntryResponseAsync(inbox, entry, admitted, ingressPod, receiptBase, extra, headers).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (clientAborted.IsCancellationRequested)
        {
            return InboxSubmitResult.Gone(admitted);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ingress] response read failed after admission for {inbox.Scope}/{entry.EnvelopeId}; returning 202 receipt: {ex.Message}");
            return AcceptedReceiptResult(inbox, entry, admitted, admitted.LanePosition, receiptBase, extra, headers);
        }
    }

    private static InboxSubmitResult AcceptedReceiptResult(
        IngressInbox inbox,
        InboxEntry entry,
        IngressAdmitted admitted,
        long? lanePosition,
        string receiptBase,
        IReadOnlyDictionary<string, object?>? extra,
        Dictionary<string, string> headers)
    {
        headers["Location"] = $"{receiptBase}/{admitted.ReceiptId}";
        headers["Retry-After"] = inbox.ReceiptRetryAfterSeconds(lanePosition).ToString(CultureInfo.InvariantCulture);
        return new InboxSubmitResult(StatusCodes.Status202Accepted, Body(extra,
            ("ok", true),
            ("accepted", true),
            ("receiptId", admitted.ReceiptId),
            ("status", entry.Status),
            ("correlationId", entry.Envelope.CorrelationId),
            ("envelopeId", entry.EnvelopeId),
            ("lanePosition", lanePosition)), headers, admitted, entry);
    }

    private static Dictionary<string, object?> Body(IReadOnlyDictionary<string, object?>? extra, params (string Key, object? Value)[] fields)
    {
        var body = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in fields) body[k] = v;
        if (extra is not null)
            foreach (var (k, v) in extra) body[k] = v;
        return body;
    }

    private static async Task<InboxSubmitResult> EntryResponseAsync(IngressInbox inbox, InboxEntry entry, IngressAdmitted admitted, string ingressPod,
        string receiptBase, IReadOnlyDictionary<string, object?>? extra, Dictionary<string, string> headers)
    {
        var corrId = entry.Envelope.CorrelationId;
        if (InboxStatus.IsTerminal(entry.Status))
        {
            var status = IngressInbox.TerminalStatusCode(entry);
            if (status == 200)
            {
                var outputs = await inbox.OutputsForAsync(entry).ConfigureAwait(false);
                return new InboxSubmitResult(200, Body(extra,
                    ("ok", true),
                    ("correlationId", corrId),
                    ("envelopeId", entry.EnvelopeId),
                    ("ingressPod", ingressPod),
                    ("externalOutputs", outputs.Select(o => new { o.Sender, o.MsgType, o.Payload }).ToList()),
                    ("receiptId", admitted.ReceiptId),
                    ("status", entry.Status),
                    ("outcome", entry.Outcome)), headers, admitted, entry);
            }
            return new InboxSubmitResult(status, Body(extra,
                ("ok", false),
                ("code", entry.Outcome ?? entry.Status),
                ("error", IngressInbox.PublicError(entry) ?? $"The message ended {entry.Status}."),
                ("correlationId", corrId),
                ("envelopeId", entry.EnvelopeId),
                ("receiptId", admitted.ReceiptId),
                ("status", entry.Status),
                ("outcome", entry.Outcome)), headers, admitted, entry);
        }

        var position = await inbox.Store.LanePositionAsync(inbox.Scope, entry.EnvelopeId).ConfigureAwait(false);
        return AcceptedReceiptResult(inbox, entry, admitted, position, receiptBase, extra, headers);
    }

    private static InboxSubmitResult RejectedResult(IngressRejectedException ex, string? correlationId, IReadOnlyDictionary<string, object?>? extra)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ex.RetryAfterSeconds is { } retry)
            headers["Retry-After"] = retry.ToString(CultureInfo.InvariantCulture);
        return new InboxSubmitResult(ex.StatusCode,
            Body(extra, ("ok", false), ("code", ex.Code), ("error", ex.Message), ("correlationId", correlationId)), headers, null, null);
    }

    public static IResult Rejected(HttpContext ctx, IngressRejectedException ex, string? correlationId, IReadOnlyDictionary<string, object?>? extra = null)
    {
        if (ex.RetryAfterSeconds is { } retry)
            ctx.Response.Headers.RetryAfter = retry.ToString(CultureInfo.InvariantCulture);
        return Results.Json(Body(extra, ("ok", false), ("code", ex.Code), ("error", ex.Message), ("correlationId", correlationId)), statusCode: ex.StatusCode);
    }

    /// <summary>Appliance (one org): receipts and admin endpoints under `/v1/inbox`.</summary>
    public static void MapEndpoints(WebApplication app, IngressInbox inbox, ServerSecurityPolicy security)
    {
        var target = Task.FromResult(InboxRouteTarget.Of(inbox, security));
        MapEndpoints(app, ReceiptRoute, _ => target, security);
    }

    /// <summary>
    /// Receipt reads need the capability in the path. With `ingress_hmac_secret` set they also need an ingress signature
    /// over the GET (empty body) or the read credential. Admin endpoints need the admin credential and are never on the
    /// public port. <paramref name="resolve"/> picks the inbox per request (API mode: the mounted org of `{orgId}`), so a
    /// receipt of one org is never found through another org's route.
    /// </summary>
    public static void MapEndpoints(WebApplication app, string routePrefix, Func<HttpContext, Task<InboxRouteTarget>> resolve, ServerSecurityPolicy hostSecurity)
    {
        app.MapGet($"{routePrefix}/{{receiptId}}", async (string receiptId, HttpContext ctx) =>
        {
            var resolved = await resolve(ctx).ConfigureAwait(false);
            if (resolved.Error is { } err) return err;
            var inbox = resolved.Inbox!;
            var ingressSecurity = resolved.IngressSecurity!;
            if (ingressSecurity.HasIngressSecret
                && !(hostSecurity.ReadAuthRequired && hostSecurity.AuthorizeRead(ctx))
                && !ingressSecurity.VerifyIngress(ctx, "", out _))
                return Results.Json(new { ok = false, error = "A signed request or the read credential is required to read receipts." }, statusCode: 401);
            var entry = await inbox.FindByReceiptAsync(receiptId).ConfigureAwait(false);
            if (entry is null)
                return Results.Json(new { ok = false, error = "Unknown or expired receipt." }, statusCode: 404);
            var (_, waitSeconds) = IngressInboxOptions.ParsePrefer(ctx.Request.Headers["Prefer"].ToString());
            if (waitSeconds is { } w && !InboxStatus.IsTerminal(entry.Status))
            {
                var capped = TimeSpan.FromSeconds(Math.Min(w, inbox.Options.MaxPreferWait.TotalSeconds));
                try { entry = await inbox.WaitForTerminalAsync(entry.EnvelopeId, capped, ctx.RequestAborted).ConfigureAwait(false) ?? entry; }
                catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { return Results.Empty; }
                ctx.Response.Headers["Preference-Applied"] = $"wait={capped.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)}";
            }
            var body = await inbox.ReceiptAsync(entry, receiptId).ConfigureAwait(false);
            if (!InboxStatus.IsTerminal(entry.Status))
                ctx.Response.Headers.RetryAfter = inbox.ReceiptRetryAfterSeconds(body["lanePosition"] as long?).ToString(CultureInfo.InvariantCulture);
            return Results.Json(body);
        });

        async Task<(IngressInbox? Inbox, IResult? Denied)> AdminAsync(HttpContext ctx)
        {
            if (!hostSecurity.AuthorizeAdmin(ctx, allowSessionCookie: false))
                return (null, Results.Json(new { ok = false, error = ServerSecurityPolicy.AdminUnauthorizedError }, statusCode: 401));
            var resolved = await resolve(ctx).ConfigureAwait(false);
            return resolved.Error is { } err ? (null, err) : (resolved.Inbox, null);
        }

        app.MapGet(routePrefix, async (HttpContext ctx) =>
        {
            var (inbox, denied) = await AdminAsync(ctx).ConfigureAwait(false);
            if (denied is not null) return denied;
            var status = ctx.Request.Query["status"].FirstOrDefault();
            if (status is not null && !InboxStatus.All.Contains(status))
                return Results.Json(new { ok = false, error = $"Unknown status '{status}'. Expected one of: {string.Join(", ", InboxStatus.All)}." }, statusCode: 400);
            var limit = int.TryParse(ctx.Request.Query["limit"].FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var l) ? Math.Clamp(l, 1, 500) : 100;
            var page = await inbox!.Store.ListAsync(inbox.Scope, status, ctx.Request.Query["cursor"].FirstOrDefault(), limit).ConfigureAwait(false);
            return Results.Json(new
            {
                scope = inbox.Scope,
                entries = page.Entries.Select(e => new
                {
                    envelopeId = e.EnvelopeId,
                    correlationId = e.Envelope.CorrelationId,
                    target = e.Envelope.Target,
                    msgType = e.Envelope.MsgType,
                    sender = e.Envelope.Sender,
                    lane = e.LaneKey,
                    laneSeq = e.LaneSeq,
                    status = e.Status,
                    outcome = e.Outcome,
                    attempts = e.Attempts,
                    lastError = e.LastError,
                    admittedAt = InboxEntryCodec.FormatTimestamp(e.Admission.AdmittedAtUtc),
                    nextAttemptAt = e.NextAttemptAtUtc is { } n ? InboxEntryCodec.FormatTimestamp(n) : null
                }),
                nextCursor = page.NextCursor
            });
        });

        app.MapGet($"{routePrefix}/stats", async (HttpContext ctx) =>
        {
            var (inbox, denied) = await AdminAsync(ctx).ConfigureAwait(false);
            if (denied is not null) return denied;
            var stats = await inbox!.Dispatcher.RefreshStatsAsync().ConfigureAwait(false);
            return Results.Json(new
            {
                scope = inbox.Scope,
                depth = stats.Depth,
                oldestAgeSec = stats.OldestAgeSeconds,
                handedOff = stats.HandedOff,
                dead = stats.Dead,
                topLanes = stats.TopLanes.Select(l => new { lane = l.LaneKey, depth = l.Depth }),
                lanes = stats.Lanes,
                dispatcherRunning = inbox.Dispatcher.Running,
                dispatcherPaused = inbox.Dispatcher.Paused,
                dispatching = inbox.Dispatcher.Dispatching,
                cascading = inbox.Dispatcher.Cascading,
                capabilities = inbox.Store.Capabilities
            });
        });

        app.MapPost($"{routePrefix}/{{envelopeId}}/requeue", async (string envelopeId, HttpContext ctx) =>
        {
            var (inbox, denied) = await AdminAsync(ctx).ConfigureAwait(false);
            if (denied is not null) return denied;
            if (!await inbox!.Store.RequeueAsync(inbox.Scope, envelopeId).ConfigureAwait(false))
                return await NotChangedAsync(inbox, envelopeId, "Only dead entries can be requeued.").ConfigureAwait(false);
            inbox.Dispatcher.Signal();
            return Results.Json(new { ok = true, envelopeId, status = InboxStatus.Queued });
        });

        app.MapPost($"{routePrefix}/{{envelopeId}}/cancel", async (string envelopeId, HttpContext ctx) =>
        {
            var (inbox, denied) = await AdminAsync(ctx).ConfigureAwait(false);
            if (denied is not null) return denied;
            if (!await inbox!.Store.CancelAsync(inbox.Scope, envelopeId, inbox.Options.DedupRetention).ConfigureAwait(false))
                return await NotChangedAsync(inbox, envelopeId, "Only queued entries can be cancelled.").ConfigureAwait(false);
            inbox.NotifyChanged(envelopeId);
            return Results.Json(new { ok = true, envelopeId, status = InboxStatus.Cancelled });
        });

        app.MapDelete($"{routePrefix}/{{envelopeId}}", async (string envelopeId, HttpContext ctx) =>
        {
            var (inbox, denied) = await AdminAsync(ctx).ConfigureAwait(false);
            if (denied is not null) return denied;
            if (!await inbox!.Store.DeleteAsync(inbox.Scope, envelopeId).ConfigureAwait(false))
                return await NotChangedAsync(inbox, envelopeId, "Only completed, failed, dead, or cancelled entries can be deleted.").ConfigureAwait(false);
            inbox.Dispatcher.Signal();
            return Results.Json(new { ok = true, envelopeId, deleted = true });
        });
    }

    private static async Task<IResult> NotChangedAsync(IngressInbox inbox, string envelopeId, string error)
    {
        var entry = await inbox.Store.GetAsync(inbox.Scope, envelopeId).ConfigureAwait(false);
        return entry is null
            ? Results.Json(new { ok = false, error = $"Unknown inbox entry '{envelopeId}'." }, statusCode: 404)
            : Results.Json(new { ok = false, code = "invalid_status", status = entry.Status, error }, statusCode: 409);
    }

    public static object Health(IngressInbox? inbox) => inbox is null ? new { enabled = false } : (object)new
    {
        enabled = true,
        depth = inbox.CachedStats.Depth,
        oldestAgeSec = inbox.CachedStats.OldestAgeSeconds,
        dead = inbox.CachedStats.Dead,
        handedOff = inbox.CachedStats.HandedOff,
        dispatcherRunning = inbox.Dispatcher.Running,
        dispatching = inbox.Dispatcher.Dispatching,
        cascading = inbox.Dispatcher.Cascading
    };
}
