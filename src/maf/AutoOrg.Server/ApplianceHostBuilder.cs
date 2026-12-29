using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Persistence.AzureStorage;
using AutoOrg.Persistence.Cosmos;
using AutoOrg.Persistence.Gcs;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Persistence.S3;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Bedrock;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.GitHubCopilot;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.OpenRouter;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Runtime.Vertex;
using AutoOrg.Sandbox.Daytona;
using AutoOrg.Sandbox.Docker;
using AutoOrg.Sandbox.E2B;
using AutoOrg.Sandbox.Kubernetes;
using AutoOrg.Telemetry.Otlp;
using AutoOrg.Verify;
using AutoOrg.Visualizer;
using Azure.Data.Tables;
using Azure.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Orleans.Configuration;
using Orleans.Runtime;
using StackExchange.Redis;

namespace AutoOrg.Server;

public sealed class BuiltApplianceServer : IAsyncDisposable
{
    public required WebApplication App { get; init; }
    public OrgFabricEngine? Engine { get; init; }
    public required InteractiveRoleTaskBroker RoleTaskBroker { get; init; }
    public OrgClusterRouter? Router { get; init; }
    public Func<CancellationToken, Task<(bool Reloaded, string Detail)>>? TryReloadSpecAsync { get; init; }
    /// <summary>The durable ingress inbox when `[ingress] inbox` is enabled (fabric appliance and Orleans; API mode keeps one per mounted org).</summary>
    public IngressInbox? Inbox { get; init; }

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
            GcsPersistence.Register();
            S3Persistence.Register();
            FoundryModelDriver.Register();
            BedrockModelDriver.Register();
            OpenRouterModelDriver.Register();
            VertexModelDriver.Register();
            GitHubCopilotModelDriver.Register();
            DaytonaSandboxProviders.Register();
            DockerSandboxProviders.Register();
            E2BSandboxProviders.Register();
            KubernetesSandboxProviders.Register();
        }
    }

    public static async Task<BuiltApplianceServer> BuildAsync(AutoOrgServerOptions options, CancellationToken ct = default)
    {
        if (string.Equals(options.ClusterMode, "orleans", StringComparison.OrdinalIgnoreCase))
            _ = options.EffectiveOrleansProvider;
        EnsurePluginsRegistered();

        if (string.Equals(options.Mode, "api", StringComparison.OrdinalIgnoreCase))
            return await ControlPlaneHostBuilder.BuildAsync(options, ct).ConfigureAwait(false);

        if (!string.Equals(options.Mode, "appliance", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException($"Mode '{options.Mode}' is not supported. Use '--mode appliance' or '--mode api'.");

        if (string.IsNullOrWhiteSpace(options.SpecPath) && string.IsNullOrWhiteSpace(options.BundlePath))
            throw new ArgumentException("Either --spec <path.aorg> or --bundle <path.orgir.json> is required.");

        var (bundle, rawSource, verifyReport) = await LoadInitialBundleAsync(options, ct).ConfigureAwait(false);
        var config = !string.IsNullOrWhiteSpace(options.BindingsPath)
            ? OrgRuntimeConfig.FromBindingsFile(options.BindingsPath, bundle.Spec)
            : new OrgRuntimeConfig(
                ModelTiers: new Dictionary<string, ModelTierBinding>(StringComparer.Ordinal),
                DecisionTiers: new Dictionary<string, DecisionTierBinding>(StringComparer.Ordinal),
                Providers: OrgRuntimeConfig.Section("foundry", ("endpoint", Environment.GetEnvironmentVariable("FOUNDRY_ENDPOINT") ?? "")));

        config = config with { IngressBinding = options.ApplyIngressOverrides(config.IngressBinding) };

        var clusterMode = options.ClusterMode.ToLowerInvariant();
        if (clusterMode is not ("none" or "rendezvous" or "orleans"))
            throw new ArgumentException($"Unsupported --cluster '{options.ClusterMode}'. Expected 'none', 'rendezvous', or 'orleans'.");
        if (clusterMode != "none" && bundle.Spec.Verifications.Any(v => v.ConservationClaims.Count > 0))
            throw new NotSupportedException("Standalone clusters cannot scope conservation state and deliveries to a deployment. Use --cluster none or API mode with shared PostgreSQL.");

        var serverCfg = config.ServerBinding;
        var roleTaskMode = (options.RoleTaskModeOverride
            ?? serverCfg?.RoleTaskMode
            ?? "deferred").ToLowerInvariant();
        var security = new ServerSecurityPolicy(serverCfg);
        security.UseListenerBind(options.BindHost);
        if (config.McpServerBinding is { Enabled: true } mcp)
        {
            // Refuse invalid exposure before starting inbox workers or recovering pending side effects.
            if (options.EffectiveProofPolicy == ProofPolicy.UnsafeUnverified ||
                (!string.IsNullOrWhiteSpace(options.BundlePath) && options.EffectiveProofPolicy != ProofPolicy.StrictFormal))
                throw new InvalidOperationException("[mcp_server] requires a verified --spec or a strict-formal --bundle.");
            if (roleTaskMode == "auto")
                throw new InvalidOperationException("[mcp_server] cannot use automatic role-task responses. Use --role-tasks deferred.");
            var inboxEnabled = clusterMode == "orleans"
                ? (config.IngressBinding ?? IngressBindingEntry.Default).InboxEnabled
                : InboxStoreFactory.IsEnabled(config.IngressBinding, config.ActorBinding);
            McpGateway.Validate(mcp, serverCfg, bundle.Spec, inboxEnabled, security, options.ClusterSecret);
        }

        var tools = DeclarativeToolFactory.CreateFromBindings(config).ToList();
        var externs = CompositeExternDispatcher.CreateFromBindings(config, bundle.Spec);
        var mockSpecSource = new EngineActiveSpecSource(bundle.Spec);

        if (options.MockTools)
        {
            var boundTools = tools.Select(t => t.ToolName).ToHashSet(StringComparer.Ordinal);
            foreach (var decl in bundle.Spec.Tools)
                if (!boundTools.Contains(decl.Name))
                    tools.Add(new RecordingMockToolAdapter(decl, recordCalls: false));

            if (bundle.Spec.ExternFunctions.Count > 0)
            {
                var boundExterns = config.ExternBindings?.Keys.ToHashSet(StringComparer.Ordinal) ?? [];
                externs = new MockExternFallbackDispatcher(externs, boundExterns, mockSpecSource);
            }
        }

        SignedRoleTaskVerifier? roleTaskVerifier = !string.IsNullOrWhiteSpace(serverCfg?.RoleTaskHmacSecret)
            ? new SignedRoleTaskVerifier(
                bundle.Spec.Name,
                serverCfg.RoleTaskHmacSecret,
                serverCfg.RolePrincipals?.ToDictionary(kv => kv.Key, kv => (IEnumerable<string>)kv.Value, StringComparer.Ordinal),
                consumedSignatures: RoleTaskSignatureLedgers.Create(config, bundle.Spec.Name))
            : null;

        var roleTaskBroker = new InteractiveRoleTaskBroker { InteractiveMode = roleTaskMode == "interactive" };
        WebhookRoleTaskBroker? webhookBroker = null;
        DeferredRoleTaskInbox? deferredInbox = null;
        IRoleTaskHandler roleTaskHandler;
        switch (roleTaskMode)
        {
            case "auto":
                roleTaskHandler = new AutoRespondRoleTaskHandler(bundle.Spec);
                break;
            case "interactive":
                roleTaskHandler = roleTaskBroker;
                break;
            case "deferred":
                deferredInbox = DeferredRoleTaskInbox.Create(config, bundle.Spec.Name, roles: bundle.Spec.Roles);
                roleTaskHandler = deferredInbox;
                break;
            case "webhook":
                if (string.IsNullOrWhiteSpace(serverCfg?.RoleTaskWebhookUrl))
                    throw new InvalidOperationException("--role-tasks webhook requires [server].role_task_webhook_url in bindings.");
                if (roleTaskVerifier is null)
                    throw new InvalidOperationException("--role-tasks webhook requires [server].role_task_hmac_secret in bindings.");
                webhookBroker = new WebhookRoleTaskBroker(
                    roleTaskVerifier,
                    serverCfg.RoleTaskWebhookUrl,
                    timeout: TimeSpan.FromMinutes(10),
                    roles: bundle.Spec.Roles,
                    spec: bundle.Spec);
                roleTaskHandler = webhookBroker;
                break;
            default:
                throw new ArgumentException($"Unsupported --role-tasks '{roleTaskMode}'. Expected interactive|auto|deferred|webhook.");
        }

        if (options.Port < 1 || options.Port > 65535)
            throw new ArgumentOutOfRangeException(nameof(options.Port), $"Invalid port {options.Port}. Expected 1..65535.");
        if (options.AdminPort is { } ap && (ap < 1 || ap > 65535))
            throw new ArgumentOutOfRangeException(nameof(options.AdminPort), $"Invalid admin port {ap}. Expected 1..65535.");

        var builder = WebApplication.CreateBuilder();
        ServerSecurityPolicy.ConfigureBuilder(builder, options, serverCfg);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(5));

        var disposables = new List<IDisposable>();
        foreach (var t in tools)
            if (t is IDisposable d) disposables.Add(d);
        if (externs is IDisposable ed) disposables.Add(ed);
        if (roleTaskHandler is IDisposable ad) disposables.Add(ad);

        if (config.TelemetryBinding is { } telCfg && !string.IsNullOrWhiteSpace(telCfg.OtlpEndpoint))
        {
            var otlp = AutoOrgOtlpTelemetry.StartFromBindings(telCfg);
            if (otlp is not null) disposables.Add(otlp);
        }

        ValidateJudgeBindings(bundle.Spec, config);

        if (clusterMode == "orleans")
        {
            return BuildOrleansAppliance(builder, options, bundle, config, security, tools, externs, roleTaskBroker, roleTaskMode, roleTaskVerifier, disposables);
        }

        var fabric = await BuildFabricApplianceAsync(
            builder, options, bundle, rawSource, verifyReport, config, security, tools, externs,
            roleTaskBroker, webhookBroker, deferredInbox, roleTaskHandler, roleTaskVerifier, clusterMode == "rendezvous", disposables, ct).ConfigureAwait(false);
        if (fabric.Engine is not null)
            mockSpecSource.Attach(fabric.Engine);
        return fabric;
    }

    private static async Task<(OrgBundle Bundle, string RawSource, VerificationReport? Report)> LoadInitialBundleAsync(
        AutoOrgServerOptions options,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(options.BundlePath))
        {
            var json = await File.ReadAllTextAsync(options.BundlePath, ct).ConfigureAwait(false);
            var bundle = OrgBundle.FromManifestJson(json, options.EffectiveProofPolicy, options.BuildProofTrust());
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
            verifiedProps.AddRange(ProofCertifier.BoundedResults(v, rep)
                .Where(p => p.Result == ProofPropertyResults.Proved).Select(p => p.Name));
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
        OrgRuntimeConfig config,
        ServerSecurityPolicy security,
        IReadOnlyList<IOrgToolAdapter> tools,
        IOrgExternDispatcher? externs,
        InteractiveRoleTaskBroker roleTaskBroker,
        WebhookRoleTaskBroker? webhookBroker,
        DeferredRoleTaskInbox? deferredInbox,
        IRoleTaskHandler roleTaskHandler,
        SignedRoleTaskVerifier? roleTaskVerifier,
        bool rendezvousEnabled,
        List<IDisposable> disposables,
        CancellationToken ct)
    {
        var app = builder.Build();
        security.ConfigureMiddleware(app, options);
        var ingressBinding = config.IngressBinding ?? IngressBindingEntry.Default;
        var inboxEnabled = InboxStoreFactory.IsEnabled(ingressBinding, config.ActorBinding);
        var engine = new OrgFabricEngine(bundle, options.EffectiveProofPolicy, config, tools, roleTaskHandler, externs, proofTrust: options.BuildProofTrust());
        if (deferredInbox is not null)
        {
            deferredInbox.OnTimeoutAsync = (ev, ct) => engine.RecordRoleTaskSlaTimeoutAsync(
                ev.ExpiredTask.CorrelationId,
                ev.ExpiredTask.ActorName,
                ev.ExpiredTask.ActorKey,
                ev.ExpiredTask.RoleName,
                ev.ExpiredTask.TaskName,
                ev.ExpiredTask.BoundHash,
                ev.EscalatedTask?.RoleName,
                $"rtto_{ev.ExpiredTask.TaskId}",
                ct);
        }

        IngressInbox? inbox = null;
        if (inboxEnabled)
        {
            var inboxStore = InboxStoreFactory.Create(config.ActorBinding, config.BaseDirectory);
            inbox = new IngressInbox(engine, inboxStore, ingressBinding, scope: bundle.Spec.Name, podId: options.PodIp, ownsStore: true);
            disposables.Add(new ActionDisposable(() => inbox.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        }
        // Owner-side pool for batches handed off by `/internal/deliver` (receiver-commit forwards), delivered right after the reply.
        var ownerCascade = new SemaphoreSlim(ingressBinding.CascadeConcurrency);
        disposables.Add(ownerCascade);

        if (config.ServerBinding is { } srvCfg && !string.IsNullOrWhiteSpace(srvCfg.EgressWebhookUrl))
        {
            var egress = new WebhookEgressDispatcher(engine, srvCfg.EgressWebhookUrl, srvCfg.EgressHmacSecret);
            disposables.Add(egress);
        }

        var clusterSecret = !string.IsNullOrWhiteSpace(options.ClusterSecret) ? options.ClusterSecret : null;
        ServerSecurityPolicy.RequireClusterSecret(rendezvousEnabled, clusterSecret, options.BindHost, "/internal/deliver");

        OrgClusterRouter? router = null;
        var currentIngressPod = new AsyncLocal<string>();
        if (rendezvousEnabled)
        {
            router = new OrgClusterRouter(
                options.PodIp,
                $"http://{options.PodIp}:{options.EffectivePeerPort}",
                options.HeadlessDnsHost,
                options.EffectivePeerPort,
                options.StaticPeers,
                clusterSecret: clusterSecret,
                forwardTimeout: config.ServerBinding?.ClusterForwardTimeoutSeconds is { } fwdSec ? TimeSpan.FromSeconds(fwdSec) : null);

            engine.ClusterActorForwarder = async (actorName, key, env, receiverCommitOnly, forwardCt) =>
            {
                var ingressRoot = engine.IsForwardingIngressRoot;
                var inboxRoot = engine.IsForwardingInboxRoot;
                var inboxRootEnvelopeId = engine.InboxRootEnvelopeId;
                var awaitCascade = engine.IsAwaitingForwardedCascade;
                var hopCount = engine.CurrentHopCount;
                var ingress = currentIngressPod.Value ?? options.PodIp;
                var (forwarded, executedOn) = await router.RouteOrForwardAsync(actorName, key, env, ingress, forwardCt,
                    receiverCommitOnly: receiverCommitOnly, ingressRoot: ingressRoot,
                    onOutcome: outcome => engine.ReportForwardedOutcome(env.EnvelopeId, outcome, null),
                    awaitCascade: awaitCascade, inboxRoot: inboxRoot, inboxRootEnvelopeId: inboxRootEnvelopeId,
                    hopCount: hopCount).ConfigureAwait(false);
                if (forwarded) engine.ReportForwardedOutcome(env.EnvelopeId, null, executedOn);
                return forwarded;
            };
        }

        // Recover pending outboxes AFTER wiring egress webhooks and cluster forwarding so recovered batches deliver cleanly!
        await engine.RecoverPendingOutboxesAsync(ct, isolateFailures: true).ConfigureAwait(false);

        if (inbox is not null)
        {
            inbox.Start();
            app.Lifetime.ApplicationStopping.Register(() => inbox.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult());
        }

        // The reaper finishes batches whose deliverer crashed; the inbox relies on it after every handoff.
        bool recoverOutboxes = engine.ActorStore.IsDistributed || rendezvousEnabled || inbox is not null;
        _ = Task.Run(async () =>
        {
            while (!app.Lifetime.ApplicationStopping.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), app.Lifetime.ApplicationStopping).ConfigureAwait(false);
                    currentIngressPod.Value = options.PodIp;
                    var stats = await engine.RefreshOutboxStatsAsync(app.Lifetime.ApplicationStopping).ConfigureAwait(false);
                    if (recoverOutboxes || stats.PendingBatches > 0)
                        await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.FromSeconds(3), app.Lifetime.ApplicationStopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch { /* retry next tick */ }
            }
        });

        if (deferredInbox is not null)
        {
            var slaStopping = app.Lifetime.ApplicationStopping;
            _ = Task.Run(() => DeferredRoleTaskInbox.RunResponseRecoveryAsync(
                () => [(deferredInbox, engine)], slaStopping));
            _ = Task.Run(async () =>
            {
                while (!slaStopping.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), slaStopping).ConfigureAwait(false);
                        await deferredInbox.SweepExpiredAsync(ct: slaStopping).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { break; }
                    catch { /* retry next tick */ }
                }
            });
        }

        // Hot-reload watcher for dev `--spec ... --watch`
        var latestRawSource = rawSource;
        var appliedRoles = bundle.Spec.Roles;
        var reloadLock = new SemaphoreSlim(1, 1);
        disposables.Add(reloadLock);
        async Task<(bool Reloaded, string Detail)> TryReloadSpecAsync(CancellationToken reloadCt)
        {
            if (string.IsNullOrWhiteSpace(options.SpecPath))
                return (false, "No --spec path configured.");
            await reloadLock.WaitAsync(reloadCt).ConfigureAwait(false);
            try
            {
                var (nextBundle, nextRaw, _) = await CompileAndVerifySpecAsync(options.SpecPath, reloadCt).ConfigureAwait(false);
                var current = engine.ActiveBundle;
                bool rolesChanged = !appliedRoles.SequenceEqual(nextBundle.Spec.Roles)
                    || !current.Spec.Roles.SequenceEqual(nextBundle.Spec.Roles);
                if (!rolesChanged && nextBundle.LawSha256 == current.LawSha256 && nextBundle.ContractSha256 == current.ContractSha256)
                    return (false, "No changes detected.");

                string detail;
                if (nextBundle.ContractSha256 == current.ContractSha256)
                {
                    engine.HotSwapBundle(nextBundle);
                    detail = $"Hot-swapped law {current.LawSha256[..8]} -> {nextBundle.LawSha256[..8]}";
                }
                else if (nextBundle.CanHotSwapFrom(current, ProofPolicy.DevBfs, out var reason))
                {
                    await engine.UpgradeBundleAsync(nextBundle, UpgradePolicy.MigrateInPlace, reloadCt).ConfigureAwait(false);
                    detail = $"Migrated in-place to v{nextBundle.Spec.Version} ({nextBundle.LawSha256[..8]})";
                }
                else
                    return (false, $"Reload rejected (breaking contract change): {reason}");

                if (deferredInbox is not null)
                    await deferredInbox.UpdateRolesAsync(nextBundle.Spec.Roles, reloadCt).ConfigureAwait(false);
                webhookBroker?.UpdateRoles(nextBundle.Spec.Roles);
                appliedRoles = nextBundle.Spec.Roles;
                Volatile.Write(ref latestRawSource, nextRaw);
                return (true, detail);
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
            var debounceLock = new object();
            CancellationTokenSource? debounceCts = null;
            void OnChanged(object? _, FileSystemEventArgs __)
            {
                CancellationToken token;
                lock (debounceLock)
                {
                    if (debounceCts is not null)
                    {
                        try { debounceCts.Cancel(); } catch { }
                        debounceCts.Dispose();
                    }
                    debounceCts = new CancellationTokenSource();
                    token = debounceCts.Token;
                }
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
            disposables.Add(new ActionDisposable(() =>
            {
                lock (debounceLock)
                {
                    if (debounceCts is not null)
                    {
                        try { debounceCts.Cancel(); } catch { }
                        debounceCts.Dispose();
                        debounceCts = null;
                    }
                }
            }));
        }

        bool IsAuthorizedWrite(HttpContext ctx, string rawBody)
            => security.AuthorizeAdminWrite(ctx);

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
            podName = options.PodName,
            ingress = ServerJsonHelpers.IngressHealth(engine.IngressAdmission, inbox),
            delivery = ServerJsonHelpers.DeliveryHealth(engine)
        }));

        app.MapGet("/ring", async (HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!security.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            var peers = router is not null
                ? (await router.GetLivePeersAsync(forceRefresh: true, reqCt)).Select(p => p.PeerId).ToArray()
                : new[] { options.PodIp };
            return Results.Json(new { cluster = options.ClusterMode, self = options.PodIp, podName = options.PodName, peers });
        });

        async Task<IResult> HandleIngressAsync(string target, string msgType, HttpContext ctx)
        {
            var (parsed, parseResult) = await FilesHttp.TryReadIngressAsync(
                ctx, engine.ActiveBundle.Spec, msgType, engine.Files, engine.FileScope, security, ctx.RequestAborted);
            if (parseResult is not null) return parseResult;
            var rawBody = parsed!.RawEnvelopeJson;
            var obj = parsed.EnvelopeObject;
            var uploadedFileIds = parsed.UploadedFileIds;

            var corrId = obj["correlationId"]?.GetValue<string>()
                ?? ctx.Request.Headers["X-Correlation-Id"].FirstOrDefault()
                ?? $"corr_{Guid.NewGuid():N}"[..16];
            var sender = obj["sender"]?.GetValue<string>()
                ?? ctx.Request.Headers["X-Sender"].FirstOrDefault()
                ?? "External";
            var envId = obj["envelopeId"]?.GetValue<string>()
                ?? ctx.Request.Headers["X-Idempotency-Key"].FirstOrDefault()
                ?? ctx.Request.Headers["Idempotency-Key"].FirstOrDefault()
                ?? security.KeylessIngressEnvelopeId(ctx, rawBody, engine.ActiveBundle.Spec.Name);

            if (!security.VerifyIngress(ctx, rawBody, out var ingErr))
            {
                await FilesHttp.CleanupAsync(engine.Files, engine.FileScope, uploadedFileIds);
                return Results.Json(new { ok = false, error = ingErr }, statusCode: 401);
            }
            if (!ServerSecurityPolicy.ValidateExternalIngressEnvelope(engine.ActiveBundle.Spec, sender, msgType, out var spoofErr))
            {
                await FilesHttp.CleanupAsync(engine.Files, engine.FileScope, uploadedFileIds);
                return Results.Json(new { ok = false, error = spoofErr }, statusCode: 403);
            }
            if (!ExternalIngressGuard.ValidateTarget(engine.ActiveBundle.Spec, target, out var targetErr))
            {
                await FilesHttp.CleanupAsync(engine.Files, engine.FileScope, uploadedFileIds);
                return Results.Json(new { ok = false, error = targetErr }, statusCode: 404);
            }

            var payload = parsed.Payload;

            if (inbox is not null)
            {
                var explicitId = obj["envelopeId"] is not null
                    || !string.IsNullOrEmpty(ctx.Request.Headers["X-Idempotency-Key"].FirstOrDefault())
                    || !string.IsNullOrEmpty(ctx.Request.Headers["Idempotency-Key"].FirstOrDefault());
                return await InboxHttp.SubmitAsync(ctx, inbox, new OrgEnvelope(envId, corrId, sender, target, msgType, payload),
                    rawBody, explicitId, security.HasIngressSecret ? "hmac" : "none", options.PodIp);
            }

            IDisposable admission;
            try { admission = engine.IngressAdmission.Admit(); }
            catch (IngressBackpressureException ex) { return ServerJsonHelpers.Backpressure(ctx, ex, corrId); }
            using var admitted = admission;

            currentIngressPod.Value = options.PodIp;
            var priorOutputCount = engine.GetExternalOutputs(corrId).Count;
            try
            {
                await engine.SubmitExternalAsync(corrId, sender, target, msgType, payload, envId, ctx.RequestAborted, ingressRoot: true);
            }
            catch (IngressBackpressureException ex)
            {
                return ServerJsonHelpers.Backpressure(ctx, ex, corrId);
            }
            catch (OrgSecurityViolationException ex)
            {
                return Results.Json(new { ok = false, error = ex.Message, correlationId = corrId }, statusCode: 422);
            }
            // A payload its declared types can't hold (e.g. an Int beyond int32) is the client's error.
            catch (OrgValueTypeException ex)
            {
                return Results.Json(new { ok = false, code = "invalid_payload", error = ex.Message, correlationId = corrId }, statusCode: 400);
            }
            catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
            {
                app.Logger.LogWarning(ex, "Transient store error on ingress for correlationId={CorrelationId} envelopeId={EnvelopeId} target={Target} msgType={MsgType}",
                    corrId, envId, target, msgType);
                ctx.Response.Headers["X-AutoOrg-Ingress-Pod"] = options.PodIp;
                return StoreErrorHttp.UnavailableResult(ctx, retryAfter, corrId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ctx.RequestAborted.IsCancellationRequested)
            {
                app.Logger.LogError(ex, "Unhandled ingress error for correlationId={CorrelationId} envelopeId={EnvelopeId} target={Target} msgType={MsgType}",
                    corrId, envId, target, msgType);
                ctx.Response.Headers["X-AutoOrg-Ingress-Pod"] = options.PodIp;
                return Results.Json(new
                {
                    ok = false,
                    code = "internal_error",
                    error = "Internal server error.",
                    correlationId = corrId,
                    envelopeId = envId,
                    ingressPod = options.PodIp
                }, statusCode: 500);
            }

            var outs = engine.GetExternalOutputs(corrId).Skip(priorOutputCount).ToList();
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
        FilesHttp.MapEndpoints(app, engine.Files, engine.FileScope, security);
        if (inbox is not null)
            InboxHttp.MapEndpoints(app, inbox, security);
        OutboxHttp.MapEndpoints(app, engine, security);
        McpGateway.Create(config.McpServerBinding, () => engine.ActiveBundle.Spec, inbox, security, options.PodIp,
            async (correlationId, rootEnvelopeId, roleTasksCt) =>
            {
                var pending = new List<McpPendingRoleTask>();
                if (webhookBroker is not null)
                    pending.AddRange(webhookBroker.ListPending().Where(r => r.CorrelationId == correlationId && r.RootEnvelopeId == rootEnvelopeId)
                        .Select(r => new McpPendingRoleTask(r.RoleName, r.TaskName, null, r.ExpiresAt)));
                if (deferredInbox is not null)
                    pending.AddRange((await deferredInbox.ListAsync(roleTasksCt).ConfigureAwait(false))
                        .Where(r => r.CorrelationId == correlationId && r.RootEnvelopeId == rootEnvelopeId)
                        .Select(r => new McpPendingRoleTask(r.RoleName, r.TaskName, r.RequestedAt, r.ExpiresAt)));
                pending.AddRange(roleTaskBroker.GetPending().Where(r => r.CorrelationId == correlationId && r.RootEnvelopeId == rootEnvelopeId)
                    .Select(r => new McpPendingRoleTask(r.RoleName, r.TaskName, r.RequestedAt, null)));
                return pending;
            }, app.Logger)?.Map(app);

        if (rendezvousEnabled)
        {
            app.MapPost("/internal/deliver", async (HttpContext ctx) =>
            {
                if (!string.IsNullOrWhiteSpace(clusterSecret))
                {
                    var provided = ctx.Request.Headers["X-AutoOrg-Cluster-Secret"].FirstOrDefault();
                    if (!FixedTimeStringEquals(provided, clusterSecret))
                        return Results.Json(new { ok = false, error = "Invalid or missing X-AutoOrg-Cluster-Secret." }, statusCode: 401);
                }

                using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                var rawBody = await reader.ReadToEndAsync(ctx.RequestAborted);
                if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var obj, out var parseErr))
                    return Results.Json(new { ok = false, error = parseErr }, statusCode: 400);

                var envId = obj!["envelopeId"]?.GetValue<string>();
                var corrId = obj["correlationId"]?.GetValue<string>();
                var sender = obj["sender"]?.GetValue<string>();
                var target = obj["target"]?.GetValue<string>();
                var msgType = obj["msgType"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(envId) || string.IsNullOrWhiteSpace(corrId) || string.IsNullOrWhiteSpace(sender)
                    || string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(msgType))
                    return Results.Json(new { ok = false, error = "Missing required envelope fields." }, statusCode: 400);

                var ingress = obj["ingressPod"]?.GetValue<string>() ?? options.PodIp;
                var payload = ServerJsonHelpers.ConvertPayload(obj["payload"]?.AsObject());

                currentIngressPod.Value = ingress;
                try
                {
                    await ClusterDeliverHop.RunAsync(engine, inbox, new OrgEnvelope(envId, corrId, sender, target, msgType, payload), payload, obj,
                        ctx, ownerCascade, app.Lifetime.ApplicationStopping, app.Logger);
                }
                catch (IngressBackpressureException ex)
                {
                    ctx.Response.Headers["X-AutoOrg-Executed-Pod"] = options.PodIp;
                    return ServerJsonHelpers.Backpressure(ctx, ex, corrId);
                }
                catch (OrgSecurityViolationException ex)
                {
                    if (ex is ToolBudgetExceededException)
                        ctx.Response.Headers["X-AutoOrg-Outcome"] = InboxOutcome.BudgetExceeded;
                    return Results.Json(new { ok = false, error = ex.Message, correlationId = corrId }, statusCode: 422);
                }
                // A payload its declared types can't hold (e.g. an Int beyond int32) is the client's error.
                catch (OrgValueTypeException ex)
                {
                    return Results.Json(new { ok = false, code = "invalid_payload", error = ex.Message, correlationId = corrId }, statusCode: 400);
                }
                catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
                {
                    app.Logger.LogWarning(ex, "Transient store error on internal delivery for correlationId={CorrelationId} envelopeId={EnvelopeId} target={Target} msgType={MsgType}",
                        corrId, envId, target, msgType);
                    ctx.Response.Headers["X-AutoOrg-Executed-Pod"] = options.PodIp;
                    return StoreErrorHttp.UnavailableResult(ctx, retryAfter, corrId);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ctx.RequestAborted.IsCancellationRequested)
                {
                    app.Logger.LogError(ex, "Unhandled internal delivery error for correlationId={CorrelationId} envelopeId={EnvelopeId} target={Target} msgType={MsgType}",
                        corrId, envId, target, msgType);
                    ctx.Response.Headers["X-AutoOrg-Executed-Pod"] = options.PodIp;
                    return Results.Json(new
                    {
                        ok = false,
                        code = "internal_error",
                        error = "Internal server error.",
                        correlationId = corrId,
                        envelopeId = envId,
                        executedPod = options.PodIp
                    }, statusCode: 500);
                }
                ctx.Response.Headers["X-AutoOrg-Executed-Pod"] = options.PodIp;
                return Results.Json(new { ok = true, executedPod = options.PodIp, executedPodName = options.PodName });
            });
        }

        app.MapGet("/v1/state", (HttpContext ctx) =>
            !security.AuthorizeRead(ctx)
                ? Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401)
                : Results.Json(engine.GetAllActorStates()));

        app.MapGet("/v1/state/{actor}/keys", (string actor, HttpContext ctx) =>
            !security.AuthorizeRead(ctx)
                ? Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401)
                : MissionHost.QueryActorKeys(ctx, engine, actor));

        app.MapGet("/v1/state/{actor}/{key}", async (string actor, string key, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!security.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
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

        app.MapGet("/v1/memories/{storeName}", (string storeName, HttpContext ctx) =>
        {
            if (!security.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            if (!engine.ActiveBundle.Spec.Memories.Any(m => m.Name == storeName))
                return Results.NotFound(new { error = $"Unknown memory store '{storeName}'." });
            return Results.Json(OrgFabricEngine.MemorySnapshot(engine.Memory, storeName));
        });

        app.MapPost("/v1/memories/{storeName}/curate", async (string storeName, HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var rawBody = await reader.ReadToEndAsync(ctx.RequestAborted);
            if (!IsAuthorizedWrite(ctx, rawBody))
                return Results.Json(new { ok = false, error = ServerSecurityPolicy.AdminUnauthorizedError }, statusCode: 401);
            if (!engine.ActiveBundle.Spec.Memories.Any(m => m.Name == storeName))
                return Results.NotFound(new { error = $"Unknown memory store '{storeName}'." });
            if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var obj, out var parseErr))
                return Results.Json(new { ok = false, error = parseErr }, statusCode: 400);

            var action = obj!["action"]?.GetValue<string>() ?? "promote";
            if (MemoryCuration.Apply(engine.Memory, storeName, "ServerCurator", obj, action, out var count) is { } error)
                return error;
            engine.BroadcastMemorySnapshot(storeName, "curator");
            return Results.Json(new { ok = true, storeName, action, promoted = count });
        });

        app.MapGet("/v1/role-tasks/pending", async (HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!security.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            if (webhookBroker is not null)
            {
                return Results.Json(new
                {
                    mode = "webhook",
                    pending = webhookBroker.ListPending().Select(r => new
                    {
                        taskId = r.GateId,
                        correlationId = r.CorrelationId,
                        actorName = r.ActorName,
                        actorKey = r.ActorKey,
                        roleName = r.RoleName,
                        taskName = r.TaskName,
                        boundHash = r.BoundHash,
                        contextArgs = r.ContextArgs,
                        schema = r.Schema,
                        actorStateSnapshot = r.ActorStateSnapshot,
                        expiresAt = r.ExpiresAt
                    })
                });
            }
            if (deferredInbox is not null)
            {
                var parked = await deferredInbox.ListAsync(reqCt).ConfigureAwait(false);
                return Results.Json(new
                {
                    mode = "deferred",
                    interactive = false,
                    pending = parked.Select(r => new
                    {
                        r.TaskId,
                        r.CorrelationId,
                        r.ActorName,
                        r.ActorKey,
                        r.RoleName,
                        r.TaskName,
                        r.BoundHash,
                        r.ContextArgs,
                        r.Schema,
                        r.ActorStateSnapshot,
                        r.RequestedAt,
                        r.ExpiresAt,
                        r.Resolving
                    })
                });
            }
            return Results.Json(new
            {
                mode = roleTaskBroker.InteractiveMode ? "interactive" : "deferred",
                interactive = roleTaskBroker.InteractiveMode,
                pending = roleTaskBroker.GetPending()
            });
        });

        async Task<IResult> HandleRoleTaskResponseAsync(string? taskId, HttpContext ctx)
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var rawBody = await reader.ReadToEndAsync(ctx.RequestAborted);
            if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var obj, out var parseErr))
                return Results.Json(new { resolved = false, error = parseErr }, statusCode: 400);

            string principal = obj!["principal"]?.GetValue<string>() is { Length: > 0 } p ? p : "operator@local";
            string? reason = obj["reason"]?.GetValue<string>();
            string sig = obj["signatureHex"]?.GetValue<string>() ?? "";
            var rawResponse = RoleTaskResponseBinding.ReadResponseObject(obj);
            var expiresAtUnix = RoleTaskResponseBinding.ExpiresAt(obj);

            if (webhookBroker is not null)
                return WebhookRoleTaskResponses.SubmitWebhookResponse(webhookBroker, engine.ActiveBundle.Spec, taskId, obj, principal, reason, sig);

            if (string.IsNullOrWhiteSpace(taskId))
                return Results.Json(new { resolved = false, error = "Missing taskId." }, statusCode: 400);

            if (roleTaskVerifier is null)
            {
                var denied = security.UnsignedRoleTaskFailure(ctx);
                if (denied is not null)
                    return denied;
            }

            if (deferredInbox is not null && roleTaskBroker.GetPending().All(x => x.TaskId != taskId))
            {
                return await deferredInbox.RespondAsync(
                    engine, taskId, rawResponse, principal, reason, sig, expiresAtUnix, roleTaskVerifier, security, ctx, options.PodIp, ctx.RequestAborted);
            }

            var pendingUi = roleTaskBroker.GetPending().FirstOrDefault(x => x.TaskId == taskId);
            if (pendingUi is null) return Results.NotFound(new { resolved = false, error = "Pending role task not found." });

            var activeSpec = engine.ActiveBundle.Spec;
            var taskDecl = activeSpec.RoleTaskDecls.FirstOrDefault(t => t.Name == pendingUi.TaskName);
            if (taskDecl is null)
                return Results.Json(new { resolved = false, error = $"Unknown task '{pendingUi.TaskName}'." }, statusCode: 400);
            if (!RoleTaskCodec.TryValidateResponse(activeSpec, taskDecl, rawResponse, out var validated, out var verr))
                return Results.Json(new { resolved = false, error = verr }, statusCode: 400);
            var respSha = RoleTaskCodec.ComputeResponseSha256(taskDecl, validated);
            var suppliedSha = obj["responseSha256"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(suppliedSha) && !string.Equals(suppliedSha, respSha, StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { resolved = false, error = "Response payload does not match responseSha256." }, statusCode: 400);

            if (security.JwtEnabled && ctx.User.Identity?.IsAuthenticated == true && string.IsNullOrWhiteSpace(sig))
            {
                if (!security.TryAuthorizeJwtRoleTask(ctx, pendingUi.RoleName, out var jwtPrincipal, out var jwtErr))
                    return Results.Json(new { resolved = false, error = jwtErr }, statusCode: 403);
                principal = jwtPrincipal;
            }
            else if (roleTaskVerifier is not null)
            {
                var submission = new SignedRoleTaskResponse(
                    pendingUi.CorrelationId, pendingUi.ActorName, pendingUi.ActorKey, pendingUi.RoleName, pendingUi.TaskName,
                    pendingUi.BoundHash, taskId, principal, validated, respSha, expiresAtUnix, sig, reason);
                if (!roleTaskVerifier.TryAccept(submission, out var err, out var reused))
                    return Results.Json(new { resolved = false, error = err }, statusCode: reused ? 409 : 403);
            }
            else if (security.JwtEnabled)
            {
                return Results.Json(new { resolved = false, error = "Bearer JWT authentication is required to respond to role tasks." }, statusCode: 401);
            }

            bool ok = roleTaskBroker.TryResolve(taskId, validated, principal, reason);
            return ok
                ? Results.Json(new { resolved = true, applied = true, taskId, response = validated, ingressPod = options.PodIp })
                : Results.NotFound(new { resolved = false, applied = false });
        }

        app.MapPost("/v1/role-tasks/{taskId}/respond", (string taskId, HttpContext ctx) => HandleRoleTaskResponseAsync(taskId, ctx));
        app.MapPost("/v1/role-tasks/callback", (Delegate)((HttpContext ctx) => HandleRoleTaskResponseAsync(null, ctx)));

        app.MapGet("/v1/flights", (HttpContext ctx) =>
            !security.AuthorizeRead(ctx)
                ? Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401)
                : MissionHost.QueryFlights(ctx, engine));

        app.MapGet("/v1/correlations", (HttpContext ctx) =>
            !security.AuthorizeRead(ctx)
                ? Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401)
                : MissionHost.QueryCorrelations(ctx, engine));

        app.MapGet("/v1/telemetry", (HttpContext ctx) =>
            !security.AuthorizeRead(ctx)
                ? Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401)
                : Results.Json(engine.GetTelemetrySnapshot()));

        app.MapGet("/openapi.json", (HttpContext ctx) =>
            !security.AuthorizeRead(ctx)
                ? Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401)
                : Results.Content(
                    ServerOpenApi.BuildApplianceJson(engine.ActiveBundle.Spec, engine.ActiveBundle, options, isOrleans: false, inboxEnabled: inbox is not null),
                    "application/json; charset=utf-8"));

        app.MapGet("/docs", (HttpContext ctx) =>
            !security.AuthorizeRead(ctx)
                ? Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401)
                : Results.Content(
                    ServerOpenApi.BuildDocsHtml($"aorg-server — {engine.ActiveBundle.Spec.Name}", "/openapi.json"),
                    "text/html; charset=utf-8"));

        SandboxHttp.Map(app, "/v1", () => engine.Sandboxes, security.AuthorizeRead, security.AuthorizeControlPlaneMutation);

        if (options.EnableUi)
        {
            var emittedTla = TlaEmitter.EmitPreview(bundle.Spec);
            var vizOpts = new VisualizerOptions(
                Spec: bundle.Spec,
                RawAorgSource: rawSource,
                EmittedTlaSource: emittedTla,
                VerifyReport: verifyReport,
                CounterexampleDemoReport: null,
                Engine: engine,
                FoundryConfig: config,
                RoleTaskBroker: roleTaskBroker,
                PresetScenarios: [],
                Port: options.Port,
                GetRawAorgSource: () => Volatile.Read(ref latestRawSource),
                AuthorizeWrite: IsAuthorizedWrite,
                RoleTaskVerifier: roleTaskVerifier,
                AuthorizeRead: security.AuthorizeRead,
                AuthorizeUnsignedRoleTask: security.AuthorizeUnsignedRoleTask,
                LoginPath: security.HasAdminApiKey ? "/ui/login" : null,
                SseHeartbeatInterval: options.SseHeartbeatInterval,
                Inbox: inbox);
            security.MapUiLogin(app);
            AutoOrgVisualizerHost.MapVisualizerEndpoints(app, vizOpts, uiPath: "/ui");
            MissionHost.Map(app, "appliance", options.ClusterMode.ToLowerInvariant(), options.PodIp,
                ["bootstrap", "dispatch", "ring", "health", "roleTasks", "state", "stateKeys", "flights", "correlations", "telemetry", "memories", "stream", "counterfactual",
                    .. engine.Sandboxes is not null ? new[] { "sandboxes" } : Array.Empty<string>(),
                    .. inbox is null ? Array.Empty<string>() : ["inbox"],
                    .. KubernetesScale.MapIfConfigured(app, security)], security.AuthorizeRead, vizOpts.LoginPath,
                authorizeMutation: security.AuthorizeControlPlaneMutation);
            app.MapGet("/", (HttpContext ctx) =>
            {
                if (security.ReadAuthRequired && !security.AuthorizeRead(ctx))
                {
                    if (security.HasAdminApiKey
                        && ctx.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
                        return Results.Redirect("/ui/login");
                    return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
                }
                return Results.Redirect("/ui");
            });
        }

        var built = new BuiltApplianceServer
        {
            App = app,
            Engine = engine,
            RoleTaskBroker = roleTaskBroker,
            Router = router,
            TryReloadSpecAsync = TryReloadSpecAsync,
            Inbox = inbox
        };
        foreach (var d in disposables) built.TrackDisposable(d);
        return built;
    }

    private static BuiltApplianceServer BuildOrleansAppliance(
        WebApplicationBuilder builder,
        AutoOrgServerOptions options,
        OrgBundle bundle,
        OrgRuntimeConfig config,
        ServerSecurityPolicy security,
        IReadOnlyList<IOrgToolAdapter> tools,
        IOrgExternDispatcher? externs,
        InteractiveRoleTaskBroker roleTaskBroker,
        string roleTaskMode,
        SignedRoleTaskVerifier? roleTaskVerifier,
        List<IDisposable> disposables)
    {
        if (options.Watch)
            throw new NotSupportedException("--watch is not supported with --cluster orleans (use rolling deploys or OrgActorGrain.MigrateStateAsync).");
        if (roleTaskMode == "webhook" && HasRoleTaskAssignments(bundle.Spec))
            throw new NotSupportedException("--role-tasks webhook is not supported with --cluster orleans; use --role-tasks deferred (GET /v1/role-tasks/pending, POST /v1/role-tasks/{taskId}/respond).");

        var engine = new OrgFabricEngine(
            bundle,
            options.EffectiveProofPolicy,
            config,
            tools,
            roleTaskBroker,
            externs,
            actorStateStore: new InMemoryActorStateStore(),
            reminderStore: new InMemoryReminderStore(),
            proofTrust: options.BuildProofTrust());
        var memory = engine.Memory;
        var egressUrl = config.ServerBinding?.EgressWebhookUrl;
        var egressSecret = config.ServerBinding?.EgressHmacSecret;
        HttpClient? egressHttp = !string.IsNullOrWhiteSpace(egressUrl) ? new HttpClient { Timeout = TimeSpan.FromSeconds(15) } : null;
        if (egressHttp is not null) disposables.Add(egressHttp);
        if (!string.IsNullOrWhiteSpace(egressUrl))
        {
            var egress = new WebhookEgressDispatcher(engine, egressUrl, egressSecret);
            disposables.Add(egress);
        }

        builder.Services.AddSingleton(bundle);
        builder.Services.AddSingleton(memory);
        builder.Services.AddSingleton(sp =>
            new OrleansRoleTaskGateway(bundle, sp.GetRequiredService<IGrainFactory>(), config, autoRespond: roleTaskMode == "auto"));
        builder.Services.AddSingleton<IOrleansRoleTaskDeliverer>(sp => sp.GetRequiredService<OrleansRoleTaskGateway>());

        // Durable ingress inbox on lane/receipt/scope grains. Agent targets still run in this silo's engine.
        var inboxBinding = (config.IngressBinding ?? IngressBindingEntry.Default) is { InboxEnabled: true } ib ? ib : null;
        if (inboxBinding is not null)
        {
            var inboxSettings = new OrleansInboxSettings(
                IngressInboxOptions.From(inboxBinding),
                TimeSpan.FromSeconds(config.ServerBinding?.OrleansResponseTimeoutSeconds ?? 30),
                options.PodIp);
            builder.Services.AddSingleton(inboxSettings);
            builder.Services.AddSingleton<IngressLaneCapacity>();
            builder.Services.AddSingleton(sp => new OrleansInboxStore(sp.GetRequiredService<IGrainFactory>(), inboxSettings));
            builder.Services.AddSingleton<IIngressLaneExecutor>(sp => new OrleansIngressExecutor(
                sp.GetRequiredService<IGrainFactory>(), engine, options.PodIp,
                sp.GetRequiredService<OrleansInboxSettings>(),
                sp.GetService<ILogger<OrleansIngressExecutor>>()));
        }
        builder.Services.AddSingleton<IOrleansEffectHost>(sp =>
            new DeclarativeOrleansEffectHost(bundle, sp.GetRequiredService<IGrainFactory>(), tools, externs, memory, egressUrl, egressSecret, egressHttp,
                sp.GetRequiredService<OrleansRoleTaskGateway>(), engine,
                outputLog: inboxBinding is null ? null
                    : (ev, outCt) => sp.GetRequiredService<OrleansInboxStore>().AppendOutputAsync(bundle.Spec.Name, InboxOutput.From(ev), outCt)));

        builder.UseOrleans(silo =>
        {
            silo.Configure<ClusterOptions>(o =>
            {
                o.ClusterId = $"autoorg-{bundle.Spec.Name.ToLowerInvariant()}";
                o.ServiceId = $"autoorg-{bundle.Spec.Name.ToLowerInvariant()}";
            });
            if (config.ServerBinding?.OrleansResponseTimeoutSeconds is { } responseTimeoutSec)
            {
                var responseTimeout = TimeSpan.FromSeconds(responseTimeoutSec);
                silo.Configure<SiloMessagingOptions>(o => o.ResponseTimeout = responseTimeout);
                silo.Configure<ClientMessagingOptions>(o => o.ResponseTimeout = responseTimeout);
            }
            var provider = options.EffectiveOrleansProvider;
            if (provider == "memory")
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
                switch (provider)
                {
                    case "postgres":
                        silo.UseAdoNetClustering(o => { o.Invariant = "Npgsql"; o.ConnectionString = options.OrleansStorageConn; });
                        silo.AddAdoNetGrainStorage("AutoOrgStore", o => { o.Invariant = "Npgsql"; o.ConnectionString = options.OrleansStorageConn; });
                        silo.UseAdoNetReminderService(o => { o.Invariant = "Npgsql"; o.ConnectionString = options.OrleansStorageConn; });
                        break;
                    case "redis":
                        silo.UseRedisClustering(o => o.ConfigurationOptions = ConfigurationOptions.Parse(options.OrleansStorageConn!));
                        silo.AddRedisGrainStorage("AutoOrgStore", o => o.ConfigurationOptions = ConfigurationOptions.Parse(options.OrleansStorageConn!));
                        silo.UseRedisReminderService(o => o.ConfigurationOptions = ConfigurationOptions.Parse(options.OrleansStorageConn!));
                        break;
                    case "azure":
                        silo.UseAzureStorageClustering(o => { o.TableName = "AutoOrgOrleansMembership"; o.TableServiceClient = CreateTableClient(); });
                        silo.AddAzureTableGrainStorage("AutoOrgStore", o => { o.TableName = "AutoOrgOrleansGrainState"; o.TableServiceClient = CreateTableClient(); });
                        silo.UseAzureTableReminderService(o => { o.TableName = "AutoOrgOrleansReminders"; o.TableServiceClient = CreateTableClient(); });
                        break;
                }
            }
        });

        var app = builder.Build();
        security.ConfigureMiddleware(app, options);

        var orleansGrains = app.Services.GetRequiredService<IGrainFactory>();
        IngressInbox? inbox = null;
        if (inboxBinding is not null)
        {
            inbox = new IngressInbox(engine, app.Services.GetRequiredService<OrleansInboxStore>(), inboxBinding, scope: bundle.Spec.Name, podId: options.PodIp);
            disposables.Add(new ActionDisposable(() => inbox.DisposeAsync().AsTask().GetAwaiter().GetResult()));
            // Grain calls need a running silo: refresh stats only once the host started.
            app.Lifetime.ApplicationStarted.Register(inbox.Start);
            app.Lifetime.ApplicationStopping.Register(() => inbox.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult());
        }
        SandboxHttp.Map(app, "/v1", () => engine.Sandboxes, security.AuthorizeRead, security.AuthorizeControlPlaneMutation);
        if (options.EnableUi)
        {
            security.MapUiLogin(app);
            MissionHost.Map(app, "appliance", "orleans", options.PodIp,
                ["ring", "health", "keyedState", "roleTasks", "memories",
                    .. engine.Sandboxes is not null ? new[] { "sandboxes" } : Array.Empty<string>(),
                    .. inbox is null ? Array.Empty<string>() : ["inbox"],
                    .. KubernetesScale.MapIfConfigured(app, security)],
                security.AuthorizeRead, security.HasAdminApiKey ? "/ui/login" : null,
                authorizeMutation: security.AuthorizeControlPlaneMutation);
            IResult OpenMission(HttpContext ctx)
            {
                if (security.AuthorizeRead(ctx)) return Results.Redirect("/mission");
                if (security.HasAdminApiKey && ctx.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
                    return Results.Redirect("/ui/login");
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            }
            app.MapGet("/ui", OpenMission);
            app.MapGet("/", OpenMission);
        }
        var actorDecls = bundle.Spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        engine.ForwardStatelessActors = true;
        engine.ClusterActorForwarder = async (actorName, key, env, _, _) =>
        {
            if (!actorDecls.TryGetValue(actorName, out var actorDecl))
                return false;
            var dto = new OrleansEnvelopeDto
            {
                EnvelopeId = env.EnvelopeId,
                CorrelationId = env.CorrelationId,
                Sender = env.Sender,
                Target = env.Target,
                MsgType = env.MsgType,
                PayloadJson = env.Payload.ToDictionary(
                    k => k.Key,
                    k => JsonSerializer.Serialize(k.Value is IEnumerable<string> set ? set.ToArray() : k.Value),
                    StringComparer.Ordinal)
            };
            try
            {
                await OrleansOrgRouter.DeliverAsync(orleansGrains, actorDecl, key, dto).ConfigureAwait(false);
            }
            catch (OrgAclDeniedException ex)
            {
                throw new OrgSecurityViolationException(ex.Message);
            }
            return true;
        };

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
            podName = options.PodName,
            ingress = ServerJsonHelpers.IngressHealth(engine.IngressAdmission, inbox),
            // Orleans actor outboxes live inside per-grain storage rather than the facade engine's ActorStore.
            delivery = new { pendingBatches = (long?)null, oldestPendingAgeSec = (double?)null, waiters = engine.DeliveryWaiters }
        }));

        app.MapGet("/ring", async (HttpContext ctx, IGrainFactory grains) =>
        {
            if (!security.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            var mgmt = grains.GetGrain<IManagementGrain>(0);
            var hosts = await mgmt.GetDetailedHosts(onlyActive: true);
            var peers = hosts.Where(h => h.Status == SiloStatus.Active)
                .Select(h => h.SiloAddress.Endpoint.Address.ToString())
                .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            return Results.Json(new { cluster = "orleans", self = options.PodIp, podName = options.PodName, peers });
        });

        async Task<IResult> HandleOrleansIngressAsync(string target, string msgType, HttpContext ctx, IGrainFactory grains)
        {
            var (parsed, parseResult) = await FilesHttp.TryReadIngressAsync(
                ctx, bundle.Spec, msgType, engine.Files, engine.FileScope, security, ctx.RequestAborted);
            if (parseResult is not null) return parseResult;
            var rawBody = parsed!.RawEnvelopeJson;
            var obj = parsed.EnvelopeObject;
            var uploadedFileIds = parsed.UploadedFileIds;

            var corrId = obj["correlationId"]?.GetValue<string>()
                ?? ctx.Request.Headers["X-Correlation-Id"].FirstOrDefault()
                ?? $"corr_{Guid.NewGuid():N}"[..16];
            var sender = obj["sender"]?.GetValue<string>()
                ?? ctx.Request.Headers["X-Sender"].FirstOrDefault()
                ?? "External";
            var envId = obj["envelopeId"]?.GetValue<string>()
                ?? ctx.Request.Headers["X-Idempotency-Key"].FirstOrDefault()
                ?? ctx.Request.Headers["Idempotency-Key"].FirstOrDefault()
                ?? security.KeylessIngressEnvelopeId(ctx, rawBody, bundle.Spec.Name);
            if (!security.VerifyIngress(ctx, rawBody, sender, envId, out var ingErr))
            {
                await FilesHttp.CleanupAsync(engine.Files, engine.FileScope, uploadedFileIds);
                return Results.Json(new { ok = false, error = ingErr }, statusCode: 401);
            }
            if (!ServerSecurityPolicy.ValidateExternalIngressEnvelope(bundle.Spec, sender, msgType, out var spoofErr))
            {
                await FilesHttp.CleanupAsync(engine.Files, engine.FileScope, uploadedFileIds);
                return Results.Json(new { ok = false, error = spoofErr }, statusCode: 403);
            }
            if (!ExternalIngressGuard.ValidateTarget(bundle.Spec, target, out var targetErr))
            {
                await FilesHttp.CleanupAsync(engine.Files, engine.FileScope, uploadedFileIds);
                return Results.Json(new { ok = false, error = targetErr }, statusCode: 404);
            }

            var payload = parsed.Payload;

            if (inbox is not null)
            {
                var explicitId = obj["envelopeId"] is not null
                    || !string.IsNullOrEmpty(ctx.Request.Headers["X-Idempotency-Key"].FirstOrDefault())
                    || !string.IsNullOrEmpty(ctx.Request.Headers["Idempotency-Key"].FirstOrDefault());
                return await InboxHttp.SubmitAsync(ctx, inbox, new OrgEnvelope(envId, corrId, sender, target, msgType, payload),
                    rawBody, explicitId, security.HasIngressSecret ? "hmac" : "none", options.PodIp);
            }

            var actor = bundle.Spec.Actors.FirstOrDefault(a => a.Name == target);

            // Grain mailboxes are not observable, so Orleans applies only max_inflight (not max_waiters_per_key).
            IDisposable admission;
            try { admission = engine.IngressAdmission.Admit(); }
            catch (IngressBackpressureException ex) { return ServerJsonHelpers.Backpressure(ctx, ex, corrId); }
            using var admitted = admission;

            try
            {
                if (actor is not null)
                {
                    var key = OrgStepKernel.ResolveEntityKey(actor, payload);

                    var dto = new OrleansEnvelopeDto
                    {
                        EnvelopeId = envId,
                        CorrelationId = corrId,
                        Sender = sender,
                        Target = target,
                        MsgType = msgType,
                        PayloadJson = payload.ToDictionary(k => k.Key, k => JsonSerializer.Serialize(k.Value), StringComparer.Ordinal)
                    };
                    var outcome = await OrleansOrgRouter.DeliverAsync(grains, actor, key, dto);
                    return Results.Json(new { ok = true, outcome, correlationId = corrId, envelopeId = envId, ingressPod = options.PodIp });
                }

                var priorOutputCount = engine.GetExternalOutputs(corrId).Count;
                await engine.SubmitExternalAsync(corrId, sender, target, msgType, payload, envId, ctx.RequestAborted);
                var outs = engine.GetExternalOutputs(corrId).Skip(priorOutputCount).ToList();
                return Results.Json(new
                {
                    ok = true,
                    outcome = "Dispatched",
                    correlationId = corrId,
                    envelopeId = envId,
                    ingressPod = options.PodIp,
                    externalOutputs = outs.Select(o => new { o.Sender, o.MsgType, o.Payload })
                });
            }
            catch (OrgSecurityViolationException ex)
            {
                return Results.Json(new { ok = false, error = ex.Message, correlationId = corrId }, statusCode: 422);
            }
            // A payload its declared types can't hold (e.g. an Int beyond int32) is the client's error.
            catch (OrgValueTypeException ex)
            {
                return Results.Json(new { ok = false, code = "invalid_payload", error = ex.Message, correlationId = corrId }, statusCode: 400);
            }
            catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
            {
                app.Logger.LogWarning(ex, "Transient store error on Orleans ingress for correlationId={CorrelationId} envelopeId={EnvelopeId} target={Target} msgType={MsgType}",
                    corrId, envId, target, msgType);
                return StoreErrorHttp.UnavailableResult(ctx, retryAfter, corrId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ctx.RequestAborted.IsCancellationRequested)
            {
                app.Logger.LogError(ex, "Unhandled Orleans ingress error for correlationId={CorrelationId} envelopeId={EnvelopeId} target={Target} msgType={MsgType}",
                    corrId, envId, target, msgType);
                return Results.Json(new
                {
                    ok = false,
                    code = "internal_error",
                    error = "Internal server error.",
                    correlationId = corrId,
                    envelopeId = envId,
                    ingressPod = options.PodIp
                }, statusCode: 500);
            }
        }

        app.MapPost("/v1/ingress/{target}/{msgType}", HandleOrleansIngressAsync);
        app.MapPost("/ingress/{target}/{msgType}", HandleOrleansIngressAsync);
        FilesHttp.MapEndpoints(app, engine.Files, engine.FileScope, security);
        if (inbox is not null)
            InboxHttp.MapEndpoints(app, inbox, security);

        app.MapGet("/v1/state/{actor}/{key}", async (string actor, string key, HttpContext ctx, IGrainFactory grains) =>
        {
            if (!security.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            var actorDecl = bundle.Spec.Actors.FirstOrDefault(a => a.Name == actor);
            if (actorDecl is null) return Results.NotFound(new { error = $"Unknown actor '{actor}'." });
            if (actorDecl.IsStateless) return Results.NotFound(new { error = $"Actor '{actor}' is stateless and holds no persisted state." });
            var grain = OrleansOrgRouter.GetStatefulActor(grains, actorDecl, key);
            var rec = await grain.InspectStateAsync();
            if (!rec.Initialized) return Results.NotFound(new { error = $"No state for {actor}::{key}." });
            var fields = rec.FieldsJson.ToDictionary(kv => kv.Key, kv => ServerJsonHelpers.DeserializeScalar(kv.Value), StringComparer.Ordinal);
            static object OutboxView(PendingOutboxItemDto item) => new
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
                item.LastError
            };
            return Results.Json(new
            {
                actor,
                key,
                fields,
                processedCount = rec.ProcessedEnvelopeIds.Count,
                pendingOutbox = rec.PendingOutbox.Select(OutboxView),
                deadOutbox = rec.DeadOutbox.Select(OutboxView)
            });
        });

        app.MapGet("/v1/memories/{storeName}", (string storeName, HttpContext ctx) =>
        {
            if (!security.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            if (!bundle.Spec.Memories.Any(m => m.Name == storeName)) return Results.NotFound(new { error = $"Unknown memory '{storeName}'." });
            return Results.Json(OrgFabricEngine.MemorySnapshot(memory, storeName));
        });

        app.MapPost("/v1/memories/{storeName}/curate", async (string storeName, HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var rawBody = await reader.ReadToEndAsync(ctx.RequestAborted);
            if (!security.VerifyRawWrite(ctx, rawBody))
                return Results.Json(new { ok = false, error = "Invalid or missing X-AutoOrg-Signature." }, statusCode: 401);
            if (!bundle.Spec.Memories.Any(m => m.Name == storeName))
                return Results.NotFound(new { error = $"Unknown memory store '{storeName}'." });
            if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var obj, out var parseErr))
                return Results.Json(new { ok = false, error = parseErr }, statusCode: 400);

            var action = obj!["action"]?.GetValue<string>() ?? "promote";
            if (MemoryCuration.Apply(memory, storeName, "ServerCurator", obj, action, out var count) is { } error)
                return error;
            return Results.Json(new { ok = true, storeName, action, promoted = count });
        });

        var roleTaskGateway = app.Services.GetRequiredService<OrleansRoleTaskGateway>();
        McpGateway.Create(config.McpServerBinding, () => bundle.Spec, inbox, security, options.PodIp,
            async (correlationId, rootEnvelopeId, roleTasksCt) => (await roleTaskGateway.Inbox.ListAsync(roleTasksCt).ConfigureAwait(false))
                .Where(r => r.CorrelationId == correlationId && r.RootEnvelopeId == rootEnvelopeId)
                .Select(r => new McpPendingRoleTask(r.RoleName, r.TaskName, r.RequestedAt, r.ExpiresAt))
                .ToList(), app.Logger)?.Map(app);
        roleTaskGateway.Inbox.OnTimeout = ev =>
        {
            _ = engine.RecordRoleTaskSlaTimeoutAsync(
                ev.ExpiredTask.CorrelationId,
                ev.ExpiredTask.ActorName,
                ev.ExpiredTask.ActorKey,
                ev.ExpiredTask.RoleName,
                ev.ExpiredTask.TaskName,
                ev.ExpiredTask.BoundHash,
                ev.EscalatedTask?.RoleName,
                $"rtto_{ev.ExpiredTask.TaskId}");
            _ = roleTaskGateway.NotifyActorTimeoutAsync(ev);
        };
        var orleansSlaStopping = app.Lifetime.ApplicationStopping;
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            _ = Task.Run(async () =>
            {
                while (!orleansSlaStopping.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), orleansSlaStopping).ConfigureAwait(false);
                        await roleTaskGateway.Inbox.SweepExpiredAsync(ct: orleansSlaStopping).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { break; }
                    catch { /* retry next tick */ }
                }
            });
        });

        app.MapGet("/v1/role-tasks/pending", async (HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!security.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            try
            {
                var parked = await roleTaskGateway.Inbox.ListAsync(reqCt).ConfigureAwait(false);
                return Results.Json(new
                {
                    mode = "deferred",
                    interactive = false,
                    pending = parked.Select(r => new
                    {
                        r.TaskId, r.CorrelationId, r.ActorName, r.ActorKey, r.RoleName, r.TaskName, r.BoundHash, r.ContextArgs, r.Schema, r.ActorStateSnapshot, r.RequestedAt, r.ExpiresAt, r.Resolving
                    })
                });
            }
            catch (Exception ex) when (OrleansRoleTaskHttpErrors.IsTransientOrleansFailure(ex))
            {
                return OrleansRoleTaskHttpErrors.ServiceUnavailable(ctx, forRespond: false, ex);
            }
        });

        app.MapPost("/v1/role-tasks/{taskId}/respond", async (string taskId, HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var rawBody = await reader.ReadToEndAsync(ctx.RequestAborted);
            if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var obj, out var parseErr))
                return Results.Json(new { resolved = false, error = parseErr }, statusCode: 400);

            string principal = obj!["principal"]?.GetValue<string>() is { Length: > 0 } p ? p : "operator@local";
            string? reason = obj["reason"]?.GetValue<string>();
            string sig = obj["signatureHex"]?.GetValue<string>() ?? "";
            var rawResponse = RoleTaskResponseBinding.ReadResponseObject(obj);
            var expiresAtUnix = RoleTaskResponseBinding.ExpiresAt(obj);
            if (roleTaskVerifier is null)
            {
                var denied = security.UnsignedRoleTaskFailure(ctx);
                if (denied is not null)
                    return denied;
            }
            try
            {
                return await roleTaskGateway.Inbox.RespondAsync(
                    bundle.Spec, roleTaskGateway.SubmitResponseAsync, taskId, rawResponse, principal, reason, sig, expiresAtUnix, roleTaskVerifier, security, ctx,
                    options.PodIp, ctx.RequestAborted);
            }
            catch (Exception ex) when (OrleansRoleTaskHttpErrors.IsTransientOrleansFailure(ex))
            {
                return OrleansRoleTaskHttpErrors.ServiceUnavailable(ctx, forRespond: true, ex);
            }
        });

        app.MapGet("/openapi.json", (HttpContext ctx) =>
            !security.AuthorizeRead(ctx)
                ? Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401)
                : Results.Content(
                    ServerOpenApi.BuildApplianceJson(bundle.Spec, bundle, options, isOrleans: true, inboxEnabled: inbox is not null),
                    "application/json; charset=utf-8"));

        app.MapGet("/docs", (HttpContext ctx) =>
            !security.AuthorizeRead(ctx)
                ? Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401)
                : Results.Content(
                    ServerOpenApi.BuildDocsHtml($"aorg-server (Orleans) — {bundle.Spec.Name}", "/openapi.json"),
                    "text/html; charset=utf-8"));

        var built = new BuiltApplianceServer { App = app, Engine = engine, RoleTaskBroker = roleTaskBroker, Inbox = inbox };
        foreach (var d in disposables) built.TrackDisposable(d);
        return built;
    }

    internal static void ValidateJudgeBindings(OrgSpec spec, OrgRuntimeConfig config)
    {
        foreach (var judge in spec.Judges)
        {
            if (!config.TryResolveDecisionTier(judge.DecisionTier, out var tier)
                || string.IsNullOrWhiteSpace(tier.Deployment))
            {
                throw new OrgConfigurationException(
                    $"Judge '{judge.Name}' requires decision tier '{judge.DecisionTier}', " +
                    $"but no [judges.decision_tiers.\"{judge.DecisionTier}\"] binding is configured.");
            }
        }
    }

    private static bool HasRoleTaskAssignments(OrgSpec spec)
    {
        static bool Any(IEnumerable<ActorStmt> body) => body.Any(stmt => stmt switch
        {
            AssignRoleTaskStmt => true,
            IfStmt branch => Any(branch.ThenBranch) || Any(branch.ElseBranch),
            _ => false
        });
        return spec.Actors.Any(a => a.Handlers.Any(h => Any(h.Body)));
    }

    private static bool FixedTimeStringEquals(string? a, string b)
    {
        if (string.IsNullOrEmpty(a)) return false;
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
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

internal sealed class ActionDisposable(Action onDispose) : IDisposable
{
    private int _disposed;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            onDispose();
    }
}

