using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using AutoOrg.Core;
using Azure.Core;
using Azure.Identity;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Responses;

namespace AutoOrg.Runtime.Foundry;

public sealed class OrgSecurityViolationException(string message) : Exception(message);

public sealed class ScopedMemoryBroker
{
    private readonly Dictionary<string, MemoryDecl> _stores;
    private readonly Dictionary<string, MemoryGroupDecl> _groups;
    private readonly Dictionary<string, IMemoryStoreBackend> _sharedBackends = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IMemoryStoreBackend> _privateBackends = new(StringComparer.Ordinal); // "AgentName.storeName"

    public ScopedMemoryBroker(
        OrgSpec spec,
        IReadOnlyDictionary<string, MemoryBindingEntry>? memoryBindings = null,
        string? baseDirectory = null,
        OpenAIClient? openAiClient = null)
    {
        _stores = spec.Memories.ToDictionary(m => m.Name, StringComparer.Ordinal);
        _groups = spec.MemoryGroups.ToDictionary(g => g.Name, StringComparer.Ordinal);
        var root = baseDirectory ?? Directory.GetCurrentDirectory();

        foreach (var m in spec.Memories)
        {
            MemoryBindingEntry? binding = null;
            memoryBindings?.TryGetValue(m.Name, out binding);
            _sharedBackends[m.Name] = MemoryBackendFactory.Create(m.Name, m.Kind, binding, root, openAiClient);
        }

        foreach (var ag in spec.Agents)
        {
            foreach (var pm in ag.PrivateMemoryDecls)
            {
                var compositeKey = $"{ag.Name}.{pm.Name}";
                MemoryBindingEntry? binding = null;
                memoryBindings?.TryGetValue(compositeKey, out binding);
                _privateBackends[compositeKey] = MemoryBackendFactory.Create(compositeKey, pm.Kind, binding, root, openAiClient);
            }
        }
    }

    public IMemoryStoreBackend GetSharedBackend(string storeName) => _sharedBackends[storeName];
    public IMemoryStoreBackend GetPrivateBackend(string ownerAgent, string storeName) => _privateBackends[$"{ownerAgent}.{storeName}"];

    public void SeedCanonical(string storeName, params string[] entries)
    {
        if (!_sharedBackends.TryGetValue(storeName, out var backend))
            throw new KeyNotFoundException($"Unknown memory store '{storeName}'");
        foreach (var e in entries)
            backend.WriteOrAppend(null, e, "seed");
    }

    public void SeedKeyValue(string storeName, string key, string value)
    {
        if (!_sharedBackends.TryGetValue(storeName, out var backend))
            throw new KeyNotFoundException($"Unknown memory store '{storeName}'");
        backend.WriteOrAppend(key, value, "seed");
    }

    public IReadOnlyList<string> ReadCanonical(string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName)
    {
        AssertPermission(caller, bindings, storeName, "read");
        return _sharedBackends[storeName].ReadAll();
    }

    public IReadOnlyList<string> QueryCanonical(string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName, string query, int topK = 5)
    {
        AssertPermission(caller, bindings, storeName, "read");
        return _sharedBackends[storeName].Query(query, topK);
    }

    public void WriteCanonical(string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName, string? key, string content)
    {
        AssertPermission(caller, bindings, storeName, "write");
        _sharedBackends[storeName].WriteOrAppend(key, content, caller);
    }

    public void Propose(string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName, string content)
    {
        AssertPermission(caller, bindings, storeName, "propose");
        _sharedBackends[storeName].Propose(content, caller);
    }

    public void AppendDirect(string caller, IEnumerable<string> groupNames, string storeName, string content)
    {
        var bindings = groupNames.Select(g => new MemoryGroupBinding(g, null));
        AssertPermission(caller, bindings, storeName, "append");
        _sharedBackends[storeName].WriteOrAppend(null, content, caller);
    }

    public int CurateDirect(string caller, IEnumerable<string> groupNames, string storeName, string entry)
    {
        var bindings = groupNames.Select(g => new MemoryGroupBinding(g, null));
        AssertPermission(caller, bindings, storeName, "curate");
        return _sharedBackends[storeName].CurateMatchingStaged(entry, caller);
    }

    public int CurateStagedAtIndex(string curatorPrincipal, string storeName, int index, bool promote)
        => _sharedBackends[storeName].CurateStagedAtIndex(index, promote);

    public IReadOnlyList<string> ReadPrivate(string callerAgent, string ownerAgent, string storeName)
    {
        if (!string.Equals(callerAgent, ownerAgent, StringComparison.Ordinal))
            throw new OrgSecurityViolationException(
                $"OrgFabric Private Memory Isolation Deny: '{callerAgent}' cannot access private_memory '{ownerAgent}.{storeName}'.");
        return _privateBackends[$"{ownerAgent}.{storeName}"].ReadAll();
    }

    public void WritePrivate(string callerAgent, string ownerAgent, string storeName, string? key, string content)
    {
        if (!string.Equals(callerAgent, ownerAgent, StringComparison.Ordinal))
            throw new OrgSecurityViolationException(
                $"OrgFabric Private Memory Isolation Deny: '{callerAgent}' cannot mutate private_memory '{ownerAgent}.{storeName}'.");
        _privateBackends[$"{ownerAgent}.{storeName}"].WriteOrAppend(key, content, callerAgent);
    }

    public int CurateStagedProposals(string curatorPrincipal, string storeName, Func<string, bool>? filter = null)
        => _sharedBackends[storeName].CurateStaged(filter);

    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged(string storeName)
        => _sharedBackends[storeName].PeekStaged();

    public IReadOnlyList<string> PeekCanonical(string storeName)
        => _sharedBackends[storeName].ReadAll();

    public void ClearStaged(string storeName)
        => _sharedBackends[storeName].ClearStaged();

    private void AssertPermission(string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName, string mode)
    {
        foreach (var b in bindings)
        {
            if (!_groups.TryGetValue(b.GroupName, out var grp)) continue;
            if (!grp.Grants.TryGetValue(storeName, out var modes)) continue;
            if (b.AttenuatedPerms is not null && !b.AttenuatedPerms.Contains(mode)) continue;
            if (modes.Contains(mode) || (mode == "append" && modes.Contains("write")))
                return;
        }
        throw new OrgSecurityViolationException(
            $"OrgFabric Memory ACL Deny: Principal '{caller}' lacks '{mode}' permission on memory '{storeName}'.");
    }
}

