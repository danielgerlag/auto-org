using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Telemetry.Otlp;
using AutoOrg.Verify;
using AutoOrg.Visualizer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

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
    internal ServerBackgroundServices? Background { get; init; }
    internal IHostApplicationLifetime? SiloLifetime { get; init; }
    internal MessagingService? Consumer { get; set; }
    internal MessagingHost? Messaging { get; set; }

    private readonly List<IDisposable> _disposables = [];
    internal void TrackDisposable(IDisposable d) => _disposables.Add(d);

    internal async Task<int> RunUntilShutdownAsync()
    {
        try
        {
            await App.StartAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Consumer?.Failed == true)
        {
            // Kestrel may still be binding after other hosted services, including the silo, started.
            await App.StopAsync().ConfigureAwait(false);
            return 1;
        }
        await App.WaitForShutdownAsync().ConfigureAwait(false);
        return Consumer?.Failed == true ? 1 : 0;
    }

    internal PluginLifetime? Plugins { get; set; }

    public async ValueTask DisposeAsync()
    {
        await using var plugins = Plugins;
        // A grain can flush its outbox until the silo stops. Keep every delivery subscriber attached.
        if (SiloLifetime is { ApplicationStarted.IsCancellationRequested: true, ApplicationStopped.IsCancellationRequested: false })
            await App.StopAsync().ConfigureAwait(false);
        // The host may not have been stopped, and background work must not outlive what it works on.
        using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            if (Background is not null) await Background.StopAsync(limit.Token);
        foreach (var d in _disposables)
        {
            try { d.Dispose(); } catch { }
        }
        try
        {
            if (Engine is not null)
                await Engine.DisposeAsync();
        }
        finally
        {
            // Keep the application logger available until the last provider finishes flushing.
            try { if (Messaging is not null) await Messaging.DisposeAsync(); }
            finally { await App.DisposeAsync(); }
        }
    }
}

public static class ApplianceHostBuilder
{
    public static async Task<BuiltApplianceServer> BuildAsync(AutoOrgServerOptions options, CancellationToken ct = default)
    {
        var lifetime = new PluginLifetime();
        try
        {
            var server = await BuildCoreAsync(options, lifetime, ct).ConfigureAwait(false);
            server.Plugins = lifetime;
            return server;
        }
        catch (Exception startup)
        {
            try { await lifetime.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(startup, cleanup); }
            throw;
        }
    }

