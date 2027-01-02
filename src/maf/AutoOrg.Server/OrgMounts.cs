using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Visualizer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AutoOrg.Server;

/// <summary>One deployment this host runs. It is replaced when its bindings change, and upgraded in place when only its program does.</summary>
internal sealed class MountedOrg : ServedOrg, IAsyncDisposable
{
    private string _status = "active";

    public new required string OrgId
    {
        get => base.OrgId!;
        init => base.OrgId = value;
    }

    /// <summary>The deployment incarnation this mount serves (<see cref="OrgDeploymentRecord.InboxScope"/>); a redeploy after delete is a new one.</summary>
    public required string Incarnation { get; init; }
    public long Generation { get; set; }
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
    public required OrgRuntimeConfig Config { get; init; }
    /// <summary>The desktop connections this mount was built with.</summary>
    public string? Connections { get; set; }
    private Action? _detachStream;
    public void AttachStream(MissionStream? stream) => _detachStream = stream?.Attach(OrgId, Engine, RoleTasks.Interactive);
    public void DetachStream()
    {
        _detachStream?.Invoke();
        _detachStream = null;
    }

    public List<IDisposable> Disposables { get; } = [];
    public MessagingHost? Messaging { get; init; }
    private CancellationTokenSource? _consumerStop;
    private Task? _consumer;

    // Called under the per-org mount lock, only after publication. Never consume during validation.
    public async Task SyncConsumerAsync()
    {
        if (Messaging is not { Bindings.Inputs.Count: > 0 } host) return;
        if (!IsActive) await StopConsumerAsync().ConfigureAwait(false);
        else if (_consumer is null)
        {
            _consumerStop = CancellationTokenSource.CreateLinkedTokenSource(host.ApplicationStopping);
            _consumer = host.RunAsync(Inbox!, _consumerStop.Token);
        }
    }

