using System.Diagnostics.CodeAnalysis;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public class OrgSecurityViolationException(string message) : Exception(message);

/// <summary>The active bundle does not grant this principal the memory access it asked for.</summary>
public sealed class MemoryAccessDeniedException(string message) : OrgSecurityViolationException(message);

/// <summary>A denied tool call is a permanent budget refusal, including during post-commit delivery.</summary>
public sealed class ToolBudgetExceededException(string message) : OrgSecurityViolationException(message);

/// <summary>
/// Raised when an actor turn or host requires a runtime binding or capability (such as a judge decision tier,
/// model driver, tool adapter, or extern binding) that is not configured.
/// Treated as a permanent failure by ingress dispatchers rather than a transient error to retry.
/// </summary>
public sealed class OrgConfigurationException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);

/// <summary>
/// Framework-agnostic engine surface consumed by `OrgHttpIngressServer` and `WebhookEgressDispatcher`,
/// allowing any .NET runtime target (MAF/Foundry, Orleans, Google ADK, custom) to reuse turnkey HTTP ingress and HMAC egress.
/// </summary>
public interface IOrgIngressEngine
{
    OrgBundle ActiveBundle { get; }
    event Action<ExternalOutputEvent>? OnExternalOutput;
    /// <summary>Awaited delivery handlers; failures keep the source batch pending. Observers belong on OnExternalOutput.</summary>
    event Func<ExternalOutputEvent, CancellationToken, Task>? DeliverExternalOutput;
    /// <summary>
    /// Submits an external envelope. <paramref name="ingressRoot"/> marks the root of a public ingress request so the
    /// engine applies `[ingress] max_waiters_per_key` to it; internal deliveries leave it false.
    /// </summary>
    Task SubmitExternalAsync(
        string correlationId,
        string externalSender,
        string target,
        string msgType,
        Dictionary<string, object?> payload,
        string? envelopeId = null,
        CancellationToken ct = default,
        bool receiverCommitOnly = false,
        bool ingressRoot = false);

    /// <summary>`[ingress]` admission control for this engine's org scope, or null when the engine has none.</summary>
    IngressAdmissionController? IngressAdmission => null;

    /// <summary>
    /// Runs <paramref name="envelope"/> up to its durable receiver point and returns there (`docs/server.md`, "Durable
    /// ingress inbox"): a stateful actor's commit (or a terminal duplicate/guard/stash outcome), with its outbox batch in
    /// <see cref="IngressHandoff.Pending"/>; for agents and stateless actors, the end of the local drain. Deliver the
    /// pending batches with <see cref="DeliverPendingAsync"/>; they are already durable, so the stale-batch reaper also
    /// finishes them after a crash. Throws <see cref="OrgSecurityViolationException"/> for non-retryable route, contract,
    /// `ensures`, and budget failures.
    /// <para>
    /// When a cluster owner pod runs the root, it answers at its commit and drains the cascade itself
    /// (<see cref="IngressHandoff.CascadeOnOwner"/>). <paramref name="awaitForwardedCascade"/> instead makes every
    /// forwarded hop answer only after the owner's whole cascade finished, so returning means the cascade is done.
    /// </para>
    /// </summary>
    async Task<IngressHandoff> SubmitExternalWithHandoffAsync(OrgEnvelope envelope, CancellationToken ct = default, bool awaitForwardedCascade = false)
    {
        await SubmitExternalAsync(envelope.CorrelationId, envelope.Sender, envelope.Target, envelope.MsgType,
            new Dictionary<string, object?>(envelope.Payload, StringComparer.Ordinal), envelope.EnvelopeId, ct).ConfigureAwait(false);
        return new IngressHandoff(InboxOutcome.Committed, [], "");
    }

    /// <summary>
    /// Delivers the batches a handoff left pending, with the same leases the outbox always uses.
    /// <paramref name="awaitForwardedCascade"/> waits for hops forwarded to other pods to drain there too. Returns false
    /// when a batch was skipped because another deliverer holds or took its lease: the cascade may not be finished.
    /// </summary>
    Task<bool> DeliverPendingAsync(IngressHandoff handoff, CancellationToken ct = default, bool awaitForwardedCascade = false) => Task.FromResult(true);

    /// <summary>Replays every persisted undelivered outbox batch (startup recovery), when the engine has an outbox.</summary>
    Task<int> RecoverPendingOutboxesAsync(CancellationToken ct = default) => Task.FromResult(0);

