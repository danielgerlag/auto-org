using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Persistence.AzureStorage;
using AutoOrg.Persistence.Cosmos;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Telemetry.Otlp;
using AutoOrg.Verify;
using AutoOrg.Visualizer;
using Azure.Data.Tables;
using Azure.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Orleans.Configuration;
using Orleans.Runtime;

namespace AutoOrg.Server;

public sealed class BuiltApplianceServer : IAsyncDisposable
{
    public required WebApplication App { get; init; }
    public OrgFabricEngine? Engine { get; init; }
    public required InteractiveApprovalBroker ApprovalBroker { get; init; }
    public OrgClusterRouter? Router { get; init; }
    public Func<CancellationToken, Task<(bool Reloaded, string Detail)>>? TryReloadSpecAsync { get; init; }

    private readonly List<IDisposable> _disposables = [];
    internal void TrackDisposable(IDisposable d) => _disposables.Add(d);

    public async ValueTask DisposeAsync()
    {
        foreach (var d in _disposables)
        {
            try { d.Dispose(); } catch { }
        }
        if (Engine is not null)
            await Engine.DisposeAsync();
        await App.DisposeAsync();
    }
}

public static class ApplianceHostBuilder
{
    private static int _pluginsRegistered;

    private static void EnsurePluginsRegistered()
    {
        if (Interlocked.Exchange(ref _pluginsRegistered, 1) == 0)
        {
            PostgresPersistence.Register();
            AzureStoragePersistence.Register();
            CosmosPersistence.Register();
        }
    }

    public static async Task<BuiltApplianceServer> BuildAsync(AutoOrgServerOptions options, CancellationToken ct = default)
    {
        if (!string.Equals(options.Mode, "appliance", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException($"Mode '{options.Mode}' is not supported yet. Use '--mode appliance' (Phase 4B adds '--mode api').");

        if (string.IsNullOrWhiteSpace(options.SpecPath) && string.IsNullOrWhiteSpace(options.BundlePath))
            throw new ArgumentException("Either --spec <path.aorg> or --bundle <path.orgir.json> is required.");

        EnsurePluginsRegistered();

        var (bundle, rawSource, verifyReport) = await LoadInitialBundleAsync(options, ct).ConfigureAwait(false);
        var config = !string.IsNullOrWhiteSpace(options.BindingsPath)
            ? FoundryRuntimeConfig.FromBindingsFile(options.BindingsPath, bundle.Spec)
            : new FoundryRuntimeConfig(
                Endpoint: Environment.GetEnvironmentVariable("FOUNDRY_ENDPOINT") ?? "",
                ModelTiers: new Dictionary<string, ModelTierBinding>(StringComparer.Ordinal),
                DecisionTiers: new Dictionary<string, DecisionTierBinding>(StringComparer.Ordinal));

        var clusterMode = options.ClusterMode.ToLowerInvariant();
        if (clusterMode is not ("none" or "rendezvous" or "orleans"))
            throw new ArgumentException($"Unsupported --cluster '{options.ClusterMode}'. Expected 'none', 'rendezvous', or 'orleans'.");

        var tools = DeclarativeToolFactory.CreateFromBindings(config).ToList();
        var externs = DeclarativeExternFactory.CreateFromBindings(config);

        if (options.MockTools)
        {
            var boundTools = tools.Select(t => t.ToolName).ToHashSet(StringComparer.Ordinal);
            foreach (var decl in bundle.Spec.Tools)
                if (!boundTools.Contains(decl.Name))
                    tools.Add(new MockToolAdapter(decl.Name));

            if (bundle.Spec.ExternFunctions.Count > 0)
                externs = new MockExternFallbackDispatcher(externs, bundle.Spec.ExternFunctions);
        }

        var serverCfg = config.ServerBinding;
        var approvalMode = (options.ApprovalModeOverride
            ?? serverCfg?.ApprovalMode
            ?? (options.EnableUi ? "interactive" : "deferred")).ToLowerInvariant();

        SignedApprovalVerifier? approvalVerifier = !string.IsNullOrWhiteSpace(serverCfg?.ApprovalHmacSecret)
            ? new SignedApprovalVerifier(
                bundle.Spec.Name,
                serverCfg.ApprovalHmacSecret,
                serverCfg.ApprovalRolePrincipals?.ToDictionary(kv => kv.Key, kv => (IEnumerable<string>)kv.Value, StringComparer.Ordinal))
            : null;

        var approvalBroker = new InteractiveApprovalBroker { InteractiveMode = approvalMode == "interactive" };
        IHumanApprovalHandler approvalHandler = approvalMode switch
        {
            "auto" => new AutoApproveHumanHandler(),
            "interactive" => approvalBroker,
            "deferred" => new DeferredApprovalHandler(),
            "webhook" when !string.IsNullOrWhiteSpace(serverCfg?.ApprovalWebhookUrl) =>
                new WebhookHumanApprovalBroker(
                    approvalVerifier ?? new SignedApprovalVerifier(bundle.Spec.Name, "dev-approval-secret"),
                    serverCfg.ApprovalWebhookUrl,
                    timeout: TimeSpan.FromMinutes(10)),
            "webhook" => throw new InvalidOperationException("--approvals webhook requires [server].approval_webhook_url in bindings."),
            _ => throw new ArgumentException($"Unsupported --approvals '{approvalMode}'. Expected interactive|auto|deferred|webhook.")
        };

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://{options.BindHost}:{options.Port}");
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(5));

        var disposables = new List<IDisposable>();
        foreach (var t in tools)
            if (t is IDisposable d) disposables.Add(d);
        if (externs is IDisposable ed) disposables.Add(ed);
        if (approvalHandler is IDisposable ad) disposables.Add(ad);

        if (config.TelemetryBinding is { } telCfg && !string.IsNullOrWhiteSpace(telCfg.OtlpEndpoint))
        {
            var otlp = AutoOrgOtlpTelemetry.StartFromBindings(telCfg);
            if (otlp is not null) disposables.Add(otlp);
        }

        if (clusterMode == "orleans")
        {
            return BuildOrleansAppliance(builder, options, bundle, config, tools, externs, approvalBroker, approvalVerifier, disposables);
        }

        return await BuildFabricApplianceAsync(
            builder, options, bundle, rawSource, verifyReport, config, tools, externs,
            approvalBroker, approvalHandler, approvalVerifier, clusterMode == "rendezvous", disposables, ct).ConfigureAwait(false);
    }

    private static async Task<(OrgBundle Bundle, string RawSource, VerificationReport? Report)> LoadInitialBundleAsync(
        AutoOrgServerOptions options,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(options.BundlePath))
        {
            var json = await File.ReadAllTextAsync(options.BundlePath, ct).ConfigureAwait(false);
            var bundle = OrgBundle.FromManifestJson(json, options.EffectiveProofPolicy);
            return (bundle, "", null);
        }

        return await CompileAndVerifySpecAsync(options.SpecPath!, ct).ConfigureAwait(false);
    }