    private static async Task<BuiltApplianceServer> BuildCoreAsync(AutoOrgServerOptions options, PluginLifetime lifetime, CancellationToken ct)
    {
        if (string.Equals(options.ClusterMode, "orleans", StringComparison.OrdinalIgnoreCase))
            _ = options.EffectiveOrleansProvider;
        if (string.Equals(options.Mode, "api", StringComparison.OrdinalIgnoreCase))
        {
            var providers = options.Desktop?.Plugins ?? ServerPlugins.Load(options.PluginDirectory);
            options.ConfigurePlugins?.Invoke(providers);
            // HostedHost owns the lifetime of the account store and its dependencies.
            if (options.Desktop?.Hosted?.PluginsStarted != true)
                await lifetime.StartAsync(providers, ct).ConfigureAwait(false);
            foreach (var auth in providers.Models.OfType<ISandboxCredentialProvider>()) auth.RegisterSandboxAuthentication();
            options = options with { Plugins = providers };
            return await ControlPlaneHostBuilder.BuildAsync(options, ct).ConfigureAwait(false);
        }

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

        var plugins = ServerPlugins.Load(options.PluginDirectory, config, orleansStorage: options.ClusterMode.Equals("orleans", StringComparison.OrdinalIgnoreCase) ? options.EffectiveOrleansProvider : null);
        options.ConfigurePlugins?.Invoke(plugins);
        options = options with { Plugins = plugins };
        await lifetime.StartAsync(plugins, ct).ConfigureAwait(false);
        foreach (var auth in plugins.Models.OfType<ISandboxCredentialProvider>()) auth.RegisterSandboxAuthentication();
        config = config with { Plugins = plugins, IngressBinding = options.ApplyIngressOverrides(config.IngressBinding) };

        var clusterMode = options.ClusterMode.ToLowerInvariant();
        if (clusterMode is not ("none" or "rendezvous" or "orleans"))
            throw new ArgumentException($"Unsupported --cluster '{options.ClusterMode}'. Expected 'none', 'rendezvous', or 'orleans'.");
        if (clusterMode != "none" && bundle.Spec.Verifications.Any(v => v.ConservationClaims.Count > 0))
            throw new NotSupportedException("Standalone clusters cannot scope conservation state and deliveries to a deployment. Use --cluster none or API mode with shared PostgreSQL.");

        var serverCfg = config.ServerBinding;
        var roleTaskMode = (options.RoleTaskModeOverride
            ?? serverCfg?.RoleTaskMode
            ?? "deferred").ToLowerInvariant();
        if (clusterMode == "orleans")
            OrleansActorSettings.ValidateDeployment(bundle.Spec, config, options.Watch, roleTaskMode);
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
                : InboxStoreFactory.IsEnabled(config.IngressBinding, config.ActorBinding, warn: null, plugins: config.Plugins);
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

        foreach (var input in options.InputFailures.Keys)
            if (config.Messaging?.Inputs.ContainsKey(input) != true)
                throw new OrgBindingsValidationException($"Unknown messaging input '{input}' in --input-failure.");
        var factories = plugins.Messaging;
        MessagingHost? messaging = null;
        if (config.Messaging is { } bindings)
        {
            if (clusterMode == "orleans" ? options.EffectiveOrleansProvider == "memory"
                : config.ActorBinding is null || config.ActorBinding.Backend.Equals("in_memory", StringComparison.OrdinalIgnoreCase))
                throw new OrgBindingsValidationException("Messaging requires persistent actor storage.");
            if (bindings.Inputs.Count > 0 && !(clusterMode == "orleans"
                ? config.IngressBinding!.InboxEnabled : InboxStoreFactory.IsEnabled(config.IngressBinding, config.ActorBinding, warn: null, plugins: config.Plugins)))
                throw new OrgBindingsValidationException("Messaging inputs require a durable ingress inbox.");
            messaging = await MessagingHost.OpenAsync(bundle.Spec, bindings, factories).ConfigureAwait(false);
            messaging.FailurePolicies = options.InputFailures;
        }
        BuiltApplianceServer? server = null;
        try
        {
            server = clusterMode == "orleans"
                ? BuildOrleansAppliance(builder, options, bundle, config, security, tools, externs, roleTaskBroker, roleTaskMode, roleTaskVerifier, disposables, messaging)
                : await BuildFabricApplianceAsync(
                    builder, options, bundle, rawSource, verifyReport, config, security, tools, externs,
                    roleTaskBroker, webhookBroker, deferredInbox, roleTaskHandler, roleTaskVerifier, clusterMode == "rendezvous", disposables, messaging, ct).ConfigureAwait(false);
            server.Messaging = messaging;
            if (messaging is not null)
            {
                var logger = server.App.Logger;
                messaging.Warning += message => logger.LogWarning("{MessagingWarning}", message);
                messaging.ApplicationStopping = server.App.Lifetime.ApplicationStopping;
                if (messaging.Bindings.Inputs.Count > 0)
                {
                    server.Consumer = new MessagingService(messaging, server.Inbox!, server.App.Lifetime, logger);
                    server.Background!.Add(server.Consumer);
                }
            }
            if (clusterMode != "orleans" && server.Engine is not null)
                mockSpecSource.Attach(server.Engine);
            if (server.Engine is not null)
                await FileStoreStartup.CheckAsync(server.Engine.Files, server.App.Logger, ct).ConfigureAwait(false);
            return server;
        }
        catch
        {
            if (server is not null) await server.DisposeAsync().ConfigureAwait(false);
            else if (messaging is not null) await messaging.DisposeAsync().ConfigureAwait(false);
            throw;
        }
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

    internal static async Task<(OrgBundle Bundle, string RawSource, VerificationReport? Report)> CompileAndVerifySpecAsync(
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
        MessagingHost? messaging,
        CancellationToken ct)
    {
        var background = ServerBackgroundServices.AddTo(builder.Services);
        var app = builder.Build();
        security.ConfigureMiddleware(app, options);
        var ingressBinding = config.IngressBinding ?? IngressBindingEntry.Default;
        var inboxEnabled = InboxStoreFactory.IsEnabled(ingressBinding, config.ActorBinding, warn: null, plugins: config.Plugins);
        var engine = new OrgFabricEngine(messaging, bundle, options.EffectiveProofPolicy, config, tools, roleTaskHandler, externs,
            proofTrust: options.BuildProofTrust());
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
            var inboxStore = InboxStoreFactory.Create(config.ActorBinding, config.BaseDirectory, timeProvider: null, plugins: config.Plugins);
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

        ServerSecurityPolicy.RequireClusterSecret(rendezvousEnabled, options.ClusterSecret, options.BindHost, ClusterHttp.Route);

        OrgClusterRouter? router = null;
        // Set only while a peer's forwarded hop runs; everything else enters the cluster on this pod.
        var currentIngressPod = new AsyncLocal<string>();
        if (rendezvousEnabled)
        {
            router = ClusterHttp.CreateRouter(options, config.ServerBinding);
            engine.ClusterActorForwarder = async (hop, forwardCt) =>
            {
                string? outcome = null;
                var (forwarded, executedOn) = await router.RouteOrForwardAsync(
                    hop.ActorName, hop.Key, hop.Envelope, currentIngressPod.Value ?? options.PodIp, forwardCt,
                    receiverCommitOnly: hop.ReceiverCommitOnly, ingressRoot: hop.IngressRoot, onOutcome: reported => outcome = reported,
                    awaitCascade: hop.AwaitCascade, inboxRoot: hop.InboxRoot, inboxRootEnvelopeId: hop.InboxRootEnvelopeId,
                    hopCount: hop.HopCount).ConfigureAwait(false);
                return forwarded ? new ActorForwardResult(outcome, executedOn) : null;
            };
        }

        // Recover pending outboxes AFTER wiring egress webhooks and cluster forwarding so recovered batches deliver cleanly!
        await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero, ct).ConfigureAwait(false);

        if (inbox is not null)
        {
            inbox.Start();
            app.Lifetime.ApplicationStopping.Register(() => inbox.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult());
        }

        // The reaper finishes batches whose deliverer crashed; the inbox relies on it after every handoff.
        bool recoverOutboxes = engine.ActorStore.IsDistributed || rendezvousEnabled || inbox is not null;
        background.Add(new OutboxRecoveryService(
            () => [new OutboxRecoveryTarget(bundle.Spec.Name, engine, recoverOutboxes)], app.Lifetime, app.Logger));

        if (deferredInbox is not null)
        {
            background.Add(new RoleTaskResponseRecoveryService(() => [(bundle.Spec.Name, deferredInbox, engine)], app.Lifetime, app.Logger));
            background.Add(new RoleTaskSlaService(() => [(bundle.Spec.Name, deferredInbox)], app.Lifetime, app.Logger));
        }

        // Hot reload for dev `--spec ... --watch`
        var reloader = new SpecReloader(options.SpecPath, engine, rawSource, deferredInbox, webhookBroker);
        disposables.Add(reloader);
        if (options.Watch && !string.IsNullOrWhiteSpace(options.SpecPath))
            background.Add(new SpecWatchService(options.SpecPath, reloader.TryReloadAsync, app.Lifetime));

        var org = new ServedOrg
        {
            Engine = engine,
            Security = security,
            Inbox = inbox,
            RoleTasks = new RoleTaskChannels { Interactive = roleTaskBroker, Deferred = deferredInbox, Webhook = webhookBroker, Verifier = roleTaskVerifier }
        };
        var routes = MapOrgEndpoints(app, options, config, org, security, IngressHttp.ToEngine(engine));
        HealthHttp.MapOrg(app, options, options.ClusterMode, org, messaging: messaging);
        HealthHttp.MapRing(app, security, options, options.ClusterMode, HealthHttp.PeersOf(router, options.PodIp));
        OutboxHttp.MapEndpoints(routes);
        StateHttp.MapEndpoints(routes);
        TelemetryHttp.MapEndpoints(routes);
        RoleTaskHttp.MapEndpoints(routes, options.PodIp);
        DocsHttp.MapOrg(routes, "", options);
        if (rendezvousEnabled)
            ClusterHttp.MapEndpoint(app, ClusterHttp.Route, options, ownerCascade, currentIngressPod, _ => new((org, null)));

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
                GetRawAorgSource: () => reloader.LatestSource,
                AuthorizeWrite: (ctx, _) => security.AuthorizeAdminWrite(ctx),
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
            app.MapPage(security, "/", () => Results.Redirect("/ui"));
        }