    private async Task StopConsumerAsync()
    {
        if (_consumerStop is null) return;
        await _consumerStop.CancelAsync().ConfigureAwait(false);
        try { await _consumer!.ConfigureAwait(false); }
        catch (OperationCanceledException) when (_consumerStop.IsCancellationRequested) { }
        finally
        {
            _consumerStop.Dispose();
            _consumerStop = null;
            _consumer = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        DetachStream();
        await StopConsumerAsync().ConfigureAwait(false);
        if (Inbox is not null)
        {
            try { await Inbox.DisposeAsync(); } catch { }
        }
        foreach (var d in Disposables)
        {
            try { d.Dispose(); } catch { }
        }
        try { await Engine.DisposeAsync(); }
        finally { if (Messaging is not null) await Messaging.DisposeAsync(); }
    }
}

/// <summary>What a delete came to.</summary>
internal enum OrgDeletion { Deleted, NotFound, PurgePending }

/// <summary>
/// The deployments this host runs, kept equal to the registry (`specs/tla/MultiOrgControlPlane.tla`): a request, a change
/// notification and a periodic pass all end in <see cref="EnsureOrgUpToDateAsync"/>, which mounts, upgrades or retires an org.
/// </summary>
/// <param name="baseBindings">The server's own bindings, which an org's bindings can't change.</param>
/// <param name="currentIngressPod">Where a forwarded delivery entered the cluster. Empty for everything that entered here.</param>
internal sealed class OrgMounts(
    WebApplication app,
    AutoOrgServerOptions options,
    IOrgRegistryStore registry,
    OrgBindingsConfig? baseBindings,
    string? baseBindingsDir,
    IngressBindingEntry ingressBinding,
    OrgClusterRouter? router,
    AsyncLocal<string> currentIngressPod,
    MissionStream? stream) : IDisposable
{
    private readonly DesktopProfile? _desktop = options.Desktop;
    private readonly HostedServer? _hosted = options.Desktop?.Hosted;
    private readonly ProofTrustOptions _proofTrust = options.BuildProofTrust();
    private readonly bool _inboxEnabled = InboxStoreFactory.IsEnabled(ingressBinding, baseBindings?.Actors, null, options.Plugins);
    private readonly bool _sharedRegistry = registry is not (InMemoryOrgRegistryStore or JsonDirOrgRegistryStore);

    private readonly ConcurrentDictionary<string, MountedOrg> _mounted = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _mountLocks = new(StringComparer.Ordinal);
    // One inbox store per distinct [actors] backend on this host, shared by every mounted org (each pinned to its
    // deployment incarnation's scope by NamespacedInboxStore). A remount keeps its queue, and one json_dir directory has one writer.
    private readonly ConcurrentDictionary<string, Lazy<IInboxStore>> _inboxStores = new(StringComparer.Ordinal);
    // Inboxes of deleted incarnations whose purge has not succeeded yet; the reconciliation loop retries them. Each is
    // pinned to its own incarnation's scope, so a late purge can never touch a redeployed org's inbox.
    private readonly ConcurrentDictionary<string, Func<Task<int>>> _pendingPurges = new(StringComparer.Ordinal);
    private readonly object _ownerGate = new();
    private FileStream? _owner;

    public ICollection<MountedOrg> All => _mounted.Values;
    public ICollection<string> OrgIds => _mounted.Keys;
    /// <summary>Whether orgs here take work through a durable inbox.</summary>
    public bool InboxEnabled => _inboxEnabled;

    /// <summary>The org named by the route's `{orgId}`, up to date with the registry.</summary>
    public async ValueTask<(MountedOrg? Org, OrgRefusal? Refusal)> FindAsync(HttpContext ctx)
    {
        var orgId = ctx.RouteValue("orgId");
        if (!OrgIdValidator.IsValid(orgId)) return (null, InvalidId(orgId));
        return await EnsureOrgUpToDateAsync(orgId, ctx.RequestAborted) is { } org ? (org, null) : (null, Unknown(orgId));
    }

    public static OrgRefusal InvalidId(string orgId) => new(StatusCodes.Status400BadRequest, $"Invalid orgId '{orgId}'.");
    public static OrgRefusal Unknown(string orgId) => new(StatusCodes.Status404NotFound, $"Org '{orgId}' not found.");

    public void RequireConservationOwner()
    {
        if (registry is not JsonDirOrgRegistryStore json) return;
        lock (_ownerGate)
        {
            try { _owner ??= json.AcquireConservationOwner(); }
            catch (IOException ex)
            {
                throw new ConservationUnavailable("Could not acquire exclusive conservation ownership of the JSON registry.", ex);
            }
        }
    }

    private IInboxStore SharedInboxStore(ActorStoreBindingEntry? b, string? baseDirectory, bool useOverride = true)
    {
        if (useOverride && options.InboxStoreOverride is { } shared) return shared;
        var settings = b?.Options?.OrderBy(p => p.Key, StringComparer.Ordinal)
            .SelectMany(p => new[] { p.Key, p.Value }) ?? [];
        var key = ActorStateCodec.Digest([b?.Backend.ToLowerInvariant() ?? "in_memory", baseDirectory ?? "", b?.Path ?? "", .. settings]);
        var store = _inboxStores.GetOrAdd(key, _ => new Lazy<IInboxStore>(() =>
            // Only the hosts for AI apps have readers for the feed of outputs. The desktop's store always keeps one.
            _hosted is not null && b is not null
                ? StorageSelection.OpenOrderedInbox(b, options.Plugins)
                : InboxStoreFactory.Create(b, baseDirectory, null, options.Plugins)));
        try { return store.Value; }
        catch
        {
            _inboxStores.TryRemove(new KeyValuePair<string, Lazy<IInboxStore>>(key, store));
            throw;
        }
    }

    public string? DeploymentStoreId(OrgBundle bundle, ActorStoreBindingEntry? binding, string? bindingsToml,
        OrgDeploymentRecord? previous)
    {
        if (!bundle.Spec.Verifications.Any(v => v.ConservationClaims.Count > 0)) return null;
        if (!registry.SupportsConditionalDelete)
            throw new InvalidOperationException("Conservation requires a registry with conditional deletion by generation and incarnation.");
        if (!registry.SupportsAtomicConservationSave)
            throw new InvalidOperationException("Conservation requires atomic save compatibility checks on every registry write.");
        var distributed = StorageSelection.ForActors(binding, options.Plugins).Features().DistributedTurns;
        if (previous is not null && (previous.ContractSha256 != bundle.ContractSha256 ||
            (!distributed && previous.BindingsToml != bindingsToml)))
            throw new DeploymentConflictException();
        if ((router is not null || _sharedRegistry) && !distributed)
            throw new InvalidOperationException("Conservation with rendezvous or a shared registry requires a durable actor store with distributed turn locking.");
        if (router is not null && registry is not ISharedOrgRegistryStore)
            throw new InvalidOperationException("Rendezvous conservation requires a shared registry configured on every host.");
        if (_sharedRegistry && _inboxEnabled && InboxStoreFactory.IsEnabled(ingressBinding, binding, null, options.Plugins) &&
            (options.InboxStoreOverride is not null || !StorageSelection.SupportsSharedRetirement(SharedInboxStore(binding, baseBindingsDir))))
            throw new InvalidOperationException("Conservation with a shared registry requires a fenced inbox derived from the actor binding for atomic scope retirement.");
        RequireConservationOwner();
        return ConservationStores.ConservationStoreId(binding, bindingsToml, baseBindingsDir, initialize: previous is null, plugins: options.Plugins);
    }

    public async Task<string> InboxLocatorAsync(ActorStoreBindingEntry? binding, CancellationToken token)
    {
        if (!InboxStoreFactory.IsSupported(binding, options.Plugins)) return "none";
        if (!_sharedRegistry && options.InboxStoreOverride is { } custom)
        {
            // A reserved non-org scope gives an opaque adapter a stable identity without storing credentials.
            var identity = await custom.GetScopeSecretAsync("autoorg:conservation-inbox:v1", token).ConfigureAwait(false);
            return "override:" + InboxEntryCodec.Sha256Hex(identity);
        }
        if (string.Equals(binding?.Backend, "json_dir", StringComparison.OrdinalIgnoreCase))
            return "json_dir:" + ConservationStores.ActorDirectory(binding, baseBindingsDir);
        return "actors:" + (binding?.Backend.ToLowerInvariant() ?? "in_memory");
    }

    private async Task<MountedOrg> BuildMountedOrgAsync(OrgDeploymentRecord rec, CancellationToken token)
    {
        var policy = options.EffectiveProofPolicy;
        var bundle = OrgBundle.FromManifestJson(rec.BundleJson, policy, _proofTrust);
        // Read before the bindings: a connection that changes in between causes one more mount, not a stale one.
        var connections = _desktop?.OwnerOf(rec.OrgId).Connections.Stamp(rec, bundle.Spec);
        var parsedBindings = _desktop?.EffectiveBindings(rec, bundle.Spec) ?? baseBindings;
        if (_desktop is null && !string.IsNullOrWhiteSpace(rec.BindingsToml))
        {
            parsedBindings = DeploymentRequests.ParseBindings(rec.BindingsToml);
        }
        if (rec.ConservationStoreId != DeploymentStoreId(bundle, parsedBindings?.Actors, rec.BindingsToml, rec) ||
            (rec.RequiresFreshState && string.IsNullOrEmpty(rec.Incarnation)))
            throw new ConservationUnavailable();
        if (rec.ConservationInboxLocator is { } locator &&
            locator != await InboxLocatorAsync(parsedBindings?.Actors, token).ConfigureAwait(false))
            throw new ConservationUnavailable("The configured inbox does not match this conservation deployment.");

        var cfg = parsedBindings is not null
            ? OrgRuntimeConfig.FromParsed(parsedBindings, bundle.Spec, _desktop?.ScopeDirectory(rec) ?? baseBindingsDir)
            : new OrgRuntimeConfig(
                ModelTiers: new Dictionary<string, ModelTierBinding>(StringComparer.Ordinal),
                DecisionTiers: new Dictionary<string, DecisionTierBinding>(StringComparer.Ordinal),
                Providers: OrgRuntimeConfig.Section("foundry", ("endpoint", Environment.GetEnvironmentVariable("FOUNDRY_ENDPOINT") ?? "")),
                BaseDirectory: baseBindingsDir);
        // [ingress] limits are host-level: every mounted org gets the server bindings' values.
        cfg = cfg with { IngressBinding = ingressBinding, Plugins = options.Plugins };

        var connected = _desktop?.OwnerOf(rec.OrgId).Connections;
        var tools = (_hosted is not null ? HostedBindings.Tools(cfg, _hosted.Outbound, connected!.Tools.Adapter) : DeclarativeToolFactory.CreateFromBindings(cfg)).ToList();
        var externs = _hosted is not null ? HostedBindings.Externs(cfg, _hosted.Outbound) : CompositeExternDispatcher.CreateFromBindings(cfg, bundle.Spec, restrictWasmToBaseDir: true);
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
            _ => deferredInbox = DeferredRoleTaskInbox.Create(cfg, _desktop?.StateScope(rec) ?? rec.OrgId, _hosted?.DecisionKey ?? DeferredRoleTaskInbox.IdKeyFrom(srvCfg), roles: bundle.Spec.Roles)
        };

        // The registry pins a conservation deployment to this program and actor store.
        var proofScope = _desktop?.StateScope(rec) ?? (rec.RequiresFreshState ? rec.InboxScope : null);
        var baseActorStore = _hosted?.Actors ?? ActorStateStoreFactory.Create(cfg.ActorBinding, cfg.BaseDirectory, cfg.Plugins);
        if (rec.RequiresFreshState && StorageSelection.ForActors(cfg.ActorBinding, options.Plugins).Features().DistributedTurns)
            StorageSelection.RequireDistributed(baseActorStore);
        var nsActorStore = new NamespacedActorStateStore(proofScope ?? rec.OrgId, baseActorStore) { Share = _hosted?.OwnerOf(rec.OrgId).Turns };
        var baseReminderStore = _hosted?.Reminders ?? ReminderStoreFactory.Create(cfg.ActorBinding, cfg.BaseDirectory, null, cfg.Plugins);
        var nsReminderStore = new NamespacedReminderStore(proofScope ?? rec.OrgId, baseReminderStore);

        MessagingHost? messaging = null;
        OrgFabricEngine engine;
        try
        {
            if (cfg.Messaging is { } bindings)
            {
                ValidateMessagingStorage(cfg, bindings);
                messaging = await MessagingHost.OpenAsync(bundle.Spec, bindings, options.Plugins!.Messaging,
                    _desktop?.StateScope(rec) ?? rec.InboxScope).ConfigureAwait(false);
                messaging.ApplicationStopping = app.Lifetime.ApplicationStopping;
                messaging.FailurePolicies = bindings.Inputs.Keys.ToDictionary(key => key, _ => InputFailurePolicy.Restart);
                messaging.Warning += warning => app.Logger.LogWarning("Organization {OrgId}: {Warning}", rec.OrgId, warning);
            }
            engine = new OrgFabricEngine(messaging, bundle, policy, cfg, tools, handler, externs, actorStateStore: nsActorStore, reminderStore: nsReminderStore, proofTrust: _proofTrust,
                modelDrivers: connected?.Drivers(rec, cfg), threadStore: _hosted is null ? null : new NamespacedThreadStore(proofScope!, _hosted.Threads, _hosted.OwnerOf(rec.OrgId).Turns));
        }
        catch
        {
            if (messaging is not null) await messaging.DisposeAsync().ConfigureAwait(false);
            if (_hosted is null && baseReminderStore is IDisposable reminders) reminders.Dispose();
            throw;
        }
        engine.FileScope = rec.OrgId;
        var journal = _desktop?.OpenJournal(rec, engine);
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
        if (_inboxEnabled && InboxStoreFactory.IsEnabled(ingressBinding, cfg.ActorBinding, null, cfg.Plugins))
        {
            // Desktop orgs have their own base directory but share one actor directory, which must keep a single inbox writer.
            var shared = SharedInboxStore(cfg.ActorBinding, _desktop is null ? cfg.BaseDirectory : baseBindingsDir);
            inbox = new IngressInbox(engine, new NamespacedInboxStore(rec.OrgId, shared, _desktop?.StateScope(rec) ?? rec.InboxScope, rec.RequiresFreshState), ingressBinding,
                scope: rec.OrgId, podId: options.PodIp);
        }
        if (router is not null)
        {
            var orgId = rec.OrgId;
            var deliverPath = $"/internal/orgs/{Uri.EscapeDataString(orgId)}/deliver";
            if (proofScope is not null) deliverPath += $"?proofScope={Uri.EscapeDataString(proofScope)}";
            engine.ClusterActorForwarder = async (hop, forwardCt) =>
            {
                string? outcome = null;
                var (forwarded, executedOn) = await router.RouteOrForwardAsync(
                    $"{orgId}::{hop.ActorName}", hop.Key, hop.Envelope, currentIngressPod.Value ?? options.PodIp, forwardCt,
                    deliverPath: deliverPath, receiverCommitOnly: hop.ReceiverCommitOnly,
                    ingressRoot: hop.IngressRoot, onOutcome: reported => outcome = reported,
                    awaitCascade: hop.AwaitCascade, inboxRoot: hop.InboxRoot, inboxRootEnvelopeId: hop.InboxRootEnvelopeId,
                    hopCount: hop.HopCount).ConfigureAwait(false);
                return forwarded ? new ActorForwardResult(outcome, executedOn) : null;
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
            Messaging = messaging,
            Config = cfg,
            RoleTasks = new RoleTaskChannels { Interactive = broker, Deferred = deferredInbox, Webhook = whBroker, Verifier = verifier },
            Security = new ServerSecurityPolicy(srvCfg),
            HasReplicas = _hosted is not null,
            Connections = connections
        };
        foreach (var t in tools) if (t is IDisposable d) m.Disposables.Add(d);
        if (externs is IDisposable ed) m.Disposables.Add(ed);
        if (whBroker is not null) m.Disposables.Add(whBroker);
        if (journal is not null) m.Disposables.Add(journal);
        if (_hosted is null && baseReminderStore is IDisposable dispBaseRem) m.Disposables.Add(dispBaseRem);
        if (srvCfg is not null && !string.IsNullOrWhiteSpace(srvCfg.EgressWebhookUrl))
            m.Disposables.Add(new WebhookEgressDispatcher(engine, srvCfg.EgressWebhookUrl, srvCfg.EgressHmacSecret));
        if (inbox is not null)
            inbox.Dispatcher.ClaimFence = fenceCt => ClaimFenceAsync(m, fenceCt);
        return m;
    }

    private void ValidateMessagingStorage(OrgRuntimeConfig cfg, MessagingBindings bindings)
    {
        if (cfg.ActorBinding is null || cfg.ActorBinding.Backend.Equals("in_memory", StringComparison.OrdinalIgnoreCase))
            throw new OrgBindingsValidationException("Messaging requires persistent actor storage.");
        if (bindings.Inputs.Count > 0 && (!_inboxEnabled ||
            !InboxStoreFactory.IsEnabled(ingressBinding, cfg.ActorBinding, null, options.Plugins) ||
            !SharedInboxStore(cfg.ActorBinding, _desktop is null ? cfg.BaseDirectory : baseBindingsDir).Capabilities.Split(';').Contains("durable")))
            throw new OrgBindingsValidationException("Messaging inputs require a durable ingress inbox.");
    }

    public async Task ValidateMountAsync(OrgDeploymentRecord candidate, OrgDeploymentRecord? previous,
        OrgSpec spec, OrgBindingsConfig? bindings, CancellationToken token)
    {
        // Reject bad broker settings before publishing a new generation, without opening a connection.
        if (bindings is not null && bindings.Messaging.Connections.Count > 0 && !candidate.IsDraft)
        {
            var effective = _desktop?.EffectiveBindings(candidate, spec) ?? bindings;
            var cfg = OrgRuntimeConfig.FromParsed(effective, spec, baseBindingsDir);
            if (cfg.Messaging is { } messaging)
            {
                ValidateMessagingStorage(cfg, messaging);
                MessagingHost.Validate(spec, messaging, options.Plugins!.Messaging);
            }
        }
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
    private async Task<bool> ClaimFenceAsync(MountedOrg m, CancellationToken fenceCt)
    {
        var rec = await registry.GetAsync(m.OrgId, fenceCt).ConfigureAwait(false);
        if (!_mounted.TryGetValue(m.OrgId, out var current) || !ReferenceEquals(current, m)) return false;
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

    private async Task<(ActorStoreBindingEntry? Binding, bool UseOverride)> RetirementBindingAsync(OrgDeploymentRecord record, CancellationToken token)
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
            ? baseBindings?.Actors : DeploymentRequests.ParseBindings(record.BindingsToml).Actors;
        if (locator is not null && (locator != "actors:" + (binding?.Backend.ToLowerInvariant() ?? "in_memory") ||
            !InboxStoreFactory.IsSupported(binding, options.Plugins) ||
            record.ConservationStoreId != ConservationStores.ConservationStoreId(binding, record.BindingsToml, baseBindingsDir, plugins: options.Plugins)))
            throw new ConservationUnavailable("Restore the original actor binding before retiring its inbox.");
        return (binding, locator is null && !_sharedRegistry && options.InboxStoreOverride is not null);
    }

    private async Task<int> PurgeConservationInboxAsync(OrgDeploymentRecord record, IngressInbox? inbox)
    {
        if (record.ConservationInboxLocator == "none") return 0;
        var (binding, useOverride) = await RetirementBindingAsync(record, CancellationToken.None).ConfigureAwait(false);
        if (!useOverride && (record.ConservationInboxLocator is null || binding?.Backend == "json_dir") &&
            record.ConservationStoreId != ConservationStores.ConservationStoreId(binding, record.BindingsToml, baseBindingsDir, plugins: options.Plugins))
            throw new ConservationUnavailable();
        if (inbox is not null) return await inbox.DeleteScopeAsync().ConfigureAwait(false);
        var store = SharedInboxStore(binding, baseBindingsDir, useOverride);
        return await new NamespacedInboxStore(record.OrgId, store, _desktop?.StateScope(record) ?? record.InboxScope, retireOnDelete: true)
            .DeleteScopeAsync(record.OrgId).ConfigureAwait(false);
    }

    public async Task PurgePendingAsync()
    {
        foreach (var pending in _pendingPurges)
        {
            try
            {
                await pending.Value().ConfigureAwait(false);
                _pendingPurges.TryRemove(pending);
            }
            catch (Exception ex) { app.Logger.LogWarning(ex, "Purging retired inbox scope {Scope} failed; retrying", pending.Key); }
        }
    }

    // Under the mount gate, a fresh registry read or conditional deletion must confirm retirement
    // of this incarnation. Drain local work before purging so a late admission cannot refill the scope.
    private async Task PurgeDeletedOrgAsync(string orgId)
    {
        if (!_mounted.TryRemove(orgId, out var old)) return;
        old.DetachStream();
        stream?.Publish(orgId, "deployment", new { old.Generation, status = "retired" });
        await old.DisposeAsync().ConfigureAwait(false);
        if (old.Record.RequiresFreshState)
            _pendingPurges[old.Incarnation] = () => PurgeConservationInboxAsync(old.Record, old.Inbox);
        else if (old.Inbox is not null)
            _pendingPurges[old.Incarnation] = () => old.Inbox.DeleteScopeAsync();
        else return;
        await PurgePendingAsync().ConfigureAwait(false);
    }

    private async Task RecoverInBackgroundAsync(MountedOrg m)
    {
        try { await m.Engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero, app.Lifetime.ApplicationStopping).ConfigureAwait(false); }
        catch (Exception ex) when (!app.Lifetime.ApplicationStopping.IsCancellationRequested)
        {
            app.Logger.LogWarning(ex, "Could not finish earlier deliveries of org {OrgId}; they are retried", m.OrgId);
        }
        catch (OperationCanceledException) { }
    }

    private async Task<MountedOrg> StartMountAsync(OrgDeploymentRecord record, CancellationToken startCt, MountedOrg? previous = null)
    {
        var m = await BuildMountedOrgAsync(record, startCt).ConfigureAwait(false);
        try
        {
            if (previous?.RoleTasks.Deferred is { } oldInbox && previous.Record.ToolMode == record.ToolMode && m.RoleTasks.Deferred is { } inbox)
                await inbox.ApplyChangesFromAsync(oldInbox, startCt).ConfigureAwait(false);
            if (_desktop is null) await m.Engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero, startCt).ConfigureAwait(false);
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
    public async Task<MountedOrg?> EnsureOrgUpToDateAsync(string orgId, CancellationToken syncCt)
    {
        bool ConnectionsCurrent(MountedOrg m) => _desktop is null || m.Connections == _desktop.OwnerOf(m.OrgId).Connections.Stamp(m.Record, m.Engine.ActiveBundle.Spec);
        var rec = await registry.GetAsync(orgId, syncCt).ConfigureAwait(false);
        if (rec is null && !_mounted.ContainsKey(orgId)) return null;
        if (rec is not null && _mounted.TryGetValue(orgId, out var existing) && existing.Incarnation == rec.InboxScope
            && existing.Generation >= rec.Generation && existing.Status == rec.Status && ConnectionsCurrent(existing))
            return existing;

        var gate = _mountLocks.GetOrAdd(orgId, _ => new SemaphoreSlim(1, 1));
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
                if (!_mounted.TryRemove(orgId, out var stopped)) return null;
                stopped.DetachStream();
                stream?.Publish(orgId, "deployment", new { rec.Generation, rec.Status });
                await stopped.DisposeAsync().ConfigureAwait(false);
                return null;
            }
            // A delete and redeploy retires the old incarnation, whatever the generation numbers say.
            if (_mounted.TryGetValue(orgId, out existing) && existing.Incarnation != rec.InboxScope)
                await PurgeDeletedOrgAsync(orgId).ConfigureAwait(false);

            void NotifyDeployment() => stream?.Publish(orgId, "deployment", new { rec.Generation, rec.Status });

            if (_mounted.TryGetValue(orgId, out existing))
            {
                if (existing.Generation >= rec.Generation && ConnectionsCurrent(existing))
                {
                    var changed = existing.Status != rec.Status;
                    existing.Status = rec.Status;
                    await existing.SyncConsumerAsync().ConfigureAwait(false);
                    existing.Record = rec;
                    if (changed) NotifyDeployment();
                    return existing;
                }

                // Try zero-downtime in-place upgrade when bundle is compatible & bindings unchanged!
                var policy = options.EffectiveProofPolicy;
                var nextBundle = OrgBundle.FromManifestJson(rec.BundleJson, policy, _proofTrust);
                var upgPolicy = string.Equals(rec.UpgradePolicyName, nameof(UpgradePolicy.DrainInFlight), StringComparison.OrdinalIgnoreCase)
                    ? UpgradePolicy.DrainInFlight
                    : UpgradePolicy.MigrateInPlace;
                if (string.Equals(existing.Record.BindingsToml ?? "", rec.BindingsToml ?? "", StringComparison.Ordinal)
                    && existing.Record.ToolMode == rec.ToolMode && ConnectionsCurrent(existing)
                    && nextBundle.CanHotSwapFrom(existing.Engine.ActiveBundle, policy, _proofTrust, out _))
                {
                    await existing.Engine.UpgradeBundleAsync(nextBundle, upgPolicy, syncCt).ConfigureAwait(false);
                    if (existing.RoleTasks.Deferred is { } inbox)
                        await inbox.UpdateRolesAsync(nextBundle.Spec.Roles, syncCt).ConfigureAwait(false);
                    existing.RoleTasks.Webhook?.UpdateRoles(nextBundle.Spec.Roles);
                    existing.Generation = rec.Generation;
                    existing.Status = rec.Status;
                    await existing.SyncConsumerAsync().ConfigureAwait(false);
                    existing.Record = rec;
                    NotifyDeployment();
                    return existing;
                }

                // Otherwise remount cleanly with new bindings/bundle
                var replacement = await StartMountAsync(rec, syncCt, existing).ConfigureAwait(false);
                existing.DetachStream();
                replacement.AttachStream(stream);
                _mounted[orgId] = replacement;
                NotifyDeployment();
                await existing.DisposeAsync().ConfigureAwait(false);
                await replacement.SyncConsumerAsync().ConfigureAwait(false);
                replacement.Engine.Sandboxes?.EnsureEgressProxyStarted();
                return replacement;
            }

            var created = await StartMountAsync(rec, syncCt).ConfigureAwait(false);
            created.AttachStream(stream);
            _mounted[orgId] = created;
            await created.SyncConsumerAsync().ConfigureAwait(false);
            NotifyDeployment();
            return created;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task ReconcileAsync(string orgId, CancellationToken token)
    {
        try { await EnsureOrgUpToDateAsync(orgId, token).ConfigureAwait(false); }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            app.Logger.LogError(ex, "Could not mount org {OrgId}; will retry during reconciliation", orgId);
        }
    }

    /// <summary>Deletes exactly this deployment, or throws <see cref="DeploymentConflictException"/> when it changed.</summary>
    public async Task<OrgDeletion> DeleteAsync(OrgDeploymentRecord record, CancellationToken ct)
    {
        if (!record.RequiresFreshState || string.IsNullOrEmpty(record.Incarnation))
        {
            // Mount ordinary orgs first so this pod purges the inbox even if it never served the org.
            await EnsureOrgUpToDateAsync(record.OrgId, ct);
            var deleted = registry.SupportsConditionalDelete
                ? await registry.DeleteIfCurrentAsync(record, ct)
                : await registry.DeleteAsync(record.OrgId, ct);
            if (!deleted && registry.SupportsConditionalDelete) throw new DeploymentConflictException();
            await EnsureOrgUpToDateAsync(record.OrgId, app.Lifetime.ApplicationStopping);
            return deleted ? OrgDeletion.Deleted : OrgDeletion.NotFound;
        }

        // A missing actor store must not prevent retirement. Fence the exact snapshot before
        // taking the mount gate: in-memory registry listeners run inline and use the same gate.
        RequireConservationOwner();
        if (record.ConservationInboxLocator is not (null or "none"))
            await RetirementBindingAsync(record, ct);
        var hadMount = _mounted.TryGetValue(record.OrgId, out var local) && local.Incarnation == record.InboxScope;
        if (!await registry.DeleteIfCurrentAsync(record, ct)) throw new DeploymentConflictException();
        if (!hadMount) stream?.Publish(record.OrgId, "deployment", new { record.Generation, status = "retired" });
        var gate = _mountLocks.GetOrAdd(record.OrgId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(CancellationToken.None);
        try
        {
            if (_mounted.TryGetValue(record.OrgId, out local) && local.Incarnation == record.InboxScope)
                await PurgeDeletedOrgAsync(record.OrgId);
            else if (!hadMount)
            {
                _pendingPurges[record.InboxScope] = () => PurgeConservationInboxAsync(record, null);
                await PurgePendingAsync();
            }
        }
        finally { gate.Release(); }
        return _pendingPurges.ContainsKey(record.InboxScope) ? OrgDeletion.PurgePending : OrgDeletion.Deleted;
    }

    public void Dispose()
    {
        foreach (var org in _mounted.Values)
        {
            try { org.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        }
        foreach (var gate in _mountLocks.Values) gate.Dispose();
        foreach (var store in _inboxStores.Values)
            if (store.IsValueCreated && store.Value is IDisposable d) d.Dispose();
        lock (_ownerGate) _owner?.Dispose();
    }
}