/// <summary>
/// Plane 1 Target Runtime for Microsoft Agent Framework / Microsoft Foundry.
/// Loads a proof-carrying OrgBundle, delegates all deterministic actor turns to the pure Sans-I/O OrgStepKernel,
/// materializes real MAF AIAgents, and jails Plane 3 tools, extern fns, and external_impl agents.
/// </summary>
public sealed class OrgFabricEngine : IAsyncDisposable
{
    private OrgBundle _bundle;
    private OrgSpec _spec;
    private OrgStepKernel _kernel;
    private readonly ProofPolicy _proofPolicy;
    private readonly FoundryRuntimeConfig _config;
    private readonly OpenAIClient? _openAiClient;
    private readonly FoundryJudgeDriver _judgeDriver;
    private readonly CopilotSdkAgentHost _copilotHost;
    private readonly Dictionary<string, IOrgToolAdapter> _tools;
    private readonly IHumanApprovalHandler _approvalHandler;
    private readonly IOrgExternDispatcher? _externDispatcher;
    private readonly Dictionary<string, Func<AgentCapabilityShell, AIAgent>> _externalAgents = new(StringComparer.Ordinal);

    private Dictionary<string, ActorDecl> _actors;
    private Dictionary<string, AgentDecl> _agents;
    private Dictionary<string, MsgDecl> _messages;
    private Dictionary<string, DecisionDecl> _decisions;
    private Dictionary<string, JudgeDecl> _judges;

    // ActorName -> Key -> Committed ActorInstanceState (with envelope_id deduplication!)
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ActorInstanceState>> _actorStates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _actorLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _threadLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<OrgEnvelope>> _correlationQueues = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _correlationDrainLocks = new(StringComparer.Ordinal);
    private readonly List<FlightEvent> _flightLog = [];
    private readonly List<ExternalOutputEvent> _externalOutputs = [];
    private readonly HashSet<string> _escalations = new(StringComparer.Ordinal);

