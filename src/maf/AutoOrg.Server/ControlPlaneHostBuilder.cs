using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Visualizer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AutoOrg.Server;

/// <summary>
/// Phase 4B Multi-Org Control-Plane / API Mode host (`aorg-server --mode api`).
/// Implements the TLC-verified protocol in `specs/tla/MultiOrgControlPlane.tla`:
///   - Authoritative org registry (in memory, JSON directory or a shared storage plugin)
///   - Periodic 5s background registry reconciliation + per-turn version fencing (<see cref="OrgMounts"/>)
///   - Strict `{orgId}::` namespacing across actor state, advisory locks, and Rendezvous routing
///   - Control-plane REST API (`/v1/orgs/*`), data-plane REST API (`/v1/orgs/{orgId}/ingress/*`),
///     cross-org Role Task Inbox, and multi-org Visualizer dashboard (`/ui`).
/// </summary>
public static class ControlPlaneHostBuilder
{
    public static async Task<BuiltApplianceServer> BuildAsync(AutoOrgServerOptions options, CancellationToken ct = default)
    {
        if (options.Port < 1 || options.Port > 65535)
            throw new ArgumentOutOfRangeException(nameof(options.Port), $"Invalid port {options.Port}. Expected 1..65535.");
        if (options.AdminPort is { } ap && (ap < 1 || ap > 65535))
            throw new ArgumentOutOfRangeException(nameof(options.AdminPort), $"Invalid admin port {ap}. Expected 1..65535.");

        var clusterMode = options.ClusterMode.ToLowerInvariant();
        if (clusterMode is not ("none" or "rendezvous"))
            throw new ArgumentException($"API mode supports --cluster none|rendezvous (got '{options.ClusterMode}').");

        // Optional base server bindings (for [server] admin_api_key, oidc_*, jwt_*, ingress_hmac_secret, [actors])
        var desktop = options.Desktop;
        OrgBindingsConfig? baseBindings = desktop is not null
            ? desktop.HostBindings
            : !string.IsNullOrWhiteSpace(options.BindingsPath)
                ? OrgBindingsLoader.LoadFile(options.BindingsPath)
                : null;
        string? baseBindingsDir = desktop is not null
            ? desktop.DataDirectory
            : !string.IsNullOrWhiteSpace(options.BindingsPath)
            ? Path.GetDirectoryName(Path.GetFullPath(options.BindingsPath))
            : Directory.GetCurrentDirectory();
        if (options.InputFailures.Count > 0)
            throw new OrgBindingsValidationException("--input-failure is appliance-only. Mounted organizations retry failed inputs independently.");
        if (baseBindings?.McpServer is not null)
            throw new NotSupportedException("[mcp_server] is not supported in --mode api yet; run the org as an appliance (`--mode appliance`) to expose MCP tools.");
        if (baseBindings is { Events.Count: > 0 })
            throw new NotSupportedException("[events.*] belongs in the bindings of one organization, not in the server's.");
        // [ingress] is host-level: the inbox settings come from the server bindings only (deployed bindings are rejected).
        var ingressBinding = options.ApplyIngressOverrides(baseBindings?.Ingress);

        var serverSecurity = new ServerSecurityPolicy(baseBindings?.Server);
        serverSecurity.UseListenerBind(options.BindHost);
        ServerSecurityPolicy.RequireClusterSecret(clusterMode == "rendezvous", options.ClusterSecret, options.BindHost, "/internal/orgs/*/deliver");

        var registry = CreateRegistry(options, baseBindings);
        Console.WriteLine($"[aorg-server] org registry: {registry.BackendDescription}");

        var builder = WebApplication.CreateBuilder();
        ServerSecurityPolicy.ConfigureBuilder(builder, options, baseBindings?.Server);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(5));
        var hosted = desktop?.Hosted;
        if (hosted is not null) HostedMcp.AddTo(builder.Services, hosted);
        var background = ServerBackgroundServices.AddTo(builder.Services);
        var app = builder.Build();
        serverSecurity.ConfigureMiddleware(app, options);
        var gate = desktop is null ? null : new OwnerGate(desktop, registry, app);
        gate?.UseMiddleware();
        OrgLifecycleHttp.UseErrorHandling(app);

        var stream = options.EnableUi ? new MissionStream(app, serverSecurity.AuthorizeRead, options.SseHeartbeatInterval,
            hosted is null ? null : ctx => OwnerGate.CallerOf(ctx).Owner.Owns) : null;
        // Set only while a peer's forwarded hop runs; everything else enters the cluster on this pod.
        var currentIngressPod = new AsyncLocal<string>();
        // Owner-side pool for batches handed off by `/internal/orgs/{orgId}/deliver` (receiver-commit forwards).
        var ownerCascade = new SemaphoreSlim(ingressBinding.CascadeConcurrency);
        var router = clusterMode == "rendezvous" ? ClusterHttp.CreateRouter(options, baseBindings?.Server) : null;
        var mounts = new OrgMounts(app, options, registry, baseBindings, baseBindingsDir, ingressBinding, router, currentIngressPod, stream);

