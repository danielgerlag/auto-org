using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Visualizer;

public sealed record VisualizerOptions(
    OrgSpec Spec,
    string RawAorgSource,
    string EmittedTlaSource,
    VerificationReport? VerifyReport,
    VerificationReport? CounterexampleDemoReport,
    OrgFabricEngine Engine,
    OrgRuntimeConfig FoundryConfig,
    InteractiveRoleTaskBroker RoleTaskBroker,
    IReadOnlyList<VisualizerScenario> PresetScenarios,
    int Port = 5179,
    Func<string, Dictionary<string, object?>, CancellationToken, Task<Dictionary<string, object?>>>? PrepareInboundPayload = null,
    Func<string>? GetRawAorgSource = null,
    Func<HttpContext, string, bool>? AuthorizeWrite = null,
    SignedRoleTaskVerifier? RoleTaskVerifier = null,
    Func<HttpContext, bool>? AuthorizeRead = null,
    Func<HttpContext, string?, (bool Allowed, int StatusCode, string? Error, string? Principal)>? AuthorizeUnsignedRoleTask = null,
    string? LoginPath = null,
    TimeSpan? SseHeartbeatInterval = null,
    IngressInbox? Inbox = null,
    Func<HttpContext, bool>? AuthorizeAdmin = null,
    object? InductionCounterexample = null,
    bool AllowAnonymousLocalDevelopment = false);

public static class VisualizerAuthorization
{
    public static bool IsLoopbackRequest(HttpContext ctx)
    {
        return IsLoopback(ctx.Connection.LocalIpAddress) && IsLoopback(ctx.Connection.RemoteIpAddress);

        static bool IsLoopback(System.Net.IPAddress? address)
        {
            if (address is null) return false;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            return System.Net.IPAddress.IsLoopback(address);
        }
    }

    public static Func<HttpContext, bool> ReadPolicy(
        Func<HttpContext, bool>? authorizeRead,
        bool allowAnonymousLocalDevelopment)
        => authorizeRead
            ?? (allowAnonymousLocalDevelopment ? IsAnonymousLoopbackRequest : static _ => false);

    public static Func<HttpContext, bool> AnonymousLoopbackPolicy => IsAnonymousLoopbackRequest;

    private static bool IsAnonymousLoopbackRequest(HttpContext ctx)
    {
        if (!IsLoopbackRequest(ctx)) return false;
        var addresses = ctx.RequestServices.GetService<IServer>()?
            .Features.Get<IServerAddressesFeature>()?.Addresses;
        return addresses is { Count: > 0 } && addresses.All(IsLoopbackUrl);
    }

    private static bool IsLoopbackUrl(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)) return false;
        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        var host = uri.Host.Trim('[', ']');
        return System.Net.IPAddress.TryParse(host, out var ip)
            && System.Net.IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
    }
}

public static class AutoOrgVisualizerHost
{
    private static readonly JsonSerializerOptions SnapshotJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static WebApplication BuildApp(VisualizerOptions options)
    {
        var authorizeRead = VisualizerAuthorization.ReadPolicy(
            options.AuthorizeRead, options.AllowAnonymousLocalDevelopment);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(2));
        builder.WebHost.UseUrls($"http://127.0.0.1:{options.Port}");