internal sealed class MockExternFallbackDispatcher(
    IOrgExternDispatcher? inner,
    IReadOnlySet<string> boundExternNames,
    IOrgSpecSource specSource) : IOrgExternDispatcher
{
    private readonly ContractSatisfyingMockExternDispatcher _mock = new(specSource);

    public async Task<object?> InvokeAsync(string externName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
    {
        if (inner is not null && boundExternNames.Contains(externName))
            return await inner.InvokeAsync(externName, ctx, args, ct).ConfigureAwait(false);
        return await _mock.InvokeAsync(externName, ctx, args, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Spec source for server mock externs. Once attached to the engine, it always reports the engine's
/// active spec, so appliance reloads and in-place upgrades are reflected on the next mock call.
/// </summary>
internal sealed class EngineActiveSpecSource(OrgSpec initial) : IOrgSpecSource
{
    private OrgFabricEngine? _engine;

    public void Attach(OrgFabricEngine engine) => Volatile.Write(ref _engine, engine);

    public OrgSpec CurrentSpec
    {
        get
        {
            var engine = Volatile.Read(ref _engine);
            return engine is null ? initial : engine.ActiveBundle.Spec;
        }
    }
}

internal sealed class DeclarativeOrleansEffectHost(
    OrgBundle bundle,
    IGrainFactory grains,
    IReadOnlyList<IOrgToolAdapter> tools,
    IOrgExternDispatcher? externs,
    ScopedMemoryBroker memory,
    string? egressUrl = null,
    string? egressSecret = null,
    HttpClient? egressHttp = null,
    OrleansRoleTaskGateway? roleTasks = null,
    OrgFabricEngine? agentEngine = null,
    Func<ExternalOutputEvent, CancellationToken, Task>? outputLog = null) : IOrleansEffectHost
{
    private readonly Dictionary<string, IOrgToolAdapter> _tools = tools.ToDictionary(t => t.ToolName, StringComparer.Ordinal);
    private readonly Dictionary<string, ActorDecl> _actors = bundle.Spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
    private readonly Dictionary<string, AgentDecl> _agents = bundle.Spec.Agents.ToDictionary(a => a.Name, StringComparer.Ordinal);

    private async Task<object?> InvokeToolAsync(IOrgToolAdapter tool, string op, OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args, CancellationToken ct)
    {
        if (agentEngine is not null)
            return (await agentEngine.InvokeBudgetedToolAsync(tool, op, ctx, args, ct).ConfigureAwait(false)).Result;
        if (bundle.Spec.Budgets.Count > 0)
            throw new OrgConfigurationException("The Orleans effect host needs a budget tracker for priced tools.");
        return await tool.InvokeAsync(op, ctx, args, ct).ConfigureAwait(false);
    }

    public async Task<object?> ExecutePreCommitAsync(string correlationId, string actorName, PreCommitEffect effect, CancellationToken ct = default)
    {
        switch (effect)
        {
            case InvokePreCommitToolEffect te:
                if (!_tools.TryGetValue(te.ToolName, out var tool))
                    throw new OrgConfigurationException($"No declarative tool binding configured for '{te.ToolName}'.");
                return await InvokeToolAsync(tool, te.OpName, new OrgCallContext(correlationId, actorName), te.NamedArgs, ct).ConfigureAwait(false);

            case InvokeExternFnEffect ee:
                if (externs is null)
                    throw new OrgConfigurationException($"No [externs.{ee.ExternDecl.Name}] binding configured.");
                return await externs.InvokeAsync(ee.ExternDecl.Name, new OrgCallContext(correlationId, actorName), ee.NamedArgs, ct).ConfigureAwait(false);

            case EvalJudgeEffect je:
                if (agentEngine is null)
                    throw new OrgConfigurationException($"No judge engine is configured for judge '{je.JudgeName}' in Orleans appliance host.");
                return await agentEngine.EvaluateJudgeAsync(correlationId, actorName, je, ct).ConfigureAwait(false);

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
                    throw new OrgConfigurationException($"No declarative tool binding configured for '{item.TargetOrTool}'.");
                var args = OrgValueTypes.CoerceToolArgs(bundle.Spec, item.TargetOrTool, item.OpOrMsgType,
                    item.ArgsJson.ToDictionary(kv => kv.Key, kv => ServerJsonHelpers.DeserializeScalar(kv.Value), StringComparer.Ordinal));
                await InvokeToolAsync(tool, item.OpOrMsgType,
                    new OrgCallContext(correlationId, actorName, item.IdempotencyKey), args, ct).ConfigureAwait(false);
                break;

            case "escalate":
                if (agentEngine is null)
                    throw new OrgConfigurationException($"No engine configured to record escalation to '{item.TargetOrTool}'.");
                agentEngine.RecordActorEscalation(correlationId, actorName, entityKey, item.TargetOrTool, item.OpOrMsgType);
                break;

            case "append_memory":
                memory.AppendDirect(actorName, _actors[actorName].MemoryGroups, item.TargetOrTool, item.OpOrMsgType);
                break;

            case "curate_memory":
                memory.CurateDirect(actorName, _actors[actorName].MemoryGroups, item.TargetOrTool, item.OpOrMsgType);
                break;

            case "emit":
                if (_actors.TryGetValue(item.TargetOrTool, out var targetActor))
                {
                    var targetKey = targetActor.KeyBy is not null && item.ArgsJson.TryGetValue(targetActor.KeyBy.Name, out var kj)
                        ? OrgStepKernel.ResolveEntityKeyFromValue(targetActor, ServerJsonHelpers.DeserializeScalar(kj))
                        : OrgStepKernel.SingletonKey;
                    var nextDto = new OrleansEnvelopeDto
                    {
                        EnvelopeId = string.IsNullOrWhiteSpace(item.IdempotencyKey) ? $"em_{Guid.NewGuid():N}"[..16] : item.IdempotencyKey,
                        CorrelationId = correlationId,
                        Sender = actorName,
                        Target = item.TargetOrTool,
                        MsgType = item.OpOrMsgType,
                        PayloadJson = new Dictionary<string, string>(item.ArgsJson, StringComparer.Ordinal),
                        InboxRootEnvelopeId = item.InboxRootEnvelopeId
                    };
                    await OrleansOrgRouter.DeliverAsync(grains, targetActor, targetKey, nextDto).ConfigureAwait(false);
                    return;
                }
                if (_agents.ContainsKey(item.TargetOrTool) && agentEngine is not null)
                {
                    var payloadMap = item.ArgsJson.ToDictionary(kv => kv.Key, kv => ServerJsonHelpers.DeserializeScalar(kv.Value), StringComparer.Ordinal);
                    var envId = string.IsNullOrWhiteSpace(item.IdempotencyKey) ? $"em_{Guid.NewGuid():N}"[..16] : item.IdempotencyKey;
                    await agentEngine.DispatchInternalOutboxEmitAsync(
                        correlationId, actorName, item.TargetOrTool, item.OpOrMsgType, payloadMap, envId, item.InboxRootEnvelopeId, ct).ConfigureAwait(false);
                    return;
                }
                if (string.Equals(item.TargetOrTool, "External", StringComparison.Ordinal))
                {
                    var payloadMap = OrleansWire.DecodePayload(bundle.Spec, item.OpOrMsgType, item.ArgsJson);
                    var ev = new ExternalOutputEvent(
                        DateTimeOffset.UtcNow,
                        string.IsNullOrWhiteSpace(item.IdempotencyKey) ? $"em_{Guid.NewGuid():N}"[..16] : item.IdempotencyKey,
                        correlationId,
                        actorName,
                        item.OpOrMsgType,
                        payloadMap,
                        item.InboxRootEnvelopeId);
                    // The durable inbox output log (idempotent by the emit's envelope id), then the signed egress webhook.
                    if (outputLog is not null)
                        await outputLog(ev, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(egressUrl) && egressHttp is not null)
                        await WebhookEgressDispatcher.PostAsync(egressHttp, egressUrl, egressSecret, ev, maxRetries: 3, ct).ConfigureAwait(false);
                    return;
                }
                OrgTelemetry.DeliveryDroppedUnknownTarget.Add(1,
                    new KeyValuePair<string, object?>("org.name", bundle.Spec.Name),
                    new KeyValuePair<string, object?>("org.sender", actorName),
                    new KeyValuePair<string, object?>("org.target", item.TargetOrTool),
                    new KeyValuePair<string, object?>("org.msg_type", item.OpOrMsgType));
                agentEngine?.RecordEmitTargetRemoved(correlationId, actorName, item.TargetOrTool, item.OpOrMsgType, recordMetric: false);
                throw new UnknownEmitTargetException(item.TargetOrTool, actorName, item.OpOrMsgType, correlationId);

            case "assign_role_task":
                if (roleTasks is null)
                    throw new OrgConfigurationException($"No role task inbox is configured for '{item.TargetOrTool}' on {actorName}[{entityKey}].");
                var pipeIdx = item.OpOrMsgType.IndexOf('|');
                var taskName = pipeIdx >= 0 ? item.OpOrMsgType[..pipeIdx] : item.OpOrMsgType;
                var boundHash = pipeIdx >= 0 ? item.OpOrMsgType[(pipeIdx + 1)..] : "";
                var rtDecl = bundle.Spec.RoleTaskDecls.FirstOrDefault(t => t.Name == taskName);
                var rtSchema = rtDecl is null ? null : RoleTaskCodec.BuildSchema(bundle.Spec, rtDecl);
                await roleTasks.ParkAsync(new RoleTaskRequest(
                    correlationId,
                    actorName,
                    item.TargetOrTool,
                    taskName,
                    boundHash,
                    item.ArgsJson.ToDictionary(kv => kv.Key, kv => ServerJsonHelpers.DeserializeScalar(kv.Value), StringComparer.Ordinal),
                    rtSchema,
                    entityKey,
                    _actors.TryGetValue(actorName, out var gated) ? gated.KeyBy?.Name : null,
                    string.IsNullOrWhiteSpace(item.IdempotencyKey) ? null : item.IdempotencyKey,
                    RootEnvelopeId: item.InboxRootEnvelopeId), ct).ConfigureAwait(false);
                break;

            default:
                throw new NotSupportedException($"Unsupported Orleans outbox kind '{item.Kind}'.");
        }
    }

    public Task RecordSlaEscalationAsync(string correlationId, string actorName, string entityKey, string roleName, string outcome, CancellationToken ct = default)
        => roleTasks is null ? Task.CompletedTask : roleTasks.HandleReminderTimeoutAsync(correlationId, actorName, entityKey, roleName, null, ct);
}

internal static class ServerJsonHelpers
{
    public static bool TryParseJsonObject(string rawBody, out JsonObject? obj, out string error)
    {
        obj = null;
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            error = "Request body must be a non-empty JSON object.";
            return false;
        }
        try
        {
            if (JsonNode.Parse(rawBody) is JsonObject parsed)
            {
                obj = parsed;
                error = "";
                return true;
            }
            error = "Request body must be a JSON object.";
            return false;
        }
        catch (JsonException ex)
        {
            error = $"Invalid JSON body: {ex.Message}";
            return false;
        }
    }

    /// <summary>Shape-only decode of an ingress payload; the engine restores declared field types on delivery.</summary>
    public static Dictionary<string, object?> ConvertPayload(JsonObject? obj)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (obj is null) return d;
        foreach (var (k, v) in obj)
            d[k] = ConvertJsonNode(v);
        return d;
    }

    private static object? ConvertJsonNode(JsonNode? node) => node switch
    {
        null => null,
        JsonObject jo => ConvertPayload(jo),
        JsonArray ja => ja.Select(ConvertJsonNode).ToList(),
        JsonValue jv => OrgValueTypes.FromJson(jv.GetValue<JsonElement>()),
        _ => OrgValueTypes.FromJson(JsonSerializer.SerializeToElement(node))
    };

    public static object? DeserializeScalar(string json) => OrgValueTypes.FromJson(json, null);

    public static object IngressHealth(IngressAdmissionController admission, IngressInbox? inbox = null) => new
    {
        inflight = admission.Inflight,
        maxInflight = admission.MaxInflight,
        maxWaitersPerKey = admission.MaxWaitersPerKey,
        inbox = InboxHttp.Health(inbox)
    };

    public static object DeliveryHealth(OrgFabricEngine engine)
    {
        var stats = engine.CachedOutboxStats;
        return new
        {
            pendingBatches = stats.PendingBatches,
            oldestPendingAgeSec = Math.Round(stats.OldestPendingAgeSeconds, 3),
            waiters = engine.DeliveryWaiters
        };
    }

    /// <summary>`429` + `Retry-After` for a request shed by `[ingress]` admission control.</summary>
    public static IResult Backpressure(HttpContext ctx, IngressBackpressureException ex, string? correlationId, string? orgId = null)
    {
        ctx.Response.Headers.RetryAfter = ex.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var body = new Dictionary<string, object?> { ["ok"] = false, ["code"] = ex.Code, ["error"] = ex.Message };
        if (orgId is not null) body["orgId"] = orgId;
        if (correlationId is not null) body["correlationId"] = correlationId;
        return Results.Json(body, statusCode: StatusCodes.Status429TooManyRequests);
    }
}