        if (hosted is not null)
        {
            hosted.History.OnElsewhere = (orgId, ev) => stream?.Publish(orgId, "flight", new { correlationId = ev.CorrelationId, data = ev }, ev.CorrelationId);
            hosted.History.Start(app.Lifetime.ApplicationStopping);
        }

        // A single unavailable store must not prevent other organizations from mounting.
        foreach (var rec in await registry.ListAsync(ct).ConfigureAwait(false))
            await mounts.ReconcileAsync(rec.OrgId, ct).ConfigureAwait(false);

        // Fast path: Postgres LISTEN/NOTIFY (or in-memory listener)
        await registry.StartChangeListenerAsync((orgId, _) => mounts.ReconcileAsync(orgId, app.Lifetime.ApplicationStopping),
            app.Lifetime.ApplicationStopping).ConfigureAwait(false);
        AddBackgroundWork(background, app, mounts, registry, router, hosted);

        var routes = new OrgRoutes(app, serverSecurity, OrgRoutes.PerOrg, async ctx => await mounts.FindAsync(ctx));
        HealthHttp.MapControlPlane(app, options, mounts, registry, baseBindings?.Ingress);
        HealthHttp.MapRing(app, serverSecurity, options, options.ClusterMode, HealthHttp.PeersOf(router, options.PodIp), mode: "api");
        new OrgLifecycleHttp(app, serverSecurity, options, registry, mounts, baseBindings, baseBindingsDir, gate).MapEndpoints();
        gate?.MapEndpoints(async (orgId, token) => await mounts.EnsureOrgUpToDateAsync(orgId, token) is { } m
            ? new DesktopOrg(m.Record, m.Engine, m.RoleTasks.Deferred, m.Inbox)
            : null);
        VerifyHttp.MapEndpoint(app, serverSecurity);
        IngressHttp.MapEndpoint(app, IngressHttp.OrgRoute, options.PodIp, ctx => FindForIngressAsync(ctx, mounts));
        FilesHttp.MapEndpoints(routes);
        if (mounts.InboxEnabled) InboxHttp.MapEndpoints(routes);
        OutboxHttp.MapEndpoints(routes);
        StateHttp.MapEndpoints(routes);
        MemoryHttp.MapEndpoints(routes, allowSession: false);
        TelemetryHttp.MapEndpoints(routes);
        RoleTaskHttp.MapAll(app, serverSecurity, () => mounts.All);
        RoleTaskHttp.MapEndpoints(routes, options.PodIp);
        DocsHttp.MapControlPlane(app, serverSecurity, options, registry);
        DocsHttp.MapOrg(routes, OrgRoutes.PerOrg, options);
        SandboxHttp.MapPerOrg(
            app,
            async (orgId, reqCt) => OrgIdValidator.IsValid(orgId) ? (await mounts.EnsureOrgUpToDateAsync(orgId, reqCt).ConfigureAwait(false))?.Engine.Sandboxes : null,
            serverSecurity.AuthorizeRead,
            serverSecurity.AuthorizeControlPlaneMutation);
        if (router is not null)
            ClusterHttp.MapEndpoint(app, ClusterHttp.OrgRoute, options, ownerCascade, currentIngressPod, ctx => FindForDeliveryAsync(ctx, mounts));
        if (options.EnableUi)
        {
            serverSecurity.MapUiLogin(app);
            MissionHost.MapWithPlugins(app, "control", clusterMode, hosted is null ? options.PodIp : null,
                hosted is not null ? ["orgs", "topology", "roleTasks", "state", "stateKeys", "flights", "correlations", "telemetry", "memories", "stream"] :
                ["orgs", "topology", "ring", "health", "lifecycle", "verify", "roleTasks", "state", "stateKeys", "flights", "correlations", "telemetry", "memories", "stream", "sandboxes",
                    .. mounts.InboxEnabled ? new[] { "inbox" } : Array.Empty<string>(),
                    .. KubernetesScale.MapIfConfigured(app, serverSecurity)], serverSecurity.AuthorizeRead,
                    serverSecurity.HasAdminApiKey ? "/ui/login" : null,
                pluginReport: ctx => hosted is null && options.Desktop is null && options.Plugins is { } pluginRegistry && serverSecurity.AuthorizeAdminWrite(ctx)
                    ? PluginDiagnostics.Snapshot(pluginRegistry) : null,
                authorizeMutation: serverSecurity.AuthorizeControlPlaneMutation);
            ControlPlaneUi.MapEndpoints(app, serverSecurity, mounts);
        }
        if (hosted is not null) HostedMcp.Map(app);

