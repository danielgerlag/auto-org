using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public sealed class LocalDirSandboxProvider : IAgentSandboxProvider
{
    private readonly SandboxProviderContext _ctx;
    private readonly string _rootDir;
    private readonly ConcurrentDictionary<string, LocalDirSandbox> _active = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<SandboxAuditEvent> _audit = new();
    private const int MaxAuditEvents = 1000;

    internal string PosixShellPath { get; set; } = "/bin/sh";

    public string BackendName => "local_dir";
    public string BackendDescription => $"local_dir ({_rootDir})";

    public LocalDirSandboxProvider(SandboxProviderContext ctx)
    {
        _ctx = ctx;
        var baseRoot = !string.IsNullOrWhiteSpace(ctx.Binding.RootDir)
            ? SandboxConventions.ResolvePath(ctx.Binding.RootDir, ctx.BaseDirectory)
            : Path.Combine(Path.GetTempPath(), "autoorg-sandboxes");
        _rootDir = !string.IsNullOrWhiteSpace(ctx.OrgScope)
            ? Path.Combine(baseRoot, SandboxConventions.SafeToken(ctx.OrgScope))
            : baseRoot;
        Directory.CreateDirectory(_rootDir);
    }

    internal bool TrustLocalExec =>
        _ctx.Binding.Options is not null
        && _ctx.Binding.Options.TryGetValue("trust_local_exec", out var raw)
        && string.Equals(raw.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    internal static string? ReadArchiveGen(string metaDir)
    {
        var p = Path.Combine(metaDir, "archive-gen.txt");
        return File.Exists(p) ? File.ReadAllText(p).Trim() : null;
    }

    internal static void WriteArchiveGen(string metaDir, string? archiveId)
    {
        Directory.CreateDirectory(metaDir);
        var p = Path.Combine(metaDir, "archive-gen.txt");
        if (string.IsNullOrWhiteSpace(archiveId)) { if (File.Exists(p)) File.Delete(p); }
        else File.WriteAllText(p, archiveId.Trim());
    }

    private static string ActiveKey(string agentName, string threadKey) => $"{agentName}::{threadKey}";

    internal void RecordAudit(string kind, string agentName, string threadKey, string summary, IReadOnlyDictionary<string, string>? attrs = null)
    {
        var ev = new SandboxAuditEvent(DateTimeOffset.UtcNow, kind, agentName, threadKey, summary, attrs);
        _audit.Enqueue(ev);
        while (_audit.Count > MaxAuditEvents && _audit.TryDequeue(out _)) { }
        _ctx.OnAuditEvent?.Invoke(ev);
    }

    public async Task<SandboxAcquireResult> AcquireAsync(
        string agentName,
        string threadKey,
        SandboxProfileEntry profile,
        CancellationToken ct = default)
    {
        var key = ActiveKey(agentName, threadKey);
        var now = DateTimeOffset.UtcNow;
        var profileHash = SandboxConventions.ComputeProfileHash(profile, _ctx.BaseDirectory);
        var sandboxId = SandboxConventions.ComputeSandboxId(BackendName, agentName, threadKey, _ctx.OrgScope);

        var instanceDir = Path.Combine(_rootDir, SandboxConventions.SafeToken(agentName), SandboxConventions.SafeToken(threadKey));
        var workspaceDir = Path.Combine(instanceDir, "workspace");
        var metaDir = Path.Combine(instanceDir, ".aorg-meta");
        var workspaceExisted = Directory.Exists(workspaceDir) && Directory.EnumerateFileSystemEntries(workspaceDir).Any();

        var existingLease = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        bool created = existingLease is null;
        bool hydrated = false;
        int migrationCount = existingLease?.MigrationCount ?? 0;

        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(metaDir);

        // Node A -> Node B -> Node A reconciliation: compare locally applied archive generation against the durable lease.
        var localArchiveGen = ReadArchiveGen(metaDir);
        bool needsHydration = existingLease is { WorkspaceArchiveFileId: not null and not "" }
                              && _ctx.FileStore is not null
                              && (!workspaceExisted || !string.Equals(localArchiveGen, existingLease.WorkspaceArchiveFileId, StringComparison.Ordinal));
        if (needsHydration)
        {
            var scope = existingLease!.WorkspaceArchiveScope ?? SandboxConventions.ArchiveScope(agentName, _ctx.OrgScope);
            var archived = await _ctx.FileStore!.ReadBytesAsync(scope, existingLease.WorkspaceArchiveFileId!, ct: ct).ConfigureAwait(false);
            if (archived is { Bytes.Length: > 0 })
            {
                // Replace stale local contents completely (including files deleted on another node).
                if (Directory.Exists(workspaceDir)) DeleteDirectoryForce(workspaceDir);
                Directory.CreateDirectory(workspaceDir);
                await SandboxConventions.ExtractTarGzToDirectoryAsync(archived.Value.Bytes, workspaceDir, ct).ConfigureAwait(false);
                WriteArchiveGen(metaDir, existingLease.WorkspaceArchiveFileId);
                hydrated = true;
                if (!string.Equals(existingLease.HostNode, _ctx.HostNodeId, StringComparison.Ordinal))
                    migrationCount++;
                RecordAudit("hydrate", agentName, threadKey,
                    $"Hydrated workspace from file archive '{existingLease.WorkspaceArchiveFileId}' (migrations={migrationCount}).",
                    new Dictionary<string, string> { ["archiveFileId"] = existingLease.WorkspaceArchiveFileId!, ["fromNode"] = existingLease.HostNode });
            }
        }

        // Apply profile seed files on first creation or when workspace is newly initialized (never overwrite hydrated workspaces)
        var readOnlyRelPaths = LoadReadOnlySet(metaDir);
        if ((created || !workspaceExisted) && !hydrated && profile.SeedFiles is { Count: > 0 })
        {
            await ApplySeedFilesAsync(workspaceDir, profile, readOnlyRelPaths, ct).ConfigureAwait(false);
            SaveReadOnlySet(metaDir, readOnlyRelPaths);
        }
        else if (hydrated && profile.SeedFiles is { Count: > 0 })
        {
            ReapplyReadOnlySeedMarkers(workspaceDir, profile, readOnlyRelPaths);
            SaveReadOnlySet(metaDir, readOnlyRelPaths);
        }

        // Run optional setup_script once per profile initialization on local_dir
        var setupMarker = Path.Combine(metaDir, $"setup-{profileHash}.done");
        if (!string.IsNullOrWhiteSpace(profile.SetupScript) && !File.Exists(setupMarker))
        {
            var scriptPath = SandboxConventions.ResolvePath(profile.SetupScript, _ctx.BaseDirectory);
            if (File.Exists(scriptPath))
            {
                var setupResult = await RunLocalCommandAsync(
                    OperatingSystem.IsWindows() ? $"\"{scriptPath}\"" : $"sh \"{scriptPath}\"",
                    workspaceDir,
                    workspaceDir,
                    profile,
                    timeoutSeconds: 120,
                    extraEnv: null,
                    hooks: null,
                    ct,
                    PosixShellPath).ConfigureAwait(false);
                if (setupResult.ExitCode != 0)
                    throw new SandboxException(SandboxErrorCode.ProviderError,
                        $"Sandbox setup_script failed (exit={setupResult.ExitCode}): {setupResult.Stderr}");
                await File.WriteAllTextAsync(setupMarker, now.ToString("O"), ct).ConfigureAwait(false);
            }
        }

        SandboxRuntimeHooks? hooks = null;
        bool hooksMinted = false;
        if (!created && !hydrated
            && _active.TryGetValue(key, out var existingActive)
            && existingActive.ActiveHooks is { } reusableHooks
            && string.Equals(existingActive.CurrentLease.ProfileHash, profileHash, StringComparison.Ordinal)
            && string.Equals(existingActive.SandboxId, existingLease?.SandboxId ?? sandboxId, StringComparison.Ordinal))
        {
            hooks = reusableHooks;
        }
        else
        {
            hooks = _ctx.AttachRuntimeHooks?.Invoke(profile, agentName, threadKey);
            hooksMinted = hooks is not null;
        }
        try
        {
            var lease = new SandboxLeaseRef(
                SchemaVersion: 1,
                AgentName: agentName,
                ThreadKey: threadKey,
                ProfileName: profile.Name,
                ProfileHash: profileHash,
                Backend: BackendName,
                SandboxId: existingLease?.SandboxId ?? sandboxId,
                HostNode: _ctx.HostNodeId,
                State: "running",
                SnapshotId: existingLease?.SnapshotId,
                WorkspaceArchiveFileId: existingLease?.WorkspaceArchiveFileId,
                WorkspaceArchiveScope: existingLease?.WorkspaceArchiveScope,
                MigrationCount: migrationCount,
                CreatedAtUtc: existingLease?.CreatedAtUtc ?? now,
                LastActiveUtc: now,
                Metadata: new Dictionary<string, string> { ["workspaceDir"] = workspaceDir });

            await _ctx.LeaseStore.SaveAsync(lease, ct).ConfigureAwait(false);

            var sbx = new LocalDirSandbox(this, _ctx, profile, workspaceDir, metaDir, readOnlyRelPaths, lease, hooks);
            _active.AddOrUpdate(key, sbx, (_, prev) =>
            {
                if (!ReferenceEquals(prev.ActiveHooks, hooks))
                    prev.RevokeHooks();
                return sbx;
            });
            RecordAudit("lifecycle", agentName, threadKey,
                created ? $"Created local_dir sandbox '{lease.SandboxId}' (profile={profile.Name})."
                        : hydrated ? $"Migrated & hydrated local_dir sandbox '{lease.SandboxId}' on node '{_ctx.HostNodeId}'."
                                   : $"Reattached local_dir sandbox '{lease.SandboxId}'.",
                new Dictionary<string, string> { ["sandboxId"] = lease.SandboxId, ["profile"] = profile.Name, ["hydrated"] = hydrated.ToString() });

            return new SandboxAcquireResult(sbx, lease, created, hydrated);
        }
        catch
        {
            if (hooksMinted)
            {
                try { hooks?.Revoke(); } catch { }
            }
            throw;
        }
    }

    public async Task<SandboxLeaseRef?> SnapshotAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        if (_active.TryGetValue(ActiveKey(agentName, threadKey), out var sbx))
            return await sbx.SnapshotAsync(ct).ConfigureAwait(false);

        var lease = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (lease is null) return null;
        var workspaceDir = Path.Combine(_rootDir, SandboxConventions.SafeToken(agentName), SandboxConventions.SafeToken(threadKey), "workspace");
        if (!Directory.Exists(workspaceDir)) return lease;

        string? archiveId = lease.WorkspaceArchiveFileId;
        string? archiveScope = lease.WorkspaceArchiveScope;
        if (_ctx.FileStore is not null)
        {
            var tarGz = await SandboxConventions.CreateTarGzFromDirectoryAsync(workspaceDir, ct).ConfigureAwait(false);
            archiveScope = SandboxConventions.ArchiveScope(agentName, _ctx.OrgScope);
            var stored = await _ctx.FileStore.PutBytesAsync(archiveScope, tarGz, "application/gzip",
                $"{SandboxConventions.SafeToken(threadKey)}.tar.gz", ct).ConfigureAwait(false);
            archiveId = stored.Id;
            var metaDir = Path.Combine(_rootDir, SandboxConventions.SafeToken(agentName), SandboxConventions.SafeToken(threadKey), ".aorg-meta");
            WriteArchiveGen(metaDir, archiveId);
        }
        var updated = lease with
        {
            State = "snapshotted",
            SnapshotId = $"snap_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..8]}",
            WorkspaceArchiveFileId = archiveId,
            WorkspaceArchiveScope = archiveScope,
            LastActiveUtc = DateTimeOffset.UtcNow
        };
        await _ctx.LeaseStore.SaveAsync(updated, ct).ConfigureAwait(false);
        RecordAudit("snapshot", agentName, threadKey, $"Snapshotted local_dir sandbox '{lease.SandboxId}' (archive={archiveId ?? "none"}).");
        return updated;
    }

    public async Task<bool> DestroyAsync(string agentName, string threadKey, bool purgeWorkspace = false, CancellationToken ct = default)
    {
        var key = ActiveKey(agentName, threadKey);
        if (_active.TryRemove(key, out var sbx))
        {
            await sbx.DestroyAsync(purgeWorkspace, ct).ConfigureAwait(false);
            return true;
        }
        var existing = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (existing is null) return false;
        if (purgeWorkspace)
        {
            var dir = Path.Combine(_rootDir, SandboxConventions.SafeToken(agentName), SandboxConventions.SafeToken(threadKey));
            if (Directory.Exists(dir)) DeleteDirectoryForce(dir);
            await _ctx.LeaseStore.DeleteAsync(agentName, threadKey, ct).ConfigureAwait(false);
        }
        else
        {
            await _ctx.LeaseStore.SaveAsync(existing with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow }, ct).ConfigureAwait(false);
        }
        RecordAudit("lifecycle", agentName, threadKey, $"Destroyed local_dir sandbox '{existing.SandboxId}' (purge={purgeWorkspace}).");
        return true;
    }

    public async Task<int> ReapIdleAsync(TimeSpan idleTtl, bool snapshotOnIdle, CancellationToken ct = default)
    {
        int reaped = 0;
        var cutoff = DateTimeOffset.UtcNow - idleTtl;
        foreach (var (k, sbx) in _active.ToArray())
        {
            if (sbx.CurrentLease.LastActiveUtc is { } last && last < cutoff)
            {
                if (snapshotOnIdle)
                    await sbx.SnapshotAsync(ct).ConfigureAwait(false);
                sbx.RevokeHooks();
                _active.TryRemove(k, out _);
                reaped++;
            }
        }
        return reaped;
    }

    public Task<IReadOnlyList<SandboxLeaseRef>> ListLeasesAsync(string? agentName = null, CancellationToken ct = default)
        => _ctx.LeaseStore.ListAsync(agentName, ct);

    public async Task<IReadOnlyList<SandboxFileEntry>?> ListWorkspaceFilesAsync(string agentName, string threadKey, string relativePath = ".", CancellationToken ct = default)
    {
        if (_active.TryGetValue(ActiveKey(agentName, threadKey), out var sbx))
            return await sbx.ListFilesAsync(relativePath, ct).ConfigureAwait(false);

        var workspaceDir = Path.Combine(_rootDir, SandboxConventions.SafeToken(agentName), SandboxConventions.SafeToken(threadKey), "workspace");
        var metaDir = Path.Combine(_rootDir, SandboxConventions.SafeToken(agentName), SandboxConventions.SafeToken(threadKey), ".aorg-meta");
        if (Directory.Exists(workspaceDir))
            return ListDirectoryEntries(workspaceDir, relativePath, "/workspace", LoadReadOnlySet(metaDir));

        var lease = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (lease?.WorkspaceArchiveFileId is not null && _ctx.FileStore is not null)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"aorg-sbx-view-{Guid.NewGuid():N}");
            try
            {
                var data = await _ctx.FileStore.ReadBytesAsync(lease.WorkspaceArchiveScope ?? $"__sandbox__:{agentName}", lease.WorkspaceArchiveFileId, ct: ct).ConfigureAwait(false);
                if (data is null) return null;
                await SandboxConventions.ExtractTarGzToDirectoryAsync(data.Value.Bytes, tempDir, ct).ConfigureAwait(false);
                return ListDirectoryEntries(tempDir, relativePath, "/workspace", new HashSet<string>(StringComparer.Ordinal));
            }
            finally
            {
                if (Directory.Exists(tempDir)) DeleteDirectoryForce(tempDir);
            }
        }
        return null;
    }

    public async Task<(byte[] Bytes, string FileName)?> ReadWorkspaceFileAsync(string agentName, string threadKey, string relativePath, long maxBytes = 256 * 1024, CancellationToken ct = default)
    {
        if (_active.TryGetValue(ActiveKey(agentName, threadKey), out var sbx))
        {
            var bytes = await sbx.ReadFileBytesAsync(relativePath, maxBytes, ct).ConfigureAwait(false);
            return (bytes, Path.GetFileName(relativePath));
        }

        var workspaceDir = Path.Combine(_rootDir, SandboxConventions.SafeToken(agentName), SandboxConventions.SafeToken(threadKey), "workspace");
        if (Directory.Exists(workspaceDir))
        {
            var target = SandboxConventions.ResolveJailedPath(workspaceDir, relativePath);
            if (!File.Exists(target)) return null;
            var info = new FileInfo(target);
            if (info.Length > maxBytes)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"File '{relativePath}' exceeds preview limit of {maxBytes} bytes.");
            return (await File.ReadAllBytesAsync(target, ct).ConfigureAwait(false), info.Name);
        }

        var lease = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (lease?.WorkspaceArchiveFileId is not null && _ctx.FileStore is not null)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"aorg-sbx-read-{Guid.NewGuid():N}");
            try
            {
                var data = await _ctx.FileStore.ReadBytesAsync(lease.WorkspaceArchiveScope ?? $"__sandbox__:{agentName}", lease.WorkspaceArchiveFileId, ct: ct).ConfigureAwait(false);
                if (data is null) return null;
                await SandboxConventions.ExtractTarGzToDirectoryAsync(data.Value.Bytes, tempDir, ct).ConfigureAwait(false);
                var target = SandboxConventions.ResolveJailedPath(tempDir, relativePath);
                if (!File.Exists(target)) return null;
                var info = new FileInfo(target);
                if (info.Length > maxBytes)
                    throw new SandboxException(SandboxErrorCode.ProviderError, $"File '{relativePath}' exceeds preview limit of {maxBytes} bytes.");
                return (await File.ReadAllBytesAsync(target, ct).ConfigureAwait(false), info.Name);
            }
            finally
            {
                if (Directory.Exists(tempDir)) DeleteDirectoryForce(tempDir);
            }
        }
        return null;
    }

    public IReadOnlyList<SandboxAuditEvent> GetAuditEvents(string? agentName = null, string? threadKey = null, int limit = 200)
    {
        return _audit
            .Where(e => (string.IsNullOrWhiteSpace(agentName) || string.Equals(e.AgentName, agentName, StringComparison.Ordinal))
                     && (string.IsNullOrWhiteSpace(threadKey) || string.Equals(e.ThreadKey, threadKey, StringComparison.Ordinal)))
            .TakeLast(Math.Clamp(limit, 1, MaxAuditEvents))
            .ToList();
    }

    public bool RevokeActiveIdentity(string agentName, string threadKey)
    {
        if (!_active.TryGetValue(ActiveKey(agentName, threadKey), out var sbx)) return false;
        sbx.RevokeHooks();
        RecordAudit("identity_revoke", agentName, threadKey, "Revoked active proxy & cloud identity lease tokens.");
        return true;
    }

    public ValueTask DisposeAsync()
    {
        foreach (var sbx in _active.Values) sbx.RevokeHooks();
        _active.Clear();
        return ValueTask.CompletedTask;
    }

    internal static IReadOnlyList<SandboxFileEntry> ListDirectoryEntries(
        string workspaceDir,
        string relativePath,
        string virtualWorkdir,
        HashSet<string> readOnlyRelPaths)
    {
        var target = SandboxConventions.ResolveJailedPath(workspaceDir, relativePath, virtualWorkdir);
        if (!Directory.Exists(target))
            throw new SandboxException(SandboxErrorCode.NotFound, $"Directory '{relativePath}' not found.");

        var rootFull = Path.GetFullPath(workspaceDir);
        var entries = new List<SandboxFileEntry>();
        foreach (var fsPath in Directory.EnumerateFileSystemEntries(target).OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(rootFull, fsPath).Replace('\\', '/');
            if (rel.StartsWith(".aorg-meta", StringComparison.Ordinal)) continue;
            var isDir = Directory.Exists(fsPath);
            if (isDir)
            {
                var di = new DirectoryInfo(fsPath);
                entries.Add(new SandboxFileEntry(rel, true, 0, di.LastWriteTimeUtc, readOnlyRelPaths.Contains(rel)));
            }
            else
            {
                var fi = new FileInfo(fsPath);
                entries.Add(new SandboxFileEntry(rel, false, fi.Length, fi.LastWriteTimeUtc,
                    fi.IsReadOnly || readOnlyRelPaths.Contains(rel)));
            }
        }
        return entries;
    }

    internal static HashSet<string> LoadReadOnlySet(string metaDir)
    {
        var p = Path.Combine(metaDir, "readonly.json");
        if (!File.Exists(p)) return new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var items = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(p));
            return items is not null ? new HashSet<string>(items, StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
        }
        catch { return new HashSet<string>(StringComparer.Ordinal); }
    }

    internal static void SaveReadOnlySet(string metaDir, HashSet<string> set)
    {
        Directory.CreateDirectory(metaDir);
        File.WriteAllText(Path.Combine(metaDir, "readonly.json"), JsonSerializer.Serialize(set.OrderBy(x => x, StringComparer.Ordinal)));
    }

    private async Task ApplySeedFilesAsync(string workspaceDir, SandboxProfileEntry profile, HashSet<string> readOnlyRelPaths, CancellationToken ct)
    {
        var rootFull = Path.GetFullPath(workspaceDir);
        foreach (var sf in profile.SeedFiles!)
        {
            var destFull = SandboxConventions.ResolveJailedPath(rootFull, sf.DestinationPath, profile.Workdir);
            if (!string.IsNullOrWhiteSpace(sf.SourcePath))
            {
                var srcFull = SandboxConventions.ResolvePath(sf.SourcePath, _ctx.BaseDirectory);
                if (Directory.Exists(srcFull))
                {
                    Directory.CreateDirectory(destFull);
                    foreach (var file in Directory.EnumerateFiles(srcFull, "*", SearchOption.AllDirectories))
                    {
                        var relSub = Path.GetRelativePath(srcFull, file);
                        var outFile = SandboxConventions.ResolveJailedPath(rootFull,
                            Path.Combine(Path.GetRelativePath(rootFull, destFull), relSub), profile.Workdir);
                        var parent = Path.GetDirectoryName(outFile);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                        File.Copy(file, outFile, overwrite: true);
                        if (sf.ReadOnly)
                        {
                            var rel = Path.GetRelativePath(rootFull, outFile).Replace('\\', '/');
                            readOnlyRelPaths.Add(rel);
                            new FileInfo(outFile).IsReadOnly = true;
                        }
                    }
                }
                else if (File.Exists(srcFull))
                {
                    var outFile = Directory.Exists(destFull) ? Path.Combine(destFull, Path.GetFileName(srcFull)) : destFull;
                    var parent = Path.GetDirectoryName(outFile);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    File.Copy(srcFull, outFile, overwrite: true);
                    if (sf.ReadOnly)
                    {
                        var rel = Path.GetRelativePath(rootFull, outFile).Replace('\\', '/');
                        readOnlyRelPaths.Add(rel);
                        new FileInfo(outFile).IsReadOnly = true;
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(sf.FileStoreScope) && !string.IsNullOrWhiteSpace(sf.FileId) && _ctx.FileStore is not null)
            {
                var loaded = await _ctx.FileStore.ReadBytesAsync(sf.FileStoreScope, sf.FileId, ct: ct).ConfigureAwait(false);
                if (loaded is { } item)
                {
                    var outFile = Directory.Exists(destFull)
                        ? Path.Combine(destFull, item.Descriptor.Filename ?? item.Descriptor.Id)
                        : destFull;
                    var parent = Path.GetDirectoryName(outFile);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    await File.WriteAllBytesAsync(outFile, item.Bytes, ct).ConfigureAwait(false);
                    if (sf.ReadOnly)
                    {
                        var rel = Path.GetRelativePath(rootFull, outFile).Replace('\\', '/');
                        readOnlyRelPaths.Add(rel);
                        new FileInfo(outFile).IsReadOnly = true;
                    }
                }
            }
        }
    }

    private void ReapplyReadOnlySeedMarkers(string workspaceDir, SandboxProfileEntry profile, HashSet<string> readOnlyRelPaths)
    {
        var rootFull = Path.GetFullPath(workspaceDir);
        foreach (var sf in profile.SeedFiles!)
        {
            if (!sf.ReadOnly) continue;
            var destFull = SandboxConventions.ResolveJailedPath(rootFull, sf.DestinationPath, profile.Workdir);
            if (Directory.Exists(destFull))
            {
                foreach (var file in Directory.EnumerateFiles(destFull, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(rootFull, file).Replace('\\', '/');
                    readOnlyRelPaths.Add(rel);
                    new FileInfo(file).IsReadOnly = true;
                }
            }
            else if (File.Exists(destFull))
            {
                var rel = Path.GetRelativePath(rootFull, destFull).Replace('\\', '/');
                readOnlyRelPaths.Add(rel);
                new FileInfo(destFull).IsReadOnly = true;
            }
        }
    }

    internal static string BuildMissingShellMessage(string shellPath)
        => $"local_dir sandbox_exec is for local development only and requires '{shellPath}', which is not available in this environment " +
           "(for example, inside the chiseled aorg-server container image). Use backend='docker' (with /var/run/docker.sock mounted) " +
           "or backend='k8s_agent_sandbox' (or aca_sandbox/daytona/e2b) for containerized command execution; local_dir file tools remain available without a shell.";

    internal static async Task<SandboxExecResult> RunLocalCommandAsync(
        string command,
        string workspaceRoot,
        string workingDirectory,
        SandboxProfileEntry profile,
        int timeoutSeconds,
        IReadOnlyDictionary<string, string>? extraEnv,
        SandboxRuntimeHooks? hooks,
        CancellationToken ct,
        string posixShellPath = "/bin/sh",
        IReadOnlyList<string>? argv = null)
    {
        var sw = Stopwatch.StartNew();
        string shellExecutable;
        ProcessStartInfo psi;
        bool directArgv = argv is { Count: > 0 };
        if (directArgv)
        {
            shellExecutable = argv![0];
            psi = new ProcessStartInfo(shellExecutable);
            for (int i = 1; i < argv.Count; i++)
                psi.ArgumentList.Add(argv[i]);
        }
        else if (OperatingSystem.IsWindows())
        {
            shellExecutable = "cmd.exe";
            psi = new ProcessStartInfo(shellExecutable) { ArgumentList = { "/c", command } };
        }
        else
        {
            shellExecutable = posixShellPath;
            if (!File.Exists(shellExecutable))
                throw new SandboxException(SandboxErrorCode.ProviderError, BuildMissingShellMessage(shellExecutable));
            psi = new ProcessStartInfo(shellExecutable) { ArgumentList = { "-c", command } };
        }
        psi.WorkingDirectory = workingDirectory;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;

        // Scrub host credential secrets so sandboxed commands NEVER observe credential env vars.
        if (profile.Credentials is { Count: > 0 })
        {
            foreach (var cred in profile.Credentials)
                if (!string.IsNullOrWhiteSpace(cred.SecretEnv))
                    psi.Environment.Remove(cred.SecretEnv);
        }

        if (profile.PersistUserToolchains)
        {
            var tc = SandboxConventions.BuildWorkspaceToolchainEnv(workspaceRoot, OperatingSystem.IsWindows());
            foreach (var (k, v) in tc)
            {
                if (k == "AORG_TOOLS_PATH_PREFIX")
                {
                    var curPath = psi.Environment.TryGetValue("PATH", out var existing) ? existing : Environment.GetEnvironmentVariable("PATH") ?? "";
                    psi.Environment["PATH"] = string.IsNullOrEmpty(curPath) ? v : v + Path.PathSeparator + curPath;
                }
                else
                {
                    psi.Environment[k] = v;
                }
            }
        }

        if (profile.Env is { Count: > 0 })
            foreach (var (k, v) in profile.Env)
                psi.Environment[k] = v;

        if (hooks is not null)
            foreach (var (k, v) in hooks.HostEnv)
                psi.Environment[k] = v;

        if (extraEnv is { Count: > 0 })
            foreach (var (k, v) in extraEnv)
                psi.Environment[k] = v;

        // Scrub host credential secrets AFTER all env merges so profile.Env or extraEnv can NEVER reintroduce a secret!
        if (profile.Credentials is { Count: > 0 })
        {
            foreach (var cred in profile.Credentials)
                if (!string.IsNullOrWhiteSpace(cred.SecretEnv))
                    psi.Environment.Remove(cred.SecretEnv);
        }

        Process? startedProc;
        try
        {
            startedProc = Process.Start(psi);
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            throw new SandboxException(
                SandboxErrorCode.ProviderError,
                directArgv ? $"Failed to start local sandbox command '{shellExecutable}': {ex.Message}" : BuildMissingShellMessage(shellExecutable),
                ex);
        }
        using var proc = startedProc ?? throw new SandboxException(SandboxErrorCode.ProviderError, "Failed to start local sandbox command.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 600)));

        bool timedOut = false;
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            timedOut = true;
            try { proc.Kill(entireProcessTree: true); } catch { }
        }

        var stdout = timedOut ? "" : await stdoutTask.ConfigureAwait(false);
        var stderr = timedOut ? $"Command timed out after {timeoutSeconds}s." : await stderrTask.ConfigureAwait(false);
        sw.Stop();
        return new SandboxExecResult(timedOut ? -1 : proc.ExitCode, stdout, stderr, sw.ElapsedMilliseconds, timedOut);
    }

    internal static void DeleteDirectoryForce(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
        }
        Directory.Delete(path, recursive: true);
    }

    private sealed class LocalDirSandbox : IInteractiveExecSandbox
    {
        private readonly LocalDirSandboxProvider _provider;
        private readonly SandboxProviderContext _ctx;
        private readonly SandboxProfileEntry _profile;
        private readonly string _workspaceDir;
        private readonly string _metaDir;
        private readonly HashSet<string> _readOnlyRelPaths;
        private SandboxLeaseRef _lease;
        private SandboxRuntimeHooks? _hooks;

        public LocalDirSandbox(
            LocalDirSandboxProvider provider,
            SandboxProviderContext ctx,
            SandboxProfileEntry profile,
            string workspaceDir,
            string metaDir,
            HashSet<string> readOnlyRelPaths,
            SandboxLeaseRef lease,
            SandboxRuntimeHooks? hooks)
        {
            _provider = provider;
            _ctx = ctx;
            _profile = profile;
            _workspaceDir = workspaceDir;
            _metaDir = metaDir;
            _readOnlyRelPaths = readOnlyRelPaths;
            _lease = lease;
            _hooks = hooks;
        }

        public string AgentName => _lease.AgentName;
        public string ThreadKey => _lease.ThreadKey;
        public string ProfileName => _lease.ProfileName;
        public string Backend => _lease.Backend;
        public string SandboxId => _lease.SandboxId;
        public string Workdir => _workspaceDir;
        public SandboxLeaseRef CurrentLease => _lease;

        internal SandboxRuntimeHooks? ActiveHooks => Volatile.Read(ref _hooks);

        internal void RevokeHooks()
        {
            var h = Interlocked.Exchange(ref _hooks, null);
            try { h?.Revoke(); } catch { }
        }

        private void EnsureNotReadOnly(string fullPath, string relativePath, bool checkDescendants = false)
        {
            var rel = Path.GetRelativePath(Path.GetFullPath(_workspaceDir), fullPath).Replace('\\', '/').TrimEnd('/');
            if (_readOnlyRelPaths.Contains(rel) || (File.Exists(fullPath) && new FileInfo(fullPath).IsReadOnly))
                throw new SandboxException(SandboxErrorCode.ReadOnlyViolation, $"Path '{relativePath}' is read-only.");
            if (checkDescendants && Directory.Exists(fullPath))
            {
                var prefix = rel is "." or "" ? "" : rel + "/";
                if (_readOnlyRelPaths.Any(ro => prefix.Length == 0 || ro.StartsWith(prefix, StringComparison.Ordinal)))
                    throw new SandboxException(SandboxErrorCode.ReadOnlyViolation, $"Directory '{relativePath}' contains read-only files.");
                foreach (var child in Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories))
                {
                    if (new FileInfo(child).IsReadOnly)
                        throw new SandboxException(SandboxErrorCode.ReadOnlyViolation, $"Directory '{relativePath}' contains read-only files.");
                }
            }
        }

        private async Task TouchLeaseAsync(CancellationToken ct)
        {
            _lease = _lease with { LastActiveUtc = DateTimeOffset.UtcNow, State = "running" };
            await _ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
        }

        public async Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
        {
            if (!_provider.TrustLocalExec && !string.Equals(_profile.Egress, "allow_all", StringComparison.OrdinalIgnoreCase))
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"local_dir cannot enforce OS/network isolation for shell commands under egress='{_profile.Egress}'. " +
                    "Use backend='docker' (or k8s_agent_sandbox/aca_sandbox) for isolated shell execution, or set [sandboxes].trust_local_exec = true for trusted local development.");

            var wd = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? _workspaceDir
                : SandboxConventions.ResolveJailedPath(_workspaceDir, request.WorkingDirectory, _profile.Workdir);
            if (!Directory.Exists(wd))
                throw new SandboxException(SandboxErrorCode.NotFound, $"Working directory '{request.WorkingDirectory}' not found.");

            var res = await RunLocalCommandAsync(request.Command, _workspaceDir, wd, _profile, request.TimeoutSeconds, request.ExtraEnv, _hooks, ct, _provider.PosixShellPath, request.Argv).ConfigureAwait(false);
            _provider.RecordAudit("exec", AgentName, ThreadKey,
                $"exec exit={res.ExitCode} ({res.DurationMs}ms): {Truncate(request.Command, 120)}",
                new Dictionary<string, string> { ["exitCode"] = res.ExitCode.ToString(), ["durationMs"] = res.DurationMs.ToString() });
            await TouchLeaseAsync(ct).ConfigureAwait(false);
            return res;
        }

        public async Task<ISandboxProcess> StartProcessAsync(SandboxProcessRequest request, CancellationToken ct = default)
        {
            if (!_provider.TrustLocalExec && !string.Equals(_profile.Egress, "allow_all", StringComparison.OrdinalIgnoreCase))
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"local_dir cannot enforce OS/network isolation for child processes under egress='{_profile.Egress}'. " +
                    "Use backend='docker' (or k8s_agent_sandbox) for isolated process execution, or set [sandboxes].trust_local_exec = true for trusted local development.");

            var wd = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? _workspaceDir
                : SandboxConventions.ResolveJailedPath(_workspaceDir, request.WorkingDirectory, _profile.Workdir);
            if (!Directory.Exists(wd))
                throw new SandboxException(SandboxErrorCode.NotFound, $"Working directory '{request.WorkingDirectory}' not found.");

            var psi = new ProcessStartInfo(request.Command)
            {
                WorkingDirectory = wd,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (request.Args is not null)
                foreach (var a in request.Args) psi.ArgumentList.Add(a);

            if (_profile.Credentials is { Count: > 0 })
                foreach (var cred in _profile.Credentials)
                    if (!string.IsNullOrWhiteSpace(cred.SecretEnv))
                        psi.Environment.Remove(cred.SecretEnv);

            if (_profile.PersistUserToolchains)
            {
                var tc = SandboxConventions.BuildWorkspaceToolchainEnv(_workspaceDir, OperatingSystem.IsWindows());
                foreach (var (k, v) in tc)
                {
                    if (k == "AORG_TOOLS_PATH_PREFIX")
                    {
                        var curPath = psi.Environment.TryGetValue("PATH", out var existing) ? existing : Environment.GetEnvironmentVariable("PATH") ?? "";
                        psi.Environment["PATH"] = string.IsNullOrEmpty(curPath) ? v : v + Path.PathSeparator + curPath;
                    }
                    else
                    {
                        psi.Environment[k] = v;
                    }
                }
            }

            if (_profile.Env is { Count: > 0 })
                foreach (var (k, v) in _profile.Env)
                    psi.Environment[k] = v;

            if (_hooks is not null)
                foreach (var (k, v) in _hooks.HostEnv)
                    psi.Environment[k] = v;

            if (request.ExtraEnv is { Count: > 0 })
                foreach (var (k, v) in request.ExtraEnv)
                    psi.Environment[k] = v;

            if (_profile.Credentials is { Count: > 0 })
                foreach (var cred in _profile.Credentials)
                    if (!string.IsNullOrWhiteSpace(cred.SecretEnv))
                        psi.Environment.Remove(cred.SecretEnv);

            Process? proc;
            try
            {
                proc = Process.Start(psi);
            }
            catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
            {
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Failed to start local sandbox process '{request.Command}': {ex.Message}", ex);
            }
            if (proc is null)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"Failed to start local sandbox process '{request.Command}'.");

            _provider.RecordAudit("exec", AgentName, ThreadKey, $"local stdio process started: {Truncate(request.Command, 120)}");
            await TouchLeaseAsync(ct).ConfigureAwait(false);
            return new LocalSandboxProcess(proc);
        }

        private sealed class LocalSandboxProcess : ISandboxProcess
        {
            private readonly Process _proc;
            private readonly StreamWriter _stdin;
            private readonly StreamReader _stdout;
            private int _disposed;

            public LocalSandboxProcess(Process proc)
            {
                _proc = proc;
                _stdin = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
                _stdout = proc.StandardOutput;
                _ = Task.Run(async () =>
                {
                    try { while (await _proc.StandardError.ReadLineAsync().ConfigureAwait(false) is not null) { } } catch { }
                });
            }

            public bool HasExited
            {
                get
                {
                    if (Volatile.Read(ref _disposed) != 0) return true;
                    try { return _proc.HasExited; } catch { return true; }
                }
            }

            public async Task WriteLineAsync(string line, CancellationToken ct = default)
            {
                using var cancelReg = ct.Register(() =>
                {
                    try { if (!_proc.HasExited) _proc.Kill(entireProcessTree: true); } catch { }
                });
                await _stdin.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
            }

            public async Task<string?> ReadLineAsync(CancellationToken ct = default)
                => await _stdout.ReadLineAsync(ct).ConfigureAwait(false);

            public Task KillAsync(CancellationToken ct = default)
            {
                try { if (!_proc.HasExited) _proc.Kill(entireProcessTree: true); } catch { }
                return Task.CompletedTask;
            }

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
                try { _stdin.Dispose(); } catch { }
                try { if (!_proc.HasExited) _proc.Kill(entireProcessTree: true); } catch { }
                try { _proc.Dispose(); } catch { }
                return ValueTask.CompletedTask;
            }
        }

        public Task<IReadOnlyList<SandboxFileEntry>> ListFilesAsync(string relativePath = ".", CancellationToken ct = default)
            => Task.FromResult(ListDirectoryEntries(_workspaceDir, relativePath, _profile.Workdir, _readOnlyRelPaths));

        public async Task<byte[]> ReadFileBytesAsync(string relativePath, long maxBytes = 10 * 1024 * 1024, CancellationToken ct = default)
        {
            var target = SandboxConventions.ResolveJailedPath(_workspaceDir, relativePath, _profile.Workdir);
            if (!File.Exists(target))
                throw new SandboxException(SandboxErrorCode.NotFound, $"File '{relativePath}' not found.");
            var info = new FileInfo(target);
            if (info.Length > maxBytes)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"File '{relativePath}' ({info.Length} bytes) exceeds max {maxBytes}.");
            return await File.ReadAllBytesAsync(target, ct).ConfigureAwait(false);
        }

        public async Task<string> ReadFileTextAsync(string relativePath, long maxBytes = 2 * 1024 * 1024, CancellationToken ct = default)
            => Encoding.UTF8.GetString(await ReadFileBytesAsync(relativePath, maxBytes, ct).ConfigureAwait(false));

        public async Task WriteFileBytesAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            var target = SandboxConventions.ResolveJailedPath(_workspaceDir, relativePath, _profile.Workdir);
            EnsureNotReadOnly(target, relativePath);
            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            await File.WriteAllBytesAsync(target, bytes.ToArray(), ct).ConfigureAwait(false);
            await TouchLeaseAsync(ct).ConfigureAwait(false);
        }

        public Task WriteFileTextAsync(string relativePath, string content, CancellationToken ct = default)
            => WriteFileBytesAsync(relativePath, Encoding.UTF8.GetBytes(content), ct);

        public async Task<bool> EditFileAsync(string relativePath, string oldText, string newText, CancellationToken ct = default)
        {
            var target = SandboxConventions.ResolveJailedPath(_workspaceDir, relativePath, _profile.Workdir);
            EnsureNotReadOnly(target, relativePath);
            if (!File.Exists(target))
                throw new SandboxException(SandboxErrorCode.NotFound, $"File '{relativePath}' not found.");
            var content = await File.ReadAllTextAsync(target, ct).ConfigureAwait(false);
            int idx = content.IndexOf(oldText, StringComparison.Ordinal);
            if (idx < 0) return false;
            var updated = content[..idx] + newText + content[(idx + oldText.Length)..];
            await File.WriteAllTextAsync(target, updated, ct).ConfigureAwait(false);
            await TouchLeaseAsync(ct).ConfigureAwait(false);
            return true;
        }

        public async Task<bool> DeleteFileAsync(string relativePath, CancellationToken ct = default)
        {
            var target = SandboxConventions.ResolveJailedPath(_workspaceDir, relativePath, _profile.Workdir);
            EnsureNotReadOnly(target, relativePath, checkDescendants: true);
            if (File.Exists(target))
            {
                File.Delete(target);
                await TouchLeaseAsync(ct).ConfigureAwait(false);
                return true;
            }
            if (Directory.Exists(target) && !string.Equals(Path.GetFullPath(target), Path.GetFullPath(_workspaceDir), StringComparison.Ordinal))
            {
                DeleteDirectoryForce(target);
                await TouchLeaseAsync(ct).ConfigureAwait(false);
                return true;
            }
            return false;
        }

        public Task<byte[]> ExportWorkspaceTarGzAsync(CancellationToken ct = default)
            => SandboxConventions.CreateTarGzFromDirectoryAsync(_workspaceDir, ct);

        public Task ImportWorkspaceTarGzAsync(ReadOnlyMemory<byte> tarGzBytes, CancellationToken ct = default)
            => SandboxConventions.ExtractTarGzToDirectoryAsync(tarGzBytes, _workspaceDir, ct);

        public async Task<SandboxLeaseRef> SnapshotAsync(CancellationToken ct = default)
        {
            string? archiveId = _lease.WorkspaceArchiveFileId;
            string? archiveScope = _lease.WorkspaceArchiveScope;
            if (_ctx.FileStore is not null && string.Equals(_ctx.Binding.WorkspaceArchive, "filestore", StringComparison.OrdinalIgnoreCase))
            {
                var tarGz = await ExportWorkspaceTarGzAsync(ct).ConfigureAwait(false);
                archiveScope = SandboxConventions.ArchiveScope(AgentName, _ctx.OrgScope);
                var stored = await _ctx.FileStore.PutBytesAsync(archiveScope, tarGz, "application/gzip",
                    $"{SandboxConventions.SafeToken(ThreadKey)}.tar.gz", ct).ConfigureAwait(false);
                archiveId = stored.Id;
                WriteArchiveGen(_metaDir, archiveId);
            }
            var snapId = $"snap_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..8]}";
            _lease = _lease with
            {
                State = "snapshotted",
                SnapshotId = snapId,
                WorkspaceArchiveFileId = archiveId,
                WorkspaceArchiveScope = archiveScope,
                LastActiveUtc = DateTimeOffset.UtcNow
            };
            await _ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
            _provider.RecordAudit("snapshot", AgentName, ThreadKey,
                $"Snapshotted sandbox '{SandboxId}' -> snapshot={snapId}, archive={archiveId ?? "none"}.",
                new Dictionary<string, string> { ["snapshotId"] = snapId, ["archiveFileId"] = archiveId ?? "" });
            return _lease;
        }

        public async Task DestroyAsync(bool purgeWorkspace = false, CancellationToken ct = default)
        {
            RevokeHooks();
            if (purgeWorkspace)
            {
                var instanceDir = Path.GetDirectoryName(_workspaceDir);
                if (!string.IsNullOrEmpty(instanceDir) && Directory.Exists(instanceDir))
                    DeleteDirectoryForce(instanceDir);
                await _ctx.LeaseStore.DeleteAsync(AgentName, ThreadKey, ct).ConfigureAwait(false);
            }
            else
            {
                _lease = _lease with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow };
                await _ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
            }
            _provider.RecordAudit("lifecycle", AgentName, ThreadKey, $"Destroyed sandbox '{SandboxId}' (purge={purgeWorkspace}).");
        }

        public ValueTask DisposeAsync()
        {
            RevokeHooks();
            return ValueTask.CompletedTask;
        }

        private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
    }
}