    /// <summary>Redelivers outbox batches pending longer than <paramref name="minAge"/> (the stale-batch reaper), when the engine has an outbox.</summary>
    Task<int> RecoverStaleDistributedOutboxesAsync(TimeSpan minAge, CancellationToken ct = default) => Task.FromResult(0);

    /// <summary>Records an `INGRESS_*` flight event for the durable inbox.</summary>
    void RecordIngressEvent(string correlationId, string kind, string detail) { }
}

/// <summary>
/// Result of <see cref="IOrgIngressEngine.SubmitExternalWithHandoffAsync"/>: the root's outcome (<see cref="InboxOutcome"/>)
/// and its not-yet-delivered descendants. <see cref="CascadeOnOwner"/> is true when another pod committed the root and
/// answered before its cascade finished; that owner delivers the cascade and completes the inbox entry.
/// <see cref="RootEnvelopeId"/> attributes the cascade's External outputs to its inbox entry. <see cref="Incomplete"/> is
/// true when work of this cascade is known to be left to another deliverer (a skipped batch, or a redelivered root whose
/// original delivery still has batches pending), so its outputs cannot be claimed complete.
/// </summary>
public sealed record IngressHandoff(
    string Outcome,
    IReadOnlyList<(ActorDecl Actor, string Key, ActorDeliveryBatch Batch)> Pending,
    string ExecutedPod,
    bool CascadeOnOwner = false,
    string? RootEnvelopeId = null,
    bool Incomplete = false);

/// <summary>The active bundle has no shared store with this name.</summary>
public sealed class UnknownMemoryStoreException(string storeName) : KeyNotFoundException($"Unknown memory store '{storeName}'.");

/// <summary>What a shared store holds right now.</summary>
public sealed record MemoryStoreView(
    IReadOnlyList<string> Canonical,
    IReadOnlyList<(string ProposedBy, string Entry)> Staged,
    bool SupportsConditionalCuration);

/// <summary>
/// Mediates every memory access. The active bundle decides at the moment of each access, whichever bundle the caller's
/// work began under.
/// </summary>
public sealed class ScopedMemoryBroker
{
    private readonly IReadOnlyDictionary<string, MemoryBindingEntry>? _bindings;
    private readonly string _baseDirectory;
    private readonly Func<string, string, float[]?>? _embedder;
    private readonly RuntimeProviders? _plugins;
    private volatile Snapshot _active;
    /// <summary>Backends out of use whose last operation may still be running. Only upgrades touch this.</summary>
    private List<OpenBackend> _retired = [];

    public ScopedMemoryBroker(
        OrgSpec spec,
        IReadOnlyDictionary<string, MemoryBindingEntry>? memoryBindings = null,
        string? baseDirectory = null,
        Func<string, string, float[]?>? embedder = null)
        : this(spec, memoryBindings, baseDirectory, embedder, null) { }

    public ScopedMemoryBroker(
        OrgSpec spec,
        IReadOnlyDictionary<string, MemoryBindingEntry>? memoryBindings,
        string? baseDirectory,
        Func<string, string, float[]?>? embedder, RuntimeProviders? plugins)
    {
        _plugins = plugins;
        _bindings = memoryBindings;
        _baseDirectory = baseDirectory ?? Directory.GetCurrentDirectory();
        _embedder = embedder;
        _active = Snapshot.Empty;
        using var initial = PrepareUpgrade(spec);
        initial.Activate();
    }

