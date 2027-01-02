using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.Agents.AI;

namespace AutoOrg.Runtime.Maf;

/// <summary>
/// Plane 1 Target Runtime for Microsoft Agent Framework / Microsoft Foundry.
/// Loads a proof-carrying OrgBundle, delegates all deterministic actor turns to the pure Sans-I/O OrgStepKernel,
/// materializes real MAF AIAgents, and jails Plane 3 tools, extern fns, and external_impl agents.
/// </summary>
public sealed class OrgFabricEngine : IOrgIngressEngine, IOutboxStatsSource, IAsyncDisposable
{
    private readonly ProofPolicy _proofPolicy;
    private readonly ProofTrustOptions? _proofTrust;
    private readonly OrgRuntimeConfig _config;
    private readonly ModelDriverSet _drivers;
    private readonly Dictionary<string, IOrgToolAdapter> _tools;
    private readonly OrgEventLog _events = new();
    private readonly ReceiverWaitMeter _receiverWaits;
    private readonly CorrelationFiles _files;
    private readonly BudgetGate _budgetGate;
    private readonly AgentToolbox _toolbox;
    private readonly AgentTurnRunner _agentTurns;
    private readonly PreCommitEffects _preCommitEffects;
    private readonly ActorInstances _instances;
    private readonly ActorTurnRunner _actorTurns;
    private readonly ActorTurnLog _turnLog;
    private readonly EnvelopeRouter _router;
    private readonly BatchDelivery _batches;
    private readonly OutboxDeliveryLeases _outboxLeases;
    private readonly EnclosingDelivery _enclosing = new();
    private readonly Queue<ExternalOutputEvent> _externalOutputs = new();
    private readonly Dictionary<string, Queue<ExternalOutputEvent>> _outputsByCorrelation = new(StringComparer.Ordinal);
    private volatile bool _disposed;
    private readonly object _disposeLock = new();
    private Task? _disposeTask;
    private readonly TaskCompletionSource _deliveriesDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _shutdown = new();
    private int _activeDeliveries;
    private volatile bool _shutdownComplete;
    private Action<OrgEnvelope, Func<CancellationToken, Task>>? _onEnvelopeScheduled;
    private OutboxBacklogStats _cachedOutboxStats;

    private BundleVersion Current => _instances.Current;

    public string OrgName => Current.Spec.Name;
    public bool IsDisposed => _disposed;
    public long DeliveryWaiters => _receiverWaits.Waiting;
    public OutboxBacklogStats CachedOutboxStats =>
        ActorStore is InMemoryActorStateStore mem ? mem.GetPendingOutboxStatsSnapshot() : _cachedOutboxStats;
    public async Task<OutboxBacklogStats> RefreshOutboxStatsAsync(CancellationToken ct = default)
    {
        var stats = await ActorStore.GetPendingOutboxStatsAsync(ct: ct).ConfigureAwait(false);
        _cachedOutboxStats = stats;
        return stats;
    }

