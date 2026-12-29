using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using AutoOrg.Visualizer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Server;

/// <summary>
/// Phase 4B Multi-Org Control-Plane / API Mode host (`aorg-server --mode api`).
/// Implements the TLC-verified protocol in `specs/tla/MultiOrgControlPlane.tla`:
///   - Authoritative org registry (`InMemory`, `JsonDir`, or `Postgres` with `LISTEN/NOTIFY`)
///   - Periodic 5s background registry reconciliation + per-turn version fencing
///   - Strict `{orgId}::` namespacing across actor state, advisory locks, and Rendezvous routing
///   - Control-plane REST API (`/v1/orgs/*`), data-plane REST API (`/v1/orgs/{orgId}/ingress/*`),
///     cross-org Role Task Inbox, and multi-org Visualizer dashboard (`/ui`).
/// </summary>
public static class ControlPlaneHostBuilder
{
    private sealed class ConservationUnavailable(
        string message = "The conservation actor store no longer matches this deployment.", Exception? inner = null)
        : Exception(message, inner);

    internal static string PostgresActorStoreId(PostgresConnectionSource source)
    {
        // Replicas can use identical connection labels for different stores (e.g. localhost).
        // The provider serializes schema initialization under its transaction-scoped DDL lock.
        PostgresPersistence.ExecuteSchemaDdl(source, """
            CREATE TABLE IF NOT EXISTS autoorg_conservation_store (
                singleton BOOLEAN PRIMARY KEY CHECK (singleton),
                store_id UUID NOT NULL
            );
            INSERT INTO autoorg_conservation_store (singleton, store_id)
            VALUES (TRUE, gen_random_uuid()) ON CONFLICT (singleton) DO NOTHING;
            """);
        using var connection = source.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT current_database(), current_schema(), store_id FROM autoorg_conservation_store WHERE singleton";
        using var row = command.ExecuteReader();
        if (!row.Read() || row.IsDBNull(1))
            throw new InvalidOperationException("Cannot resolve the PostgreSQL actor store schema.");
        return ActorStateCodec.Digest("postgres", connection.Host!, connection.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            row.GetString(0), row.GetString(1), row.GetGuid(2).ToString("N"));
    }