    /// <summary>
    /// Opens the stores that <paramref name="next"/> adds, and changes nothing else until <see cref="Upgrade.Activate"/>.
    /// Throws without a trace when one can't be opened. Prepare one upgrade at a time.
    /// </summary>
    public Upgrade PrepareUpgrade(OrgSpec next)
    {
        var active = _active;
        var opened = new List<Store>();
        Store Open(IReadOnlyDictionary<string, Store> current, string name, MemoryKind kind)
        {
            if (current.TryGetValue(name, out var kept) && kept.Kind == kind) return kept;
            MemoryBindingEntry? binding = null;
            _bindings?.TryGetValue(name, out binding);
            var instance = MemoryBackendFactory.Create(binding?.StoreName ?? name, kind, binding, _baseDirectory, _embedder, _plugins);
            // A plugin may give several stores the same instance, which then closes with the last of them.
            // It may also give back one that an earlier upgrade retired and that is still busy.
            var store = new Store(active.Stores.Concat(opened).Select(s => s.Backend).Concat(_retired)
                .FirstOrDefault(b => ReferenceEquals(b.Instance, instance) && b.TryKeep()) ?? new OpenBackend(instance), kind);
            opened.Add(store);
            return store;
        }

        try
        {
            return new Upgrade(this, new Snapshot(
                new MemoryGrants(next),
                next.Memories.ToDictionary(m => m.Name, m => Open(active.Shared, m.Name, m.Kind), StringComparer.Ordinal),
                next.Agents.SelectMany(agent => agent.PrivateMemoryDecls, (agent, memory) => (Name: $"{agent.Name}.{memory.Name}", memory.Kind))
                    .ToDictionary(m => m.Name, m => Open(active.Private, m.Name, m.Kind), StringComparer.Ordinal)), opened);
        }
        catch
        {
            Retire(opened, active);
            throw;
        }
    }

    /// <summary>The store's backend. It bypasses the grants, and an upgrade that removes the store closes it.</summary>
    public IMemoryStoreBackend GetSharedBackend(string storeName) => FindShared(_active, storeName).Backend.Instance;

    /// <inheritdoc cref="GetSharedBackend"/>
    public bool TryGetSharedBackend(string storeName, [NotNullWhen(true)] out IMemoryStoreBackend? backend)
        => (backend = _active.Shared.GetValueOrDefault(storeName)?.Backend.Instance) is not null;

    /// <inheritdoc cref="GetSharedBackend"/>
    public IMemoryStoreBackend GetPrivateBackend(string ownerAgent, string storeName) => _active.Private[$"{ownerAgent}.{storeName}"].Backend.Instance;

    public void SeedCanonical(string storeName, params string[] entries)
        => UseShared(storeName, backend =>
        {
            foreach (var e in entries) backend.WriteOrAppend(null, e, "seed");
        });

    public void SeedKeyValue(string storeName, string key, string value)
        => UseShared(storeName, backend => backend.WriteOrAppend(key, value, "seed"));

    public IReadOnlyList<string> ReadCanonical(string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName)
        => UseGranted(caller, bindings, storeName, "read", backend => backend.ReadAll());

    public IReadOnlyList<string> QueryCanonical(string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName, string query, int topK = 5)
        => UseGranted(caller, bindings, storeName, "read", backend => backend.Query(query, topK));

    public IReadOnlyList<string> QueryGraphFiltered(
        string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName,
        string? query, string? kind = null, string? tag = null, int topK = 5)
        => UseGranted(caller, bindings, storeName, "read",
            backend => Require<IGraphTraversalCapability>(backend, storeName).QueryFiltered(query, kind, tag, topK));

    public IReadOnlyList<GitMemoryGraphNodeResult> GetGraphNeighbors(
        string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName,
        string nodeId, string direction = "both", string? edgeLabel = null, int depth = 1)
        => UseGranted(caller, bindings, storeName, "read",
            backend => Require<IGraphTraversalCapability>(backend, storeName).GetNeighbors(nodeId, direction, edgeLabel, depth));

    public string LinkGraphNodes(
        string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName,
        string fromNodeId, string edgeLabel, string toNodeId)
        => UseGranted(caller, bindings, storeName, "write",
            backend => Require<IGraphMutationCapability>(backend, storeName).LinkNodes(fromNodeId, edgeLabel, toNodeId));

    public string UnlinkGraphNodes(
        string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName,
        string fromNodeId, string edgeLabel, string toNodeId)
        => UseGranted(caller, bindings, storeName, "write",
            backend => Require<IGraphMutationCapability>(backend, storeName).UnlinkNodes(fromNodeId, edgeLabel, toNodeId));

    public (string ReplacementNodeId, string Commit) SupersedeGraphNode(
        string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName,
        string oldNodeId, string newLabel, string newBody, string? sourceUri = null)
        => UseGranted(caller, bindings, storeName, "write",
            backend => Require<IGraphLineageCapability>(backend, storeName).SupersedeNode(oldNodeId, newLabel, newBody, caller, sourceUri));

    public IReadOnlyList<string> ListGraphReviewItems(
        string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName)
        => UseGranted(caller, bindings, storeName, "read",
            backend => Require<IGraphLineageCapability>(backend, storeName).ListReviewItems());

