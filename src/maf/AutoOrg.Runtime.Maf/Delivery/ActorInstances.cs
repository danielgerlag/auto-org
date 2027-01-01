using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Maf;

/// <summary>A loaded bundle with its kernel and lookups. A turn keeps the one it started with across a hot swap.</summary>
internal sealed record BundleVersion(
    OrgBundle Bundle,
    OrgSpec Spec,
    OrgStepKernel Kernel,
    IReadOnlyDictionary<string, ActorDecl> Actors,
    IReadOnlyDictionary<string, MsgDecl> Messages,
    IReadOnlyDictionary<string, AgentBinding> Agents,
    IReadOnlyDictionary<string, JudgeDecl> Judges,
    int? VerifiedMaxMailboxes)
{
    private const int DefaultMaxMailboxes = 4;

    /// <param name="running">The version that <paramref name="bundle"/> will replace, in an upgrade.</param>
    /// <exception cref="OrgBindingsValidationException">
    /// A <c>[tunables]</c> override doesn't fit the bundle, or agents that share workspaces could deadlock.
    /// </exception>
    public static BundleVersion Load(OrgBundle bundle, OrgRuntimeConfig config, BundleVersion? running = null)
    {
        var spec = bundle.Spec;
        if (config.Messaging is { } messaging)
            MessagingHost.Validate(spec, messaging);
        OrgBindingsLoader.ValidateTunables(config.TunableOverrides, spec);
        OrgBindingsLoader.ValidateWorkspaceLocks(
            config.AgentSandboxBindings, config.ToolBindings, running is null ? [spec] : [running.Spec, spec]);
        var messages = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        return new BundleVersion(
            bundle,
            spec,
            new OrgStepKernel(spec, config.TunableOverrides),
            spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal),
            messages,
            AgentBinding.BindAll(spec, messages),
            spec.Judges.ToDictionary(j => j.Name, StringComparer.Ordinal),
            FindVerifiedMaxMailboxes(bundle));
    }

    /// <summary>The smallest <c>max_mailboxes</c> any claim was verified under, or null when nothing was verified.</summary>
    private static int? FindVerifiedMaxMailboxes(OrgBundle bundle)
    {
        if (bundle.Attestation?.Certificate?.Bounds is { Count: > 0 } certified)
            return certified.Min(b => Parse(b.Bounds.TryGetValue("MaxMailboxes", out var raw) && raw.Count > 0 ? raw[0] : null));
        if (bundle.Spec.Verifications is { Count: > 0 } declared)
            return declared.Min(v => Parse(v.Bounds.TryGetValue("MaxMailboxes", out var raw) && raw.Count > 0 ? raw[0]?.ToString() : null));
        return null;

        static int Parse(string? value) => int.TryParse(value, out var bound) && bound > 0 ? bound : DefaultMaxMailboxes;
    }
}

/// <summary>
/// The actor instances this process knows: their last committed state, the bundle version each one runs under, and the
/// gate that lets a bundle upgrade wait for running turns and hold off new ones.
/// </summary>
internal sealed class ActorInstances
{
    // Keep the key index for queries and draining upgrades. Only committed json_dir
    // payloads can be evicted and reloaded without losing in-memory-only changes.
    private readonly Queue<(string Actor, string Key)> _resident = new();
    private readonly IActorStateStore _store;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ActorInstanceState?>> _states = new(StringComparer.Ordinal);
    // Upgrades can retire an actor while its committed keys remain queryable.
    private readonly ConcurrentDictionary<string, ActorDecl> _lastDeclaration = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, BundleVersion> _pinned = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _upgradeGate = new(1, 1);
    private readonly object _activeTurnsLock = new();
    private int _activeTurns;
    private TaskCompletionSource? _turnsDrained;
    private volatile BundleVersion _current;

    public ActorInstances(IActorStateStore store, BundleVersion initial)
    {
        _store = store;
        _current = initial;
        AddActors(initial);
    }

    public BundleVersion Current => _current;

    /// <summary>Actor name to key to committed state.</summary>
    public IReadOnlyDictionary<string, ConcurrentDictionary<string, ActorInstanceState?>> States => _states;

    /// <summary>The version an instance runs under: the one it was pinned to by a draining upgrade, or the current one.</summary>
    public BundleVersion VersionOf(string actorName, string key) => PinnedVersionOf(actorName, key) ?? _current;

    public BundleVersion? PinnedVersionOf(string actorName, string key) => _pinned.GetValueOrDefault(InstanceId(actorName, key));