    private static async Task<(OrgBundle Bundle, string RawSource, VerificationReport? Report)> CompileAndVerifySpecAsync(
        string specPath,
        CancellationToken ct)
    {
        var raw = await File.ReadAllTextAsync(specPath, ct).ConfigureAwait(false);
        var spec = AorgParser.ParseFile(specPath);
        var diags = StaticAnalyzer.Analyze(spec);
        var errors = diags.Where(d => string.Equals(d.Severity, "Error", StringComparison.OrdinalIgnoreCase)).ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException("Static analysis failed:\n" + string.Join("\n", errors.Select(e => $"  {e.Code}: {e.Message}")));

        VerificationReport? lastReport = null;
        var verifiedProps = new List<string>();
        int totalStates = 0, totalTransitions = 0;
        foreach (var v in spec.Verifications)
        {
            var rep = OrgModelChecker.Verify(spec, v);
            if (!rep.Passed)
                throw new InvalidOperationException($"Verification '{v.Name}' failed: {rep.ViolatedProperty ?? "invariant violated"}");
            lastReport = rep;
            totalStates += rep.ExploredStates;
            totalTransitions += rep.TransitionsExplored;
            verifiedProps.AddRange(v.Invariants.Select(i => i.Name));
        }

        var attestation = new ProofAttestation(
            Tier: "dev_bfs",
            Passed: true,
            ExploredStates: Math.Max(1, totalStates),
            TransitionsExplored: Math.Max(1, totalTransitions),
            PropertiesProved: verifiedProps,
            VerifierVersion: "aorg-server/2.1-dev-bfs");

        var bundle = OrgBundle.Build(spec, raw, attestation);
        return (bundle, raw, lastReport);
    }