    public void WriteCanonical(string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName, string? key, string content)
        => UseGranted(caller, bindings, storeName, "write", backend => backend.WriteOrAppend(key, content, caller));

    public void Propose(string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName, string content)
        => UseGranted(caller, bindings, storeName, "propose", backend => backend.Propose(content, caller));

    public void AppendDirect(string caller, IEnumerable<string> groupNames, string storeName, string content)
        => UseGranted(caller, groupNames.Select(g => new MemoryGroupBinding(g, null)), storeName, "append",
            backend => backend.WriteOrAppend(null, content, caller));

    public int CurateDirect(string caller, IEnumerable<string> groupNames, string storeName, string entry)
        => UseGranted(caller, groupNames.Select(g => new MemoryGroupBinding(g, null)), storeName, "curate",
            backend => backend.CurateMatchingStaged(entry, caller));

    public int CurateStagedAtIndex(string curatorPrincipal, string storeName, int index, bool promote)
        => UseShared(storeName, backend => backend.CurateStagedAtIndex(index, promote));

    /// <summary>
    /// Curates the proposal at <paramref name="index"/> if it is still <paramref name="expected"/>. False when it isn't, or
    /// when the store can't check that.
    /// </summary>
    public bool TryCurateStagedAtIndex(string storeName, int index, (string ProposedBy, string Entry) expected, bool promote)
        => UseShared(storeName, backend => backend is InMemoryStoreBackend store && store.TryCurateStagedAtIndex(index, expected, promote));

    public IReadOnlyList<string> ReadPrivate(string callerAgent, string ownerAgent, string storeName)
        => UsePrivate(callerAgent, ownerAgent, storeName, "access", backend => backend.ReadAll());

    public void WritePrivate(string callerAgent, string ownerAgent, string storeName, string? key, string content)
        => UsePrivate(callerAgent, ownerAgent, storeName, "mutate", backend =>
        {
            backend.WriteOrAppend(key, content, callerAgent);
            return true;
        });

    public int CurateStagedProposals(string curatorPrincipal, string storeName, Func<string, bool>? filter = null)
        => UseShared(storeName, backend => backend.CurateStaged(filter));

    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged(string storeName)
        => UseShared(storeName, backend => backend.PeekStaged());

    public IReadOnlyList<string> PeekCanonical(string storeName)
        => UseShared(storeName, backend => backend.ReadAll());

    /// <summary>The store's content for an operator's view, or null when the active bundle has no such store.</summary>
    public MemoryStoreView? FindView(string storeName)
        => Use(active => active.Shared.GetValueOrDefault(storeName),
            backend => new MemoryStoreView(backend.ReadAll(), backend.PeekStaged(), backend is InMemoryStoreBackend));

    public void ClearStaged(string storeName)
        => UseShared(storeName, backend => backend.ClearStaged());

    private T UseGranted<T>(
        string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName, string mode, Func<IMemoryStoreBackend, T> operation)
        => Use(active => active.Grants.Allow(caller, bindings, storeName, mode) && active.Shared.TryGetValue(storeName, out var store)
            ? store
            : throw new MemoryAccessDeniedException(
                $"OrgFabric Memory ACL Deny: Principal '{caller}' lacks '{mode}' permission on memory '{storeName}'."), operation)!;

    private void UseGranted(
        string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName, string mode, Action<IMemoryStoreBackend> operation)
        => UseGranted(caller, bindings, storeName, mode, backend =>
        {
            operation(backend);
            return true;
        });

    private T UsePrivate<T>(string callerAgent, string ownerAgent, string storeName, string verb, Func<IMemoryStoreBackend, T> operation)
        => Use(active => string.Equals(callerAgent, ownerAgent, StringComparison.Ordinal)
            && active.Private.TryGetValue($"{ownerAgent}.{storeName}", out var store)
                ? store
                : throw new MemoryAccessDeniedException(
                    $"OrgFabric Private Memory Isolation Deny: '{callerAgent}' cannot {verb} private_memory '{ownerAgent}.{storeName}'."), operation)!;

    private T UseShared<T>(string storeName, Func<IMemoryStoreBackend, T> operation) => Use(active => FindShared(active, storeName), operation)!;

    private void UseShared(string storeName, Action<IMemoryStoreBackend> operation)
        => UseShared(storeName, backend =>
        {
            operation(backend);
            return true;
        });