    public OrgBundle ActiveBundle => _bundle;
    public ScopedMemoryBroker Memory { get; }
    public IAgentThreadStore Threads { get; }
    public IActorStateStore ActorStore { get; }
    public JsonlReplayRecorder? ReplayRecorder { get; }
    public ShadowEvaluationRunner? ShadowRunner { get; }
    public IThreadCompactor? ThreadCompactor { get; set; }
    public event Action<RealtimeOrgSignal>? OnSignal;
    public event Action<ExternalOutputEvent>? OnExternalOutput;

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
        FoundryRuntimeConfig config,
        IEnumerable<IOrgToolAdapter> toolAdapters,
        IHumanApprovalHandler approvalHandler,
        IOrgExternDispatcher? externDispatcher = null,
        TokenCredential? credential = null,
        IActorStateStore? actorStateStore = null)
    {
        bundle.VerifyIntegrity(proofPolicy);
        _bundle = bundle;
        _spec = bundle.Spec;
        _proofPolicy = proofPolicy;
        _config = config;
        _tools = toolAdapters.ToDictionary(t => t.ToolName, StringComparer.Ordinal);
        foreach (var declTool in DeclarativeToolFactory.CreateFromBindings(config))
            _tools.TryAdd(declTool.ToolName, declTool);
        _approvalHandler = approvalHandler;
        _externDispatcher = externDispatcher;
        _kernel = new OrgStepKernel(_spec, config.TunableOverrides);

        var cred = credential ?? new DefaultAzureCredential();
        if (!string.IsNullOrWhiteSpace(config.Endpoint))
        {
            var authPolicy = new BearerTokenPolicy(cred, "https://cognitiveservices.azure.com/.default");
#pragma warning disable OPENAI001
            _openAiClient = new OpenAIClient(authPolicy, new OpenAIClientOptions
            {
                Endpoint = new Uri($"{config.Endpoint.TrimEnd('/')}/openai/v1")
            });
#pragma warning restore OPENAI001
        }

        _judgeDriver = new FoundryJudgeDriver(config, cred);
        _copilotHost = new CopilotSdkAgentHost(config.CopilotBinding, config.BaseDirectory);
        Memory = new ScopedMemoryBroker(_spec, config.MemoryBindings, config.BaseDirectory, _openAiClient);
        Threads = AgentThreadStoreFactory.Create(config.ThreadBinding, config.BaseDirectory);
        ActorStore = actorStateStore ?? ActorStateStoreFactory.Create(config.ActorBinding, config.BaseDirectory);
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
            ShadowRunner = new ShadowEvaluationRunner(_bundle, config.ShadowBinding, config.BaseDirectory, _proofPolicy);
        }

        _actors = _spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        _agents = _spec.Agents.ToDictionary(a => a.Name, StringComparer.Ordinal);
        _messages = _spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        _decisions = _spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        _judges = _spec.Judges.ToDictionary(j => j.Name, StringComparer.Ordinal);

        foreach (var actor in _spec.Actors)
            _actorStates[actor.Name] = new ConcurrentDictionary<string, ActorInstanceState>(StringComparer.Ordinal);

        foreach (var entry in ActorStore.LoadAllAsync(_actors).GetAwaiter().GetResult())
        {
            if (_actorStates.TryGetValue(entry.ActorName, out var byKey))
                byKey[entry.Key] = entry.State;
        }
    }

    /// <summary>
    /// Replays any uncommitted post-commit outbox items persisted before a process crash,
    /// then drains any resulting messages and clears each actor's pending outbox.
    /// </summary>
    public async Task<int> RecoverPendingOutboxesAsync(CancellationToken ct = default)
    {
        var entries = await ActorStore.LoadAllAsync(_actors, ct).ConfigureAwait(false);
        int recovered = 0;
        var corrIdsToDrain = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.PendingOutbox.Count == 0 || !_actors.TryGetValue(entry.ActorName, out var actor)) continue;
            var lockObj = _actorLocks.GetOrAdd($"{entry.ActorName}::{entry.Key}", _ => new SemaphoreSlim(1, 1));
            await lockObj.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _actorStates[entry.ActorName][entry.Key] = entry.State;
                var corrId = string.IsNullOrEmpty(entry.CorrelationId) ? entry.Key : entry.CorrelationId;
                await FlushOutboxAsync(corrId, actor, entry.Key, entry.State, entry.PendingOutbox, ct).ConfigureAwait(false);
                await ActorStore.ClearPendingOutboxAsync(entry.ActorName, entry.Key, entry.State, corrId, ct).ConfigureAwait(false);
                recovered += entry.PendingOutbox.Count;
                corrIdsToDrain.Add(corrId);
            }
            finally
            {
                lockObj.Release();
            }
        }
        foreach (var cid in corrIdsToDrain)
            await DrainUntilQuiescentAsync(cid, ct).ConfigureAwait(false);
        return recovered;
    }

    public async ValueTask DisposeAsync()
    {
        await _copilotHost.DisposeAsync().ConfigureAwait(false);
        foreach (var tool in _tools.Values)
            if (tool is IDisposable d) d.Dispose();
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
    {
        if (!nextBundle.CanHotSwapFrom(_bundle, _proofPolicy, out var reason))
            throw new OrgBundleIntegrityException(reason);

        _bundle = nextBundle;
        _spec = nextBundle.Spec;
        _kernel = new OrgStepKernel(_spec, _config.TunableOverrides);
        _actors = _spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        _agents = _spec.Agents.ToDictionary(a => a.Name, StringComparer.Ordinal);
        _messages = _spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        _decisions = _spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        _judges = _spec.Judges.ToDictionary(j => j.Name, StringComparer.Ordinal);
        foreach (var actor in _spec.Actors)
            _actorStates.TryAdd(actor.Name, new ConcurrentDictionary<string, ActorInstanceState>(StringComparer.Ordinal));

        RecordFlight("system", "OrgFabric", "BUNDLE_HOT_SWAPPED",
            $"law_sha256={nextBundle.LawSha256[..12]} (contract_sha256 preserved={nextBundle.ContractSha256[..12]})");
    }

    private void EmitSignal(string type, string corrId, object data)
    {
        try { OnSignal?.Invoke(new RealtimeOrgSignal(type, corrId, data)); }
        catch { /* observer exceptions never disrupt runtime */ }
    }

    private void EmitPacket(string corrId, string from, string to, string label, string category = "message")
        => EmitSignal("packet", corrId, new { from, to, label, category, ts = DateTimeOffset.UtcNow });

    private void EmitNodeStatus(string corrId, string nodeId, string status, string? badge = null)
        => EmitSignal("node_status", corrId, new { nodeId, status, badge, ts = DateTimeOffset.UtcNow });

    public void BroadcastMemorySnapshot(string storeName, string corrId = "system")
    {
        EmitSignal("memory_state", corrId, new
        {
            storeName,
            canonical = Memory.PeekCanonical(storeName),
            staged = Memory.PeekStaged(storeName).Select(s => new { proposedBy = s.ProposedBy, entry = s.Entry }).ToList()
        });
    }

    public IReadOnlyList<FlightEvent> FlightLog { get { lock (_flightLog) return _flightLog.ToList(); } }
    public IReadOnlyCollection<string> Escalations { get { lock (_escalations) return _escalations.ToList(); } }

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

    private void RecordFlight(string corrId, string principal, string kind, string detail, long ms = 0, int inTok = 0, int outTok = 0)
    {
        var ev = new FlightEvent(DateTimeOffset.UtcNow, corrId, principal, kind, detail, ms, inTok, outTok);
        lock (_flightLog)
            _flightLog.Add(ev);
        EmitSignal("flight", corrId, ev);
    }

    private void EnqueueForCorrelation(OrgEnvelope env)
        => _correlationQueues.GetOrAdd(env.CorrelationId, _ => new ConcurrentQueue<OrgEnvelope>()).Enqueue(env);

    public async Task SubmitExternalAsync(
        string correlationId,
        string externalSender,
        string target,
        string msgType,
        Dictionary<string, object?> payload,
        string? envelopeId = null,
        CancellationToken ct = default)
    {
        var env = new OrgEnvelope(
            EnvelopeId: envelopeId ?? $"env_{Guid.NewGuid():N}"[..16],
            CorrelationId: correlationId,
            Sender: externalSender,
            Target: target,
            MsgType: msgType,
            Payload: payload);

        EmitNodeStatus(correlationId, externalSender, "active", msgType);
        EmitPacket(correlationId, externalSender, target, msgType, "external");
        RecordFlight(correlationId, $"World:{externalSender}", "EXTERNAL_IN", $"{msgType} -> {target}");
        EnqueueForCorrelation(env);
        EmitNodeStatus(correlationId, externalSender, "idle");
        await DrainUntilQuiescentAsync(correlationId, ct);
    }

    private async Task DrainUntilQuiescentAsync(string correlationId, CancellationToken ct)
    {
        var drainLock = _correlationDrainLocks.GetOrAdd(correlationId, _ => new SemaphoreSlim(1, 1));
        var queue = _correlationQueues.GetOrAdd(correlationId, _ => new ConcurrentQueue<OrgEnvelope>());
        await drainLock.WaitAsync(ct);
        try
        {
            while (queue.TryDequeue(out var env))
            {
                ct.ThrowIfCancellationRequested();
                if (_actors.TryGetValue(env.Target, out var actor))
                {
                    await DispatchToActorViaKernelAsync(actor, env, ct);
                }
                else if (_agents.TryGetValue(env.Target, out var agent))
                {
                    await DispatchToAgentAsync(env.CorrelationId, env.Sender, agent, env.MsgType, env.Payload, ct);
                }
                else if (env.Target == "External")
                {
                    var extOut = new ExternalOutputEvent(
                        DateTimeOffset.UtcNow,
                        env.EnvelopeId,
                        env.CorrelationId,
                        env.Sender,
                        env.MsgType,
                        new Dictionary<string, object?>(env.Payload, StringComparer.Ordinal));
                    lock (_externalOutputs)
                        _externalOutputs.Add(extOut);
                    try { OnExternalOutput?.Invoke(extOut); } catch { /* observer exceptions never disrupt runtime */ }

                    EmitNodeStatus(env.CorrelationId, "External", "success", env.MsgType);
                    RecordFlight(env.CorrelationId, env.Sender, "EXTERNAL_OUT", $"{env.MsgType}({FormatMap(env.Payload)})");
                }
            }
        }
        finally
        {
            drainLock.Release();
        }
    }

    private async Task DispatchToActorViaKernelAsync(ActorDecl actor, OrgEnvelope env, CancellationToken ct)
    {
        string corrId = env.CorrelationId;
        string key = actor.KeyBy is not null && env.Payload.TryGetValue(actor.KeyBy.Name, out var kv) && kv is not null
            ? kv.ToString()!
            : corrId;

        var lockObj = _actorLocks.GetOrAdd($"{actor.Name}:{key}", _ => new SemaphoreSlim(1, 1));
        await lockObj.WaitAsync(ct);
        try
        {
            using var turnActivity = OrgTelemetry.Source.StartActivity("org.turn");
            turnActivity?.SetTag("org.name", _spec.Name);
            turnActivity?.SetTag("org.law_sha256", _bundle.LawSha256);
            turnActivity?.SetTag("org.actor", actor.Name);
            turnActivity?.SetTag("org.key", key);
            turnActivity?.SetTag("org.correlation_id", corrId);
            turnActivity?.SetTag("org.envelope_id", env.EnvelopeId);
            turnActivity?.SetTag("org.msg_type", env.MsgType);
            turnActivity?.SetTag("org.sender", env.Sender);

            var committedState = _actorStates[actor.Name].GetOrAdd(key, _ => ActorInstanceState.CreateInitial(actor));
            var preTurnSnapshot = ShadowRunner is not null ? committedState.Clone() : null;
            EmitNodeStatus(corrId, actor.Name, "active", $"on {env.MsgType}");
            var sw = Stopwatch.StartNew();

            OrgStepKernel.TurnSession session;
            try
            {
                session = _kernel.BeginTurn(actor, key, committedState, env);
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
                object? effectResult = need.Effect switch
                {
                    EvalJudgeEffect je => await ExecuteJudgeEffectAsync(corrId, actor.Name, je, ct),
                    InvokePreCommitToolEffect te => await ExecutePreCommitToolAsync(corrId, actor.Name, te, ct),
                    InvokeExternFnEffect ee => await ExecuteExternFnAsync(corrId, actor.Name, ee, ct),
                    _ => throw new NotSupportedException($"Unknown pre-commit effect: {need.Effect}")
                };
                effectResults.Add(effectResult);
                step = session.Resume(need.ContinuationId, effectResult);
            }

            sw.Stop();
            ReplayRecorder?.RecordActorTurn(env, effectResults);
            if (ShadowRunner is not null && preTurnSnapshot is not null)
            {
                var shadowRec = ShadowRunner.EvaluateTurn(_bundle.LawSha256, actor.Name, key, preTurnSnapshot, env, effectResults, step);
                if (shadowRec is not null && shadowRec.Diverged)
                    RecordFlight(corrId, $"Shadow:{actor.Name}[{key}]", "SHADOW_DIVERGED", $"primary={shadowRec.PrimaryOutcome} shadow={shadowRec.ShadowOutcome}");
            }
            turnActivity?.SetTag("org.outcome", step.GetType().Name);

            switch (step)
            {
                case DuplicateEnvelopeIgnored dup:
                    EmitNodeStatus(corrId, actor.Name, "idle", "dedup-ignored");
                    RecordFlight(corrId, $"{actor.Name}[{key}]", "ACTOR_DEDUP", $"ignored duplicate envelope {dup.EnvelopeId}");
                    break;

                case GuardBlocked gb:
                    EmitNodeStatus(corrId, actor.Name, "blocked", "guard-blocked");
                    RecordFlight(corrId, $"{actor.Name}[{key}]", "ACTOR_GUARD_BLOCK", gb.Detail, sw.ElapsedMilliseconds);
                    break;

                case Stashed stashed:
                    _actorStates[actor.Name][key] = stashed.UpdatedState;
                    await ActorStore.SaveAsync(actor.Name, key, stashed.UpdatedState, [], corrId, ct);
                    EmitNodeStatus(corrId, actor.Name, "waiting_human", $"stashed {env.MsgType}");
                    RecordFlight(corrId, $"{actor.Name}[{key}]", "ACTOR_STASHED", stashed.Detail, sw.ElapsedMilliseconds);
                    break;

                case ContractViolation cv:
                    EmitNodeStatus(corrId, actor.Name, "error", cv.Code);
                    RecordFlight(corrId, $"{actor.Name}[{key}]", "CONTRACT_VIOLATION", $"{cv.Code}: {cv.Detail}", sw.ElapsedMilliseconds);
                    throw new OrgSecurityViolationException($"{cv.Code}: {cv.Detail}");

                case Committed committed:
                    foreach (var dt in committed.DecisionsEvaluated)
                    {
                        EmitPacket(corrId, actor.Name, dt.DecisionName, "decide", "decide");
                        EmitNodeStatus(corrId, dt.DecisionName, "success", $"=> {dt.ResultSummary}");
                        RecordFlight(corrId, $"Decision:{dt.DecisionName}", "DECISION_EVAL", $"=> {dt.ResultSummary}");
                    }

                    // Phase 2A: persist committed state + pending outbox BEFORE flushing irreversible effects
                    _actorStates[actor.Name][key] = committed.NewState;
                    await ActorStore.SaveAsync(actor.Name, key, committed.NewState, committed.Outbox, corrId, ct);
                    EmitSignal("actor_state", corrId, new { actorName = actor.Name, key, state = committed.NewState.SnapshotForSerialization() });

                    // Phase 2B: flush post-commit outbox, then clear pending outbox on completion
                    await FlushOutboxAsync(corrId, actor, key, committed.NewState, committed.Outbox, ct);
                    await ActorStore.ClearPendingOutboxAsync(actor.Name, key, committed.NewState, corrId, ct);

                    foreach (var replayEnv in committed.UnstashedToReplay)
                    {
                        EnqueueForCorrelation(replayEnv);
                        RecordFlight(corrId, $"{actor.Name}[{key}]", "ACTOR_UNSTASH_REPLAY", $"re-queued {replayEnv.MsgType}");
                    }

                    EmitNodeStatus(corrId, actor.Name, "idle", $"{sw.ElapsedMilliseconds}ms");
                    RecordFlight(corrId, $"{actor.Name}[{key}]", "ACTOR_TURN", $"on {env.MsgType} from {env.Sender}", sw.ElapsedMilliseconds);
                    break;
            }
        }
        finally
        {
            lockObj.Release();
        }
    }

    private async Task<object?> ExecuteJudgeEffectAsync(string corrId, string actorName, EvalJudgeEffect je, CancellationToken ct)
    {
        var jdecl = _judges[je.JudgeName];
        using var activity = OrgTelemetry.Source.StartActivity("org.judge");
        activity?.SetTag("org.name", _spec.Name);
        activity?.SetTag("org.correlation_id", corrId);
        activity?.SetTag("org.actor", actorName);
        activity?.SetTag("org.judge", jdecl.Name);
        EmitPacket(corrId, actorName, jdecl.Name, "judge", "judge");
        EmitNodeStatus(corrId, jdecl.Name, "active", "evaluating logprobs...");
        var jRes = await _judgeDriver.EvaluateAsync(jdecl, je.Evidence, ct);
        activity?.SetTag("org.latency_ms", jRes.LatencyMs);
        activity?.SetTag("org.summary", jRes.RawTelemetrySummary);
        EmitPacket(corrId, jdecl.Name, actorName, $"{jRes.LatencyMs}ms", "judge");
        EmitNodeStatus(corrId, jdecl.Name, "success", jRes.RawTelemetrySummary);
        RecordFlight(corrId, $"Judge:{jdecl.Name}", "JUDGE_EVAL",
            jRes.RawTelemetrySummary, jRes.LatencyMs, jRes.InputTokens, jRes.OutputTokens);
        return jRes.JudgmentValue;
    }

    private async Task<object?> ExecutePreCommitToolAsync(string corrId, string actorName, InvokePreCommitToolEffect te, CancellationToken ct)
    {
        if (!_tools.TryGetValue(te.ToolName, out var tool))
            throw new InvalidOperationException($"Missing Plane 3 tool adapter for '{te.ToolName}'.");

        EmitPacket(corrId, actorName, te.ToolName, te.OpName, "tool");
        EmitNodeStatus(corrId, te.ToolName, "active", te.OpName);
        var sw = Stopwatch.StartNew();
        var ctx = new OrgCallContext(corrId, actorName);
        var res = await tool.InvokeAsync(te.OpName, ctx, te.NamedArgs, ct);
        sw.Stop();

        var isFail = res?.ToString()?.StartsWith("Failed", StringComparison.OrdinalIgnoreCase) == true;
        EmitPacket(corrId, te.ToolName, actorName, isFail ? "Failed" : "OK", "tool");
        EmitNodeStatus(corrId, te.ToolName, isFail ? "error" : "success", isFail ? "Failed" : $"{te.OpName} ({sw.ElapsedMilliseconds}ms)");
        RecordFlight(corrId, $"Tool:{te.ToolName}.{te.OpName}", "ACTOR_TOOL_CALL",
            $"caller={actorName} => {res}", sw.ElapsedMilliseconds);
        return res;
    }

    private async Task<object?> ExecuteExternFnAsync(string corrId, string actorName, InvokeExternFnEffect ee, CancellationToken ct)
    {
        if (_externDispatcher is null)
            throw new InvalidOperationException($"Actor '{actorName}' invoked extern fn '{ee.ExternDecl.Name}' but no Plane 3 extern dispatcher was registered.");

        var sw = Stopwatch.StartNew();
        var ctx = new OrgCallContext(corrId, actorName);
        var res = await _externDispatcher.InvokeAsync(ee.ExternDecl.Name, ctx, ee.NamedArgs, ct);
        sw.Stop();
        RecordFlight(corrId, $"Extern:{ee.ExternDecl.Name}", "EXTERN_FN_CALL", $"=> {res}", sw.ElapsedMilliseconds);
        return res;
    }

    private async Task FlushOutboxAsync(
        string corrId,
        ActorDecl actor,
        string key,
        ActorInstanceState committedState,
        IReadOnlyList<OutboxEffect> outbox,
        CancellationToken ct)
    {
        foreach (var eff in outbox)
        {
            switch (eff)
            {
                case InvokeIrreversibleToolOutbox irr:
                    using (var outboxActivity = OrgTelemetry.Source.StartActivity("org.outbox"))
                    {
                        outboxActivity?.SetTag("org.name", _spec.Name);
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
                        var ctx = new OrgCallContext(corrId, actor.Name, IdempotencyKey: irr.IdempotencyKey);
                        var res = await tool.InvokeAsync(irr.OpName, ctx, irr.NamedArgs, ct);
                        sw.Stop();
                        EmitPacket(corrId, irr.ToolName, actor.Name, "OK", "tool");
                        EmitNodeStatus(corrId, irr.ToolName, "success", $"{irr.OpName} ({sw.ElapsedMilliseconds}ms)");
                        RecordFlight(corrId, $"Tool:{irr.ToolName}.{irr.OpName}", "OUTBOX_IRREVERSIBLE_CALL",
                            $"idem={irr.IdempotencyKey} => {res}", sw.ElapsedMilliseconds);
                    }
                    break;

                case AppendMemoryOutbox am:
                    EmitPacket(corrId, actor.Name, am.MemoryName, "append", "memory");
                    Memory.AppendDirect(actor.Name, actor.MemoryGroups, am.MemoryName, am.Entry);
                    BroadcastMemorySnapshot(am.MemoryName, corrId);
                    EmitNodeStatus(corrId, am.MemoryName, "success", $"appended ({Memory.PeekCanonical(am.MemoryName).Count})");
                    RecordFlight(corrId, $"Memory:{am.MemoryName}", "MEMORY_APPEND", am.Entry);
                    break;

                case CurateMemoryOutbox cm:
                    EmitPacket(corrId, actor.Name, cm.MemoryName, "curate", "memory");
                    var promoted = Memory.CurateDirect(actor.Name, actor.MemoryGroups, cm.MemoryName, cm.Entry);
                    BroadcastMemorySnapshot(cm.MemoryName, corrId);
                    EmitNodeStatus(corrId, cm.MemoryName, "success", $"curated ({promoted})");
                    RecordFlight(corrId, $"Memory:{cm.MemoryName}", "MEMORY_CURATED", $"promoted={promoted} entry={cm.Entry}");
                    break;

                case EmitMessageOutbox em:
                    EmitPacket(corrId, actor.Name, em.Target, em.MsgType, "message");
                    EnqueueForCorrelation(new OrgEnvelope(
                        EnvelopeId: $"env_{Guid.NewGuid():N}"[..16],
                        CorrelationId: corrId,
                        Sender: actor.Name,
                        Target: em.Target,
                        MsgType: em.MsgType,
                        Payload: em.Payload));
                    break;

                case RequestApprovalOutbox ra:
                    using (var gateActivity = OrgTelemetry.Source.StartActivity("org.human_gate"))
                    {
                        gateActivity?.SetTag("org.name", _spec.Name);
                        gateActivity?.SetTag("org.correlation_id", corrId);
                        gateActivity?.SetTag("org.actor", actor.Name);
                        gateActivity?.SetTag("org.role", ra.RoleName);
                        gateActivity?.SetTag("org.bound_hash", ra.BoundHash);
                        EmitPacket(corrId, actor.Name, ra.RoleName, $"approve? ({ra.BoundHash})", "governance");
                        EmitNodeStatus(corrId, ra.RoleName, "waiting_human", $"Awaiting sign-off ({ra.BoundHash})");
                        EmitNodeStatus(corrId, actor.Name, "waiting_human", $"Paused on {ra.RoleName}");
                        RecordFlight(corrId, $"HumanGate:{ra.RoleName}", "APPROVAL_REQUESTED", $"actor={actor.Name}[{key}] hash={ra.BoundHash}");

                        var decision = await _approvalHandler.RequestApprovalAsync(
                            new HumanApprovalRequest(corrId, actor.Name, ra.RoleName, ra.BoundHash, committedState.SnapshotForSerialization()), ct);
                        gateActivity?.SetTag("org.approved", decision.Approved);
                        gateActivity?.SetTag("org.principal", decision.PrincipalId);

                        EmitNodeStatus(corrId, ra.RoleName, decision.Approved ? "success" : "error",
                            decision.Approved ? $"Approved ({ra.BoundHash})" : "Rejected");
                        RecordFlight(corrId, $"Role:{ra.RoleName}", decision.Approved ? "APPROVAL_GRANTED" : "APPROVAL_REJECTED",
                            $"by={decision.PrincipalId} reason={decision.Reason}");

                        if (decision.Approved)
                        {
                            EmitPacket(corrId, ra.RoleName, actor.Name, "ApprovalGranted", "governance");
                            EnqueueForCorrelation(new OrgEnvelope(
                                EnvelopeId: $"env_{Guid.NewGuid():N}"[..16],
                                CorrelationId: corrId,
                                Sender: ra.RoleName,
                                Target: actor.Name,
                                MsgType: "ApprovalGranted",
                                Payload: new Dictionary<string, object?>(StringComparer.Ordinal)
                                {
                                    [actor.KeyBy?.Name ?? "task_id"] = key,
                                    ["role"] = ra.RoleName,
                                    ["payload_hash"] = ra.BoundHash
                                }));
                        }
                        else
                        {
                            lock (_escalations) _escalations.Add($"{ra.RoleName}:{key}:Rejected({decision.Reason})");
                        }
                    }
                    break;

                case EscalateOutbox esc:
                    lock (_escalations) _escalations.Add($"{esc.RoleName}:{key}:{esc.Reason}");
                    EmitPacket(corrId, actor.Name, esc.RoleName, "ESCALATE", "governance");
                    EmitNodeStatus(corrId, esc.RoleName, "waiting_human", esc.Reason);
                    RecordFlight(corrId, $"Escalate:{esc.RoleName}", "ESCALATED", esc.Reason);
                    break;
            }
        }
    }

    private async Task DispatchToAgentAsync(
        string corrId,
        string sender,
        AgentDecl agent,
        string msgType,
        IReadOnlyDictionary<string, object?> payload,
        CancellationToken ct)
    {
        if (!agent.Receives.Contains(msgType))
            throw new OrgSecurityViolationException(
                $"OrgFabric Routing ACL Deny: Agent '{agent.Name}' does not accept message '{msgType}'.");

        if (!_config.ModelTiers.TryGetValue(agent.ModelTier, out var tierBinding))
            throw new InvalidOperationException($"Missing ModelTier binding for '{agent.ModelTier}'.");
        var deployment = tierBinding.Deployment;

        bool emittedValidMessage = false;
        int toolCallsUsed = 0;

        var aiTools = BuildAgentCapabilityTools(corrId, agent, () => emittedValidMessage = true, () => toolCallsUsed++);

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
        using var copilotBudgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CopilotSessionBudgetTracker? copilotBudget = null;

        IChatClient WrapWithCompaction(IChatClient client)
        {
            if (compactionPolicy is null || string.Equals(compactionPolicy.Strategy, "none", StringComparison.OrdinalIgnoreCase))
                return client;

            IChatClient? summarizerClient = null;
            if (!string.IsNullOrWhiteSpace(compactionPolicy.SummarizerTier)
                && _openAiClient is not null
                && _config.ModelTiers.TryGetValue(compactionPolicy.SummarizerTier, out var sumTier))
            {
                summarizerClient = _openAiClient.GetChatClient(sumTier.Deployment).AsIChatClient();
            }

            return new CompactingChatClient(
                client,
                agent.Name,
                compactionPolicy,
                summarizerClient,
                ThreadCompactor,
                detail => RecordFlight(corrId, $"Compactor:{agent.Name}", "THREAD_COMPACTED", detail));
        }

        AIAgent mafAgent;
        if (_externalAgents.TryGetValue(agent.Name, out var customFactory))
        {
            IChatClient? guardedClient = _openAiClient is not null
                ? WrapWithCompaction(new OrgHarnessEnforcingChatClient(_openAiClient.GetChatClient(deployment).AsIChatClient(), agent.Name, agent.MaxTurns, maxTotalTokens))
                : null;
            var shell = new AgentCapabilityShell(
                agent.Name, corrId, agent.MaxTurns, agent.EscalatesToRole, instructions,
                aiTools, guardedClient);
            mafAgent = customFactory(shell);
        }
        else if (string.Equals(tierBinding.Provider, "copilot_sdk", StringComparison.OrdinalIgnoreCase))
        {
            (mafAgent, copilotBudget) = await _copilotHost.CreateAgentAsync(
                agent, tierBinding, instructions, aiTools, maxTotalTokens, copilotBudgetCts, compactionPolicy, ct).ConfigureAwait(false);
        }
        else if (string.Equals(tierBinding.Protocol, "responses", StringComparison.OrdinalIgnoreCase))
        {
            var client = _openAiClient ?? throw new InvalidOperationException($"Model tier '{agent.ModelTier}' uses Foundry responses protocol but [foundry].endpoint is empty.");
#pragma warning disable OPENAI001
            mafAgent = client.GetResponsesClient().AsAIAgent(
                instructions: instructions,
                name: agent.Name,
                description: $"AutoOrg agent {agent.Name}",
                model: deployment,
                tools: aiTools,
                clientFactory: inner => WrapWithCompaction(new OrgHarnessEnforcingChatClient(inner, agent.Name, agent.MaxTurns, maxTotalTokens)));
#pragma warning restore OPENAI001
        }
        else
        {
            var client = _openAiClient ?? throw new InvalidOperationException($"Model tier '{agent.ModelTier}' uses Foundry chat_completions protocol but [foundry].endpoint is empty.");
            IChatClient guardedChatClient = WrapWithCompaction(new OrgHarnessEnforcingChatClient(
                client.GetChatClient(deployment).AsIChatClient(), agent.Name, agent.MaxTurns, maxTotalTokens));
            mafAgent = new ChatClientAgent(
                chatClient: guardedChatClient,
                instructions: instructions,
                name: agent.Name,
                description: $"AutoOrg agent {agent.Name}",
                tools: aiTools);
        }

        string userPrompt = $"Inbound Message `{msgType}` from `{sender}`:\n{JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true })}";

        // Conversation Thread Management:
        //   - No `thread_by(...)` -> fresh isolated conversation every activation
        //   - `thread_by(field)`  -> loads & resumes persisted MAF `AgentSession` keyed by `(agent.Name, payload[field])`!
        string? threadKey = null;
        SemaphoreSlim? threadLock = null;
        if (!string.IsNullOrWhiteSpace(agent.ThreadByField))
        {
            threadKey = payload.TryGetValue(agent.ThreadByField, out var tv) && tv is not null && !string.IsNullOrWhiteSpace(tv.ToString())
                ? tv.ToString()!
                : corrId;
            threadLock = _threadLocks.GetOrAdd($"{agent.Name}::{threadKey}", _ => new SemaphoreSlim(1, 1));
            await threadLock.WaitAsync(ct);
        }

        string threadNote = "fresh";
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
        string? harnessCeilReason = null;
        try
        {
            AgentSession? session = null;
            if (threadKey is not null)
            {
                var saved = await Threads.LoadAsync(agent.Name, threadKey, ct);
                if (saved is not null)
                {
                    try
                    {
                        session = await mafAgent.DeserializeSessionAsync(saved.Value, cancellationToken: ct);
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

            var runCt = copilotBudget is not null ? copilotBudgetCts.Token : ct;
            var response = session is not null
                ? await mafAgent.RunAsync(userPrompt, session, cancellationToken: runCt)
                : await mafAgent.RunAsync(userPrompt, cancellationToken: runCt);

            inTokens = (int)(response.Usage?.InputTokenCount ?? copilotBudget?.InputTokens ?? 0);
            outTokens = (int)(response.Usage?.OutputTokenCount ?? copilotBudget?.OutputTokens ?? 0);
            if (copilotBudget?.ExceededReason is string exceededAfterRun)
                harnessCeilReason = exceededAfterRun;

            if (threadKey is not null && session is not null)
            {
                var serialized = await mafAgent.SerializeSessionAsync(session, cancellationToken: ct);
                await Threads.SaveAsync(agent.Name, threadKey, serialized, ct);
            }
        }
        catch (OrgHarnessBudgetExceededException hex)
        {
            harnessCeilReason = hex.Reason;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && copilotBudget?.ExceededReason is string exceededCancel)
        {
            harnessCeilReason = exceededCancel;
            inTokens = (int)copilotBudget.InputTokens;
            outTokens = (int)copilotBudget.OutputTokens;
        }
        finally
        {
            if (mafAgent is IAsyncDisposable asyncDisposableAgent)
            {
                try { await asyncDisposableAgent.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            threadLock?.Release();
        }
        sw.Stop();

        EmitNodeStatus(corrId, agent.Name, emittedValidMessage ? "success" : "error",
            harnessCeilReason is not null
                ? $"HARD CAP: {harnessCeilReason}"
                : $"{sw.ElapsedMilliseconds / 1000.0:F1}s · {inTokens + outTokens:N0} tok");
        RecordFlight(corrId, $"Agent:{agent.Name}({deployment})", "AGENT_RUN",
            $"on {msgType} [thread={threadNote}, toolCalls={toolCallsUsed}, emitted={emittedValidMessage}{(harnessCeilReason is not null ? $", cap={harnessCeilReason}" : "")}]",
            sw.ElapsedMilliseconds, inTokens, outTokens);

        if (!emittedValidMessage)
        {
            var reasonTag = harnessCeilReason ?? "AgentDidNotEmit";
            lock (_escalations) _escalations.Add($"{agent.EscalatesToRole}:{corrId}:{reasonTag}");
            EmitPacket(corrId, agent.Name, agent.EscalatesToRole, "MAX_TURNS_ESCALATE", "governance");
            EmitNodeStatus(corrId, agent.EscalatesToRole, "waiting_human", $"Escalated from {agent.Name}");
            RecordFlight(corrId, $"Harness:{agent.Name}", "MAX_TURNS_ESCALATE",
                $"Deterministic harness escalation ({reasonTag}) -> {agent.EscalatesToRole}");
        }
    }

    private IList<AITool> BuildAgentCapabilityTools(
        string corrId,
        AgentDecl agent,
        Action markEmitted,
        Action countCall)
    {
        var list = new List<AITool>();

        // 1. Typed `emit_<Msg>_to_<Target>` tools
        foreach (var route in agent.Emits)
        {
            var mdecl = _messages[route.MsgType];
            foreach (var target in route.Targets)
            {
                var props = mdecl.Fields.ToDictionary(
                    f => f.Name,
                    f => (object)new { type = MapJsonType(f.TypeName), description = $"{f.Name} ({f.TypeName})" });

                var schema = JsonSerializer.SerializeToElement(new
                {
                    type = "object",
                    properties = props,
                    required = mdecl.Fields.Select(f => f.Name).ToArray(),
                    additionalProperties = false
                });

                list.Add(new OrgDynamicAIFunction(
                    name: $"emit_{route.MsgType}_to_{target}",
                    description: $"Emit typed message '{route.MsgType}' to '{target}'.",
                    schema: schema,
                    handler: (args, _) =>
                    {
                        countCall();
                        var outMap = new Dictionary<string, object?>(StringComparer.Ordinal);
                        foreach (var f in mdecl.Fields)
                            outMap[f.Name] = ExtractArg(args, f.Name, f.TypeName);
                        EnqueueForCorrelation(new OrgEnvelope(
                            EnvelopeId: $"env_{Guid.NewGuid():N}"[..16],
                            CorrelationId: corrId,
                            Sender: agent.Name,
                            Target: target,
                            MsgType: route.MsgType,
                            Payload: outMap));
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
            var dec = _decisions[decName];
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
                    var res = ExprEvaluator.EvaluateDecision(dec, dEnv, _config.TunableOverrides);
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

                if (canRead && _spec.Memories.FirstOrDefault(m => m.Name == storeName)?.Kind == MemoryKind.Semantic)
                {
                    var qSchema = JsonSerializer.SerializeToElement(new
                    {
                        type = "object",
                        properties = new { query = new { type = "string", description = "Semantic search query" } },
                        required = new[] { "query" },
                        additionalProperties = false
                    });
                    list.Add(new OrgDynamicAIFunction(
                        name: $"query_memory_{storeName}",
                        description: $"Run semantic vector similarity search over shared memory '{storeName}'.",
                        schema: qSchema,
                        handler: (args, _) =>
                        {
                            countCall();
                            var q = ExtractArg(args, "query", "Str")?.ToString() ?? "";
                            var hits = Memory.QueryCanonical(agent.Name, [mgb], storeName, q, topK: 3);
                            EmitPacket(corrId, storeName, agent.Name, $"search ({hits.Count})", "memory");
                            RecordFlight(corrId, $"Memory:{storeName}", "MEMORY_SEARCH", $"q='{q}' -> {hits.Count} hits");
                            return ValueTask.FromResult<object?>(string.Join("\n", hits));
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
                        EmitNodeStatus(corrId, storeName, "waiting_human", $"Staged ({Memory.PeekStaged(storeName).Count})");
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
                    p => (object)new { type = MapJsonType(p.TypeName), description = $"{p.Name} ({p.TypeName})" });

                var schema = JsonSerializer.SerializeToElement(new
                {
                    type = "object",
                    properties = props,
                    required = opDecl.Params.Select(p => p.Name).ToArray(),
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
                            namedArgs[p.Name] = ExtractArg(args, p.Name, p.TypeName);

                        EmitPacket(corrId, agent.Name, tb.ToolName, opDecl.Name, "tool");
                        EmitNodeStatus(corrId, tb.ToolName, "active", $"{opDecl.Name} ({agent.Name})");
                        var swOp = Stopwatch.StartNew();
                        var ctx = new OrgCallContext(corrId, agent.Name);
                        var res = await adapter.InvokeAsync(opDecl.Name, ctx, namedArgs, token);
                        swOp.Stop();
                        EmitPacket(corrId, tb.ToolName, agent.Name, $"{opDecl.Name} done", "tool");
                        EmitNodeStatus(corrId, tb.ToolName, "idle", $"{opDecl.Name} ({swOp.ElapsedMilliseconds}ms)");
                        RecordFlight(corrId, $"Tool:{tb.ToolName}.{opDecl.Name}", "AGENT_TOOL_CALL",
                            $"caller={agent.Name} ({swOp.ElapsedMilliseconds}ms)", swOp.ElapsedMilliseconds);
                        return res?.ToString() ?? "OK";
                    }));
            }
        }

        return list;
    }

    private static string MapJsonType(string aorgType) => aorgType switch
    {
        "Int" => "integer",
        "Bool" => "boolean",
        "Float" => "number",
        _ => "string"
    };

    private static object? ExtractArg(AIFunctionArguments args, string name, string aorgType)
    {
        if (!args.TryGetValue(name, out var raw) || raw is null) return null;
        if (raw is JsonElement je)
        {
            return aorgType switch
            {
                "Int" => je.ValueKind == JsonValueKind.Number ? je.GetInt32() : int.Parse(je.GetString() ?? "0"),
                "Bool" => je.ValueKind == JsonValueKind.True || (je.ValueKind == JsonValueKind.String && bool.Parse(je.GetString()!)),
                "Float" => je.ValueKind == JsonValueKind.Number ? je.GetDouble() : double.Parse(je.GetString() ?? "0"),
                _ => je.ValueKind == JsonValueKind.String ? je.GetString() : je.GetRawText()
            };
        }
        return aorgType switch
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
            var s = kv.Value?.ToString() ?? "null";
            return $"{kv.Key}={(s.Length > 36 ? s[..36] + "..." : s)}";
        }));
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