    public OrgBundle ActiveBundle => Current.Bundle;
    public ScopedMemoryBroker Memory { get; }
    public IAgentThreadStore Threads { get; }
    public IActorStateStore ActorStore { get; }
    public IFileStore Files => _files.Store;
    public string FileScope
    {
        get => _files.Scope;
        set => _files.Scope = value;
    }
    public AgentSandboxManager? Sandboxes { get; }
    public JsonlReplayRecorder? ReplayRecorder { get; }
    public ShadowEvaluationRunner? ShadowRunner { get; }
    public CorrelationBudgetTracker Budgets => _budgetGate.Tracker;
    public TimeProvider TimeProvider { get; }
    public ActorTimerScheduler Timers { get; }
    public IReminderStore Reminders { get; }
    public ReminderScheduler? ReminderDispatcher { get; private set; }
    private readonly bool _ownsReminderStore;
    private readonly object _reminderSchedulerLock = new();
    /// <summary>
    /// Optional multi-pod distributed budget ledger (`specs/tla/DistributedBudget.tla`) for cross-replica
    /// atomic cost reservation and post-turn reconciliation.
    /// </summary>
    public IDistributedBudgetLedger? DistributedBudgetLedger
    {
        get => _budgetGate.DistributedLedger;
        set => _budgetGate.DistributedLedger = value;
    }
    public long DistributedBudgetReserveCents
    {
        get => _budgetGate.DistributedReserveCents;
        set => _budgetGate.DistributedReserveCents = value;
    }
    /// <summary>
    /// How long a delivery lease on a pending outbox batch lasts before another replica may redeliver it.
    /// The holder renews it at a third of this interval while flushing, so long agent runs and approval waits keep it.
    /// </summary>
    public TimeSpan OutboxLeaseDuration { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>When failed outbox batches are tried again and when they are parked as <c>dead</c>. From <c>[delivery] failure_*</c>.</summary>
    public OutboxRetryPolicy OutboxRetry { get; set; }
    /// <summary>Lease owner identity for this engine instance.</summary>
    public string OutboxLeaseOwner { get; } = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";
    public TimeSpan DistributedBudgetLeaseDuration
    {
        get => _budgetGate.DistributedLeaseDuration;
        set => _budgetGate.DistributedLeaseDuration = value;
    }
    public IThreadCompactor? ThreadCompactor
    {
        get => _agentTurns.ThreadCompactor;
        set => _agentTurns.ThreadCompactor = value;
    }
    /// <summary>
    /// Optional cluster routing hook for multi-node deployments, called before an actor turn runs locally. Return a result
    /// when the owner pod took the envelope, or null to run it here.
    /// </summary>
    public Func<ActorForwardRequest, CancellationToken, Task<ActorForwardResult?>>? ClusterActorForwarder
    {
        get => _router.Forwarder;
        set => _router.Forwarder = value;
    }
    /// <summary>`[ingress]` admission control for this org scope in this process.</summary>
    public IngressAdmissionController IngressAdmission { get; }
    /// <summary>`[delivery]` non-blocking, checkpointed flow control for internal outbox delivery.</summary>
    public InternalDeliveryController InternalDelivery { get; }
    /// <summary>
    /// When true and <see cref="ClusterActorForwarder"/> is set, stateless actors are also forwarded
    /// instead of executing locally (used by Orleans to route stateless actors to <c>IOrgStatelessWorkerGrain</c>).
    /// </summary>
    public bool ForwardStatelessActors
    {
        get => _router.ForwardStatelessActors;
        set => _router.ForwardStatelessActors = value;
    }
    /// <summary>
    /// Dispatches committed outbox effects as this engine does. Hosts that run actor turns themselves (such as Microsoft
    /// Orleans grains) use it for theirs.
    /// </summary>
    public OutboxDispatcher Outbox { get; }
    /// <summary>Optional hook invoked after an actor turn executes locally (actorName, key, msgType, outcome).</summary>
    public Action<string, string, string, string, string>? OnActorTurnExecuted
    {
        get => _actorTurns.OnExecuted;
        set => _actorTurns.OnExecuted = value;
    }
    /// <summary>Observe a successful local state write under the turn lock, including only its newly appended batch.
    /// The observer must not modify the arguments or reenter the engine.</summary>
    public Action<OrgEnvelope, ActorPersistedEntry>? OnActorCommitted
    {
        get => _actorTurns.OnCommitted;
        set => _actorTurns.OnCommitted = value;
    }
    /// <summary>
    /// Optional delivery scheduler hook for deterministic replay. When set, non-External envelopes produced by
    /// actor outboxes, unstashed replays, approval grants, and agent emits are handed to this callback along with
    /// a dispatch thunk instead of being dispatched inline.
    /// </summary>
    public Action<OrgEnvelope, Func<CancellationToken, Task>>? OnEnvelopeScheduled
    {
        get => _onEnvelopeScheduled;
        set
        {
            _onEnvelopeScheduled = value;
            _router.OnScheduled = value is null ? null : (env, dispatch) =>
                value(env, ct => TrackDeliveryAsync(dispatch, ct, allowClosing: true));
        }
    }
    /// <summary>Optional correlation-wide cap on agent emit steps (matching the checker's <c>MaxAgentSteps</c> bound).</summary>
    public int? MaxAgentStepsPerCorrelation
    {
        get => _budgetGate.MaxAgentStepsPerCorrelation;
        set => _budgetGate.MaxAgentStepsPerCorrelation = value;
    }
    /// <summary>Optional pre-step token estimate checked before authorizing an agent step (matching <c>AgentStepTokens</c>).</summary>
    public int ProjectedAgentStepTokens
    {
        get => _budgetGate.ProjectedAgentStepTokens;
        set => _budgetGate.ProjectedAgentStepTokens = value;
    }
    /// <summary>Optional pre-step USD cost estimate checked before authorizing an agent step (matching <c>AgentStepCostUsd</c>).</summary>
    public double ProjectedAgentStepCostUsd
    {
        get => _budgetGate.ProjectedAgentStepCostUsd;
        set => _budgetGate.ProjectedAgentStepCostUsd = value;
    }
    public event Action<RealtimeOrgSignal>? OnSignal
    {
        add => _events.OnSignal += value;
        remove => _events.OnSignal -= value;
    }

    /// <summary>
    /// Authorizes an agent continuation step against the correlation budget using incremental usage plus projected step cost/tokens.
    /// Records the breach and escalation when denied without charging synthetic tokens.
    /// </summary>
    public bool TryAuthorizeAgentBudgetContinuation(string correlationId) => _budgetGate.AuthorizeAgentStep(correlationId).Allowed;

    /// <summary>
    /// Authorizes an agent continuation step against <see cref="MaxAgentStepsPerCorrelation"/>.
    /// Records the harness escalation when the cap has been reached.
    /// </summary>
    public bool TryAuthorizeAgentStepCapContinuation(string correlationId, AgentDecl agent)
        => _budgetGate.AuthorizeStepCap(correlationId, agent);

    /// <summary>Records a role SLA timeout outcome (<c>expire</c> or <c>escalate</c>) for a parked role task.</summary>
    public async Task RecordRoleTaskSlaTimeoutAsync(
        string correlationId,
        string actorName,
        string actorKey,
        string roleName,
        string taskName,
        string boundHash,
        string? escalatedToRole,
        string? timeoutEnvelopeId = null,
        CancellationToken ct = default)
    {
        using var delivery = EnterDelivery(ct);
        ct = delivery.Token;
        if (Outbox.RecordRoleTimeout(correlationId, actorName, actorKey, roleName, taskName, boundHash, escalatedToRole, timeoutEnvelopeId) is { } timeout)
            await RouteAsync(timeout, _enclosing.Begin(), ct).ConfigureAwait(false);
    }
    public event Action<ExternalOutputEvent>? OnExternalOutput;
    public event Func<ExternalOutputEvent, CancellationToken, Task>? DeliverExternalOutput;

    public IReadOnlyList<ExternalOutputEvent> GetExternalOutputs(string? correlationId = null)
    {
        lock (_externalOutputs)
            return correlationId is null
                ? _externalOutputs.ToList()
                : _outputsByCorrelation.TryGetValue(correlationId, out var matches) ? matches.ToList() : [];
    }

    public OrgFabricEngine(
        OrgBundle bundle,
        ProofPolicy proofPolicy,
        OrgRuntimeConfig config,
        IEnumerable<IOrgToolAdapter> toolAdapters,
        IRoleTaskHandler roleTaskHandler,
        IOrgExternDispatcher? externDispatcher = null,
        IActorStateStore? actorStateStore = null,
        IReminderStore? reminderStore = null,
        TimeProvider? timeProvider = null,
        IEnumerable<IOrgModelDriver>? modelDrivers = null,
        ProofTrustOptions? proofTrust = null,
        IFileStore? fileStore = null,
        IAgentThreadStore? threadStore = null)
        : this(null, bundle, proofPolicy, config, toolAdapters, roleTaskHandler, externDispatcher, actorStateStore,
            reminderStore, timeProvider, modelDrivers, proofTrust, fileStore, threadStore) { }

    public OrgFabricEngine(
        MessagingHost? messaging,
        OrgBundle bundle,
        ProofPolicy proofPolicy,
        OrgRuntimeConfig config,
        IEnumerable<IOrgToolAdapter> toolAdapters,
        IRoleTaskHandler roleTaskHandler,
        IOrgExternDispatcher? externDispatcher = null,
        IActorStateStore? actorStateStore = null,
        IReminderStore? reminderStore = null,
        TimeProvider? timeProvider = null,
        IEnumerable<IOrgModelDriver>? modelDrivers = null,
        ProofTrustOptions? proofTrust = null,
        IFileStore? fileStore = null,
        IAgentThreadStore? threadStore = null)
    {
        bundle.VerifyIntegrity(proofPolicy, proofTrust);
        if (config.Messaging != messaging?.Bindings)
            throw new OrgBindingsValidationException("Pass a MessagingHost opened with this runtime's messaging bindings.");
        if (messaging is not null) DeliverExternalOutput += messaging.DeliverAsync;
        var initial = BundleVersion.Load(bundle, config);
        var spec = initial.Spec;
        _proofPolicy = proofPolicy;
        _proofTrust = proofTrust;
        _config = config;
        TimeProvider = timeProvider ?? TimeProvider.System;
        IngressAdmission = new IngressAdmissionController(spec.Name, config.IngressBinding);
        InternalDelivery = new InternalDeliveryController(spec.Name, config.DeliveryBinding, TimeProvider);
        _receiverWaits = new ReceiverWaitMeter(spec.Name);
        _tools = toolAdapters.ToDictionary(t => t.ToolName, StringComparer.Ordinal);
        foreach (var declTool in DeclarativeToolFactory.CreateFromBindings(config))
            _tools.TryAdd(declTool.ToolName, declTool);

        _drivers = new ModelDriverSet((modelDrivers ?? OrgModelDriverRegistry.CreateAll(config)).ToList());
        foreach (var driver in _drivers.All)
            driver.Validate(config);
        _drivers.RequireForSpec(spec, config);
        Func<string, string, float[]?>? embedder = null;
        foreach (var driver in _drivers.All)
        {
            embedder = driver.TryCreateEmbedder();
            if (embedder is not null) break;
        }
        Memory = new ScopedMemoryBroker(spec, config.MemoryBindings, config.BaseDirectory, embedder, plugins: config.Plugins);
        Threads = threadStore ?? AgentThreadStoreFactory.Create(config.ThreadBinding, config.BaseDirectory, plugins: config.Plugins);
        ActorStore = actorStateStore ?? ActorStateStoreFactory.Create(config.ActorBinding, config.BaseDirectory, plugins: config.Plugins);
        if (messaging is { Bindings.Outputs.Count: > 0 }
            && !ActorStore.Capabilities.Split([' ', ';'], 2)[0].Equals("durable", StringComparison.OrdinalIgnoreCase))
            throw new OrgBindingsValidationException("Messaging outputs require persistent actor storage.");
        _instances = new ActorInstances(ActorStore, initial);
        _files = new CorrelationFiles(fileStore ?? FileStoreFactory.Create(config.FileBinding, config.BaseDirectory, plugins: config.Plugins), spec.Name, config.PinAgentCorrelationKeys);
        Sandboxes = AgentSandboxManager.TryCreate(
            config.SandboxBinding,
            config.BaseDirectory,
            Threads,
            Files,
            hostNodeId: null,
            plugins: config.Plugins,
            orgScope: spec.Name,
            resolveTurnLockAgent: name => Current.Spec.Agents.FirstOrDefault(candidate => candidate.Name == name) is { } agent
                && string.IsNullOrWhiteSpace(agent.ThreadByField) ? $"__agent_processed__:{name}" : name,
            onAudit: ev =>
            {
                var kind = ev.Kind switch
                {
                    "exec" => "SANDBOX_EXEC",
                    "egress_deny" => "SANDBOX_EGRESS_DENIED",
                    "egress_allow" => "SANDBOX_EGRESS_ALLOWED",
                    "identity_mint" => "SANDBOX_IDENTITY_MINTED",
                    "identity_revoke" => "SANDBOX_IDENTITY_REVOKED",
                    "snapshot" => "SANDBOX_SNAPSHOTTED",
                    "hydrate" => "SANDBOX_HYDRATED",
                    _ => "SANDBOX_LIFECYCLE"
                };
                RecordFlight(ev.ThreadKey, $"Sandbox:{ev.AgentName}", kind, ev.Summary);
                _events.EmitSignal("sandbox_event", ev.ThreadKey, ev);
            });
        if (Sandboxes is not null)
        {
            foreach (var tool in _tools.Values)
                if (tool is ISandboxAwareToolAdapter sandboxAware)
                    sandboxAware.AttachSandboxManager(Sandboxes, config);
        }
        _ownsReminderStore = reminderStore is null;
        Reminders = reminderStore ?? ReminderStoreFactory.Create(config.ActorBinding, config.BaseDirectory, TimeProvider, plugins: config.Plugins);
        Timers = new ActorTimerScheduler(DispatchTimerFireAsync, TimeProvider);
        if (!string.IsNullOrWhiteSpace(config.TelemetryBinding?.ReplayLogPath))
        {
            var rel = config.TelemetryBinding.ReplayLogPath!;
            var root = config.BaseDirectory ?? Directory.GetCurrentDirectory();
            var full = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(root, rel));
            ReplayRecorder = new JsonlReplayRecorder(full);
        }
        if (config.ShadowBinding is not null
            && (!string.IsNullOrWhiteSpace(config.ShadowBinding.BundlePath)
                || !string.IsNullOrWhiteSpace(config.ShadowBinding.TunablesFile)))
        {
            ShadowRunner = new ShadowEvaluationRunner(bundle, config.ShadowBinding, config.BaseDirectory, _proofPolicy, _proofTrust);
        }
        _budgetGate = new BudgetGate(spec, config, _events, TimeProvider);
        _preCommitEffects = new PreCommitEffects(config, _drivers, _tools, externDispatcher, _budgetGate, _files, _events);
        Outbox = new OutboxDispatcher(
            _instances, _tools, Memory, _budgetGate, Timers, Reminders, WakeReminderScheduler, InternalDelivery, _events);
        _turnLog = new ActorTurnLog(_events, ReplayRecorder, ShadowRunner);
        _actorTurns = new ActorTurnRunner(
            _instances, ActorStore, _preCommitEffects, InternalDelivery, IngressAdmission, _receiverWaits,
            _turnLog);
        _toolbox = new AgentToolbox(config, _tools, Memory, _files, _budgetGate, _events);
        _agentTurns = new AgentTurnRunner(
            spec.Name, config, _drivers, Threads, Sandboxes, _toolbox,
            new PromptBuilder(config, Memory, _files, _events), _budgetGate, _receiverWaits, TimeProvider, _events);
        OutboxRetry = OutboxRetryPolicy.From(config.DeliveryBinding);
        // The router and batch delivery call each other: a batch's emits are routed, and a routed turn commits a batch.
        _outboxLeases = new OutboxDeliveryLeases(ActorStore, OutboxLeaseOwner, spec.Name, TimeProvider,
            () => OutboxLeaseDuration, (corr, principal, kind, detail) => RecordFlight(corr, principal, kind, detail));
        _batches = new BatchDelivery(
            _instances, _outboxLeases, Outbox, InternalDelivery, _enclosing, _events, () => OutboxRetry, TimeProvider,
            context => new LocalOutboxHost(_router!, roleTaskHandler, context));
        _router = new EnvelopeRouter(
            _instances, _actorTurns, _agentTurns, _batches, InternalDelivery, IngressAdmission, _files, _enclosing, _events, DeliverOutputAsync);

        foreach (var entry in ActorStore.LoadAllAsync(initial.Actors).GetAwaiter().GetResult())
        {
            if (_instances.States.ContainsKey(entry.ActorName))
                _instances.Publish(entry.ActorName, entry.Key, entry.State);
            foreach (var batch in entry.PendingBatches)
                foreach (var effect in batch.Effects.Take(batch.DeliveredThrough))
                    if (effect.Effect is InvokeIrreversibleToolOutbox tool)
                        Budgets.RestoreToolCharge(batch.CorrelationId, tool.ToolName, tool.IdempotencyKey);
        }
        if (spec.Actors.Any(a => a.Handlers.Any(h => string.Equals(h.HandlerKind, "reminder", StringComparison.Ordinal))))
            StartReminderScheduler();
        OrgTelemetry.RegisterOutboxStatsSource(this);
    }