    private static Store FindShared(Snapshot active, string storeName)
        => active.Shared.GetValueOrDefault(storeName) ?? throw new UnknownMemoryStoreException(storeName);

    private static T Require<T>(IMemoryStoreBackend backend, string storeName) where T : class
        => backend as T ?? throw new NotSupportedException($"Memory store '{storeName}' backend does not opt into {typeof(T).Name}.");

    /// <summary>
    /// Runs one operation on the store that <paramref name="find"/> authorizes. Once an upgrade is active, no operation starts
    /// under the grants before it. One that started already finishes before its store closes.
    /// </summary>
    private T? Use<T>(Func<Snapshot, Store?> find, Func<IMemoryStoreBackend, T> operation)
    {
        while (true)
        {
            var active = _active;
            if (find(active)?.Backend is not { } backend) return default;
            if (!backend.TryEnter()) continue;
            try
            {
                if (ReferenceEquals(active, _active)) return operation(backend.Instance);
            }
            finally { backend.Exit(); }
        }
    }

    /// <summary>Closes the backends that no active store uses any more.</summary>
    private void Retire(IEnumerable<Store> stores, Snapshot active)
    {
        var unused = stores.Select(s => s.Backend).Except(active.Stores.Select(s => s.Backend)).ToList();
        foreach (var backend in unused) backend.Retire();
        _retired = _retired.Union(unused).Where(b => b.IsDraining).ToList();
    }

    /// <summary>The memory of a bundle that isn't active yet. Disposing it without activating closes the stores it opened.</summary>
    public sealed class Upgrade : IDisposable
    {
        private readonly ScopedMemoryBroker _broker;
        private readonly Snapshot _next;
        private IReadOnlyList<Store> _opened;

        internal Upgrade(ScopedMemoryBroker broker, Snapshot next, IReadOnlyList<Store> opened)
            => (_broker, _next, _opened) = (broker, next, opened);

        /// <summary>Puts the bundle's grants and stores in force, then closes the stores it removed. Never fails.</summary>
        public void Activate()
        {
            var previous = _broker._active;
            _broker._active = _next;
            _opened = [];
            _broker.Retire(previous.Stores, _next);
        }

        public void Dispose()
        {
            _broker.Retire(_opened, _broker._active);
            _opened = [];
        }
    }

    internal sealed record Snapshot(
        MemoryGrants Grants, IReadOnlyDictionary<string, Store> Shared, IReadOnlyDictionary<string, Store> Private)
    {
        public static readonly Snapshot Empty = new(
            MemoryGrants.None, new Dictionary<string, Store>(), new Dictionary<string, Store>());

        public IEnumerable<Store> Stores => Shared.Values.Concat(Private.Values);
    }

    internal sealed record Store(OpenBackend Backend, MemoryKind Kind);

    /// <summary>A backend and the operations running on it. It closes once it is retired and the last of them has finished.</summary>
    internal sealed class OpenBackend(IMemoryStoreBackend instance)
    {
        private readonly object _lock = new();
        private int _operations;
        private bool _retired;

        public IMemoryStoreBackend Instance => instance;

        /// <summary>Whether it is retired and waits for its last operation.</summary>
        public bool IsDraining
        {
            get { lock (_lock) return _retired && _operations > 0; }
        }

        /// <summary>Takes a retirement back. False when it has closed already.</summary>
        public bool TryKeep()
        {
            lock (_lock)
            {
                if (_retired && _operations == 0) return false;
                _retired = false;
                return true;
            }
        }

        public bool TryEnter()
        {
            lock (_lock)
            {
                if (_retired) return false;
                _operations++;
                return true;
            }
        }

        public void Exit()
        {
            lock (_lock)
                if (--_operations > 0 || !_retired) return;
            Close();
        }

        public void Retire()
        {
            lock (_lock)
            {
                _retired = true;
                if (_operations > 0) return;
            }
            Close();
        }

        private void Close()
        {
            try
            {
                if (instance is IDisposable disposable) disposable.Dispose();
                else if (instance is IAsyncDisposable asyncDisposable) asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                // The backend is out of use already, so neither the upgrade nor the last operation may fail over it.
                Console.Error.WriteLine($"[autoorg.memory] closing store '{instance.StoreName}' failed: {ex.Message}");
            }
        }
    }
}
