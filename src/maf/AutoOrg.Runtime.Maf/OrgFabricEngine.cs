using System.Collections.Concurrent;
using System.Diagnostics;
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
    private OrgBundle _bundle;
    private OrgSpec _spec;
    private OrgStepKernel _kernel;
    private readonly ProofPolicy _proofPolicy;
    private readonly ProofTrustOptions? _proofTrust;
    private readonly OrgRuntimeConfig _config;
    private readonly ModelDriverSet _drivers;
    private readonly Dictionary<string, IOrgToolAdapter> _tools;
    private readonly IRoleTaskHandler _roleTaskHandler;
    private readonly IOrgExternDispatcher? _externDispatcher;
    private readonly OrgEventLog _events = new();
    private readonly ReceiverWaitMeter _receiverWaits;
    private readonly CorrelationFiles _files;
    private readonly BudgetGate _budgetGate;
    private readonly AgentToolbox _toolbox;
    private readonly AgentTurnRunner _agentTurns;

    private Dictionary<string, ActorDecl> _actors;
    private Dictionary<string, AgentBinding> _agents;
    private Dictionary<string, MsgDecl> _messages;
    private Dictionary<string, JudgeDecl> _judges;

    // ActorName -> Key -> Committed ActorInstanceState (with envelope_id deduplication!)
    private sealed record PinnedInstance(
        OrgBundle Bundle,
        OrgStepKernel Kernel,
        ActorDecl Actor,
        Dictionary<string, JudgeDecl> Judges);

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ActorInstanceState>> _actorStates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PinnedInstance> _drainingInstances = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _upgradeGate = new(1, 1);
    private readonly object _activeTurnsLock = new();
    private int _activeTurnCount;
    private TaskCompletionSource<bool>? _turnsDrainedTcs;
    private readonly OutboxDeliveryLeases _outboxLeases;
    private readonly AsyncLocal<Queue<Func<Task>>?> _activeLocalQueue = new();
    private readonly AsyncLocal<int> _currentHopCount = new();
    private readonly AsyncLocal<bool> _isInternalHop = new();
    private readonly AsyncLocal<bool> _isRetryDelivery = new();
    private readonly AsyncLocal<bool> _inInternalPool = new();
    // Agent emits made while a persisted batch flushes; drained before that batch is acknowledged.
    private readonly AsyncLocal<Queue<(OrgEnvelope Envelope, int ParentDepth)>?> _batchAgentEmits = new();
    private readonly AsyncLocal<bool> _forwardingIngressRoot = new();
    private readonly AsyncLocal<bool> _forwardingInboxRoot = new();
    // Set while an inbox needs forwarded hops to answer only after the owner's whole cascade drained.
    private readonly AsyncLocal<bool> _awaitForwardedCascade = new();
    // The root of a SubmitExternalWithHandoffAsync call; turn outcomes for that envelope are reported into it.
    private readonly AsyncLocal<HandoffContext?> _handoff = new();
    // The durable inbox entry whose cascade is running here; its External outputs are attributed to it.
    private readonly AsyncLocal<string?> _inboxRoot = new();
    // Set while a handoff or its pending delivery runs: records a batch this call could not deliver itself.
    private readonly AsyncLocal<DeliveryTally?> _deliveryTally = new();
    private readonly AsyncLocal<CascadeState?> _cascade = new();
    private readonly AsyncLocal<int> _currentHopDepth = new();
    private volatile bool _disposed;
    private OutboxBacklogStats _cachedOutboxStats;
    private int? _verifiedMaxMailboxes;

    private sealed class DeliveryTally
    {
        public volatile bool Skipped;
    }
    private sealed class CascadeState
    {
        private int _maxDepth;
        private int _boundExceeded;
        public int MaxDepth => Volatile.Read(ref _maxDepth);
        public void RecordDepth(int depth)
        {
            while (true)
            {
                int current = Volatile.Read(ref _maxDepth);
                if (depth <= current) return;
                if (Interlocked.CompareExchange(ref _maxDepth, depth, current) == current) return;
            }
        }
        public bool TryMarkBoundExceeded() => Interlocked.Exchange(ref _boundExceeded, 1) == 0;
    }
    private sealed class HandoffContext(string rootEnvelopeId)
    {
        public string RootEnvelopeId { get; } = rootEnvelopeId;
        public string? Outcome { get; set; }
        public string? ExecutedPod { get; set; }
        public bool CascadeOnOwner { get; set; }
    }
    private readonly List<ExternalOutputEvent> _externalOutputs = [];

    public string OrgName => _spec.Name;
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

    public OrgBundle ActiveBundle => _bundle;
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
    /// <summary>Maximum failed delivery attempts before a pending outbox batch is parked as <c>dead</c>.</summary>
    public int OutboxMaxAttempts { get; set; } = 8;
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
    /// Optional cluster routing hook for multi-node deployments: invoked before executing an actor turn locally.
    /// Return true if the envelope was forwarded to the remote owner pod (skipping local execution).
    /// The boolean requests receiver-commit completion only; descendants remain durable for the existing recovery sweep.
    /// </summary>
    public Func<string, string, OrgEnvelope, bool, CancellationToken, Task<bool>>? ClusterActorForwarder { get; set; }
    /// <summary>
    /// True while <see cref="ClusterActorForwarder"/> is invoked for the root of a public ingress request, so the
    /// forwarder can ask the owner pod to apply `[ingress] max_waiters_per_key`. Read it before the forwarder's first await.
    /// </summary>
    public bool IsForwardingIngressRoot => _forwardingIngressRoot.Value;
    /// <summary>
    /// True while <see cref="ClusterActorForwarder"/> forwards the root of an inbox handoff at receiver-commit: the owner
    /// then drains the cascade and completes the inbox entry. Read it before the forwarder's first await.
    /// </summary>
    public bool IsForwardingInboxRoot => _forwardingInboxRoot.Value;

    /// <summary>Current internal emit hop depth, carried across cluster forwards for `[delivery].max_hops`.</summary>
    public int CurrentHopCount => _currentHopCount.Value;
    /// <summary>
    /// True while forwarded hops must answer only after the owner's whole cascade drained (the forwarder then passes
    /// <c>receiverCommitOnly = false</c> and asks the owner to keep awaiting). Read it before the forwarder's first await.
    /// </summary>
    public bool IsAwaitingForwardedCascade => _awaitForwardedCascade.Value;
    /// <summary>
    /// The durable inbox entry whose cascade is running in this async flow, so External outputs are attributed to it.
    /// Forwarders read it before their first await and send it with the hop; the owner sets it before running the hop.
    /// </summary>
    public string? InboxRootEnvelopeId
    {
        get => _inboxRoot.Value;
        set => _inboxRoot.Value = value;
    }
    /// <summary>`[ingress]` admission control for this org scope in this process.</summary>
    public IngressAdmissionController IngressAdmission { get; }
    /// <summary>`[delivery]` non-blocking, checkpointed flow control for internal outbox delivery.</summary>
    public InternalDeliveryController InternalDelivery { get; }
    /// <summary>
    /// When true and <see cref="ClusterActorForwarder"/> is set, stateless actors are also forwarded
    /// instead of executing locally (used by Orleans to route stateless actors to <c>IOrgStatelessWorkerGrain</c>).
    /// </summary>
    public bool ForwardStatelessActors { get; set; }
    /// <summary>Optional hook invoked after an actor turn executes locally (actorName, key, msgType, outcome).</summary>
    public Action<string, string, string, string, string>? OnActorTurnExecuted { get; set; }
    /// <summary>
    /// Optional delivery scheduler hook for deterministic replay. When set, non-External envelopes produced by
    /// actor outboxes, unstashed replays, approval grants, and agent emits are handed to this callback along with
    /// a dispatch thunk instead of being dispatched inline.
    /// </summary>
    public Action<OrgEnvelope, Func<CancellationToken, Task>>? OnEnvelopeScheduled { get; set; }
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

    public void RecordActorEscalation(string correlationId, string actorName, string key, string roleName, string reason)
    {
        _events.RecordEscalation($"{roleName}:{key}:{reason}");
        EmitPacket(correlationId, actorName, roleName, "ESCALATE", "governance");
        EmitNodeStatus(correlationId, roleName, "waiting_role", reason);
        RecordFlight(correlationId, $"Escalate:{roleName}", "ESCALATED", reason);
    }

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
        if (!string.IsNullOrWhiteSpace(escalatedToRole))
        {
            _events.RecordEscalation($"{roleName}:{actorKey}:sla_escalated->{escalatedToRole}");
            EmitPacket(correlationId, roleName, escalatedToRole, $"sla_escalate ({taskName})", "governance");
            EmitNodeStatus(correlationId, roleName, "error", $"SLA timed out -> {escalatedToRole}");
            EmitNodeStatus(correlationId, escalatedToRole, "waiting_role", $"Escalated from {roleName} ({taskName})");
            RecordFlight(correlationId, $"Role:{roleName}", "ROLE_TASK_ESCALATED",
                $"actor={actorName}[{actorKey}] task={taskName} hash={boundHash} escalate_to={escalatedToRole}");
            return;
        }

        EmitNodeStatus(correlationId, roleName, "error", $"SLA expired ({taskName})");
        RecordFlight(correlationId, $"Role:{roleName}", "ROLE_TASK_EXPIRED",
            $"actor={actorName}[{actorKey}] task={taskName} hash={boundHash} action=expire");

        var timeoutMsgType = OrgStepKernel.RoleTaskTimeoutMsgType(taskName);
        if (_actors.TryGetValue(actorName, out var actor)
            && actor.Handlers.Any(h => h.HandlerKind == "role_task_timeout" && h.MsgType == timeoutMsgType))
        {
            var payload = RoleTaskCodec.MaterializeTimeoutPayload(actor, actorKey, roleName, taskName, boundHash);
            var envId = timeoutEnvelopeId ?? $"rtto_{ActorStateCodec.Digest("autoorg.rtto.v1", correlationId, actorName, actorKey, roleName, taskName, boundHash)[..24]}";
            await DispatchEnvelopeAsync(
                new OrgEnvelope(envId, correlationId, OrgStepKernel.RoleTaskTimeoutSender, actorName, timeoutMsgType, payload), ct).ConfigureAwait(false);
        }
        else
        {
            _events.RecordEscalation($"{roleName}:{actorKey}:sla_expired({taskName})");
        }
    }
    public event Action<ExternalOutputEvent>? OnExternalOutput;
    public event Func<ExternalOutputEvent, CancellationToken, Task>? DeliverExternalOutput;

    public IReadOnlyList<ExternalOutputEvent> GetExternalOutputs(string? correlationId = null)
    {
        lock (_externalOutputs)
            return correlationId is null
                ? _externalOutputs.ToList()
                : _externalOutputs.Where(e => string.Equals(e.CorrelationId, correlationId, StringComparison.Ordinal)).ToList();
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
    {
        bundle.VerifyIntegrity(proofPolicy, proofTrust);
        _bundle = bundle;
        _spec = bundle.Spec;
        _proofPolicy = proofPolicy;
        _proofTrust = proofTrust;
        _config = config;
        TimeProvider = timeProvider ?? TimeProvider.System;
        IngressAdmission = new IngressAdmissionController(_spec.Name, config.IngressBinding);
        InternalDelivery = new InternalDeliveryController(_spec.Name, config.DeliveryBinding, TimeProvider);
        _receiverWaits = new ReceiverWaitMeter(_spec.Name);
        _tools = toolAdapters.ToDictionary(t => t.ToolName, StringComparer.Ordinal);
        foreach (var declTool in DeclarativeToolFactory.CreateFromBindings(config))
            _tools.TryAdd(declTool.ToolName, declTool);
        _roleTaskHandler = roleTaskHandler;
        _externDispatcher = externDispatcher;
        _kernel = new OrgStepKernel(_spec, config.TunableOverrides);

        _drivers = new ModelDriverSet((modelDrivers ?? OrgModelDriverRegistry.CreateAll(config)).ToList());
        foreach (var driver in _drivers.All)
            driver.Validate(config);
        _drivers.RequireForSpec(_spec, config);
        Func<string, string, float[]?>? embedder = null;
        foreach (var driver in _drivers.All)
        {
            embedder = driver.TryCreateEmbedder();
            if (embedder is not null) break;
        }
        Memory = new ScopedMemoryBroker(_spec, config.MemoryBindings, config.BaseDirectory, embedder);
        Threads = threadStore ?? AgentThreadStoreFactory.Create(config.ThreadBinding, config.BaseDirectory);
        ActorStore = actorStateStore ?? ActorStateStoreFactory.Create(config.ActorBinding, config.BaseDirectory);
        _outboxLeases = new OutboxDeliveryLeases(ActorStore, OutboxLeaseOwner, _spec.Name, TimeProvider,
            () => OutboxLeaseDuration, (corr, principal, kind, detail) => RecordFlight(corr, principal, kind, detail));
        _files = new CorrelationFiles(fileStore ?? FileStoreFactory.Create(config.FileBinding, config.BaseDirectory), _spec.Name, config.PinAgentCorrelationKeys);
        Sandboxes = AgentSandboxManager.TryCreate(
            config.SandboxBinding,
            config.BaseDirectory,
            Threads,
            Files,
            hostNodeId: null,
            orgScope: _spec.Name,
            resolveTurnLockAgent: name => _spec.Agents.FirstOrDefault(candidate => candidate.Name == name) is { } agent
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
                EmitSignal("sandbox_event", ev.ThreadKey, ev);
            });
        if (Sandboxes is not null)
        {
            foreach (var tool in _tools.Values)
                if (tool is ISandboxAwareToolAdapter sandboxAware)
                    sandboxAware.AttachSandboxManager(Sandboxes, config);
        }
        _ownsReminderStore = reminderStore is null;
        Reminders = reminderStore ?? ReminderStoreFactory.Create(config.ActorBinding, config.BaseDirectory, TimeProvider);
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
            ShadowRunner = new ShadowEvaluationRunner(_bundle, config.ShadowBinding, config.BaseDirectory, _proofPolicy, _proofTrust);
        }
        _budgetGate = new BudgetGate(_spec, config, _events);
        _toolbox = new AgentToolbox(config, _tools, Memory, _files, _budgetGate, _events);
        _agentTurns = new AgentTurnRunner(
            _spec.Name, config, _drivers, Threads, Sandboxes, _toolbox,
            new PromptBuilder(config, Memory, _files, _events), _budgetGate, _receiverWaits, _events);

        _actors = _spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        _messages = _spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        _agents = AgentBinding.BindAll(_spec, _messages);
        _judges = _spec.Judges.ToDictionary(j => j.Name, StringComparer.Ordinal);

        foreach (var actor in _spec.Actors)
            _actorStates[actor.Name] = new ConcurrentDictionary<string, ActorInstanceState>(StringComparer.Ordinal);

        foreach (var entry in ActorStore.LoadAllAsync(_actors).GetAwaiter().GetResult())
        {
            if (_actorStates.TryGetValue(entry.ActorName, out var byKey))
                byKey[entry.Key] = entry.State;
            foreach (var batch in entry.PendingBatches)
                foreach (var effect in batch.Effects.Take(batch.DeliveredThrough))
                    if (effect.Effect is InvokeIrreversibleToolOutbox tool)
                        Budgets.RestoreToolCharge(batch.CorrelationId, tool.ToolName, tool.IdempotencyKey);
        }
        if (_spec.Actors.Any(a => a.Handlers.Any(h => string.Equals(h.HandlerKind, "reminder", StringComparison.Ordinal))))
            StartReminderScheduler();
        _verifiedMaxMailboxes = ExtractVerifiedMaxMailboxes(_bundle);
        OrgTelemetry.RegisterOutboxStatsSource(this);
    }

    private static int? ExtractVerifiedMaxMailboxes(OrgBundle bundle)
    {
        const int DefaultMaxMailboxes = 4;
        int? minBound = null;
        if (bundle.Attestation?.Certificate?.Bounds is { Count: > 0 } certBounds)
        {
            foreach (var b in certBounds)
            {
                int val = DefaultMaxMailboxes;
                if (b.Bounds.TryGetValue("MaxMailboxes", out var raw) && raw.Count > 0 && int.TryParse(raw[0], out var parsed) && parsed > 0)
                    val = parsed;
                minBound = minBound is null ? val : Math.Min(minBound.Value, val);
            }
            return minBound;
        }
        if (bundle.Spec.Verifications is { Count: > 0 } verifies)
        {
            foreach (var v in verifies)
            {
                int val = DefaultMaxMailboxes;
                if (v.Bounds.TryGetValue("MaxMailboxes", out var raw) && raw.Count > 0 && int.TryParse(raw[0]?.ToString(), out var parsed) && parsed > 0)
                    val = parsed;
                minBound = minBound is null ? val : Math.Min(minBound.Value, val);
            }
            return minBound;
        }
        return null;
    }

    public void StartReminderScheduler()
    {
        lock (_reminderSchedulerLock)
        {
            ReminderDispatcher ??= new ReminderScheduler(Reminders, DispatchReminderTickAsync, TimeProvider);
        }
    }

    /// <summary>
    /// After the host has permanently fenced and drained this correlation across all producers,
    /// release its in-memory tool replay keys. The store scan is a backstop, not a distributed
    /// fence. Pending batches, including dead letters, prevent finalization.
    /// </summary>
    public async Task<bool> TryFinalizeToolHistoryAsync(string correlationId, CancellationToken ct = default)
    {
        var entries = await ActorStore.LoadAllAsync(_actors, ct).ConfigureAwait(false);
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
        var entries = await ActorStore.LoadAllAsync(_actors, ct).ConfigureAwait(false);
        int recovered = 0;
        foreach (var entry in entries)
        {
            if (!_actors.TryGetValue(entry.ActorName, out var actor)) continue;
            foreach (var batch in entry.PendingBatches)
            {
                if (batch.Dead) continue;
                try
                {
                    if (!await DeliverBatchAsync(actor, entry.Key, batch, ct).ConfigureAwait(false)) continue;
                    OrgTelemetry.OutboxRecovered.Add(1,
                        new KeyValuePair<string, object?>("org.name", _spec.Name),
                        new KeyValuePair<string, object?>("reason", "startup"));
                    recovered += batch.Effects.Count + batch.ReplayEnvelopes.Count;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is UnknownEmitTargetException or ToolBudgetExceededException)
                {
                    // Permanently dead-lettered by DeliverBatchAsync; continue recovering healthy batches.
                }
                catch (Exception) when (isolateFailures)
                {
                    // Failure and dead-letter transition were already recorded by DeliverBatchAsync.
                }
            }
        }
        return recovered;
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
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
    }

    public OrgFabricEngine RegisterExternalAgent(string agentName, Func<AgentCapabilityShell, AIAgent> factory)
    {
        if (!_agents.ContainsKey(agentName))
            throw new KeyNotFoundException($"Agent '{agentName}' is not declared in active OrgBundle '{_spec.Name}'.");
        _agentTurns.RegisterExternalAgent(agentName, factory);
        return this;
    }

    /// <summary>
    /// Zero-rebuild Plane 1 hot-swap: permitted ONLY when the new bundle passes ProofPolicy AND keeps identical contract_sha256.
    /// </summary>
    public void HotSwapBundle(OrgBundle nextBundle)
        => UpgradeBundleAsync(nextBundle, UpgradePolicy.MigrateInPlace).GetAwaiter().GetResult();

    private async Task EnterTurnReadGateAsync(CancellationToken ct)
    {
        await _upgradeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_activeTurnsLock) _activeTurnCount++;
        }
        finally
        {
            _upgradeGate.Release();
        }
    }

    private void ExitTurnReadGate()
    {
        TaskCompletionSource<bool>? toSignal = null;
        lock (_activeTurnsLock)
        {
            _activeTurnCount--;
            if (_activeTurnCount == 0 && _turnsDrainedTcs is not null)
            {
                toSignal = _turnsDrainedTcs;
                _turnsDrainedTcs = null;
            }
        }
        toSignal?.TrySetResult(true);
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
        await _upgradeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Wait for any already-running actor turns to finish before swapping state & kernel atomically
            Task? drainWait = null;
            lock (_activeTurnsLock)
            {
                if (_activeTurnCount > 0)
                {
                    _turnsDrainedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    drainWait = _turnsDrainedTcs.Task;
                }
            }
            if (drainWait is not null)
                await drainWait.WaitAsync(ct).ConfigureAwait(false);

            if (!nextBundle.CanHotSwapFrom(_bundle, _proofPolicy, _proofTrust, out var reason))
                throw new OrgBundleIntegrityException(reason);

            // The conservation contract pins the entire IR. A metadata refresh must not migrate
            // cached actor snapshots over newer commits from another replica.
            if (nextBundle.Spec.Verifications.Any(v => v.ConservationClaims.Count > 0))
            {
                _bundle = nextBundle;
                return 0;
            }

            var prevBundle = _bundle;
            var prevVersion = _spec.Version;
            var prevKernel = _kernel;
            var prevActors = _actors;
            var prevJudges = _judges;

            int affected = 0;
            if (policy == UpgradePolicy.DrainInFlight)
            {
                foreach (var (actorName, byKey) in _actorStates)
                {
                    if (!prevActors.TryGetValue(actorName, out var oldDecl)) continue;
                    foreach (var key in byKey.Keys)
                    {
                        // Preserve any earlier v1 pin on repeated DrainInFlight upgrades!
                        if (_drainingInstances.TryAdd($"{actorName}::{key}", new PinnedInstance(prevBundle, prevKernel, oldDecl, prevJudges)))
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
                    foreach (var entry in await ActorStore.LoadAllAsync(prevActors, ct).ConfigureAwait(false))
                        if (_actorStates.TryGetValue(entry.ActorName, out var instances))
                            instances.TryAdd(entry.Key, entry.State);
                }
                foreach (var (actorName, byKey) in _actorStates)
                {
                    if (!nextActorsMap.TryGetValue(actorName, out var nextDecl)) continue;
                    foreach (var key in byKey.Keys.ToList())
                    {
                        var compositeKey = $"{actorName}::{key}";
                        var srcVersion = _drainingInstances.TryGetValue(compositeKey, out var pinned)
                            ? pinned.Bundle.Spec.Version
                            : prevVersion;
                        var mig = nextBundle.Spec.Migrations.FirstOrDefault(m => string.Equals(m.FromVersion, srcVersion, StringComparison.Ordinal));

                        var keyGate = InternalDelivery.GetKeyLock($"{actorName}:{key}");
                        using var keyLock = await keyGate.AcquireUnboundedAsync(isRetry: true, ct).ConfigureAwait(false);
                        if (byKey.TryGetValue(key, out var oldState))
                        {
                            await using var turn = await ActorStore.OpenTurnAsync(actorName, key, ct).ConfigureAwait(false);
                            if (ActorStore.IsDistributed)
                            {
                                var previous = pinned?.Actor ?? prevActors.GetValueOrDefault(actorName) ?? nextDecl;
                                // A peer may already have changed the field types. Read the version before coercion.
                                var fresh = await ActorStore.LoadOneAsync(actorName, key, previous with { StateFields = [] }, ct).ConfigureAwait(false);
                                if (fresh is not null && fresh.State.ActorVersion == nextBundle.Spec.Version)
                                {
                                    byKey[key] = ActorStateCodec.WithDeclaredStateTypes(fresh, nextDecl).State;
                                    continue;
                                }
                                if (fresh?.State.ActorVersion is { } stored && stored != srcVersion)
                                    throw new InvalidOperationException($"Cannot migrate {actorName} from {srcVersion}: persisted version is {stored}.");
                                if (fresh is not null) oldState = ActorStateCodec.WithDeclaredStateTypes(fresh, previous).State;
                            }
                            var migrated = StateMigrator.MigrateActorState(nextDecl, oldState, mig);
                            if (ActorStore.IsDistributed) migrated.ActorVersion = nextBundle.Spec.Version;
                            await turn.CommitAsync(migrated, ct: ct).ConfigureAwait(false);
                            byKey[key] = migrated;
                            affected++;
                        }
                    }
                }
                _drainingInstances.Clear();
            }

            _bundle = nextBundle;
            _spec = nextBundle.Spec;
            _verifiedMaxMailboxes = ExtractVerifiedMaxMailboxes(nextBundle);
            _kernel = new OrgStepKernel(_spec, _config.TunableOverrides);
            _budgetGate.UpdateRules(_spec);
            _actors = _spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
            _messages = _spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
            _agents = AgentBinding.BindAll(_spec, _messages);
            _judges = _spec.Judges.ToDictionary(j => j.Name, StringComparer.Ordinal);
            foreach (var actor in _spec.Actors)
                _actorStates.TryAdd(actor.Name, new ConcurrentDictionary<string, ActorInstanceState>(StringComparer.Ordinal));

            RecordFlight("system", "OrgFabric", "BUNDLE_HOT_SWAPPED",
                $"policy={policy} affected={affected} law_sha256={nextBundle.LawSha256[..12]} (contract_sha256 preserved={nextBundle.ContractSha256[..12]})");
            return affected;
        }
        finally
        {
            _upgradeGate.Release();
        }
    }

    private void EmitSignal(string type, string corrId, object data) => _events.EmitSignal(type, corrId, data);

    private void EmitPacket(string corrId, string from, string to, string label, string category = "message")
        => _events.EmitPacket(corrId, from, to, label, category);

    private void EmitNodeStatus(string corrId, string nodeId, string status, string? badge = null)
        => _events.EmitNodeStatus(corrId, nodeId, status, badge);

    public static Dictionary<string, object> MemorySnapshot(ScopedMemoryBroker memory, string storeName,
        string? orgId = null, MemoryDecl? declaration = null)
    {
        var fields = new Dictionary<string, object>
        {
            ["canonical"] = memory.PeekCanonical(storeName),
            ["staged"] = memory.PeekStaged(storeName).Select(s => new { proposedBy = s.ProposedBy, entry = s.Entry }).ToList()
        };
        if (declaration is null)
            fields["storeName"] = storeName;
        else
        {
            fields["kind"] = declaration.Kind.ToString();
            fields["classification"] = declaration.Classification;
        }
        if (orgId is not null) fields["orgId"] = orgId;
        if (memory.GetSharedBackend(storeName) is InMemoryStoreBackend)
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
            _agents[agentName], _bundle.LawSha256, "inspect", "inspect", "inspect", "inspect", new Dictionary<string, object?>());
        var turn = new AgentToolContext(activation, new AgentToolUse(), new AgentTurnDelivery(this, activation.EnvelopeId));
        return _toolbox.Build(turn).Select(t => t.Name).ToList();
    }

    public IReadOnlyDictionary<string, object?>? GetActorState(string actorName, string key)
        => _actorStates.TryGetValue(actorName, out var byKey) && byKey.TryGetValue(key, out var st)
            ? st.SnapshotForSerialization()
            : null;

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>> GetAllActorStates()
    {
        var res = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>>(StringComparer.Ordinal);
        foreach (var (an, byKey) in _actorStates)
        {
            var inner = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);
            foreach (var (k, st) in byKey)
                inner[k] = st.SnapshotForSerialization();
            res[an] = inner;
        }
        return res;
    }

    public ActorKeyPage QueryActorKeys(string actorName, string? prefix = null, int limit = 50, int offset = 0)
    {
        limit = Math.Clamp(limit, 1, 500);
        offset = Math.Max(0, offset);
        if (!_actorStates.TryGetValue(actorName, out var byKey))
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
        foreach (var entry in await ActorStore.LoadAllAsync(_actors, ct).ConfigureAwait(false))
            if (_actorStates.TryGetValue(entry.ActorName, out var byKey)) byKey[entry.Key] = entry.State;
    }

    private void RecordFlight(string corrId, string principal, string kind, string detail, long ms = 0, int inTok = 0, int outTok = 0, double? costUsd = null)
        => _events.RecordFlight(corrId, principal, kind, detail, ms, inTok, outTok, costUsd);

    private Task ScheduleOrDispatchEnvelopeAsync(
        OrgEnvelope env,
        CancellationToken ct,
        List<(ActorDecl Actor, string Key, ActorDeliveryBatch Batch)>? descendants = null)
    {
        if (env.Target != "External" && OnEnvelopeScheduled is { } schedule)
        {
            schedule(env, c => DispatchScheduledEnvelopeAsync(env, c));
            return Task.CompletedTask;
        }
        return DispatchEnvelopeAsync(env, ct, descendants);
    }

    private async Task DispatchScheduledEnvelopeAsync(OrgEnvelope env, CancellationToken ct)
    {
        var prev = _activeLocalQueue.Value;
        var prevBatchEmits = _batchAgentEmits.Value;
        var local = new Queue<Func<Task>>();
        local.Enqueue(() => DispatchEnvelopeAsync(env, ct));
        _activeLocalQueue.Value = local;
        _batchAgentEmits.Value = null;
        try
        {
            while (local.TryDequeue(out var next)) await next().ConfigureAwait(false);
        }
        finally
        {
            _activeLocalQueue.Value = prev;
            _batchAgentEmits.Value = prevBatchEmits;
        }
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

    public async Task SubmitExternalAsync(
        string correlationId,
        string externalSender,
        string target,
        string msgType,
        Dictionary<string, object?> payload,
        string? envelopeId,
        CancellationToken ct,
        bool receiverCommitOnly,
        bool ingressRoot,
        int hopCount)
    {
        var id = envelopeId ?? $"env_{Guid.NewGuid():N}"[..16];
        var env = new OrgEnvelope(
            EnvelopeId: id,
            CorrelationId: correlationId,
            Sender: externalSender,
            Target: target,
            MsgType: msgType,
            Payload: payload,
            RootEnvelopeId: _inboxRoot.Value ?? id);

        EmitNodeStatus(correlationId, externalSender, "active", msgType);
        EmitPacket(correlationId, externalSender, target, msgType, "external");
        RecordFlight(correlationId, $"World:{externalSender}", "EXTERNAL_IN", $"{msgType} -> {target}");
        EmitNodeStatus(correlationId, externalSender, "idle");

        // Each call owns its drain so callbacks never wait on their caller's correlation lock.
        var prev = _activeLocalQueue.Value;
        var prevBatchEmits = _batchAgentEmits.Value;
        var prevHop = _currentHopCount.Value;
        var prevCascade = _cascade.Value;
        var prevDepth = _currentHopDepth.Value;
        var cascade = prevCascade ?? new CascadeState();
        var local = new Queue<Func<Task>>();
        local.Enqueue(() => DispatchEnvelopeAsync(env, ct, receiverCommitOnly ? [] : null, ingressRoot));
        _activeLocalQueue.Value = local;
        _batchAgentEmits.Value = null;
        _currentHopCount.Value = hopCount;
        _cascade.Value = cascade;
        _currentHopDepth.Value = 0;
        try
        {
            while (local.TryDequeue(out var next)) await next().ConfigureAwait(false);
        }
        finally
        {
            _activeLocalQueue.Value = prev;
            _batchAgentEmits.Value = prevBatchEmits;
            _currentHopCount.Value = prevHop;
            _currentHopDepth.Value = prevDepth;
            _cascade.Value = prevCascade;
            if (prevCascade is null && cascade.MaxDepth > 0)
                OrgTelemetry.CascadeDepth.Record(cascade.MaxDepth, new KeyValuePair<string, object?>("org.name", _spec.Name));
        }
    }

    /// <summary>
    /// Dispatches a durable actor outbox emit (e.g. from an Orleans actor grain) into this engine as an internal hop,
    /// preserving the inbox root envelope id and propagating transient downstream/agent failures so the caller's outbox
    /// retries or dead-letters the item instead of acknowledging a lost turn.
    /// </summary>
    public async Task DispatchInternalOutboxEmitAsync(
        string correlationId,
        string sender,
        string target,
        string msgType,
        Dictionary<string, object?> payload,
        string envelopeId,
        string? inboxRootEnvelopeId = null,
        CancellationToken ct = default)
    {
        var env = new OrgEnvelope(
            EnvelopeId: envelopeId,
            CorrelationId: correlationId,
            Sender: sender,
            Target: target,
            MsgType: msgType,
            Payload: payload,
            RootEnvelopeId: inboxRootEnvelopeId ?? _inboxRoot.Value ?? envelopeId);

        var prev = _activeLocalQueue.Value;
        var prevBatchEmits = _batchAgentEmits.Value;
        var prevInternal = _isInternalHop.Value;
        var prevInboxRoot = _inboxRoot.Value;
        var prevCascade = _cascade.Value;
        var prevDepth = _currentHopDepth.Value;
        var cascade = prevCascade ?? new CascadeState();
        var local = new Queue<Func<Task>>();
        local.Enqueue(() => DispatchEnvelopeAsync(env, ct));
        _activeLocalQueue.Value = local;
        _batchAgentEmits.Value = null;
        _isInternalHop.Value = true;
        _inboxRoot.Value = env.RootEnvelopeId;
        _cascade.Value = cascade;
        _currentHopDepth.Value = 0;
        try
        {
            while (local.TryDequeue(out var next)) await next().ConfigureAwait(false);
        }
        finally
        {
            _activeLocalQueue.Value = prev;
            _batchAgentEmits.Value = prevBatchEmits;
            _isInternalHop.Value = prevInternal;
            _inboxRoot.Value = prevInboxRoot;
            _currentHopDepth.Value = prevDepth;
            _cascade.Value = prevCascade;
            if (prevCascade is null && cascade.MaxDepth > 0)
                OrgTelemetry.CascadeDepth.Record(cascade.MaxDepth, new KeyValuePair<string, object?>("org.name", _spec.Name));
        }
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
        EmitNodeStatus(env.CorrelationId, env.Sender, "active", env.MsgType);
        EmitPacket(env.CorrelationId, env.Sender, env.Target, env.MsgType, "external");
        RecordFlight(env.CorrelationId, $"World:{env.Sender}", "EXTERNAL_IN", $"{env.MsgType} -> {env.Target}");
        EmitNodeStatus(env.CorrelationId, env.Sender, "idle");

        var pending = new List<(ActorDecl Actor, string Key, ActorDeliveryBatch Batch)>();
        var handoff = new HandoffContext(env.EnvelopeId);
        var tally = new DeliveryTally();
        var root = env.RootEnvelopeId ?? _inboxRoot.Value ?? env.EnvelopeId;
        if (env.RootEnvelopeId is null) env = env with { RootEnvelopeId = root };
        var prev = _activeLocalQueue.Value;
        var prevBatchEmits = _batchAgentEmits.Value;
        var prevHandoff = _handoff.Value;
        var prevTally = _deliveryTally.Value;
        var prevHop = _currentHopCount.Value;
        var prevCascade = _cascade.Value;
        var prevDepth = _currentHopDepth.Value;
        var cascade = prevCascade ?? new CascadeState();
        var local = new Queue<Func<Task>>();
        local.Enqueue(() => DispatchEnvelopeAsync(env, ct, pending, ingressRoot: false));
        _activeLocalQueue.Value = local;
        _batchAgentEmits.Value = null;
        _handoff.Value = handoff;
        _deliveryTally.Value = tally;
        _inboxRoot.Value = root;
        _currentHopCount.Value = hopCount;
        _cascade.Value = cascade;
        _currentHopDepth.Value = 0;
        if (awaitForwardedCascade) _awaitForwardedCascade.Value = true;
        try
        {
            while (local.TryDequeue(out var next)) await next().ConfigureAwait(false);
        }
        finally
        {
            _activeLocalQueue.Value = prev;
            _batchAgentEmits.Value = prevBatchEmits;
            _handoff.Value = prevHandoff;
            _deliveryTally.Value = prevTally;
            _currentHopCount.Value = prevHop;
            _currentHopDepth.Value = prevDepth;
            _cascade.Value = prevCascade;
            if (prevCascade is null && cascade.MaxDepth > 0)
                OrgTelemetry.CascadeDepth.Record(cascade.MaxDepth, new KeyValuePair<string, object?>("org.name", _spec.Name));
        }
        var outcome = handoff.Outcome ?? InboxOutcome.Committed;
        // A redelivered root is ignored here, but the delivery that committed it may still own undelivered batches.
        var incomplete = tally.Skipped
            || (outcome == InboxOutcome.DuplicateIgnored && !handoff.CascadeOnOwner
                && await HasPendingBatchesAsync(env, ct).ConfigureAwait(false));
        return new IngressHandoff(outcome, pending, handoff.ExecutedPod ?? "", handoff.CascadeOnOwner, root, incomplete);
    }

    private async Task<bool> HasPendingBatchesAsync(OrgEnvelope env, CancellationToken ct)
    {
        if (!_actors.TryGetValue(env.Target, out var actor) || actor.IsStateless) return false;
        var stored = await ActorStore.LoadOneAsync(actor.Name, ActorKeyFor(actor, env.Payload), actor, ct).ConfigureAwait(false);
        return stored is not null && stored.PendingBatches.Count > 0;
    }

    private static string ActorKeyFor(ActorDecl actor, IReadOnlyDictionary<string, object?> payload)
        => OrgStepKernel.ResolveEntityKey(actor, payload);

    /// <summary>
    /// Delivers the outbox batches a handoff left pending, in order, under the usual batch leases. Returns false when
    /// any batch of the cascade was skipped (another deliverer holds or took its lease), so the caller cannot claim the
    /// cascade finished.
    /// </summary>
    public async Task<bool> DeliverPendingAsync(IngressHandoff handoff, CancellationToken ct = default, bool awaitForwardedCascade = false)
    {
        if (awaitForwardedCascade) _awaitForwardedCascade.Value = true;
        var tally = new DeliveryTally();
        _deliveryTally.Value = tally;
        _inboxRoot.Value = handoff.RootEnvelopeId ?? _inboxRoot.Value;
        foreach (var (actor, key, batch) in handoff.Pending)
            await DeliverBatchAsync(actor, key, batch, ct).ConfigureAwait(false);
        return !tally.Skipped;
    }

    /// <summary>
    /// Lets <see cref="ClusterActorForwarder"/> report the owner's outcome for a forwarded handoff root
    /// (the `X-AutoOrg-Outcome` header of `/internal/deliver`).
    /// </summary>
    public void ReportForwardedOutcome(string envelopeId, string? outcome, string? executedPod)
    {
        if (_handoff.Value is not { } h || h.RootEnvelopeId != envelopeId) return;
        if (!string.IsNullOrWhiteSpace(outcome)) h.Outcome ??= outcome;
        if (!string.IsNullOrWhiteSpace(executedPod)) h.ExecutedPod ??= executedPod;
    }

    private void ReportOutcome(string envelopeId, string outcome)
    {
        if (_handoff.Value is { } h && h.RootEnvelopeId == envelopeId) h.Outcome ??= outcome;
    }

    public void RecordIngressEvent(string correlationId, string kind, string detail)
        => RecordFlight(correlationId, "Ingress", kind, detail);

    public void RecordEmitTargetRemoved(string correlationId, string sender, string target, string msgType)
    {
        RecordFlight(correlationId, sender, "EMIT_TARGET_REMOVED", $"{msgType} -> {target} (target not found)");
        OrgTelemetry.DeliveryDroppedUnknownTarget.Add(1,
            new KeyValuePair<string, object?>("org.name", _spec.Name),
            new KeyValuePair<string, object?>("org.sender", sender),
            new KeyValuePair<string, object?>("org.target", target),
            new KeyValuePair<string, object?>("org.msg_type", msgType));
    }

    private async Task DispatchEnvelopeAsync(OrgEnvelope env, CancellationToken ct,
        List<(ActorDecl Actor, string Key, ActorDeliveryBatch Batch)>? descendants = null, bool ingressRoot = false)
    {
        ct.ThrowIfCancellationRequested();
        bool isInternal = _isInternalHop.Value && !ingressRoot;
        bool isRootCascade = _cascade.Value is null;
        var cascade = isRootCascade ? new CascadeState() : _cascade.Value!;
        if (isRootCascade) _cascade.Value = cascade;

        int prevDepth = _currentHopDepth.Value;
        int hopDepth = prevDepth + 1;
        _currentHopDepth.Value = hopDepth;
        cascade.RecordDepth(hopDepth);

        int? activeMaxMailboxes = _verifiedMaxMailboxes;
        if (_actors.TryGetValue(env.Target, out var actorForBound)
            && _drainingInstances.TryGetValue($"{actorForBound.Name}::{ActorKeyFor(actorForBound, env.Payload)}", out var pinnedForBound))
            activeMaxMailboxes = ExtractVerifiedMaxMailboxes(pinnedForBound.Bundle);

        if (activeMaxMailboxes is int maxMb && hopDepth > maxMb && cascade.TryMarkBoundExceeded())
            RecordFlight(env.CorrelationId, env.Target, "CASCADE_BOUND_EXCEEDED",
                $"depth={hopDepth} exceeds verified MaxMailboxes={maxMb}");

        string targetKind = _actors.ContainsKey(env.Target) ? "actor"
            : _agents.ContainsKey(env.Target) ? "agent"
            : env.Target == "External" ? "external"
            : "unknown";

        using var deliveryActivity = OrgTelemetry.Source.StartActivity("org.delivery");
        deliveryActivity?.SetTag("org.name", _spec.Name);
        deliveryActivity?.SetTag("org.correlation_id", env.CorrelationId);
        deliveryActivity?.SetTag("org.envelope_id", env.EnvelopeId);
        deliveryActivity?.SetTag("org.sender", env.Sender);
        deliveryActivity?.SetTag("org.target", env.Target);
        deliveryActivity?.SetTag("org.target.kind", targetKind);
        deliveryActivity?.SetTag("org.msg_type", env.MsgType);
        deliveryActivity?.SetTag("org.cascade.depth", hopDepth);

        try
        {
            if (_actors.TryGetValue(env.Target, out var actor))
            {
                // Payloads arrive from JSON (ingress, persisted batches, cluster forwarding); restore declared field types.
                var coerced = OrgValueTypes.CoerceEnvelope(env, _messages);
                _files.RegisterEnvelope(coerced, _messages);
                await DispatchToActorViaKernelAsync(actor, coerced, ct, descendants, ingressRoot);
            }
            else if (_agents.TryGetValue(env.Target, out var binding))
            {
                var coerced = OrgValueTypes.CoerceEnvelope(env, _messages);
                _files.RegisterEnvelope(coerced, _messages);
                using var targetPermit = await InternalDelivery.AcquireTargetPermitOrDeferAsync(
                    coerced.Target, isInternal, _isRetryDelivery.Value, ct).ConfigureAwait(false);
                var activation = new AgentActivation(
                    binding, _bundle.LawSha256, coerced.CorrelationId, coerced.EnvelopeId, coerced.Sender, coerced.MsgType, coerced.Payload);
                using var threadWaiter = ingressRoot ? EnterAgentThreadWait(activation) : null;
                var outcome = await _agentTurns.RunAsync(
                    activation, new AgentTurnDelivery(this, coerced.EnvelopeId, descendants, targetPermit), threadWaiter, ct).ConfigureAwait(false);
                ReportOutcome(coerced.EnvelopeId, outcome);
            }
            else if (env.Target == "External")
            {
                var coerced = OrgValueTypes.CoerceEnvelope(env, _messages);
                var extOut = new ExternalOutputEvent(
                    DateTimeOffset.UtcNow,
                    coerced.EnvelopeId,
                    coerced.CorrelationId,
                    coerced.Sender,
                    coerced.MsgType,
                    new Dictionary<string, object?>(coerced.Payload, StringComparer.Ordinal),
                    coerced.RootEnvelopeId ?? _inboxRoot.Value);
                if (DeliverExternalOutput is { } deliveries)
                    foreach (Func<ExternalOutputEvent, CancellationToken, Task> deliver in deliveries.GetInvocationList())
                        await deliver(extOut, ct).ConfigureAwait(false);
                RecordExternalOutput(extOut);
            }
            else
            {
                RecordEmitTargetRemoved(env.CorrelationId, env.Sender, env.Target, env.MsgType);
                throw new UnknownEmitTargetException(env.Target, env.Sender, env.MsgType, env.CorrelationId);
            }
        }
        finally
        {
            _currentHopDepth.Value = prevDepth;
            if (isRootCascade)
            {
                _cascade.Value = null;
                OrgTelemetry.CascadeDepth.Record(cascade.MaxDepth, new KeyValuePair<string, object?>("org.name", _spec.Name));
            }
        }
    }

    private async Task DispatchToActorViaKernelAsync(ActorDecl actor, OrgEnvelope env, CancellationToken ct,
        List<(ActorDecl Actor, string Key, ActorDeliveryBatch Batch)>? descendants = null, bool ingressRoot = false)
    {
        string corrId = env.CorrelationId;
        string key = ActorKeyFor(actor, env.Payload);

        // Stateless actors execute locally on the ingress pod unless the host explicitly forwards them (e.g. Orleans stateless worker grains)
        if (actor.IsStateless && !(ForwardStatelessActors && ClusterActorForwarder is not null))
        {
            await ExecuteStatelessActorTurnAsync(actor, env, ct).ConfigureAwait(false);
            return;
        }

        // In multi-node cluster mode, forward actor turns to their deterministic owner pod before entering local gates
        if (ClusterActorForwarder is not null)
        {
            var awaitCascade = _awaitForwardedCascade.Value;
            var handoffRoot = descendants is not null && _handoff.Value is { } root && root.RootEnvelopeId == env.EnvelopeId ? root : null;
            _forwardingIngressRoot.Value = ingressRoot;
            _forwardingInboxRoot.Value = handoffRoot is not null && !awaitCascade;
            var forwarded = await ClusterActorForwarder(actor.Name, key, env, descendants is not null && !awaitCascade, ct).ConfigureAwait(false);
            if (forwarded)
            {
                ReportOutcome(env.EnvelopeId, InboxOutcome.Committed);
                if (handoffRoot is not null && !awaitCascade) handoffRoot.CascadeOnOwner = true;
                return;
            }
        }

        await EnterTurnReadGateAsync(ct).ConfigureAwait(false);
        ActorDeliveryBatch? deliveryBatch = null;
        ActorDecl? deferredOutboxActor = null;
        try
        {
            var lockKey = $"{actor.Name}:{key}";
            var keyGate = InternalDelivery.GetKeyLock(lockKey);
            var candidateHandler = actor.Handlers.FirstOrDefault(h =>
                h.MsgType == env.MsgType && (h.AllowedSources.Contains(env.Sender) || h.AllowedSources.Contains("*")));
            bool isReentrantTurn = actor.IsReentrant || (candidateHandler?.IsReentrant ?? false);
            bool isInternal = _isInternalHop.Value && !ingressRoot;

            using var targetPermit = await InternalDelivery.AcquireTargetPermitOrDeferAsync(
                actor.Name, isInternal, _isRetryDelivery.Value, ct).ConfigureAwait(false);
            IDisposable? keyPermit = null;
            IActorTurn? distLock = null;
            try
            {
                using (_receiverWaits.Begin("actor"))
                {
                    using (ingressRoot ? IngressAdmission.EnterKeyWait(lockKey, keyGate.IsBusy) : null)
                        keyPermit = await InternalDelivery.AcquireKeyLockAsync(lockKey, isInternal, _isRetryDelivery.Value, ct).ConfigureAwait(false);
                    distLock = await ActorStore.OpenTurnAsync(actor.Name, key, ct).ConfigureAwait(false);
                }

                var activeBundle = _bundle;
                var activeKernel = _kernel;
                var activeActor = actor;
                var activeJudges = _judges;
                if (_drainingInstances.TryGetValue($"{actor.Name}::{key}", out var pinned))
                {
                    activeBundle = pinned.Bundle;
                    activeKernel = pinned.Kernel;
                    activeActor = pinned.Actor;
                    activeJudges = pinned.Judges;
                }

                // For distributed multi-pod stores (e.g. Postgres), always reload fresh authoritative state under the distributed lock!
                ActorInstanceState committedState;
                if (ActorStore.IsDistributed)
                {
                    var fresh = await ActorStore.LoadOneAsync(activeActor.Name, key, activeActor, ct).ConfigureAwait(false);
                    committedState = StateForVersion(fresh, activeActor, activeBundle.Spec.Version);
                    _actorStates[activeActor.Name][key] = committedState;
                }
                else
                {
                    committedState = _actorStates[activeActor.Name].GetOrAdd(key, _ => ActorInstanceState.CreateInitial(activeActor));
                }
                using var turnActivity = OrgTelemetry.Source.StartActivity("org.turn");
                turnActivity?.SetTag("org.name", activeBundle.Spec.Name);
                turnActivity?.SetTag("org.law_sha256", activeBundle.LawSha256);
                turnActivity?.SetTag("org.actor", activeActor.Name);
                turnActivity?.SetTag("org.key", key);
                turnActivity?.SetTag("org.correlation_id", corrId);
                turnActivity?.SetTag("org.envelope_id", env.EnvelopeId);
                turnActivity?.SetTag("org.msg_type", env.MsgType);
                turnActivity?.SetTag("org.sender", env.Sender);

                var preTurnSnapshot = ShadowRunner is not null ? committedState.Clone() : null;
                EmitNodeStatus(corrId, activeActor.Name, "active", $"on {env.MsgType}");
                var sw = Stopwatch.StartNew();

                OrgStepKernel.TurnSession session;
                try
                {
                    session = activeKernel.BeginTurn(activeActor, key, committedState, env);
                }
                catch (OrgAclDeniedException ex)
                {
                    turnActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                    throw new OrgSecurityViolationException(ex.Message);
                }

                var step = session.Advance();
                var effectResults = new List<object?>();

                while (step is NeedPreCommitEffect need)
                {
                    // Reentrant turns release the actor lock across external pre-commit awaits so other messages can interleave!
                    if (isReentrantTurn && keyPermit is not null)
                    {
                        if (distLock is not null) { await distLock.DisposeAsync().ConfigureAwait(false); distLock = null; }
                        keyPermit.Dispose();
                        keyPermit = null;
                    }

                    object? effectResult = await ExecutePreCommitEffectAsync(
                        corrId, activeActor.Name, activeActor.KeyBy is not null ? key : null, need.Effect, activeJudges, ct);
                    effectResults.Add(effectResult);

                    if (isReentrantTurn && keyPermit is null)
                    {
                        keyPermit = await keyGate.AcquireUnboundedAsync(isRetry: true, ct).ConfigureAwait(false);
                        distLock = await ActorStore.OpenTurnAsync(actor.Name, key, ct).ConfigureAwait(false);
                        // Rebase onto latest committed state so interleaved turns' field writes, ProcessedEnvelopeIds, and StashedEnvelopes are never lost!
                        ActorInstanceState rebasedState;
                        if (ActorStore.IsDistributed)
                        {
                            var reloaded = await ActorStore.LoadOneAsync(activeActor.Name, key, activeActor, ct).ConfigureAwait(false);
                            rebasedState = StateForVersion(reloaded, activeActor, activeBundle.Spec.Version);
                            _actorStates[activeActor.Name][key] = rebasedState;
                        }
                        else
                        {
                            rebasedState = _actorStates[activeActor.Name].GetOrAdd(key, _ => ActorInstanceState.CreateInitial(activeActor));
                        }
                        session.RebaseState(rebasedState);
                    }
                    step = session.Resume(need.ContinuationId, effectResult);
                }

                var turn = distLock ?? throw new InvalidOperationException("Actor turn resumed without its lock.");
                sw.Stop();
                ReplayRecorder?.RecordActorTurn(env, effectResults);
                if (ShadowRunner is not null && preTurnSnapshot is not null)
                {
                    var shadowRec = ShadowRunner.EvaluateTurn(activeBundle.LawSha256, activeActor.Name, key, preTurnSnapshot, env, effectResults, step);
                    if (shadowRec is not null && shadowRec.Diverged)
                        RecordFlight(corrId, $"Shadow:{activeActor.Name}[{key}]", "SHADOW_DIVERGED", $"primary={shadowRec.PrimaryOutcome} shadow={shadowRec.ShadowOutcome}");
                }
                turnActivity?.SetTag("org.outcome", step.GetType().Name);
                OnActorTurnExecuted?.Invoke(corrId, activeActor.Name, key, env.MsgType, step.GetType().Name);

                switch (step)
                {
                    case DuplicateEnvelopeIgnored dup:
                        ReportOutcome(env.EnvelopeId, InboxOutcome.DuplicateIgnored);
                        EmitNodeStatus(corrId, activeActor.Name, "idle", "dedup-ignored");
                        RecordFlight(corrId, $"{activeActor.Name}[{key}]", "ACTOR_DEDUP", $"ignored duplicate envelope {dup.EnvelopeId}");
                        break;

                    case GuardBlocked gb:
                        ReportOutcome(env.EnvelopeId, InboxOutcome.GuardBlocked);
                        EmitNodeStatus(corrId, activeActor.Name, "blocked", "guard-blocked");
                        RecordFlight(corrId, $"{activeActor.Name}[{key}]", "ACTOR_GUARD_BLOCK", gb.Detail, sw.ElapsedMilliseconds);
                        break;

                    case Stashed stashed:
                        await turn.CommitAsync(stashed.UpdatedState, ct: ct);
                        _actorStates[activeActor.Name][key] = stashed.UpdatedState;
                        ReportOutcome(env.EnvelopeId, InboxOutcome.Stashed);
                        EmitNodeStatus(corrId, activeActor.Name, "waiting_role", $"stashed {env.MsgType}");
                        RecordFlight(corrId, $"{activeActor.Name}[{key}]", "ACTOR_STASHED", stashed.Detail, sw.ElapsedMilliseconds);
                        break;

                    case ContractViolation cv:
                        EmitNodeStatus(corrId, activeActor.Name, "error", cv.Code);
                        RecordFlight(corrId, $"{activeActor.Name}[{key}]", "CONTRACT_VIOLATION", $"{cv.Code}: {cv.Detail}", sw.ElapsedMilliseconds);
                        throw new OrgSecurityViolationException($"{cv.Code}: {cv.Detail}");

                    case Committed committed:
                        foreach (var dt in committed.DecisionsEvaluated)
                        {
                            EmitPacket(corrId, activeActor.Name, dt.DecisionName, "decide", "decide");
                            EmitNodeStatus(corrId, dt.DecisionName, "success", $"=> {dt.ResultSummary}");
                            RecordFlight(corrId, $"Decision:{dt.DecisionName}", "DECISION_EVAL", $"=> {dt.ResultSummary}");
                        }

                        // Phase 2A: persist committed state + pending outbox BEFORE flushing irreversible effects
                        deliveryBatch = committed.Outbox.Count > 0 || committed.UnstashedToReplay.Count > 0
                            ? ActorStateCodec.Materialize(activeBundle.Spec.Name, activeActor, key, env,
                                activeBundle.LawSha256, activeActor.MemoryGroups, committed.NewState,
                                committed.Outbox, committed.UnstashedToReplay, hopCount: _currentHopCount.Value)
                            : null;
                        await turn.CommitAsync(committed.NewState, deliveryBatch, ct);
                        _actorStates[activeActor.Name][key] = committed.NewState;
                        ReportOutcome(env.EnvelopeId, InboxOutcome.Committed);
                        deferredOutboxActor = activeActor;
                        if (_events.HasSignalObservers)
                            EmitSignal("actor_state", corrId, new { actorName = activeActor.Name, key, state = committed.NewState.SnapshotForSerialization() });

                        EmitNodeStatus(corrId, activeActor.Name, "idle", $"{sw.ElapsedMilliseconds}ms");
                        RecordFlight(corrId, $"{activeActor.Name}[{key}]", "ACTOR_TURN", $"on {env.MsgType} from {env.Sender}", sw.ElapsedMilliseconds);
                        break;
                }
            }
            finally
            {
                if (distLock is not null)
                {
                    try { await distLock.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                keyPermit?.Dispose();
            }

        }
        finally
        {
            ExitTurnReadGate();
        }
        if (deliveryBatch is not null && deferredOutboxActor is not null)
        {
            if (descendants is not null) descendants.Add((deferredOutboxActor, key, deliveryBatch));
            else await DeliverBatchAsync(deferredOutboxActor, key, deliveryBatch, ct).ConfigureAwait(false);
        }
    }

    private async Task ExecuteStatelessActorTurnAsync(ActorDecl actor, OrgEnvelope env, CancellationToken ct)
    {
        string corrId = env.CorrelationId;
        var activeKernel = _kernel;
        var activeJudges = _judges;
        var emptyState = ActorInstanceState.CreateInitial(actor);
        var sw = Stopwatch.StartNew();

        OrgStepKernel.TurnSession session;
        try
        {
            session = activeKernel.BeginTurn(actor, OrgStepKernel.StatelessKey, emptyState, env);
        }
        catch (OrgAclDeniedException ex)
        {
            throw new OrgSecurityViolationException(ex.Message);
        }

        var step = session.Advance();
        while (step is NeedPreCommitEffect need)
        {
            object? effectResult = await ExecutePreCommitEffectAsync(corrId, actor.Name, null, need.Effect, activeJudges, ct);
            step = session.Resume(need.ContinuationId, effectResult);
        }

        sw.Stop();
        OnActorTurnExecuted?.Invoke(corrId, actor.Name, OrgStepKernel.StatelessKey, env.MsgType, step.GetType().Name);
        switch (step)
        {
            case GuardBlocked gb:
                ReportOutcome(env.EnvelopeId, InboxOutcome.GuardBlocked);
                RecordFlight(corrId, $"{actor.Name}[stateless]", "ACTOR_GUARD_BLOCK", gb.Detail, sw.ElapsedMilliseconds);
                break;
            case ContractViolation cv:
                RecordFlight(corrId, $"{actor.Name}[stateless]", "CONTRACT_VIOLATION", $"{cv.Code}: {cv.Detail}", sw.ElapsedMilliseconds);
                throw new OrgSecurityViolationException($"{cv.Code}: {cv.Detail}");
            case Committed committed:
                var batch = ActorStateCodec.Materialize(_spec.Name, actor, OrgStepKernel.StatelessKey, env,
                    _bundle.LawSha256, actor.MemoryGroups, committed.NewState, committed.Outbox, committed.UnstashedToReplay,
                    hopCount: _currentHopCount.Value);
                await DeliverBatchAsync(actor, OrgStepKernel.StatelessKey, batch, ct).ConfigureAwait(false);
                ReportOutcome(env.EnvelopeId, InboxOutcome.StatelessCompleted);
                RecordFlight(corrId, $"{actor.Name}[stateless]", "ACTOR_TURN", $"on {env.MsgType} from {env.Sender}", sw.ElapsedMilliseconds);
                break;
        }
    }

    public async Task<int> PollDueRemindersAsync(CancellationToken ct = default)
    {
        var due = await Reminders.ClaimDueAsync(ct: ct).ConfigureAwait(false);
        foreach (var tick in due)
            await ReminderScheduler.DispatchTickAsync(Reminders, DispatchReminderTickAsync, tick, ct).ConfigureAwait(false);
        return due.Count;
    }

    private Task DispatchReminderTickAsync(DueReminderTick tick, CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (_actors.TryGetValue(tick.ActorName, out var decl) && decl.KeyBy is not null)
            payload[decl.KeyBy.Name] = tick.Key;
        var schedTag = string.IsNullOrEmpty(tick.ScheduleId) ? "" : $"{tick.ScheduleId}_";
        var envId = $"rem_{tick.ActorName}_{tick.Key}_{tick.ReminderName}_{schedTag}{tick.TickSeq}";
        return SubmitExternalAsync(
            tick.CorrelationId,
            OrgStepKernel.ReminderSender,
            tick.ActorName,
            OrgStepKernel.ReminderMsgType(tick.ReminderName),
            payload,
            envId,
            ct);
    }

    private Task DispatchTimerFireAsync(ScheduledTimerFire fire, CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (_actors.TryGetValue(fire.ActorName, out var decl) && decl.KeyBy is not null)
            payload[decl.KeyBy.Name] = fire.Key;
        var envId = $"tmr_{fire.ActorName}_{fire.Key}_{fire.TimerName}_{fire.ScheduleId}_{fire.TickSeq}";
        return SubmitExternalAsync(
            fire.CorrelationId,
            OrgStepKernel.TimerSender,
            fire.ActorName,
            OrgStepKernel.TimerMsgType(fire.TimerName),
            payload,
            envId,
            ct);
    }

    private void ScheduleInMemoryTimer(ActorDecl actor, string key, string corrId, ScheduleTimerOutbox st)
        => Timers.Schedule(
            actor.Name,
            key,
            st.TimerName,
            corrId,
            DurationParser.Parse(st.AfterDuration),
            st.EveryDuration is not null ? DurationParser.Parse(st.EveryDuration) : null);

    private void CancelInMemoryTimer(string actorName, string key, string timerName)
        => Timers.Cancel(actorName, key, timerName);

    /// <summary>
    /// Redelivers stale batches, including deferred remote receiver work, using original
    /// effect identities and acknowledging each completed batch separately.
    /// </summary>
    public async Task<int> RecoverStaleDistributedOutboxesAsync(TimeSpan minAge, CancellationToken ct = default)
    {
        var stale = await ActorStore.LoadStalePendingOutboxesAsync(_actors, minAge, ct).ConfigureAwait(false);
        int recovered = 0;
        foreach (var candidate in stale)
        {
            if (!_actors.TryGetValue(candidate.ActorName, out var actorDecl)) continue;
            foreach (var batch in candidate.PendingBatches)
            {
                if (batch.Dead) continue;
                try
                {
                    if (!await DeliverBatchAsync(actorDecl, candidate.Key, batch, ct).ConfigureAwait(false)) continue;
                    OrgTelemetry.OutboxRecovered.Add(1,
                        new KeyValuePair<string, object?>("org.name", _spec.Name),
                        new KeyValuePair<string, object?>("reason", "reaper"));
                    recovered++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception)
                {
                    // Failure and dead-letter transition were already recorded on the batch by DeliverBatchAsync.
                }
            }
        }
        return recovered;
    }

    public sealed record DeadOutboxBatchInfo(string ActorName, string Key, ActorDeliveryBatch Batch);

    public async Task<IReadOnlyList<DeadOutboxBatchInfo>> ListDeadOutboxBatchesAsync(CancellationToken ct = default)
    {
        var entries = await ActorStore.LoadAllAsync(_actors, ct).ConfigureAwait(false);
        var list = new List<DeadOutboxBatchInfo>();
        foreach (var entry in entries)
            foreach (var batch in entry.PendingBatches)
                if (batch.Dead)
                    list.Add(new DeadOutboxBatchInfo(entry.ActorName, entry.Key, batch));
        return list;
    }

    public async Task<(bool Changed, bool Found, string? ActorName, string? Key)> RequeueDeadOutboxBatchAsync(
        string batchId, CancellationToken ct = default)
    {
        var entries = await ActorStore.LoadAllAsync(_actors, ct).ConfigureAwait(false);
        foreach (var entry in entries)
        {
            var match = entry.PendingBatches.FirstOrDefault(b => b.BatchId == batchId);
            if (match is null) continue;
            var changed = await ActorStore.RequeueDeadBatchAsync(entry.ActorName, entry.Key, batchId, ct).ConfigureAwait(false);
            if (changed)
                RecordFlight(match.CorrelationId, $"{entry.ActorName}[{entry.Key}]", "OUTBOX_BATCH_REQUEUED", $"batch={batchId}");
            return (changed, true, entry.ActorName, entry.Key);
        }
        return (false, false, null, null);
    }

    public async Task<(bool Changed, bool Found, string? ActorName, string? Key)> DiscardDeadOutboxBatchAsync(
        string batchId, CancellationToken ct = default)
    {
        var entries = await ActorStore.LoadAllAsync(_actors, ct).ConfigureAwait(false);
        foreach (var entry in entries)
        {
            var match = entry.PendingBatches.FirstOrDefault(b => b.BatchId == batchId);
            if (match is null) continue;
            var changed = await ActorStore.DiscardDeadBatchAsync(entry.ActorName, entry.Key, batchId, ct).ConfigureAwait(false);
            if (changed)
                RecordFlight(match.CorrelationId, $"{entry.ActorName}[{entry.Key}]", "OUTBOX_BATCH_DISCARDED", $"batch={batchId}");
            return (changed, true, entry.ActorName, entry.Key);
        }
        return (false, false, null, null);
    }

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
        => ExecutePreCommitEffectAsync(correlationId, actorName, callerKey, effect, _judges, ct);

    private Task<object?> ExecutePreCommitEffectAsync(
        string corrId,
        string actorName,
        string? callerKey,
        PreCommitEffect effect,
        IReadOnlyDictionary<string, JudgeDecl> judges,
        CancellationToken ct)
        => effect switch
        {
            EvalJudgeEffect je => ExecuteJudgeEffectAsync(corrId, actorName, je, judges, ct),
            InvokePreCommitToolEffect te => ExecutePreCommitToolAsync(corrId, actorName, callerKey, te, ct),
            InvokeExternFnEffect ee => ExecuteExternFnAsync(corrId, actorName, ee, ct),
            _ => throw new NotSupportedException($"Unknown pre-commit effect: {effect}")
        };

    private async Task<object?> ExecuteJudgeEffectAsync(
        string corrId,
        string actorName,
        EvalJudgeEffect je,
        IReadOnlyDictionary<string, JudgeDecl> judgesMap,
        CancellationToken ct)
    {
        var jdecl = je.JudgeDecl ?? (judgesMap.TryGetValue(je.JudgeName, out var found) ? found : null);
        if (jdecl is null)
            throw new OrgConfigurationException($"Unknown judge '{je.JudgeName}'.");
        using var activity = OrgTelemetry.Source.StartActivity("org.judge");
        activity?.SetTag("org.name", _spec.Name);
        activity?.SetTag("org.correlation_id", corrId);
        activity?.SetTag("org.actor", actorName);
        activity?.SetTag("org.judge", jdecl.Name);
        EmitPacket(corrId, actorName, jdecl.Name, "judge", "judge");
        if (!_config.TryResolveDecisionTier(jdecl.DecisionTier, out var judgeTier))
            throw new OrgConfigurationException($"Missing DecisionTier binding for '{jdecl.DecisionTier}' (required by judge '{jdecl.Name}').");
        var judgeDriver = _drivers.FindJudge(judgeTier);
        var judgeProvider = judgeDriver.Name;
        activity?.SetTag("org.provider", judgeProvider);
        activity?.SetTag("org.model", judgeTier.Deployment);
        EmitNodeStatus(corrId, jdecl.Name, "active", $"evaluating {judgeProvider}...");
        var jRes = await judgeDriver.EvaluateJudgeAsync(jdecl, je.Evidence, ct);
        var judgeCostUsd = _budgetGate.ComputeModelCostUsd(jdecl.DecisionTier, jRes.InputTokens, jRes.OutputTokens, isJudge: true);
        Budgets.RecordModelUsage(corrId, jdecl.DecisionTier, jRes.InputTokens, jRes.OutputTokens, explicitUsd: judgeCostUsd ?? 0.0);
        activity?.SetTag("org.latency_ms", jRes.LatencyMs);
        activity?.SetTag("org.summary", jRes.RawTelemetrySummary);
        EmitPacket(corrId, jdecl.Name, actorName, $"{jRes.LatencyMs}ms", "judge");
        EmitNodeStatus(corrId, jdecl.Name, "success", jRes.RawTelemetrySummary);
        RecordFlight(corrId, $"Judge:{jdecl.Name}", "JUDGE_EVAL",
            jRes.RawTelemetrySummary, jRes.LatencyMs, jRes.InputTokens, jRes.OutputTokens,
            judgeCostUsd);
        return jRes.JudgmentValue;
    }

    private async Task<object?> ExecutePreCommitToolAsync(string corrId, string actorName, string? callerKey, InvokePreCommitToolEffect te, CancellationToken ct)
    {
        if (!_tools.TryGetValue(te.ToolName, out var tool))
            throw new OrgConfigurationException($"Missing Plane 3 tool adapter for '{te.ToolName}'.");

        EmitPacket(corrId, actorName, te.ToolName, te.OpName, "tool");
        EmitNodeStatus(corrId, te.ToolName, "active", te.OpName);
        var sw = Stopwatch.StartNew();
        var ctx = new OrgCallContext(corrId, actorName, CallerKey: callerKey);
        var (res, cost) = await _budgetGate.InvokeToolAsync(tool, te.OpName, ctx, te.NamedArgs, ct);
        sw.Stop();
        if (_spec.Tools.FirstOrDefault(t => t.Name == te.ToolName)?.OpDecls.FirstOrDefault(o => o.Name == te.OpName) is { } opDecl
            && OrgFile.ContainsFileType(opDecl.ReturnType))
            _files.RegisterReturned(corrId, opDecl.ReturnType, res);

        var isFail = res?.ToString()?.StartsWith("Failed", StringComparison.OrdinalIgnoreCase) == true;
        EmitPacket(corrId, te.ToolName, actorName, isFail ? "Failed" : "OK", "tool");
        EmitNodeStatus(corrId, te.ToolName, isFail ? "error" : "success", isFail ? "Failed" : $"{te.OpName} ({sw.ElapsedMilliseconds}ms)");
        RecordFlight(corrId, $"Tool:{te.ToolName}.{te.OpName}", "ACTOR_TOOL_CALL",
            $"caller={actorName} => {res}", sw.ElapsedMilliseconds, costUsd: cost);
        return res;
    }

    private async Task<object?> ExecuteExternFnAsync(string corrId, string actorName, InvokeExternFnEffect ee, CancellationToken ct)
    {
        if (_externDispatcher is null)
            throw new OrgConfigurationException($"Actor '{actorName}' invoked extern fn '{ee.ExternDecl.Name}' but no Plane 3 extern dispatcher was registered.");

        var sw = Stopwatch.StartNew();
        var ctx = new OrgCallContext(corrId, actorName);
        var res = await _externDispatcher.InvokeAsync(ee.ExternDecl.Name, ctx, ee.NamedArgs, ct);
        sw.Stop();
        if (OrgFile.ContainsFileType(ee.ExternDecl.ReturnType))
            _files.RegisterReturned(corrId, ee.ExternDecl.ReturnType, res);
        RecordFlight(corrId, $"Extern:{ee.ExternDecl.Name}", "EXTERN_FN_CALL", $"=> {res}", sw.ElapsedMilliseconds);
        return res;
    }

    private async Task<bool> DeliverBatchAsync(ActorDecl actor, string key, ActorDeliveryBatch batch, CancellationToken ct, bool isRetry = false)
    {
        if (!isRetry && !actor.IsStateless && !_inInternalPool.Value)
        {
            bool delivered = false;
            await InternalDelivery.RunInInternalPoolAsync(async () =>
            {
                var prevInPool = _inInternalPool.Value;
                _inInternalPool.Value = true;
                try { delivered = await DeliverBatchAsync(actor, key, batch, ct, isRetry: false).ConfigureAwait(false); }
                finally { _inInternalPool.Value = prevInPool; }
            }, ct).ConfigureAwait(false);
            return delivered;
        }
        var previousQueue = _activeLocalQueue.Value;
        var prevCascade = _cascade.Value;
        var cascade = prevCascade ?? new CascadeState();
        var queue = previousQueue ?? new Queue<Func<Task>>();
        _activeLocalQueue.Value = queue;
        if (prevCascade is null) _cascade.Value = cascade;
        var prevInternal = _isInternalHop.Value;
        var prevRetry = _isRetryDelivery.Value;
        var prevHop = _currentHopCount.Value;
        try
        {
            List<(ActorDecl Actor, string Key, ActorDeliveryBatch Batch)> descendants = [];
            if (actor.IsStateless)
            {
                // Stateless actors have no durable store for delivered_through; run their transient sub-batch without
                // throwing DeliveryDeferredException back into an upstream stateful batch (which would re-run side effects).
                _isInternalHop.Value = false;
                _isRetryDelivery.Value = isRetry;
                await FlushOutboxAsync(batch.CorrelationId, actor, key, batch, ct, descendants, startIndex: 0, onEffectCompleted: null).ConfigureAwait(false);
                _currentHopCount.Value = batch.HopCount;
                foreach (var envelope in batch.ReplayEnvelopes)
                    await ScheduleOrDispatchEnvelopeAsync(envelope, ct, descendants).ConfigureAwait(false);
            }
            else
            {
                bool deferred = false;
                ActorDeliveryBatch? deferredBatch = null;
                {
                    await using var lease = await _outboxLeases.TryAcquireAsync(actor, key, batch, ct).ConfigureAwait(false);
                    if (lease is null)
                    {
                        if (_deliveryTally.Value is { } skipped) skipped.Skipped = true;
                        return false;
                    }
                    var freshBatch = lease.Batch;
                    int cursor = freshBatch.DeliveredThrough;
                    var outerBatchEmits = _batchAgentEmits.Value;
                    try
                    {
                        // Never wait on another batch while holding a lease, turn lock or worker slot.
                        // The deferred path retries with the original root ID and checks the head again.
                        if (lease.Deferred) throw new DeliveryDeferredException("earlier_tool_batch");
                        // Losing the lease cancels this token: the new holder owns the remaining effects and the ack.
                        var leaseCt = lease.Token;
                        var agentEmits = new Queue<(OrgEnvelope Envelope, int ParentDepth)>();
                        _batchAgentEmits.Value = agentEmits;
                        _isInternalHop.Value = true;
                        _isRetryDelivery.Value = isRetry;
                        await FlushOutboxAsync(
                            freshBatch.CorrelationId, actor, key, freshBatch, leaseCt, descendants,
                            startIndex: cursor,
                            onEffectCompleted: nextIndex => cursor = nextIndex).ConfigureAwait(false);
                        _currentHopCount.Value = freshBatch.HopCount;
                        int replayStart = Math.Max(0, cursor - freshBatch.Effects.Count);
                        for (int r = replayStart; r < freshBatch.ReplayEnvelopes.Count; r++)
                        {
                            await ScheduleOrDispatchEnvelopeAsync(freshBatch.ReplayEnvelopes[r], leaseCt, descendants).ConfigureAwait(false);
                            cursor = freshBatch.Effects.Count + r + 1;
                        }
                        // Agent emits live only in memory, so hand each to its receiver before the ack makes the batch unrecoverable.
                        _isInternalHop.Value = false;
                        while (agentEmits.TryDequeue(out var emitted))
                        {
                            int savedDepth = _currentHopDepth.Value;
                            _currentHopDepth.Value = emitted.ParentDepth;
                            try { await ScheduleOrDispatchEnvelopeAsync(emitted.Envelope, leaseCt, descendants).ConfigureAwait(false); }
                            finally { _currentHopDepth.Value = savedDepth; }
                        }
                        if (!await lease.TryAcknowledgeAsync().ConfigureAwait(false))
                        {
                            if (_deliveryTally.Value is { } lost) lost.Skipped = true;
                            return false;
                        }
                        InternalDelivery.MarkAcknowledged($"{actor.Name}\n{key}\n{freshBatch.BatchId}");
                    }
                    catch (DeliveryDeferredException ex) when (!ct.IsCancellationRequested)
                    {
                        bool fenced = true;
                        if (cursor > freshBatch.DeliveredThrough)
                        {
                            fenced = await lease.TryCheckpointAsync(cursor).ConfigureAwait(false);
                        }
                        if (!fenced)
                        {
                            if (_deliveryTally.Value is { } lost) lost.Skipped = true;
                            return false;
                        }
                        InternalDelivery.RecordDeferred(ex.Reason);
                        RecordFlight(freshBatch.CorrelationId, $"{actor.Name}[{key}]", "OUTBOX_DEFERRED",
                            $"batch={freshBatch.BatchId} delivered_through={cursor} reason={ex.Reason}");
                        if (_deliveryTally.Value is { } deferredTally) deferredTally.Skipped = true;
                        deferred = true;
                        deferredBatch = freshBatch with { DeliveredThrough = cursor };
                    }
                    catch (OperationCanceledException) when (lease.Lost && !ct.IsCancellationRequested)
                    {
                        if (_deliveryTally.Value is { } lost) lost.Skipped = true;
                        return false;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        if (cursor > freshBatch.DeliveredThrough)
                        {
                            try
                            {
                                await lease.TryCheckpointAsync(cursor).ConfigureAwait(false);
                            }
                            catch { }
                        }
                        var permanent = ex is UnknownEmitTargetException or ToolBudgetExceededException;
                        var updated = await lease.RecordFailureAsync(ex.Message, OutboxMaxAttempts, permanent).ConfigureAwait(false);
                        if (updated?.Dead == true)
                        {
                            RecordFlight(freshBatch.CorrelationId, $"{actor.Name}[{key}]", "OUTBOX_BATCH_DEAD",
                                $"batch={freshBatch.BatchId} attempts={updated.Attempts} error={updated.LastError}");
                            OrgTelemetry.DeliveryBatchDeadLettered.Add(1,
                                new KeyValuePair<string, object?>("org.name", _spec.Name),
                                new KeyValuePair<string, object?>("org.actor", actor.Name),
                                new KeyValuePair<string, object?>("org.permanent", permanent));
                            _events.WriteError($"[autoorg.outbox] batch '{freshBatch.BatchId}' for {actor.Name}[{key}] dead-lettered after {updated.Attempts} attempts: {ModelErrors.Summarize(ex)}");
                            if (cursor < freshBatch.Effects.Count
                                && freshBatch.Effects[cursor].Effect is EmitMessageOutbox failedEmit
                                && _agents.TryGetValue(failedEmit.Target, out var failedBinding)
                                && !string.IsNullOrWhiteSpace(failedBinding.Agent.EscalatesToRole))
                            {
                                var failedAgent = failedBinding.Agent;
                                var reasonTag = $"ModelError:{ex.GetType().Name}";
                                _events.RecordEscalation($"{failedAgent.EscalatesToRole}:{freshBatch.CorrelationId}:{reasonTag}");
                                EmitPacket(freshBatch.CorrelationId, failedAgent.Name, failedAgent.EscalatesToRole, "AGENT_ERROR_ESCALATE", "governance");
                                EmitNodeStatus(freshBatch.CorrelationId, failedAgent.EscalatesToRole, "waiting_role", $"Escalated from {failedAgent.Name}");
                                RecordFlight(freshBatch.CorrelationId, $"Harness:{failedAgent.Name}", "AGENT_ERROR_ESCALATE",
                                    $"Deterministic harness escalation ({reasonTag}) -> {failedAgent.EscalatesToRole}");
                            }
                        }
                        else if (updated is not null)
                        {
                            RecordFlight(freshBatch.CorrelationId, $"{actor.Name}[{key}]", "OUTBOX_BATCH_RETRY_FAILED",
                                $"batch={freshBatch.BatchId} attempts={updated.Attempts}/{OutboxMaxAttempts} error={updated.LastError}");
                        }
                        throw;
                    }
                    finally
                    {
                        _batchAgentEmits.Value = outerBatchEmits;
                    }
                }
                if (deferred && deferredBatch is not null)
                {
                    // Lease is now released; schedule deferred retry in the dedicated retry pool, preserving _inboxRoot.
                    var batchKey = $"{actor.Name}\n{key}\n{deferredBatch.BatchId}";
                    var batchToRetry = deferredBatch;
                    var capturedInboxRoot = _inboxRoot.Value;
                    InternalDelivery.ScheduleDeferredRetry(batchKey, async retryCt =>
                    {
                        var prevRoot = _inboxRoot.Value;
                        _inboxRoot.Value = capturedInboxRoot;
                        try
                        {
                            await DeliverBatchAsync(actor, key, batchToRetry, retryCt, isRetry: true).ConfigureAwait(false);
                        }
                        finally
                        {
                            _inboxRoot.Value = prevRoot;
                        }
                    });
                    // Still flush any descendant batches already committed by earlier effects in this batch.
                    foreach (var child in descendants)
                        queue.Enqueue(() => DeliverBatchAsync(child.Actor, child.Key, child.Batch, ct));
                    if (previousQueue is null)
                        while (queue.TryDequeue(out var next)) await next().ConfigureAwait(false);
                    return false;
                }
            }
            int childParentDepth = _currentHopDepth.Value + 1;
            foreach (var child in descendants)
            {
                var capturedChild = child;
                queue.Enqueue(async () =>
                {
                    int saved = _currentHopDepth.Value;
                    _currentHopDepth.Value = childParentDepth;
                    try { await DeliverBatchAsync(capturedChild.Actor, capturedChild.Key, capturedChild.Batch, ct).ConfigureAwait(false); }
                    finally { _currentHopDepth.Value = saved; }
                });
            }
            if (previousQueue is null)
                while (queue.TryDequeue(out var next)) await next().ConfigureAwait(false);
            return true;
        }
        finally
        {
            _activeLocalQueue.Value = previousQueue;
            _isInternalHop.Value = prevInternal;
            _isRetryDelivery.Value = prevRetry;
            _currentHopCount.Value = prevHop;
            if (prevCascade is null)
            {
                _cascade.Value = null;
                if (cascade.MaxDepth > 0)
                    OrgTelemetry.CascadeDepth.Record(cascade.MaxDepth, new KeyValuePair<string, object?>("org.name", _spec.Name));
            }
        }
    }

    private static string OutboxEffectKindName(OutboxEffect effect) => effect switch
    {
        InvokeIrreversibleToolOutbox => "irreversible_tool",
        AppendMemoryOutbox => "append_memory",
        CurateMemoryOutbox => "curate_memory",
        ScheduleTimerOutbox => "schedule_timer",
        CancelTimerOutbox => "cancel_timer",
        ScheduleReminderOutbox => "schedule_reminder",
        CancelReminderOutbox => "cancel_reminder",
        EmitMessageOutbox => "emit_message",
        RoleTaskOutbox => "assign_role_task",
        EscalateOutbox => "escalate",
        _ => effect.GetType().Name
    };

    private async Task FlushOutboxAsync(
        string corrId,
        ActorDecl actor,
        string key,
        ActorDeliveryBatch batch,
        CancellationToken ct,
        List<(ActorDecl Actor, string Key, ActorDeliveryBatch Batch)> descendants,
        int startIndex = 0,
        Action<int>? onEffectCompleted = null)
    {
        for (int effectIdx = Math.Max(0, startIndex); effectIdx < batch.Effects.Count; effectIdx++)
        {
            var delivery = batch.Effects[effectIdx];
            long effStart = Stopwatch.GetTimestamp();
            try
            {
            switch (delivery.Effect)
            {
                case InvokeIrreversibleToolOutbox irr:
                    await InvokeIrreversibleToolAsync(corrId, actor.Name, actor.KeyBy is not null ? key : null, irr, batch.LawSha256, ct);
                    break;

                case AppendMemoryOutbox am:
                    AppendActorMemory(corrId, actor.Name, batch.MemoryGroups, am);
                    break;

                case CurateMemoryOutbox cm:
                    CurateActorMemory(corrId, actor.Name, batch.MemoryGroups, cm);
                    break;

                case ScheduleTimerOutbox st:
                    ScheduleInMemoryTimer(actor, key, corrId, st);
                    RecordFlight(corrId, $"{actor.Name}[{key}]", "TIMER_SCHEDULED",
                        $"{st.TimerName} after {st.AfterDuration}{(st.EveryDuration is not null ? $" every {st.EveryDuration}" : "")}");
                    break;

                case CancelTimerOutbox ctOut:
                    CancelInMemoryTimer(actor.Name, key, ctOut.TimerName);
                    RecordFlight(corrId, $"{actor.Name}[{key}]", "TIMER_CANCELLED", ctOut.TimerName);
                    break;

                case ScheduleReminderOutbox sr:
                    await Reminders.ScheduleAsync(
                        actor.Name,
                        key,
                        sr.ReminderName,
                        corrId,
                        DurationParser.Parse(sr.AfterDuration),
                        sr.EveryDuration is not null ? DurationParser.Parse(sr.EveryDuration) : null,
                        ct).ConfigureAwait(false);
                    StartReminderScheduler();
                    ReminderDispatcher?.SignalWakeup();
                    RecordFlight(corrId, $"{actor.Name}[{key}]", "REMINDER_SCHEDULED",
                        $"{sr.ReminderName} after {sr.AfterDuration}{(sr.EveryDuration is not null ? $" every {sr.EveryDuration}" : "")}");
                    break;

                case CancelReminderOutbox crOut:
                    await Reminders.CancelAsync(actor.Name, key, crOut.ReminderName, ct).ConfigureAwait(false);
                    RecordFlight(corrId, $"{actor.Name}[{key}]", "REMINDER_CANCELLED", crOut.ReminderName);
                    break;

                case EmitMessageOutbox em:
                    int nextHop = batch.HopCount + 1;
                    if (InternalDelivery.IsHopLimitExceeded(nextHop))
                    {
                        RecordFlight(corrId, $"{actor.Name}[{key}]", "DELIVERY_MAX_HOPS_EXCEEDED",
                            $"dropped emit {em.MsgType} -> {em.Target} at hop {nextHop} (max_hops={InternalDelivery.Binding.MaxHops})");
                        break;
                    }
                    SignalActorEmit(corrId, actor.Name, em.Target, em.MsgType);
                    var prevHop = _currentHopCount.Value;
                    _currentHopCount.Value = nextHop;
                    try
                    {
                        await ScheduleOrDispatchEnvelopeAsync(delivery.Envelope!, ct, descendants).ConfigureAwait(false);
                        // If this emit ran an agent, drain its emits immediately (unbounded) so a later deferral never re-runs the agent.
                        if (_agents.ContainsKey(em.Target) && _batchAgentEmits.Value is { Count: > 0 } agentQueue)
                        {
                            var savedInternal = _isInternalHop.Value;
                            _isInternalHop.Value = false;
                            try
                            {
                                while (agentQueue.TryDequeue(out var emitted))
                                {
                                    int savedDepth = _currentHopDepth.Value;
                                    _currentHopDepth.Value = emitted.ParentDepth;
                                    try { await ScheduleOrDispatchEnvelopeAsync(emitted.Envelope, ct, descendants).ConfigureAwait(false); }
                                    finally { _currentHopDepth.Value = savedDepth; }
                                }
                            }
                            finally { _isInternalHop.Value = savedInternal; }
                        }
                    }
                    finally { _currentHopCount.Value = prevHop; }
                    break;

                case RoleTaskOutbox rt:
                    var taskDecl = _spec.RoleTaskDecls.FirstOrDefault(t => t.Name == rt.TaskName);
                    var request = new RoleTaskRequest(corrId, actor.Name, rt.RoleName, rt.TaskName, rt.BoundHash, rt.ContextArgs,
                        taskDecl is null ? null : RoleTaskCodec.BuildSchema(_spec, taskDecl),
                        key, actor.KeyBy?.Name, delivery.EffectId, ActorStateSnapshot: batch.ApprovalFields,
                        RootEnvelopeId: delivery.Envelope?.RootEnvelopeId ?? _inboxRoot.Value);
                    using (var taskActivity = BeginRoleTask(request))
                    {
                        var response = await _roleTaskHandler.AssignRoleTaskAsync(request, ct);
                        taskActivity?.SetTag("org.parked", response.Parked);
                        taskActivity?.SetTag("org.timed_out", response.TimedOut);
                        taskActivity?.SetTag("org.principal", response.PrincipalId);

                        if (response.Parked)
                        {
                            RecordRoleTaskParked(request);
                            break;
                        }

                        var resolvedRole = string.IsNullOrWhiteSpace(response.ResolvedRole) ? rt.RoleName : response.ResolvedRole;
                        if (response.TimedOut)
                        {
                            await RecordRoleTaskSlaTimeoutAsync(corrId, actor.Name, key, resolvedRole, rt.TaskName, rt.BoundHash, null, $"rtto_{delivery.EffectId}", ct).ConfigureAwait(false);
                            break;
                        }

                        Dictionary<string, object?> validated = new(response.Response, StringComparer.Ordinal);
                        if (taskDecl is not null)
                        {
                            if (!RoleTaskCodec.TryValidateResponse(_spec, taskDecl, response.Response, out validated, out var verr))
                                throw new InvalidOperationException($"Invalid response for task '{rt.TaskName}': {verr}");
                        }

                        EmitNodeStatus(corrId, resolvedRole, "success", $"Responded {rt.TaskName}");
                        RecordFlight(corrId, $"Role:{resolvedRole}", "ROLE_TASK_RESPONDED",
                            $"task={rt.TaskName} by={response.PrincipalId}");
                        EmitPacket(corrId, resolvedRole, actor.Name, rt.TaskName, "governance");

                        var respPayload = RoleTaskCodec.MaterializeResponsePayload(
                            actor, key, resolvedRole, response.PrincipalId, rt.BoundHash, validated);
                        var baseEnv = delivery.Envelope!;
                        var responseEnvelope = baseEnv with
                        {
                            Sender = resolvedRole,
                            MsgType = rt.TaskName,
                            Payload = respPayload
                        };
                        await ScheduleOrDispatchEnvelopeAsync(responseEnvelope, ct, descendants).ConfigureAwait(false);
                    }
                    break;

                case EscalateOutbox esc:
                    RecordActorEscalation(corrId, actor.Name, key, esc.RoleName, esc.Reason);
                    break;
            }
            onEffectCompleted?.Invoke(effectIdx + 1);
            }
            finally
            {
                OrgTelemetry.DeliveryEffectLatency.Record(Stopwatch.GetElapsedTime(effStart).TotalSeconds,
                    new KeyValuePair<string, object?>("org.name", _spec.Name),
                    new KeyValuePair<string, object?>("effect.kind", OutboxEffectKindName(delivery.Effect)));
            }
        }
    }

    /// <summary>
    /// Runs a committed irreversible tool call with this engine's bindings, budgets, telemetry and flight log.
    /// Like the other per-effect operations below, external actor hosts share it with the in-process outbox.
    /// <paramref name="callerKey"/> is the actor key, or null when the actor declares none.
    /// </summary>
    public async Task InvokeIrreversibleToolAsync(
        string correlationId,
        string actorName,
        string? callerKey,
        InvokeIrreversibleToolOutbox call,
        string lawSha256,
        CancellationToken ct = default)
    {
        using var outboxActivity = OrgTelemetry.Source.StartActivity("org.outbox");
        outboxActivity?.SetTag("org.name", _spec.Name);
        outboxActivity?.SetTag("org.law_sha256", lawSha256);
        outboxActivity?.SetTag("org.correlation_id", correlationId);
        outboxActivity?.SetTag("org.actor", actorName);
        outboxActivity?.SetTag("org.outbox.kind", "irreversible_tool");
        outboxActivity?.SetTag("org.tool", $"{call.ToolName}.{call.OpName}");
        outboxActivity?.SetTag("org.idempotency_key", call.IdempotencyKey);
        if (!_tools.TryGetValue(call.ToolName, out var tool))
            throw new OrgConfigurationException($"Missing Plane 3 tool adapter for '{call.ToolName}'.");
        EmitPacket(correlationId, actorName, call.ToolName, $"{call.OpName} [outbox]", "tool");
        EmitNodeStatus(correlationId, call.ToolName, "active", $"{call.OpName} (idempotent)");
        var sw = Stopwatch.StartNew();
        var ctx = new OrgCallContext(correlationId, actorName, IdempotencyKey: call.IdempotencyKey, CallerKey: callerKey);
        var (res, cost) = await _budgetGate.InvokeToolAsync(tool, call.OpName, ctx,
            OrgValueTypes.CoerceToolArgs(_spec, call.ToolName, call.OpName, call.NamedArgs), ct).ConfigureAwait(false);
        var afterTool = Budgets.GetSnapshot(correlationId);
        outboxActivity?.SetTag("org.budget.usd", afterTool.TotalUsd);
        outboxActivity?.SetTag("org.budget.breached", afterTool.Breached);
        sw.Stop();
        EmitPacket(correlationId, call.ToolName, actorName, "OK", "tool");
        EmitNodeStatus(correlationId, call.ToolName, "success", $"{call.OpName} ({sw.ElapsedMilliseconds}ms)");
        RecordFlight(correlationId, $"Tool:{call.ToolName}.{call.OpName}", "OUTBOX_IRREVERSIBLE_CALL",
            $"idem={call.IdempotencyKey} => {res}", sw.ElapsedMilliseconds, costUsd: cost);
    }

    /// <summary>Applies a committed memory append, then broadcasts and records it.</summary>
    public void AppendActorMemory(string correlationId, string actorName, IReadOnlyList<string> memoryGroups, AppendMemoryOutbox append)
    {
        EmitPacket(correlationId, actorName, append.MemoryName, "append", "memory");
        Memory.AppendDirect(actorName, memoryGroups, append.MemoryName, append.Entry);
        BroadcastMemorySnapshot(append.MemoryName, correlationId);
        EmitNodeStatus(correlationId, append.MemoryName, "success", $"appended ({Memory.PeekCanonical(append.MemoryName).Count})");
        RecordFlight(correlationId, $"Memory:{append.MemoryName}", "MEMORY_APPEND", append.Entry);
    }

    /// <summary>Applies a committed memory curation, then broadcasts and records it.</summary>
    public void CurateActorMemory(string correlationId, string actorName, IReadOnlyList<string> memoryGroups, CurateMemoryOutbox curate)
    {
        EmitPacket(correlationId, actorName, curate.MemoryName, "curate", "memory");
        var promoted = Memory.CurateDirect(actorName, memoryGroups, curate.MemoryName, curate.Entry);
        BroadcastMemorySnapshot(curate.MemoryName, correlationId);
        EmitNodeStatus(correlationId, curate.MemoryName, "success", $"curated ({promoted})");
        RecordFlight(correlationId, $"Memory:{curate.MemoryName}", "MEMORY_CURATED", $"promoted={promoted} entry={curate.Entry}");
    }

    /// <summary>Signals that an actor's committed emit is being sent.</summary>
    public void SignalActorEmit(string correlationId, string actorName, string target, string msgType)
        => EmitPacket(correlationId, actorName, target, msgType, "message");

    /// <summary>Records a delivered <c>emit … -> External</c> and notifies <see cref="OnExternalOutput"/> observers.</summary>
    public void RecordExternalOutput(ExternalOutputEvent output)
    {
        lock (_externalOutputs)
        {
            if (_externalOutputs.Count >= OrgEventLog.MaxInMemoryEntries)
                _externalOutputs.RemoveRange(0, _externalOutputs.Count - OrgEventLog.MaxInMemoryEntries + 1);
            _externalOutputs.Add(output);
        }
        try { OnExternalOutput?.Invoke(output); } catch { /* observer exceptions never disrupt runtime */ }

        EmitNodeStatus(output.CorrelationId, "External", "success", output.MsgType);
        RecordFlight(output.CorrelationId, output.Sender, "EXTERNAL_OUT", $"{output.MsgType}({OrgEventLog.FormatPayload(output.Payload)})");
    }

    /// <summary>Records a role task request and starts its <c>org.role_task</c> span; the caller disposes the span.</summary>
    public Activity? BeginRoleTask(RoleTaskRequest request)
    {
        var activity = OrgTelemetry.Source.StartActivity("org.role_task");
        activity?.SetTag("org.name", _spec.Name);
        activity?.SetTag("org.correlation_id", request.CorrelationId);
        activity?.SetTag("org.actor", request.ActorName);
        activity?.SetTag("org.role", request.RoleName);
        activity?.SetTag("org.task", request.TaskName);
        activity?.SetTag("org.bound_hash", request.BoundHash);
        EmitPacket(request.CorrelationId, request.ActorName, request.RoleName, $"{request.TaskName} ({request.BoundHash})", "governance");
        EmitNodeStatus(request.CorrelationId, request.RoleName, "waiting_role", $"Assigned {request.TaskName}");
        EmitNodeStatus(request.CorrelationId, request.ActorName, "waiting_role", $"Paused on {request.RoleName}");
        RecordFlight(request.CorrelationId, $"RoleTask:{request.RoleName}", "ROLE_TASK_REQUESTED",
            $"actor={request.ActorName}[{request.ActorKey}] task={request.TaskName} hash={request.BoundHash}");
        return activity;
    }

    /// <summary>Records that a role task is stored and waits for a later response.</summary>
    public void RecordRoleTaskParked(RoleTaskRequest request)
        => RecordFlight(request.CorrelationId, $"RoleTask:{request.RoleName}", "ROLE_TASK_PARKED",
            $"actor={request.ActorName}[{request.ActorKey}] task={request.TaskName} hash={request.BoundHash}");

    private static ActorInstanceState StateForVersion(ActorPersistedEntry? entry, ActorDecl actor, string version)
    {
        var state = entry?.State ?? ActorInstanceState.CreateInitial(actor);
        if (state.ActorVersion is { } stored && stored != version)
            throw new InvalidOperationException($"Cannot run {actor.Name} at version {version}: persisted version is {stored}.");
        state.ActorVersion = version;
        return state;
    }

    /// <summary>
    /// Reserves a public ingress root's place in a threaded agent's thread-lock queue before any budget or model work,
    /// so a saturated thread is shed with `429` without side effects. Released once the thread lock is held.
    /// </summary>
    private IDisposable? EnterAgentThreadWait(AgentActivation activation)
        => _agentTurns.FindConversationLock(activation) is { } conversation
            ? IngressAdmission.EnterKeyWait(conversation.Name, conversation.IsBusy)
            : null;

    /// <summary>Connects one agent turn to the async-local delivery context this engine dispatched it in.</summary>
    private sealed class AgentTurnDelivery(
        OrgFabricEngine engine,
        string inboundEnvelopeId,
        List<(ActorDecl Actor, string Key, ActorDeliveryBatch Batch)>? descendants = null,
        IDisposable? targetPermit = null) : IAgentTurnDelivery
    {
        private readonly List<(OrgEnvelope Envelope, int ParentDepth)> _held = [];

        public bool RetriesFailedTurn => engine._isInternalHop.Value;
        public bool HasHeldEmits => _held.Count > 0;

        public void Emit(OrgEnvelope envelope)
        {
            envelope = envelope with { RootEnvelopeId = engine._inboxRoot.Value ?? inboundEnvelopeId };
            if (envelope.Target != "External" && engine.OnEnvelopeScheduled is { } schedule)
                schedule(envelope, ct => engine.DispatchScheduledEnvelopeAsync(envelope, ct));
            else
                _held.Add((envelope, engine._currentHopDepth.Value));
        }

        public async Task ReleaseTargetAndDeliverEmitsAsync(CancellationToken ct)
        {
            targetPermit?.Dispose();
            if (_held.Count == 0) return;

            var savedInternal = engine._isInternalHop.Value;
            var emitDescendants = engine._batchAgentEmits.Value is not null ? descendants : null;
            engine._isInternalHop.Value = false;
            try
            {
                foreach (var (envelope, parentDepth) in _held)
                {
                    int savedDepth = engine._currentHopDepth.Value;
                    engine._currentHopDepth.Value = parentDepth;
                    try { await engine.ScheduleOrDispatchEnvelopeAsync(envelope, ct, emitDescendants).ConfigureAwait(false); }
                    finally { engine._currentHopDepth.Value = savedDepth; }
                }
            }
            finally { engine._isInternalHop.Value = savedInternal; }
        }
    }

    /// <summary>Sink for runtime error logs (agent model failures, dead-lettered outbox batches). Defaults to <see cref="Console.Error"/>.</summary>
    public Action<string>? OnErrorLog
    {
        get => _events.OnErrorLog;
        set => _events.OnErrorLog = value;
    }
}