        var built = new BuiltApplianceServer
        {
            App = app,
            Engine = engine,
            RoleTaskBroker = roleTaskBroker,
            Router = router,
            TryReloadSpecAsync = reloader.TryReloadAsync,
            Inbox = inbox,
            Background = background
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
        List<IDisposable> disposables,
        MessagingHost? messaging)
    {
        var proofTrust = options.BuildProofTrust();
        var actorSettings = new OrleansActorSettings(bundle, config, options.EffectiveProofPolicy, proofTrust);
        // Grains own the durable outbox. This engine only hosts agents and dispatches grain effects.
        var engine = new OrgFabricEngine(
            bundle,
            options.EffectiveProofPolicy,
            config with { Messaging = null },
            tools,
            roleTaskBroker,
            externs,
            actorStateStore: new InMemoryActorStateStore(),
            reminderStore: new InMemoryReminderStore(),
            proofTrust: proofTrust);
        if (messaging is not null) engine.DeliverExternalOutput += messaging.DeliverAsync;
        var memory = engine.Memory;
        var egressUrl = config.ServerBinding?.EgressWebhookUrl;
        var egressSecret = config.ServerBinding?.EgressHmacSecret;

        builder.Services.AddOrgActorGrains(actorSettings);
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
            new DeclarativeOrleansEffectHost(engine, sp.GetRequiredService<IGrainFactory>(), sp.GetRequiredService<OrleansRoleTaskGateway>()));