    /// <summary>Keeps an instance on <paramref name="version"/>. An earlier pin wins, so repeated upgrades never move it.</summary>
    public bool TryPin(string actorName, string key, BundleVersion version) => _pinned.TryAdd(InstanceId(actorName, key), version);

    public void ClearPins() => _pinned.Clear();

    /// <summary>Makes <paramref name="next"/> current. Call it only while holding <see cref="PauseTurnsAsync"/>.</summary>
    public void Activate(BundleVersion next)
    {
        AddActors(next);
        _current = next;
    }

    /// <summary>
    /// Reads the state a turn starts from or rebases onto. Call it under the instance's locks: a store shared with other
    /// processes is read again every time.
    /// </summary>
    public async Task<ActorInstanceState> LoadCommittedAsync(ActorDecl actor, string key, string version, CancellationToken ct)
    {
        if (!_store.IsDistributed)
        {
            if (_store is JsonDirActorStateStore)
                return Read(actor.Name, key) ?? ActorInstanceState.CreateInitial(actor);
            return _states[actor.Name].GetOrAdd(key, _ => ActorInstanceState.CreateInitial(actor))!;
        }

        var entry = await _store.LoadOneAsync(actor.Name, key, actor, ct).ConfigureAwait(false);
        var state = entry?.State ?? ActorInstanceState.CreateInitial(actor);
        if (state.ActorVersion is { } stored && stored != version)
            throw new InvalidOperationException($"Cannot run {actor.Name} at version {version}: persisted version is {stored}.");
        state.ActorVersion = version;
        Publish(actor.Name, key, state);
        return state;
    }

    /// <summary>Makes a committed state visible to later turns and to readers.</summary>
    public void Publish(string actorName, string key, ActorInstanceState state)
    {
        var states = _states[actorName];
        if (_store is not JsonDirActorStateStore files)
        {
            states[key] = state;
            return;
        }
        lock (_resident)
        {
            if (states.GetValueOrDefault(key) is null)
            {
                if (_resident.Count == Math.Max(1, files.CachedActorLimit))
                {
                    var oldest = _resident.Dequeue();
                    _states[oldest.Actor][oldest.Key] = null;
                }
                _resident.Enqueue((actorName, key));
            }
            states[key] = state;
        }
    }

    public ActorInstanceState? Read(string actorName, string key)
    {
        if (!_states.TryGetValue(actorName, out var states) || !states.TryGetValue(key, out var state)) return null;
        if (state is not null) return state;
        // JsonDir reads synchronously. Never publish from an unlocked query, which
        // could race a turn and replace its newer state with a stale disk snapshot.
        var actor = VersionOf(actorName, key).Actors.GetValueOrDefault(actorName) ?? _lastDeclaration[actorName];
        return _store.LoadOneAsync(actorName, key, actor).GetAwaiter().GetResult()?.State
            ?? throw new InvalidDataException($"Persisted actor state missing for {actorName}/{key}.");
    }

    /// <summary>Enters a turn: waits for a running upgrade and keeps the next one out until disposed.</summary>
    public async Task<IDisposable> EnterTurnAsync(CancellationToken ct)
    {
        await _upgradeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_activeTurnsLock) _activeTurns++;
        }
        finally { _upgradeGate.Release(); }
        return new Releaser(ExitTurn);
    }

    /// <summary>Holds off new turns and waits for the running ones, until disposed.</summary>
    public async Task<IDisposable> PauseTurnsAsync(CancellationToken ct)
    {
        await _upgradeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Task? drained = null;
            lock (_activeTurnsLock)
            {
                if (_activeTurns > 0)
                {
                    _turnsDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    drained = _turnsDrained.Task;
                }
            }
            if (drained is not null) await drained.WaitAsync(ct).ConfigureAwait(false);
            return new Releaser(() => _upgradeGate.Release());
        }
        catch
        {
            _upgradeGate.Release();
            throw;
        }
    }

    private void ExitTurn()
    {
        TaskCompletionSource? drained = null;
        lock (_activeTurnsLock)
        {
            if (--_activeTurns == 0) (drained, _turnsDrained) = (_turnsDrained, null);
        }
        drained?.TrySetResult();
    }

    private void AddActors(BundleVersion version)
    {
        foreach (var (name, actor) in version.Actors)
        {
            _lastDeclaration[name] = actor;
            _states.TryAdd(name, new ConcurrentDictionary<string, ActorInstanceState?>(StringComparer.Ordinal));
        }
    }

    private static string InstanceId(string actorName, string key) => $"{actorName}::{key}";

    private sealed class Releaser(Action release) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) release();
        }
    }
}