    private static async Task<BuiltApplianceServer> BuildFabricApplianceAsync(
        WebApplicationBuilder builder,
        AutoOrgServerOptions options,
        OrgBundle bundle,
        string rawSource,
        VerificationReport? verifyReport,
        FoundryRuntimeConfig config,
        IReadOnlyList<IOrgToolAdapter> tools,
        IOrgExternDispatcher? externs,
        InteractiveApprovalBroker approvalBroker,
        IHumanApprovalHandler approvalHandler,
        SignedApprovalVerifier? approvalVerifier,
        bool rendezvousEnabled,
        List<IDisposable> disposables,
        CancellationToken ct)
    {
        var app = builder.Build();
        var engine = new OrgFabricEngine(bundle, options.EffectiveProofPolicy, config, tools, approvalHandler, externs);
        await engine.RecoverPendingOutboxesAsync(ct).ConfigureAwait(false);

        if (config.ServerBinding is { } srvCfg && !string.IsNullOrWhiteSpace(srvCfg.EgressWebhookUrl))
        {
            var egress = new WebhookEgressDispatcher(engine, srvCfg.EgressWebhookUrl, srvCfg.EgressHmacSecret);
            disposables.Add(egress);
        }

        OrgClusterRouter? router = null;
        var currentIngressPod = new AsyncLocal<string>();
        if (rendezvousEnabled)
        {
            router = new OrgClusterRouter(
                options.PodIp,
                $"http://{options.PodIp}:{options.EffectivePeerPort}",
                options.HeadlessDnsHost,
                options.EffectivePeerPort,
                options.StaticPeers);

            engine.ClusterActorForwarder = async (actorName, key, env, forwardCt) =>
            {
                var ingress = currentIngressPod.Value ?? options.PodIp;
                var (forwarded, _) = await router.RouteOrForwardAsync(actorName, key, env, ingress, forwardCt).ConfigureAwait(false);
                return forwarded;
            };
        }

        // Autonomous background stale-outbox reaper when running against a distributed actor store (e.g. Postgres)
        if (engine.ActorStore.IsDistributed)
        {
            _ = Task.Run(async () =>
            {
                while (!app.Lifetime.ApplicationStopping.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2), app.Lifetime.ApplicationStopping).ConfigureAwait(false);
                        currentIngressPod.Value = options.PodIp;
                        await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.FromSeconds(3), app.Lifetime.ApplicationStopping).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { break; }
                    catch { /* retry next tick */ }
                }
            });
        }

        // Hot-reload watcher for dev `--spec ... --watch`
        var reloadLock = new SemaphoreSlim(1, 1);
        async Task<(bool Reloaded, string Detail)> TryReloadSpecAsync(CancellationToken reloadCt)
        {
            if (string.IsNullOrWhiteSpace(options.SpecPath))
                return (false, "No --spec path configured.");
            await reloadLock.WaitAsync(reloadCt).ConfigureAwait(false);
            try
            {
                var (nextBundle, _, _) = await CompileAndVerifySpecAsync(options.SpecPath, reloadCt).ConfigureAwait(false);
                var current = engine.ActiveBundle;
                if (nextBundle.LawSha256 == current.LawSha256 && nextBundle.ContractSha256 == current.ContractSha256)
                    return (false, "No changes detected.");

                if (nextBundle.ContractSha256 == current.ContractSha256)
                {
                    engine.HotSwapBundle(nextBundle);
                    return (true, $"Hot-swapped law {current.LawSha256[..8]} -> {nextBundle.LawSha256[..8]}");
                }
                if (nextBundle.CanHotSwapFrom(current, ProofPolicy.DevBfs, out var reason))
                {
                    await engine.UpgradeBundleAsync(nextBundle, UpgradePolicy.MigrateInPlace, reloadCt).ConfigureAwait(false);
                    return (true, $"Migrated in-place to v{nextBundle.Spec.Version} ({nextBundle.LawSha256[..8]})");
                }
                return (false, $"Reload rejected (breaking contract change): {reason}");
            }
            catch (Exception ex)
            {
                return (false, $"Reload failed: {ex.Message}");
            }
            finally
            {
                reloadLock.Release();
            }
        }

        if (options.Watch && !string.IsNullOrWhiteSpace(options.SpecPath))
        {
            var fullSpec = Path.GetFullPath(options.SpecPath);
            var dir = Path.GetDirectoryName(fullSpec)!;
            var fileName = Path.GetFileName(fullSpec);
            var watcher = new FileSystemWatcher(dir, fileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true
            };
            CancellationTokenSource? debounceCts = null;
            void OnChanged(object? _, FileSystemEventArgs __)
            {
                debounceCts?.Cancel();
                debounceCts = new CancellationTokenSource();
                var token = debounceCts.Token;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(250, token);
                        var (ok, msg) = await TryReloadSpecAsync(app.Lifetime.ApplicationStopping);
                        Console.WriteLine($"[aorg-server watch] {(ok ? "RELOADED" : "SKIPPED")}: {msg}");
                    }
                    catch (OperationCanceledException) { }
                });
            }
            watcher.Changed += OnChanged;
            watcher.Renamed += (_, e) => OnChanged(null, e);
            disposables.Add(watcher);
        }

        var ingressSecret = config.ServerBinding?.IngressHmacSecret;

        // ==================== UNIFIED HTTP API ====================
        app.MapGet("/healthz", () => Results.Json(new
        {
            ok = true,
            mode = options.Mode,
            cluster = options.ClusterMode,
            org = engine.ActiveBundle.Spec.Name,
            version = engine.ActiveBundle.Spec.Version,
            contractSha256 = engine.ActiveBundle.ContractSha256,
            lawSha256 = engine.ActiveBundle.LawSha256,
            podIp = options.PodIp,
            podName = options.PodName
        }));

        app.MapGet("/ring", async (CancellationToken reqCt) =>
        {
            var peers = router is not null
                ? (await router.GetLivePeersAsync(forceRefresh: true, reqCt)).Select(p => p.PeerId).ToArray()
                : new[] { options.PodIp };
            return Results.Json(new { cluster = options.ClusterMode, self = options.PodIp, podName = options.PodName, peers });
        });

        async Task<IResult> HandleIngressAsync(string target, string msgType, HttpContext ctx)
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var rawBody = await reader.ReadToEndAsync(ctx.RequestAborted);

            if (!string.IsNullOrWhiteSpace(ingressSecret))
            {
                var sigHeader = ctx.Request.Headers["X-AutoOrg-Signature"].FirstOrDefault();
                if (!VerifyHmacSha256(rawBody, ingressSecret, sigHeader))
                    return Results.Json(new { ok = false, error = "Invalid or missing X-AutoOrg-Signature." }, statusCode: 401);
            }

            var obj = JsonNode.Parse(rawBody)?.AsObject()
                ?? throw new ArgumentException("Request body must be a JSON object.");
            var corrId = obj["correlationId"]?.GetValue<string>() ?? $"corr_{Guid.NewGuid():N}"[..16];
            var sender = obj["sender"]?.GetValue<string>() ?? "External";
            var envId = obj["envelopeId"]?.GetValue<string>() ?? $"env_{Guid.NewGuid():N}"[..16];
            var payload = ServerJsonHelpers.ConvertPayload(obj["payload"]?.AsObject());

            currentIngressPod.Value = options.PodIp;
            try
            {
                await engine.SubmitExternalAsync(corrId, sender, target, msgType, payload, envId, ctx.RequestAborted);
            }
            catch (OrgSecurityViolationException ex)
            {
                return Results.Json(new { ok = false, error = ex.Message }, statusCode: 422);
            }

            var outs = engine.GetExternalOutputs(corrId);
            ctx.Response.Headers["X-AutoOrg-Ingress-Pod"] = options.PodIp;
            return Results.Json(new
            {
                ok = true,
                correlationId = corrId,
                envelopeId = envId,
                ingressPod = options.PodIp,
                externalOutputs = outs.Select(o => new { o.Sender, o.MsgType, o.Payload })
            });
        }

        app.MapPost("/v1/ingress/{target}/{msgType}", HandleIngressAsync);
        app.MapPost("/ingress/{target}/{msgType}", HandleIngressAsync);

        app.MapPost("/internal/deliver", async (HttpContext ctx) =>
        {
            var doc = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            var obj = doc!.AsObject();
            var envId = obj["envelopeId"]!.GetValue<string>();
            var corrId = obj["correlationId"]!.GetValue<string>();
            var sender = obj["sender"]!.GetValue<string>();
            var target = obj["target"]!.GetValue<string>();
            var msgType = obj["msgType"]!.GetValue<string>();
            var ingress = obj["ingressPod"]?.GetValue<string>() ?? options.PodIp;
            var payload = ServerJsonHelpers.ConvertPayload(obj["payload"]?.AsObject());

            currentIngressPod.Value = ingress;
            await engine.SubmitExternalAsync(corrId, sender, target, msgType, payload, envId, ctx.RequestAborted);
            ctx.Response.Headers["X-AutoOrg-Executed-Pod"] = options.PodIp;
            return Results.Json(new { ok = true, executedPod = options.PodIp, executedPodName = options.PodName });
        });

        app.MapGet("/v1/state", () => Results.Json(engine.GetAllActorStates()));

        app.MapGet("/v1/state/{actor}/{key}", async (string actor, string key, CancellationToken reqCt) =>
        {
            var decl = engine.ActiveBundle.Spec.Actors.FirstOrDefault(a => a.Name == actor);
            if (decl is null) return Results.NotFound(new { error = $"Unknown actor '{actor}'." });
            if (engine.ActorStore.IsDistributed)
            {
                var persisted = await engine.ActorStore.LoadOneAsync(actor, key, decl, reqCt);
                if (persisted is null) return Results.NotFound(new { error = $"No state for {actor}::{key}." });
                return Results.Json(new { actor, key, fields = persisted.State.SnapshotForSerialization(), processedCount = persisted.State.ProcessedEnvelopeIds.Count });
            }
            var st = engine.GetActorState(actor, key);
            return st is null ? Results.NotFound(new { error = $"No state for {actor}::{key}." }) : Results.Json(new { actor, key, fields = st });
        });

        app.MapGet("/v1/memories/{storeName}", (string storeName) =>
        {
            if (!engine.ActiveBundle.Spec.Memories.Any(m => m.Name == storeName))
                return Results.NotFound(new { error = $"Unknown memory store '{storeName}'." });
            return Results.Json(new
            {
                storeName,
                canonical = engine.Memory.PeekCanonical(storeName),
                staged = engine.Memory.PeekStaged(storeName).Select(s => new { s.ProposedBy, s.Entry })
            });
        });

        app.MapPost("/v1/memories/{storeName}/curate", async (string storeName, HttpContext ctx) =>
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            var action = doc.RootElement.TryGetProperty("action", out var a) ? a.GetString() : "promote";
            int? idx = doc.RootElement.TryGetProperty("index", out var i) && i.ValueKind == JsonValueKind.Number ? i.GetInt32() : null;
            int count = idx is { } index
                ? engine.Memory.CurateStagedAtIndex("ServerCurator", storeName, index, promote: action != "discard")
                : action == "discard"
                    ? ClearAndZero(engine.Memory, storeName)
                    : engine.Memory.CurateStagedProposals("ServerCurator", storeName);
            engine.BroadcastMemorySnapshot(storeName, "curator");
            return Results.Json(new { ok = true, storeName, action, promoted = count });
        });

        app.MapGet("/v1/approvals/pending", () => Results.Json(new
        {
            interactive = approvalBroker.InteractiveMode,
            pending = approvalBroker.GetPending()
        }));

        app.MapPost("/v1/approvals/{requestId}/decide", async (string requestId, HttpContext ctx) =>
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            var root = doc.RootElement;
            bool approved = !root.TryGetProperty("approved", out var ap) || ap.GetBoolean();
            string principal = root.TryGetProperty("principal", out var pr) && pr.GetString() is { Length: > 0 } p ? p : "operator@local";
            string reason = root.TryGetProperty("reason", out var rs) && rs.GetString() is { Length: > 0 } r ? r : (approved ? "Approved via aorg-server" : "Rejected via aorg-server");

            if (approvalVerifier is not null)
            {
                var pending = approvalBroker.GetPending().FirstOrDefault(x => x.RequestId == requestId);
                if (pending is null) return Results.NotFound(new { resolved = false, error = "Pending approval not found." });
                var sig = root.TryGetProperty("signatureHex", out var sh) ? sh.GetString() ?? "" : "";
                var decision = new SignedApprovalDecision(
                    pending.CorrelationId, pending.ActorName, pending.RoleName,
                    pending.BoundHash, principal, approved, reason, sig);
                if (!approvalVerifier.TryVerify(decision, out var err))
                    return Results.Json(new { resolved = false, error = err }, statusCode: 403);
            }

            bool ok = approvalBroker.TryResolve(requestId, approved, principal, reason);
            return ok ? Results.Json(new { resolved = true }) : Results.NotFound(new { resolved = false });
        });

        app.MapGet("/v1/flights", () => Results.Json(engine.FlightLog));

        if (options.EnableUi)
        {
            var emittedTla = bundle.Spec.Verifications.Count > 0
                ? TlaEmitter.EmitTlaModule(bundle.Spec, bundle.Spec.Verifications[0])
                : "";
            var vizOpts = new VisualizerOptions(
                Spec: bundle.Spec,
                RawAorgSource: rawSource,
                EmittedTlaSource: emittedTla,
                VerifyReport: verifyReport,
                CounterexampleDemoReport: null,
                Engine: engine,
                FoundryConfig: config,
                ApprovalBroker: approvalBroker,
                PresetScenarios: [],
                Port: options.Port);
            AutoOrgVisualizerHost.MapVisualizerEndpoints(app, vizOpts, uiPath: "/ui");
            app.MapGet("/", () => Results.Redirect("/ui"));
        }

        var built = new BuiltApplianceServer
        {
            App = app,
            Engine = engine,
            ApprovalBroker = approvalBroker,
            Router = router,
            TryReloadSpecAsync = TryReloadSpecAsync
        };
        foreach (var d in disposables) built.TrackDisposable(d);
        return built;
    }

    private static BuiltApplianceServer BuildOrleansAppliance(
        WebApplicationBuilder builder,
        AutoOrgServerOptions options,
        OrgBundle bundle,
        FoundryRuntimeConfig config,
        IReadOnlyList<IOrgToolAdapter> tools,
        IOrgExternDispatcher? externs,
        InteractiveApprovalBroker approvalBroker,
        SignedApprovalVerifier? approvalVerifier,
        List<IDisposable> disposables)
    {
        var memory = new ScopedMemoryBroker(bundle.Spec, config.MemoryBindings, config.BaseDirectory);
        builder.Services.AddSingleton(bundle);
        builder.Services.AddSingleton(memory);
        builder.Services.AddSingleton<IOrleansEffectHost>(sp =>
            new DeclarativeOrleansEffectHost(bundle, sp.GetRequiredService<IGrainFactory>(), tools, externs, memory));

        builder.UseOrleans(silo =>
        {
            silo.Configure<ClusterOptions>(o =>
            {
                o.ClusterId = $"autoorg-{bundle.Spec.Name.ToLowerInvariant()}";
                o.ServiceId = $"autoorg-{bundle.Spec.Name.ToLowerInvariant()}";
            });
            if (options.OrleansUseLocalhost || (string.IsNullOrWhiteSpace(options.OrleansStorageConn) && string.IsNullOrWhiteSpace(options.OrleansTableUri)))
            {
                silo.UseLocalhostClustering(siloPort: options.OrleansSiloPort, gatewayPort: options.OrleansGatewayPort)
                    .AddMemoryGrainStorage("AutoOrgStore")
                    .UseInMemoryReminderService();
            }
            else
            {
                TableServiceClient CreateTableClient() => !string.IsNullOrWhiteSpace(options.OrleansStorageConn)
                    ? new TableServiceClient(options.OrleansStorageConn)
                    : new TableServiceClient(new Uri(options.OrleansTableUri!), new DefaultAzureCredential());

                silo.Configure<EndpointOptions>(o =>
                {
                    o.AdvertisedIPAddress = IPAddress.Parse(options.PodIp);
                    o.SiloPort = options.OrleansSiloPort;
                    o.GatewayPort = options.OrleansGatewayPort;
                    o.SiloListeningEndpoint = new IPEndPoint(IPAddress.Any, options.OrleansSiloPort);
                    o.GatewayListeningEndpoint = new IPEndPoint(IPAddress.Any, options.OrleansGatewayPort);
                });
                silo.Configure<ClusterMembershipOptions>(o =>
                {
                    o.IAmAliveTablePublishTimeout = TimeSpan.FromSeconds(5);
                    o.ProbeTimeout = TimeSpan.FromSeconds(2);
                    o.NumMissedProbesLimit = 2;
                    o.TableRefreshTimeout = TimeSpan.FromSeconds(3);
                });
                silo.UseAzureStorageClustering(o => { o.TableName = "AutoOrgOrleansMembership"; o.TableServiceClient = CreateTableClient(); });
                silo.AddAzureTableGrainStorage("AutoOrgStore", o => { o.TableName = "AutoOrgOrleansGrainState"; o.TableServiceClient = CreateTableClient(); });
                silo.UseAzureTableReminderService(o => { o.TableName = "AutoOrgOrleansReminders"; o.TableServiceClient = CreateTableClient(); });
            }
        });

        var app = builder.Build();
        var ingressSecret = config.ServerBinding?.IngressHmacSecret;

        app.MapGet("/healthz", () => Results.Json(new
        {
            ok = true,
            mode = options.Mode,
            cluster = "orleans",
            org = bundle.Spec.Name,
            version = bundle.Spec.Version,
            contractSha256 = bundle.ContractSha256,
            lawSha256 = bundle.LawSha256,
            podIp = options.PodIp,
            podName = options.PodName
        }));

        app.MapGet("/ring", async (IGrainFactory grains) =>
        {
            var mgmt = grains.GetGrain<IManagementGrain>(0);
            var hosts = await mgmt.GetDetailedHosts(onlyActive: true);
            var peers = hosts.Where(h => h.Status == SiloStatus.Active)
                .Select(h => h.SiloAddress.Endpoint.Address.ToString())
                .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            return Results.Json(new { cluster = "orleans", self = options.PodIp, podName = options.PodName, peers });
        });

        async Task<IResult> HandleOrleansIngressAsync(string target, string msgType, HttpContext ctx, IGrainFactory grains)
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var rawBody = await reader.ReadToEndAsync(ctx.RequestAborted);
            if (!string.IsNullOrWhiteSpace(ingressSecret) && !VerifyHmacSha256(rawBody, ingressSecret, ctx.Request.Headers["X-AutoOrg-Signature"].FirstOrDefault()))
                return Results.Json(new { ok = false, error = "Invalid or missing X-AutoOrg-Signature." }, statusCode: 401);

            var obj = JsonNode.Parse(rawBody)!.AsObject();
            var corrId = obj["correlationId"]?.GetValue<string>() ?? $"corr_{Guid.NewGuid():N}"[..16];
            var sender = obj["sender"]?.GetValue<string>() ?? "External";
            var envId = obj["envelopeId"]?.GetValue<string>() ?? $"env_{Guid.NewGuid():N}"[..16];
            var payload = ServerJsonHelpers.ConvertPayload(obj["payload"]?.AsObject());

            var actor = bundle.Spec.Actors.FirstOrDefault(a => a.Name == target);
            if (actor is null) return Results.NotFound(new { error = $"Unknown actor '{target}'." });
            var key = actor.KeyBy is not null && payload.TryGetValue(actor.KeyBy.Name, out var kv) && kv is not null
                ? kv.ToString()! : "__singleton__";

            var dto = new OrleansEnvelopeDto
            {
                EnvelopeId = envId,
                CorrelationId = corrId,
                Sender = sender,
                Target = target,
                MsgType = msgType,
                PayloadJson = payload.ToDictionary(k => k.Key, k => JsonSerializer.Serialize(k.Value), StringComparer.Ordinal)
            };
            try
            {
                var outcome = await grains.GetGrain<IOrgActorGrain>($"{target}::{key}").ReceiveEnvelopeAsync(dto);
                return Results.Json(new { ok = true, outcome, correlationId = corrId, envelopeId = envId, ingressPod = options.PodIp });
            }
            catch (OrgSecurityViolationException ex)
            {
                return Results.Json(new { ok = false, error = ex.Message }, statusCode: 422);
            }
        }

        app.MapPost("/v1/ingress/{target}/{msgType}", HandleOrleansIngressAsync);
        app.MapPost("/ingress/{target}/{msgType}", HandleOrleansIngressAsync);

        app.MapGet("/v1/state/{actor}/{key}", async (string actor, string key, IGrainFactory grains) =>
        {
            if (!bundle.Spec.Actors.Any(a => a.Name == actor)) return Results.NotFound(new { error = $"Unknown actor '{actor}'." });
            var rec = await grains.GetGrain<IOrgActorGrain>($"{actor}::{key}").InspectStateAsync();
            if (!rec.Initialized) return Results.NotFound(new { error = $"No state for {actor}::{key}." });
            var fields = rec.FieldsJson.ToDictionary(kv => kv.Key, kv => ServerJsonHelpers.DeserializeScalar(kv.Value), StringComparer.Ordinal);
            return Results.Json(new { actor, key, fields, processedCount = rec.ProcessedEnvelopeIds.Count });
        });

        app.MapGet("/v1/memories/{storeName}", (string storeName) =>
        {
            if (!bundle.Spec.Memories.Any(m => m.Name == storeName)) return Results.NotFound(new { error = $"Unknown memory '{storeName}'." });
            return Results.Json(new { storeName, canonical = memory.PeekCanonical(storeName), staged = memory.PeekStaged(storeName).Select(s => new { s.ProposedBy, s.Entry }) });
        });

        var built = new BuiltApplianceServer { App = app, Engine = null, ApprovalBroker = approvalBroker };
        foreach (var d in disposables) built.TrackDisposable(d);
        return built;
    }

    private static int ClearAndZero(ScopedMemoryBroker mem, string storeName)
    {
        mem.ClearStaged(storeName);
        return 0;
    }

    private static bool VerifyHmacSha256(string rawBody, string secret, string? providedHeader)
    {
        if (string.IsNullOrWhiteSpace(providedHeader)) return false;
        var clean = providedHeader.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase)
            ? providedHeader["sha256=".Length..].Trim()
            : providedHeader.Trim();
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(rawBody));
        try
        {
            var provided = Convert.FromHexString(clean);
            return provided.Length == expected.Length && CryptographicOperations.FixedTimeEquals(expected, provided);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

internal sealed class DeferredApprovalHandler : IHumanApprovalHandler
{
    public Task<HumanApprovalDecision> RequestApprovalAsync(HumanApprovalRequest request, CancellationToken ct = default)
        => Task.FromResult(new HumanApprovalDecision(false, "deferred", "DEFERRED_OUT_OF_BAND"));
}

internal sealed class MockToolAdapter(string toolName) : IOrgToolAdapter
{
    public string ToolName => toolName;
    public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        => Task.FromResult<object?>($"MOCK_OK:{toolName}.{opName}(idem={ctx.IdempotencyKey ?? "none"})");
}

internal sealed class MockExternFallbackDispatcher(
    IOrgExternDispatcher? inner,
    IReadOnlyList<ExternFnDecl> externDecls) : IOrgExternDispatcher
{
    private readonly Dictionary<string, ExternFnDecl> _decls = externDecls.ToDictionary(e => e.Name, StringComparer.Ordinal);

    public async Task<object?> InvokeAsync(string externName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
    {
        if (inner is not null)
        {
            try { return await inner.InvokeAsync(externName, ctx, args, ct).ConfigureAwait(false); }
            catch (InvalidOperationException) { /* fall back to mock */ }
        }
        if (!_decls.TryGetValue(externName, out var decl))
            return 0;
        return decl.ReturnType switch
        {
            "Bool" => true,
            "Int" => 0,
            "Float" => 0.0,
            _ => $"mock:{externName}"
        };
    }
}

internal sealed class DeclarativeOrleansEffectHost(
    OrgBundle bundle,
    IGrainFactory grains,
    IReadOnlyList<IOrgToolAdapter> tools,
    IOrgExternDispatcher? externs,
    ScopedMemoryBroker memory) : IOrleansEffectHost
{
    private readonly Dictionary<string, IOrgToolAdapter> _tools = tools.ToDictionary(t => t.ToolName, StringComparer.Ordinal);
    private readonly Dictionary<string, ActorDecl> _actors = bundle.Spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);

    public async Task<object?> ExecutePreCommitAsync(string correlationId, string actorName, PreCommitEffect effect, CancellationToken ct = default)
    {
        switch (effect)
        {
            case InvokePreCommitToolEffect te:
                if (!_tools.TryGetValue(te.ToolName, out var tool))
                    throw new InvalidOperationException($"No declarative tool binding configured for '{te.ToolName}'.");
                return await tool.InvokeAsync(te.OpName, new OrgCallContext(correlationId, actorName), te.NamedArgs, ct).ConfigureAwait(false);

            case InvokeExternFnEffect ee:
                if (externs is null)
                    throw new InvalidOperationException($"No [externs.{ee.ExternDecl.Name}] binding configured.");
                return await externs.InvokeAsync(ee.ExternDecl.Name, new OrgCallContext(correlationId, actorName), ee.NamedArgs, ct).ConfigureAwait(false);

            default:
                throw new NotSupportedException($"Pre-commit effect '{effect.GetType().Name}' is not configured in no-code Orleans appliance host.");
        }
    }

    public async Task DispatchOutboxItemAsync(string correlationId, string actorName, string entityKey, PendingOutboxItemDto item, CancellationToken ct = default)
    {
        switch (item.Kind)
        {
            case "irreversible_tool":
                if (!_tools.TryGetValue(item.TargetOrTool, out var tool))
                    throw new InvalidOperationException($"No declarative tool binding configured for '{item.TargetOrTool}'.");
                var args = item.ArgsJson.ToDictionary(kv => kv.Key, kv => ServerJsonHelpers.DeserializeScalar(kv.Value), StringComparer.Ordinal);
                await tool.InvokeAsync(item.OpOrMsgType, new OrgCallContext(correlationId, actorName, item.IdempotencyKey), args, ct).ConfigureAwait(false);
                break;

            case "append_memory":
                memory.AppendDirect(actorName, _actors[actorName].MemoryGroups, item.TargetOrTool, item.OpOrMsgType);
                break;

            case "curate_memory":
                memory.CurateDirect(actorName, _actors[actorName].MemoryGroups, item.TargetOrTool, item.OpOrMsgType);
                break;

            case "emit":
                if (!_actors.TryGetValue(item.TargetOrTool, out var targetActor)) return;
                string targetKey = "__singleton__";
                if (targetActor.KeyBy is not null && item.ArgsJson.TryGetValue(targetActor.KeyBy.Name, out var kj))
                    targetKey = ServerJsonHelpers.DeserializeScalar(kj)?.ToString() ?? "__singleton__";
                var nextDto = new OrleansEnvelopeDto
                {
                    EnvelopeId = string.IsNullOrWhiteSpace(item.IdempotencyKey) ? $"em_{Guid.NewGuid():N}"[..16] : item.IdempotencyKey,
                    CorrelationId = correlationId,
                    Sender = actorName,
                    Target = item.TargetOrTool,
                    MsgType = item.OpOrMsgType,
                    PayloadJson = new Dictionary<string, string>(item.ArgsJson, StringComparer.Ordinal)
                };
                await grains.GetGrain<IOrgActorGrain>($"{item.TargetOrTool}::{targetKey}").ReceiveEnvelopeAsync(nextDto).ConfigureAwait(false);
                break;
        }
    }

    public Task RecordSlaEscalationAsync(string correlationId, string actorName, string entityKey, string roleName, string outcome, CancellationToken ct = default)
        => Task.CompletedTask;
}

internal static class ServerJsonHelpers
{
    public static Dictionary<string, object?> ConvertPayload(JsonObject? obj)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (obj is null) return d;
        foreach (var (k, v) in obj)
        {
            if (v is null) { d[k] = null; continue; }
            var je = v.GetValue<JsonElement>();
            d[k] = je.ValueKind switch
            {
                JsonValueKind.String => je.GetString(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => je.TryGetInt32(out var iv) ? iv : je.GetDouble(),
                _ => je.ToString()
            };
        }
        return d;
    }

    public static object? DeserializeScalar(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => doc.RootElement.TryGetInt32(out var iv) ? iv : doc.RootElement.GetDouble(),
            JsonValueKind.Array => doc.RootElement.EnumerateArray().Select(e => e.GetString()!).ToArray(),
            JsonValueKind.Null => null,
            _ => doc.RootElement.GetString()
        };
    }
}