        OrleansSilo.AddTo(builder, options, bundle.Spec.Name, config.ServerBinding, config.Plugins);

        var background = ServerBackgroundServices.AddTo(builder.Services);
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
        if (!string.IsNullOrWhiteSpace(egressUrl))
            disposables.Add(new WebhookEgressDispatcher(engine, egressUrl, egressSecret));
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
            foreach (var page in new[] { "/", "/ui" })
                app.MapPage(security, page, () => Results.Redirect("/mission"));
        }
        var actorDecls = bundle.Spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        engine.ForwardStatelessActors = true;
        engine.ClusterActorForwarder = DeclarativeOrleansEffectHost.ForwardTo(orleansGrains, bundle.Spec);

        // Grain mailboxes are not observable, so Orleans applies only max_inflight (not max_waiters_per_key).
        var deliverToAgent = IngressHttp.ToEngine(engine, limitKeyWaiters: false);
        async Task<IngressDelivery> DeliverIngressAsync(OrgEnvelope env, CancellationToken deliverCt)
        {
            if (!actorDecls.TryGetValue(env.Target, out var actor))
                return await deliverToAgent(env, deliverCt) with { Outcome = "Dispatched" };
            var dto = new OrleansEnvelopeDto
            {
                EnvelopeId = env.EnvelopeId,
                CorrelationId = env.CorrelationId,
                Sender = env.Sender,
                Target = env.Target,
                MsgType = env.MsgType,
                PayloadJson = env.Payload.ToDictionary(k => k.Key, k => JsonSerializer.Serialize(k.Value), StringComparer.Ordinal)
            };
            try
            {
                // No outputs: the grain flushes its outbox on its own turn, possibly after this reply and on another silo.
                return new IngressDelivery(await OrleansOrgRouter.DeliverAsync(orleansGrains, actor, OrgStepKernel.ResolveEntityKey(actor, env.Payload), dto));
            }
            catch (OrgAclDeniedException ex)
            {
                throw new OrgSecurityViolationException(ex.Message);
            }
        }

        var roleTaskGateway = app.Services.GetRequiredService<OrleansRoleTaskGateway>();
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
        background.Add(new RoleTaskSlaService(() => [(bundle.Spec.Name, roleTaskGateway.Inbox)], app.Lifetime, app.Logger));

        var org = new ServedOrg
        {
            Engine = engine,
            Security = security,
            Inbox = inbox,
            RoleTasks = new RoleTaskChannels { Interactive = roleTaskBroker, Deferred = roleTaskGateway.Inbox, Verifier = roleTaskVerifier, Grains = roleTaskGateway }
        };
        var routes = MapOrgEndpoints(app, options, config, org, security, DeliverIngressAsync);
        HealthHttp.MapOrg(app, options, "orleans", org, hasOutboxStats: false, messaging: messaging);
        HealthHttp.MapRing(app, security, options, "orleans", _ => OrleansSilo.PeersAsync(orleansGrains));
        StateHttp.MapGrainEndpoints(routes, orleansGrains, actorSettings);
        RoleTaskHttp.MapEndpoints(routes, options.PodIp, withCallback: false);
        DocsHttp.MapOrg(routes, "", options, isOrleans: true);

        var built = new BuiltApplianceServer
        {
            App = app, Engine = engine, RoleTaskBroker = roleTaskBroker, Inbox = inbox, Background = background,
            SiloLifetime = app.Lifetime
        };
        foreach (var d in disposables) built.TrackDisposable(d);
        return built;
    }

    /// <summary>What a single org offers alike on both engines.</summary>
    private static OrgRoutes MapOrgEndpoints(
        WebApplication app, AutoOrgServerOptions options, OrgRuntimeConfig config, ServedOrg org, ServerSecurityPolicy security, IngressDeliver deliver)
    {
        var routes = OrgRoutes.ForOne(app, security, org);
        var ingress = new IngressHost { Engine = org.Engine, Security = security, Inbox = org.Inbox, DeliverAsync = deliver };
        foreach (var route in new[] { IngressHttp.Route, IngressHttp.AliasRoute })
            IngressHttp.MapEndpoint(app, route, options.PodIp, _ => new((ingress, null)));
        FilesHttp.MapEndpoints(routes);
        if (org.Inbox is not null) InboxHttp.MapEndpoints(routes);
        MemoryHttp.MapEndpoints(routes, allowSession: true);
        SandboxHttp.Map(app, OrgRoutes.SingleOrg, () => org.Engine.Sandboxes, security.AuthorizeRead, security.AuthorizeControlPlaneMutation);
        McpGateway.Create(config.McpServerBinding, () => org.Spec, org.Inbox, security, options.PodIp, org.RoleTasks.WaitingForAsync, app.Logger)?.Map(app);
        return routes;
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

/// <summary>
/// Runs grain effects through <paramref name="engine"/>'s dispatcher, so an effect does and records the same on every host. This
/// class adds only what Orleans does differently: receivers are grains, and every role task is parked in the durable inbox.
/// </summary>
internal sealed class DeclarativeOrleansEffectHost(
    OrgFabricEngine engine,
    IGrainFactory grains,
    OrleansRoleTaskGateway? roleTasks = null,
    Func<ExternalOutputEvent, CancellationToken, Task>? outputLog = null) : IOrleansEffectHost
{
    private readonly OrgBundle _bundle = engine.ActiveBundle;
    private readonly Dictionary<string, ActorDecl> _actors = engine.ActiveBundle.Spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
    private readonly Dictionary<string, AgentDecl> _agents = engine.ActiveBundle.Spec.Agents.ToDictionary(a => a.Name, StringComparer.Ordinal);

    private string? CallerKey(string actorName, string entityKey)
        => _actors.TryGetValue(actorName, out var actor) && actor.KeyBy is not null ? entityKey : null;

    public Task<object?> ExecutePreCommitAsync(string correlationId, string actorName, string entityKey, PreCommitEffect effect, CancellationToken ct = default)
        => engine.ExecutePreCommitEffectAsync(correlationId, actorName, CallerKey(actorName, entityKey), effect, ct);

    public void OnTurnStarted(OrgEnvelope envelope, string actorName) => engine.RecordActorTurnStarted(envelope, actorName);

    public void OnTurnDecided(OrleansTurn turn)
    {
        engine.RecordActorDecision(
            turn.Envelope, turn.ActorName, turn.EntityKey, turn.LawSha256, turn.StateBefore, turn.EffectResults, turn.RebasedStates, turn.Outcome);
        var actor = _actors[turn.ActorName];
        if (actor.IsStateless)
            engine.RecordActorTurn(turn.Envelope, actor, turn.EntityKey, turn.Outcome, turn.Elapsed);
    }

    public Task OnTurnExecutedAsync(OrgEnvelope envelope, string actorName, string entityKey, StepOutcome outcome, TimeSpan elapsed, CancellationToken ct = default)
    {
        var actor = _actors[actorName];
        if (!actor.IsStateless)
            engine.RecordActorTurn(envelope, actor, entityKey, outcome, elapsed);
        return Task.CompletedTask;
    }

    /// <summary>Sends the engine's actor deliveries (an agent's emits, or a message submitted to it) to the actors' grains.</summary>
    public static Func<ActorForwardRequest, CancellationToken, Task<ActorForwardResult?>> ForwardTo(IGrainFactory grains, OrgSpec spec)
    {
        var actors = spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        return async (hop, _) =>
        {
            if (!actors.TryGetValue(hop.ActorName, out var actor)) return null;
            var env = hop.Envelope;
            try
            {
                await OrleansOrgRouter.DeliverAsync(grains, actor, hop.Key, new OrleansEnvelopeDto
                {
                    EnvelopeId = env.EnvelopeId,
                    CorrelationId = env.CorrelationId,
                    Sender = env.Sender,
                    Target = env.Target,
                    MsgType = env.MsgType,
                    PayloadJson = env.Payload.ToDictionary(
                        k => k.Key,
                        k => JsonSerializer.Serialize(k.Value is IEnumerable<string> set ? set.ToArray() : k.Value),
                        StringComparer.Ordinal),
                    InboxRootEnvelopeId = env.RootEnvelopeId,
                    HopCount = hop.HopCount,
                    FirstFailedAtUtc = hop.FirstFailedAtUtc
                }).ConfigureAwait(false);
            }
            catch (OrgAclDeniedException ex)
            {
                throw new OrgSecurityViolationException(ex.Message);
            }
            return new ActorForwardResult();
        };
    }

    public Task DispatchOutboxItemAsync(string correlationId, string actorName, string entityKey, PendingOutboxItemDto item, CancellationToken ct = default)
    {
        var actor = _actors[actorName];
        return engine.Outbox.DispatchAsync(actor, entityKey, ToBatch(correlationId, actor, item), new ItemHost(this, item), ct: ct);
    }

    public DeliveryFailureKind KindOf(Exception error) => OrgFabricEngine.KindOfDeliveryFailure(error);

    public void OnOutboxEvent(string actorName, string entityKey, PendingOutboxItemDto item, string eventKind, string detail, string? errorType)
    {
        var correlationId = string.IsNullOrEmpty(item.CorrelationId) ? entityKey : item.CorrelationId;
        engine.RecordOutboxEvent(correlationId, actorName, entityKey, eventKind, detail);
        // The agent's turn threw this failure instead of escalating it, so that the message could be retried. Now nothing will.
        if (eventKind == "OUTBOX_BATCH_DEAD" && item.Kind == "emit" && errorType is not null)
            engine.RecordUndeliveredAgentMessage(correlationId, item.TargetOrTool, errorType);
    }

    /// <summary>An outbox item doesn't store its actor's groups, and an engine upgrade may have changed them.</summary>
    private IReadOnlyList<string> ActiveMemoryGroups(string actorName)
        => engine.ActiveBundle.Spec.Actors.FirstOrDefault(a => a.Name == actorName)?.MemoryGroups ?? [];

    /// <summary>A grain stores each effect as its own outbox item, so an item is a batch of one.</summary>
    private ActorDeliveryBatch ToBatch(string correlationId, ActorDecl actor, PendingOutboxItemDto item)
    {
        var id = string.IsNullOrWhiteSpace(item.IdempotencyKey) ? $"em_{Guid.NewGuid():N}"[..16] : item.IdempotencyKey;
        OrgEnvelope Envelope(string sender, string target, string msgType, Dictionary<string, object?> payload)
            => new(id, correlationId, sender, target, msgType, payload, item.InboxRootEnvelopeId);

        var args = Decode(item.ArgsJson);
        OrgEnvelope? envelope = null;
        OutboxEffect effect;
        switch (item.Kind)
        {
            case "irreversible_tool":
                effect = new InvokeIrreversibleToolOutbox(item.IdempotencyKey, item.TargetOrTool, item.OpOrMsgType, args);
                break;
            case "append_memory":
                effect = new AppendMemoryOutbox(item.TargetOrTool, item.OpOrMsgType);
                break;
            case "curate_memory":
                effect = new CurateMemoryOutbox(item.TargetOrTool, item.OpOrMsgType);
                break;
            case "escalate":
                effect = new EscalateOutbox(item.TargetOrTool, item.OpOrMsgType);
                break;
            case "emit":
                effect = new EmitMessageOutbox(item.TargetOrTool, item.OpOrMsgType, args);
                envelope = Envelope(actor.Name, item.TargetOrTool, item.OpOrMsgType, args);
                break;
            case "assign_role_task":
                var separator = item.OpOrMsgType.IndexOf('|');
                var taskName = separator >= 0 ? item.OpOrMsgType[..separator] : item.OpOrMsgType;
                var boundHash = separator >= 0 ? item.OpOrMsgType[(separator + 1)..] : "";
                effect = new RoleTaskOutbox(item.TargetOrTool, taskName, args, boundHash);
                envelope = Envelope(item.TargetOrTool, actor.Name, taskName, []);
                break;
            default:
                throw new NotSupportedException($"Unsupported Orleans outbox kind '{item.Kind}'.");
        }
        return new ActorDeliveryBatch(
            item.ItemId.ToString("N"), item.TurnEnvelopeId ?? "", correlationId, DateTimeOffset.UtcNow, _bundle.LawSha256, ActiveMemoryGroups(actor.Name),
            Decode(item.ActorStateJson ?? []), [new ActorDeliveryEffect(id, effect, envelope)], [], HopCount: item.HopCount);
    }

    private static Dictionary<string, object?> Decode(Dictionary<string, string> fieldsJson)
        => fieldsJson.ToDictionary(kv => kv.Key, kv => ServerJsonHelpers.DeserializeScalar(kv.Value), StringComparer.Ordinal);

    /// <summary>Sends one item's envelopes to grains, this silo's agents or the outside world, and parks its role task.</summary>
    private sealed class ItemHost(DeclarativeOrleansEffectHost owner, PendingOutboxItemDto item) : IOutboxHost
    {
        public Task SendEmitAsync(OrgEnvelope envelope, int hopCount, CancellationToken ct)
            => owner.SendEmitAsync(envelope, item, hopCount, ct);

        public Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest request, CancellationToken ct) => owner.ParkRoleTaskAsync(request, ct);
    }

    private async Task SendEmitAsync(OrgEnvelope envelope, PendingOutboxItemDto item, int hopCount, CancellationToken ct)
    {
        if (_actors.TryGetValue(envelope.Target, out var actor))
        {
            await OrleansOrgRouter.DeliverAsync(grains, actor, OrgStepKernel.ResolveEntityKey(actor, envelope.Payload), new OrleansEnvelopeDto
            {
                EnvelopeId = envelope.EnvelopeId,
                CorrelationId = envelope.CorrelationId,
                Sender = envelope.Sender,
                Target = envelope.Target,
                MsgType = envelope.MsgType,
                // The stored JSON goes on unchanged; the receiving grain restores the declared types.
                PayloadJson = new Dictionary<string, string>(item.ArgsJson, StringComparer.Ordinal),
                InboxRootEnvelopeId = envelope.RootEnvelopeId,
                HopCount = hopCount,
                // A stateless actor's effects are stored nowhere and get no item ID.
                FromOutbox = item.ItemId != Guid.Empty,
                IsRetry = item.IsRetry,
                FirstFailedAtUtc = item.FirstFailedAtUtc
            }).ConfigureAwait(false);
            return;
        }
        if (_agents.ContainsKey(envelope.Target))
        {
            await engine.DispatchInternalOutboxEmitAsync(
                envelope.CorrelationId, envelope.Sender, envelope.Target, envelope.MsgType, new Dictionary<string, object?>(envelope.Payload, StringComparer.Ordinal),
                envelope.EnvelopeId, envelope.RootEnvelopeId, ct, hopCount, isStored: item.ItemId != Guid.Empty, item.IsRetry, item.FirstFailedAtUtc).ConfigureAwait(false);
            return;
        }
        if (envelope.Target != "External")
        {
            engine.RecordEmitTargetRemoved(envelope.CorrelationId, envelope.Sender, envelope.Target, envelope.MsgType);
            throw new UnknownEmitTargetException(envelope.Target, envelope.Sender, envelope.MsgType, envelope.CorrelationId);
        }

        var output = new ExternalOutputEvent(
            DateTimeOffset.UtcNow, envelope.EnvelopeId, envelope.CorrelationId, envelope.Sender, envelope.MsgType,
            OrleansWire.DecodePayload(_bundle.Spec, envelope.MsgType, item.ArgsJson), envelope.RootEnvelopeId);
        if (outputLog is not null)
            await outputLog(output, ct).ConfigureAwait(false);
        await engine.DeliverOutputAsync(output, ct).ConfigureAwait(false);
    }

    private async Task<RoleTaskResponse> ParkRoleTaskAsync(RoleTaskRequest request, CancellationToken ct)
    {
        if (roleTasks is null)
            throw new OrgConfigurationException($"No role task inbox is configured for '{request.RoleName}' on {request.ActorName}[{request.ActorKey}].");
        await roleTasks.ParkAsync(request, ct).ConfigureAwait(false);
        return new RoleTaskResponse(new Dictionary<string, object?>(StringComparer.Ordinal), "") { Parked = true };
    }

    public Task RecordSlaEscalationAsync(string correlationId, string actorName, string entityKey, string roleName, string outcome, CancellationToken ct = default)
        => roleTasks is null ? Task.CompletedTask : roleTasks.HandleReminderTimeoutAsync(correlationId, actorName, entityKey, roleName, null, ct);
}

internal static class ServerJsonHelpers
{
    public static bool TryParseJsonObject(string rawBody, out JsonObject? obj, out string error, bool rejectDuplicateProperties = false)
    {
        obj = null;
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            error = "Request body must be a non-empty JSON object.";
            return false;
        }
        try
        {
            if (rejectDuplicateProperties)
            {
                using var doc = JsonDocument.Parse(rawBody, new JsonDocumentOptions { AllowDuplicateProperties = true });
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = "Request body must be a JSON object.";
                    return false;
                }
                if (DuplicateProperty(doc.RootElement, "") is { } path)
                {
                    error = $"Duplicate JSON property '{path}'.";
                    return false;
                }
            }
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

    private static string? DuplicateProperty(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                var field = path.Length == 0 ? property.Name : $"{path}.{property.Name}";
                if (!names.Add(property.Name)) return field;
                if (DuplicateProperty(property.Value, field) is { } duplicate) return duplicate;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            int i = 0;
            foreach (var item in element.EnumerateArray())
            {
                if (DuplicateProperty(item, $"{path}[{i}]") is { } duplicate) return duplicate;
                i++;
            }
        }
        return null;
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
