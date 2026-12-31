using System.Collections.Concurrent;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

/// <summary>
/// Lease, locking, audit, archive and lookup behavior shared by the sandbox providers that ship with AutoOrg.
/// Backend calls, network policy, recovery and seeding strategy stay in each provider.
/// Third-party providers implement <see cref="IAgentSandboxProvider"/> directly.
/// </summary>
public abstract class SandboxProviderBase : IAgentSandboxProvider
{
    private const int MaxAuditEvents = 1000;

    private readonly ConcurrentDictionary<string, SandboxBase> _active = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<SandboxAuditEvent> _audit = new();

    private protected SandboxProviderBase(SandboxProviderContext ctx) => Context = ctx;

    internal SandboxProviderContext Context { get; }

    public abstract string BackendName { get; }
    public abstract string BackendDescription { get; }

    /// <summary>Acquires a sandbox while holding both the workspace ownership lock and the in-process gate.</summary>
    private protected abstract Task<SandboxAcquireResult> AcquireUnderGateAsync(
        string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct);

    /// <summary>Removes the backend resources a lease refers to. Called with the in-process gate held.</summary>
    internal abstract Task DestroyBackendAsync(SandboxLeaseRef lease, bool purgeWorkspace, CancellationToken ct);

    public abstract Task<int> ReapIdleAsync(TimeSpan idleTtl, bool snapshotOnIdle, CancellationToken ct = default);

    public async Task<SandboxAcquireResult> AcquireAsync(
        string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct = default)
    {
        await using var ownership = await LockOwnershipAsync(agentName, threadKey, ct).ConfigureAwait(false);
        using var gate = await EnterGateAsync(agentName, threadKey, ct).ConfigureAwait(false);
        return await AcquireUnderGateAsync(agentName, threadKey, profile, ct).ConfigureAwait(false);
    }

    // ---- Locking -------------------------------------------------------------------------------------------------

    private static string Key(string agentName, string threadKey) => $"{agentName}::{threadKey}";

    /// <summary>Takes the distributed workspace lock unless the current async flow already holds it.</summary>
    internal Task<IAsyncDisposable> LockOwnershipAsync(string agentName, string threadKey, CancellationToken ct)
        => Context.LeaseStore is ThreadBackedSandboxLeaseStore threads
           && Context.IsOwnershipLockHeld?.Invoke(agentName, threadKey) != true
            ? threads.LockSandboxAsync(Context.ResolveTurnLockAgent?.Invoke(agentName) ?? agentName, threadKey, ct)
            : Task.FromResult<IAsyncDisposable>(NoopAsyncDisposable.Instance);

    private SemaphoreSlim GetGate(string agentName, string threadKey)
        => _gates.GetOrAdd(Key(agentName, threadKey), static _ => new SemaphoreSlim(1, 1));

    internal async Task<IDisposable> EnterGateAsync(string agentName, string threadKey, CancellationToken ct)
    {
        var gate = GetGate(agentName, threadKey);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        return new GateScope(gate);
    }

    /// <summary>
    /// Takes the ownership lock and the gate, so no replica can acquire a replacement while a handle changes the
    /// sandbox or its lease. A turn running in this process already owns the workspace, and waiting for it here would
    /// stop an operator from destroying a sandbox mid-turn.
    /// </summary>
    internal async Task<IAsyncDisposable> EnterExclusiveAsync(string agentName, string threadKey, CancellationToken ct)
    {
        var ownership = IsTurnActive(agentName, threadKey)
            ? NoopAsyncDisposable.Instance
            : await LockOwnershipAsync(agentName, threadKey, ct).ConfigureAwait(false);
        try
        {
            return new ExclusiveScope(ownership, await EnterGateAsync(agentName, threadKey, ct).ConfigureAwait(false));
        }
        catch
        {
            await ownership.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class ExclusiveScope(IAsyncDisposable ownership, IDisposable gate) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            gate.Dispose();
            return ownership.DisposeAsync();
        }
    }

    /// <summary>
    /// True while this process changes or acquires the sandbox. A reaper asks this before it waits for the ownership lock, which
    /// the same operation holds.
    /// </summary>
    internal bool IsGateHeld(string agentName, string threadKey) => GetGate(agentName, threadKey).CurrentCount == 0;