        var built = new BuiltApplianceServer
        {
            App = app,
            Engine = null,
            RoleTaskBroker = new InteractiveRoleTaskBroker { InteractiveMode = false },
            Router = router,
            Background = background
        };
        if (options.RegistryStoreOverride is null) built.TrackDisposable(registry);
        built.TrackDisposable(ownerCascade);
        built.TrackDisposable(mounts);
        return built;
    }

    internal static IOrgRegistryStore CreateRegistry(AutoOrgServerOptions options, OrgBindingsConfig? baseBindings)
    {
        if (options.RegistryStoreOverride is { } custom) return custom;
        if (options.RegistryProvider is not null || options.RegistryConnection is not null)
        {
            if (string.IsNullOrWhiteSpace(options.RegistryProvider) || string.IsNullOrWhiteSpace(options.RegistryConnection)
                || !string.IsNullOrWhiteSpace(options.RegistryPostgresConn) || !string.IsNullOrWhiteSpace(options.RegistryDir))
                throw new ArgumentException("Use --registry-provider and --registry-connection together, without a second registry.");
            return OpenShared(options.RegistryProvider, options.RegistryConnection);
        }
        if (!string.IsNullOrWhiteSpace(options.RegistryPostgresConn))
            return OpenShared(StorageSelection.Default, options.RegistryPostgresConn);
        if (!string.IsNullOrWhiteSpace(options.RegistryDir)) return new JsonDirOrgRegistryStore(options.RegistryDir);
        var storage = StorageSelection.ForActors(baseBindings?.Actors, options.Plugins);
        var features = storage.Features();
        if (features.SharedRegistry)
            return StorageSelection.RequireShared(storage!.Registry(baseBindings!.Actors!.Options));
        if (features.DistributedTurns)
            throw new InvalidOperationException($"Storage '{storage!.Name}' has distributed turns but no shared registry. Configure the registry explicitly.");
        return new InMemoryOrgRegistryStore();

        ISharedOrgRegistryStore OpenShared(string provider, string connection)
        {
            var selected = ServerPlugins.Storage(provider, options.Plugins);
            if (!selected.Features().SharedRegistry)
                throw new InvalidOperationException($"Storage '{provider}' does not provide a shared registry.");
            return StorageSelection.RequireShared(selected.Registry(connection));
        }
    }

    private static void AddBackgroundWork(ServerBackgroundServices background, WebApplication app, OrgMounts mounts, IOrgRegistryStore registry,
        OrgClusterRouter? router, HostedServer? hosted)
    {
        // Reliable path: periodic reconciliation, plus the recovery of whatever a stopped process left behind.
        background.Add(new RegistryReconciliationService(registry, () => mounts.OrgIds, mounts.ReconcileAsync, mounts.PurgePendingAsync, app.Lifetime, app.Logger));
        background.Add(new OutboxRecoveryService(
            () => mounts.All.Select(m => new OutboxRecoveryTarget(m.OrgId, m.Engine,
                Always: m.Engine.ActorStore.IsDistributed || router is not null || m.Inbox is not null,
                Owner: hosted?.OwnerOf(m.OrgId).Key)),
            app.Lifetime, app.Logger));
        background.Add(new RoleTaskResponseRecoveryService(
            () => mounts.All.Where(m => m.RoleTasks.Deferred is not null).Select(m => (m.OrgId, m.RoleTasks.Deferred!, m.Engine)), app.Lifetime, app.Logger));
        background.Add(new RoleTaskSlaService(
            () => mounts.All.Where(m => m.RoleTasks.Deferred is not null).Select(m => (m.OrgId, m.RoleTasks.Deferred!)), app.Lifetime, app.Logger));
    }

    private static async ValueTask<(IngressHost? Host, IResult? Error)> FindForIngressAsync(HttpContext ctx, OrgMounts mounts)
    {
        var (org, refusal) = await mounts.FindAsync(ctx);
        if (org is null) return (null, refusal!.ToResult());
        // `accept_while_paused = true` buffers a paused org's requests in its inbox (202); otherwise 503.
        var bufferWhilePaused = !org.IsActive && org.Inbox is { Options.AcceptWhilePaused: true };
        if (!org.IsActive && !bufferWhilePaused) return (null, Paused(org));
        return (new IngressHost
        {
            Engine = org.Engine,
            Security = org.Security,
            Inbox = org.Inbox,
            DeliverAsync = IngressHttp.ToEngine(org.Engine),
            AnswerAtOnce = bufferWhilePaused,
            Org = new IngressOrg(org.OrgId, () => org.Generation)
        }, null);
    }

    private static async ValueTask<(ServedOrg? Org, IResult? Error)> FindForDeliveryAsync(HttpContext ctx, OrgMounts mounts)
    {
        var (org, refusal) = await mounts.FindAsync(ctx);
        if (org is null) return (null, refusal!.ToResult());
        string? proofScope = ctx.Request.Query["proofScope"];
        if (proofScope != (org.Record.RequiresFreshState ? org.Incarnation : null))
            return (null, GuardedRoutes.Refused(StatusCodes.Status409Conflict, "Internal delivery belongs to a different deployment."));
        return org.IsActive ? (org, null) : (null, Paused(org));
    }

    private static IResult Paused(MountedOrg org)
        => GuardedRoutes.Refused(StatusCodes.Status503ServiceUnavailable, $"Org '{org.OrgId}' is currently {org.Status}.");
}