    public void StartReminderScheduler() => StartReminderScheduler(allowClosing: false);

    private void StartReminderScheduler(bool allowClosing)
    {
        lock (_reminderSchedulerLock)
        {
            if (_disposed && !allowClosing) throw new ObjectDisposedException(nameof(OrgFabricEngine));
            if (_shutdownComplete) return;
            ReminderDispatcher ??= new ReminderScheduler(Reminders, DispatchReminderWithAcknowledgementAsync, TimeProvider,
                drainTimeout: TimeSpan.Zero, acknowledge: false);
        }
    }

    private void WakeReminderScheduler()
    {
        StartReminderScheduler(allowClosing: true);
        // The local directory store notifies the scheduler with the actual due time.
        if (Reminders is not JsonDirReminderStore) ReminderDispatcher?.SignalWakeup();
    }

    /// <summary>
    /// After the host has permanently fenced and drained this correlation across all producers,
    /// release its in-memory tool replay keys. The store scan is a backstop, not a distributed
    /// fence. Pending batches, including dead letters, prevent finalization.
    /// </summary>
    public async Task<bool> TryFinalizeToolHistoryAsync(string correlationId, CancellationToken ct = default)
    {
        var entries = await ActorStore.LoadAllAsync(Current.Actors, ct).ConfigureAwait(false);
        if (entries.Any(entry => entry.PendingBatches.Any(batch => batch.CorrelationId == correlationId)))
            return false;
        ct.ThrowIfCancellationRequested();
        return Budgets.TryFinalizeToolHistory(correlationId);
    }