    internal IDisposable? TryEnterGate(string agentName, string threadKey)
    {
        var gate = GetGate(agentName, threadKey);
        return gate.Wait(0) ? new GateScope(gate) : null;
    }

    private sealed class GateScope(SemaphoreSlim gate) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) gate.Release();
        }
    }

    // ---- Active sandboxes and runtime hooks ----------------------------------------------------------------------

    internal SandboxBase? GetActive(string agentName, string threadKey)
        => _active.GetValueOrDefault(Key(agentName, threadKey));

    /// <summary>Publishes a sandbox handle and revokes the replaced handle's hooks unless both share them.</summary>
    internal void Activate(SandboxBase sandbox)
        => _active.AddOrUpdate(Key(sandbox.AgentName, sandbox.ThreadKey), sandbox, (_, previous) =>
        {
            if (!ReferenceEquals(previous, sandbox) && !ReferenceEquals(previous.ActiveHooks, sandbox.ActiveHooks))
                previous.RevokeHooks();
            return sandbox;
        });

    internal SandboxBase? Deactivate(string agentName, string threadKey)
        => _active.TryRemove(Key(agentName, threadKey), out var sandbox) ? sandbox : null;

    /// <summary>Removes <paramref name="sandbox"/> only if it is still the published handle.</summary>
    internal void Deactivate(SandboxBase sandbox)
        => _active.TryRemove(new KeyValuePair<string, SandboxBase>(Key(sandbox.AgentName, sandbox.ThreadKey), sandbox));

    internal SandboxRuntimeHooks? MintHooks(SandboxProfileEntry profile, string agentName, string threadKey)
        => Context.AttachRuntimeHooks?.Invoke(profile, agentName, threadKey);

    /// <summary>
    /// Reuses the live hooks of a sandbox that is still running under the same profile, so in-flight processes keep
    /// their proxy lease; otherwise mints new hooks, which the caller must revoke if acquisition fails.
    /// </summary>
    internal (SandboxRuntimeHooks? Hooks, bool Minted) ReuseOrMintHooks(
        SandboxProfileEntry profile, string agentName, string threadKey, string profileHash, string sandboxId, bool stillRunning)
    {
        if (stillRunning
            && GetActive(agentName, threadKey) is { ActiveHooks: { } live } active
            && string.Equals(active.CurrentLease.ProfileHash, profileHash, StringComparison.Ordinal)
            && string.Equals(active.SandboxId, sandboxId, StringComparison.Ordinal))
        {
            return (live, false);
        }
        var minted = MintHooks(profile, agentName, threadKey);
        return (minted, minted is not null);
    }

    internal static void RevokeQuietly(SandboxRuntimeHooks? hooks)
    {
        try { hooks?.Revoke(); } catch { }
    }

    /// <summary>Installs the egress proxy CA inside the sandbox. Returns whether there was a CA to install.</summary>
    internal static async Task<bool> ProvisionProxyCaAsync(
        SandboxRuntimeHooks? hooks, string sandboxDescription, Func<SandboxExecRequest, Task<SandboxExecResult>> exec)
    {
        if (string.IsNullOrWhiteSpace(hooks?.ProxyCaCertificatePem)) return false;
        var res = await exec(new SandboxExecRequest(
            CloudSandboxHelpers.BuildProvisionProxyCaCmd(hooks.ProxyCaCertificatePem), TimeoutSeconds: 30)).ConfigureAwait(false);
        if (res.ExitCode != 0)
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Failed to provision proxy CA bundle in {sandboxDescription}: {CloudSandboxHelpers.ErrorDetail(res)}");
        return true;
    }

    // ---- Leases --------------------------------------------------------------------------------------------------

    internal static bool IsLiveState(string? state)
        => string.Equals(state, "running", StringComparison.OrdinalIgnoreCase)
           || string.Equals(state, "snapshotted", StringComparison.OrdinalIgnoreCase);

    internal int CountMigrations(SandboxLeaseRef? existing)
        => existing is null
            ? 0
            : existing.MigrationCount + (string.Equals(existing.HostNode, Context.HostNodeId, StringComparison.Ordinal) ? 0 : 1);

    /// <summary>Builds a running lease that carries forward the snapshot, archive and creation time of <paramref name="existing"/>.</summary>
    internal SandboxLeaseRef BuildLease(
        string agentName, string threadKey, SandboxProfileEntry profile, string profileHash, string sandboxId,
        SandboxLeaseRef? existing, int migrationCount, IReadOnlyDictionary<string, string> metadata)
    {
        var now = DateTimeOffset.UtcNow;
        return new SandboxLeaseRef(
            SchemaVersion: 1,
            AgentName: agentName,
            ThreadKey: threadKey,
            ProfileName: profile.Name,
            ProfileHash: profileHash,
            Backend: BackendName,
            SandboxId: sandboxId,
            HostNode: Context.HostNodeId,
            State: "running",
            SnapshotId: existing?.SnapshotId,
            WorkspaceArchiveFileId: existing?.WorkspaceArchiveFileId,
            WorkspaceArchiveScope: existing?.WorkspaceArchiveScope,
            MigrationCount: migrationCount,
            CreatedAtUtc: existing?.CreatedAtUtc ?? now,
            LastActiveUtc: now,
            Metadata: metadata);
    }

    /// <summary>Provider-enforced egress cannot be changed in place, so a live sandbox must match the requested policy.</summary>
    internal static void EnsureEgressPolicyUnchanged(
        SandboxLeaseRef existing, string profileHash, string? networkPolicyHash, string requestedEgress, string providerLabel)
    {
        if (requestedEgress is not ("deny_all" or "proxy_only")) return;
        if (string.Equals(existing.ProfileHash, profileHash, StringComparison.Ordinal)
            && string.Equals(existing.Metadata?.GetValueOrDefault("networkPolicyHash"), networkPolicyHash, StringComparison.Ordinal))
            return;
        throw new SandboxException(SandboxErrorCode.ProviderError,
            $"Existing {providerLabel} sandbox '{existing.SandboxId}' does not match the requested profile/network policy under egress='{requestedEgress}'. " +
            "Destroy the existing sandbox lease before re-acquiring with the updated egress policy.");
    }

    public Task<IReadOnlyList<SandboxLeaseRef>> ListLeasesAsync(string? agentName = null, CancellationToken ct = default)
        => Context.LeaseStore.ListAsync(agentName, ct);

    public virtual async Task<SandboxLeaseRef?> SnapshotAsync(string agentName, string threadKey, CancellationToken ct = default)
        => GetActive(agentName, threadKey) is { } sandbox
            ? await sandbox.SnapshotAsync(ct).ConfigureAwait(false)
            : await Context.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);

    /// <summary>
    /// Returns the ID of the sandbox that took over this handle's agent and thread, or null when the handle is current.
    /// An old handle must not touch the lease of its replacement.
    /// </summary>
    internal async Task<string?> FindReplacementIdAsync(SandboxBase sandbox, CancellationToken ct)
    {
        if (GetActive(sandbox.AgentName, sandbox.ThreadKey) is { } active
            && !string.Equals(active.SandboxId, sandbox.SandboxId, StringComparison.Ordinal))
            return active.SandboxId;
        var stored = await Context.LeaseStore.LoadAsync(sandbox.AgentName, sandbox.ThreadKey, ct).ConfigureAwait(false);
        return stored is not null && !string.Equals(stored.SandboxId, sandbox.SandboxId, StringComparison.Ordinal) ? stored.SandboxId : null;
    }

    /// <summary>
    /// Loads the lease for a change made through <paramref name="sandbox"/>, and rejects a handle that is no longer the
    /// published one. An older handle to the same sandbox is rejected too, because it would save outdated lease data.
    /// </summary>
    internal async Task<SandboxLeaseRef?> LoadLeaseForCurrentHandleAsync(SandboxBase sandbox, CancellationToken ct)
    {
        if (GetActive(sandbox.AgentName, sandbox.ThreadKey) is { } active && !ReferenceEquals(active, sandbox))
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"{BackendName} sandbox handle for '{sandbox.SandboxId}' is obsolete; active sandbox is '{active.SandboxId}'.");
        var stored = await Context.LeaseStore.LoadAsync(sandbox.AgentName, sandbox.ThreadKey, ct).ConfigureAwait(false);
        if (stored is not null && !string.Equals(stored.SandboxId, sandbox.SandboxId, StringComparison.Ordinal))
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"{BackendName} sandbox handle for '{sandbox.SandboxId}' is obsolete; persisted lease references '{stored.SandboxId}'.");
        return stored;
    }
    public async Task<bool> DestroyAsync(string agentName, string threadKey, bool purgeWorkspace = false, CancellationToken ct = default)
    {
        await using var exclusive = await EnterExclusiveAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (GetActive(agentName, threadKey) is { } sandbox
            && await sandbox.DestroyUnderGateAsync(purgeWorkspace, ct).ConfigureAwait(false))
            return true;
        var existing = await Context.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (existing is null) return false;
        await DestroyBackendAsync(existing, purgeWorkspace, ct).ConfigureAwait(false);
        await RetireLeaseAsync(existing, purgeWorkspace, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Deletes a purged lease or marks a kept one terminated, and records the destroy. The marker lets
    /// <see cref="LoadRecoverableLeaseAsync"/> tell an explicit destroy from a sandbox the backend lost.
    /// </summary>
    internal async Task<SandboxLeaseRef> RetireLeaseAsync(SandboxLeaseRef lease, bool purgeWorkspace, CancellationToken ct)
    {
        var metadata = new Dictionary<string, string>(lease.Metadata ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        {
            ["explicitlyDestroyed"] = "true"
        };
        var retired = lease with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow, Metadata = metadata };
        if (purgeWorkspace)
            await Context.LeaseStore.DeleteAsync(lease.AgentName, lease.ThreadKey, ct).ConfigureAwait(false);
        else
            await Context.LeaseStore.SaveAsync(retired, ct).ConfigureAwait(false);
        RecordAudit("lifecycle", lease.AgentName, lease.ThreadKey,
            $"Destroyed {BackendName} sandbox '{lease.SandboxId}' (purge={purgeWorkspace}).");
        return retired;
    }

    /// <summary>
    /// Loads the lease of a lost remote sandbox so its handle can replace it. Refuses when the sandbox was destroyed on
    /// purpose or another handle already took over; a retained handle would otherwise bring it back, or orphan the
    /// newer sandbox, on its next command.
    /// </summary>
    internal async Task<SandboxLeaseRef> LoadRecoverableLeaseAsync(SandboxBase sandbox, CancellationToken ct)
    {
        var stored = await LoadLeaseForCurrentHandleAsync(sandbox, ct).ConfigureAwait(false);
        if (stored is null)
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"{BackendName} sandbox lease for '{sandbox.SandboxId}' was removed and cannot be recovered.");
        if (string.Equals(stored.Metadata?.GetValueOrDefault("explicitlyDestroyed"), "true", StringComparison.OrdinalIgnoreCase))
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"{BackendName} sandbox '{sandbox.SandboxId}' has been destroyed and cannot be recovered.");
        return stored;
    }

    // ---- Idle reaping --------------------------------------------------------------------------------------------

    internal bool IsTurnActive(string agentName, string threadKey)
        => Context.IsTurnActive?.Invoke(agentName, threadKey) == true;

    /// <summary>
    /// Returns the published handle for a lease that is about to be reaped. A provider can drop a handle that no
    /// longer describes the leased sandbox.
    /// </summary>
    private protected virtual SandboxBase? ResolveActiveForReap(SandboxLeaseRef lease)
        => GetActive(lease.AgentName, lease.ThreadKey);

    /// <summary>
    /// Runs <paramref name="reapAsync"/> for each eligible lease idle since before the cutoff, holding its locks and
    /// skipping active turns. <paramref name="reapAsync"/> returns whether it reaped the sandbox.
    /// </summary>
    private protected async Task<int> ReapIdleLeasesAsync(
        TimeSpan idleTtl,
        Func<SandboxLeaseRef, bool> isEligible,
        Func<SandboxLeaseRef, SandboxBase?, DateTimeOffset, Task<bool>> reapAsync,
        CancellationToken ct)
    {
        bool CanReap(SandboxLeaseRef lease)
            => string.Equals(lease.Backend, BackendName, StringComparison.OrdinalIgnoreCase)
               && isEligible(lease)
               && !IsTurnActive(lease.AgentName, lease.ThreadKey);

        var cutoff = DateTimeOffset.UtcNow - idleTtl;
        int reaped = 0;
        foreach (var candidate in await Context.LeaseStore.ListAsync(null, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (!CanReap(candidate) || IsGateHeld(candidate.AgentName, candidate.ThreadKey)) continue;

            await using var ownership = await LockOwnershipAsync(candidate.AgentName, candidate.ThreadKey, ct).ConfigureAwait(false);
            using var gate = TryEnterGate(candidate.AgentName, candidate.ThreadKey);
            if (gate is null) continue;

            var lease = await Context.LeaseStore.LoadAsync(candidate.AgentName, candidate.ThreadKey, ct).ConfigureAwait(false);
            if (lease is null || !CanReap(lease)) continue;

            var active = ResolveActiveForReap(lease);
            var lastActive = lease.LastActiveUtc ?? lease.CreatedAtUtc;
            if (active?.LastExecUtc is { } lastExec && (lastActive is null || lastExec > lastActive))
                lastActive = lastExec;
            if (lastActive is null || lastActive >= cutoff) continue;

            if (await reapAsync(lease, active, cutoff).ConfigureAwait(false)) reaped++;
        }
        return reaped + await ReleaseOrphanedHandlesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Drops handles whose lease another replica purged. No lease scan visits them, so their proxy and identity
    /// tokens would otherwise stay valid for as long as this process runs.
    /// </summary>
    private protected async Task<int> ReleaseOrphanedHandlesAsync(CancellationToken ct)
    {
        int released = 0;
        foreach (var sandbox in _active.Values)
        {
            if (IsTurnActive(sandbox.AgentName, sandbox.ThreadKey)) continue;
            using var gate = TryEnterGate(sandbox.AgentName, sandbox.ThreadKey);
            if (gate is null || await Context.LeaseStore.LoadAsync(sandbox.AgentName, sandbox.ThreadKey, ct).ConfigureAwait(false) is not null)
                continue;
            Deactivate(sandbox);
            sandbox.RevokeHooks();
            released++;
        }
        return released;
    }

    // ---- Workspace archives --------------------------------------------------------------------------------------

    internal bool ArchivesToFileStore
        => Context.FileStore is not null
           && string.Equals(Context.Binding.WorkspaceArchive, "filestore", StringComparison.OrdinalIgnoreCase);

    internal async Task<(string FileId, string Scope)> StoreArchiveAsync(
        string agentName, string threadKey, byte[] tarGz, CancellationToken ct)
    {
        var scope = SandboxConventions.ArchiveScope(agentName, Context.OrgScope);
        var stored = await Context.FileStore!.PutBytesAsync(scope, tarGz, "application/gzip",
            $"{SandboxConventions.SafeToken(threadKey)}.tar.gz", ct).ConfigureAwait(false);
        return (stored.Id, scope);
    }

    /// <summary>Archives the workspace and saves the lease as snapshotted with the archive as its snapshot.</summary>
    internal async Task<SandboxLeaseRef> SaveArchiveSnapshotAsync(SandboxLeaseRef lease, byte[] tarGz, CancellationToken ct)
    {
        var (fileId, scope) = await StoreArchiveAsync(lease.AgentName, lease.ThreadKey, tarGz, ct).ConfigureAwait(false);
        var updated = lease with
        {
            State = "snapshotted",
            SnapshotId = fileId,
            WorkspaceArchiveFileId = fileId,
            WorkspaceArchiveScope = scope,
            LastActiveUtc = DateTimeOffset.UtcNow
        };
        await Context.LeaseStore.SaveAsync(updated, ct).ConfigureAwait(false);
        return updated;
    }

    internal async Task<byte[]?> LoadArchiveAsync(SandboxLeaseRef? lease, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(lease?.WorkspaceArchiveFileId) || Context.FileStore is null) return null;
        var scope = lease.WorkspaceArchiveScope ?? SandboxConventions.ArchiveScope(lease.AgentName, Context.OrgScope);
        var loaded = await Context.FileStore.ReadBytesAsync(scope, lease.WorkspaceArchiveFileId, ct: ct).ConfigureAwait(false);
        return loaded is { Bytes.Length: > 0 } archive ? archive.Bytes : null;
    }

    private async Task<T?> ReadArchivedWorkspaceAsync<T>(
        string agentName, string threadKey, Func<string, Task<T?>> read, CancellationToken ct)
    {
        var lease = await Context.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (await LoadArchiveAsync(lease, ct).ConfigureAwait(false) is not { } tarGz) return default;
        var tempDir = Path.Combine(Path.GetTempPath(), $"aorg-sbx-view-{Guid.NewGuid():N}");
        try
        {
            await SandboxConventions.ExtractTarGzToDirectoryAsync(tarGz, tempDir, ct).ConfigureAwait(false);
            return await read(tempDir).ConfigureAwait(false);
        }
        finally
        {
            SandboxWorkspaceFiles.DeleteDirectoryForce(tempDir);
        }
    }

    public virtual async Task<IReadOnlyList<SandboxFileEntry>?> ListWorkspaceFilesAsync(
        string agentName, string threadKey, string relativePath = ".", CancellationToken ct = default)
        => GetActive(agentName, threadKey) is { } sandbox
            ? await sandbox.ListFilesAsync(relativePath, ct).ConfigureAwait(false)
            : await ReadArchivedWorkspaceAsync<IReadOnlyList<SandboxFileEntry>>(agentName, threadKey,
                dir => Task.FromResult<IReadOnlyList<SandboxFileEntry>?>(SandboxWorkspaceFiles.List(dir, relativePath, "/workspace", [])),
                ct).ConfigureAwait(false);

    public virtual async Task<(byte[] Bytes, string FileName)?> ReadWorkspaceFileAsync(
        string agentName, string threadKey, string relativePath, long maxBytes = 256 * 1024, CancellationToken ct = default)
        => GetActive(agentName, threadKey) is { } sandbox
            ? (await sandbox.ReadFileBytesAsync(relativePath, maxBytes, ct).ConfigureAwait(false), Path.GetFileName(relativePath))
            : await ReadArchivedWorkspaceAsync<(byte[] Bytes, string FileName)?>(agentName, threadKey,
                dir => SandboxWorkspaceFiles.ReadPreviewAsync(dir, relativePath, maxBytes, ct), ct).ConfigureAwait(false);

    // ---- Audit and identity --------------------------------------------------------------------------------------

    internal void RecordAudit(
        string kind, string agentName, string threadKey, string summary, IReadOnlyDictionary<string, string>? attributes = null)
    {
        var ev = new SandboxAuditEvent(DateTimeOffset.UtcNow, kind, agentName, threadKey, summary, attributes);
        _audit.Enqueue(ev);
        while (_audit.Count > MaxAuditEvents && _audit.TryDequeue(out _)) { }
        Context.OnAuditEvent?.Invoke(ev);
    }

    public IReadOnlyList<SandboxAuditEvent> GetAuditEvents(string? agentName = null, string? threadKey = null, int limit = 200)
        => _audit
            .Where(e => (string.IsNullOrWhiteSpace(agentName) || string.Equals(e.AgentName, agentName, StringComparison.Ordinal))
                     && (string.IsNullOrWhiteSpace(threadKey) || string.Equals(e.ThreadKey, threadKey, StringComparison.Ordinal)))
            .TakeLast(Math.Clamp(limit, 1, MaxAuditEvents))
            .ToList();

    public bool RevokeActiveIdentity(string agentName, string threadKey)
    {
        if (GetActive(agentName, threadKey) is not { } sandbox) return false;
        sandbox.RevokeHooks();
        RecordAudit("identity_revoke", agentName, threadKey, "Revoked active proxy & cloud identity lease tokens.");
        return true;
    }

    public virtual ValueTask DisposeAsync()
    {
        foreach (var sandbox in _active.Values) sandbox.RevokeHooks();
        _active.Clear();
        return ValueTask.CompletedTask;
    }
}
