using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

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
    private readonly List<IOrgModelDriver> _drivers;
    private readonly Dictionary<string, IOrgToolAdapter> _tools;
    private readonly IRoleTaskHandler _roleTaskHandler;
    private readonly IOrgExternDispatcher? _externDispatcher;
    private readonly Dictionary<string, Func<AgentCapabilityShell, AIAgent>> _externalAgents = new(StringComparer.Ordinal);

    private Dictionary<string, ActorDecl> _actors;
    private Dictionary<string, AgentBinding> _agents;
    private Dictionary<string, MsgDecl> _messages;
    private Dictionary<string, JudgeDecl> _judges;

    // Agent turns can span a hot-swap. Publish each declaration with its bundle's decision registry.
    private sealed record AgentBinding(AgentDecl Agent, IReadOnlyDictionary<string, DecisionDecl> Decisions);

    private static Dictionary<string, AgentBinding> BindAgents(OrgSpec spec)
    {
        var decisions = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        return spec.Agents.ToDictionary(a => a.Name, a => new AgentBinding(a, decisions), StringComparer.Ordinal);
    }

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
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _threadLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _deliveringBatches = new(StringComparer.Ordinal);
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
    private readonly BoundedEnvelopeLru _agentEnvelopeLru = new(4096);
    private volatile bool _disposed;
    private long _deliveryWaiters;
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
    private sealed class BoundedEnvelopeLru(int capacity)
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, LinkedListNode<string>> _map = new(StringComparer.Ordinal);
        private readonly LinkedList<string> _order = new();
        private readonly int _capacity = Math.Max(1, capacity);

        /// <summary>Returns true if this key is new; false if it was already seen (rerun).</summary>
        public bool TryRecordFirstSeen(string key)
        {
            lock (_lock)
            {
                if (_map.TryGetValue(key, out var existing))
                {
                    _order.Remove(existing);
                    _order.AddFirst(existing);
                    return false;
                }
                var node = _order.AddFirst(key);
                _map[key] = node;
                if (_map.Count > _capacity && _order.Last is { } oldest)
                {
                    _order.RemoveLast();
                    _map.Remove(oldest.Value);
                }
                return true;
            }
        }
    }
    private sealed class HandoffContext(string rootEnvelopeId)
    {
        public string RootEnvelopeId { get; } = rootEnvelopeId;
        public string? Outcome { get; set; }
        public string? ExecutedPod { get; set; }
        public bool CascadeOnOwner { get; set; }
    }
    private readonly List<FlightEvent> _flightLog = [];
    private readonly OrgTelemetryTracker _telemetry = new();
    private readonly List<ExternalOutputEvent> _externalOutputs = [];
    private readonly HashSet<string> _escalations = new(StringComparer.Ordinal);

    public string OrgName => _spec.Name;
    public bool IsDisposed => _disposed;
    public long DeliveryWaiters => Volatile.Read(ref _deliveryWaiters);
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
    public IFileStore Files { get; }
    public string FileScope { get; set; }
    public AgentSandboxManager? Sandboxes { get; }
    private const int MaxTrackedFileCorrelations = 4096;
    private readonly object _correlationFilesGate = new();
    private readonly Dictionary<string, (LinkedListNode<string> Node, Dictionary<string, OrgFile> Files)> _correlationFiles = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _correlationFilesOrder = new();
    public JsonlReplayRecorder? ReplayRecorder { get; }
    public ShadowEvaluationRunner? ShadowRunner { get; }
    public CorrelationBudgetTracker Budgets { get; private set; }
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
    public IDistributedBudgetLedger? DistributedBudgetLedger { get; set; }
    public long DistributedBudgetReserveCents { get; set; } = 100;
    /// <summary>
    /// How long a delivery lease on a pending outbox batch lasts before another replica may redeliver it.
    /// The holder renews it at a third of this interval while flushing, so long agent runs and approval waits keep it.
    /// </summary>
    public TimeSpan OutboxLeaseDuration { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>Maximum failed delivery attempts before a pending outbox batch is parked as <c>dead</c>.</summary>
    public int OutboxMaxAttempts { get; set; } = 8;
    /// <summary>Lease owner identity for this engine instance.</summary>
    public string OutboxLeaseOwner { get; } = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";
    public TimeSpan DistributedBudgetLeaseDuration { get; set; } = TimeSpan.FromMinutes(2);
    public IThreadCompactor? ThreadCompactor { get; set; }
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
    public int? MaxAgentStepsPerCorrelation { get; set; }
    /// <summary>Optional pre-step token estimate checked before authorizing an agent step (matching <c>AgentStepTokens</c>).</summary>
    public int ProjectedAgentStepTokens { get; set; }
    /// <summary>Optional pre-step USD cost estimate checked before authorizing an agent step (matching <c>AgentStepCostUsd</c>).</summary>
    public double ProjectedAgentStepCostUsd { get; set; }
    private readonly object _agentStepsGate = new();
    private readonly Dictionary<string, int> _correlationAgentSteps = new(StringComparer.Ordinal);
    public event Action<RealtimeOrgSignal>? OnSignal;

    private int GetCorrelationAgentSteps(string correlationId)
    {
        lock (_agentStepsGate)
            return _correlationAgentSteps.GetValueOrDefault(correlationId);
    }

    private bool TryReserveAgentStep(string correlationId)
    {
        if (MaxAgentStepsPerCorrelation is not int maxSteps) return true;
        lock (_agentStepsGate)
        {
            var current = _correlationAgentSteps.GetValueOrDefault(correlationId);
            if (current >= maxSteps) return false;
            _correlationAgentSteps[correlationId] = current + 1;
            return true;
        }
    }

    private void RecordAgentStepCapEscalation(string correlationId, AgentDecl agent, int maxSteps)
    {
        EmitNodeStatus(correlationId, agent.Name, "blocked", "max-agent-steps");
        if (!string.IsNullOrWhiteSpace(agent.EscalatesToRole))
        {
            lock (_escalations) _escalations.Add($"{agent.EscalatesToRole}:{correlationId}:MaxAgentSteps");
            EmitPacket(correlationId, agent.Name, agent.EscalatesToRole, "MAX_TURNS_ESCALATE", "governance");
            EmitNodeStatus(correlationId, agent.EscalatesToRole, "waiting_role", $"Escalated from {agent.Name}");
            RecordFlight(correlationId, $"Harness:{agent.Name}", "MAX_TURNS_ESCALATE",
                $"Deterministic harness escalation (MaxAgentSteps={maxSteps}) -> {agent.EscalatesToRole}");
        }
    }

    /// <summary>
    /// Authorizes an agent continuation step against the correlation budget using incremental usage plus projected step cost/tokens.
    /// Records the breach and escalation when denied without charging synthetic tokens.
    /// </summary>
    public bool TryAuthorizeAgentBudgetContinuation(string correlationId)
    {
        var decision = Budgets.TryAuthorizeStep(correlationId, ProjectedAgentStepTokens, ProjectedAgentStepCostUsd);
        if (decision.Allowed) return true;
        RecordFlight(correlationId, $"Budget:{decision.Snapshot.BreachedBudgetName}", "BUDGET_EXCEEDED",
            decision.Snapshot.BreachReason ?? "budget exceeded");
        if (string.Equals(decision.Snapshot.OnExceededAction, "escalate", StringComparison.OrdinalIgnoreCase) && decision.Snapshot.EscalateRole is string escRole)
            lock (_escalations) _escalations.Add($"{escRole}:{correlationId}:BudgetExceeded");
        return false;
    }

    /// <summary>
    /// Authorizes an agent continuation step against <see cref="MaxAgentStepsPerCorrelation"/>.
    /// Records the harness escalation when the cap has been reached.
    /// </summary>
    public bool TryAuthorizeAgentStepCapContinuation(string correlationId, AgentDecl agent)
    {
        if (MaxAgentStepsPerCorrelation is int maxSteps && GetCorrelationAgentSteps(correlationId) >= maxSteps)
        {
            RecordAgentStepCapEscalation(correlationId, agent, maxSteps);
            return false;
        }
        return true;
    }

    public void RecordActorEscalation(string correlationId, string actorName, string key, string roleName, string reason)
    {
        lock (_escalations) _escalations.Add($"{roleName}:{key}:{reason}");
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
            lock (_escalations) _escalations.Add($"{roleName}:{actorKey}:sla_escalated->{escalatedToRole}");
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
            lock (_escalations) _escalations.Add($"{roleName}:{actorKey}:sla_expired({taskName})");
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
        _tools = toolAdapters.ToDictionary(t => t.ToolName, StringComparer.Ordinal);
        foreach (var declTool in DeclarativeToolFactory.CreateFromBindings(config))
            _tools.TryAdd(declTool.ToolName, declTool);
        _roleTaskHandler = roleTaskHandler;
        _externDispatcher = externDispatcher;
        _kernel = new OrgStepKernel(_spec, config.TunableOverrides);

        _drivers = (modelDrivers ?? OrgModelDriverRegistry.CreateAll(config)).ToList();
        foreach (var driver in _drivers)
            driver.Validate(config);
        RequireDriversForSpec(_spec, config);
        Func<string, string, float[]?>? embedder = null;
        foreach (var driver in _drivers)
        {
            embedder = driver.TryCreateEmbedder();
            if (embedder is not null) break;
        }
        Memory = new ScopedMemoryBroker(_spec, config.MemoryBindings, config.BaseDirectory, embedder);
        Threads = threadStore ?? AgentThreadStoreFactory.Create(config.ThreadBinding, config.BaseDirectory);
        ActorStore = actorStateStore ?? ActorStateStoreFactory.Create(config.ActorBinding, config.BaseDirectory);
        Files = fileStore ?? FileStoreFactory.Create(config.FileBinding, config.BaseDirectory);
        FileScope = _spec.Name;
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
        var (tierPricing, toolPricing) = BuildPricingMaps(_spec, config);
        Budgets = new CorrelationBudgetTracker(_spec.Budgets, tierPricing: tierPricing, toolCallPricing: toolPricing);

        _actors = _spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        _agents = BindAgents(_spec);
        _messages = _spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        _judges = _spec.Judges.ToDictionary(j => j.Name, StringComparer.Ordinal);

        foreach (var actor in _spec.Actors)
            _actorStates[actor.Name] = new ConcurrentDictionary<string, ActorInstanceState>(StringComparer.Ordinal);

        foreach (var entry in ActorStore.LoadAllAsync(_actors).GetAwaiter().GetResult())
        {
            if (_actorStates.TryGetValue(entry.ActorName, out var byKey))
                byKey[entry.Key] = entry.State;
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
                catch (UnknownEmitTargetException)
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
        foreach (var driver in _drivers)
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
        _externalAgents[agentName] = factory;
        return this;
    }

    /// <summary>
    /// Zero-rebuild Plane 1 hot-swap: permitted ONLY when the new bundle passes ProofPolicy AND keeps identical contract_sha256.
    /// </summary>
    public void HotSwapBundle(OrgBundle nextBundle)
        => UpgradeBundleAsync(nextBundle, UpgradePolicy.MigrateInPlace).GetAwaiter().GetResult();

    private static (Dictionary<string, (double InputPer1M, double OutputPer1M)> TierPricing, Dictionary<string, double> ToolPricing)
        BuildPricingMaps(OrgSpec spec, OrgRuntimeConfig config)
    {
        var tierPricing = new Dictionary<string, (double, double)>(StringComparer.Ordinal);
        foreach (var (name, tier) in config.ModelTiers)
            tierPricing[name] = (tier.InputUsdPer1M, tier.OutputUsdPer1M);

        var toolPricing = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var t in spec.Tools)
            if (t.CostUsd > 0.0)
                toolPricing[t.Name] = t.CostUsd;
        if (config.ToolBindings is not null)
            foreach (var (name, tb) in config.ToolBindings)
                if (tb.CostUsdPerCall > 0.0)
                    toolPricing[name] = tb.CostUsdPerCall;
        return (tierPricing, toolPricing);
    }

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
            var (nextTierPricing, nextToolPricing) = BuildPricingMaps(_spec, _config);
            Budgets.UpdateRules(_spec.Budgets, nextTierPricing, nextToolPricing);
            _actors = _spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
            _agents = BindAgents(_spec);
            _messages = _spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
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

    private void EmitSignal(string type, string corrId, object data)
    {
        if (OnSignal is not { } handler) return;
        try { handler(new RealtimeOrgSignal(type, corrId, data)); }
        catch { /* observer exceptions never disrupt runtime */ }
    }

    private void EmitPacket(string corrId, string from, string to, string label, string category = "message")
    {
        if (OnSignal is null) return;
        EmitSignal("packet", corrId, new { from, to, label, category, ts = DateTimeOffset.UtcNow });
    }

    private void EmitNodeStatus(string corrId, string nodeId, string status, string? badge = null)
    {
        if (OnSignal is null) return;
        EmitSignal("node_status", corrId, new { nodeId, status, badge, ts = DateTimeOffset.UtcNow });
    }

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
        => EmitSignal("memory_state", corrId, MemorySnapshot(Memory, storeName));

    public IReadOnlyList<FlightEvent> FlightLog { get { lock (_flightLog) return _flightLog.ToList(); } }
    public IReadOnlyCollection<string> Escalations { get { lock (_escalations) return _escalations.ToList(); } }

    public IReadOnlyList<string> GetAgentCapabilityToolNames(string agentName)
    {
        var ag = _agents[agentName];
        return BuildAgentCapabilityTools("inspect", "inspect", ag, null, () => { }, () => { }).Select(t => t.Name).ToList();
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

    public OrgTelemetrySnapshot GetTelemetrySnapshot()
    {
        int retained;
        lock (_flightLog) retained = _flightLog.Count;
        return _telemetry.GetSnapshot(retained);
    }

    public CorrelationQueryPage QueryCorrelations(
        string? actor = null,
        string? status = null,
        long? minLatencyMs = null,
        string? query = null,
        string? sort = null,
        int limit = 50,
        int offset = 0)
        => _telemetry.QueryCorrelations(actor, status, minLatencyMs, query, sort, limit, offset);

    public FlightQueryPage QueryFlights(
        string? correlationId = null,
        string? actor = null,
        string? kind = null,
        DateTimeOffset? since = null,
        int limit = 200,
        int offset = 0)
    {
        limit = Math.Clamp(limit, 1, 2000);
        offset = Math.Max(0, offset);
        List<FlightEvent> matched;
        lock (_flightLog)
        {
            matched = new List<FlightEvent>();
            foreach (var ev in _flightLog)
            {
                if (!string.IsNullOrEmpty(correlationId) && !string.Equals(ev.CorrelationId, correlationId, StringComparison.Ordinal))
                    continue;
                if (!string.IsNullOrEmpty(actor) && !string.Equals(OrgTelemetryTracker.ParseActorName(ev.Principal), actor, StringComparison.Ordinal))
                    continue;
                if (!string.IsNullOrEmpty(kind) && !string.Equals(ev.EventKind, kind, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (since is DateTimeOffset s && ev.Timestamp < s)
                    continue;
                matched.Add(ev);
            }
        }
        var total = matched.Count;
        var page = offset >= total ? [] : matched.Skip(offset).Take(limit).ToArray();
        return new FlightQueryPage(total, page);
    }

    private const int MaxInMemoryLogEntries = 10_000;

    private double? ComputeModelCostUsd(string tierName, int inTok, int outTok, bool isJudge = false)
    {
        if (inTok <= 0 && outTok <= 0) return null;
        double inRate = 0.0, outRate = 0.0;
        if (isJudge)
        {
            if (_config.TryResolveDecisionTier(tierName, out var dt))
            {
                inRate = dt.InputUsdPer1M;
                outRate = dt.OutputUsdPer1M;
            }
        }
        else if (_config.TryResolveModelTier(tierName, out var mt))
        {
            inRate = mt.InputUsdPer1M;
            outRate = mt.OutputUsdPer1M;
        }
        if (inRate <= 0.0 && outRate <= 0.0) return null;
        return Math.Round((Math.Max(0, inTok) / 1_000_000.0) * inRate + (Math.Max(0, outTok) / 1_000_000.0) * outRate, 8);
    }

    private double? ComputeToolCostUsd(string toolName)
    {
        if (_config.ToolBindings is not null && _config.ToolBindings.TryGetValue(toolName, out var tb) && tb.CostUsdPerCall > 0.0)
            return tb.CostUsdPerCall;
        var decl = _spec.Tools.FirstOrDefault(t => string.Equals(t.Name, toolName, StringComparison.Ordinal));
        if (decl is { CostUsd: > 0.0 })
            return decl.CostUsd;
        return null;
    }

    /// <summary>
    /// Seeds the in-memory flight log and telemetry with events a host persisted from <see cref="OnSignal"/> before a
    /// restart. Call it before any traffic; no signals are raised.
    /// </summary>
    public void RestoreFlightLog(IReadOnlyList<FlightEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        lock (_flightLog)
            _flightLog.InsertRange(0, events.TakeLast(Math.Max(0, MaxInMemoryLogEntries - _flightLog.Count)));
        foreach (var ev in events) _telemetry.Record(ev);
    }

    /// <summary>Adds events that another process of the same organization recorded. No signals are raised.</summary>
    public void AddFlights(IReadOnlyList<FlightEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        lock (_flightLog)
        {
            foreach (var ev in events)
            {
                // Clocks differ a little and news travels late: keep the log in time order.
                var at = _flightLog.Count;
                while (at > 0 && _flightLog[at - 1].Timestamp > ev.Timestamp) at--;
                _flightLog.Insert(at, ev);
            }
            if (_flightLog.Count > MaxInMemoryLogEntries) _flightLog.RemoveRange(0, _flightLog.Count - MaxInMemoryLogEntries);
        }
        foreach (var ev in events) _telemetry.Record(ev);
    }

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
    {
        var ev = new FlightEvent(DateTimeOffset.UtcNow, corrId, principal, kind, detail, ms, inTok, outTok, costUsd);
        lock (_flightLog)
        {
            if (_flightLog.Count >= MaxInMemoryLogEntries)
                _flightLog.RemoveRange(0, _flightLog.Count - MaxInMemoryLogEntries + 1);
            _flightLog.Add(ev);
        }
        _telemetry.Record(ev);
        EmitSignal("flight", corrId, ev);
    }

    private void EnqueueForCorrelation(OrgEnvelope env, CancellationToken ct)
    {
        int parentDepth = _currentHopDepth.Value;
        if (env.Target != "External" && OnEnvelopeScheduled is { } schedule)
            schedule(env, c => DispatchScheduledEnvelopeAsync(env, c));
        else if (_batchAgentEmits.Value is { } batchEmits)
            batchEmits.Enqueue((env, parentDepth));
        else
            _activeLocalQueue.Value!.Enqueue(async () =>
            {
                int saved = _currentHopDepth.Value;
                _currentHopDepth.Value = parentDepth;
                try { await DispatchEnvelopeAsync(env, ct).ConfigureAwait(false); }
                finally { _currentHopDepth.Value = saved; }
            });
    }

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

    public void RecordEmitTargetRemoved(string correlationId, string sender, string target, string msgType, bool recordMetric = true)
    {
        RecordFlight(correlationId, sender, "EMIT_TARGET_REMOVED", $"{msgType} -> {target} (target not found)");
        if (recordMetric)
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
                RegisterEnvelopeFiles(coerced);
                await DispatchToActorViaKernelAsync(actor, coerced, ct, descendants, ingressRoot);
            }
            else if (_agents.TryGetValue(env.Target, out var binding))
            {
                var coerced = OrgValueTypes.CoerceEnvelope(env, _messages);
                RegisterEnvelopeFiles(coerced);
                using var targetPermit = await InternalDelivery.AcquireTargetPermitOrDeferAsync(
                    coerced.Target, isInternal, _isRetryDelivery.Value, ct).ConfigureAwait(false);
                using var threadWaiter = ingressRoot ? EnterAgentThreadWait(binding.Agent, coerced) : null;
                await DispatchToAgentAsync(coerced.CorrelationId, coerced.EnvelopeId, coerced.Sender, binding, coerced.MsgType, coerced.Payload, ct, threadWaiter, descendants, targetPermit);
                ReportOutcome(coerced.EnvelopeId, InboxOutcome.AgentCompleted);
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
                lock (_externalOutputs)
                {
                    if (_externalOutputs.Count >= MaxInMemoryLogEntries)
                        _externalOutputs.RemoveRange(0, _externalOutputs.Count - MaxInMemoryLogEntries + 1);
                    _externalOutputs.Add(extOut);
                }
                try { OnExternalOutput?.Invoke(extOut); } catch { /* observer exceptions never disrupt runtime */ }

                EmitNodeStatus(coerced.CorrelationId, "External", "success", coerced.MsgType);
                RecordFlight(coerced.CorrelationId, coerced.Sender, "EXTERNAL_OUT", $"{coerced.MsgType}({FormatMap(coerced.Payload)})");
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
            Interlocked.Increment(ref _deliveryWaiters);
            OrgTelemetry.DeliveryWaiters.Add(1,
                new KeyValuePair<string, object?>("org.name", _spec.Name),
                new KeyValuePair<string, object?>("target.kind", "actor"));
            long waitStart = Stopwatch.GetTimestamp();
            try
            {
                try
                {
                    using (ingressRoot ? IngressAdmission.EnterKeyWait(lockKey, keyGate.IsBusy) : null)
                        keyPermit = await InternalDelivery.AcquireKeyLockAsync(lockKey, isInternal, _isRetryDelivery.Value, ct).ConfigureAwait(false);
                    distLock = await ActorStore.OpenTurnAsync(actor.Name, key, ct).ConfigureAwait(false);
                }
                finally
                {
                    OrgTelemetry.DeliveryReceiverWait.Record(Stopwatch.GetElapsedTime(waitStart).TotalSeconds,
                        new KeyValuePair<string, object?>("org.name", _spec.Name),
                        new KeyValuePair<string, object?>("target.kind", "actor"));
                    OrgTelemetry.DeliveryWaiters.Add(-1,
                        new KeyValuePair<string, object?>("org.name", _spec.Name),
                        new KeyValuePair<string, object?>("target.kind", "actor"));
                    Interlocked.Decrement(ref _deliveryWaiters);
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

                    object? effectResult = need.Effect switch
                    {
                        EvalJudgeEffect je => await ExecuteJudgeEffectAsync(corrId, activeActor.Name, je, activeJudges, ct),
                        InvokePreCommitToolEffect te => await ExecutePreCommitToolAsync(corrId, activeActor.Name, activeActor.KeyBy is not null ? key : null, te, ct),
                        InvokeExternFnEffect ee => await ExecuteExternFnAsync(corrId, activeActor.Name, ee, ct),
                        _ => throw new NotSupportedException($"Unknown pre-commit effect: {need.Effect}")
                    };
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
                        if (OnSignal is not null)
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
            object? effectResult = need.Effect switch
            {
                EvalJudgeEffect je => await ExecuteJudgeEffectAsync(corrId, actor.Name, je, activeJudges, ct),
                InvokePreCommitToolEffect te => await ExecutePreCommitToolAsync(corrId, actor.Name, null, te, ct),
                InvokeExternFnEffect ee => await ExecuteExternFnAsync(corrId, actor.Name, ee, ct),
                _ => throw new NotSupportedException($"Unknown pre-commit effect: {need.Effect}")
            };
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
    /// Evaluates a System-1 <c>judge</c> pre-commit effect using this engine's configured decision tiers and model drivers.
    /// Used by external actor hosts (such as the Microsoft Orleans appliance host) so judge execution, telemetry,
    /// budget accounting, and flight logging match the in-process fabric engine.
    /// </summary>
    public Task<object?> EvaluateJudgeAsync(
        string correlationId,
        string actorName,
        EvalJudgeEffect effect,
        CancellationToken ct = default)
        => ExecuteJudgeEffectAsync(correlationId, actorName, effect, _judges, ct);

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
        var judgeDriver = FindJudgeDriver(judgeTier);
        var judgeProvider = judgeDriver.Name;
        activity?.SetTag("org.provider", judgeProvider);
        activity?.SetTag("org.model", judgeTier.Deployment);
        EmitNodeStatus(corrId, jdecl.Name, "active", $"evaluating {judgeProvider}...");
        var jRes = await judgeDriver.EvaluateJudgeAsync(jdecl, je.Evidence, ct);
        var judgeCostUsd = ComputeModelCostUsd(jdecl.DecisionTier, jRes.InputTokens, jRes.OutputTokens, isJudge: true);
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

        var budAuth = Budgets.TryAuthorizeStep(corrId);
        if (!budAuth.Allowed)
        {
            RecordFlight(corrId, $"Budget:{budAuth.Snapshot.BreachedBudgetName}", "BUDGET_EXCEEDED",
                budAuth.Snapshot.BreachReason ?? "budget exceeded");
            if (string.Equals(budAuth.Snapshot.OnExceededAction, "escalate", StringComparison.OrdinalIgnoreCase) && budAuth.Snapshot.EscalateRole is not null)
                lock (_escalations) _escalations.Add($"{budAuth.Snapshot.EscalateRole}:{corrId}:BudgetExceeded");
            throw new OrgSecurityViolationException($"Budget '{budAuth.Snapshot.BreachedBudgetName}' exceeded before tool call '{te.ToolName}.{te.OpName}': {budAuth.Snapshot.BreachReason}");
        }

        EmitPacket(corrId, actorName, te.ToolName, te.OpName, "tool");
        EmitNodeStatus(corrId, te.ToolName, "active", te.OpName);
        var sw = Stopwatch.StartNew();
        var ctx = new OrgCallContext(corrId, actorName, CallerKey: callerKey);
        var res = await tool.InvokeAsync(te.OpName, ctx, te.NamedArgs, ct);
        sw.Stop();
        Budgets.RecordToolCall(corrId, te.ToolName);
        if (_spec.Tools.FirstOrDefault(t => t.Name == te.ToolName)?.OpDecls.FirstOrDefault(o => o.Name == te.OpName) is { } opDecl
            && OrgFile.ContainsFileType(opDecl.ReturnType))
            RegisterReturnedFiles(corrId, opDecl.ReturnType, res);

        var isFail = res?.ToString()?.StartsWith("Failed", StringComparison.OrdinalIgnoreCase) == true;
        EmitPacket(corrId, te.ToolName, actorName, isFail ? "Failed" : "OK", "tool");
        EmitNodeStatus(corrId, te.ToolName, isFail ? "error" : "success", isFail ? "Failed" : $"{te.OpName} ({sw.ElapsedMilliseconds}ms)");
        RecordFlight(corrId, $"Tool:{te.ToolName}.{te.OpName}", "ACTOR_TOOL_CALL",
            $"caller={actorName} => {res}", sw.ElapsedMilliseconds, costUsd: ComputeToolCostUsd(te.ToolName));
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
            RegisterReturnedFiles(corrId, ee.ExternDecl.ReturnType, res);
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
                    var leased = await TryLeaseBatchAsync(actor, key, batch, ct).ConfigureAwait(false);
                    if (leased is null)
                    {
                        if (_deliveryTally.Value is { } skipped) skipped.Skipped = true;
                        return false;
                    }
                    await using var lease = leased.Value.Lease;
                    var freshBatch = leased.Value.Batch;
                    int cursor = freshBatch.DeliveredThrough;
                    var outerBatchEmits = _batchAgentEmits.Value;
                    try
                    {
                        // Never wait on another batch while holding a lease, turn lock or worker slot.
                        // The deferred path retries with the original root ID and checks the head again.
                        if (leased.Value.Deferred) throw new DeliveryDeferredException("earlier_tool_batch");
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
                            fenced = await ActorStore.TryCheckpointBatchAsync(
                                actor.Name, key, freshBatch.BatchId, OutboxLeaseOwner, cursor, lease.Token).ConfigureAwait(false);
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
                                await ActorStore.TryCheckpointBatchAsync(
                                    actor.Name, key, freshBatch.BatchId, OutboxLeaseOwner, cursor, lease.Token).ConfigureAwait(false);
                            }
                            catch { }
                        }
                        var permanent = ex is UnknownEmitTargetException;
                        var updated = await ActorStore.RecordClaimedBatchFailureAsync(
                            actor.Name, key, freshBatch.BatchId, OutboxLeaseOwner, ex.Message, OutboxMaxAttempts, permanent, CancellationToken.None).ConfigureAwait(false);
                        if (updated?.Dead == true)
                        {
                            RecordFlight(freshBatch.CorrelationId, $"{actor.Name}[{key}]", "OUTBOX_BATCH_DEAD",
                                $"batch={freshBatch.BatchId} attempts={updated.Attempts} error={updated.LastError}");
                            OrgTelemetry.DeliveryBatchDeadLettered.Add(1,
                                new KeyValuePair<string, object?>("org.name", _spec.Name),
                                new KeyValuePair<string, object?>("org.actor", actor.Name),
                                new KeyValuePair<string, object?>("org.permanent", permanent));
                            WriteError($"[autoorg.outbox] batch '{freshBatch.BatchId}' for {actor.Name}[{key}] dead-lettered after {updated.Attempts} attempts: {FormatExceptionSummary(ex)}");
                            if (cursor < freshBatch.Effects.Count
                                && freshBatch.Effects[cursor].Effect is EmitMessageOutbox failedEmit
                                && _agents.TryGetValue(failedEmit.Target, out var failedBinding)
                                && !string.IsNullOrWhiteSpace(failedBinding.Agent.EscalatesToRole))
                            {
                                var failedAgent = failedBinding.Agent;
                                var reasonTag = $"ModelError:{ex.GetType().Name}";
                                lock (_escalations) _escalations.Add($"{failedAgent.EscalatesToRole}:{freshBatch.CorrelationId}:{reasonTag}");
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

    /// <summary>
    /// Takes exclusive delivery of a persisted batch: skips it when this engine is already flushing it or another
    /// deliverer holds a live lease, and re-reads the store after claiming so a batch acknowledged since it was
    /// loaded is never flushed again and any persisted <c>delivered_through</c> cursor is observed.
    /// </summary>
    private async Task<(BatchDeliveryLease Lease, ActorDeliveryBatch Batch, bool Deferred)?> TryLeaseBatchAsync(ActorDecl actor, string key, ActorDeliveryBatch batch, CancellationToken ct)
    {
        var localId = $"{actor.Name}\n{key}\n{batch.BatchId}";
        if (!_deliveringBatches.TryAdd(localId, 0)) return null;
        bool claimed = false;
        try
        {
            claimed = await ActorStore.TryClaimBatchAsync(actor.Name, key, batch.BatchId, OutboxLeaseOwner, OutboxLeaseDuration, ct).ConfigureAwait(false);
            if (claimed)
            {
                // Batches append atomically with the turn. Once a leased batch is the persisted tool head,
                // later commits can only append behind it. Requeue retains the original position, so a dead
                // head also fences later writes until an operator requeues or explicitly discards it.
                var head = batch.ContainsToolCall()
                    ? await ActorStore.LoadToolBatchHeadAsync(actor.Name, key, actor, batch.BatchId, ct).ConfigureAwait(false)
                    : await ActorStore.LoadPendingBatchAsync(actor.Name, key, actor, batch.BatchId, ct).ConfigureAwait(false);
                if (head is { Dead: false })
                {
                    var deferred = head.BatchId != batch.BatchId;
                    var fresh = deferred ? batch : head;
                    return (new BatchDeliveryLease(this, actor.Name, key, fresh.BatchId, fresh.CorrelationId, localId, ct), fresh, deferred);
                }
                await ActorStore.ReleaseBatchClaimAsync(actor.Name, key, batch.BatchId, OutboxLeaseOwner, CancellationToken.None).ConfigureAwait(false);
            }
            _deliveringBatches.TryRemove(localId, out _);
            return null;
        }
        catch
        {
            if (claimed)
            {
                try { await ActorStore.ReleaseBatchClaimAsync(actor.Name, key, batch.BatchId, OutboxLeaseOwner, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
            _deliveringBatches.TryRemove(localId, out _);
            throw;
        }
    }

    private sealed class BatchDeliveryLease : IAsyncDisposable
    {
        private readonly OrgFabricEngine _engine;
        private readonly string _actorName, _key, _batchId, _correlationId, _localId;
        private readonly CancellationTokenSource _stopRenewal = new();
        private readonly CancellationTokenSource _delivery;
        private readonly Task _renewal;
        private readonly long _acquiredAt = Stopwatch.GetTimestamp();
        private bool _acknowledged;
        private volatile bool _lost;

        public BatchDeliveryLease(OrgFabricEngine engine, string actorName, string key, string batchId, string correlationId, string localId, CancellationToken ct)
        {
            _delivery = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _engine = engine;
            _actorName = actorName;
            _key = key;
            _batchId = batchId;
            _correlationId = correlationId;
            _localId = localId;
            _renewal = RenewAsync(_stopRenewal.Token);
        }

        public CancellationToken Token => _delivery.Token;
        public bool Lost => _lost;
        public async Task<bool> TryAcknowledgeAsync()
        {
            // Stop renewals before removing the claim so a racing renewal cannot recreate it.
            _stopRenewal.Cancel();
            await _renewal.ConfigureAwait(false);
            Token.ThrowIfCancellationRequested();
            _acknowledged = await _engine.ActorStore.TryAcknowledgeBatchAsync(
                _actorName, _key, _batchId, _engine.OutboxLeaseOwner, Token).ConfigureAwait(false);
            return _acknowledged;
        }

        private async Task RenewAsync(CancellationToken stop)
        {
            var period = TimeSpan.FromTicks(Math.Max(TimeSpan.FromMilliseconds(100).Ticks, _engine.OutboxLeaseDuration.Ticks / 3));
            try
            {
                while (true)
                {
                    await Task.Delay(period, _engine.TimeProvider, stop).ConfigureAwait(false);
                    bool held;
                    try
                    {
                        held = await _engine.ActorStore.TryClaimBatchAsync(
                            _actorName, _key, _batchId, _engine.OutboxLeaseOwner, _engine.OutboxLeaseDuration, stop).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                    catch { continue; }
                    if (!held)
                    {
                        _lost = true;
                        OrgTelemetry.OutboxRecovered.Add(1,
                            new KeyValuePair<string, object?>("org.name", _engine._spec.Name),
                            new KeyValuePair<string, object?>("reason", "lease_lost"));
                        _engine.RecordFlight(_correlationId, $"{_actorName}[{_key}]", "OUTBOX_LEASE_LOST",
                            $"batch {_batchId} lease was taken by another deliverer; stopping delivery");
                        _delivery.Cancel();
                        return;
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        public async ValueTask DisposeAsync()
        {
            _stopRenewal.Cancel();
            await _renewal.ConfigureAwait(false);
            _stopRenewal.Dispose();
            _delivery.Dispose();
            OrgTelemetry.DeliveryLeaseHold.Record(Stopwatch.GetElapsedTime(_acquiredAt).TotalSeconds,
                new KeyValuePair<string, object?>("org.name", _engine._spec.Name));
            try
            {
                if (!_acknowledged && !_lost)
                    await _engine.ActorStore.ReleaseBatchClaimAsync(_actorName, _key, _batchId, _engine.OutboxLeaseOwner, CancellationToken.None).ConfigureAwait(false);
            }
            catch { /* the lease expires on its own */ }
            finally
            {
                _engine._deliveringBatches.TryRemove(_localId, out _);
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
                    var toolBudget = Budgets.TryAuthorizeStep(corrId);
                    if (!toolBudget.Allowed)
                    {
                        RecordFlight(corrId, $"Budget:{toolBudget.Snapshot.BreachedBudgetName}", "BUDGET_EXCEEDED", toolBudget.Snapshot.BreachReason ?? "budget exceeded");
                        if (string.Equals(toolBudget.Snapshot.OnExceededAction, "escalate", StringComparison.OrdinalIgnoreCase) && toolBudget.Snapshot.EscalateRole is string br)
                            lock (_escalations) _escalations.Add($"{br}:{corrId}:BudgetExceeded");
                        break;
                    }
                    using (var outboxActivity = OrgTelemetry.Source.StartActivity("org.outbox"))
                    {
                        outboxActivity?.SetTag("org.name", _spec.Name);
                        outboxActivity?.SetTag("org.law_sha256", batch.LawSha256);
                        outboxActivity?.SetTag("org.correlation_id", corrId);
                        outboxActivity?.SetTag("org.actor", actor.Name);
                        outboxActivity?.SetTag("org.outbox.kind", "irreversible_tool");
                        outboxActivity?.SetTag("org.tool", $"{irr.ToolName}.{irr.OpName}");
                        outboxActivity?.SetTag("org.idempotency_key", irr.IdempotencyKey);
                        if (!_tools.TryGetValue(irr.ToolName, out var tool))
                            throw new InvalidOperationException($"Missing Plane 3 tool adapter for '{irr.ToolName}'.");
                        EmitPacket(corrId, actor.Name, irr.ToolName, $"{irr.OpName} [outbox]", "tool");
                        EmitNodeStatus(corrId, irr.ToolName, "active", $"{irr.OpName} (idempotent)");
                        var sw = Stopwatch.StartNew();
                        var ctx = new OrgCallContext(corrId, actor.Name, IdempotencyKey: irr.IdempotencyKey, CallerKey: actor.KeyBy is not null ? key : null);
                        var res = await tool.InvokeAsync(irr.OpName, ctx, OrgValueTypes.CoerceToolArgs(_spec, irr.ToolName, irr.OpName, irr.NamedArgs), ct);
                        var afterTool = Budgets.RecordToolCall(corrId, irr.ToolName);
                        outboxActivity?.SetTag("org.budget.usd", afterTool.Snapshot.TotalUsd);
                        outboxActivity?.SetTag("org.budget.breached", afterTool.Snapshot.Breached);
                        sw.Stop();
                        EmitPacket(corrId, irr.ToolName, actor.Name, "OK", "tool");
                        EmitNodeStatus(corrId, irr.ToolName, "success", $"{irr.OpName} ({sw.ElapsedMilliseconds}ms)");
                        RecordFlight(corrId, $"Tool:{irr.ToolName}.{irr.OpName}", "OUTBOX_IRREVERSIBLE_CALL",
                            $"idem={irr.IdempotencyKey} => {res}", sw.ElapsedMilliseconds, costUsd: ComputeToolCostUsd(irr.ToolName));
                    }
                    break;

                case AppendMemoryOutbox am:
                    EmitPacket(corrId, actor.Name, am.MemoryName, "append", "memory");
                    Memory.AppendDirect(actor.Name, batch.MemoryGroups, am.MemoryName, am.Entry);
                    BroadcastMemorySnapshot(am.MemoryName, corrId);
                    EmitNodeStatus(corrId, am.MemoryName, "success", $"appended ({Memory.PeekCanonical(am.MemoryName).Count})");
                    RecordFlight(corrId, $"Memory:{am.MemoryName}", "MEMORY_APPEND", am.Entry);
                    break;

                case CurateMemoryOutbox cm:
                    EmitPacket(corrId, actor.Name, cm.MemoryName, "curate", "memory");
                    var promoted = Memory.CurateDirect(actor.Name, batch.MemoryGroups, cm.MemoryName, cm.Entry);
                    BroadcastMemorySnapshot(cm.MemoryName, corrId);
                    EmitNodeStatus(corrId, cm.MemoryName, "success", $"curated ({promoted})");
                    RecordFlight(corrId, $"Memory:{cm.MemoryName}", "MEMORY_CURATED", $"promoted={promoted} entry={cm.Entry}");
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
                    EmitPacket(corrId, actor.Name, em.Target, em.MsgType, "message");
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
                    using (var taskActivity = OrgTelemetry.Source.StartActivity("org.role_task"))
                    {
                        taskActivity?.SetTag("org.name", _spec.Name);
                        taskActivity?.SetTag("org.correlation_id", corrId);
                        taskActivity?.SetTag("org.actor", actor.Name);
                        taskActivity?.SetTag("org.role", rt.RoleName);
                        taskActivity?.SetTag("org.task", rt.TaskName);
                        taskActivity?.SetTag("org.bound_hash", rt.BoundHash);
                        EmitPacket(corrId, actor.Name, rt.RoleName, $"{rt.TaskName} ({rt.BoundHash})", "governance");
                        EmitNodeStatus(corrId, rt.RoleName, "waiting_role", $"Assigned {rt.TaskName}");
                        EmitNodeStatus(corrId, actor.Name, "waiting_role", $"Paused on {rt.RoleName}");
                        RecordFlight(corrId, $"RoleTask:{rt.RoleName}", "ROLE_TASK_REQUESTED", $"actor={actor.Name}[{key}] task={rt.TaskName} hash={rt.BoundHash}");

                        var taskDecl = _spec.RoleTaskDecls.FirstOrDefault(t => t.Name == rt.TaskName);
                        var schema = taskDecl is null ? null : RoleTaskCodec.BuildSchema(_spec, taskDecl);
                        var response = await _roleTaskHandler.AssignRoleTaskAsync(
                            new RoleTaskRequest(corrId, actor.Name, rt.RoleName, rt.TaskName, rt.BoundHash, rt.ContextArgs, schema, key, actor.KeyBy?.Name, delivery.EffectId, ActorStateSnapshot: batch.ApprovalFields,
                                RootEnvelopeId: delivery.Envelope?.RootEnvelopeId ?? _inboxRoot.Value), ct);
                        taskActivity?.SetTag("org.parked", response.Parked);
                        taskActivity?.SetTag("org.timed_out", response.TimedOut);
                        taskActivity?.SetTag("org.principal", response.PrincipalId);

                        if (response.Parked)
                        {
                            RecordFlight(corrId, $"RoleTask:{rt.RoleName}", "ROLE_TASK_PARKED",
                                $"actor={actor.Name}[{key}] task={rt.TaskName} hash={rt.BoundHash}");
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

    private static string? ThreadKeyFor(AgentDecl agent, IReadOnlyDictionary<string, object?> payload, string corrId)
        => !string.IsNullOrWhiteSpace(agent.ThreadByField)
            ? (payload.TryGetValue(agent.ThreadByField, out var tv) && tv is not null && !string.IsNullOrWhiteSpace(tv.ToString())
                ? tv.ToString()!
                : corrId)
            : null;

    private static ActorInstanceState StateForVersion(ActorPersistedEntry? entry, ActorDecl actor, string version)
    {
        var state = entry?.State ?? ActorInstanceState.CreateInitial(actor);
        if (state.ActorVersion is { } stored && stored != version)
            throw new InvalidOperationException($"Cannot run {actor.Name} at version {version}: persisted version is {stored}.");
        state.ActorVersion = version;
        return state;
    }

    private static async Task<HashSet<string>> LoadAgentProcessedIdsAsync(IThreadTurn turn, string ns, CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var saved = await turn.LoadAsync(ns, ct).ConfigureAwait(false);
        if (saved is { ValueKind: JsonValueKind.Array } arr)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("envelope_id", out var id) && id.ValueKind == JsonValueKind.String)
                    set.Add(id.GetString()!);
                else if (item.ValueKind == JsonValueKind.String)
                    set.Add(item.GetString()!);
            }
        }
        return set;
    }

    private static JsonElement SerializeAgentProcessedIds(HashSet<string> ids)
    {
        var arr = ids.Order(StringComparer.Ordinal).Select(id => new Dictionary<string, string>(StringComparer.Ordinal) { ["envelope_id"] = id }).ToArray();
        return JsonSerializer.SerializeToElement(arr);
    }

    /// <summary>
    /// Reserves a public ingress root's place in a threaded agent's thread-lock queue before any budget or model work,
    /// so a saturated thread is shed with `429` without side effects. Released once the thread lock is held.
    /// </summary>
    private IDisposable? EnterAgentThreadWait(AgentDecl agent, OrgEnvelope env)
    {
        if (!agent.Receives.Contains(env.MsgType) || ThreadKeyFor(agent, env.Payload, env.CorrelationId) is not { } threadKey)
            return null;
        var lockKey = $"{agent.Name}::{threadKey}";
        var sem = _threadLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
        return IngressAdmission.EnterKeyWait(lockKey, sem.CurrentCount == 0);
    }

    private async Task DispatchToAgentAsync(
        string corrId,
        string inboundEnvelopeId,
        string sender,
        AgentBinding binding,
        string msgType,
        IReadOnlyDictionary<string, object?> payload,
        CancellationToken ct,
        IDisposable? ingressThreadWaiter = null,
        List<(ActorDecl Actor, string Key, ActorDeliveryBatch Batch)>? descendants = null,
        IDisposable? targetPermit = null)
    {
        var agent = binding.Agent;
        if (!agent.Receives.Contains(msgType))
            throw new OrgSecurityViolationException(
                $"OrgFabric Routing ACL Deny: Agent '{agent.Name}' does not accept message '{msgType}'.");

        if (MaxAgentStepsPerCorrelation is int maxSteps
            && GetCorrelationAgentSteps(corrId) >= maxSteps)
        {
            RecordAgentStepCapEscalation(corrId, agent, maxSteps);
            return;
        }

        var agentBudget = Budgets.TryAuthorizeStep(corrId, ProjectedAgentStepTokens, ProjectedAgentStepCostUsd);
        if (!agentBudget.Allowed)
        {
            EmitNodeStatus(corrId, agent.Name, "blocked", "budget-exceeded");
            RecordFlight(corrId, $"Budget:{agentBudget.Snapshot.BreachedBudgetName}", "BUDGET_EXCEEDED", agentBudget.Snapshot.BreachReason ?? "budget exceeded");
            if (string.Equals(agentBudget.Snapshot.OnExceededAction, "escalate", StringComparison.OrdinalIgnoreCase) && agentBudget.Snapshot.EscalateRole is string escRole)
                lock (_escalations) _escalations.Add($"{escRole}:{corrId}:BudgetExceeded");
            ReportOutcome(inboundEnvelopeId, InboxOutcome.BudgetExceeded);
            return;
        }

        // Cross-pod atomic reservation when a distributed budget ledger is attached (`specs/tla/DistributedBudget.tla`)
        string? distReservationId = null;
        bool usageRecorded = false;
        double costBeforeUsd = Budgets.GetSnapshot(corrId).TotalUsd;
        if (DistributedBudgetLedger is not null)
        {
            var costCapBudget = _spec.Budgets.FirstOrDefault(b => b.MaxUsdPerCorrelation is > 0);
            if (costCapBudget is { MaxUsdPerCorrelation: { } maxUsd })
            {
                long maxCents = Math.Max(1, (long)Math.Round(maxUsd * 100.0));
                long reserveCents = Math.Clamp(DistributedBudgetReserveCents, 1, maxCents);
                var res = await DistributedBudgetLedger.TryReserveAsync(corrId, reserveCents, maxCents, DistributedBudgetLeaseDuration, ct).ConfigureAwait(false);
                if (!res.Allowed)
                {
                    EmitNodeStatus(corrId, agent.Name, "blocked", "budget-exceeded");
                    RecordFlight(corrId, $"Budget:{costCapBudget.Name}", "BUDGET_EXCEEDED", res.Reason ?? "distributed budget ceiling exceeded");
                    if (string.Equals(costCapBudget.OnExceededAction, "escalate", StringComparison.OrdinalIgnoreCase) && costCapBudget.EscalateRole is string escRole)
                        lock (_escalations) _escalations.Add($"{escRole}:{corrId}:BudgetExceeded");
                    ReportOutcome(inboundEnvelopeId, InboxOutcome.BudgetExceeded);
                    return;
                }
                distReservationId = res.ReservationId;
            }
        }

        if (!_config.TryResolveModelTier(agent.ModelTier, out var tierBinding))
            throw new InvalidOperationException($"Missing ModelTier binding for '{agent.ModelTier}'.");
        var deployment = tierBinding.Deployment;

        bool emittedValidMessage = false;
        int toolCallsUsed = 0;
        bool budgetBreachRecorded = false;
        string? capEscalationReason = null;
        var turnEmits = new List<(OrgEnvelope Envelope, int ParentDepth)>();
        string? threadKey = ThreadKeyFor(agent, payload, corrId);
        IAgentSandbox? boundSandbox = null;
        string? activeSandboxOwner = null;
        string? activeSandboxKey = null;
        IAsyncDisposable? explicitWorkspaceLock = null;
        IDisposable? ownedSandboxLockScope = null;
        ActiveCallerSandbox? activeCallerSandbox = null;

        var aiTools = BuildAgentCapabilityTools(
            corrId, inboundEnvelopeId, binding, payload,
            () => emittedValidMessage = true,
            () => toolCallsUsed++,
            reason => capEscalationReason ??= reason,
            () => budgetBreachRecorded = true,
            onEmit: env => turnEmits.Add((env, _currentHopDepth.Value)),
            threadKey: threadKey,
            getActiveCallerSandbox: () => activeCallerSandbox);

        var memoryContextLines = new List<string>();
        foreach (var mgb in agent.MemoryGroups)
        {
            var grp = _spec.MemoryGroups.First(g => g.Name == mgb.GroupName);
            foreach (var storeName in grp.Grants.Keys)
            {
                try
                {
                    var items = Memory.ReadCanonical(agent.Name, [mgb], storeName);
                    if (items.Count > 0)
                    {
                        EmitPacket(corrId, storeName, agent.Name, $"read ({items.Count})", "memory");
                        memoryContextLines.Add($"[Memory:{storeName}]\n- " + string.Join("\n- ", items));
                    }
                }
                catch (OrgSecurityViolationException) { /* read not granted */ }
            }
        }

        var privateContextLines = new List<string>();
        foreach (var pm in agent.PrivateMemoryDecls)
        {
            var pitems = Memory.ReadPrivate(agent.Name, agent.Name, pm.Name);
            if (pitems.Count > 0)
                privateContextLines.Add($"[PrivateMemory:{pm.Name}]\n- " + string.Join("\n- ", pitems));
        }

        var skillSections = new List<string>();
        foreach (var skName in agent.SkillNames)
        {
            string? skBody = null;
            if (_config.SkillBindings is not null && _config.SkillBindings.TryGetValue(skName, out var skOverride))
            {
                var p = Path.IsPathRooted(skOverride.SourcePath)
                    ? skOverride.SourcePath
                    : Path.GetFullPath(Path.Combine(_config.BaseDirectory ?? Directory.GetCurrentDirectory(), skOverride.SourcePath));
                if (File.Exists(p)) skBody = File.ReadAllText(p);
            }
            if (skBody is null)
            {
                var skDecl = _spec.SkillDecls.FirstOrDefault(s => s.Name == skName);
                skBody = skDecl?.ResolvedContent;
            }
            if (!string.IsNullOrWhiteSpace(skBody))
                skillSections.Add($"### SKILL: {skName}\n{skBody.Trim()}");
        }

        string instructions =
            $"{agent.Directive}\n\n" +
            (skillSections.Count > 0 ? "ATTACHED AGENT SKILLS (follow these procedures carefully):\n" + string.Join("\n\n", skillSections) + "\n\n" : "") +
            "HARNESS RULES:\n" +
            $"- You are organizational agent '{agent.Name}'. Correlation ID: '{corrId}'.\n" +
            $"- You have a hard turn/tool call budget of {agent.MaxTurns}.\n" +
            "- When your work is ready, you MUST call one of your `emit_*` tools to pass a typed message to the next actor/agent.\n" +
            (privateContextLines.Count > 0 ? "\nYOUR PRIVATE MEMORY (invisible to all other agents):\n" + string.Join("\n\n", privateContextLines) : "") +
            (memoryContextLines.Count > 0 ? "\nSHARED ORGANIZATIONAL MEMORY:\n" + string.Join("\n\n", memoryContextLines) : "");

        var maxTotalTokens = agent.MaxTokens ?? 250_000;
        var compactionPolicy = _config.ResolveCompaction(agent.Name);
        PreparedModelAgent? prepared = null;

        IChatClient WrapWithCompaction(IChatClient client)
        {
            if (compactionPolicy is null || string.Equals(compactionPolicy.Strategy, "none", StringComparison.OrdinalIgnoreCase))
                return client;

            IChatClient? summarizerClient = null;
            if (!string.IsNullOrWhiteSpace(compactionPolicy.SummarizerTier)
                && _config.TryResolveModelTier(compactionPolicy.SummarizerTier, out var sumTier))
            {
                summarizerClient = TryCreateChatClient(sumTier);
            }

            return new CompactingChatClient(
                client,
                agent.Name,
                compactionPolicy,
                summarizerClient,
                ThreadCompactor,
                detail => RecordFlight(corrId, $"Compactor:{agent.Name}", "THREAD_COMPACTED", detail));
        }

        var driver = _externalAgents.ContainsKey(agent.Name) ? null : FindDriver(EffectiveProvider(tierBinding.Provider));
        string userPrompt = $"Inbound Message `{msgType}` from `{sender}`:\n{JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true })}";

        // Conversation Thread Management:
        //   - No `agent Name[field]` -> fresh isolated conversation every activation
        //   - `agent Name[field]`  -> loads & resumes persisted MAF `AgentSession` keyed by `(agent.Name, payload[field])`!
        string threadNote = "fresh";
        if (!string.IsNullOrEmpty(inboundEnvelopeId) && !_agentEnvelopeLru.TryRecordFirstSeen($"{agent.Name}\0{inboundEnvelopeId}"))
            OrgTelemetry.AgentReruns.Add(1,
                new KeyValuePair<string, object?>("org.name", _spec.Name),
                new KeyValuePair<string, object?>("org.agent", agent.Name));
        using var agentActivity = OrgTelemetry.Source.StartActivity("org.agent");
        agentActivity?.SetTag("org.name", _spec.Name);
        agentActivity?.SetTag("org.law_sha256", _bundle.LawSha256);
        agentActivity?.SetTag("org.correlation_id", corrId);
        agentActivity?.SetTag("org.agent", agent.Name);
        agentActivity?.SetTag("org.model", deployment);
        agentActivity?.SetTag("org.provider", tierBinding.Provider);
        agentActivity?.SetTag("org.msg_type", msgType);
        EmitNodeStatus(corrId, agent.Name, "active",
            threadKey is not null ? $"Thinking ({deployment} · thread={threadKey})..." : $"Thinking ({deployment})...");

        var sw = Stopwatch.StartNew();
        int inTokens = 0, outTokens = 0;
        int recordedInTokens = 0, recordedOutTokens = 0;
        string? harnessCeilReason = null;
        Exception? modelError = null;
        AIAgent? mafAgent = null;
        OrgHarnessEnforcingChatClient? harnessClient = null;
        SemaphoreSlim? threadLock = null;
        IThreadTurn? distThreadLock = null;

        void RecordIncrementalUsage(int inDelta, int outDelta)
        {
            if (DistributedBudgetLedger is not null) return;
            if (inDelta <= 0 && outDelta <= 0) return;
            Interlocked.Add(ref recordedInTokens, inDelta);
            Interlocked.Add(ref recordedOutTokens, outDelta);
            Budgets.RecordModelUsage(corrId, agent.ModelTier, inDelta, outDelta);
        }

        IChatClient WrapWithHarness(IChatClient inner)
        {
            harnessClient = new OrgHarnessEnforcingChatClient(
                inner,
                agent.Name,
                agent.MaxTurns,
                maxTotalTokens,
                RecordIncrementalUsage,
                onRateLimitRetry: (status, delay, attempt) =>
                    RecordFlight(corrId, $"Agent:{agent.Name}({deployment})", "MODEL_RATE_LIMIT_RETRY",
                        $"HTTP {status} — retrying in {delay.TotalSeconds:F1}s (attempt {attempt}/3)"));
            return WrapWithCompaction(harnessClient);
        }

        (int InTokens, int OutTokens) ReadObservedUsage()
        {
            var snap = prepared?.ReadBudget() ?? default;
            long inTok = snap.InputTokens > 0 ? snap.InputTokens : (harnessClient?.InputTokens ?? 0);
            long outTok = snap.OutputTokens > 0 ? snap.OutputTokens : (harnessClient?.OutputTokens ?? 0);
            return ((int)inTok, (int)outTok);
        }

        var processedNs = $"__agent_processed__:{agent.Name}";
        var processedKey = threadKey ?? inboundEnvelopeId;
        bool completedRun = false;
        bool persistedProcessed = false;

        try
        {
            if (threadKey is not null)
            {
                var sem = _threadLocks.GetOrAdd($"{agent.Name}::{threadKey}", _ => new SemaphoreSlim(1, 1));
                Interlocked.Increment(ref _deliveryWaiters);
                OrgTelemetry.DeliveryWaiters.Add(1,
                    new KeyValuePair<string, object?>("org.name", _spec.Name),
                    new KeyValuePair<string, object?>("target.kind", "agent"));
                long waitStart = Stopwatch.GetTimestamp();
                try
                {
                    await sem.WaitAsync(ct);
                    ingressThreadWaiter?.Dispose();
                    threadLock = sem;
                    distThreadLock = await Threads.OpenTurnAsync(agent.Name, threadKey, ct).ConfigureAwait(false);
                }
                finally
                {
                    OrgTelemetry.DeliveryReceiverWait.Record(Stopwatch.GetElapsedTime(waitStart).TotalSeconds,
                        new KeyValuePair<string, object?>("org.name", _spec.Name),
                        new KeyValuePair<string, object?>("target.kind", "agent"));
                    OrgTelemetry.DeliveryWaiters.Add(-1,
                        new KeyValuePair<string, object?>("org.name", _spec.Name),
                        new KeyValuePair<string, object?>("target.kind", "agent"));
                    Interlocked.Decrement(ref _deliveryWaiters);
                }
            }
            else
            {
                var sem = _threadLocks.GetOrAdd($"{processedNs}::{processedKey}", _ => new SemaphoreSlim(1, 1));
                await sem.WaitAsync(ct);
                threadLock = sem;
                distThreadLock = await Threads.OpenTurnAsync(processedNs, processedKey, ct).ConfigureAwait(false);
            }

            // Durable per-agent/thread processed-id check BEFORE acquiring sandbox or preparing model.
            var priorProcessed = await LoadAgentProcessedIdsAsync(distThreadLock, processedNs, ct).ConfigureAwait(false);
            if (priorProcessed.Contains(inboundEnvelopeId))
            {
                RecordFlight(corrId, $"Agent:{agent.Name}", "AGENT_DUPLICATE_IGNORED", $"env={inboundEnvelopeId} thread={threadKey ?? "stateless"}");
                ReportOutcome(inboundEnvelopeId, InboxOutcome.DuplicateIgnored);
                return;
            }

            // Portable Agent Sandbox acquisition (serialized under per-thread/envelope lock and skipped on duplicates)
            string? sandboxWorkingDir = null;
            bool isRemoteSandbox = false;
            if (Sandboxes is not null && _config.ResolveSandboxProfile(agent.Name) is { } sandboxProfile)
            {
                var agentSbxBinding = _config.ResolveAgentSandboxBinding(agent.Name);
                var hasExplicitWorkspace = !string.IsNullOrWhiteSpace(agentSbxBinding?.SandboxWorkspace);
                var sbxOwner = hasExplicitWorkspace ? agentSbxBinding!.SandboxWorkspace!.Trim() : agent.Name;
                // When sharing a named sandbox_workspace, key by threadKey ?? corrId so actors and sibling agents resolve the same lease;
                // otherwise keep per-envelope isolation for stateless agents so concurrent envelopes in one correlation never race.
                var sbxKey = threadKey ?? (hasExplicitWorkspace ? corrId : (!string.IsNullOrEmpty(inboundEnvelopeId) ? inboundEnvelopeId : corrId));
                bool holdsMatchingDistLock = !hasExplicitWorkspace
                    || (threadKey is not null && string.Equals(sbxOwner, agent.Name, StringComparison.Ordinal));
                if (!holdsMatchingDistLock)
                    explicitWorkspaceLock = await Sandboxes.AcquireDistributedLockAsync(sbxOwner, sbxKey, ct).ConfigureAwait(false);
                ownedSandboxLockScope = Sandboxes.MarkOwnershipLockHeld(sbxOwner, sbxKey);
                activeSandboxOwner = sbxOwner;
                activeSandboxKey = sbxKey;
                Sandboxes.BeginTurn(sbxOwner, sbxKey);
                var acq = await Sandboxes.AcquireAsync(sbxOwner, sbxKey, sandboxProfile, ct).ConfigureAwait(false);
                boundSandbox = acq.Sandbox;
                activeCallerSandbox = new ActiveCallerSandbox(boundSandbox, sbxOwner, sbxKey, sandboxProfile);
                isRemoteSandbox = !string.Equals(boundSandbox.Backend, "local_dir", StringComparison.OrdinalIgnoreCase);
                sandboxWorkingDir = isRemoteSandbox ? null : boundSandbox.Workdir;
                var sbxTools = SandboxAiTools.Build(
                    boundSandbox,
                    Files,
                    FileScope,
                    onAudit: (kind, detail) => RecordFlight(corrId, $"Sandbox:{agent.Name}", kind, detail),
                    onFileCreated: f => RegisterCorrelationFiles(corrId, [f]),
                    profile: sandboxProfile);
                foreach (var st in sbxTools) aiTools.Add(st);
                instructions += $"\n\nPORTABLE SANDBOX WORKSPACE:\n- Profile: {sandboxProfile.Name} (backend={boundSandbox.Backend}, id={boundSandbox.SandboxId}, workdir={boundSandbox.Workdir})\n- Use your `sandbox_*` tools to read, write, edit, list files, and run commands inside your persistent workspace.";
            }

            try
            {
                if (_externalAgents.TryGetValue(agent.Name, out var customFactory))
                {
                    var customChat = TryCreateChatClient(tierBinding);
                    IChatClient? guardedClient = customChat is not null ? WrapWithHarness(customChat) : null;
                    var shell = new AgentCapabilityShell(
                        agent.Name, corrId, agent.MaxTurns, agent.EscalatesToRole, instructions,
                        aiTools, guardedClient);
                    mafAgent = customFactory(shell);
                }
                else
                {
                    prepared = await driver!.PrepareAgentAsync(new ModelAgentRequest
                    {
                        Agent = agent,
                        Tier = tierBinding,
                        Instructions = instructions,
                        Tools = aiTools,
                        MaxTurns = agent.MaxTurns,
                        MaxTotalTokens = maxTotalTokens,
                        Compaction = compactionPolicy,
                        Config = _config,
                        SandboxWorkingDirectory = sandboxWorkingDir,
                        IsRemoteSandbox = isRemoteSandbox,
                        CancellationToken = ct,
                        Wrap = WrapWithHarness
                    }).ConfigureAwait(false);
                    mafAgent = prepared.Agent;
                }
            }
            catch (Exception ex) when (ex is not OrgSecurityViolationException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                modelError = ex;
                agentActivity?.AddException(ex);
                agentActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                agentActivity?.SetTag("error.type", ex.GetType().FullName ?? ex.GetType().Name);
            }

            if (modelError is null && mafAgent is not null)
            {
                JsonElement? savedThread = threadKey is not null
                    ? await distThreadLock.LoadAsync(agent.Name, ct)
                    : null;

                AgentSession? session = null;
                try
                {
                    if (threadKey is not null)
                    {
                        if (savedThread is not null)
                        {
                            try
                            {
                                session = await mafAgent.DeserializeSessionAsync(
                                    AgentThreadJson.NormalizeMetadataPropertyOrder(savedThread.Value),
                                    cancellationToken: ct);
                                threadNote = $"resumed:{threadKey}";
                            }
                            catch
                            {
                                session = await mafAgent.CreateSessionAsync(ct);
                                threadNote = $"reset:{threadKey}";
                            }
                        }
                        else
                        {
                            session = await mafAgent.CreateSessionAsync(ct);
                            threadNote = $"new:{threadKey}";
                        }
                    }

                    var runCt = prepared?.RunToken ?? ct;
                    var userMessage = await BuildAgentUserMessageAsync(corrId, msgType, userPrompt, payload, runCt).ConfigureAwait(false);
                    var response = userMessage.Contents.Count == 1
                        ? (session is not null
                            ? await mafAgent.RunAsync(userPrompt, session, cancellationToken: runCt)
                            : await mafAgent.RunAsync(userPrompt, cancellationToken: runCt))
                        : (session is not null
                            ? await mafAgent.RunAsync(userMessage, session, cancellationToken: runCt)
                            : await mafAgent.RunAsync(userMessage, cancellationToken: runCt));

                    var harnessBudget = prepared?.ReadBudget() ?? default;
                    var observed = ReadObservedUsage();
                    inTokens = (int)(response.Usage?.InputTokenCount ?? observed.InTokens);
                    outTokens = (int)(response.Usage?.OutputTokenCount ?? observed.OutTokens);
                    if (harnessBudget.ExceededReason is string exceededAfterRun)
                        harnessCeilReason = exceededAfterRun;

                    completedRun = true;
                }
                catch (OrgHarnessBudgetExceededException hex)
                {
                    harnessCeilReason = hex.Reason;
                    (inTokens, outTokens) = ReadObservedUsage();
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && prepared?.ReadBudget().ExceededReason is string exceededCancel)
                {
                    harnessCeilReason = exceededCancel;
                    (inTokens, outTokens) = ReadObservedUsage();
                }
                catch (Exception ex) when (ex is not OrgSecurityViolationException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
                {
                    modelError = ex;
                    (inTokens, outTokens) = ReadObservedUsage();
                    agentActivity?.AddException(ex);
                    agentActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                    agentActivity?.SetTag("error.type", ex.GetType().FullName ?? ex.GetType().Name);
                }

                if (completedRun)
                {
                    // When filestore workspace archiving is enabled, checkpoint MUST succeed before marking the turn processed.
                    if (boundSandbox is not null && Sandboxes is not null
                        && string.Equals(Sandboxes.Binding.WorkspaceArchive, "filestore", StringComparison.OrdinalIgnoreCase))
                    {
                        await boundSandbox.SnapshotAsync(ct).ConfigureAwait(false);
                    }
                    if (turnEmits.Count == 0)
                    {
                        priorProcessed.Add(inboundEnvelopeId);
                        var processed = SerializeAgentProcessedIds(priorProcessed);
                        if (threadKey is not null && session is not null)
                        {
                            var serialized = await mafAgent.SerializeSessionAsync(session, cancellationToken: ct);
                            await distThreadLock.SaveWithProcessedAsync(agent.Name, serialized, processed, ct).ConfigureAwait(false);
                        }
                        else
                            await distThreadLock.SaveAsync(processedNs, processed, ct).ConfigureAwait(false);
                        persistedProcessed = true;
                    }
                    else if (threadKey is not null && session is not null)
                    {
                        // Save the updated thread session under the original lock so concurrent turns on the same
                        // thread_by key build on it in order; only the processed marker waits for downstream delivery.
                        var serialized = await mafAgent.SerializeSessionAsync(session, cancellationToken: ct);
                        await distThreadLock.SaveAsync(agent.Name, serialized, ct).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            if (activeSandboxOwner is not null && activeSandboxKey is not null && Sandboxes is not null)
                await Sandboxes.EndTurnAsync(activeSandboxOwner, activeSandboxKey, CancellationToken.None).ConfigureAwait(false);
            ownedSandboxLockScope?.Dispose();
            if (explicitWorkspaceLock is not null)
            {
                try { await explicitWorkspaceLock.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            if (mafAgent is IAsyncDisposable asyncDisposableAgent)
            {
                try { await asyncDisposableAgent.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            if (prepared?.Release is { } release)
            {
                try { await release().ConfigureAwait(false); } catch { }
            }
            if (distThreadLock is not null)
            {
                try { await distThreadLock.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            threadLock?.Release();
            if (DistributedBudgetLedger is not null && distReservationId is not null)
            {
                var snapAfter = Budgets.RecordModelUsage(corrId, agent.ModelTier, inTokens, outTokens);
                usageRecorded = true;
                double deltaUsd = Math.Max(0.0, snapAfter.Snapshot.TotalUsd - costBeforeUsd);
                long actualCents = (long)Math.Ceiling(deltaUsd * 100.0);
                try { await DistributedBudgetLedger.ReconcileAsync(corrId, distReservationId, actualCents, CancellationToken.None).ConfigureAwait(false); } catch { }
                distReservationId = null;
            }
        }
        sw.Stop();
        harnessCeilReason ??= capEscalationReason;
        int remIn = Math.Max(0, inTokens - Volatile.Read(ref recordedInTokens));
        int remOut = Math.Max(0, outTokens - Volatile.Read(ref recordedOutTokens));
        var afterBudget = usageRecorded || (remIn == 0 && remOut == 0)
            ? Budgets.TryAuthorizeStep(corrId)
            : Budgets.RecordModelUsage(corrId, agent.ModelTier, remIn, remOut);
        if (!afterBudget.Allowed && !budgetBreachRecorded)
        {
            RecordFlight(corrId, $"Budget:{afterBudget.Snapshot.BreachedBudgetName}", "BUDGET_EXCEEDED",
                afterBudget.Snapshot.BreachReason ?? "budget exceeded");
            if (string.Equals(afterBudget.Snapshot.OnExceededAction, "escalate", StringComparison.OrdinalIgnoreCase) && afterBudget.Snapshot.EscalateRole is not null)
                lock (_escalations) _escalations.Add($"{afterBudget.Snapshot.EscalateRole}:{corrId}:BudgetExceeded");
        }

        var errorSummary = modelError is not null ? FormatExceptionSummary(modelError) : null;
        EmitNodeStatus(corrId, agent.Name, emittedValidMessage && modelError is null ? "success" : "error",
            errorSummary is not null
                ? $"MODEL ERROR: {errorSummary}"
                : harnessCeilReason is not null
                    ? $"HARD CAP: {harnessCeilReason}"
                    : $"{sw.ElapsedMilliseconds / 1000.0:F1}s · {inTokens + outTokens:N0} tok");
        if (errorSummary is not null)
        {
            LogAgentModelFailure(agent.Name, deployment, corrId, msgType, modelError!);
            var errCost = ComputeModelCostUsd(agent.ModelTier, inTokens, outTokens);
            RecordFlight(corrId, $"Agent:{agent.Name}({deployment})", "AGENT_ERROR",
                $"on {msgType} [thread={threadNote}, toolCalls={toolCallsUsed}, emitted={emittedValidMessage}, error={errorSummary}]",
                sw.ElapsedMilliseconds, inTokens, outTokens, errCost);
        }
        else
        {
            var runCost = ComputeModelCostUsd(agent.ModelTier, inTokens, outTokens);
            RecordFlight(corrId, $"Agent:{agent.Name}({deployment})", "AGENT_RUN",
                $"on {msgType} [thread={threadNote}, toolCalls={toolCallsUsed}, emitted={emittedValidMessage}{(harnessCeilReason is not null ? $", cap={harnessCeilReason}" : "")}]",
                sw.ElapsedMilliseconds, inTokens, outTokens, runCost);
        }

        // Transient throttling/availability errors inside a durable actor outbox with zero side effects must propagate
        // so DeliverBatchAsync retries or dead-letters the batch instead of acknowledging and silently dropping the turn.
        if (modelError is not null && _isInternalHop.Value && IsTransientModelFailure(modelError) && !emittedValidMessage && toolCallsUsed == 0)
            ExceptionDispatchInfo.Capture(modelError).Throw();

        if (!emittedValidMessage || harnessCeilReason is not null)
        {
            var reasonTag = modelError is not null
                ? $"ModelError:{modelError.GetType().Name}"
                : harnessCeilReason ?? "AgentDidNotEmit";
            var escalateKind = modelError is not null ? "AGENT_ERROR_ESCALATE" : "MAX_TURNS_ESCALATE";
            if (modelError is null)
            {
                var detail = emittedValidMessage ? $"with cap ({reasonTag})" : $"without emitting ({reasonTag})";
                WriteError($"[autoorg.agent] agent '{agent.Name}' ({deployment}) finished {msgType} [corr={corrId}] {detail}");
            }
            if (!string.IsNullOrWhiteSpace(agent.EscalatesToRole))
            {
                lock (_escalations) _escalations.Add($"{agent.EscalatesToRole}:{corrId}:{reasonTag}");
                EmitPacket(corrId, agent.Name, agent.EscalatesToRole, escalateKind, "governance");
                EmitNodeStatus(corrId, agent.EscalatesToRole, "waiting_role", $"Escalated from {agent.Name}");
                RecordFlight(corrId, $"Harness:{agent.Name}", escalateKind,
                    $"Deterministic harness escalation ({reasonTag}) -> {agent.EscalatesToRole}");
            }
        }

        // Release the originating agent's target-concurrency permit before draining captured emits so a self-emit
        // or cyclic A -> B -> A route with max_concurrency = 1 cannot deadlock waiting on its own permit.
        targetPermit?.Dispose();

        if (turnEmits.Count > 0)
        {
            var savedInternal = _isInternalHop.Value;
            var emitDescendants = _batchAgentEmits.Value is not null ? descendants : null;
            _isInternalHop.Value = false;
            try
            {
                foreach (var (emittedEnv, parentDepth) in turnEmits)
                {
                    int savedDepth = _currentHopDepth.Value;
                    _currentHopDepth.Value = parentDepth;
                    try { await ScheduleOrDispatchEnvelopeAsync(emittedEnv, ct, emitDescendants).ConfigureAwait(false); }
                    finally { _currentHopDepth.Value = savedDepth; }
                }
            }
            finally { _isInternalHop.Value = savedInternal; }
        }

        if (completedRun && !persistedProcessed)
        {
            var lockName = threadKey is not null ? $"{agent.Name}::{threadKey}" : $"{processedNs}::{processedKey}";
            var sem = _threadLocks.GetOrAdd(lockName, _ => new SemaphoreSlim(1, 1));
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var postLock = threadKey is not null
                    ? await Threads.OpenTurnAsync(agent.Name, threadKey, ct).ConfigureAwait(false)
                    : await Threads.OpenTurnAsync(processedNs, processedKey, ct).ConfigureAwait(false);
                var latestProcessed = await LoadAgentProcessedIdsAsync(postLock, processedNs, ct).ConfigureAwait(false);
                latestProcessed.Add(inboundEnvelopeId);
                var processed = SerializeAgentProcessedIds(latestProcessed);
                await postLock.SaveAsync(processedNs, processed, ct).ConfigureAwait(false);
            }
            finally { sem.Release(); }
        }
    }

    /// <summary>Sink for runtime error logs (agent model failures, dead-lettered outbox batches). Defaults to <see cref="Console.Error"/>.</summary>
    public Action<string>? OnErrorLog { get; set; }

    private void WriteError(string line) => (OnErrorLog ?? Console.Error.WriteLine)(line);

    private void LogAgentModelFailure(string agentName, string deployment, string corrId, string msgType, Exception ex)
    {
        var (code, statusCode) = DescribeModelError(ex);
        var statusSuffix = statusCode is int sc ? $" (HTTP {sc})" : "";
        var inner = ex.InnerException;
        var detail = inner is null
            ? OneLine(ex.Message)
            : $"{OneLine(ex.Message)} | {inner.GetType().Name}: {OneLine(inner.Message)}";
        WriteError($"[autoorg.agent] agent '{agentName}' ({deployment}) failed on {msgType} [corr={corrId}]: {code}{statusSuffix}: {detail}");
    }

    private static (string Code, int? StatusCode) DescribeModelError(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is ITransientModelError tme)
                return (tme.ErrorCode, tme.StatusCode);
            if (cur is HttpRequestException hre && hre.StatusCode is { } sc)
                return (hre.GetType().Name, (int)sc);
        }
        return (ex.GetType().Name, null);
    }

    internal static bool IsTransientModelFailure(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is ITransientModelError tme)
                return tme.IsTransient;
            if (cur is HttpRequestException hre)
            {
                if (hre.StatusCode is null
                    or HttpStatusCode.RequestTimeout
                    or HttpStatusCode.TooManyRequests
                    or HttpStatusCode.InternalServerError
                    or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.GatewayTimeout)
                    return true;
            }
            if (cur is TimeoutException or OperationCanceledException or SocketException or IOException)
                return true;
            if (cur is DbException { IsTransient: true })
                return true;
        }
        return false;
    }

    private static string OneLine(string? text)
        => (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static string FormatExceptionSummary(Exception ex)
    {
        var msg = OneLine(ex.Message);
        return string.IsNullOrEmpty(msg) ? ex.GetType().Name : $"{ex.GetType().Name}: {msg}";
    }

    private IOrgModelDriver FindDriver(string provider)
        => TryFindDriver(provider) ?? throw MissingDriver($"provider '{provider}'");

    private IOrgModelDriver? TryFindDriver(string provider)
        => _drivers.FirstOrDefault(d => string.Equals(d.Name, provider, StringComparison.OrdinalIgnoreCase));

    private IOrgModelDriver FindJudgeDriver(DecisionTierBinding tier)
        => _drivers.FirstOrDefault(d => d.HandlesJudge(tier))
           ?? throw MissingDriver($"judge provider '{EffectiveProvider(tier.Provider)}'");

    private static string EffectiveProvider(string? provider)
        => string.IsNullOrWhiteSpace(provider) ? "foundry" : provider;

    private static string MissingDriverMessage(string what) =>
        $"No model driver is registered for {what}. " +
        "Reference the provider package and call its Register() before starting the host " +
        "(FoundryModelDriver.Register(), BedrockModelDriver.Register(), OpenRouterModelDriver.Register(), VertexModelDriver.Register(), or GitHubCopilotModelDriver.Register()).";

    private static OrgConfigurationException MissingDriver(string what) => new(MissingDriverMessage(what));

    /// <summary>
    /// Fails at construction, not at the first turn, when a tier the bundle uses has no registered driver.
    /// </summary>
    private void RequireDriversForSpec(OrgSpec spec, OrgRuntimeConfig config)
    {
        foreach (var agent in spec.Agents)
        {
            if (string.IsNullOrWhiteSpace(agent.ModelTier) || !config.TryResolveModelTier(agent.ModelTier, out var tier)) continue;
            if (TryFindDriver(EffectiveProvider(tier.Provider)) is null)
                throw new InvalidOperationException(MissingDriverMessage($"provider '{EffectiveProvider(tier.Provider)}' (model tier '{agent.ModelTier}', agent '{agent.Name}')"));
        }
        foreach (var judge in spec.Judges)
        {
            if (!config.TryResolveDecisionTier(judge.DecisionTier, out var tier)) continue;
            if (!_drivers.Any(d => d.HandlesJudge(tier)))
                throw new InvalidOperationException(MissingDriverMessage($"judge provider '{EffectiveProvider(tier.Provider)}' (decision tier '{judge.DecisionTier}', judge '{judge.Name}')"));
        }
    }

    private IChatClient? TryCreateChatClient(ModelTierBinding tier)
        => TryFindDriver(EffectiveProvider(tier.Provider))?.TryCreateChatClient(tier);

    internal static string AgentEmitEnvelopeId(string agentName, string inboundEnvelopeId, int ordinal)
        => "agt_" + ActorStateCodec.Digest("autoorg.agent_emit.v1", agentName, inboundEnvelopeId,
            ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture))[..32];

    /// <summary>
    /// Pins each outbound <c>Id</c> field to the same-named, non-empty inbound field: fills omitted
    /// values in place and returns a rejection message when the model chose a different key.
    /// </summary>
    internal static string? PinAgentCorrelationKeys(
        MsgDecl outbound,
        IReadOnlyDictionary<string, object?>? inboundPayload,
        IDictionary<string, object?> outMap)
    {
        if (inboundPayload is null) return null;
        foreach (var f in outbound.Fields)
        {
            if (!string.Equals(f.TypeName, "Id", StringComparison.Ordinal)) continue;
            if (!inboundPayload.TryGetValue(f.Name, out var pinnedRaw)) continue;
            var pinned = pinnedRaw?.ToString();
            if (string.IsNullOrEmpty(pinned)) continue;
            outMap.TryGetValue(f.Name, out var givenRaw);
            var given = givenRaw?.ToString();
            if (string.IsNullOrEmpty(given))
                outMap[f.Name] = pinned;
            else if (!string.Equals(given, pinned, StringComparison.Ordinal))
                return $"Rejected: field '{f.Name}' is pinned to the inbound correlation key '{pinned}' (got '{given}'). Re-emit with {f.Name}='{pinned}'.";
        }
        return null;
    }

    private IList<AITool> BuildAgentCapabilityTools(
        string corrId,
        string inboundEnvelopeId,
        AgentBinding binding,
        IReadOnlyDictionary<string, object?>? inboundPayload,
        Action markEmitted,
        Action countCall,
        Action<string>? onCapExceeded = null,
        Action? onBudgetBreached = null,
        Action<OrgEnvelope>? onEmit = null,
        string? threadKey = null,
        Func<ActiveCallerSandbox?>? getActiveCallerSandbox = null)
    {
        var (agent, decisions) = binding;
        var list = new List<AITool>();
        int emitOrdinal = 0;

        // 1. Typed `emit_<Msg>_to_<Target>` tools
        foreach (var route in agent.Emits)
        {
            var mdecl = _messages[route.MsgType];
            foreach (var target in route.Targets)
            {
                var props = mdecl.Fields.ToDictionary(
                    f => f.Name,
                    f => BuildFieldJsonSchema(f.TypeName, f.Name));

                var schema = JsonSerializer.SerializeToElement(new
                {
                    type = "object",
                    properties = props,
                    required = mdecl.Fields.Where(f => !OrgFile.IsOptionalType(f.TypeName)).Select(f => f.Name).ToArray(),
                    additionalProperties = false
                });

                list.Add(new OrgDynamicAIFunction(
                    name: $"emit_{route.MsgType}_to_{target}",
                    description: $"Emit typed message '{route.MsgType}' to '{target}'.",
                    schema: schema,
                    handler: (args, ct) =>
                    {
                        countCall();
                        var outMap = new Dictionary<string, object?>(StringComparer.Ordinal);
                        foreach (var f in mdecl.Fields)
                        {
                            var rawVal = ExtractArg(args, f.Name, f.TypeName);
                            if (OrgFile.ContainsFileType(f.TypeName))
                            {
                                var (resolved, fileErr) = ResolveCorrelationFileArg(corrId, f.Name, f.TypeName, rawVal);
                                if (fileErr is not null)
                                {
                                    RecordFlight(corrId, $"Agent:{agent.Name}", "AGENT_EMIT_REJECTED", $"{route.MsgType} -> {target}: {fileErr}");
                                    return ValueTask.FromResult<object?>(fileErr);
                                }
                                outMap[f.Name] = resolved;
                            }
                            else
                            {
                                outMap[f.Name] = rawVal;
                            }
                        }
                        if (_config.PinAgentCorrelationKeys
                            && PinAgentCorrelationKeys(mdecl, inboundPayload, outMap) is { } rejection)
                        {
                            RecordFlight(corrId, $"Agent:{agent.Name}", "AGENT_EMIT_REJECTED", $"{route.MsgType} -> {target}: {rejection}");
                            return ValueTask.FromResult<object?>(rejection);
                        }
                        try
                        {
                            outMap = OrgValueTypes.CoercePayload(outMap, mdecl);
                        }
                        catch (OrgValueTypeException ex)
                        {
                            var msg = $"Rejected: {ex.Message}";
                            RecordFlight(corrId, $"Agent:{agent.Name}", "AGENT_EMIT_REJECTED", $"{route.MsgType} -> {target}: {msg}");
                            return ValueTask.FromResult<object?>(msg);
                        }
                        if (Volatile.Read(ref emitOrdinal) > 0)
                        {
                            var contBudget = Budgets.TryAuthorizeStep(corrId);
                            if (!contBudget.Allowed)
                            {
                                RecordFlight(corrId, $"Budget:{contBudget.Snapshot.BreachedBudgetName}", "BUDGET_EXCEEDED",
                                    contBudget.Snapshot.BreachReason ?? "budget exceeded");
                                if (string.Equals(contBudget.Snapshot.OnExceededAction, "escalate", StringComparison.OrdinalIgnoreCase) && contBudget.Snapshot.EscalateRole is string escRole)
                                    lock (_escalations) _escalations.Add($"{escRole}:{corrId}:BudgetExceeded");
                                onBudgetBreached?.Invoke();
                                return ValueTask.FromResult<object?>("BUDGET_EXCEEDED: correlation budget reached before continuation emit");
                            }
                        }
                        if (!TryReserveAgentStep(corrId))
                        {
                            onCapExceeded?.Invoke($"MaxAgentSteps={MaxAgentStepsPerCorrelation}");
                            return ValueTask.FromResult<object?>($"MAX_AGENT_STEPS: correlation '{corrId}' reached MaxAgentSteps={MaxAgentStepsPerCorrelation}");
                        }
                        // A redelivered activation re-emits the same ids, so receiving actors dedup the replay.
                        var ordinal = Interlocked.Increment(ref emitOrdinal);
                        var emittedEnv = new OrgEnvelope(
                            EnvelopeId: AgentEmitEnvelopeId(agent.Name, inboundEnvelopeId, ordinal),
                            CorrelationId: corrId,
                            Sender: agent.Name,
                            Target: target,
                            MsgType: route.MsgType,
                            Payload: outMap,
                            RootEnvelopeId: _inboxRoot.Value ?? inboundEnvelopeId);
                        if (onEmit is not null && (target == "External" || OnEnvelopeScheduled is null))
                            onEmit(emittedEnv);
                        else
                            EnqueueForCorrelation(emittedEnv, ct);
                        markEmitted();
                        EmitPacket(corrId, agent.Name, target, route.MsgType, "message");
                        RecordFlight(corrId, $"Agent:{agent.Name}", "AGENT_EMIT", $"{route.MsgType}({FormatMap(outMap)}) -> {target}");
                        return ValueTask.FromResult<object?>($"Queued {route.MsgType} -> {target}");
                    }));
            }
        }

        // 2. Pure local `decide_<DecisionName>` simulation tools
        foreach (var decName in agent.Decisions)
        {
            var dec = decisions[decName];
            var props = dec.Params.ToDictionary(
                p => p.Name,
                p => (object)new { type = MapJsonType(p.TypeName), description = $"{p.Name} ({p.TypeName})" });
            var schema = JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = props,
                required = dec.Params.Select(p => p.Name).ToArray(),
                additionalProperties = false
            });

            list.Add(new OrgDynamicAIFunction(
                name: $"decide_{dec.Name}",
                description: $"Evaluate pure organizational decision table '{dec.Name}' without side effects.",
                schema: schema,
                handler: (args, _) =>
                {
                    countCall();
                    var dEnv = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var p in dec.Params)
                        dEnv[p.Name] = ExtractArg(args, p.Name, p.TypeName);
                    var res = ExprEvaluator.EvaluateDecision(dec, dEnv, _config.TunableOverrides, decisions);
                    var formatted = res is IEnumerable<string> s ? "[" + string.Join(",", s) + "]" : res?.ToString() ?? "null";
                    EmitPacket(corrId, agent.Name, dec.Name, "sim_decide", "decide");
                    RecordFlight(corrId, $"Agent:{agent.Name}", "AGENT_DECIDE_SIM", $"{dec.Name} => {formatted}");
                    return ValueTask.FromResult<object?>(formatted);
                }));
        }

        // 3. Private Memory tools (strictly scoped to THIS agent instance!)
        foreach (var pm in agent.PrivateMemoryDecls)
        {
            var writeSchema = JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new
                {
                    key = new { type = "string", description = "Short key for this private memory entry" },
                    value = new { type = "string", description = "Private note/value invisible to all other agents" }
                },
                required = new[] { "key", "value" },
                additionalProperties = false
            });

            list.Add(new OrgDynamicAIFunction(
                name: $"private_write_{pm.Name}",
                description: $"Write to your isolated private_memory '{pm.Name}' ({pm.Kind}). Invisible to all sibling agents.",
                schema: writeSchema,
                handler: (args, _) =>
                {
                    countCall();
                    var k = ExtractArg(args, "key", "Str")?.ToString() ?? corrId;
                    var v = ExtractArg(args, "value", "Str")?.ToString() ?? "";
                    Memory.WritePrivate(agent.Name, agent.Name, pm.Name, k, v);
                    RecordFlight(corrId, $"PrivateMem:{agent.Name}.{pm.Name}", "PRIVATE_MEMORY_WRITE", $"{k}={v}");
                    return ValueTask.FromResult<object?>($"Saved to private_memory {pm.Name}[{k}].");
                }));
        }

        // 4. Shared Memory tools (`query`, `write`, `propose` — strictly attenuated by `memory_groups`!)
        foreach (var mgb in agent.MemoryGroups)
        {
            var grp = _spec.MemoryGroups.First(g => g.Name == mgb.GroupName);
            foreach (var (storeName, modes) in grp.Grants)
            {
                bool canRead = modes.Contains("read") && (mgb.AttenuatedPerms is null || mgb.AttenuatedPerms.Contains("read"));
                bool canWrite = modes.Contains("write") && (mgb.AttenuatedPerms is null || mgb.AttenuatedPerms.Contains("write"));
                bool canPropose = modes.Contains("propose") && (mgb.AttenuatedPerms is null || mgb.AttenuatedPerms.Contains("propose"));

                var memKind = _spec.Memories.FirstOrDefault(m => m.Name == storeName)?.Kind;
                var sharedBackend = Memory.GetSharedBackend(storeName);

                if (canRead && memKind is MemoryKind.Semantic or MemoryKind.Graph)
                {
                    bool hasGraphTraversal = sharedBackend is IGraphTraversalCapability;
                    var qSchema = hasGraphTraversal
                        ? JsonSerializer.SerializeToElement(new
                        {
                            type = "object",
                            properties = new
                            {
                                query = new { type = "string", description = "Search query text (optional when kind or tag is supplied)" },
                                kind = new { type = "string", description = "Optional node kind filter (e.g. claim)" },
                                tag = new { type = "string", description = "Optional tag filter" }
                            },
                            additionalProperties = false
                        })
                        : JsonSerializer.SerializeToElement(new
                        {
                            type = "object",
                            properties = new { query = new { type = "string", description = memKind == MemoryKind.Graph ? "Knowledge graph search query" : "Semantic search query" } },
                            required = new[] { "query" },
                            additionalProperties = false
                        });
                    list.Add(new OrgDynamicAIFunction(
                        name: $"query_memory_{storeName}",
                        description: memKind == MemoryKind.Graph
                            ? $"Search knowledge graph shared memory '{storeName}'."
                            : $"Run semantic vector similarity search over shared memory '{storeName}'.",
                        schema: qSchema,
                        handler: (args, _) =>
                        {
                            countCall();
                            var q = ExtractArg(args, "query", "Str")?.ToString() ?? "";
                            IReadOnlyList<string> hits;
                            if (hasGraphTraversal)
                            {
                                var kFilter = ExtractArg(args, "kind", "Str")?.ToString();
                                var tFilter = ExtractArg(args, "tag", "Str")?.ToString();
                                hits = Memory.QueryGraphFiltered(agent.Name, [mgb], storeName, q, kFilter, tFilter, topK: 5);
                            }
                            else
                            {
                                hits = Memory.QueryCanonical(agent.Name, [mgb], storeName, q, topK: 3);
                            }
                            EmitPacket(corrId, storeName, agent.Name, $"search ({hits.Count})", "memory");
                            RecordFlight(corrId, $"Memory:{storeName}", "MEMORY_SEARCH", $"q='{q}' -> {hits.Count} hits");
                            return ValueTask.FromResult<object?>(string.Join("\n", hits));
                        }));
                }

                // Opt-in Graph Capabilities (ONLY exposed when concrete backend implements the interface AND ACL permits)
                if (canRead && sharedBackend is IGraphTraversalCapability)
                {
                    var nbSchema = JsonSerializer.SerializeToElement(new
                    {
                        type = "object",
                        properties = new
                        {
                            node_id = new { type = "string", description = "UUID of the starting node" },
                            direction = new { type = "string", description = "Traversal direction: out, in, or both (default both)" },
                            edge_label = new { type = "string", description = "Optional exact case-sensitive edge label filter" },
                            depth = new { type = "integer", description = "Hop depth (default 1)" }
                        },
                        required = new[] { "node_id" },
                        additionalProperties = false
                    });
                    list.Add(new OrgDynamicAIFunction(
                        name: $"graph_neighbors_{storeName}",
                        description: $"Traverse connected neighbor nodes in graph memory '{storeName}'.",
                        schema: nbSchema,
                        handler: (args, _) =>
                        {
                            countCall();
                            var nid = ExtractArg(args, "node_id", "Str")?.ToString() ?? "";
                            var dir = ExtractArg(args, "direction", "Str")?.ToString();
                            var elbl = ExtractArg(args, "edge_label", "Str")?.ToString();
                            var depthObj = ExtractArg(args, "depth", "Int");
                            int depth = depthObj is int d && d > 0 ? d : 1;
                            var nbs = Memory.GetGraphNeighbors(agent.Name, [mgb], storeName, nid, string.IsNullOrWhiteSpace(dir) ? "both" : dir, elbl, depth);
                            EmitPacket(corrId, storeName, agent.Name, $"neighbors ({nbs.Count})", "memory");
                            RecordFlight(corrId, $"Memory:{storeName}", "MEMORY_GRAPH_NEIGHBORS", $"node={nid} -> {nbs.Count} neighbor(s)");
                            return ValueTask.FromResult<object?>(nbs.Count == 0
                                ? "No connected neighbors found."
                                : string.Join("\n", nbs.Select(n => $"- [{n.Label} | id={n.Id}] {n.Body}")));
                        }));
                }

                if (canWrite && sharedBackend is IGraphMutationCapability)
                {
                    var edgeSchema = JsonSerializer.SerializeToElement(new
                    {
                        type = "object",
                        properties = new
                        {
                            from_node_id = new { type = "string", description = "Source node UUID" },
                            edge_label = new { type = "string", description = "Directed relationship label" },
                            to_node_id = new { type = "string", description = "Target node UUID" }
                        },
                        required = new[] { "from_node_id", "edge_label", "to_node_id" },
                        additionalProperties = false
                    });
                    list.Add(new OrgDynamicAIFunction(
                        name: $"graph_link_{storeName}",
                        description: $"Add a directed labeled edge between two nodes in graph memory '{storeName}'.",
                        schema: edgeSchema,
                        handler: (args, _) =>
                        {
                            countCall();
                            var f = ExtractArg(args, "from_node_id", "Str")?.ToString() ?? "";
                            var l = ExtractArg(args, "edge_label", "Str")?.ToString() ?? "";
                            var t = ExtractArg(args, "to_node_id", "Str")?.ToString() ?? "";
                            var commit = Memory.LinkGraphNodes(agent.Name, [mgb], storeName, f, l, t);
                            EmitPacket(corrId, agent.Name, storeName, $"link ({l})", "memory");
                            RecordFlight(corrId, $"Memory:{storeName}", "MEMORY_GRAPH_LINK", $"{f} -[{l}]-> {t} ({commit})");
                            return ValueTask.FromResult<object?>($"Linked {f} -[{l}]-> {t} (commit={commit}).");
                        }));
                    list.Add(new OrgDynamicAIFunction(
                        name: $"graph_unlink_{storeName}",
                        description: $"Remove a directed labeled edge between two nodes in graph memory '{storeName}'.",
                        schema: edgeSchema,
                        handler: (args, _) =>
                        {
                            countCall();
                            var f = ExtractArg(args, "from_node_id", "Str")?.ToString() ?? "";
                            var l = ExtractArg(args, "edge_label", "Str")?.ToString() ?? "";
                            var t = ExtractArg(args, "to_node_id", "Str")?.ToString() ?? "";
                            var commit = Memory.UnlinkGraphNodes(agent.Name, [mgb], storeName, f, l, t);
                            EmitPacket(corrId, agent.Name, storeName, $"unlink ({l})", "memory");
                            RecordFlight(corrId, $"Memory:{storeName}", "MEMORY_GRAPH_UNLINK", $"{f} -[{l}]-> {t} ({commit})");
                            return ValueTask.FromResult<object?>($"Unlinked {f} -[{l}]-> {t} (commit={commit}).");
                        }));
                }

                if (canWrite && sharedBackend is IGraphLineageCapability)
                {
                    var supSchema = JsonSerializer.SerializeToElement(new
                    {
                        type = "object",
                        properties = new
                        {
                            old_node_id = new { type = "string", description = "UUID of the existing node to supersede" },
                            label = new { type = "string", description = "Label for the replacement node" },
                            body = new { type = "string", description = "Updated body content for the replacement node" },
                            source_uri = new { type = "string", description = "Optional citation URL" }
                        },
                        required = new[] { "old_node_id", "label", "body" },
                        additionalProperties = false
                    });
                    list.Add(new OrgDynamicAIFunction(
                        name: $"graph_supersede_{storeName}",
                        description: $"Supersede an outdated claim in graph memory '{storeName}' with a new replacement node preserving lineage.",
                        schema: supSchema,
                        handler: (args, _) =>
                        {
                            countCall();
                            var oldId = ExtractArg(args, "old_node_id", "Str")?.ToString() ?? "";
                            var lbl = ExtractArg(args, "label", "Str")?.ToString() ?? "";
                            var body = ExtractArg(args, "body", "Str")?.ToString() ?? "";
                            var uri = ExtractArg(args, "source_uri", "Str")?.ToString();
                            var (newId, commit) = Memory.SupersedeGraphNode(agent.Name, [mgb], storeName, oldId, lbl, body, uri);
                            EmitPacket(corrId, agent.Name, storeName, $"supersede ({oldId})", "memory");
                            RecordFlight(corrId, $"Memory:{storeName}", "MEMORY_GRAPH_SUPERSEDE", $"{oldId} -> {newId} ({commit})");
                            return ValueTask.FromResult<object?>($"Superseded {oldId} with {newId} (commit={commit}).");
                        }));
                }

                if (canRead && sharedBackend is IGraphLineageCapability)
                {
                    var revSchema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { }, additionalProperties = false });
                    list.Add(new OrgDynamicAIFunction(
                        name: $"graph_review_{storeName}",
                        description: $"List expired, disputed, overdue, or superseded nodes in graph memory '{storeName}'.",
                        schema: revSchema,
                        handler: (_, _) =>
                        {
                            countCall();
                            var items = Memory.ListGraphReviewItems(agent.Name, [mgb], storeName);
                            EmitPacket(corrId, storeName, agent.Name, $"review ({items.Count})", "memory");
                            RecordFlight(corrId, $"Memory:{storeName}", "MEMORY_GRAPH_REVIEW", $"{items.Count} item(s)");
                            return ValueTask.FromResult<object?>(items.Count == 0 ? "No review items." : string.Join("\n- ", items));
                        }));
                }

                if (canWrite)
                {
                    var wSchema = JsonSerializer.SerializeToElement(new
                    {
                        type = "object",
                        properties = new
                        {
                            key = new { type = "string", description = "Record key" },
                            value = new { type = "string", description = "Record value" }
                        },
                        required = new[] { "key", "value" },
                        additionalProperties = false
                    });
                    list.Add(new OrgDynamicAIFunction(
                        name: $"write_memory_{storeName}",
                        description: $"Upsert an entry into shared memory '{storeName}'.",
                        schema: wSchema,
                        handler: (args, _) =>
                        {
                            countCall();
                            var k = ExtractArg(args, "key", "Str")?.ToString() ?? corrId;
                            var v = ExtractArg(args, "value", "Str")?.ToString() ?? "";
                            EmitPacket(corrId, agent.Name, storeName, $"write ({k})", "memory");
                            Memory.WriteCanonical(agent.Name, [mgb], storeName, k, v);
                            BroadcastMemorySnapshot(storeName, corrId);
                            RecordFlight(corrId, $"Agent:{agent.Name}", "MEMORY_WRITE", $"{storeName}[{k}]={v}");
                            return ValueTask.FromResult<object?>($"Wrote {storeName}[{k}].");
                        }));
                }

                if (!canPropose) continue;

                var schema = JsonSerializer.SerializeToElement(new
                {
                    type = "object",
                    properties = new { lesson = new { type = "string", description = "Concise reusable lesson to propose for curation" } },
                    required = new[] { "lesson" },
                    additionalProperties = false
                });

                list.Add(new OrgDynamicAIFunction(
                    name: $"propose_memory_{storeName}",
                    description: $"Propose an entry to shared memory '{storeName}' staging queue (curated before becoming canonical).",
                    schema: schema,
                    handler: (args, _) =>
                    {
                        countCall();
                        var text = ExtractArg(args, "lesson", "Str")?.ToString() ?? "";
                        EmitPacket(corrId, agent.Name, storeName, "propose (quarantine)", "memory");
                        Memory.Propose(agent.Name, [mgb], storeName, text);
                        BroadcastMemorySnapshot(storeName, corrId);
                        EmitNodeStatus(corrId, storeName, "waiting_role", $"Staged ({Memory.PeekStaged(storeName).Count})");
                        RecordFlight(corrId, $"Agent:{agent.Name}", "MEMORY_PROPOSE", $"{storeName}: {text}");
                        return ValueTask.FromResult<object?>("Staged in quarantine for curation.");
                    }));
            }
        }

        // 4. Attenuated external `tools` — JSON Schemas synthesized STRICTLY from typed `ToolOpDecl.Params`!
        foreach (var tb in agent.Tools)
        {
            var tdecl = _spec.Tools.First(t => t.Name == tb.ToolName);
            bool denied = _spec.Policies.SelectMany(p => p.Rules.OfType<DenyAgentToolRule>()).Any(r => r.ToolName == tb.ToolName);
            if (denied)
                throw new OrgSecurityViolationException($"OrgFabric Policy Firewall blocked binding '{tb.ToolName}' to agent '{agent.Name}'.");

            var allowedOpNames = tb.AllowedOps is not null
                ? new HashSet<string>(tb.AllowedOps, StringComparer.Ordinal)
                : new HashSet<string>(tdecl.Ops, StringComparer.Ordinal);

            foreach (var opDecl in tdecl.OpDecls.Where(o => allowedOpNames.Contains(o.Name)))
            {
                var props = opDecl.Params.ToDictionary(
                    p => p.Name,
                    p => BuildFieldJsonSchema(p.TypeName, p.Name));

                var schema = JsonSerializer.SerializeToElement(new
                {
                    type = "object",
                    properties = props,
                    required = opDecl.Params.Where(p => !OrgFile.IsOptionalType(p.TypeName)).Select(p => p.Name).ToArray(),
                    additionalProperties = false
                });

                list.Add(new OrgDynamicAIFunction(
                    name: $"{tb.ToolName.Replace('.', '_')}_{opDecl.Name}",
                    description: $"Invoke '{tb.ToolName}.{opDecl.Name}' -> {opDecl.ReturnType}.",
                    schema: schema,
                    handler: async (args, token) =>
                    {
                        countCall();
                        if (!_tools.TryGetValue(tb.ToolName, out var adapter))
                            throw new InvalidOperationException($"Missing Plane 3 tool adapter '{tb.ToolName}'");

                        var namedArgs = new Dictionary<string, object?>(StringComparer.Ordinal);
                        foreach (var p in opDecl.Params)
                        {
                            var rawVal = ExtractArg(args, p.Name, p.TypeName);
                            if (OrgFile.ContainsFileType(p.TypeName))
                            {
                                var (resolved, fileErr) = ResolveCorrelationFileArg(corrId, p.Name, p.TypeName, rawVal);
                                if (fileErr is not null) return fileErr;
                                namedArgs[p.Name] = resolved;
                            }
                            else
                            {
                                namedArgs[p.Name] = rawVal;
                            }
                        }

                        var budAuth = Budgets.TryAuthorizeStep(corrId);
                        if (!budAuth.Allowed)
                        {
                            RecordFlight(corrId, $"Budget:{budAuth.Snapshot.BreachedBudgetName}", "BUDGET_EXCEEDED",
                                budAuth.Snapshot.BreachReason ?? "budget exceeded");
                            return $"BUDGET_EXCEEDED: {budAuth.Snapshot.BreachReason}";
                        }

                        EmitPacket(corrId, agent.Name, tb.ToolName, opDecl.Name, "tool");
                        EmitNodeStatus(corrId, tb.ToolName, "active", $"{opDecl.Name} ({agent.Name})");
                        var swOp = Stopwatch.StartNew();
                        var ctx = new OrgCallContext(corrId, agent.Name, CallerKey: threadKey);
                        var callerSandbox = getActiveCallerSandbox?.Invoke();
                        using var callerSbxScope = callerSandbox is not null
                            ? SandboxToolExecutionContext.Push(callerSandbox)
                            : null;
                        var res = await adapter.InvokeAsync(opDecl.Name, ctx, namedArgs, token);
                        swOp.Stop();
                        Budgets.RecordToolCall(corrId, tb.ToolName);
                        if (OrgFile.ContainsFileType(opDecl.ReturnType))
                        {
                            res = OrgValueTypes.CoerceReturnValue($"{tb.ToolName}.{opDecl.Name}", opDecl.ReturnType, res);
                            RegisterReturnedFiles(corrId, opDecl.ReturnType, res);
                        }
                        EmitPacket(corrId, tb.ToolName, agent.Name, $"{opDecl.Name} done", "tool");
                        EmitNodeStatus(corrId, tb.ToolName, "idle", $"{opDecl.Name} ({swOp.ElapsedMilliseconds}ms)");
                        RecordFlight(corrId, $"Tool:{tb.ToolName}.{opDecl.Name}", "AGENT_TOOL_CALL",
                            $"caller={agent.Name} ({swOp.ElapsedMilliseconds}ms)", swOp.ElapsedMilliseconds, costUsd: ComputeToolCostUsd(tb.ToolName));
                        if (res is null) return "OK";
                        if (OrgFile.ContainsFileType(opDecl.ReturnType))
                            return JsonSerializer.Serialize(res);
                        var rawText = res.ToString() ?? "OK";
                        var maxToolChars = _config.ResolveCompaction(agent.Name)?.MaxToolResultChars;
                        return maxToolChars is > 0
                            ? CompactingChatClient.TruncateToolResult(rawText, maxToolChars.Value)
                            : rawText;
                    }));
            }
        }

        // 5. Built-in `create_file` tool for agents whose outbound `emits` declare a `File` or `List<File>` field.
        bool emitsFile = agent.Emits.Any(r => _messages.TryGetValue(r.MsgType, out var md) && OrgFile.HasFileFields(md));
        if (emitsFile)
        {
            var createFileSchema = JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new
                {
                    filename = new { type = "string", description = "Filename including extension (e.g. 'report.md', 'summary.json', 'data.csv')" },
                    media_type = new { type = "string", description = "UTF-8 text MIME type (e.g. 'text/markdown', 'text/plain', 'text/csv', 'application/json')" },
                    content = new { type = "string", description = "UTF-8 text content of the file" }
                },
                required = new[] { "filename", "media_type", "content" },
                additionalProperties = false
            });

            list.Add(new OrgDynamicAIFunction(
                name: "create_file",
                description: "Create a UTF-8 text file in the organization's file store and return its File descriptor (use its 'id' in emit_* calls).",
                schema: createFileSchema,
                handler: async (args, token) =>
                {
                    countCall();
                    var budAuth = Budgets.TryAuthorizeStep(corrId);
                    if (!budAuth.Allowed)
                    {
                        RecordFlight(corrId, $"Budget:{budAuth.Snapshot.BreachedBudgetName}", "BUDGET_EXCEEDED",
                            budAuth.Snapshot.BreachReason ?? "budget exceeded");
                        return $"BUDGET_EXCEEDED: {budAuth.Snapshot.BreachReason}";
                    }
                    var filename = ExtractArg(args, "filename", "Str")?.ToString() ?? "output.txt";
                    var mediaType = ExtractArg(args, "media_type", "Str")?.ToString() ?? "text/plain";
                    var content = ExtractArg(args, "content", "Str")?.ToString() ?? "";
                    if (!OrgFile.IsTextMediaType(mediaType))
                        return $"Rejected: create_file only supports text media types (got '{mediaType}'). Use a declared tool for binary files.";
                    try
                    {
                        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
                        var stored = await Files.PutBytesAsync(FileScope, bytes, mediaType, filename, token).ConfigureAwait(false);
                        RegisterCorrelationFiles(corrId, [stored]);
                        RecordFlight(corrId, $"Agent:{agent.Name}", "AGENT_FILE_CREATED",
                            $"id={stored.Id} filename={stored.Filename} media_type={stored.MediaType} size_bytes={stored.SizeBytes}");
                        return JsonSerializer.Serialize(stored.ToDictionary());
                    }
                    catch (FileStoreException ex)
                    {
                        return $"Rejected: {ex.Message}";
                    }
                }));
        }

        return list;
    }

    public void RegisterCorrelationFiles(string correlationId, IEnumerable<OrgFile> files)
    {
        lock (_correlationFilesGate)
        {
            if (!_correlationFiles.TryGetValue(correlationId, out var entry))
            {
                if (_correlationFiles.Count >= MaxTrackedFileCorrelations && _correlationFilesOrder.Last is { } oldest)
                {
                    _correlationFiles.Remove(oldest.Value);
                    _correlationFilesOrder.RemoveLast();
                }
                var node = _correlationFilesOrder.AddFirst(correlationId);
                entry = (node, new Dictionary<string, OrgFile>(StringComparer.Ordinal));
                _correlationFiles[correlationId] = entry;
            }
            else
            {
                _correlationFilesOrder.Remove(entry.Node);
                _correlationFilesOrder.AddFirst(entry.Node);
            }
            foreach (var file in files)
                entry.Files[file.Id] = file;
        }
    }

    private Dictionary<string, OrgFile>? SnapshotCorrelationFiles(string correlationId)
    {
        lock (_correlationFilesGate)
        {
            return _correlationFiles.TryGetValue(correlationId, out var entry)
                ? new Dictionary<string, OrgFile>(entry.Files, StringComparer.Ordinal)
                : null;
        }
    }

    private void RegisterEnvelopeFiles(OrgEnvelope env)
    {
        if (!_messages.TryGetValue(env.MsgType, out var decl) || !OrgFile.HasFileFields(decl)) return;
        var extracted = OrgFile.ExtractFiles(env.Payload, decl.Fields);
        if (extracted.Count > 0)
            RegisterCorrelationFiles(env.CorrelationId, extracted.Select(x => x.File));
    }

    private void RegisterReturnedFiles(string correlationId, string returnType, object? value)
    {
        if (value is null) return;
        if (OrgFile.IsFileType(returnType) && OrgFile.TryFromObject(value, out var single, out _) && single is not null)
        {
            RegisterCorrelationFiles(correlationId, [single]);
        }
        else if (OrgFile.IsFileListType(returnType) && value is System.Collections.IEnumerable seq and not string)
        {
            var found = new List<OrgFile>();
            foreach (var item in seq)
                if (OrgFile.TryFromObject(item, out var f, out _) && f is not null) found.Add(f);
            if (found.Count > 0) RegisterCorrelationFiles(correlationId, found);
        }
    }

    private (object? Value, string? Error) ResolveCorrelationFileArg(string corrId, string fieldName, string typeName, object? rawVal)
    {
        if (rawVal is null)
        {
            if (OrgFile.IsOptionalType(typeName)) return (null, null);
            return (null, $"Rejected: field '{fieldName}' ({typeName}) is required.");
        }

        var allowed = SnapshotCorrelationFiles(corrId);

        (Dictionary<string, object?>? Dict, string? Err) ResolveOne(object? item)
        {
            if (item is string fileId)
            {
                var trimmed = fileId.Trim();
                if (allowed is not null && allowed.TryGetValue(trimmed, out var known))
                    return (known.ToDictionary(), null);
                return (null, $"Rejected: file '{trimmed}' is not available in correlation '{corrId}'. Pass a file id from the inbound message, a tool result, or create_file.");
            }
            if (OrgFile.TryFromObject(item, out var parsed, out var parseErr) && parsed is not null)
            {
                if (_config.PinAgentCorrelationKeys)
                {
                    if (allowed is null || !allowed.TryGetValue(parsed.Id, out var known))
                        return (null, $"Rejected: file '{parsed.Id}' is not available in correlation '{corrId}'. Pass a file id from the inbound message, a tool result, or create_file.");
                    return (known.ToDictionary(), null);
                }
                return (parsed.ToDictionary(), null);
            }
            return (null, $"Rejected: field '{fieldName}' must be a valid File id or File descriptor ({parseErr}).");
        }

        if (OrgFile.IsFileType(typeName))
        {
            var (dict, err) = ResolveOne(rawVal);
            return (dict, err);
        }

        if (OrgFile.IsFileListType(typeName))
        {
            if (rawVal is string singleId)
            {
                var (dict, err) = ResolveOne(singleId);
                return err is not null ? (null, err) : (new List<object?> { dict }, null);
            }
            if (rawVal is not System.Collections.IEnumerable seq)
                return (null, $"Rejected: field '{fieldName}' ({typeName}) must be an array of file ids.");
            var list = new List<object?>();
            foreach (var item in seq)
            {
                var (dict, err) = ResolveOne(item);
                if (err is not null) return (null, err);
                list.Add(dict);
            }
            return (list, null);
        }

        return (rawVal, null);
    }

    private async Task<ChatMessage> BuildAgentUserMessageAsync(
        string corrId,
        string msgType,
        string userPrompt,
        IReadOnlyDictionary<string, object?> payload,
        CancellationToken ct)
    {
        var contents = new List<AIContent> { new TextContent(userPrompt) };
        if (!_messages.TryGetValue(msgType, out var decl) || !OrgFile.HasFileFields(decl))
            return new ChatMessage(ChatRole.User, contents);

        var files = OrgFile.ExtractFiles(payload, decl.Fields);
        if (files.Count == 0)
            return new ChatMessage(ChatRole.User, contents);

        RegisterCorrelationFiles(corrId, files.Select(f => f.File));
        foreach (var (fieldName, file) in files)
        {
            var label = string.IsNullOrEmpty(file.Filename) ? file.Id : file.Filename;
            if (file.SizeBytes > Files.MaxModelBytes)
            {
                contents.Add(new TextContent(
                    $"[File '{label}' (field={fieldName}, id={file.Id}, media_type={file.MediaType}, size_bytes={file.SizeBytes}) " +
                    $"exceeds max_model_bytes ({Files.MaxModelBytes}); bytes were not inlined.]"));
                continue;
            }
            try
            {
                var loaded = await Files.ReadBytesAsync(FileScope, file.Id, Files.MaxModelBytes, ct).ConfigureAwait(false);
                if (loaded is null)
                {
                    contents.Add(new TextContent(
                        $"[File '{label}' (field={fieldName}, id={file.Id}, media_type={file.MediaType}) was not found in the file store.]"));
                    continue;
                }
                if (OrgFile.IsTextMediaType(file.MediaType))
                {
                    var text = System.Text.Encoding.UTF8.GetString(loaded.Value.Bytes);
                    contents.Add(new TextContent(
                        $"--- Attached File '{label}' (field={fieldName}, id={file.Id}, media_type={file.MediaType}) ---\n{text}\n--- End File '{label}' ---"));
                }
                else
                {
                    contents.Add(new DataContent(loaded.Value.Bytes, file.MediaType) { Name = label });
                }
            }
            catch (FileStoreException ex)
            {
                contents.Add(new TextContent(
                    $"[File '{label}' (field={fieldName}, id={file.Id}) could not be attached: {ex.Message}]"));
            }
        }
        return new ChatMessage(ChatRole.User, contents);
    }

    private static object BuildFieldJsonSchema(string aorgType, string name)
    {
        if (OrgFile.IsFileType(aorgType))
            return new { type = "string", description = $"{name} (File — pass the file's 'id' from the inbound message, a tool result, or create_file)" };
        if (OrgFile.IsFileListType(aorgType))
            return new { type = "array", items = new { type = "string" }, description = $"{name} (List<File> — array of file 'id' values)" };
        var unwrapped = OrgFile.UnwrapOptionalType(aorgType);
        if (unwrapped.Length > 6 && unwrapped.StartsWith("List<", StringComparison.Ordinal) && unwrapped[^1] == '>')
            return new { type = "array", items = new { type = MapJsonType(unwrapped[5..^1]) }, description = $"{name} ({aorgType})" };
        return new { type = MapJsonType(unwrapped), description = $"{name} ({aorgType})" };
    }

    private static string MapJsonType(string aorgType) => OrgFile.UnwrapOptionalType(aorgType) switch
    {
        "Int" => "integer",
        "Bool" => "boolean",
        "Float" => "number",
        _ => "string"
    };

    private static object? ExtractArg(AIFunctionArguments args, string name, string aorgType)
    {
        if (!args.TryGetValue(name, out var raw) || raw is null) return null;
        if (OrgFile.ContainsFileType(aorgType))
        {
            if (raw is JsonElement fje)
                return OrgValueTypes.FromJson(fje);
            return raw;
        }
        var unwrapped = OrgFile.UnwrapOptionalType(aorgType);
        if (raw is JsonElement je)
        {
            if (unwrapped.StartsWith("List<", StringComparison.Ordinal))
                return OrgValueTypes.FromJson(je);
            return unwrapped switch
            {
                "Int" => je.ValueKind == JsonValueKind.Number ? je.GetInt32() : int.Parse(je.GetString() ?? "0"),
                "Bool" => je.ValueKind == JsonValueKind.True || (je.ValueKind == JsonValueKind.String && bool.Parse(je.GetString()!)),
                "Float" => je.ValueKind == JsonValueKind.Number ? je.GetDouble() : double.Parse(je.GetString() ?? "0"),
                _ => je.ValueKind == JsonValueKind.String ? je.GetString() : je.GetRawText()
            };
        }
        return unwrapped switch
        {
            "Int" => Convert.ToInt32(raw),
            "Bool" => Convert.ToBoolean(raw),
            "Float" => Convert.ToDouble(raw),
            _ => raw.ToString()
        };
    }

    private static string FormatMap(IReadOnlyDictionary<string, object?> m) =>
        string.Join(", ", m.Select(kv =>
        {
            var s = FormatValueCompact(kv.Value);
            return $"{kv.Key}={(s.Length > 36 ? s[..36] + "..." : s)}";
        }));

    private static string FormatValueCompact(object? v) => v switch
    {
        null => "null",
        OrgFile f => $"File({f.Id})",
        IReadOnlyDictionary<string, object?> d when d.TryGetValue("id", out var fid) && d.ContainsKey("sha256") => $"File({fid})",
        System.Collections.IList list => "[" + string.Join(",", list.Cast<object?>().Select(FormatValueCompact)) + "]",
        _ => v.ToString() ?? "null"
    };
}

internal sealed class OrgDynamicAIFunction(
    string name,
    string description,
    JsonElement schema,
    Func<AIFunctionArguments, CancellationToken, ValueTask<object?>> handler) : AIFunction
{
    public override string Name => name;
    public override string Description => description;
    public override JsonElement JsonSchema => schema;

    protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        => handler(arguments, cancellationToken);
}
