using AutoOrg.Core;

namespace AutoOrg.Runtime;

public class OrgSecurityViolationException(string message) : Exception(message);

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

public sealed class ScopedMemoryBroker
{
    private readonly Dictionary<string, MemoryDecl> _stores;
    private readonly Dictionary<string, MemoryGroupDecl> _groups;
    private readonly Dictionary<string, IMemoryStoreBackend> _sharedBackends = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IMemoryStoreBackend> _privateBackends = new(StringComparer.Ordinal);

    public ScopedMemoryBroker(
        OrgSpec spec,
        IReadOnlyDictionary<string, MemoryBindingEntry>? memoryBindings = null,
        string? baseDirectory = null,
        Func<string, string, float[]?>? embedder = null)
    {
        _stores = spec.Memories.ToDictionary(m => m.Name, StringComparer.Ordinal);
        _groups = spec.MemoryGroups.ToDictionary(g => g.Name, StringComparer.Ordinal);
        var root = baseDirectory ?? Directory.GetCurrentDirectory();

        foreach (var m in spec.Memories)
        {
            MemoryBindingEntry? binding = null;
            memoryBindings?.TryGetValue(m.Name, out binding);
            _sharedBackends[m.Name] = MemoryBackendFactory.Create(m.Name, m.Kind, binding, root, embedder);
        }

        foreach (var ag in spec.Agents)
        {
            foreach (var pm in ag.PrivateMemoryDecls)
            {
                var compositeKey = $"{ag.Name}.{pm.Name}";
                MemoryBindingEntry? binding = null;
                memoryBindings?.TryGetValue(compositeKey, out binding);
                _privateBackends[compositeKey] = MemoryBackendFactory.Create(compositeKey, pm.Kind, binding, root, embedder);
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

    public IReadOnlyList<string> QueryGraphFiltered(
        string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName,
        string? query, string? kind = null, string? tag = null, int topK = 5)
    {
        AssertPermission(caller, bindings, storeName, "read");
        if (_sharedBackends[storeName] is not IGraphTraversalCapability cap)
            throw new NotSupportedException($"Memory store '{storeName}' backend does not opt into IGraphTraversalCapability.");
        return cap.QueryFiltered(query, kind, tag, topK);
    }

    public IReadOnlyList<GitMemoryGraphNodeResult> GetGraphNeighbors(
        string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName,
        string nodeId, string direction = "both", string? edgeLabel = null, int depth = 1)
    {
        AssertPermission(caller, bindings, storeName, "read");
        if (_sharedBackends[storeName] is not IGraphTraversalCapability cap)
            throw new NotSupportedException($"Memory store '{storeName}' backend does not opt into IGraphTraversalCapability.");
        return cap.GetNeighbors(nodeId, direction, edgeLabel, depth);
    }

    public string LinkGraphNodes(
        string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName,
        string fromNodeId, string edgeLabel, string toNodeId)
    {
        AssertPermission(caller, bindings, storeName, "write");
        if (_sharedBackends[storeName] is not IGraphMutationCapability cap)
            throw new NotSupportedException($"Memory store '{storeName}' backend does not opt into IGraphMutationCapability.");
        return cap.LinkNodes(fromNodeId, edgeLabel, toNodeId);
    }

    public string UnlinkGraphNodes(
        string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName,
        string fromNodeId, string edgeLabel, string toNodeId)
    {
        AssertPermission(caller, bindings, storeName, "write");
        if (_sharedBackends[storeName] is not IGraphMutationCapability cap)
            throw new NotSupportedException($"Memory store '{storeName}' backend does not opt into IGraphMutationCapability.");
        return cap.UnlinkNodes(fromNodeId, edgeLabel, toNodeId);
    }

    public (string ReplacementNodeId, string Commit) SupersedeGraphNode(
        string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName,
        string oldNodeId, string newLabel, string newBody, string? sourceUri = null)
    {
        AssertPermission(caller, bindings, storeName, "write");
        if (_sharedBackends[storeName] is not IGraphLineageCapability cap)
            throw new NotSupportedException($"Memory store '{storeName}' backend does not opt into IGraphLineageCapability.");
        return cap.SupersedeNode(oldNodeId, newLabel, newBody, caller, sourceUri);
    }

    public IReadOnlyList<string> ListGraphReviewItems(
        string caller, IEnumerable<MemoryGroupBinding> bindings, string storeName)
    {
        AssertPermission(caller, bindings, storeName, "read");
        if (_sharedBackends[storeName] is not IGraphLineageCapability cap)
            throw new NotSupportedException($"Memory store '{storeName}' backend does not opt into IGraphLineageCapability.");
        return cap.ListReviewItems();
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
