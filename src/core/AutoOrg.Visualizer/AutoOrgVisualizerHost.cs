using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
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
    InteractiveApprovalBroker ApprovalBroker,
    IReadOnlyList<VisualizerScenario> PresetScenarios,
    int Port = 5179,
    Func<string, Dictionary<string, object?>, CancellationToken, Task<Dictionary<string, object?>>>? PrepareInboundPayload = null,
    Func<string>? GetRawAorgSource = null,
    Func<HttpContext, string, bool>? AuthorizeWrite = null,
    SignedApprovalVerifier? ApprovalVerifier = null,
    Func<HttpContext, bool>? AuthorizeRead = null,
    Func<HttpContext, string?, (bool Allowed, int StatusCode, string? Error, string? Principal)>? AuthorizeUnsignedApproval = null,
    string? LoginPath = null,
    TimeSpan? SseHeartbeatInterval = null,
    IngressInbox? Inbox = null);

public static class AutoOrgVisualizerHost
{
    public static WebApplication BuildApp(VisualizerOptions options)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(2));
        builder.WebHost.UseUrls($"http://127.0.0.1:{options.Port}");

        var app = builder.Build();
        MapVisualizerEndpoints(app, options, uiPath: "/");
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
        var jsonOpts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        var sseSubscribers = new ConcurrentDictionary<Guid, Channel<string>>();
        var stoppingToken = app.Lifetime.ApplicationStopping;
        stoppingToken.Register(() =>
        {
            foreach (var (_, ch) in sseSubscribers)
                ch.Writer.TryComplete();
        });

        void BroadcastSse(string eventType, object payload)
        {
            if (sseSubscribers.IsEmpty) return;
            var json = JsonSerializer.Serialize(new { eventType, payload }, jsonOpts);
            foreach (var (_, ch) in sseSubscribers)
                ch.Writer.TryWrite(json);
        }
        var queueGate = new object();
        (long Depth, double OldestAge)? lastQueue = null;

        options.Engine.OnSignal += sig => BroadcastSse(sig.Type, new { correlationId = sig.CorrelationId, data = sig.Data });
        options.ApprovalBroker.OnApprovalPending += pending => BroadcastSse("approval_pending", pending);
        options.ApprovalBroker.OnApprovalResolved += (reqId, dec) => BroadcastSse("approval_resolved", new { requestId = reqId, decision = dec });

        var uiHtml = LoadEmbeddedUiHtml();
        var defaultEntry = ResolveDefaultEntry(options.Spec, options.PresetScenarios);

        app.MapGet(uiPath, (HttpContext ctx) =>
        {
            if (options.AuthorizeRead is not null && !options.AuthorizeRead(ctx))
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
            if (options.AuthorizeRead is not null && !options.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            var activeSpec = options.Engine.ActiveBundle.Spec;
            var topology = OrgTopologyBuilder.BuildTopology(activeSpec, options.FoundryConfig, options.VerifyReport);
            var memories = activeSpec.Memories.ToDictionary(
                m => m.Name,
                m => new
                {
                    kind = m.Kind.ToString(),
                    classification = m.Classification,
                    canonical = options.Engine.Memory.PeekCanonical(m.Name),
                    staged = options.Engine.Memory.PeekStaged(m.Name).Select(s => new { proposedBy = s.ProposedBy, entry = s.Entry }).ToList()
                },
                StringComparer.Ordinal);

            return Results.Json(new
            {
                topology,
                defaultEntry,
                bundle = new
                {
                    contractSha256 = options.Engine.ActiveBundle.ContractSha256,
                    lawSha256 = options.Engine.ActiveBundle.LawSha256,
                    attestation = options.Engine.ActiveBundle.Attestation
                },
                aorgSource = options.GetRawAorgSource?.Invoke() ?? options.RawAorgSource,
                tlaSource = options.EmittedTlaSource,
                counterexampleDemo = options.CounterexampleDemoReport,
                counterexample = BuildCounterexamplePayload(activeSpec, options.VerifyReport, options.CounterexampleDemoReport),
                scenarios = options.PresetScenarios,
                interactiveApprovals = options.ApprovalBroker.InteractiveMode,
                pendingApprovals = options.ApprovalBroker.GetPending(),
                actorStates = options.Engine.GetAllActorStates(),
                memories,
                flights = options.Engine.FlightLog
            }, jsonOpts);
        });

        app.MapGet("/api/stream", async (HttpContext ctx) =>
        {
            if (options.AuthorizeRead is not null && !options.AuthorizeRead(ctx))
            {
                ctx.Response.StatusCode = 401;
                return;
            }
            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers.Connection = "keep-alive";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";

            var id = Guid.NewGuid();
            var ch = Channel.CreateBounded<string>(new BoundedChannelOptions(256)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true
            });
            sseSubscribers[id] = ch;
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, stoppingToken);
            var ct = linkedCts.Token;
            var heartbeat = options.SseHeartbeatInterval ?? TimeSpan.FromSeconds(15);
            var writeGate = new SemaphoreSlim(1, 1);

            async Task WriteFrameAsync(string frame, CancellationToken writeCt)
            {
                await writeGate.WaitAsync(writeCt).ConfigureAwait(false);
                try
                {
                    await ctx.Response.WriteAsync(frame, writeCt).ConfigureAwait(false);
                    await ctx.Response.Body.FlushAsync(writeCt).ConfigureAwait(false);
                }
                finally
                {
                    writeGate.Release();
                }
            }

            try
            {
                await WriteFrameAsync($"data: {{\"eventType\":\"connected\",\"payload\":{{\"subscriberId\":\"{id}\"}}}}\n\n", ct);

                using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var pump = heartbeat > TimeSpan.Zero
                    ? Task.Run(async () =>
                    {
                        using var timer = new PeriodicTimer(heartbeat);
                        while (await timer.WaitForNextTickAsync(pumpCts.Token).ConfigureAwait(false))
                            await WriteFrameAsync(": ping\n\n", pumpCts.Token).ConfigureAwait(false);
                    }, pumpCts.Token)
                    : Task.CompletedTask;

                try
                {
                    await foreach (var msg in ch.Reader.ReadAllAsync(ct))
                        await WriteFrameAsync($"data: {msg}\n\n", ct);
                }
                finally
                {
                    pumpCts.Cancel();
                    try { await pump.ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                sseSubscribers.TryRemove(id, out _);
                writeGate.Dispose();
            }
        });

        async Task<(IResult? Denied, string RawBody)> ReadAuthorizedWriteAsync(HttpContext ctx)
        {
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

            var corrId = root.TryGetProperty("correlationId", out var cid) && cid.GetString() is { Length: > 0 } sCid
                ? sCid
                : $"RUN-{DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 10000:D4}";
            var extSender = root.TryGetProperty("externalSender", out var es) && es.GetString() is { Length: > 0 } sEs ? sEs : defaultEntry.ExternalSender;
            var target = root.TryGetProperty("targetActor", out var ta) && ta.GetString() is { Length: > 0 } sTa ? sTa : defaultEntry.TargetActor;
            var msgType = root.TryGetProperty("msgType", out var mt) && mt.GetString() is { Length: > 0 } sMt ? sMt : defaultEntry.MsgType;
            if (!ExternalIngressGuard.Validate(options.Engine.ActiveBundle.Spec, extSender, msgType, out var spoofErr))
                return Results.Json(new { ok = false, error = spoofErr }, statusCode: 403);

            var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (root.TryGetProperty("payload", out var pEl) && pEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in pEl.EnumerateObject())
                    payload[prop.Name] = OrgValueTypes.FromJson(prop.Value);
            }
            if (options.PrepareInboundPayload is not null)
                payload = await options.PrepareInboundPayload(msgType, payload, stoppingToken);

            var mdecl = options.Spec.Messages.FirstOrDefault(m => m.Name == msgType);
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
                        if (!sseSubscribers.IsEmpty) await PublishQueueAsync(queueInbox);
                }
                catch (OperationCanceledException) { }
            }, stoppingToken);
        }

        app.MapPost("/api/approvals/{requestId}/resolve", async (string requestId, HttpContext ctx) =>
        {
            var (denied, rawBody) = await ReadAuthorizedWriteAsync(ctx);
            if (denied is not null)
                return denied;
            if (JsonNode.Parse(rawBody) is not JsonObject body)
                return Results.Json(new { resolved = false, error = "Expected a JSON object." }, statusCode: 400);
            bool approved = body["approved"] is null || body["approved"]!.GetValue<bool>();
            string principal = body["principal"]?.GetValue<string>() is { Length: > 0 } p ? p : "human.operator@local";
            string reason = body["reason"]?.GetValue<string>() is { Length: > 0 } r ? r : (approved ? "Approved in Live Visualizer" : "Rejected in Live Visualizer");

            if (options.ApprovalVerifier is not null)
            {
                var pending = options.ApprovalBroker.GetPending().FirstOrDefault(x => x.RequestId == requestId);
                if (pending is null) return Results.NotFound(new { resolved = false });
                var decision = ApprovalDecisionBinding.Bind(
                    new SignedApprovalDecision(
                        pending.CorrelationId, pending.ActorName, pending.RoleName,
                        pending.BoundHash, principal, approved, reason, body["signatureHex"]?.GetValue<string>() ?? ""),
                    body, requestId, pending.ActorKey);
                if (!options.ApprovalVerifier.TryAccept(decision, out var err, out var reused))
                    return Results.Json(new { resolved = false, error = err }, statusCode: reused ? 409 : 403);
            }
            else if (options.AuthorizeUnsignedApproval is not null)
            {
                var early = options.AuthorizeUnsignedApproval(ctx, null);
                if (!early.Allowed)
                    return Results.Json(new { resolved = false, error = early.Error }, statusCode: early.StatusCode);
                var pending = options.ApprovalBroker.GetPending().FirstOrDefault(x => x.RequestId == requestId);
                if (pending is null) return Results.NotFound(new { resolved = false });
                var late = options.AuthorizeUnsignedApproval(ctx, pending.RoleName);
                if (!late.Allowed)
                    return Results.Json(new { resolved = false, error = late.Error }, statusCode: late.StatusCode);
                if (!string.IsNullOrWhiteSpace(late.Principal))
                    principal = late.Principal;
            }

            bool resolved = options.ApprovalBroker.TryResolve(requestId, approved, principal, reason);
            return resolved ? Results.Ok(new { resolved = true }) : Results.NotFound(new { resolved = false });
        });

        app.MapPost("/api/approvals/mode", async (HttpContext ctx) =>
        {
            var (denied, rawBody) = await ReadAuthorizedWriteAsync(ctx);
            if (denied is not null)
                return denied;
            using var doc = JsonDocument.Parse(rawBody);
            bool interactive = doc.RootElement.GetProperty("interactive").GetBoolean();
            options.ApprovalBroker.InteractiveMode = interactive;
            BroadcastSse("approval_mode", new { interactive });
            return Results.Ok(new { interactive });
        });

        app.MapPost("/api/memory/{storeName}/curate", async (string storeName, HttpContext ctx) =>
        {
            var (denied, rawBody) = await ReadAuthorizedWriteAsync(ctx);
            if (denied is not null)
                return denied;
            if (!options.Engine.ActiveBundle.Spec.Memories.Any(m => m.Name == storeName))
                return Results.NotFound(new { error = $"Unknown memory store '{storeName}'." });
            using var doc = JsonDocument.Parse(rawBody);
            var action = doc.RootElement.TryGetProperty("action", out var act) ? act.GetString() : "promote";
            int? index = doc.RootElement.TryGetProperty("index", out var idxEl) && idxEl.ValueKind == JsonValueKind.Number
                ? idxEl.GetInt32()
                : null;
            int count = 0;
            if (index is { } idx)
            {
                count = options.Engine.Memory.CurateStagedAtIndex("HumanCurator", storeName, idx, promote: action != "discard");
            }
            else if (action == "discard")
                options.Engine.Memory.ClearStaged(storeName);
            else
                count = options.Engine.Memory.CurateStagedProposals("HumanCurator", storeName);

            options.Engine.BroadcastMemorySnapshot(storeName, "curator");
            return Results.Ok(new { action, promoted = count });
        });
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

    private sealed record DefaultEntryInfo(
        string ExternalSender,
        string TargetActor,
        string MsgType,
        string? IdField,
        IReadOnlyList<FieldDecl> Fields);

    private static DefaultEntryInfo ResolveDefaultEntry(OrgSpec spec, IReadOnlyList<VisualizerScenario> presets)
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