        var app = builder.Build();
        MapVisualizerEndpoints(app, options, uiPath: "/");
        app.MapGet("/api/role-tasks/pending", (HttpContext ctx) =>
        {
            if (!authorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            return Results.Json(new { pending = options.RoleTaskBroker.GetPending() }, SnapshotJson);
        });
        app.MapGet("/api/telemetry", (HttpContext ctx) =>
            !authorizeRead(ctx)
                ? Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401)
                : Results.Json(options.Engine.GetTelemetrySnapshot()));
        app.MapGet("/api/correlations", (HttpContext ctx) =>
            !authorizeRead(ctx)
                ? Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401)
                : MissionHost.QueryCorrelations(ctx, options.Engine));
        app.MapGet("/api/flights", (HttpContext ctx) =>
            !authorizeRead(ctx)
                ? Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401)
                : MissionHost.QueryFlights(ctx, options.Engine));
        app.MapGet("/api/state/{actor}/keys", (string actor, HttpContext ctx) =>
            !authorizeRead(ctx)
                ? Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401)
                : MissionHost.QueryActorKeys(ctx, options.Engine, actor));
        Func<HttpContext, bool>? sandboxAdminAuth = options.AuthorizeAdmin
            ?? (options.AuthorizeWrite is not null ? ctx => options.AuthorizeWrite(ctx, "sandbox")
            : options.AllowAnonymousLocalDevelopment
                ? VisualizerAuthorization.AnonymousLoopbackPolicy
                : null);
        SandboxHttp.Map(app, "/v1", () => options.Engine.Sandboxes, authorizeRead, sandboxAdminAuth);
        MissionHost.Map(app, "visualizer", "none", Environment.MachineName,
            ["bootstrap", "dispatch", "roleTasks", "roleTaskQueue", "state", "stateKeys", "flights", "correlations", "telemetry", "memories", "stream", "counterfactual",
                .. options.Engine.Sandboxes is not null ? new[] { "sandboxes" } : Array.Empty<string>()],
            authorizeRead, options.LoginPath, authorizeMutation: sandboxAdminAuth);
        return app;
    }

    /// <summary>
    /// Builds the <c>counterexample</c> bootstrap payload driving the UI trace player: the failing report (whose steps
    /// carry structured state, diffs, guards and node ids), the initial state (frame 0) and the violation explanation.
    /// Returns null when there is no failed report with a trace. Never throws.
    /// </summary>
    public static object? BuildCounterexamplePayload(OrgSpec spec, VerificationReport? verifyReport, VerificationReport? demoReport)
    {
        var report = verifyReport is { Passed: false, CounterexampleTrace: not null } ? verifyReport
            : demoReport is { Passed: false, CounterexampleTrace: not null } ? demoReport
            : null;
        if (report is null) return null;
        try
        {
            // Materialize the lazily computed step enrichment here so serialization of the bootstrap response cannot fail on it.
            foreach (var step in report.CounterexampleTrace!)
                _ = (step.State, step.Changes, step.Consumed, step.Sent, step.Guards, step.Node, step.Location);

            TraceState? initialState = null;
            ViolationExplanation? violation = null;
            var verifyDecl = spec.Verifications.FirstOrDefault(v => v.Name == report.VerifyName);
            if (verifyDecl is not null)
            {
                try { initialState = OrgModelChecker.InitialTraceState(spec, verifyDecl); } catch { }
                try { violation = OrgModelChecker.ExplainViolation(spec, verifyDecl, report); } catch { }
            }
            return new { report, initialState, violation };
        }
        catch
        {
            return null;
        }
    }

    public static void MapVisualizerEndpoints(WebApplication app, VisualizerOptions options, string uiPath = "/")
    {
        var authorizeRead = VisualizerAuthorization.ReadPolicy(
            options.AuthorizeRead, options.AllowAnonymousLocalDevelopment);
        var stoppingToken = app.Lifetime.ApplicationStopping;
        var stream = new MissionStream(app, authorizeRead, options.SseHeartbeatInterval ?? TimeSpan.FromSeconds(15));
        const string orgId = "local";
        stoppingToken.Register(stream.Attach(orgId, options.Engine, options.RoleTaskBroker, notifyHotSwap: true));

        void BroadcastSse(string eventType, object payload) => stream.Publish(orgId, eventType, payload);
        var queueGate = new object();
        (long Depth, double OldestAge)? lastQueue = null;

        var uiHtml = LoadEmbeddedUiHtml();
        IReadOnlyList<VisualizerScenario> ScenariosFor(OrgSpec spec) =>
            ReferenceEquals(spec, options.Spec) ? options.PresetScenarios : [];

        app.MapGet(uiPath, (HttpContext ctx) =>
        {
            if (!authorizeRead(ctx))
            {
                if (options.LoginPath is not null
                    && ctx.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
                    return Results.Redirect(options.LoginPath);
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            }
            return Results.Content(uiHtml, "text/html; charset=utf-8");
        });

        app.MapGet("/api/bootstrap", (HttpContext ctx) =>
        {
            if (!authorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            var bundle = options.Engine.ActiveBundle;
            var activeSpec = bundle.Spec;
            var scenarios = ScenariosFor(activeSpec);
            var routes = ExternalRoutes(activeSpec).ToArray();
            var externalMessages = routes.Select(r => r.MsgType).ToHashSet(StringComparer.Ordinal);
            var originalSpec = ReferenceEquals(activeSpec, options.Spec);
            var report = originalSpec ? options.VerifyReport : null;
            var topology = OrgTopologyBuilder.BuildTopology(activeSpec, options.FoundryConfig, report);
            var memories = activeSpec.Memories.ToDictionary(
                m => m.Name,
                m => OrgFabricEngine.MemorySnapshot(options.Engine.Memory, m.Name, declaration: m),
                StringComparer.Ordinal);

            return Results.Json(new
            {
                topology,
                defaultEntry = ResolveDefaultEntry(activeSpec, scenarios, routes),
                dispatchSchema = new
                {
                    routes,
                    messages = activeSpec.Messages.Where(m => externalMessages.Contains(m.Name)),
                    activeSpec.Enums
                },
                bundle = OrgTopologyBuilder.BuildBundleEvidence(bundle),
                aorgSource = options.GetRawAorgSource?.Invoke() ?? options.RawAorgSource,
                tlaSource = originalSpec ? options.EmittedTlaSource : "",
                counterexampleDemo = options.CounterexampleDemoReport,
                counterexample = BuildCounterexamplePayload(activeSpec, report, options.CounterexampleDemoReport)
                    ?? (originalSpec ? options.InductionCounterexample : null),
                scenarios,
                interactiveRoleTasks = options.RoleTaskBroker.InteractiveMode,
                pendingRoleTasks = options.RoleTaskBroker.GetPending(),
                actorStates = options.Engine.GetAllActorStates(),
                memories,
                flights = options.Engine.FlightLog
            }, SnapshotJson);
        });

        async Task<(IResult? Denied, string RawBody)> ReadAuthorizedWriteAsync(HttpContext ctx)
        {
            if (options.AuthorizeWrite is null
                && (!options.AllowAnonymousLocalDevelopment || !VisualizerAuthorization.AnonymousLoopbackPolicy(ctx)))
                return (Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401), "");
            if (RejectUnsafeBrowserWrite(ctx.Request) is { } unsafeWrite)
                return (unsafeWrite, "");
            using var reader = new StreamReader(ctx.Request.Body);
            var rawBody = await reader.ReadToEndAsync(ctx.RequestAborted);
            if (options.AuthorizeWrite is not null && !options.AuthorizeWrite(ctx, rawBody))
                return (Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401), rawBody);
            return (null, rawBody);
        }

        app.MapPost("/api/dispatch", async (HttpContext ctx) =>
        {
            var (denied, rawBody) = await ReadAuthorizedWriteAsync(ctx);
            if (denied is not null)
                return denied;
            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            var activeSpec = options.Engine.ActiveBundle.Spec;
            var defaultEntry = ResolveDefaultEntry(activeSpec, ScenariosFor(activeSpec), ExternalRoutes(activeSpec));

            var corrId = root.TryGetProperty("correlationId", out var cid) && cid.GetString() is { Length: > 0 } sCid
                ? sCid
                : $"RUN-{DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 10000:D4}";
            var extSender = root.TryGetProperty("externalSender", out var es) && es.GetString() is { Length: > 0 } sEs ? sEs : defaultEntry.ExternalSender;
            var target = root.TryGetProperty("targetActor", out var ta) && ta.GetString() is { Length: > 0 } sTa ? sTa : defaultEntry.TargetActor;
            var msgType = root.TryGetProperty("msgType", out var mt) && mt.GetString() is { Length: > 0 } sMt ? sMt : defaultEntry.MsgType;
            if (!ExternalIngressGuard.Validate(activeSpec, extSender, msgType, out var spoofErr))
                return Results.Json(new { ok = false, error = spoofErr }, statusCode: 403);

            var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (root.TryGetProperty("payload", out var pEl) && pEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in pEl.EnumerateObject())
                    payload[prop.Name] = OrgValueTypes.FromJson(prop.Value);
            }
            if (options.PrepareInboundPayload is not null)
                payload = await options.PrepareInboundPayload(msgType, payload, stoppingToken);

            var mdecl = activeSpec.Messages.FirstOrDefault(m => m.Name == msgType);
            var idField = mdecl?.Fields.FirstOrDefault(f => f.TypeName == "Id")?.Name;
            if (idField is not null && (!payload.ContainsKey(idField) || string.IsNullOrWhiteSpace(payload[idField]?.ToString())))
                payload[idField] = corrId;
            else if (idField is not null && payload[idField]?.ToString() is { Length: > 0 } hydratedId)
                corrId = hydratedId;

            BroadcastSse("run_started", new { correlationId = corrId, msgType, target });

            if (options.Inbox is { } inbox)
                return await DispatchThroughInboxAsync(ctx, inbox, root, rawBody, corrId, extSender, target, msgType, payload);

            _ = Task.Run(async () =>
            {
                try
                {
                    await options.Engine.SubmitExternalAsync(corrId, extSender, target, msgType, payload, ct: stoppingToken);
                    BroadcastSse("run_completed", new { correlationId = corrId, ok = true });
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    BroadcastSse("run_completed", new { correlationId = corrId, ok = false, error = ex.Message });
                }
            }, stoppingToken);

            return Results.Accepted(value: new { correlationId = corrId });
        });

        async Task<IResult> DispatchThroughInboxAsync(HttpContext ctx, IngressInbox inbox, JsonElement root, string rawBody, string corrId,
            string extSender, string target, string msgType, Dictionary<string, object?> payload)
        {
            IResult Refused(int status, string? code, string error)
            {
                BroadcastSse("run_completed", new { correlationId = corrId, ok = false, error, code });
                return Results.Json(new { ok = false, correlationId = corrId, code, error }, statusCode: status);
            }

            if (!ExternalIngressGuard.ValidateTarget(inbox.Engine.ActiveBundle.Spec, target, out var targetErr))
                return Refused(404, "target_not_found", targetErr);
            if (!ExternalIngressGuard.ValidateRoute(inbox.Engine.ActiveBundle.Spec, target, extSender, msgType, out var routeErr))
                return Refused(422, "route_rejected", routeErr ?? "The route is not allowed.");
            var envelopeId = root.TryGetProperty("envelopeId", out var eid) && eid.GetString() is { Length: > 0 } sEid ? sEid : Guid.NewGuid().ToString("N");
            IngressAdmitted admitted;
            try
            {
                admitted = await inbox.AdmitAsync(new IngressSubmission(
                    new OrgEnvelope(envelopeId, corrId, extSender, target, msgType, payload),
                    InboxEntryCodec.Sha256Hex(rawBody), inbox.PodId, ResponseMode: "async"), CancellationToken.None);
            }
            catch (IngressRejectedException ex)
            {
                if (ex.RetryAfterSeconds is { } retryAfter) ctx.Response.Headers.RetryAfter = retryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Refused(ex.StatusCode, ex.Code, ex.Message);
            }
            _ = PublishQueueAsync(inbox);
            _ = Task.Run(async () =>
            {
                try
                {
                    var done = await inbox.WaitForTerminalAsync(envelopeId, null, stoppingToken);
                    var ok = done is { Status: InboxStatus.Completed };
                    BroadcastSse("run_completed", new
                    {
                        correlationId = corrId, ok, receiptId = admitted.ReceiptId, status = done?.Status, outcome = done?.Outcome,
                        error = ok ? null : done?.LastError ?? $"The message ended {done?.Status ?? "unknown"}."
                    });
                    await PublishQueueAsync(inbox);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    BroadcastSse("run_completed", new { correlationId = corrId, ok = false, error = ex.Message });
                }
            }, stoppingToken);
            return Results.Accepted(value: new
            {
                correlationId = corrId, envelopeId, receiptId = admitted.ReceiptId, status = admitted.Entry.Status,
                lanePosition = admitted.LanePosition, duplicate = admitted.Duplicate
            });
        }

        // `ingress_queue`: the inbox's depth and oldest entry age, published when they change (drop-oldest like every SSE event).
        async Task PublishQueueAsync(IngressInbox inbox)
        {
            try
            {
                var stats = await inbox.Dispatcher.RefreshStatsAsync(stoppingToken);
                var current = (stats.Depth, Math.Round(stats.OldestAgeSeconds, 1));
                lock (queueGate)
                {
                    if (lastQueue == current) return;
                    lastQueue = current;
                }
                BroadcastSse("ingress_queue", new { depth = stats.Depth, oldestAge = current.Item2, dead = stats.Dead, lanes = stats.Lanes });
            }
            catch (OperationCanceledException) { }
            catch (Exception) when (!stoppingToken.IsCancellationRequested) { }
        }

        if (options.Inbox is { } queueInbox)
        {
            _ = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                try
                {
                    while (await timer.WaitForNextTickAsync(stoppingToken))
                        if (stream.HasSubscribers) await PublishQueueAsync(queueInbox);
                }
                catch (OperationCanceledException) { }
            }, stoppingToken);
        }

        app.MapPost("/api/role-tasks/{taskId}/respond", async (string taskId, HttpContext ctx) =>
        {
            var (denied, rawBody) = await ReadAuthorizedWriteAsync(ctx);
            if (denied is not null)
                return denied;
            if (JsonNode.Parse(rawBody) is not JsonObject body)
                return Results.Json(new { resolved = false, error = "Expected a JSON object." }, statusCode: 400);
            var pending = options.RoleTaskBroker.GetPending().FirstOrDefault(x => x.TaskId == taskId);
            if (pending is null) return Results.NotFound(new { resolved = false });

            string principal = body["principal"]?.GetValue<string>() is { Length: > 0 } p ? p : "operator@local";
            string? reason = body["reason"]?.GetValue<string>();
            var respDict = RoleTaskResponseBinding.ReadResponseObject(body);
            var activeSpec = options.Engine.ActiveBundle.Spec;
            var taskDecl = activeSpec.RoleTaskDecls.FirstOrDefault(t => t.Name == pending.TaskName);
            if (taskDecl is null)
                return Results.Json(new { resolved = false, error = $"Unknown task '{pending.TaskName}'." }, statusCode: 400);
            if (!RoleTaskCodec.TryValidateResponse(activeSpec, taskDecl, respDict, out var coerced, out var verr))
                return Results.Json(new { resolved = false, error = verr }, statusCode: 400);
            respDict = coerced;
            var respSha = RoleTaskCodec.ComputeResponseSha256(taskDecl, coerced);
            var suppliedSha = body["responseSha256"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(suppliedSha) && !string.Equals(suppliedSha, respSha, StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { resolved = false, error = "Response payload does not match responseSha256." }, statusCode: 400);

            if (options.RoleTaskVerifier is not null)
            {
                var submission = new SignedRoleTaskResponse(
                    pending.CorrelationId, pending.ActorName, pending.ActorKey, pending.RoleName, pending.TaskName,
                    pending.BoundHash, taskId, principal, respDict,
                    respSha,
                    RoleTaskResponseBinding.ExpiresAt(body),
                    body["signatureHex"]?.GetValue<string>() ?? "", reason);
                if (!options.RoleTaskVerifier.TryAccept(submission, out var err, out var reused))
                    return Results.Json(new { resolved = false, error = err }, statusCode: reused ? 409 : 403);
            }
            else if (options.AuthorizeUnsignedRoleTask is not null)
            {
                var early = options.AuthorizeUnsignedRoleTask(ctx, null);
                if (!early.Allowed)
                    return Results.Json(new { resolved = false, error = early.Error }, statusCode: early.StatusCode);
                var late = options.AuthorizeUnsignedRoleTask(ctx, pending.RoleName);
                if (!late.Allowed)
                    return Results.Json(new { resolved = false, error = late.Error }, statusCode: late.StatusCode);
                if (!string.IsNullOrWhiteSpace(late.Principal))
                    principal = late.Principal;
            }

            bool resolved = options.RoleTaskBroker.TryResolve(taskId, respDict, principal, reason);
            return resolved ? Results.Ok(new { resolved = true }) : Results.NotFound(new { resolved = false });
        });

        app.MapPost("/api/role-tasks/mode", async (HttpContext ctx) =>
        {
            var (denied, rawBody) = await ReadAuthorizedWriteAsync(ctx);
            if (denied is not null)
                return denied;
            using var doc = JsonDocument.Parse(rawBody);
            bool interactive = doc.RootElement.GetProperty("interactive").GetBoolean();
            options.RoleTaskBroker.InteractiveMode = interactive;
            BroadcastSse("role_task_mode", new { interactive });
            return Results.Ok(new { interactive });
        });

        app.MapPost("/api/memory/{storeName}/curate", async (string storeName, HttpContext ctx) =>
        {
            var (denied, rawBody) = await ReadAuthorizedWriteAsync(ctx);
            if (denied is not null)
                return denied;
            if (!options.Engine.ActiveBundle.Spec.Memories.Any(m => m.Name == storeName))
                return Results.NotFound(new { error = $"Unknown memory store '{storeName}'." });
            if (JsonNode.Parse(rawBody) is not JsonObject body)
                return Results.BadRequest(new { error = "Expected a JSON object." });
            if (body["index"] is JsonValue index && index.GetValueKind() == JsonValueKind.Number && !index.TryGetValue<int>(out _))
                return Results.BadRequest(new { error = "Expected an integer index." });
            var action = body["action"]?.GetValue<string>() ?? "promote";
            if (MemoryCuration.Apply(options.Engine.Memory, storeName, "Curator", body, action, out var count) is { } error)
                return error;

            options.Engine.BroadcastMemorySnapshot(storeName, "curator");
            return Results.Ok(new { action, promoted = count });
        });

        CounterfactualHttp.Map(app, "/api/counterfactual", () => options.Engine, () => options.FoundryConfig.TunableOverrides,
            () => options.GetRawAorgSource?.Invoke() ?? options.RawAorgSource, authorizeRead);
    }

    /// <summary>
    /// Blocks cross-site request forgery on state-changing visualizer endpoints. The body must be
    /// <c>application/json</c>, which a cross-site form or no-preflight fetch cannot send, and a browser
    /// <c>Origin</c> or <c>Sec-Fetch-Site</c> header must show the request came from the same origin.
    /// </summary>
    internal static IResult? RejectUnsafeBrowserWrite(HttpRequest request)
    {
        if (!request.HasJsonContentType())
            return Results.Json(new { ok = false, error = "Content-Type must be application/json." }, statusCode: 415);

        var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
        if (fetchSite.Length > 0
            && !fetchSite.Equals("same-origin", StringComparison.OrdinalIgnoreCase)
            && !fetchSite.Equals("none", StringComparison.OrdinalIgnoreCase))
            return Results.Json(new { ok = false, error = "Cross-origin requests are not allowed." }, statusCode: 403);

        var origin = request.Headers.Origin.ToString();
        if (origin.Length > 0 && !IsSameOrigin(origin, request))
            return Results.Json(new { ok = false, error = "Cross-origin requests are not allowed." }, statusCode: 403);
        return null;
    }

    private static bool IsSameOrigin(string origin, HttpRequest request)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri) || originUri.Scheme is not ("http" or "https"))
            return false;
        var forwardedHost = request.Headers["X-Forwarded-Host"].ToString().Split(',')[0].Trim();
        foreach (var host in new[] { request.Host.Value, forwardedHost })
        {
            if (string.IsNullOrEmpty(host)
                || !Uri.TryCreate($"{originUri.Scheme}://{host}", UriKind.Absolute, out var hostUri))
                continue;
            if (string.Equals(hostUri.Host, originUri.Host, StringComparison.OrdinalIgnoreCase) && hostUri.Port == originUri.Port)
                return true;
        }
        return false;
    }

    private sealed record DispatchRoute(string ExternalSender, string TargetActor, string MsgType);

    private static IEnumerable<DispatchRoute> ExternalRoutes(OrgSpec spec)
    {
        var actors = from actor in spec.Actors
                     from handler in actor.Handlers
                     where handler.HandlerKind == "message"
                     from sender in handler.AllowedSources
                     select new DispatchRoute(sender, actor.Name, handler.MsgType);
        var agents = from agent in spec.Agents
                     from message in agent.Receives
                     select new DispatchRoute("*", agent.Name, message);
        var declared = spec.Messages.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        return actors.Concat(agents).Where(r => declared.Contains(r.MsgType)
            && ExternalIngressGuard.ValidateTarget(spec, r.TargetActor, out _)
            && ExternalIngressGuard.Validate(spec, r.ExternalSender, r.MsgType, out _)).Distinct();
    }

    private sealed record DefaultEntryInfo(
        string ExternalSender,
        string TargetActor,
        string MsgType,
        string? IdField,
        IReadOnlyList<FieldDecl> Fields);

    private static DefaultEntryInfo ResolveDefaultEntry(OrgSpec spec, IReadOnlyList<VisualizerScenario> presets,
        IEnumerable<DispatchRoute> routes)
    {
        string sender, target, msgType;
        if (presets.Count > 0)
        {
            sender = presets[0].ExternalSender;
            target = presets[0].TargetActor;
            msgType = presets[0].MsgType;
        }
        else if (spec.Verifications.FirstOrDefault()?.ExternalEmits.FirstOrDefault() is { } ext)
        {
            sender = ext.ExternalName;
            target = ext.TargetActor;
            msgType = ext.MsgType;
        }
        else if (routes.FirstOrDefault() is { } route)
        {
            sender = route.ExternalSender == "*" ? "World" : route.ExternalSender;
            target = route.TargetActor;
            msgType = route.MsgType;
        }
        else
        {
            var firstActor = spec.Actors.FirstOrDefault();
            var firstHandler = firstActor?.Handlers.FirstOrDefault();
            sender = firstHandler?.AllowedSources.FirstOrDefault(s => !ExternalIngressGuard.IsInternalPrincipal(spec, s)) ?? "World";
            target = firstActor?.Name ?? spec.Agents.FirstOrDefault()?.Name ?? "";
            msgType = firstHandler?.MsgType ?? spec.Messages.FirstOrDefault()?.Name ?? "";
        }

        var fields = spec.Messages.FirstOrDefault(m => m.Name == msgType)?.Fields ?? [];
        var idField = fields.FirstOrDefault(f => f.TypeName == "Id")?.Name;
        return new DefaultEntryInfo(sender, target, msgType, idField, fields);
    }

    private static string LoadEmbeddedUiHtml()
    {
        var asm = Assembly.GetExecutingAssembly();
        var resName = asm.GetManifestResourceNames().First(n => n.EndsWith("ui.html", StringComparison.Ordinal));
        using var stream = asm.GetManifestResourceStream(resName)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