    /// <summary>
    /// Replays any uncommitted post-commit outbox items persisted before a process crash,
    /// then drains any resulting messages and clears each actor's pending outbox.
    /// </summary>
    public async Task<int> RecoverPendingOutboxesAsync(CancellationToken ct = default, bool isolateFailures = false)
    {
        using var delivery = EnterDelivery(ct);
        ct = delivery.Token;
        var entries = await ActorStore.LoadAllAsync(Current.Actors, ct).ConfigureAwait(false);
        int recovered = 0;
        foreach (var entry in entries)
        {
            if (!Current.Actors.TryGetValue(entry.ActorName, out var actor)) continue;
            foreach (var batch in entry.PendingBatches)
            {
                if (batch.Dead) continue;
                try
                {
                    if (!await DeliverStoredAsync((actor, entry.Key, batch), _enclosing.Begin(), ct).ConfigureAwait(false)) continue;
                    OrgTelemetry.OutboxRecovered.Add(1,
                        new KeyValuePair<string, object?>("org.name", Current.Spec.Name),
                        new KeyValuePair<string, object?>("reason", "startup"));
                    recovered += batch.Effects.Count + batch.ReplayEnvelopes.Count;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is UnknownEmitTargetException or ToolBudgetExceededException or MemoryAccessDeniedException or OutboxRetryWindowException)
                {
                    // Permanently dead-lettered by its delivery; continue recovering healthy batches.
                }
                catch (Exception) when (isolateFailures)
                {
                    // Failure and dead-letter transition were already recorded on the batch.
                }
            }
        }
        return recovered;
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeLock)
        {
            if (_disposeTask is null)
            {
                _disposed = true;
                if (_activeDeliveries == 0)
                {
                    _shutdownComplete = true;
                    _deliveriesDrained.TrySetResult();
                }
                _disposeTask = DisposeCoreAsync();
            }
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        try { await _deliveriesDrained.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            // An adapter that ignores cancellation may outlive shutdown; its delivery must not continue once it returns.
            lock (_disposeLock) _shutdownComplete = true;
            try { _shutdown.Cancel(); }
            catch (AggregateException ex) when (ex.InnerExceptions.All(error => error is not ObjectDisposedException))
            {
                _events.WriteError($"[autoorg.shutdown] cancellation callback failed: {ex}");
            }
        }
        _outboxLeases.Close();
        await InternalDelivery.DisposeAsync().ConfigureAwait(false);
        await Timers.DisposeAsync().ConfigureAwait(false);
        ReminderScheduler? remDisp;
        lock (_reminderSchedulerLock)
        {
            remDisp = ReminderDispatcher;
            ReminderDispatcher = null;
        }
        if (remDisp is not null)
            await remDisp.DisposeAsync().ConfigureAwait(false);
        if (_ownsReminderStore && Reminders is IDisposable dispRem)
        {
            try { dispRem.Dispose(); } catch { }
        }
        foreach (var driver in _drivers.All)
        {
            try { await driver.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        foreach (var tool in _tools.Values)
            if (tool is IDisposable d) d.Dispose();
        if (Sandboxes is not null)
        {
            try { await Sandboxes.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _shutdown.Dispose();
    }

    /// <summary>Admits a root delivery before shutdown, or a scheduler/recovery continuation while it is still draining.</summary>
    private DeliveryLease EnterDelivery(CancellationToken ct, bool allowClosing = false)
    {
        lock (_disposeLock)
        {
            if (_disposed && (!allowClosing || _shutdownComplete))
                throw new ObjectDisposedException(nameof(OrgFabricEngine));
            var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            _activeDeliveries++;
            return new DeliveryLease(this, linked);
        }
    }

    private void LeaveDelivery()
    {
        lock (_disposeLock)
        {
            if (--_activeDeliveries == 0 && _disposed)
            {
                _shutdownComplete = true;
                _deliveriesDrained.TrySetResult();
            }
        }
    }

    private Task TrackDeliveryAsync(Func<CancellationToken, Task> work, CancellationToken ct, bool allowClosing = false)
    {
        var delivery = EnterDelivery(ct, allowClosing);
        return RunTrackedAsync(delivery, work);
    }

    private static async Task RunTrackedAsync(DeliveryLease delivery, Func<CancellationToken, Task> work)
    {
        using (delivery)
            await work(delivery.Token).ConfigureAwait(false);
    }

    private sealed class DeliveryLease(OrgFabricEngine engine, CancellationTokenSource linked) : IDisposable
    {
        private int _disposed;
        public CancellationToken Token => linked.Token;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            linked.Dispose();
            engine.LeaveDelivery();
        }
    }

    public OrgFabricEngine RegisterExternalAgent(string agentName, Func<AgentCapabilityShell, AIAgent> factory)
    {
        if (!Current.Agents.ContainsKey(agentName))
            throw new KeyNotFoundException($"Agent '{agentName}' is not declared in active OrgBundle '{Current.Spec.Name}'.");
        _agentTurns.RegisterExternalAgent(agentName, factory);
        return this;
    }

    /// <summary>
    /// Zero-rebuild Plane 1 hot-swap: permitted ONLY when the new bundle passes ProofPolicy AND keeps identical contract_sha256.
    /// </summary>
    public void HotSwapBundle(OrgBundle nextBundle)
        => UpgradeBundleAsync(nextBundle, UpgradePolicy.MigrateInPlace).GetAwaiter().GetResult();

    /// <summary>Throws what an upgrade to <paramref name="nextBundle"/> would refuse it for, without changing anything.</summary>
    /// <exception cref="OrgBundleIntegrityException">The bundle's proof or contract doesn't allow it.</exception>
    /// <exception cref="OrgBindingsValidationException">The bindings don't fit the bundle.</exception>
    public void CheckUpgrade(OrgBundle nextBundle)
    {
        var current = Current;
        if (!nextBundle.CanHotSwapFrom(current.Bundle, _proofPolicy, _proofTrust, out var reason))
            throw new OrgBundleIntegrityException(reason);
        BundleVersion.Load(nextBundle, _config, current);
    }

    /// <summary>
    /// Zero-downtime bundle upgrade supporting both declarative in-place actor state migration (`MigrateInPlace`)
    /// and pinned in-flight draining (`DrainInFlight`) for active actor instances.
    /// </summary>
    public async Task<int> UpgradeBundleAsync(
        OrgBundle nextBundle,
        UpgradePolicy policy = UpgradePolicy.MigrateInPlace,
        CancellationToken ct = default)
    {
        using var paused = await _instances.PauseTurnsAsync(ct).ConfigureAwait(false);
        if (!nextBundle.CanHotSwapFrom(Current.Bundle, _proofPolicy, _proofTrust, out var reason))
            throw new OrgBundleIntegrityException(reason);

        // The conservation contract pins the entire IR. A metadata refresh must not migrate
        // cached actor snapshots over newer commits from another replica.
        if (nextBundle.Spec.Verifications.Any(v => v.ConservationClaims.Count > 0))
        {
            _instances.Activate(Current with { Bundle = nextBundle });
            return 0;
        }

        // Everything that can refuse the bundle comes first, so a failure leaves the current one fully active.
        var previous = Current;
        var upgraded = BundleVersion.Load(nextBundle, _config, previous);
        using var memory = Memory.PrepareUpgrade(nextBundle.Spec);

        int affected = 0;
        if (policy == UpgradePolicy.DrainInFlight)
        {
            foreach (var (actorName, byKey) in _instances.States)
            {
                if (!previous.Actors.ContainsKey(actorName)) continue;
                foreach (var key in byKey.Keys)
                {
                    // Preserve any earlier v1 pin on repeated DrainInFlight upgrades!
                    if (_instances.TryPin(actorName, key, previous))
                        affected++;
                }
            }
        }
        else
        {
            var nextActorsMap = nextBundle.Spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
            if (ActorStore.IsDistributed)
            {
                // Include keys first written by another replica since this engine started.
                foreach (var entry in await ActorStore.LoadAllAsync(previous.Actors, ct).ConfigureAwait(false))
                    if (_instances.States.TryGetValue(entry.ActorName, out var instances))
                        instances.TryAdd(entry.Key, entry.State);
            }
            foreach (var (actorName, byKey) in _instances.States)
            {
                if (!nextActorsMap.TryGetValue(actorName, out var nextDecl)) continue;
                foreach (var key in byKey.Keys.ToList())
                {
                    var source = _instances.VersionOf(actorName, key);
                    var srcVersion = source.Spec.Version;
                    var mig = nextBundle.Spec.Migrations.FirstOrDefault(m => string.Equals(m.FromVersion, srcVersion, StringComparison.Ordinal));

                    var keyGate = InternalDelivery.GetKeyLock($"{actorName}:{key}");
                    using var keyLock = await keyGate.AcquireUnboundedAsync(isRetry: true, ct).ConfigureAwait(false);
                    if (_instances.Read(actorName, key) is { } oldState)
                    {
                        await using var turn = await ActorStore.OpenTurnAsync(actorName, key, ct).ConfigureAwait(false);
                        if (ActorStore.IsDistributed)
                        {
                            var storedDecl = source.Actors.GetValueOrDefault(actorName) ?? nextDecl;
                            // A peer may already have changed the field types. Read the version before coercion.
                            var fresh = await ActorStore.LoadOneAsync(actorName, key, storedDecl with { StateFields = [] }, ct).ConfigureAwait(false);
                            if (fresh is not null && fresh.State.ActorVersion == nextBundle.Spec.Version)
                            {
                                byKey[key] = ActorStateCodec.WithDeclaredStateTypes(fresh, nextDecl).State;
                                continue;
                            }
                            if (fresh?.State.ActorVersion is { } stored && stored != srcVersion)
                                throw new InvalidOperationException($"Cannot migrate {actorName} from {srcVersion}: persisted version is {stored}.");
                            if (fresh is not null) oldState = ActorStateCodec.WithDeclaredStateTypes(fresh, storedDecl).State;
                        }
                        var migrated = StateMigrator.MigrateActorState(nextDecl, oldState, mig);
                        if (ActorStore.IsDistributed) migrated.ActorVersion = nextBundle.Spec.Version;
                        await turn.CommitAsync(migrated, ct: ct).ConfigureAwait(false);
                        _instances.Publish(actorName, key, migrated);
                        affected++;
                    }
                }
            }
            _instances.ClearPins();
        }

        // Memory goes first: a turn that starts under the new bundle must never meet the old grants.
        memory.Activate();
        _instances.Activate(upgraded);
        _budgetGate.UpdateRules(nextBundle.Spec);

        RecordFlight("system", "OrgFabric", "BUNDLE_HOT_SWAPPED",
            $"policy={policy} affected={affected} law_sha256={nextBundle.LawSha256[..12]} (contract_sha256 preserved={nextBundle.ContractSha256[..12]})");
        return affected;
    }

    /// <summary>A store's content as hosts show it, or null when the active bundle has no such store.</summary>
    public static Dictionary<string, object>? MemorySnapshot(ScopedMemoryBroker memory, string storeName,
        string? orgId = null, MemoryDecl? declaration = null)
        => memory.FindView(storeName) is { } view ? MemorySnapshot(view, storeName, orgId, declaration) : null;

    internal static Dictionary<string, object> MemorySnapshot(MemoryStoreView view, string storeName,
        string? orgId = null, MemoryDecl? declaration = null)
    {
        var fields = new Dictionary<string, object>
        {
            ["canonical"] = view.Canonical,
            ["staged"] = view.Staged.Select(s => new { proposedBy = s.ProposedBy, entry = s.Entry }).ToList()
        };
        if (declaration is null)
            fields["storeName"] = storeName;
        else
        {
            fields["kind"] = declaration.Kind.ToString();
            fields["classification"] = declaration.Classification;
        }
        if (orgId is not null) fields["orgId"] = orgId;
        if (view.SupportsConditionalCuration)
            fields["conditionalCuration"] = true;
        return fields;
    }

    public void BroadcastMemorySnapshot(string storeName, string corrId = "system")
        => _events.BroadcastMemorySnapshot(Memory, storeName, corrId);

    public IReadOnlyList<FlightEvent> FlightLog => _events.Flights;
    public IReadOnlyCollection<string> Escalations => _events.Escalations;

    public IReadOnlyList<string> GetAgentCapabilityToolNames(string agentName)
    {
        var activation = new AgentActivation(
            Current.Agents[agentName], Current.Bundle.LawSha256, "inspect", "inspect", "inspect", "inspect", new Dictionary<string, object?>());
        var turn = new AgentToolContext(activation, new AgentToolUse(), new AgentTurnDelivery(_router, _enclosing.Begin(), activation.EnvelopeId));
        return _toolbox.Build(turn).Select(t => t.Name).ToList();
    }

    public IReadOnlyDictionary<string, object?>? GetActorState(string actorName, string key)
        => _instances.Read(actorName, key)?.SnapshotForSerialization();

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>> GetAllActorStates()
    {
        var res = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>>(StringComparer.Ordinal);
        foreach (var (an, byKey) in _instances.States)
        {
            var inner = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);
            foreach (var (k, st) in byKey)
                inner[k] = (st ?? _instances.Read(an, k)!).SnapshotForSerialization();
            res[an] = inner;
        }
        return res;
    }

    public ActorKeyPage QueryActorKeys(string actorName, string? prefix = null, int limit = 50, int offset = 0)
    {
        limit = Math.Clamp(limit, 1, 500);
        offset = Math.Max(0, offset);
        if (!_instances.States.TryGetValue(actorName, out var byKey))
            return new ActorKeyPage(actorName, 0, []);
        var keys = new List<string>();
        foreach (var key in byKey.Keys)
        {
            if (string.IsNullOrEmpty(prefix) || key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                keys.Add(key);
        }
        keys.Sort(StringComparer.Ordinal);
        var total = keys.Count;
        var page = offset >= total ? [] : keys.Skip(offset).Take(limit).ToArray();
        return new ActorKeyPage(actorName, total, page);
    }

    public OrgTelemetrySnapshot GetTelemetrySnapshot() => _events.Telemetry.GetSnapshot(_events.FlightCount);

    public CorrelationQueryPage QueryCorrelations(
        string? actor = null,
        string? status = null,
        long? minLatencyMs = null,
        string? query = null,
        string? sort = null,
        int limit = 50,
        int offset = 0)
        => _events.Telemetry.QueryCorrelations(actor, status, minLatencyMs, query, sort, limit, offset);

    public FlightQueryPage QueryFlights(
        string? correlationId = null,
        string? actor = null,
        string? kind = null,
        DateTimeOffset? since = null,
        int limit = 200,
        int offset = 0)
        => _events.Query(correlationId, actor, kind, since, limit, offset);

    /// <summary>
    /// Seeds the in-memory flight log and telemetry with events a host persisted from <see cref="OnSignal"/> before a
    /// restart. Call it before any traffic; no signals are raised.
    /// </summary>
    public void RestoreFlightLog(IReadOnlyList<FlightEvent> events) => _events.Restore(events);

    /// <summary>Adds events that another process of the same organization recorded. No signals are raised.</summary>
    public void AddFlights(IReadOnlyList<FlightEvent> events) => _events.Add(events);

    /// <summary>
    /// Reads every actor's state from a store that other processes also write to, for a caller about to show it. Turns read
    /// their own state under a lock and don't depend on this.
    /// </summary>
    public async Task RefreshActorStatesAsync(CancellationToken ct = default)
    {
        if (!ActorStore.IsDistributed) return;
        foreach (var entry in await ActorStore.LoadAllAsync(Current.Actors, ct).ConfigureAwait(false))
            if (_instances.States.TryGetValue(entry.ActorName, out var byKey)) byKey[entry.Key] = entry.State;
    }

    private void RecordFlight(string corrId, string principal, string kind, string detail, long ms = 0, int inTok = 0, int outTok = 0, double? costUsd = null)
        => _events.RecordFlight(corrId, principal, kind, detail, ms, inTok, outTok, costUsd);

    /// <summary>Routes an envelope that enters the engine here, then delivers everything it causes.</summary>
    private Task RouteAsync(OrgEnvelope env, DeliveryContext context, CancellationToken ct)
        => _batches.RunCascadeAsync(context, () => _router.RouteAsync(env, context, ct), ct);

    /// <summary>Delivers a batch loaded from the store, then everything it causes. Returns false when the batch isn't finished.</summary>
    private async Task<bool> DeliverStoredAsync(CommittedBatch batch, DeliveryContext context, CancellationToken ct)
    {
        var delivered = false;
        await _batches.RunCascadeAsync(context,
            async () => delivered = await _batches.DeliverAsync(batch, context, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        return delivered;
    }

    private void RecordExternalInput(OrgEnvelope env)
    {
        _events.EmitNodeStatus(env.CorrelationId, env.Sender, "active", env.MsgType);
        _events.EmitPacket(env.CorrelationId, env.Sender, env.Target, env.MsgType, "external");
        RecordFlight(env.CorrelationId, $"World:{env.Sender}", "EXTERNAL_IN", $"{env.MsgType} -> {env.Target}");
        _events.EmitNodeStatus(env.CorrelationId, env.Sender, "idle");
    }

    private void ValidateSubmission(string correlationId, string msgType, IReadOnlyDictionary<string, object?> payload, bool allowClosing = false)
    {
        if (_disposed && !allowClosing) throw new ObjectDisposedException(nameof(OrgFabricEngine));
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);
        ArgumentNullException.ThrowIfNull(payload);
        OrgValueTypes.ValidateIngressPayload(Current.Spec, msgType, payload);
    }

    public Task SubmitExternalAsync(
        string correlationId,
        string externalSender,
        string target,
        string msgType,
        Dictionary<string, object?> payload,
        string? envelopeId = null,
        CancellationToken ct = default,
        bool receiverCommitOnly = false,
        bool ingressRoot = false)
        => SubmitExternalAsync(correlationId, externalSender, target, msgType, payload, envelopeId, ct, receiverCommitOnly, ingressRoot, hopCount: 0);

    /// <param name="hopCount">Its hops so far, for <c>[delivery] max_hops</c>, when it was forwarded from another pod.</param>
    /// <param name="rootEnvelopeId">The inbox entry this cascade belongs to, when it was forwarded from another pod.</param>
    public Task SubmitExternalAsync(
        string correlationId,
        string externalSender,
        string target,
        string msgType,
        Dictionary<string, object?> payload,
        string? envelopeId,
        CancellationToken ct,
        bool receiverCommitOnly,
        bool ingressRoot,
        int hopCount,
        string? rootEnvelopeId = null)
    {
        var delivery = EnterDelivery(ct);
        try
        {
            ValidateSubmission(correlationId, msgType, payload, allowClosing: true);
            var context = _enclosing.Begin();
            context = context with
            {
                InboxRoot = rootEnvelopeId ?? context.InboxRoot,
                HopCount = hopCount,
                IngressRoot = ingressRoot,
                // Nobody reads this list: the caller asked to leave the batches for recovery.
                Committed = receiverCommitOnly ? [] : null
            };
            var id = envelopeId ?? $"env_{Guid.NewGuid():N}"[..16];
            var env = new OrgEnvelope(id, correlationId, externalSender, target, msgType, payload, context.InboxRoot ?? id);
            RecordExternalInput(env);
            return RunTrackedAsync(delivery, token => RouteAsync(env, context, token));
        }
        catch
        {
            delivery.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Delivers an emit of an actor that another host runs (such as an Orleans grain). Transient receiver and agent failures of a
    /// stored emit are thrown, so that its outbox retries or dead-letters it instead of acknowledging a lost turn.
    /// </summary>
    /// <param name="hopCount">The emit's own hop, for <c>[delivery] max_hops</c>.</param>
    /// <param name="isStored">
    /// False for a stateless actor's emit. A retry would run its other effects again, so it waits for a busy receiver, and an
    /// agent's failure is escalated instead of thrown.
    /// </param>
    /// <param name="isRetry">The emit was sent before, so it goes ahead of first deliveries at a receiver with a limit.</param>
    /// <param name="firstFailedAtUtc">When it first failed. Once the retry window since then is over, an agent's turn doesn't start.</param>
    /// <exception cref="DeliveryDeferredException">
    /// The emit is stored, and the receiver stayed at its <c>[delivery.targets]</c> limit for <c>receiver_wait_ms</c>. Send the emit again later, without counting a failure.
    /// </exception>
    public Task DispatchInternalOutboxEmitAsync(
        string correlationId,
        string sender,
        string target,
        string msgType,
        Dictionary<string, object?> payload,
        string envelopeId,
        string? inboxRootEnvelopeId = null,
        CancellationToken ct = default,
        int hopCount = 0,
        bool isStored = true,
        bool isRetry = false,
        DateTimeOffset? firstFailedAtUtc = null)
    {
        void CheckWindow()
        {
            if (OutboxRetry.IsWindowOver(firstFailedAtUtc, TimeProvider.GetUtcNow()))
                throw new OutboxRetryWindowException(firstFailedAtUtc!.Value, lastError: null);
        }

        var context = _enclosing.Begin() with { CheckWindow = firstFailedAtUtc is null ? null : CheckWindow, FailingSince = () => firstFailedAtUtc };
        var root = inboxRootEnvelopeId ?? context.InboxRoot ?? envelopeId;
        return TrackDeliveryAsync(token => RouteAsync(
            new OrgEnvelope(envelopeId, correlationId, sender, target, msgType, payload, root),
            context with { InboxRoot = root, Internal = isStored, Retry = isRetry, HopCount = hopCount }, token), ct);
    }

    /// <summary>
    /// Runs <paramref name="env"/> up to its durable receiver point (see <see cref="IOrgIngressEngine.SubmitExternalWithHandoffAsync"/>).
    /// A local stateful actor returns right after its commit with the outbox batch in <see cref="IngressHandoff.Pending"/>;
    /// a forwarded one returns once the owner committed (the owner delivers its own batch, <see cref="IngressHandoff.CascadeOnOwner"/>),
    /// or, with <paramref name="awaitForwardedCascade"/>, once the owner's whole cascade drained. Agents and stateless
    /// actors return after the full local drain, so their in-memory emits are never handed off early.
    /// </summary>
    public Task<IngressHandoff> SubmitExternalWithHandoffAsync(OrgEnvelope env, CancellationToken ct = default, bool awaitForwardedCascade = false)
        => SubmitExternalWithHandoffAsync(env, ct, awaitForwardedCascade, hopCount: 0);

    public async Task<IngressHandoff> SubmitExternalWithHandoffAsync(OrgEnvelope env, CancellationToken ct, bool awaitForwardedCascade, int hopCount)
    {
        using var delivery = EnterDelivery(ct);
        ct = delivery.Token;
        ValidateSubmission(env.CorrelationId, env.MsgType, env.Payload, allowClosing: true);
        RecordExternalInput(env);
        var context = _enclosing.Begin();
        var root = env.RootEnvelopeId ?? context.InboxRoot ?? env.EnvelopeId;
        env = env with { RootEnvelopeId = root };
        var pending = new List<CommittedBatch>();
        var handoff = new HandoffReport(env.EnvelopeId);
        var tally = new DeliveryTally();
        await RouteAsync(env, context with
        {
            InboxRoot = root,
            HopCount = hopCount,
            AwaitForwardedCascade = awaitForwardedCascade || context.AwaitForwardedCascade,
            Committed = pending,
            Handoff = handoff,
            Tally = tally
        }, ct).ConfigureAwait(false);

        var outcome = handoff.Outcome ?? InboxOutcome.Committed;
        // A redelivered root is ignored here, but the delivery that committed it may still own undelivered batches.
        var incomplete = tally.LeftBatches
            || (outcome == InboxOutcome.DuplicateIgnored && !handoff.CascadeOnOwner
                && await HasPendingBatchesAsync(env, ct).ConfigureAwait(false));
        return new IngressHandoff(outcome, pending, handoff.ExecutedPod ?? "", handoff.CascadeOnOwner, root, incomplete);
    }

    private async Task<bool> HasPendingBatchesAsync(OrgEnvelope env, CancellationToken ct)
    {
        if (!Current.Actors.TryGetValue(env.Target, out var actor) || actor.IsStateless) return false;
        var stored = await ActorStore.LoadOneAsync(actor.Name, OrgStepKernel.ResolveEntityKey(actor, env.Payload), actor, ct).ConfigureAwait(false);
        return stored is not null && stored.PendingBatches.Count > 0;
    }

    /// <summary>
    /// Delivers the outbox batches a handoff left pending, in order, under the usual batch leases. Returns false when
    /// any batch of the cascade was skipped (another deliverer holds or took its lease), so the caller cannot claim the
    /// cascade finished.
    /// </summary>
    public async Task<bool> DeliverPendingAsync(IngressHandoff handoff, CancellationToken ct = default, bool awaitForwardedCascade = false)
    {
        using var delivery = EnterDelivery(ct);
        ct = delivery.Token;
        var tally = new DeliveryTally();
        foreach (var batch in handoff.Pending)
        {
            var context = _enclosing.Begin();
            await DeliverStoredAsync(batch, context with
            {
                InboxRoot = handoff.RootEnvelopeId ?? context.InboxRoot,
                AwaitForwardedCascade = awaitForwardedCascade || context.AwaitForwardedCascade,
                Tally = tally
            }, ct).ConfigureAwait(false);
        }
        return !tally.LeftBatches;
    }

    public void RecordIngressEvent(string correlationId, string kind, string detail)
        => RecordFlight(correlationId, "Ingress", kind, detail);

    /// <summary>For a host that keeps its own outboxes: whether a delivery that failed with this error can succeed later.</summary>
    public static DeliveryFailureKind KindOfDeliveryFailure(Exception error) => BatchDelivery.KindOf(error, failedEffect: null);

    /// <summary>For a host that keeps its own outboxes: records what happened to one of its effects.</summary>
    public void RecordOutboxEvent(string correlationId, string actorName, string key, string kind, string detail)
        => RecordFlight(correlationId, $"{actorName}[{key}]", kind, detail);

    /// <summary>For a host that keeps its own outboxes: a message to an agent was given up, so its role takes over.</summary>
    public void RecordUndeliveredAgentMessage(string correlationId, string agentName, string errorType)
    {
        if (Current.Agents.TryGetValue(agentName, out var binding))
            _events.RecordHarnessEscalation(correlationId, binding.Agent, "AGENT_ERROR_ESCALATE", $"ModelError:{errorType}");
    }

    public void RecordEmitTargetRemoved(string correlationId, string sender, string target, string msgType)
        => _events.RecordEmitTargetRemoved(Current.Spec.Name, correlationId, sender, target, msgType);

    public async Task<int> PollDueRemindersAsync(CancellationToken ct = default)
    {
        using var delivery = EnterDelivery(ct);
        ct = delivery.Token;
        var due = await Reminders.ClaimDueAsync(ct: ct).ConfigureAwait(false);
        foreach (var tick in due)
        {
            ct.ThrowIfCancellationRequested();
            await ReminderScheduler.DispatchTickAsync(Reminders, DispatchReminderTickAsync, tick, ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        return due.Count;
    }

    private Task DispatchReminderTickAsync(DueReminderTick tick, CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (Current.Actors.TryGetValue(tick.ActorName, out var decl) && decl.KeyBy is not null)
            payload[decl.KeyBy.Name] = tick.Key;
        var schedTag = string.IsNullOrEmpty(tick.ScheduleId) ? "" : $"{tick.ScheduleId}_";
        var envId = $"rem_{tick.ActorName}_{tick.Key}_{tick.ReminderName}_{schedTag}{tick.TickSeq}";
        return SubmitScheduledAsync(tick.CorrelationId, OrgStepKernel.ReminderSender, tick.ActorName,
            OrgStepKernel.ReminderMsgType(tick.ReminderName), payload, envId, ct);
    }

    private async Task DispatchReminderWithAcknowledgementAsync(DueReminderTick tick, CancellationToken ct)
    {
        using var delivery = EnterDelivery(ct, allowClosing: true);
        await ReminderScheduler.DispatchTickAsync(Reminders, DispatchReminderTickAsync, tick, delivery.Token).ConfigureAwait(false);
    }

    private Task DispatchTimerFireAsync(ScheduledTimerFire fire, CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (Current.Actors.TryGetValue(fire.ActorName, out var decl) && decl.KeyBy is not null)
            payload[decl.KeyBy.Name] = fire.Key;
        var envId = $"tmr_{fire.ActorName}_{fire.Key}_{fire.TimerName}_{fire.ScheduleId}_{fire.TickSeq}";
        return SubmitScheduledAsync(fire.CorrelationId, OrgStepKernel.TimerSender, fire.ActorName,
            OrgStepKernel.TimerMsgType(fire.TimerName), payload, envId, ct);
    }

    private Task SubmitScheduledAsync(string correlationId, string sender, string target, string msgType,
        Dictionary<string, object?> payload, string envelopeId, CancellationToken ct)
    {
        var delivery = EnterDelivery(ct, allowClosing: true);
        try
        {
            ValidateSubmission(correlationId, msgType, payload, allowClosing: true);
            var context = _enclosing.Begin();
            var env = new OrgEnvelope(envelopeId, correlationId, sender, target, msgType, payload, context.InboxRoot ?? envelopeId);
            RecordExternalInput(env);
            return RunTrackedAsync(delivery, token => RouteAsync(env, context, token));
        }
        catch
        {
            delivery.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Redelivers stale batches, including deferred remote receiver work, using original
    /// effect identities and acknowledging each completed batch separately.
    /// </summary>
    /// <param name="minAge">Zero for everything that is due, when a host starts.</param>
    public async Task<int> RecoverStaleDistributedOutboxesAsync(TimeSpan minAge, CancellationToken ct = default)
    {
        var callerToken = ct;
        using var delivery = EnterDelivery(ct);
        ct = delivery.Token;
        var stale = await ActorStore.LoadStalePendingOutboxesAsync(Current.Actors, minAge, ct).ConfigureAwait(false);
        // Several actors at once, those that never failed first: a tool that is down can hold each of its calls until they time out.
        var waiting = new ConcurrentQueue<ActorPersistedEntry>(stale.OrderBy(entry => entry.PendingBatches.Any(b => b.FirstFailedAtUtc is not null)));
        var recovered = 0;
        var workers = new List<Task>();
        while (workers.Count < Math.Min(stale.Count, RecoveryConcurrency))
        {
            ct.ThrowIfCancellationRequested();
            if (!_recoverySlots.Wait(0, CancellationToken.None)) break;
            DeliveryLease worker;
            try { worker = EnterDelivery(callerToken, allowClosing: true); }
            catch { _recoverySlots.Release(); throw; }
            workers.Add(Task.Run(() => RunTrackedAsync(worker, WorkAsync), CancellationToken.None));
        }

        // A call that hangs keeps its slot, but the next sweep must still find what the other actors have to retry.
        try { await Task.WhenAll(workers).WaitAsync(RecoveryWait, CancellationToken.None).ConfigureAwait(false); }
        catch (TimeoutException) { waiting.Clear(); }
        ct.ThrowIfCancellationRequested();
        return Volatile.Read(ref recovered);

        async Task WorkAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested && waiting.TryDequeue(out var candidate))
                {
                    if (!Current.Actors.TryGetValue(candidate.ActorName, out var actor)) continue;
                    foreach (var batch in candidate.PendingBatches)
                    {
                        try
                        {
                            if (!await DeliverStoredAsync((actor, candidate.Key, batch), _enclosing.Begin(), token).ConfigureAwait(false)) continue;
                            OrgTelemetry.OutboxRecovered.Add(1,
                                new KeyValuePair<string, object?>("org.name", Current.Spec.Name),
                                new KeyValuePair<string, object?>("reason", minAge == TimeSpan.Zero ? "startup" : "reaper"));
                            Interlocked.Increment(ref recovered);
                        }
                        catch (Exception)
                        {
                            // Failure and dead-letter transition were already recorded on the batch.
                        }
                        if (token.IsCancellationRequested) return;
                    }
                }
            }
            finally { _recoverySlots.Release(); }
        }
    }

    private readonly SemaphoreSlim _recoverySlots = new(RecoveryConcurrency, RecoveryConcurrency);

    /// <summary>How long a recovery sweep waits for its deliveries. Those that take longer go on, and the next sweep starts beside them.</summary>
    public TimeSpan RecoveryWait { get; set; } = TimeSpan.FromSeconds(10);

    private const int RecoveryConcurrency = 8;

    /// <param name="GivesUpAtUtc">When its retry window ends. A failure that isn't temporary can end the retries earlier.</param>
    /// <param name="NeedsConfirmation">The window is over and delivering it could repeat a tool call, so someone has to check first.</param>
    public sealed record FailedOutboxBatchInfo(
        string ActorName, string Key, ActorDeliveryBatch Batch, DateTimeOffset? GivesUpAtUtc, bool NeedsConfirmation);

    public enum OutboxBatchChange
    {
        Done,
        NotFound,
        /// <summary>The batch isn't dead, or isn't retrying, as the operation expects.</summary>
        WrongStatus,
        /// <summary>It isn't in the <see cref="ActorDeliveryBatch.Version"/> that the request was made for.</summary>
        Changed,
        NeedsConfirmation,
        /// <summary>A delivery attempt is running, and may still succeed.</summary>
        Delivering,
        /// <summary>The batch didn't stop at a tool call that was sent and failed.</summary>
        NoFailedCall
    }

    /// <summary>What an operator's request did. The actor is null when no batch has that id.</summary>
    public readonly record struct OutboxBatchResult(OutboxBatchChange Change, string? ActorName = null, string? Key = null);

    public Task<IReadOnlyList<FailedOutboxBatchInfo>> ListDeadOutboxBatchesAsync(CancellationToken ct = default)
        => ListFailedAsync(batch => batch.Dead, ct);

    /// <summary>Batches that failed and will be tried again without anyone's help.</summary>
    public Task<IReadOnlyList<FailedOutboxBatchInfo>> ListRetryingOutboxBatchesAsync(CancellationToken ct = default)
        => ListFailedAsync(batch => !batch.Dead && batch.FirstFailedAtUtc is not null, ct);

    /// <summary>Both kinds, read once: dead batches and those that are still retried.</summary>
    public Task<IReadOnlyList<FailedOutboxBatchInfo>> ListFailedOutboxBatchesAsync(CancellationToken ct = default)
        => ListFailedAsync(batch => batch.Dead || batch.FirstFailedAtUtc is not null, ct);

    private async Task<IReadOnlyList<FailedOutboxBatchInfo>> ListFailedAsync(Func<ActorDeliveryBatch, bool> include, CancellationToken ct)
        => (await ActorStore.LoadAllAsync(Current.Actors, ct).ConfigureAwait(false))
            .SelectMany(entry => entry.PendingBatches.Where(include).Select(batch => new FailedOutboxBatchInfo(
                entry.ActorName, entry.Key, batch, batch.FirstFailedAtUtc + OutboxRetry.Window, NeedsConfirmation(batch))))
            .ToList();

    private bool NeedsConfirmation(ActorDeliveryBatch batch)
        => OutboxRetry.IsWindowOver(batch.FirstFailedAtUtc, TimeProvider.GetUtcNow()) && _batches.MayRepeatToolCall(batch);

    private async Task<(ActorDecl Actor, string Key, ActorDeliveryBatch Batch)?> FindBatchAsync(string batchId, CancellationToken ct)
    {
        var actors = Current.Actors;
        foreach (var entry in await ActorStore.LoadAllAsync(actors, ct).ConfigureAwait(false))
            if (entry.PendingBatches.FirstOrDefault(b => b.BatchId == batchId) is { } batch)
                return (actors[entry.ActorName], entry.Key, batch);
        return null;
    }

    /// <summary>Delivers a dead batch again, at the next recovery.</summary>
    /// <param name="confirmed">Someone checked that repeating its tool call is safe. The retry window starts again then.</param>
    /// <param name="version">Only while it is still in this <see cref="ActorDeliveryBatch.Version"/>. Null for any.</param>
    public Task<OutboxBatchResult> RequeueDeadOutboxBatchAsync(string batchId, bool confirmed = false, string? version = null, CancellationToken ct = default)
        => RequeueAsync(batchId, dead: true, confirmed, version, ct);

    /// <summary>Tries a retrying batch at the next recovery instead of at its next attempt.</summary>
    public Task<OutboxBatchResult> RetryOutboxBatchNowAsync(string batchId, string? version = null, CancellationToken ct = default)
        => RequeueAsync(batchId, dead: false, confirmed: false, version, ct);

    private Task<OutboxBatchResult> RequeueAsync(string batchId, bool dead, bool confirmed, string? version, CancellationToken ct)
        => ChangeFailedAsync(batchId, dead, version, async (actor, key, batch, owner) =>
        {
            if (!confirmed && NeedsConfirmation(batch)) return OutboxBatchChange.NeedsConfirmation;
            if (!await ActorStore.RequeueClaimedBatchAsync(actor.Name, key, batchId, owner, dead, restartWindow: confirmed, deliveredThrough: 0, ct).ConfigureAwait(false))
                return null;
            RecordFlight(batch.CorrelationId, $"{actor.Name}[{key}]", "OUTBOX_BATCH_REQUEUED",
                $"batch={batchId}{(confirmed ? " confirmed=true" : "")}");
            return OutboxBatchChange.Done;
        }, ct);

    /// <summary>Stops retrying a batch and parks it as dead, so it can be requeued or discarded.</summary>
    public Task<OutboxBatchResult> StopRetryingOutboxBatchAsync(string batchId, string? version = null, CancellationToken ct = default)
        => ChangeFailedAsync(batchId, dead: false, version, async (actor, key, batch, owner) =>
        {
            var failure = new BatchFailure($"Stopped by an operator. Last error: {batch.LastError}", TimeProvider.GetUtcNow(), NextAttemptAtUtc: null, NotSent: true);
            if (await ActorStore.RecordClaimedBatchFailureAsync(actor.Name, key, batchId, owner, failure, ct).ConfigureAwait(false) is not { } stopped)
                return null;
            _batches.RecordStopped(actor, key, stopped);
            return OutboxBatchChange.Done;
        }, ct);

    /// <summary>
    /// Runs <paramref name="change"/> on a failed batch under a lease, so no attempt runs meanwhile and the batch it gets is
    /// current. It returns null when that lease is gone.
    /// </summary>
    private async Task<OutboxBatchResult> ChangeFailedAsync(
        string batchId, bool dead, string? version, Func<ActorDecl, string, ActorDeliveryBatch, string, Task<OutboxBatchChange?>> change, CancellationToken ct)
    {
        if (await FindBatchAsync(batchId, ct).ConfigureAwait(false) is not var (actor, key, found)) return new(OutboxBatchChange.NotFound);
        if (!found.IsFailed(dead)) return new(OutboxBatchChange.WrongStatus, actor.Name, key);
        var result = await _outboxLeases.TryChangeAsync(actor, key, batchId, async (current, owner) => current switch
        {
            null => OutboxBatchChange.NotFound,
            _ when !current.IsFailed(dead) => OutboxBatchChange.WrongStatus,
            _ when version is not null && version != current.Version => OutboxBatchChange.Changed,
            _ => await change(actor, key, current, owner).ConfigureAwait(false)
        }, ct).ConfigureAwait(false);
        return new(result ?? OutboxBatchChange.Delivering, actor.Name, key);
    }

    /// <summary>
    /// Counts the tool call that a dead batch stopped at as done, because someone found that it took effect, and delivers the
    /// rest of the batch at the next recovery. The call isn't made again.
    /// </summary>
    /// <param name="version">Only while it is still in this <see cref="ActorDeliveryBatch.Version"/>. Null for any.</param>
    /// <param name="decidedBy">Who found it, for the flight log.</param>
    public Task<OutboxBatchResult> ConfirmDeadOutboxCallAsync(string batchId, string? version = null, string decidedBy = "operator", CancellationToken ct = default)
        => ChangeFailedAsync(batchId, dead: true, version, async (actor, key, batch, owner) =>
        {
            if (batch.FailedCall is not { } call) return OutboxBatchChange.NoFailedCall;
            if (!await ActorStore.RequeueClaimedBatchAsync(actor.Name, key, batchId, owner, dead: true, restartWindow: false,
                    deliveredThrough: batch.CurrentIndex + 1, ct).ConfigureAwait(false))
                return null;
            RecordFlight(batch.CorrelationId, $"{actor.Name}[{key}]", "OUTBOX_CALL_CONFIRMED",
                $"batch={batchId} by={decidedBy} call={ActorDeliveryBatch.NameOf(call)} idem={call.IdempotencyKey}");
            return OutboxBatchChange.Done;
        }, ct);

    /// <summary>Gives up a dead batch: what it stopped at, and everything after that.</summary>
    /// <param name="version">Only while it is still in this <see cref="ActorDeliveryBatch.Version"/>. Null for any.</param>
    /// <param name="decidedBy">Who gave it up, for the flight log.</param>
    public Task<OutboxBatchResult> DiscardDeadOutboxBatchAsync(string batchId, string? version = null, string decidedBy = "operator", CancellationToken ct = default)
        => ChangeFailedAsync(batchId, dead: true, version, async (actor, key, batch, owner) =>
        {
            if (!await ActorStore.TryAcknowledgeBatchAsync(actor.Name, key, batchId, owner, ct).ConfigureAwait(false)) return null;
            var dropped = batch.EffectsAfterCurrent.Select(ActorDeliveryBatch.NameOf).Concat(batch.ReplaysAfterCurrent.Select(ActorDeliveryBatch.NameOf))
                .Prepend(batch.CurrentName);
            RecordFlight(batch.CorrelationId, $"{actor.Name}[{key}]", "OUTBOX_BATCH_DISCARDED", $"batch={batchId} by={decidedBy} dropped={string.Join(", ", dropped)}");
            return OutboxBatchChange.Done;
        }, ct);

    /// <summary>Signals that a host outside this engine (such as an Orleans grain) starts a turn of a stateful actor.</summary>
    public void RecordActorTurnStarted(OrgEnvelope envelope, string actorName) => _turnLog.Started(envelope, actorName);

    /// <summary>
    /// Writes an actor's turn that a host outside this engine ran to the <c>[telemetry] replay_log</c>, and compares it with the
    /// <c>[shadow]</c> candidate. Call it before the turn commits, while nothing else can change the actor. For a stateless actor,
    /// call it before the turn's effects go out.
    /// </summary>
    /// <param name="lawSha256">The bundle the turn ran under.</param>
    /// <param name="before">The actor's state when the turn began.</param>
    /// <param name="effectResults">The results of its pre-commit effects, in order.</param>
    /// <param name="rebasedStates">For a reentrant turn, the state it continued from after each of those effects. Empty for others.</param>
    public void RecordActorDecision(
        OrgEnvelope envelope, string actorName, string key, string lawSha256, ActorInstanceState before,
        IReadOnlyList<object?> effectResults, IReadOnlyList<ActorInstanceState> rebasedStates, StepOutcome outcome)
        => _turnLog.Decided(envelope, actorName, key, lawSha256, before, effectResults, rebasedStates, outcome);

    /// <summary>Records a finished actor turn that a host outside this engine ran, as this engine records its own.</summary>
    public void RecordActorTurn(OrgEnvelope envelope, ActorDecl actor, string key, StepOutcome outcome, TimeSpan elapsed)
        => _turnLog.FinishedElsewhere(envelope, actor, key, outcome, (long)elapsed.TotalMilliseconds);

    /// <summary>
    /// Runs one pre-commit effect (judge, read-only tool or extern) with this engine's bindings, budgets, telemetry and
    /// flight log. External actor hosts (such as the Microsoft Orleans appliance host) call it so their turns match
    /// in-process ones. <paramref name="callerKey"/> is the actor key, or null when the actor declares none.
    /// </summary>
    public Task<object?> ExecutePreCommitEffectAsync(
        string correlationId,
        string actorName,
        string? callerKey,
        PreCommitEffect effect,
        CancellationToken ct = default)
        => _preCommitEffects.ExecuteAsync(Current, correlationId, actorName, callerKey, effect, ct);

    public async Task DeliverOutputAsync(ExternalOutputEvent output, CancellationToken ct)
    {
        using var delivery = EnterDelivery(ct, allowClosing: _enclosing.Exists);
        ct = delivery.Token;
        if (DeliverExternalOutput is { } deliveries)
            foreach (Func<ExternalOutputEvent, CancellationToken, Task> deliver in deliveries.GetInvocationList())
            {
                ct.ThrowIfCancellationRequested();
                await deliver(output, ct).ConfigureAwait(false);
            }
        ct.ThrowIfCancellationRequested();
        RecordExternalOutput(output);
    }

    /// <summary>Records a delivered <c>emit … -> External</c> and notifies <see cref="OnExternalOutput"/> observers.</summary>
    public void RecordExternalOutput(ExternalOutputEvent output)
    {
        lock (_externalOutputs)
        {
            if (_externalOutputs.Count >= OrgEventLog.MaxInMemoryEntries)
            {
                var oldest = _externalOutputs.Dequeue();
                var bucket = _outputsByCorrelation[oldest.CorrelationId];
                bucket.Dequeue();
                if (bucket.Count == 0) _outputsByCorrelation.Remove(oldest.CorrelationId);
            }
            _externalOutputs.Enqueue(output);
            if (!_outputsByCorrelation.TryGetValue(output.CorrelationId, out var outputs))
                _outputsByCorrelation[output.CorrelationId] = outputs = new();
            outputs.Enqueue(output);
        }
        try { OnExternalOutput?.Invoke(output); } catch { /* observer exceptions never disrupt runtime */ }

        _events.EmitNodeStatus(output.CorrelationId, "External", "success", output.MsgType);
        RecordFlight(output.CorrelationId, output.Sender, "EXTERNAL_OUT", $"{output.MsgType}({OrgEventLog.FormatPayload(output.Payload)})");
    }

    /// <summary>Sink for runtime error logs (agent model failures, dead-lettered outbox batches). Defaults to <see cref="Console.Error"/>.</summary>
    public Action<string>? OnErrorLog
    {
        get => _events.OnErrorLog;
        set => _events.OnErrorLog = value;
    }
}