    private static string DirectoryStoreId(string directory, bool initialize)
    {
        var marker = Path.Combine(directory, ".autoorg-conservation-id");
        if (initialize && !File.Exists(marker))
        {
            Directory.CreateDirectory(directory);
            var temporary = $"{marker}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temporary, Guid.NewGuid().ToString("N"));
                try { File.Move(temporary, marker); }
                catch (IOException) when (File.Exists(marker)) { /* Another deployment published the ID first. */ }
            }
            finally { File.Delete(temporary); }
        }
        if (!File.Exists(marker) || !Guid.TryParseExact(File.ReadAllText(marker), "N", out var id))
            throw new ConservationUnavailable();
        return id.ToString("N");
    }

    private static string ActorDirectory(ActorStoreBindingEntry? binding, string? baseDirectory)
        => Path.GetFullPath(string.IsNullOrWhiteSpace(binding?.Path) ? "data/actors" : binding.Path,
            baseDirectory ?? Directory.GetCurrentDirectory());

    internal static string ConservationStoreId(ActorStoreBindingEntry? binding, string? bindingsToml, string? baseDirectory,
        bool initialize = false)
    {
        var backend = binding?.Backend.ToLowerInvariant() ?? "in_memory";
        if (backend == "postgres")
            return PostgresActorStoreId(PostgresConnectionSource.ForBinding(binding?.Options, "actors.postgres"));

        // Every single-writer backend caches state. Even a bindings-only remount can race a final turn.
        if (backend == "in_memory") return ActorStateCodec.Digest(backend, bindingsToml ?? "");
        if (backend == "json_dir")
        {
            var directory = ActorDirectory(binding, baseDirectory);
            return ActorStateCodec.Digest(backend, directory, DirectoryStoreId(directory, initialize), bindingsToml ?? "");
        }
        var settings = binding?.Options?.OrderBy(p => p.Key, StringComparer.Ordinal)
            .SelectMany(p => new[] { p.Key, p.Value }) ?? [];
        return ActorStateCodec.Digest([backend, binding?.Path ?? "", bindingsToml ?? "", .. settings]);
    }

    private sealed class MountedOrg : IAsyncDisposable
    {
        private string _status = "active";

        public required string OrgId { get; init; }
        /// <summary>The deployment incarnation this mount serves (<see cref="OrgDeploymentRecord.InboxScope"/>); a redeploy after delete is a new one.</summary>
        public required string Incarnation { get; init; }
        public long Generation { get; set; }
        /// <summary>The org's durable ingress inbox when `[ingress] inbox` is enabled in the server bindings.</summary>
        public IngressInbox? Inbox { get; init; }
        /// <summary>Setting a non-active status pauses the inbox dispatcher; `active` resumes it and drains the backlog.</summary>
        public string Status
        {
            get => _status;
            set
            {
                _status = value;
                if (Inbox is not null) Inbox.Dispatcher.Paused = !IsActive;
            }
        }
        public bool IsActive => string.Equals(_status, "active", StringComparison.OrdinalIgnoreCase);
        public required OrgDeploymentRecord Record { get; set; }
        public required OrgFabricEngine Engine { get; init; }
        public required OrgRuntimeConfig Config { get; init; }
        public required InteractiveRoleTaskBroker RoleTaskBroker { get; init; }
        public DeferredRoleTaskInbox? DeferredInbox { get; init; }
        public WebhookRoleTaskBroker? WebhookBroker { get; init; }
        public SignedRoleTaskVerifier? RoleTaskVerifier { get; init; }
        public required ServerSecurityPolicy OrgSecurity { get; init; }
        /// <summary>The desktop connections this mount was built with.</summary>
        public string? Connections { get; set; }
        private Action? _detachStream;
        public void AttachStream(MissionStream? stream) => _detachStream = stream?.Attach(OrgId, Engine, RoleTaskBroker);
        public void DetachStream()
        {
            _detachStream?.Invoke();
            _detachStream = null;
        }

        public List<IDisposable> Disposables { get; } = [];

        public async ValueTask DisposeAsync()
        {
            DetachStream();
            if (Inbox is not null)
            {
                try { await Inbox.DisposeAsync(); } catch { }
            }
            foreach (var d in Disposables)
            {
                try { d.Dispose(); } catch { }
            }
            await Engine.DisposeAsync();
        }
    }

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
        if (baseBindings?.McpServer is not null)
            throw new NotSupportedException("[mcp_server] is not supported in --mode api yet; run the org as an appliance (`--mode appliance`) to expose MCP tools.");
        if (baseBindings is { Events.Count: > 0 })
            throw new NotSupportedException("[events.*] belongs in the bindings of one organization, not in the server's.");
        // [ingress] is host-level: the inbox settings come from the server bindings only (deployed bindings are rejected).
        var ingressBinding = options.ApplyIngressOverrides(baseBindings?.Ingress);
        var inboxEnabled = InboxStoreFactory.IsEnabled(ingressBinding, baseBindings?.Actors);

        var serverSecurity = new ServerSecurityPolicy(baseBindings?.Server);
        serverSecurity.UseListenerBind(options.BindHost);
        var clusterSecret = !string.IsNullOrWhiteSpace(options.ClusterSecret) ? options.ClusterSecret : null;
        ServerSecurityPolicy.RequireClusterSecret(clusterMode == "rendezvous", clusterSecret, options.BindHost, "/internal/orgs/*/deliver");

        IOrgRegistryStore registry = options.RegistryStoreOverride
            ?? (!string.IsNullOrWhiteSpace(options.RegistryPostgresConn)
                ? new PostgresOrgRegistryStore(options.RegistryPostgresConn)
                : !string.IsNullOrWhiteSpace(options.RegistryDir)
                    ? new JsonDirOrgRegistryStore(options.RegistryDir)
                    : baseBindings?.Actors is { } actorsBinding
                      && string.Equals(actorsBinding.Backend, "postgres", StringComparison.OrdinalIgnoreCase)
                        // No explicit registry: share the [actors] PostgreSQL database so every replica sees one registry.
                        ? new PostgresOrgRegistryStore(PostgresConnectionSource.ForBinding(actorsBinding.Options, "org registry ([actors] postgres)"))
                        : new InMemoryOrgRegistryStore());
        Console.WriteLine($"[aorg-server] org registry: {registry.BackendDescription}");

        var builder = WebApplication.CreateBuilder();
        ServerSecurityPolicy.ConfigureBuilder(builder, options, baseBindings?.Server);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(5));
        var hosted = desktop?.Hosted;
        if (hosted is not null) HostedMcp.AddTo(builder.Services, hosted);
        var app = builder.Build();
        serverSecurity.ConfigureMiddleware(app, options);
        var gate = desktop is null ? null : new OwnerGate(desktop, registry, app);
        gate?.UseMiddleware();
        app.Use(async (ctx, next) =>
        {
            try { await next(); }
            catch (DeploymentConflictException ex)
            {
                ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                await ctx.Response.WriteAsJsonAsync(new { ok = false, error = ex.Message });
            }
            catch (ConservationUnavailable ex)
            {
                await StoreErrorHttp.UnavailableResult(ctx, 5, message: ex.Message).ExecuteAsync(ctx);
            }
        });

        var disposables = new List<IDisposable>();
        if (options.RegistryStoreOverride is null) disposables.Add(registry);

        var mounted = new ConcurrentDictionary<string, MountedOrg>(StringComparer.Ordinal);
        var stream = options.EnableUi ? new MissionStream(app, serverSecurity.AuthorizeRead, options.SseHeartbeatInterval,
            hosted is null ? null : ctx => OwnerGate.CallerOf(ctx).Owner.Owns) : null;
        var mountLocks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);
        var currentIngressPod = new AsyncLocal<string>();

        // One inbox store per distinct [actors] backend on this host, shared by every mounted org (each pinned to its
        // deployment incarnation's scope by NamespacedInboxStore). A remount keeps its queue, and one json_dir directory has one writer.
        var inboxStores = new ConcurrentDictionary<string, Lazy<IInboxStore>>(StringComparer.Ordinal);
        var sharedRegistry = registry is not (InMemoryOrgRegistryStore or JsonDirOrgRegistryStore);
        var ownerGate = new object();
        FileStream? owner = null;
        void RequireConservationOwner()
        {
            if (registry is not JsonDirOrgRegistryStore json) return;
            lock (ownerGate)
            {
                try { owner ??= json.AcquireConservationOwner(); }
                catch (IOException ex)
                {
                    throw new ConservationUnavailable("Could not acquire exclusive conservation ownership of the JSON registry.", ex);
                }
            }
        }

        IInboxStore SharedInboxStore(ActorStoreBindingEntry? b, string? baseDirectory, bool useOverride = true)
        {
            if (useOverride && options.InboxStoreOverride is { } shared) return shared;
            var settings = b?.Options?.OrderBy(p => p.Key, StringComparer.Ordinal)
                .SelectMany(p => new[] { p.Key, p.Value }) ?? [];
            var key = ActorStateCodec.Digest([b?.Backend.ToLowerInvariant() ?? "in_memory", baseDirectory ?? "", b?.Path ?? "", .. settings]);
            var store = inboxStores.GetOrAdd(key, _ => new Lazy<IInboxStore>(() =>
                // Only the hosts for AI apps have readers for the feed of outputs. The desktop's store always keeps one.
                desktop?.Hosted is not null && b is { Backend: "postgres" }
                    ? new PostgresInboxStore(PostgresConnectionSource.ForBinding(b.Options, "inbox.postgres"), orderedOutputs: true)
                    : InboxStoreFactory.Create(b, baseDirectory)));
            try { return store.Value; }
            catch
            {
                inboxStores.TryRemove(new KeyValuePair<string, Lazy<IInboxStore>>(key, store));
                throw;
            }
        }
        // Owner-side pool for batches handed off by `/internal/orgs/{orgId}/deliver` (receiver-commit forwards).
        var ownerCascade = new SemaphoreSlim(ingressBinding.CascadeConcurrency);
        disposables.Add(ownerCascade);

        OrgClusterRouter? router = null;
        if (clusterMode == "rendezvous")
        {
            router = new OrgClusterRouter(
                options.PodIp,
                $"http://{options.PodIp}:{options.EffectivePeerPort}",
                options.HeadlessDnsHost,
                options.EffectivePeerPort,
                options.StaticPeers,
                clusterSecret: clusterSecret,
                forwardTimeout: baseBindings?.Server?.ClusterForwardTimeoutSeconds is { } fwdSec ? TimeSpan.FromSeconds(fwdSec) : null);
        }

        var proofTrust = options.BuildProofTrust();

        string? DeploymentStoreId(OrgBundle bundle, ActorStoreBindingEntry? binding, string? bindingsToml,
            OrgDeploymentRecord? previous)
        {
            if (!bundle.Spec.Verifications.Any(v => v.ConservationClaims.Count > 0)) return null;
            if (!registry.SupportsConditionalDelete)
                throw new InvalidOperationException("Conservation requires a registry with conditional deletion by generation and incarnation.");
            if (!registry.SupportsAtomicConservationSave)
                throw new InvalidOperationException("Conservation requires atomic save compatibility checks on every registry write.");
            var postgres = string.Equals(binding?.Backend, "postgres", StringComparison.OrdinalIgnoreCase);
            if (previous is not null && (previous.ContractSha256 != bundle.ContractSha256 ||
                (!postgres && previous.BindingsToml != bindingsToml)))
                throw new DeploymentConflictException();
            if ((router is not null || sharedRegistry) && !postgres)
                throw new InvalidOperationException("Conservation with rendezvous or a shared registry requires a PostgreSQL actor store with distributed turn locking.");
            if (router is not null && registry is not PostgresOrgRegistryStore)
                throw new InvalidOperationException("Rendezvous conservation requires a shared PostgreSQL registry configured on every host.");
            if (sharedRegistry && inboxEnabled && InboxStoreFactory.IsEnabled(ingressBinding, binding) &&
                (options.InboxStoreOverride is not null || SharedInboxStore(binding, baseBindingsDir) is not PostgresInboxStore))
                throw new InvalidOperationException("Conservation with a shared registry requires the PostgreSQL inbox derived from the actor binding for atomic scope retirement.");
            RequireConservationOwner();
            return ConservationStoreId(binding, bindingsToml, baseBindingsDir, initialize: previous is null);
        }

        async Task<string> InboxLocatorAsync(ActorStoreBindingEntry? binding, CancellationToken token)
        {
            if (!InboxStoreFactory.IsSupported(binding)) return "none";
            if (!sharedRegistry && options.InboxStoreOverride is { } custom)
            {
                // A reserved non-org scope gives an opaque adapter a stable identity without storing credentials.
                var identity = await custom.GetScopeSecretAsync("autoorg:conservation-inbox:v1", token).ConfigureAwait(false);
                return "override:" + InboxEntryCodec.Sha256Hex(identity);
            }
            if (string.Equals(binding?.Backend, "json_dir", StringComparison.OrdinalIgnoreCase))
                return "json_dir:" + ActorDirectory(binding, baseBindingsDir);
            return "actors:" + (binding?.Backend.ToLowerInvariant() ?? "in_memory");
        }

        async Task<MountedOrg> BuildMountedOrgAsync(OrgDeploymentRecord rec, CancellationToken token)
        {
            var policy = options.EffectiveProofPolicy;
            var bundle = OrgBundle.FromManifestJson(rec.BundleJson, policy, proofTrust);
            // Read before the bindings: a connection that changes in between causes one more mount, not a stale one.
            var connections = desktop?.OwnerOf(rec.OrgId).Connections.Stamp(rec, bundle.Spec);
            var parsedBindings = desktop?.EffectiveBindings(rec, bundle.Spec) ?? baseBindings;
            if (desktop is null && !string.IsNullOrWhiteSpace(rec.BindingsToml))
            {
                parsedBindings = ParseDeployedBindings(rec.BindingsToml);
            }
            if (rec.ConservationStoreId != DeploymentStoreId(bundle, parsedBindings?.Actors, rec.BindingsToml, rec) ||
                (rec.RequiresFreshState && string.IsNullOrEmpty(rec.Incarnation)))
                throw new ConservationUnavailable();
            if (rec.ConservationInboxLocator is { } locator &&
                locator != await InboxLocatorAsync(parsedBindings?.Actors, token).ConfigureAwait(false))
                throw new ConservationUnavailable("The configured inbox does not match this conservation deployment.");

            var cfg = parsedBindings is not null
                ? ToFoundryConfig(parsedBindings, bundle.Spec, desktop?.ScopeDirectory(rec) ?? baseBindingsDir)
                : new OrgRuntimeConfig(
                    ModelTiers: new Dictionary<string, ModelTierBinding>(StringComparer.Ordinal),
                    DecisionTiers: new Dictionary<string, DecisionTierBinding>(StringComparer.Ordinal),
                    Providers: OrgRuntimeConfig.Section("foundry", ("endpoint", Environment.GetEnvironmentVariable("FOUNDRY_ENDPOINT") ?? "")),
                    BaseDirectory: baseBindingsDir);
            // [ingress] limits are host-level: every mounted org gets the server bindings' values.
            cfg = cfg with { IngressBinding = ingressBinding };

            var connected = desktop?.OwnerOf(rec.OrgId).Connections;
            var tools = (hosted is not null ? HostedBindings.Tools(cfg, hosted.Outbound, connected!.Tools.Adapter) : DeclarativeToolFactory.CreateFromBindings(cfg)).ToList();
            var externs = hosted is not null ? HostedBindings.Externs(cfg, hosted.Outbound) : CompositeExternDispatcher.CreateFromBindings(cfg, bundle.Spec, restrictWasmToBaseDir: true);
            var mockSpecSource = new EngineActiveSpecSource(bundle.Spec);
            if (rec.IsDraft || (options.MockTools && rec.ToolMode is null))
            {
                var boundTools = tools.Select(t => t.ToolName).ToHashSet(StringComparer.Ordinal);
                foreach (var decl in bundle.Spec.Tools)
                    if (!boundTools.Contains(decl.Name))
                        tools.Add(new RecordingMockToolAdapter(decl, recordCalls: false));
                if (bundle.Spec.ExternFunctions.Count > 0)
                {
                    var boundExt = cfg.ExternBindings?.Keys.ToHashSet(StringComparer.Ordinal) ?? [];
                    externs = new MockExternFallbackDispatcher(externs, boundExt, mockSpecSource);
                }
            }

            if (connected is not null)
            {
                tools = connected.LiveTools(rec, tools, cfg);
                externs = connected.LiveExterns(rec, externs);
            }

            var srvCfg = cfg.ServerBinding ?? baseBindings?.Server;
            var roleTaskMode = (options.RoleTaskModeOverride ?? srvCfg?.RoleTaskMode ?? "deferred").ToLowerInvariant();
            SignedRoleTaskVerifier? verifier = !string.IsNullOrWhiteSpace(srvCfg?.RoleTaskHmacSecret)
                ? new SignedRoleTaskVerifier(
                    bundle.Spec.Name,
                    srvCfg.RoleTaskHmacSecret,
                    srvCfg.RolePrincipals?.ToDictionary(kv => kv.Key, kv => (IEnumerable<string>)kv.Value, StringComparer.Ordinal),
                    consumedSignatures: RoleTaskSignatureLedgers.Create(cfg, rec.OrgId))
                : null;

            var broker = new InteractiveRoleTaskBroker { InteractiveMode = roleTaskMode == "interactive" };
            WebhookRoleTaskBroker? whBroker = null;
            DeferredRoleTaskInbox? deferredInbox = null;
            IRoleTaskHandler handler = roleTaskMode switch
            {
                "auto" => new AutoRespondRoleTaskHandler(bundle.Spec),
                "interactive" => broker,
                "webhook" when !string.IsNullOrWhiteSpace(srvCfg?.RoleTaskWebhookUrl) && verifier is not null =>
                    whBroker = new WebhookRoleTaskBroker(verifier, srvCfg.RoleTaskWebhookUrl, timeout: TimeSpan.FromMinutes(10), roles: bundle.Spec.Roles, spec: bundle.Spec),
                _ => deferredInbox = DeferredRoleTaskInbox.Create(cfg, desktop?.StateScope(rec) ?? rec.OrgId, hosted?.DecisionKey ?? DeferredRoleTaskInbox.IdKeyFrom(srvCfg), roles: bundle.Spec.Roles)
            };

            // The registry pins a conservation deployment to this program and actor store.
            var proofScope = desktop?.StateScope(rec) ?? (rec.RequiresFreshState ? rec.InboxScope : null);
            var baseActorStore = hosted?.Actors ?? ActorStateStoreFactory.Create(cfg.ActorBinding, cfg.BaseDirectory);
            var nsActorStore = new NamespacedActorStateStore(proofScope ?? rec.OrgId, baseActorStore) { Share = hosted?.OwnerOf(rec.OrgId).Turns };
            var baseReminderStore = hosted?.Reminders ?? ReminderStoreFactory.Create(cfg.ActorBinding, cfg.BaseDirectory);
            var nsReminderStore = new NamespacedReminderStore(proofScope ?? rec.OrgId, baseReminderStore);

            var engine = new OrgFabricEngine(bundle, policy, cfg, tools, handler, externs, actorStateStore: nsActorStore, reminderStore: nsReminderStore, proofTrust: proofTrust,
                modelDrivers: connected?.Drivers(rec, cfg), threadStore: hosted is null ? null : new NamespacedThreadStore(proofScope!, hosted.Threads, hosted.OwnerOf(rec.OrgId).Turns));
            engine.FileScope = rec.OrgId;
            var journal = desktop?.OpenJournal(rec, engine);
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
            mockSpecSource.Attach(engine);
            IngressInbox? inbox = null;
            if (inboxEnabled && InboxStoreFactory.IsEnabled(ingressBinding, cfg.ActorBinding))
            {
                // Desktop orgs have their own base directory but share one actor directory, which must keep a single inbox writer.
                var shared = SharedInboxStore(cfg.ActorBinding, desktop is null ? cfg.BaseDirectory : baseBindingsDir);
                inbox = new IngressInbox(engine, new NamespacedInboxStore(rec.OrgId, shared, desktop?.StateScope(rec) ?? rec.InboxScope, rec.RequiresFreshState), ingressBinding,
                    scope: rec.OrgId, podId: options.PodIp);
            }
            if (router is not null)
            {
                var orgId = rec.OrgId;
                var deliverPath = $"/internal/orgs/{Uri.EscapeDataString(orgId)}/deliver";
                if (proofScope is not null) deliverPath += $"?proofScope={Uri.EscapeDataString(proofScope)}";
                engine.ClusterActorForwarder = async (actorName, key, env, receiverCommitOnly, forwardCt) =>
                {
                    var ingressRoot = engine.IsForwardingIngressRoot;
                    var inboxRoot = engine.IsForwardingInboxRoot;
                    var inboxRootEnvelopeId = engine.InboxRootEnvelopeId;
                    var awaitCascade = engine.IsAwaitingForwardedCascade;
                    var hopCount = engine.CurrentHopCount;
                    var ingress = currentIngressPod.Value ?? options.PodIp;
                    var (forwarded, executedOn) = await router.RouteOrForwardAsync(
                        $"{orgId}::{actorName}", key, env, ingress, forwardCt,
                        deliverPath: deliverPath, receiverCommitOnly: receiverCommitOnly,
                        ingressRoot: ingressRoot,
                        onOutcome: outcome => engine.ReportForwardedOutcome(env.EnvelopeId, outcome, null),
                        awaitCascade: awaitCascade, inboxRoot: inboxRoot, inboxRootEnvelopeId: inboxRootEnvelopeId,
                        hopCount: hopCount).ConfigureAwait(false);
                    if (forwarded) engine.ReportForwardedOutcome(env.EnvelopeId, null, executedOn);
                    return forwarded;
                };
            }

            var m = new MountedOrg
            {
                OrgId = rec.OrgId,
                Incarnation = rec.InboxScope,
                Inbox = inbox,
                Generation = rec.Generation,
                Status = rec.Status,
                Record = rec,
                Engine = engine,
                Config = cfg,
                RoleTaskBroker = broker,
                DeferredInbox = deferredInbox,
                WebhookBroker = whBroker,
                RoleTaskVerifier = verifier,
                OrgSecurity = new ServerSecurityPolicy(srvCfg),
                Connections = connections
            };
            foreach (var t in tools) if (t is IDisposable d) m.Disposables.Add(d);
            if (externs is IDisposable ed) m.Disposables.Add(ed);
            if (whBroker is not null) m.Disposables.Add(whBroker);
            if (journal is not null) m.Disposables.Add(journal);
            if (hosted is null && baseReminderStore is IDisposable dispBaseRem) m.Disposables.Add(dispBaseRem);
            if (srvCfg is not null && !string.IsNullOrWhiteSpace(srvCfg.EgressWebhookUrl))
                m.Disposables.Add(new WebhookEgressDispatcher(engine, srvCfg.EgressWebhookUrl, srvCfg.EgressHmacSecret));
            if (inbox is not null)
                inbox.Dispatcher.ClaimFence = fenceCt => ClaimFenceAsync(m, fenceCt);
            return m;
        }

        async Task ValidateMountAsync(OrgDeploymentRecord candidate, OrgDeploymentRecord? previous, CancellationToken token)
        {
            if (!candidate.RequiresFreshState) return;
            if (previous is not null)
            {
                candidate.ValidateSave(previous, "deploy");
                if (candidate.BindingsToml == previous.BindingsToml) return;
            }
            // Validate the actual mount without publishing it, recovering outboxes or starting ingress.
            try
            {
                await using var preview = await BuildMountedOrgAsync(candidate with
                    { Incarnation = OrgDeploymentRecord.NewIncarnation(candidate.OrgId) }, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is NotSupportedException or FileNotFoundException or DirectoryNotFoundException)
            {
                app.Logger.LogWarning(ex, "Invalid mount configuration for org {OrgId}", candidate.OrgId);
                throw new InvalidOperationException("Unsupported backend or missing deployment file.", ex);
            }
        }

        // Generation fencing for the inbox dispatcher (`FencedClaim` in MultiOrgControlPlane.tla): before every claim
        // batch, re-read the authoritative registry record. A newer generation, a status change, or a deletion skips the
        // claim and re-mounts in the background (never inline: a re-mount disposes this very dispatcher).
        async Task<bool> ClaimFenceAsync(MountedOrg m, CancellationToken fenceCt)
        {
            var rec = await registry.GetAsync(m.OrgId, fenceCt).ConfigureAwait(false);
            if (!mounted.TryGetValue(m.OrgId, out var current) || !ReferenceEquals(current, m)) return false;
            if (rec is null || rec.InboxScope != m.Incarnation || rec.Generation > m.Generation
                || !string.Equals(rec.Status, m.Status, StringComparison.OrdinalIgnoreCase))
            {
                var stopping = app.Lifetime.ApplicationStopping;
                _ = Task.Run(async () =>
                {
                    try { await EnsureOrgUpToDateAsync(m.OrgId, stopping).ConfigureAwait(false); }
                    catch { /* the periodic reconciliation retries */ }
                });
                return false;
            }
            return m.IsActive;
        }

        // Inboxes of deleted incarnations whose purge has not succeeded yet; the reconciliation loop retries them. Each is
        // pinned to its own incarnation's scope, so a late purge can never touch a redeployed org's inbox.
        var pendingPurges = new ConcurrentDictionary<string, Func<Task<int>>>(StringComparer.Ordinal);
        async Task<(ActorStoreBindingEntry? Binding, bool UseOverride)> RetirementBindingAsync(OrgDeploymentRecord record, CancellationToken token)
        {
            var locator = record.ConservationInboxLocator;
            if (locator?.StartsWith("json_dir:", StringComparison.Ordinal) == true)
                return (new ActorStoreBindingEntry("json_dir", locator["json_dir:".Length..]), false);
            if (locator?.StartsWith("override:", StringComparison.Ordinal) == true)
            {
                if (options.InboxStoreOverride is null || locator != await InboxLocatorAsync(null, token).ConfigureAwait(false))
                    throw new ConservationUnavailable("Restore the original conservation inbox override before retirement.");
                return (null, true);
            }
            var binding = string.IsNullOrWhiteSpace(record.BindingsToml)
                ? baseBindings?.Actors : ParseDeployedBindings(record.BindingsToml).Actors;
            if (locator is not null && (locator != "actors:" + (binding?.Backend.ToLowerInvariant() ?? "in_memory") ||
                !InboxStoreFactory.IsSupported(binding) ||
                record.ConservationStoreId != ConservationStoreId(binding, record.BindingsToml, baseBindingsDir)))
                throw new ConservationUnavailable("Restore the original actor binding before retiring its inbox.");
            return (binding, locator is null && !sharedRegistry && options.InboxStoreOverride is not null);
        }

        async Task<int> PurgeConservationInboxAsync(OrgDeploymentRecord record, IngressInbox? inbox)
        {
            if (record.ConservationInboxLocator == "none") return 0;
            var (binding, useOverride) = await RetirementBindingAsync(record, CancellationToken.None).ConfigureAwait(false);
            if (!useOverride && (record.ConservationInboxLocator is null || binding?.Backend == "json_dir") &&
                record.ConservationStoreId != ConservationStoreId(binding, record.BindingsToml, baseBindingsDir))
                throw new ConservationUnavailable();
            if (inbox is not null) return await inbox.DeleteScopeAsync().ConfigureAwait(false);
            var store = SharedInboxStore(binding, baseBindingsDir, useOverride);
            return await new NamespacedInboxStore(record.OrgId, store, desktop?.StateScope(record) ?? record.InboxScope, retireOnDelete: true)
                .DeleteScopeAsync(record.OrgId).ConfigureAwait(false);
        }

        async Task PurgePendingAsync()
        {
            foreach (var pending in pendingPurges)
            {
                try
                {
                    await pending.Value().ConfigureAwait(false);
                    pendingPurges.TryRemove(pending);
                }
                catch (Exception ex) { app.Logger.LogWarning(ex, "Purging retired inbox scope {Scope} failed; retrying", pending.Key); }
            }
        }

        // Under the mount gate, a fresh registry read or conditional deletion must confirm retirement
        // of this incarnation. Drain local work before purging so a late admission cannot refill the scope.
        async Task PurgeDeletedOrgAsync(string orgId)
        {
            if (!mounted.TryRemove(orgId, out var old)) return;
            old.DetachStream();
            stream?.Publish(orgId, "deployment", new { old.Generation, status = "retired" });
            await old.DisposeAsync().ConfigureAwait(false);
            if (old.Record.RequiresFreshState)
                pendingPurges[old.Incarnation] = () => PurgeConservationInboxAsync(old.Record, old.Inbox);
            else if (old.Inbox is not null)
                pendingPurges[old.Incarnation] = () => old.Inbox.DeleteScopeAsync();
            else return;
            await PurgePendingAsync().ConfigureAwait(false);
        }

        async Task RecoverInBackgroundAsync(MountedOrg m)
        {
            try { await m.Engine.RecoverPendingOutboxesAsync(app.Lifetime.ApplicationStopping, isolateFailures: true).ConfigureAwait(false); }
            catch (Exception ex) when (!app.Lifetime.ApplicationStopping.IsCancellationRequested)
            {
                app.Logger.LogWarning(ex, "Could not finish earlier deliveries of org {OrgId}; they are retried", m.OrgId);
            }
            catch (OperationCanceledException) { }
        }

        async Task<MountedOrg> StartMountAsync(OrgDeploymentRecord record, CancellationToken startCt, MountedOrg? previous = null)
        {
            var m = await BuildMountedOrgAsync(record, startCt).ConfigureAwait(false);
            try
            {
                if (previous?.DeferredInbox is { } oldInbox && previous.Record.ToolMode == record.ToolMode && m.DeferredInbox is { } inbox)
                    await inbox.ApplyChangesFromAsync(oldInbox, startCt).ConfigureAwait(false);
                if (desktop is null) await m.Engine.RecoverPendingOutboxesAsync(startCt, isolateFailures: true).ConfigureAwait(false);
                // One outside service that doesn't answer must not keep a person's whole host from starting.
                else _ = RecoverInBackgroundAsync(m);
                m.Inbox?.Start();
                return m;
            }
            catch
            {
                await m.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        // Version-fenced sync (matches ExecuteFencedTurn + PollRegistry + ReceiveNotify in MultiOrgControlPlane.tla!)
        async Task<MountedOrg?> EnsureOrgUpToDateAsync(string orgId, CancellationToken syncCt)
        {
            bool ConnectionsCurrent(MountedOrg m) => desktop is null || m.Connections == desktop.OwnerOf(m.OrgId).Connections.Stamp(m.Record, m.Engine.ActiveBundle.Spec);
            var rec = await registry.GetAsync(orgId, syncCt).ConfigureAwait(false);
            if (rec is null && !mounted.ContainsKey(orgId)) return null;
            if (rec is not null && mounted.TryGetValue(orgId, out var existing) && existing.Incarnation == rec.InboxScope
                && existing.Generation >= rec.Generation && existing.Status == rec.Status && ConnectionsCurrent(existing))
                return existing;

            var gate = mountLocks.GetOrAdd(orgId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(syncCt).ConfigureAwait(false);
            try
            {
                rec = await registry.GetAsync(orgId, syncCt).ConfigureAwait(false);
                if (rec is null)
                {
                    await PurgeDeletedOrgAsync(orgId).ConfigureAwait(false);
                    return null;
                }
                if (rec.IsStopped)
                {
                    // Its state is what gets moved, so unlike after a deletion everything stays.
                    if (!mounted.TryRemove(orgId, out var stopped)) return null;
                    stopped.DetachStream();
                    stream?.Publish(orgId, "deployment", new { rec.Generation, rec.Status });
                    await stopped.DisposeAsync().ConfigureAwait(false);
                    return null;
                }
                // A delete and redeploy retires the old incarnation, whatever the generation numbers say.
                if (mounted.TryGetValue(orgId, out existing) && existing.Incarnation != rec.InboxScope)
                    await PurgeDeletedOrgAsync(orgId).ConfigureAwait(false);

                void NotifyDeployment() => stream?.Publish(orgId, "deployment", new { rec.Generation, rec.Status });

                if (mounted.TryGetValue(orgId, out existing))
                {
                    if (existing.Generation >= rec.Generation && ConnectionsCurrent(existing))
                    {
                        var changed = existing.Status != rec.Status;
                        existing.Status = rec.Status;
                        existing.Record = rec;
                        if (changed) NotifyDeployment();
                        return existing;
                    }

                    // Try zero-downtime in-place upgrade when bundle is compatible & bindings unchanged!
                    var policy = options.EffectiveProofPolicy;
                    var nextBundle = OrgBundle.FromManifestJson(rec.BundleJson, policy, proofTrust);
                    var upgPolicy = string.Equals(rec.UpgradePolicyName, nameof(UpgradePolicy.DrainInFlight), StringComparison.OrdinalIgnoreCase)
                        ? UpgradePolicy.DrainInFlight
                        : UpgradePolicy.MigrateInPlace;
                    if (string.Equals(existing.Record.BindingsToml ?? "", rec.BindingsToml ?? "", StringComparison.Ordinal)
                        && existing.Record.ToolMode == rec.ToolMode && ConnectionsCurrent(existing)
                        && nextBundle.CanHotSwapFrom(existing.Engine.ActiveBundle, policy, proofTrust, out _))
                    {
                        await existing.Engine.UpgradeBundleAsync(nextBundle, upgPolicy, syncCt).ConfigureAwait(false);
                        if (existing.DeferredInbox is { } inbox)
                            await inbox.UpdateRolesAsync(nextBundle.Spec.Roles, syncCt).ConfigureAwait(false);
                        existing.WebhookBroker?.UpdateRoles(nextBundle.Spec.Roles);
                        existing.Generation = rec.Generation;
                        existing.Status = rec.Status;
                        existing.Record = rec;
                        NotifyDeployment();
                        return existing;
                    }

                    // Otherwise remount cleanly with new bindings/bundle
                    var replacement = await StartMountAsync(rec, syncCt, existing).ConfigureAwait(false);
                    existing.DetachStream();
                    replacement.AttachStream(stream);
                    mounted[orgId] = replacement;
                    NotifyDeployment();
                    await existing.DisposeAsync().ConfigureAwait(false);
                    replacement.Engine.Sandboxes?.EnsureEgressProxyStarted();
                    return replacement;
                }

                var created = await StartMountAsync(rec, syncCt).ConfigureAwait(false);
                created.AttachStream(stream);
                mounted[orgId] = created;
                NotifyDeployment();
                return created;
            }
            finally
            {
                gate.Release();
            }
        }

        async Task ReconcileAsync(string orgId, CancellationToken token)
        {
            try { await EnsureOrgUpToDateAsync(orgId, token).ConfigureAwait(false); }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                app.Logger.LogError(ex, "Could not mount org {OrgId}; will retry during reconciliation", orgId);
            }
        }

        if (hosted is not null)
        {
            hosted.History.OnElsewhere = (orgId, ev) => stream?.Publish(orgId, "flight", new { correlationId = ev.CorrelationId, data = ev }, ev.CorrelationId);
            hosted.History.Start(app.Lifetime.ApplicationStopping);
        }

        // Another replica may have written what a page is about to show.
        Task CurrentAsync(MountedOrg m, CancellationToken token) => hosted is null ? Task.CompletedTask : m.Engine.RefreshActorStatesAsync(token);

        // A single unavailable store must not prevent other organizations from mounting.
        foreach (var rec in await registry.ListAsync(ct).ConfigureAwait(false))
            await ReconcileAsync(rec.OrgId, ct).ConfigureAwait(false);

        // Fast path: Postgres LISTEN/NOTIFY (or in-memory listener)
        await registry.StartChangeListenerAsync((orgId, _) => ReconcileAsync(orgId, app.Lifetime.ApplicationStopping),
            app.Lifetime.ApplicationStopping).ConfigureAwait(false);

        // Reliable path (`PollRegistry` in MultiOrgControlPlane.tla): 5s periodic reconciliation + 2s outbox reaper
        _ = Task.Run(async () =>
        {
            while (!app.Lifetime.ApplicationStopping.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), app.Lifetime.ApplicationStopping).ConfigureAwait(false);
                    await PurgePendingAsync().ConfigureAwait(false);
                    var all = await registry.ListAsync(app.Lifetime.ApplicationStopping).ConfigureAwait(false);
                    var liveIds = all.Select(r => r.OrgId).ToHashSet(StringComparer.Ordinal);
                    foreach (var rec in all)
                        await ReconcileAsync(rec.OrgId, app.Lifetime.ApplicationStopping).ConfigureAwait(false);
                    // The list is a snapshot: an org missing from it may have been deployed since. Re-read each one under its
                    // mount gate; only a confirmed deletion purges its scope.
                    foreach (var staleId in mounted.Keys.Where(id => !liveIds.Contains(id)).ToList())
                        await ReconcileAsync(staleId, app.Lifetime.ApplicationStopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (app.Lifetime.ApplicationStopping.IsCancellationRequested) { break; }
                catch (Exception ex) { app.Logger.LogError(ex, "Registry reconciliation failed; will retry"); }
            }
        });

        var recovering = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var recoveriesOf = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);
        var recoveries = new SemaphoreSlim(8, 8);
        _ = Task.Run(async () =>
        {
            while (!app.Lifetime.ApplicationStopping.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), app.Lifetime.ApplicationStopping).ConfigureAwait(false);
                    currentIngressPod.Value = options.PodIp;
                    foreach (var m in mounted.Values)
                        if (recovering.TryAdd(m.OrgId, true)) _ = RecoverAsync(m);
                }
                catch (OperationCanceledException) { break; }
                catch { }
            }
        });

        // Each organization on its own: a delivery that hangs or fails in one mustn't hold up the others.
        async Task RecoverAsync(MountedOrg m)
        {
            var places = hosted is null ? recoveries : recoveriesOf.GetOrAdd(hosted.OwnerOf(m.OrgId).Key, _ => new SemaphoreSlim(2, 2));
            try
            {
                await places.WaitAsync(app.Lifetime.ApplicationStopping).ConfigureAwait(false);
                try
                {
                    var stats = await m.Engine.RefreshOutboxStatsAsync(app.Lifetime.ApplicationStopping).ConfigureAwait(false);
                    if (m.Engine.ActorStore.IsDistributed || router is not null || m.Inbox is not null || stats.PendingBatches > 0)
                        await m.Engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.FromSeconds(3), app.Lifetime.ApplicationStopping).ConfigureAwait(false);
                }
                finally { places.Release(); }
            }
            catch (OperationCanceledException) when (app.Lifetime.ApplicationStopping.IsCancellationRequested) { }
            catch (Exception ex) { app.Logger.LogWarning(ex, "Recovery of {OrgId} failed; will retry", m.OrgId); }
            finally { recovering.TryRemove(m.OrgId, out _); }
        }

        var controlPlaneSlaStopping = app.Lifetime.ApplicationStopping;
        _ = Task.Run(() => DeferredRoleTaskInbox.RunResponseRecoveryAsync(
            () => mounted.Values.Where(m => m.DeferredInbox is not null).Select(m => (m.DeferredInbox!, m.Engine)),
            controlPlaneSlaStopping));
        _ = Task.Run(async () =>
        {
            while (!controlPlaneSlaStopping.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), controlPlaneSlaStopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }

                foreach (var m in mounted.Values)
                {
                    if (m.DeferredInbox is null) continue;
                    try
                    {
                        await m.DeferredInbox.SweepExpiredAsync(ct: controlPlaneSlaStopping).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (controlPlaneSlaStopping.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[role-tasks] SLA sweep failed for org '{m.OrgId}': {ex.Message}");
                    }
                }
            }
        });

        // ==================== HEALTH & RING ====================
        app.MapGet("/healthz", () => hosted is not null ? Results.Json(new { ok = true }) : Results.Json(new
        {
            ok = true,
            mode = "api",
            cluster = options.ClusterMode,
            registry = registry.BackendDescription,
            mountedOrgs = mounted.Count,
            podIp = options.PodIp,
            podName = options.PodName,
            // Limits apply per mounted org; inflight is summed so per-org ids are not exposed on the public port.
            ingress = new
            {
                inflight = mounted.Values.Sum(o => o.Engine.IngressAdmission.Inflight),
                maxInflight = baseBindings?.Ingress?.MaxInflight ?? 0,
                maxWaitersPerKey = baseBindings?.Ingress?.MaxWaitersPerKey ?? 0,
                inbox = inboxEnabled
                    ? (object)new
                    {
                        enabled = true,
                        depth = mounted.Values.Sum(o => o.Inbox?.CachedStats.Depth ?? 0),
                        dead = mounted.Values.Sum(o => o.Inbox?.CachedStats.Dead ?? 0),
                        oldestAgeSec = mounted.Values.Select(o => o.Inbox?.CachedStats.OldestAgeSeconds ?? 0).DefaultIfEmpty(0).Max(),
                        dispatchersRunning = mounted.Values.Count(o => o.Inbox?.Dispatcher.Running == true),
                        dispatchersPaused = mounted.Values.Count(o => o.Inbox?.Dispatcher.Paused == true)
                    }
                    : new { enabled = false }
            },
            delivery = new
            {
                pendingBatches = mounted.Values.Sum(o => o.Engine.CachedOutboxStats.PendingBatches),
                oldestPendingAgeSec = Math.Round(mounted.Values.Select(o => o.Engine.CachedOutboxStats.OldestPendingAgeSeconds).DefaultIfEmpty(0).Max(), 3),
                waiters = mounted.Values.Sum(o => o.Engine.DeliveryWaiters)
            }
        }));

        app.MapGet("/ring", async (HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            var peers = router is not null
                ? (await router.GetLivePeersAsync(forceRefresh: true, reqCt)).Select(p => p.PeerId).ToArray()
                : new[] { options.PodIp };
            return Results.Json(new { mode = "api", cluster = options.ClusterMode, self = options.PodIp, podName = options.PodName, peers });
        });

        // ==================== CONTROL PLANE API (/v1/orgs/*) ====================
        app.MapGet("/v1/orgs", async (HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            var orgs = await (gate is null ? registry.ListAsync(reqCt) : OwnerGate.CallerOf(ctx).Owner.OrgsAsync(reqCt));
            return Results.Json(new
            {
                orgs = orgs.Select(o => new
                {
                    o.OrgId, o.Generation, o.Status, o.OrgName, o.OrgVersion,
                    o.ContractSha256, o.LawSha256, o.UpdatedAt, o.ToolMode
                })
            });
        });

        string? DeleteRevision(OrgDeploymentRecord record) =>
            registry.SupportsConditionalDelete && !string.IsNullOrEmpty(record.Incarnation)
                ? $"{record.Generation}:{record.Incarnation}" : null;

        app.MapGet("/v1/orgs/{orgId}", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var rec = await registry.GetAsync(orgId, reqCt);
            if (rec is null) return Results.NotFound(new { error = $"Org '{orgId}' not found." });
            var history = await registry.GetHistoryAsync(orgId, reqCt);
            return Results.Json(new
            {
                rec.OrgId, rec.Generation, rec.Status, rec.OrgName, rec.OrgVersion,
                rec.ContractSha256, rec.LawSha256, rec.UpdatedAt, rec.ToolMode, deleteRevision = DeleteRevision(rec), history
            });
        });

        app.MapPost("/v1/orgs/{orgId}/deploy", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var rawBody = await reader.ReadToEndAsync(reqCt);
            if (!serverSecurity.AuthorizeControlPlaneMutation(ctx))
                return Results.Json(new { ok = false, error = ServerSecurityPolicy.AdminUnauthorizedError }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var obj, out var parseErr))
                return Results.Json(new { ok = false, error = parseErr }, statusCode: 400);

            try
            {
                var (bundle, rawAorg) = ParseBundleFromRequest(obj!, options.EffectiveProofPolicy, proofTrust);
                var bindingsToml = obj!["bindingsToml"]?.GetValue<string>();
                var parsedBindings = baseBindings;
                if (!string.IsNullOrWhiteSpace(bindingsToml))
                {
                    parsedBindings = desktop?.CheckDeployedBindings(bindingsToml, bundle.Spec) ?? ParseDeployedBindings(bindingsToml);
                    ValidateApiModeBindings(parsedBindings, baseBindingsDir);
                    FoundryModelDriver.ValidateAuthentication(ToFoundryConfig(parsedBindings, bundle.Spec, baseBindingsDir));
                }

                var previous = bundle.Spec.Verifications.Any(v => v.ConservationClaims.Count > 0)
                    ? await registry.GetAsync(orgId, reqCt) : null;
                var candidate = new OrgDeploymentRecord(
                    OrgId: orgId,
                    Generation: 0,
                    Status: "active",
                    OrgName: bundle.Spec.Name,
                    OrgVersion: bundle.Spec.Version,
                    ContractSha256: bundle.ContractSha256,
                    LawSha256: bundle.LawSha256,
                    BundleJson: bundle.ToManifestJson(),
                    RawAorgSource: rawAorg,
                    BindingsToml: bindingsToml,
                    UpdatedAt: DateTimeOffset.UtcNow)
                {
                    ToolMode = gate?.ToolModeFor(ctx),
                    ConservationStoreId = DeploymentStoreId(bundle, parsedBindings?.Actors, bindingsToml, previous)
                };
                if (candidate.RequiresFreshState && previous is not { ConservationInboxLocator: null })
                    candidate = candidate with { ConservationInboxLocator = await InboxLocatorAsync(parsedBindings?.Actors, reqCt) };
                await ValidateMountAsync(candidate, previous, reqCt);
                var saved = await registry.SaveAsync(candidate, "deploy", reqCt);

                await EnsureOrgUpToDateAsync(orgId, reqCt);
                return Results.Json(new
                {
                    ok = true, saved.OrgId, saved.Generation, saved.Status,
                    saved.OrgName, saved.OrgVersion, saved.ContractSha256, saved.LawSha256
                });
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException or OrgBundleIntegrityException or OrgBindingsValidationException or ArgumentException or UnauthorizedAccessException)
            {
                return Results.Json(new { ok = false, error = ex.Message }, statusCode: 422);
            }
        });

        app.MapPost("/v1/orgs/{orgId}/diff", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var existing = await EnsureOrgUpToDateAsync(orgId, reqCt);
            if (existing is null) return Results.NotFound(new { error = $"Org '{orgId}' not found." });

            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var rawBody = await reader.ReadToEndAsync(reqCt);
            if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var obj, out var parseErr))
                return Results.Json(new { ok = false, error = parseErr }, statusCode: 400);

            try
            {
                var (candidate, _) = ParseBundleFromRequest(obj!, options.EffectiveProofPolicy, proofTrust);
                var current = existing.Engine.ActiveBundle;
                var diff = StateMigrator.ClassifyUpgrade(current.Spec, candidate.Spec);
                return Results.Json(new
                {
                    orgId,
                    currentVersion = current.Spec.Version,
                    candidateVersion = candidate.Spec.Version,
                    currentContractSha256 = current.ContractSha256,
                    candidateContractSha256 = candidate.ContractSha256,
                    currentLawSha256 = current.LawSha256,
                    candidateLawSha256 = candidate.LawSha256,
                    classification = diff.Classification,
                    canHotSwap = diff.Classification is "NO_SEMANTIC_CHANGE" or "HOT_SWAP_SAFE" or "MIGRATION_SAFE",
                    detail = diff.Detail
                });
            }
            catch (Exception ex)
            {
                return Results.Json(new { ok = false, error = ex.Message }, statusCode: 422);
            }
        });

        app.MapPost("/v1/orgs/{orgId}/upgrade", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var rawBody = await reader.ReadToEndAsync(reqCt);
            if (!serverSecurity.AuthorizeControlPlaneMutation(ctx))
                return Results.Json(new { ok = false, error = ServerSecurityPolicy.AdminUnauthorizedError }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var existing = await EnsureOrgUpToDateAsync(orgId, reqCt);
            if (existing is null) return Results.NotFound(new { error = $"Org '{orgId}' not found." });

            if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var obj, out var parseErr))
                return Results.Json(new { ok = false, error = parseErr }, statusCode: 400);

            try
            {
                var policy = options.EffectiveProofPolicy;
                var (nextBundle, rawAorg) = ParseBundleFromRequest(obj!, policy, proofTrust);
                var current = existing.Engine.ActiveBundle;
                if (!nextBundle.CanHotSwapFrom(current, policy, proofTrust, out var reason))
                    return Results.Json(new { ok = false, error = $"Upgrade rejected: {reason}" }, statusCode: 409);

                var policyRaw = (obj!["policy"]?.GetValue<string>() ?? "migrate_in_place").ToLowerInvariant();
                var upgPolicy = policyRaw is "drain" or "drain_in_flight" ? UpgradePolicy.DrainInFlight : UpgradePolicy.MigrateInPlace;
                var previous = existing.Record;
                var bindingsToml = obj["bindingsToml"]?.GetValue<string>() ?? previous.BindingsToml;
                var parsedBindings = baseBindings;
                if (!string.IsNullOrWhiteSpace(bindingsToml))
                {
                    parsedBindings = desktop?.CheckDeployedBindings(bindingsToml, nextBundle.Spec) ?? ParseDeployedBindings(bindingsToml);
                    ValidateApiModeBindings(parsedBindings, baseBindingsDir);
                    FoundryModelDriver.ValidateAuthentication(ToFoundryConfig(parsedBindings, nextBundle.Spec, baseBindingsDir));
                }

                var candidate = previous with
                {
                    OrgName = nextBundle.Spec.Name,
                    OrgVersion = nextBundle.Spec.Version,
                    ContractSha256 = nextBundle.ContractSha256,
                    LawSha256 = nextBundle.LawSha256,
                    BundleJson = nextBundle.ToManifestJson(),
                    RawAorgSource = string.IsNullOrEmpty(rawAorg) ? previous.RawAorgSource : rawAorg,
                    BindingsToml = bindingsToml,
                    ConservationStoreId = DeploymentStoreId(nextBundle, parsedBindings?.Actors, bindingsToml, previous),
                    UpgradePolicyName = upgPolicy.ToString()
                };
                await ValidateMountAsync(candidate, previous, reqCt);
                var saved = await registry.SaveAsync(candidate, $"upgrade:{upgPolicy}", reqCt);

                await EnsureOrgUpToDateAsync(orgId, reqCt);
                return Results.Json(new
                {
                    ok = true, saved.OrgId, saved.Generation, saved.OrgVersion,
                    saved.ContractSha256, saved.LawSha256, policy = upgPolicy.ToString()
                });
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException or OrgBundleIntegrityException or OrgBindingsValidationException or ArgumentException or UnauthorizedAccessException)
            {
                return Results.Json(new { ok = false, error = ex.Message }, statusCode: 422);
            }
        });

        app.MapPost("/v1/orgs/{orgId}/pause", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeControlPlaneMutation(ctx))
                return Results.Json(new { ok = false, error = ServerSecurityPolicy.AdminUnauthorizedError }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var rec = await registry.GetAsync(orgId, reqCt);
            if (rec is null) return Results.NotFound(new { error = $"Org '{orgId}' not found." });
            if (rec.RequiresFreshState) RequireConservationOwner();
            var saved = await registry.SaveAsync(rec with { Status = "paused" }, "pause", reqCt);
            await EnsureOrgUpToDateAsync(orgId, reqCt);
            return Results.Json(new { ok = true, saved.OrgId, saved.Generation, saved.Status });
        });

        app.MapPost("/v1/orgs/{orgId}/resume", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeControlPlaneMutation(ctx))
                return Results.Json(new { ok = false, error = ServerSecurityPolicy.AdminUnauthorizedError }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var rec = await registry.GetAsync(orgId, reqCt);
            if (rec is null) return Results.NotFound(new { error = $"Org '{orgId}' not found." });
            if (rec.RequiresFreshState) RequireConservationOwner();
            var saved = await registry.SaveAsync(rec with { Status = "active" }, "resume", reqCt);
            await EnsureOrgUpToDateAsync(orgId, reqCt);
            return Results.Json(new { ok = true, saved.OrgId, saved.Generation, saved.Status });
        });

        gate?.MapEndpoints(async (orgId, token) => await EnsureOrgUpToDateAsync(orgId, token) is { } m
            ? new DesktopOrg(m.Record, m.Engine, m.DeferredInbox, m.Inbox)
            : null);

        app.MapDelete("/v1/orgs/{orgId}", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeControlPlaneMutation(ctx))
                return Results.Json(new { ok = false, error = ServerSecurityPolicy.AdminUnauthorizedError }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var record = await registry.GetAsync(orgId, reqCt);
            if (record is null) return Results.NotFound(new { error = $"Org '{orgId}' not found." });
            if (ctx.Request.Query.TryGetValue("expectedRevision", out var expected) &&
                (expected.Count != 1 || DeleteRevision(record) is not { } revision || expected[0] != revision))
                throw new DeploymentConflictException();
            if (record.RequiresFreshState && !string.IsNullOrEmpty(record.Incarnation))
            {
                // A missing actor store must not prevent retirement. Fence the exact snapshot before
                // taking the mount gate: in-memory registry listeners run inline and use the same gate.
                RequireConservationOwner();
                if (record.ConservationInboxLocator is not (null or "none"))
                    await RetirementBindingAsync(record, reqCt);
                var hadMount = mounted.TryGetValue(orgId, out var local) && local.Incarnation == record.InboxScope;
                if (!await registry.DeleteIfCurrentAsync(record, reqCt)) throw new DeploymentConflictException();
                if (!hadMount) stream?.Publish(orgId, "deployment", new { record.Generation, status = "retired" });
                var gate = mountLocks.GetOrAdd(orgId, _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync();
                try
                {
                    if (mounted.TryGetValue(orgId, out local) && local.Incarnation == record.InboxScope)
                        await PurgeDeletedOrgAsync(orgId);
                    else if (!hadMount)
                    {
                        pendingPurges[record.InboxScope] = () => PurgeConservationInboxAsync(record, null);
                        await PurgePendingAsync();
                    }
                }
                finally { gate.Release(); }
                if (pendingPurges.ContainsKey(record.InboxScope))
                    return Results.Json(new { ok = true, deleted = orgId, inboxPurgePending = true }, statusCode: 202);
                return Results.Json(new { ok = true, deleted = orgId });
            }
            // Mount ordinary orgs first so this pod purges the inbox even if it never served the org.
            await EnsureOrgUpToDateAsync(orgId, reqCt);
            bool deleted = registry.SupportsConditionalDelete
                ? await registry.DeleteIfCurrentAsync(record, reqCt)
                : await registry.DeleteAsync(orgId, reqCt);
            if (!deleted && registry.SupportsConditionalDelete) throw new DeploymentConflictException();
            await EnsureOrgUpToDateAsync(orgId, app.Lifetime.ApplicationStopping);
            return deleted ? Results.Json(new { ok = true, deleted = orgId }) : Results.NotFound(new { error = $"Org '{orgId}' not found." });
        });

        // ==================== DATA PLANE API (/v1/orgs/{orgId}/*) ====================
        app.MapPost("/v1/orgs/{orgId}/files", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
            if (m is null) return Results.NotFound(new { ok = false, error = $"Org '{orgId}' not found." });
            return await FilesHttp.HandleUploadAsync(ctx, m.Engine.Files, m.Engine.FileScope, m.OrgSecurity, FilesHttp.OrgRoute(orgId), reqCt);
        });

        app.MapGet("/v1/orgs/{orgId}/files/{fileId}", async (string orgId, string fileId, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
            if (m is null) return Results.NotFound(new { ok = false, error = $"Org '{orgId}' not found." });
            return await FilesHttp.HandleDownloadAsync(ctx, m.Engine.Files, m.Engine.FileScope, fileId, m.OrgSecurity, reqCt);
        });

        app.MapPost("/v1/orgs/{orgId}/ingress/{target}/{msgType}", async (string orgId, string target, string msgType, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
            if (m is null) return Results.NotFound(new { ok = false, error = $"Org '{orgId}' not found." });
            // `accept_while_paused = true` buffers a paused org's requests in its inbox (202); otherwise today's 503.
            var bufferWhilePaused = !m.IsActive && m.Inbox is { Options.AcceptWhilePaused: true };
            if (!m.IsActive && !bufferWhilePaused)
                return Results.Json(new { ok = false, error = $"Org '{orgId}' is currently {m.Status}." }, statusCode: 503);

            var (parsed, parseResult) = await FilesHttp.TryReadIngressAsync(
                ctx, m.Engine.ActiveBundle.Spec, msgType, m.Engine.Files, m.Engine.FileScope, m.OrgSecurity, reqCt);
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
                ?? m.OrgSecurity.KeylessIngressEnvelopeId(ctx, rawBody, orgId);
            if (!m.OrgSecurity.VerifyIngress(ctx, rawBody, out var ingErr))
            {
                await FilesHttp.CleanupAsync(m.Engine.Files, m.Engine.FileScope, uploadedFileIds);
                return Results.Json(new { ok = false, error = ingErr }, statusCode: 401);
            }
            if (!ServerSecurityPolicy.ValidateExternalIngressEnvelope(m.Engine.ActiveBundle.Spec, sender, msgType, out var spoofErr))
            {
                await FilesHttp.CleanupAsync(m.Engine.Files, m.Engine.FileScope, uploadedFileIds);
                return Results.Json(new { ok = false, error = spoofErr }, statusCode: 403);
            }
            if (!ExternalIngressGuard.ValidateTarget(m.Engine.ActiveBundle.Spec, target, out var targetErr))
            {
                await FilesHttp.CleanupAsync(m.Engine.Files, m.Engine.FileScope, uploadedFileIds);
                return Results.Json(new { ok = false, error = targetErr, orgId }, statusCode: 404);
            }

            var payload = parsed.Payload;

            if (m.Inbox is not null)
            {
                var explicitId = obj["envelopeId"] is not null
                    || !string.IsNullOrEmpty(ctx.Request.Headers["X-Idempotency-Key"].FirstOrDefault())
                    || !string.IsNullOrEmpty(ctx.Request.Headers["Idempotency-Key"].FirstOrDefault());
                return await InboxHttp.SubmitAsync(ctx, m.Inbox, new OrgEnvelope(envId, corrId, sender, target, msgType, payload),
                    rawBody, explicitId, m.OrgSecurity.HasIngressSecret ? "hmac" : "none", options.PodIp,
                    receiptBase: InboxHttp.OrgReceiptBase(orgId), answerAtOnce: bufferWhilePaused,
                    extra: new Dictionary<string, object?> { ["orgId"] = orgId, ["generation"] = m.Generation });
            }

            IDisposable admission;
            try { admission = m.Engine.IngressAdmission.Admit(); }
            catch (IngressBackpressureException ex) { return ServerJsonHelpers.Backpressure(ctx, ex, corrId, orgId); }
            using var admitted = admission;

            currentIngressPod.Value = options.PodIp;
            var priorOutCount = m.Engine.GetExternalOutputs(corrId).Count;
            try
            {
                await m.Engine.SubmitExternalAsync(corrId, sender, target, msgType, payload, envId, reqCt, ingressRoot: true);
            }
            catch (IngressBackpressureException ex)
            {
                return ServerJsonHelpers.Backpressure(ctx, ex, corrId, orgId);
            }
            catch (OrgSecurityViolationException ex)
            {
                return Results.Json(new { ok = false, error = ex.Message, orgId, correlationId = corrId }, statusCode: 422);
            }
            // A payload its declared types can't hold (e.g. an Int beyond int32) is the client's error.
            catch (OrgValueTypeException ex)
            {
                return Results.Json(new { ok = false, code = "invalid_payload", error = ex.Message, orgId, correlationId = corrId }, statusCode: 400);
            }
            catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
            {
                app.Logger.LogWarning(ex, "Transient store error on ingress for orgId={OrgId} correlationId={CorrelationId} envelopeId={EnvelopeId} target={Target} msgType={MsgType}",
                    orgId, corrId, envId, target, msgType);
                ctx.Response.Headers["X-AutoOrg-Ingress-Pod"] = options.PodIp;
                return StoreErrorHttp.UnavailableResult(ctx, retryAfter, corrId, orgId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !reqCt.IsCancellationRequested)
            {
                app.Logger.LogError(ex, "Unhandled ingress error for orgId={OrgId} correlationId={CorrelationId} envelopeId={EnvelopeId} target={Target} msgType={MsgType}",
                    orgId, corrId, envId, target, msgType);
                ctx.Response.Headers["X-AutoOrg-Ingress-Pod"] = options.PodIp;
                return Results.Json(new
                {
                    ok = false,
                    code = "internal_error",
                    error = "Internal server error.",
                    orgId,
                    correlationId = corrId,
                    envelopeId = envId,
                    ingressPod = options.PodIp
                }, statusCode: 500);
            }

            var outs = m.Engine.GetExternalOutputs(corrId).Skip(priorOutCount).ToList();
            ctx.Response.Headers["X-AutoOrg-Ingress-Pod"] = options.PodIp;
            return Results.Json(new
            {
                ok = true, orgId, generation = m.Generation, correlationId = corrId, envelopeId = envId,
                ingressPod = options.PodIp,
                externalOutputs = outs.Select(o => new { o.Sender, o.MsgType, o.Payload })
            });
        });

        if (inboxEnabled)
        {
            // Receipts (public, capability + signature or read credential) and admin endpoints, resolved per org so an
            // org's receipt is never readable through another org's route.
            InboxHttp.MapEndpoints(app, InboxHttp.OrgReceiptRoute, async ctx =>
            {
                var orgId = ctx.Request.RouteValues["orgId"] as string ?? "";
                if (!OrgIdValidator.IsValid(orgId))
                    return InboxRouteTarget.Fail(Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400));
                var m = await EnsureOrgUpToDateAsync(orgId, ctx.RequestAborted).ConfigureAwait(false);
                return m?.Inbox is { } orgInbox
                    ? InboxRouteTarget.Of(orgInbox, m.OrgSecurity)
                    : InboxRouteTarget.Fail(Results.Json(new { ok = false, error = $"Org '{orgId}' not found." }, statusCode: 404));
            }, serverSecurity);
        }

        OutboxHttp.MapEndpoints(app, OutboxHttp.OrgOutboxRoute, async ctx =>
        {
            var orgId = ctx.Request.RouteValues["orgId"] as string ?? "";
            if (!OrgIdValidator.IsValid(orgId))
                return OutboxRouteTarget.Fail(Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400));
            var m = await EnsureOrgUpToDateAsync(orgId, ctx.RequestAborted).ConfigureAwait(false);
            return m is not null
                ? OutboxRouteTarget.Of(m.Engine)
                : OutboxRouteTarget.Fail(Results.Json(new { ok = false, error = $"Org '{orgId}' not found." }, statusCode: 404));
        }, serverSecurity);

        if (clusterMode == "rendezvous")
        {
            app.MapPost("/internal/orgs/{orgId}/deliver", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
            {
                if (!string.IsNullOrWhiteSpace(clusterSecret))
                {
                    var provided = ctx.Request.Headers["X-AutoOrg-Cluster-Secret"].FirstOrDefault();
                    if (!ServerSecurityPolicy.FixedTimeEquals(provided, clusterSecret))
                        return Results.Json(new { ok = false, error = "Invalid or missing X-AutoOrg-Cluster-Secret." }, statusCode: 401);
                }
                if (!OrgIdValidator.IsValid(orgId))
                    return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);

                var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
                if (m is null) return Results.NotFound(new { ok = false, error = $"Org '{orgId}' not found." });
                string? proofScope = ctx.Request.Query["proofScope"];
                if (proofScope != (m.Record.RequiresFreshState ? m.Incarnation : null))
                    return Results.Json(new { ok = false, error = "Internal delivery belongs to a different deployment." }, statusCode: 409);
                if (!string.Equals(m.Status, "active", StringComparison.OrdinalIgnoreCase))
                    return Results.Json(new { ok = false, error = $"Org '{orgId}' is currently {m.Status}." }, statusCode: 503);

                using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                var rawBody = await reader.ReadToEndAsync(reqCt);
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
                    await ClusterDeliverHop.RunAsync(m.Engine, m.Inbox, new OrgEnvelope(envId, corrId, sender, target, msgType, payload), payload, obj,
                        ctx, ownerCascade, app.Lifetime.ApplicationStopping, app.Logger);
                }
                catch (IngressBackpressureException ex)
                {
                    ctx.Response.Headers["X-AutoOrg-Executed-Pod"] = options.PodIp;
                    return ServerJsonHelpers.Backpressure(ctx, ex, corrId, orgId);
                }
                catch (OrgSecurityViolationException ex)
                {
                    if (ex is ToolBudgetExceededException)
                        ctx.Response.Headers["X-AutoOrg-Outcome"] = InboxOutcome.BudgetExceeded;
                    return Results.Json(new { ok = false, error = ex.Message, orgId, correlationId = corrId }, statusCode: 422);
                }
                // A payload its declared types can't hold (e.g. an Int beyond int32) is the client's error.
                catch (OrgValueTypeException ex)
                {
                    return Results.Json(new { ok = false, code = "invalid_payload", error = ex.Message, orgId, correlationId = corrId }, statusCode: 400);
                }
                catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out var retryAfter))
                {
                    app.Logger.LogWarning(ex, "Transient store error on internal delivery for orgId={OrgId} correlationId={CorrelationId} envelopeId={EnvelopeId} target={Target} msgType={MsgType}",
                        orgId, corrId, envId, target, msgType);
                    ctx.Response.Headers["X-AutoOrg-Executed-Pod"] = options.PodIp;
                    return StoreErrorHttp.UnavailableResult(ctx, retryAfter, corrId, orgId);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !reqCt.IsCancellationRequested)
                {
                    app.Logger.LogError(ex, "Unhandled internal delivery error for orgId={OrgId} correlationId={CorrelationId} envelopeId={EnvelopeId} target={Target} msgType={MsgType}",
                        orgId, corrId, envId, target, msgType);
                    ctx.Response.Headers["X-AutoOrg-Executed-Pod"] = options.PodIp;
                    return Results.Json(new
                    {
                        ok = false,
                        code = "internal_error",
                        error = "Internal server error.",
                        orgId,
                        correlationId = corrId,
                        envelopeId = envId,
                        executedPod = options.PodIp
                    }, statusCode: 500);
                }
                ctx.Response.Headers["X-AutoOrg-Executed-Pod"] = options.PodIp;
                return Results.Json(new { ok = true, orgId, executedPod = options.PodIp, executedPodName = options.PodName });
            });
        }

        app.MapGet("/v1/orgs/{orgId}/state", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
            if (m is null) return Results.NotFound(new { error = $"Org '{orgId}' not found." });
            await CurrentAsync(m, reqCt);
            return Results.Json(m.Engine.GetAllActorStates());
        });

        app.MapGet("/v1/orgs/{orgId}/state/{actor}/keys", async (string orgId, string actor, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
            if (m is null) return Results.NotFound(new { error = $"Org '{orgId}' not found." });
            await CurrentAsync(m, reqCt);
            return MissionHost.QueryActorKeys(ctx, m.Engine, actor);
        });

        app.MapGet("/v1/orgs/{orgId}/state/{actor}/{key}", async (string orgId, string actor, string key, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
            if (m is null) return Results.NotFound(new { error = $"Org '{orgId}' not found." });
            var decl = m.Engine.ActiveBundle.Spec.Actors.FirstOrDefault(a => a.Name == actor);
            if (decl is null) return Results.NotFound(new { error = $"Unknown actor '{actor}'." });
            if (m.Engine.ActorStore.IsDistributed)
            {
                var persisted = await m.Engine.ActorStore.LoadOneAsync(actor, key, decl, reqCt);
                if (persisted is null) return Results.NotFound(new { error = $"No state for {actor}::{key}." });
                return Results.Json(new { orgId, actor, key, fields = persisted.State.SnapshotForSerialization(), processedCount = persisted.State.ProcessedEnvelopeIds.Count });
            }
            var st = m.Engine.GetActorState(actor, key);
            return st is null ? Results.NotFound(new { error = $"No state for {actor}::{key}." }) : Results.Json(new { orgId, actor, key, fields = st });
        });

        app.MapGet("/v1/orgs/{orgId}/memories/{storeName}", async (string orgId, string storeName, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
            if (m is null) return Results.NotFound(new { error = $"Org '{orgId}' not found." });
            if (!m.Engine.ActiveBundle.Spec.Memories.Any(mem => mem.Name == storeName))
                return Results.NotFound(new { error = $"Unknown memory store '{storeName}'." });
            return Results.Json(OrgFabricEngine.MemorySnapshot(m.Engine.Memory, storeName, orgId));
        });

        app.MapPost("/v1/orgs/{orgId}/memories/{storeName}/curate", async (string orgId, string storeName, HttpContext ctx, CancellationToken reqCt) =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var rawBody = await reader.ReadToEndAsync(reqCt);
            if (!serverSecurity.AuthorizeControlPlaneMutation(ctx))
                return Results.Json(new { ok = false, error = ServerSecurityPolicy.AdminUnauthorizedError }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
            if (m is null) return Results.NotFound(new { error = $"Org '{orgId}' not found." });
            if (!m.Engine.ActiveBundle.Spec.Memories.Any(mem => mem.Name == storeName))
                return Results.NotFound(new { error = $"Unknown memory store '{storeName}'." });
            if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var obj, out var parseErr))
                return Results.Json(new { ok = false, error = parseErr }, statusCode: 400);

            var action = (obj!["action"]?.GetValue<string>() ?? "promote").ToLowerInvariant();
            if (MemoryCuration.Apply(m.Engine.Memory, storeName, "ServerCurator", obj, action, out var count) is { } error)
                return error;
            m.Engine.BroadcastMemorySnapshot(storeName, "curator");
            return Results.Json(new { ok = true, orgId, storeName, action, promoted = count });
        });

        app.MapGet("/v1/orgs/{orgId}/flights", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
            return m is null ? Results.NotFound(new { error = $"Org '{orgId}' not found." }) : MissionHost.QueryFlights(ctx, m.Engine);
        });

        app.MapGet("/v1/orgs/{orgId}/correlations", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
            return m is null ? Results.NotFound(new { error = $"Org '{orgId}' not found." }) : MissionHost.QueryCorrelations(ctx, m.Engine);
        });

        app.MapGet("/v1/orgs/{orgId}/telemetry", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
            return m is null ? Results.NotFound(new { error = $"Org '{orgId}' not found." }) : Results.Json(m.Engine.GetTelemetrySnapshot());
        });

        // Cross-org & per-org Role Task Inbox
        app.MapGet("/v1/role-tasks/pending", async (HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            var allPending = new List<object>();
            foreach (var m in mounted.Values)
            {
                foreach (var p in m.RoleTaskBroker.GetPending())
                    allPending.Add(new { orgId = m.OrgId, p.TaskId, p.CorrelationId, p.ActorName, p.RoleName, p.TaskName, p.BoundHash, p.ContextArgs, p.Schema, p.ActorStateSnapshot });
                if (m.DeferredInbox is not null)
                {
                    foreach (var p in await m.DeferredInbox.ListAsync(reqCt).ConfigureAwait(false))
                        allPending.Add(new { orgId = m.OrgId, p.TaskId, p.CorrelationId, p.ActorName, p.ActorKey, p.RoleName, p.TaskName, p.BoundHash, p.ContextArgs, p.Schema, p.ActorStateSnapshot, p.RequestedAt, p.ExpiresAt, p.Resolving });
                }
                if (m.WebhookBroker is not null)
                {
                    foreach (var p in m.WebhookBroker.ListPending())
                        allPending.Add(new { orgId = m.OrgId, taskId = p.GateId, p.CorrelationId, p.ActorName, p.ActorKey, p.RoleName, p.TaskName, p.BoundHash, p.ContextArgs, p.Schema, p.ActorStateSnapshot, p.ExpiresAt });
                }
            }
            return Results.Json(new { pending = allPending });
        });

        app.MapGet("/v1/orgs/{orgId}/role-tasks/pending", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
            if (m is null) return Results.NotFound(new { error = $"Org '{orgId}' not found." });
            if (m.WebhookBroker is not null)
            {
                return Results.Json(new
                {
                    orgId,
                    mode = "webhook",
                    pending = m.WebhookBroker.ListPending().Select(p => new
                    {
                        taskId = p.GateId, p.CorrelationId, p.ActorName, p.ActorKey, p.RoleName, p.TaskName, p.BoundHash, p.ContextArgs, p.Schema, p.ActorStateSnapshot, p.ExpiresAt
                    })
                });
            }
            if (m.DeferredInbox is not null)
            {
                var parked = await m.DeferredInbox.ListAsync(reqCt).ConfigureAwait(false);
                return Results.Json(new
                {
                    orgId,
                    mode = "deferred",
                    pending = parked.Select(p => new
                    {
                        p.TaskId, p.CorrelationId, p.ActorName, p.ActorKey, p.RoleName, p.TaskName, p.BoundHash, p.ContextArgs, p.Schema, p.ActorStateSnapshot, p.RequestedAt, p.ExpiresAt, p.Resolving
                    })
                });
            }
            return Results.Json(new { orgId, pending = m.RoleTaskBroker.GetPending() });
        });

        app.MapPost("/v1/orgs/{orgId}/role-tasks/{taskId}/respond", async (string orgId, string taskId, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { resolved = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
            if (m is null) return Results.NotFound(new { error = $"Org '{orgId}' not found." });

            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var rawBody = await reader.ReadToEndAsync(reqCt);
            if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var obj, out var parseErr))
                return Results.Json(new { resolved = false, error = parseErr }, statusCode: 400);

            string principal = obj!["principal"]?.GetValue<string>() is { Length: > 0 } p ? p : "operator@local";
            string? reason = obj["reason"]?.GetValue<string>();
            string sig = obj["signatureHex"]?.GetValue<string>() ?? "";
            var rawResponse = RoleTaskResponseBinding.ReadResponseObject(obj);
            var expiresAtUnix = RoleTaskResponseBinding.ExpiresAt(obj);
            var sec = serverSecurity;

            if (m.RoleTaskVerifier is null)
            {
                var denied = sec.UnsignedRoleTaskFailure(ctx);
                if (denied is not null)
                    return denied;
            }

            if (m.DeferredInbox is not null && m.RoleTaskBroker.GetPending().All(x => x.TaskId != taskId))
            {
                return await m.DeferredInbox.RespondAsync(
                    m.Engine, taskId, rawResponse, principal, reason, sig, expiresAtUnix, m.RoleTaskVerifier, sec, ctx, options.PodIp, reqCt);
            }

            var pendingUi = m.RoleTaskBroker.GetPending().FirstOrDefault(x => x.TaskId == taskId);
            if (pendingUi is null) return Results.NotFound(new { resolved = false, error = "Pending role task not found." });
            var activeSpec = m.Engine.ActiveBundle.Spec;
            var taskDecl = activeSpec.RoleTaskDecls.FirstOrDefault(t => t.Name == pendingUi.TaskName);
            if (taskDecl is null)
                return Results.Json(new { resolved = false, error = $"Unknown task '{pendingUi.TaskName}'." }, statusCode: 400);
            if (!RoleTaskCodec.TryValidateResponse(activeSpec, taskDecl, rawResponse, out var validated, out var verr))
                return Results.Json(new { resolved = false, error = verr }, statusCode: 400);
            var respSha = RoleTaskCodec.ComputeResponseSha256(taskDecl, validated);
            var suppliedSha = obj["responseSha256"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(suppliedSha) && !string.Equals(suppliedSha, respSha, StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { resolved = false, error = "Response payload does not match responseSha256." }, statusCode: 400);
            if (sec.JwtEnabled && ctx.User.Identity?.IsAuthenticated == true && string.IsNullOrWhiteSpace(sig))
            {
                if (!sec.TryAuthorizeJwtRoleTask(ctx, pendingUi.RoleName, out var jwtPrincipal, out var jwtErr))
                    return Results.Json(new { resolved = false, error = jwtErr }, statusCode: 403);
                principal = jwtPrincipal;
            }
            else if (m.RoleTaskVerifier is not null)
            {
                var submission = new SignedRoleTaskResponse(
                    pendingUi.CorrelationId, pendingUi.ActorName, pendingUi.ActorKey, pendingUi.RoleName, pendingUi.TaskName,
                    pendingUi.BoundHash, taskId, principal, validated, respSha, expiresAtUnix, sig, reason);
                if (!m.RoleTaskVerifier.TryAccept(submission, out var err, out var reused))
                    return Results.Json(new { resolved = false, error = err }, statusCode: reused ? 409 : 403);
            }
            else if (sec.JwtEnabled)
            {
                return Results.Json(new { resolved = false, error = "Bearer JWT authentication is required." }, statusCode: 401);
            }

            bool ok = m.RoleTaskBroker.TryResolve(taskId, validated, principal, reason);
            return ok ? Results.Json(new { resolved = true, applied = true, taskId, response = validated }) : Results.NotFound(new { resolved = false, applied = false });
        });

        app.MapPost("/v1/orgs/{orgId}/role-tasks/callback", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { resolved = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
            if (m is null) return Results.NotFound(new { resolved = false, error = $"Org '{orgId}' not found." });
            if (m.WebhookBroker is null)
                return Results.Json(new { resolved = false, error = "Webhook role task broker is not enabled for this org." }, statusCode: 400);

            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var rawBody = await reader.ReadToEndAsync(reqCt);
            if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var obj, out var parseErr))
                return Results.Json(new { resolved = false, error = parseErr }, statusCode: 400);
            string principal = obj!["principal"]?.GetValue<string>() ?? obj["principalId"]?.GetValue<string>() ?? "";
            string? reason = obj["reason"]?.GetValue<string>();
            string sig = obj["signatureHex"]?.GetValue<string>() ?? "";
            return WebhookRoleTaskResponses.SubmitWebhookResponse(m.WebhookBroker, m.Engine.ActiveBundle.Spec, null, obj, principal, reason, sig);
        });

        // ==================== OPENAPI 3.1.0 & INTERACTIVE DOCS ====================
        app.MapGet("/openapi.json", async (HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            var orgs = await registry.ListAsync(reqCt);
            return Results.Content(
                ServerOpenApi.BuildControlPlaneJson(options, orgs),
                "application/json; charset=utf-8");
        });

        app.MapGet("/docs", (HttpContext ctx) =>
            !serverSecurity.AuthorizeRead(ctx)
                ? Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401)
                : Results.Content(
                    ServerOpenApi.BuildDocsHtml("aorg-server — Multi-Org Control Plane", "/openapi.json"),
                    "text/html; charset=utf-8"));

        app.MapGet("/v1/orgs/{orgId}/openapi.json", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
            if (m is null) return Results.NotFound(new { error = $"Org '{orgId}' not found." });
            return Results.Content(
                ServerOpenApi.BuildApplianceJson(m.Engine.ActiveBundle.Spec, m.Engine.ActiveBundle, options, isOrleans: false, orgIdPrefix: orgId, inboxEnabled: m.Inbox is not null),
                "application/json; charset=utf-8");
        });

        app.MapGet("/v1/orgs/{orgId}/docs", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
        {
            if (!serverSecurity.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            if (!OrgIdValidator.IsValid(orgId))
                return Results.Json(new { ok = false, error = $"Invalid orgId '{orgId}'." }, statusCode: 400);
            var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
            if (m is null) return Results.NotFound(new { error = $"Org '{orgId}' not found." });
            return Results.Content(
                ServerOpenApi.BuildDocsHtml($"aorg-server — {m.Engine.ActiveBundle.Spec.Name} ({orgId})", $"/v1/orgs/{Uri.EscapeDataString(orgId)}/openapi.json"),
                "text/html; charset=utf-8");
        });

        app.MapPost("/v1/verify", async (HttpContext ctx) =>
        {
            if (!serverSecurity.AuthorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            var root = doc.RootElement;
            var aorgSource = root.TryGetProperty("aorgSource", out var srcEl) && srcEl.ValueKind == JsonValueKind.String ? srcEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(aorgSource))
                return Results.Json(new { ok = false, stage = "parse", error = "Missing 'aorgSource'." }, statusCode: 400);

            var parseSw = Stopwatch.StartNew();
            OrgSpec spec;
            try
            {
                spec = AorgParser.ParseSelfContained(aorgSource);
                parseSw.Stop();
            }
            catch (Exception ex)
            {
                parseSw.Stop();
                return Results.Json(new
                {
                    ok = false,
                    failedStage = "parse",
                    parse = new { ok = false, elapsedMs = Math.Round(parseSw.Elapsed.TotalMilliseconds, 2), error = ex.Message }
                });
            }

            var parseSummary = new
            {
                ok = true,
                elapsedMs = Math.Round(parseSw.Elapsed.TotalMilliseconds, 2),
                orgName = spec.Name,
                orgVersion = spec.Version,
                actors = spec.Actors.Count,
                agents = spec.Agents.Count,
                judges = spec.Judges.Count,
                decisions = spec.Decisions.Count,
                tools = spec.Tools.Count,
                roles = spec.Roles.Count,
                domains = spec.Domains.Count,
                policies = spec.Policies.Count,
                messages = spec.Messages.Count,
                verifies = spec.Verifications.Count
            };

            var emptyConfig = new OrgRuntimeConfig(
                new Dictionary<string, ModelTierBinding>(),
                new Dictionary<string, DecisionTierBinding>());
            var topology = OrgTopologyBuilder.BuildTopology(spec, emptyConfig, null);
            var staticSw = Stopwatch.StartNew();
            var diags = StaticAnalyzer.Analyze(spec);
            staticSw.Stop();
            var errors = diags.Where(d => d.Severity == "ERROR").Select(d => new { code = d.Code, severity = d.Severity, message = d.Message }).ToArray();
            var warnings = diags.Where(d => d.Severity != "ERROR").Select(d => new { code = d.Code, severity = d.Severity, message = d.Message }).ToArray();
            var staticSummary = new
            {
                ok = errors.Length == 0,
                elapsedMs = Math.Round(staticSw.Elapsed.TotalMilliseconds, 2),
                errorCount = errors.Length,
                warningCount = warnings.Length,
                errors,
                warnings
            };
            if (errors.Length > 0)
            {
                return Results.Json(new
                {
                    ok = false,
                    failedStage = "static",
                    parse = parseSummary,
                    staticAnalysis = staticSummary,
                    topology
                });
            }

            var verifySw = Stopwatch.StartNew();
            long totalStates = 0, totalTransitions = 0;
            bool allPassed = true;
            var blocks = new List<object>();
            foreach (var v in spec.Verifications)
            {
                var rep = OrgModelChecker.Verify(spec, v, maxStates: 50_000);
                totalStates += rep.ExploredStates;
                totalTransitions += rep.TransitionsExplored;
                if (!rep.Passed) allPassed = false;
                var trace = rep.CounterexampleTrace?.Take(30).Select(step => new
                {
                    node = step.Node,
                    action = step.Action,
                    consumed = step.Consumed,
                    changes = step.Changes
                }).ToArray();
                blocks.Add(new
                {
                    verifyName = rep.VerifyName,
                    passed = rep.Passed,
                    exploredStates = rep.ExploredStates,
                    transitionsExplored = rep.TransitionsExplored,
                    elapsedMs = rep.ElapsedMs,
                    violatedProperty = rep.ViolatedProperty,
                    failureKind = rep.FailureKind,
                    coverage = rep.Coverage is not { } c ? null : new
                    {
                        handlersTotal = c.HandlersTotal,
                        handlersCompleted = c.HandlersCompleted,
                        branchesTotal = c.BranchesTotal,
                        branchesTaken = c.BranchesTaken,
                        decisionRowsTotal = c.DecisionRowsTotal,
                        decisionRowsHit = c.DecisionRowsHit,
                        vacuousInvariants = c.VacuousInvariants
                    },
                    counterexampleTrace = trace
                });
            }
            verifySw.Stop();
            var verifySummary = new
            {
                ok = allPassed,
                elapsedMs = Math.Round(verifySw.Elapsed.TotalMilliseconds, 2),
                blocksCount = blocks.Count,
                totalStates,
                totalTransitions,
                blocks
            };

            var sealSw = Stopwatch.StartNew();
            var bundle = OrgBundle.Build(spec, aorgSource);
            sealSw.Stop();
            var sealSummary = new
            {
                ok = allPassed,
                elapsedMs = Math.Round(sealSw.Elapsed.TotalMilliseconds, 2),
                lawSha256 = bundle.LawSha256,
                contractSha256 = bundle.ContractSha256
            };

            return Results.Json(new
            {
                ok = allPassed,
                failedStage = allPassed ? null : "verify",
                parse = parseSummary,
                staticAnalysis = staticSummary,
                modelCheck = verifySummary,
                seal = sealSummary,
                topology
            });
        });

        // ==================== MULTI-ORG SANDBOX API + VISUALIZER DASHBOARD (/ui) ====================
        SandboxHttp.MapPerOrg(
            app,
            async (orgId, reqCt) =>
            {
                if (!OrgIdValidator.IsValid(orgId)) return null;
                var m = await EnsureOrgUpToDateAsync(orgId, reqCt).ConfigureAwait(false);
                return m?.Engine.Sandboxes;
            },
            serverSecurity.AuthorizeRead,
            serverSecurity.AuthorizeControlPlaneMutation);

        if (options.EnableUi)
        {
            serverSecurity.MapUiLogin(app);
            MissionHost.Map(app, "control", clusterMode, hosted is null ? options.PodIp : null,
                hosted is not null ? ["orgs", "topology", "roleTasks", "state", "stateKeys", "flights", "correlations", "telemetry", "memories", "stream"] :
                ["orgs", "topology", "ring", "health", "lifecycle", "verify", "roleTasks", "state", "stateKeys", "flights", "correlations", "telemetry", "memories", "stream", "sandboxes",
                    .. inboxEnabled ? new[] { "inbox" } : Array.Empty<string>(),
                    .. KubernetesScale.MapIfConfigured(app, serverSecurity)], serverSecurity.AuthorizeRead,
                    serverSecurity.HasAdminApiKey ? "/ui/login" : null,
                    authorizeMutation: serverSecurity.AuthorizeControlPlaneMutation);
            app.MapGet("/ui", (HttpContext ctx) =>
                serverSecurity.ReadAuthRequired && !serverSecurity.AuthorizeRead(ctx)
                    ? Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401)
                    : Results.Content(MultiOrgDashboardHtml, "text/html; charset=utf-8"));

            app.MapGet("/api/orgs/{orgId}/topology", async (string orgId, HttpContext ctx, CancellationToken reqCt) =>
            {
                if (!serverSecurity.AuthorizeRead(ctx))
                    return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
                var m = await EnsureOrgUpToDateAsync(orgId, reqCt);
                if (m is null) return Results.NotFound(new { error = $"Org '{orgId}' not found." });
                await CurrentAsync(m, reqCt);
                var bundle = m.Engine.ActiveBundle;
                var topology = OrgTopologyBuilder.BuildTopology(bundle.Spec, m.Config, null);
                return Results.Json(new
                {
                    orgId, m.Generation, m.Status, topology,
                    bundle = OrgTopologyBuilder.BuildBundleEvidence(bundle),
                    actorStates = m.Engine.GetAllActorStates(),
                    pendingRoleTasks = m.RoleTaskBroker.GetPending(),
                    flights = m.Engine.FlightLog.TakeLast(50)
                });
            });

            app.MapGet("/", (HttpContext ctx) =>
                serverSecurity.ReadAuthRequired && !serverSecurity.AuthorizeRead(ctx)
                    ? Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401)
                    : Results.Redirect("/ui"));
        }

        if (hosted is not null) HostedMcp.Map(app);

        disposables.Add(new ActionDisposable(() =>
        {
            foreach (var m in mounted.Values)
            {
                try { m.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            }
            foreach (var g in mountLocks.Values) g.Dispose();
            foreach (var s in inboxStores.Values)
                if (s.IsValueCreated && s.Value is IDisposable d) d.Dispose();
            lock (ownerGate) owner?.Dispose();
        }));

        var built = new BuiltApplianceServer
        {
            App = app,
            Engine = null,
            RoleTaskBroker = new InteractiveRoleTaskBroker { InteractiveMode = false },
            Router = router
        };
        foreach (var d in disposables) built.TrackDisposable(d);
        return built;
    }

    internal static (OrgBundle Bundle, string RawAorg) ParseBundleFromRequest(JsonObject obj, ProofPolicy serverMinPolicy, ProofTrustOptions proofTrust)
    {
        var policyRaw = obj["proofPolicy"]?.GetValue<string>();
        var requested = policyRaw?.ToLowerInvariant() switch
        {
            "unsafe" => ProofPolicy.UnsafeUnverified,
            "dev" or "dev_bfs" => ProofPolicy.DevBfs,
            "strict" or "strict_formal" or "production" => ProofPolicy.StrictFormal,
            _ => serverMinPolicy
        };
        // Never allow a caller to weaken the server's configured --proof-policy!
        var policy = (ProofPolicy)Math.Max((int)serverMinPolicy, (int)requested);

        var bundleJson = obj["bundleJson"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(bundleJson))
        {
            var b = OrgBundle.FromManifestJson(bundleJson, policy, proofTrust);
            return (b, obj["aorgSource"]?.GetValue<string>() ?? "");
        }

        if (policy >= ProofPolicy.StrictFormal)
            throw new InvalidOperationException(
                "Server is running with strict/production proof policy: deploy a pre-sealed 'bundleJson' built by 'aorg build' (signed with --sign-key, or re-verified on load) instead of raw 'aorgSource'.");

        var aorgSource = obj["aorgSource"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(aorgSource))
            throw new ArgumentException("Request must provide either 'aorgSource' or 'bundleJson'.");

        var spec = AorgParser.ParseSelfContained(aorgSource);
        if (spec.Assurance is not null)
            throw new InvalidOperationException("An assurance declaration requires a pre-sealed 'bundleJson' from `aorg build`, not raw 'aorgSource'.");
        var diags = StaticAnalyzer.Analyze(spec);
        var errors = diags.Where(d => string.Equals(d.Severity, "Error", StringComparison.OrdinalIgnoreCase)).ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException("Static analysis failed:\n" + string.Join("\n", errors.Select(e => $"  {e.Code}: {e.Message}")));

        var verifiedProps = new List<string>();
        int totalStates = 0, totalTransitions = 0;
        foreach (var v in spec.Verifications)
        {
            var rep = OrgModelChecker.Verify(spec, v);
            if (!rep.Passed)
                throw new InvalidOperationException($"Verification '{v.Name}' failed: {rep.ViolatedProperty ?? "invariant violated"}");
            totalStates += rep.ExploredStates;
            totalTransitions += rep.TransitionsExplored;
            verifiedProps.AddRange(ProofCertifier.BoundedResults(v, rep)
                .Where(p => p.Result == ProofPropertyResults.Proved).Select(p => p.Name));
        }

        var attest = new ProofAttestation("dev_bfs", true, Math.Max(1, totalStates), Math.Max(1, totalTransitions), verifiedProps, "aorg-server/2.1-api");
        return (OrgBundle.Build(spec, aorgSource, attest), aorgSource);
    }

    private static void ValidateApiModeBindings(OrgBindingsConfig parsed, string? baseDir)
    {
        if (parsed.McpServer is not null)
            throw new UnauthorizedAccessException(
                "[mcp_server] is not supported in --mode api; expose MCP tools from an appliance (`--mode appliance`).");
        if (parsed.Ingress is not null)
            throw new UnauthorizedAccessException(
                "[ingress] cannot be set in deployed bindings; configure ingress limits in the server's --bindings file.");
        if (parsed.Server is { } srv)
        {
            var hostOnlyKeys = new (string Key, string? Value)[]
            {
                ("admin_api_key", srv.AdminApiKey),
                ("admin_role", srv.AdminRole),
                ("oidc_authority", srv.OidcAuthority),
                ("oidc_audience", srv.OidcAudience),
                ("jwt_hmac_secret", srv.JwtHmacSecret),
                ("jwt_issuer", srv.JwtIssuer),
                ("jwt_audience", srv.JwtAudience)
            }.Where(k => !string.IsNullOrWhiteSpace(k.Value)).Select(k => k.Key).ToList();
            if (hostOnlyKeys.Count > 0)
                throw new UnauthorizedAccessException(
                    $"[server] {string.Join(", ", hostOnlyKeys)} cannot be set in deployed bindings; configure host credentials in the server's --bindings file.");
        }

        var baseRoot = Path.GetFullPath(baseDir ?? Directory.GetCurrentDirectory());
        var rootWithSep = baseRoot.EndsWith(Path.DirectorySeparatorChar) ? baseRoot : baseRoot + Path.DirectorySeparatorChar;
        foreach (var (name, ext) in parsed.ExternBindings)
        {
            if (!string.Equals(ext.Backend, "wasm", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrWhiteSpace(ext.ModulePath))
                throw new OrgBindingsValidationException($"[externs.{name}] wasm backend requires 'module'.");
            if (Path.IsPathRooted(ext.ModulePath))
                throw new UnauthorizedAccessException($"[externs.{name}] wasm module path cannot be absolute in API mode.");
            var full = Path.GetFullPath(Path.Combine(baseRoot, ext.ModulePath));
            if (!full.StartsWith(rootWithSep, StringComparison.Ordinal))
                throw new UnauthorizedAccessException($"[externs.{name}] wasm module path escapes server base directory.");
        }
    }

    private static readonly HashSet<string> HostOnlyEnvironmentVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "FOUNDRY_API_KEY"
    };

    private static OrgBindingsConfig ParseDeployedBindings(string toml)
    {
        var parsed = OrgBindingsLoader.Parse(toml, fallbackEnv: null, blockedEnvironmentVariables: HostOnlyEnvironmentVariables);
        if (parsed.Providers.TryGetValue("foundry", out var foundry) && foundry.ContainsKey("api_key"))
            throw new UnauthorizedAccessException(
                "[foundry].api_key cannot be set in deployed bindings; configure FOUNDRY_API_KEY and FOUNDRY_ENDPOINT on the server.");
        return parsed;
    }

    private static OrgRuntimeConfig ToFoundryConfig(OrgBindingsConfig parsed, OrgSpec spec, string? baseDir)
        => OrgRuntimeConfig.FromParsed(parsed, spec, baseDir);

    private const string MultiOrgDashboardHtml = """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <title>aorg-server · Multi-Org Control Plane</title>
          <style>
            body { font-family: ui-sans-serif, system-ui, sans-serif; background: #0b1020; color: #e2e8f0; margin: 0; padding: 24px; }
            h1 { margin: 0 0 8px; font-size: 22px; }
            .sub { color: #94a3b8; margin-bottom: 20px; font-size: 13px; }
            .grid { display: grid; grid-template-columns: 1fr 1fr; gap: 16px; }
            .card { background: #131b31; border: 1px solid #24304f; border-radius: 10px; padding: 16px; }
            table { width: 100%; border-collapse: collapse; font-size: 13px; }
            th, td { text-align: left; padding: 8px; border-bottom: 1px solid #1e293b; }
            .badge { padding: 2px 8px; border-radius: 999px; font-size: 11px; background: #1e3a5f; color: #7dd3fc; }
            .paused { background: #4c1d24; color: #fca5a5; }
            button { background: #2563eb; color: #fff; border: 0; border-radius: 6px; padding: 5px 10px; cursor: pointer; font-size: 12px; margin-right: 4px; }
            button.sec { background: #334155; }
            pre { background: #090e1a; padding: 12px; border-radius: 8px; overflow: auto; max-height: 360px; font-size: 12px; }
          </style>
        </head>
        <body>
          <h1>aorg-server · Multi-Org Control Plane</h1>
          <div class="sub">Deployed organizations, live generation fencing, and cross-org role task inbox</div>
          <div class="grid">
            <div class="card">
              <h3>Deployed Organizations <button class="sec" onclick="refresh()">Refresh</button></h3>
              <table><thead><tr><th>Org ID</th><th>Name / Ver</th><th>Gen</th><th>Status</th><th>Actions</th></tr></thead><tbody id="orgs"></tbody></table>
            </div>
            <div class="card">
              <h3>Cross-Org Role Task Inbox</h3>
              <table><thead><tr><th>Org</th><th>Task / Role</th><th>Correlation</th><th>Respond</th></tr></thead><tbody id="role-tasks"></tbody></table>
            </div>
          </div>
          <div class="card" style="margin-top:16px">
            <h3 id="inspectTitle">Organization Inspector</h3>
            <pre id="inspect">Select an organization above to inspect topology, actor state, and flights.</pre>
          </div>
          <script>
            function tdText(text, bold) {
              const td = document.createElement('td');
              if (bold) { const b = document.createElement('b'); b.textContent = text; td.appendChild(b); }
              else td.textContent = text;
              return td;
            }
            function mkBtn(label, cls, fn) {
              const b = document.createElement('button');
              if (cls) b.className = cls;
              b.textContent = label;
              b.addEventListener('click', fn);
              return b;
            }
            async function refresh() {
              const oRes = await fetch('/v1/orgs'); const oData = await oRes.json();
              const orgsBody = document.getElementById('orgs');
              orgsBody.replaceChildren();
              const orgList = oData.orgs || [];
              if (orgList.length === 0) {
                const tr = document.createElement('tr');
                const td = document.createElement('td'); td.colSpan = 5;
                td.textContent = 'No organizations deployed yet. POST /v1/orgs/{orgId}/deploy';
                tr.appendChild(td); orgsBody.appendChild(tr);
              } else {
                for (const o of orgList) {
                  const tr = document.createElement('tr');
                  tr.appendChild(tdText(String(o.orgId), true));
                  tr.appendChild(tdText(`${o.orgName} v${o.orgVersion}`));
                  tr.appendChild(tdText(`#${o.generation}`));
                  const stTd = document.createElement('td');
                  const badge = document.createElement('span');
                  badge.className = 'badge' + (o.status === 'paused' ? ' paused' : '');
                  badge.textContent = String(o.status);
                  stTd.appendChild(badge); tr.appendChild(stTd);
                  const actTd = document.createElement('td');
                  actTd.appendChild(mkBtn('Inspect', 'sec', () => inspectOrg(o.orgId)));
                  actTd.appendChild(mkBtn(o.status === 'paused' ? 'Resume' : 'Pause', 'sec', () => toggle(o.orgId, o.status)));
                  tr.appendChild(actTd);
                  orgsBody.appendChild(tr);
                }
              }

              const aRes = await fetch('/v1/role-tasks/pending'); const aData = await aRes.json();
              const appBody = document.getElementById('role-tasks');
              appBody.replaceChildren();
              const pend = aData.pending || [];
              if (pend.length === 0) {
                const tr = document.createElement('tr');
                const td = document.createElement('td'); td.colSpan = 4;
                td.textContent = 'No pending role tasks.';
                tr.appendChild(td); appBody.appendChild(tr);
              } else {
                for (const p of pend) {
                  const tr = document.createElement('tr');
                  tr.appendChild(tdText(String(p.orgId)));
                  tr.appendChild(tdText(`${p.taskName || p.actorName} (${p.roleName})`));
                  tr.appendChild(tdText(String(p.correlationId)));
                  const decTd = document.createElement('td');
                  const fields = (p.schema && p.schema.responseFields) || [{ name: 'approved', type: 'Bool', optional: false }];
                  const req = fields.filter(f => !f.optional);
                  if (req.length === 1 && req[0].type === 'Bool') {
                    const bn = req[0].name;
                    decTd.appendChild(mkBtn('Approve', '', () => respond(p.orgId, p.taskId, { [bn]: true })));
                    decTd.appendChild(mkBtn('Reject', 'sec', () => respond(p.orgId, p.taskId, { [bn]: false })));
                  } else if (req.length === 1 && Array.isArray(req[0].options)) {
                    for (const opt of req[0].options.slice(0, 4))
                      decTd.appendChild(mkBtn(opt, 'sec', () => respond(p.orgId, p.taskId, { [req[0].name]: opt })));
                  } else {
                    decTd.appendChild(mkBtn('Open Inbox', 'sec', () => { location.href = '/ui/#inbox?org=' + encodeURIComponent(p.orgId); }));
                  }
                  tr.appendChild(decTd);
                  appBody.appendChild(tr);
                }
              }
            }
            async function inspectOrg(id) {
              document.getElementById('inspectTitle').textContent = 'Inspector: ' + id;
              const r = await fetch('/api/orgs/' + encodeURIComponent(id) + '/topology');
              document.getElementById('inspect').textContent = JSON.stringify(await r.json(), null, 2);
            }
            async function toggle(id, status) {
              await fetch('/v1/orgs/' + encodeURIComponent(id) + '/' + (status === 'paused' ? 'resume' : 'pause'), { method: 'POST' });
              refresh();
            }
            async function respond(orgId, taskId, response) {
              await fetch('/v1/orgs/' + encodeURIComponent(orgId) + '/role-tasks/' + encodeURIComponent(taskId) + '/respond', {
                method: 'POST', headers: {'Content-Type':'application/json'}, body: JSON.stringify({ response })
              });
              refresh();
            }
            refresh(); setInterval(refresh, 4000);
          </script>
        </body>
        </html>
        """;
}
