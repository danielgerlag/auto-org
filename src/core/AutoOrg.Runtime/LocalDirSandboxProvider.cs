using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public sealed class LocalDirSandboxProvider : SandboxProviderBase
{
    private readonly string _rootDir;

    internal string PosixShellPath { get; set; } = "/bin/sh";

    public override string BackendName => "local_dir";
    public override string BackendDescription => $"local_dir ({_rootDir})";

    public LocalDirSandboxProvider(SandboxProviderContext ctx) : base(ctx)
    {
        var baseRoot = !string.IsNullOrWhiteSpace(ctx.Binding.RootDir)
            ? SandboxConventions.ResolvePath(ctx.Binding.RootDir, ctx.BaseDirectory)
            : Path.Combine(Path.GetTempPath(), "autoorg-sandboxes");
        _rootDir = !string.IsNullOrWhiteSpace(ctx.OrgScope)
            ? Path.Combine(baseRoot, SandboxConventions.SafeToken(ctx.OrgScope))
            : baseRoot;
        Directory.CreateDirectory(_rootDir);
    }

    internal bool TrustLocalExec =>
        Context.Binding.Options is not null
        && Context.Binding.Options.TryGetValue("trust_local_exec", out var raw)
        && string.Equals(raw.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    private readonly record struct InstancePaths(string InstanceDir)
    {
        public string Workspace => Path.Combine(InstanceDir, "workspace");
        public string Meta => Path.Combine(InstanceDir, ".aorg-meta");
    }

    private InstancePaths PathsFor(string agentName, string threadKey)
        => new(Path.Combine(_rootDir, SandboxConventions.SafeToken(agentName), SandboxConventions.SafeToken(threadKey)));

    private static string? ReadArchiveGen(string metaDir)
    {
        var p = Path.Combine(metaDir, "archive-gen.txt");
        return File.Exists(p) ? File.ReadAllText(p).Trim() : null;
    }

    private static void WriteArchiveGen(string metaDir, string archiveId)
    {
        Directory.CreateDirectory(metaDir);
        File.WriteAllText(Path.Combine(metaDir, "archive-gen.txt"), archiveId.Trim());
    }

    private protected override async Task<SandboxAcquireResult> AcquireUnderGateAsync(
        string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct)
    {
        var profileHash = SandboxConventions.ComputeProfileHash(profile, Context.BaseDirectory);
        var paths = PathsFor(agentName, threadKey);
        var workspaceDir = paths.Workspace;
        var metaDir = paths.Meta;
        var workspaceExisted = Directory.Exists(workspaceDir) && Directory.EnumerateFileSystemEntries(workspaceDir).Any();

        var existing = await Context.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        var sandboxId = existing?.SandboxId ?? SandboxConventions.ComputeSandboxId(BackendName, agentName, threadKey, Context.OrgScope);
        bool created = existing is null;
        bool hydrated = false;
        int migrationCount = existing?.MigrationCount ?? 0;

        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(metaDir);

        // Node A -> Node B -> Node A reconciliation: compare locally applied archive generation against the durable lease.
        bool archiveIsNewer = !workspaceExisted
                              || !string.Equals(ReadArchiveGen(metaDir), existing?.WorkspaceArchiveFileId, StringComparison.Ordinal);
        if (archiveIsNewer && await LoadArchiveAsync(existing, ct).ConfigureAwait(false) is { } tarGz)
        {
            // Replace stale local contents completely (including files deleted on another node).
            SandboxWorkspaceFiles.DeleteDirectoryForce(workspaceDir);
            await SandboxConventions.ExtractTarGzToDirectoryAsync(tarGz, workspaceDir, ct).ConfigureAwait(false);
            WriteArchiveGen(metaDir, existing!.WorkspaceArchiveFileId!);
            hydrated = true;
            migrationCount = CountMigrations(existing);
            RecordAudit("hydrate", agentName, threadKey,
                $"Hydrated workspace from file archive '{existing.WorkspaceArchiveFileId}' (migrations={migrationCount}).",
                new Dictionary<string, string> { ["archiveFileId"] = existing.WorkspaceArchiveFileId!, ["fromNode"] = existing.HostNode });
        }

        // Seed on first creation or when the workspace is newly initialized; a hydrated workspace only gets its
        // read-only markers back.
        var readOnlyRelPaths = LoadReadOnlySet(metaDir);
        if (profile.SeedFiles is { Count: > 0 } seeds && (hydrated || created || !workspaceExisted))
        {
            var rootFull = Path.GetFullPath(workspaceDir);
            void MarkReadOnly(string file)
            {
                readOnlyRelPaths.Add(SandboxWorkspaceFiles.RelativePosixPath(rootFull, file));
                new FileInfo(file).IsReadOnly = true;
            }

            try
            {
                if (hydrated)
                    ReapplyReadOnlySeedMarkers(rootFull, profile, MarkReadOnly);
                else
                    await SandboxWorkspaceFiles.CopySeedFilesAsync(Context, seeds, profile.Workdir, rootFull,
                        (file, seed) => { if (seed.ReadOnly) MarkReadOnly(file); }, ct).ConfigureAwait(false);
                SaveReadOnlySet(metaDir, readOnlyRelPaths);
            }
            catch when (!workspaceExisted)
            {
                // A half-seeded workspace would look initialized to the next acquire.
                SandboxWorkspaceFiles.DeleteDirectoryForce(workspaceDir);
                throw;
            }
        }

        // Run optional setup_script once per profile initialization on local_dir
        var setupMarker = Path.Combine(metaDir, $"setup-{profileHash}.done");
        if (!string.IsNullOrWhiteSpace(profile.SetupScript) && !File.Exists(setupMarker))
        {
            var scriptPath = SandboxConventions.ResolvePath(profile.SetupScript, Context.BaseDirectory);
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
                await File.WriteAllTextAsync(setupMarker, DateTimeOffset.UtcNow.ToString("O"), ct).ConfigureAwait(false);
            }
        }

        var (hooks, hooksMinted) = ReuseOrMintHooks(profile, agentName, threadKey, profileHash, sandboxId, stillRunning: !created && !hydrated);
        try
        {
            var lease = BuildLease(agentName, threadKey, profile, profileHash, sandboxId, existing, migrationCount,
                new Dictionary<string, string> { ["workspaceDir"] = workspaceDir });
            await Context.LeaseStore.SaveAsync(lease, ct).ConfigureAwait(false);

            var sbx = new LocalDirSandbox(this, profile, workspaceDir, metaDir, readOnlyRelPaths, lease, hooks);
            Activate(sbx);
            RecordAudit("lifecycle", agentName, threadKey,
                created ? $"Created local_dir sandbox '{lease.SandboxId}' (profile={profile.Name})."
                        : hydrated ? $"Migrated & hydrated local_dir sandbox '{lease.SandboxId}' on node '{Context.HostNodeId}'."
                                   : $"Reattached local_dir sandbox '{lease.SandboxId}'.",
                new Dictionary<string, string> { ["sandboxId"] = lease.SandboxId, ["profile"] = profile.Name, ["hydrated"] = hydrated.ToString() });

            return new SandboxAcquireResult(sbx, lease, created, hydrated);
        }
        catch
        {
            if (hooksMinted) RevokeQuietly(hooks);
            throw;
        }
    }

    public override async Task<SandboxLeaseRef?> SnapshotAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        if (GetActive(agentName, threadKey) is { } sbx)
            return await sbx.SnapshotAsync(ct).ConfigureAwait(false);

        var lease = await Context.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        var paths = PathsFor(agentName, threadKey);
        return lease is null || !Directory.Exists(paths.Workspace)
            ? lease
            : await SnapshotWorkspaceAsync(lease, paths.Workspace, paths.Meta, ct).ConfigureAwait(false);
    }

    private async Task<SandboxLeaseRef> SnapshotWorkspaceAsync(
        SandboxLeaseRef lease, string workspaceDir, string metaDir, CancellationToken ct)
    {
        var archiveId = lease.WorkspaceArchiveFileId;
        var archiveScope = lease.WorkspaceArchiveScope;
        if (ArchivesToFileStore)
        {
            var tarGz = await SandboxConventions.CreateTarGzFromDirectoryAsync(workspaceDir, ct).ConfigureAwait(false);
            (archiveId, archiveScope) = await StoreArchiveAsync(lease.AgentName, lease.ThreadKey, tarGz, ct).ConfigureAwait(false);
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
        await Context.LeaseStore.SaveAsync(updated, ct).ConfigureAwait(false);
        RecordAudit("snapshot", lease.AgentName, lease.ThreadKey,
            $"Snapshotted local_dir sandbox '{lease.SandboxId}' -> snapshot={updated.SnapshotId}, archive={archiveId ?? "none"}.",
            new Dictionary<string, string> { ["snapshotId"] = updated.SnapshotId, ["archiveFileId"] = archiveId ?? "" });
        return updated;
    }

    internal override Task DestroyBackendAsync(SandboxLeaseRef lease, bool purgeWorkspace, CancellationToken ct)
    {
        if (purgeWorkspace) SandboxWorkspaceFiles.DeleteDirectoryForce(PathsFor(lease.AgentName, lease.ThreadKey).InstanceDir);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Releases sandboxes opened by this process. The workspace directory stays, so a failed snapshot does not
    /// block revoking the sandbox's proxy and identity tokens.
    /// </summary>
    public override Task<int> ReapIdleAsync(TimeSpan idleTtl, bool snapshotOnIdle, CancellationToken ct = default)
        => ReapIdleLeasesAsync(idleTtl,
            lease => GetActive(lease.AgentName, lease.ThreadKey) is not null,
            async (lease, active, _) =>
            {
                if (active is null) return false;
                // Another node owns a migrated workspace; archiving this stale copy would overwrite its work.
                if (snapshotOnIdle && string.Equals(lease.HostNode, Context.HostNodeId, StringComparison.Ordinal))
                {
                    try
                    {
                        await active.SnapshotAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        RecordAudit("lifecycle", lease.AgentName, lease.ThreadKey,
                            $"Snapshot before idle reap failed for local_dir sandbox '{lease.SandboxId}': {ex.Message}");
                    }
                }
                active.RevokeHooks();
                Deactivate(active);
                return true;
            }, ct);

    public override Task<IReadOnlyList<SandboxFileEntry>?> ListWorkspaceFilesAsync(
        string agentName, string threadKey, string relativePath = ".", CancellationToken ct = default)
    {
        var paths = PathsFor(agentName, threadKey);
        return GetActive(agentName, threadKey) is null && Directory.Exists(paths.Workspace)
            ? Task.FromResult<IReadOnlyList<SandboxFileEntry>?>(
                SandboxWorkspaceFiles.List(paths.Workspace, relativePath, "/workspace", LoadReadOnlySet(paths.Meta)))
            : base.ListWorkspaceFilesAsync(agentName, threadKey, relativePath, ct);
    }

    public override Task<(byte[] Bytes, string FileName)?> ReadWorkspaceFileAsync(
        string agentName, string threadKey, string relativePath, long maxBytes = 256 * 1024, CancellationToken ct = default)
    {
        var paths = PathsFor(agentName, threadKey);
        return GetActive(agentName, threadKey) is null && Directory.Exists(paths.Workspace)
            ? SandboxWorkspaceFiles.ReadPreviewAsync(paths.Workspace, relativePath, maxBytes, ct)
            : base.ReadWorkspaceFileAsync(agentName, threadKey, relativePath, maxBytes, ct);
    }

    private static HashSet<string> LoadReadOnlySet(string metaDir)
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

    private static void SaveReadOnlySet(string metaDir, HashSet<string> set)
    {
        Directory.CreateDirectory(metaDir);
        File.WriteAllText(Path.Combine(metaDir, "readonly.json"), JsonSerializer.Serialize(set.OrderBy(x => x, StringComparer.Ordinal)));
    }

    private static void ReapplyReadOnlySeedMarkers(string rootFull, SandboxProfileEntry profile, Action<string> markReadOnly)
    {
        foreach (var sf in profile.SeedFiles!.Where(sf => sf.ReadOnly))
        {
            var dest = SandboxConventions.ResolveJailedPath(rootFull, sf.DestinationPath, profile.Workdir);
            if (Directory.Exists(dest))
            {
                foreach (var file in Directory.EnumerateFiles(dest, "*", SearchOption.AllDirectories)) markReadOnly(file);
            }
            else if (File.Exists(dest))
            {
                markReadOnly(dest);
            }
        }
    }

    private static void ScrubCredentialSecrets(IDictionary<string, string?> env, SandboxProfileEntry profile)
    {
        foreach (var cred in profile.Credentials ?? [])
            if (!string.IsNullOrWhiteSpace(cred.SecretEnv))
                env.Remove(cred.SecretEnv);
    }

    /// <summary>Layers toolchain, profile, hook and per-call variables over the inherited host environment.</summary>
    private static void ApplyEnvironment(
        IDictionary<string, string?> env,
        string workspaceRoot,
        SandboxProfileEntry profile,
        SandboxRuntimeHooks? hooks,
        IReadOnlyDictionary<string, string>? extraEnv)
    {
        if (profile.PersistUserToolchains)
        {
            foreach (var (k, v) in SandboxConventions.BuildWorkspaceToolchainEnv(workspaceRoot, OperatingSystem.IsWindows()))
            {
                if (k == "AORG_TOOLS_PATH_PREFIX")
                {
                    var curPath = env.TryGetValue("PATH", out var existing) ? existing : Environment.GetEnvironmentVariable("PATH");
                    env["PATH"] = string.IsNullOrEmpty(curPath) ? v : v + Path.PathSeparator + curPath;
                }
                else
                {
                    env[k] = v;
                }
            }
        }
        foreach (var layer in new[] { profile.Env, hooks?.HostEnv, extraEnv })
            foreach (var (k, v) in layer ?? new Dictionary<string, string>())
                env[k] = v;

        // Scrub AFTER all merges so neither the host environment, profile.Env nor extraEnv can expose a secret.
        ScrubCredentialSecrets(env, profile);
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

        ApplyEnvironment(psi.Environment, workspaceRoot, profile, hooks, extraEnv);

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

    private sealed class LocalDirSandbox(
        LocalDirSandboxProvider owner,
        SandboxProfileEntry profile,
        string workspaceDir,
        string metaDir,
        HashSet<string> readOnlyRelPaths,
        SandboxLeaseRef lease,
        SandboxRuntimeHooks? hooks) : SandboxBase(owner, profile, readOnlyRelPaths, lease, hooks), IInteractiveExecSandbox
    {
        private readonly LocalDirSandboxProvider _provider = owner;

        public override string Workdir => workspaceDir;

        private string Resolve(string relativePath)
            => SandboxConventions.ResolveJailedPath(workspaceDir, relativePath, Profile.Workdir);

        protected override void EnsureWritable(string relativePath, bool checkDescendants = false)
        {
            var fullPath = Resolve(relativePath);
            var rel = SandboxWorkspaceFiles.RelativePosixPath(Path.GetFullPath(workspaceDir), fullPath).TrimEnd('/');
            if (ReadOnlyPaths.Contains(rel) || (File.Exists(fullPath) && new FileInfo(fullPath).IsReadOnly))
                throw new SandboxException(SandboxErrorCode.ReadOnlyViolation, $"Path '{relativePath}' is read-only.");
            if (!checkDescendants || !Directory.Exists(fullPath)) return;
            var prefix = rel is "." or "" ? "" : rel + "/";
            if (ReadOnlyPaths.Any(ro => ro.StartsWith(prefix, StringComparison.Ordinal))
                || Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories).Any(child => new FileInfo(child).IsReadOnly))
                throw new SandboxException(SandboxErrorCode.ReadOnlyViolation, $"Directory '{relativePath}' contains read-only files.");
        }

        private void EnsureLocalExecTrusted(string what)
        {
            if (!_provider.TrustLocalExec && !string.Equals(Profile.Egress, "allow_all", StringComparison.OrdinalIgnoreCase))
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"local_dir cannot enforce OS/network isolation for {what} under egress='{Profile.Egress}'. " +
                    "Use backend='docker' (or k8s_agent_sandbox) for isolated execution, or set [sandboxes].trust_local_exec = true for trusted local development.");
        }

        private string ResolveWorkingDirectory(string? workingDirectory)
        {
            var wd = string.IsNullOrWhiteSpace(workingDirectory) ? workspaceDir : Resolve(workingDirectory);
            return Directory.Exists(wd)
                ? wd
                : throw new SandboxException(SandboxErrorCode.NotFound, $"Working directory '{workingDirectory}' not found.");
        }

        public override async Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
        {
            EnsureLocalExecTrusted("shell commands");
            var wd = ResolveWorkingDirectory(request.WorkingDirectory);
            var res = await RunLocalCommandAsync(request.Command, workspaceDir, wd, Profile, request.TimeoutSeconds, request.ExtraEnv, ActiveHooks, ct, _provider.PosixShellPath, request.Argv).ConfigureAwait(false);
            _provider.RecordAudit("exec", AgentName, ThreadKey,
                $"exec exit={res.ExitCode} ({res.DurationMs}ms): {Truncate(request.Command, 120)}",
                new Dictionary<string, string> { ["exitCode"] = res.ExitCode.ToString(), ["durationMs"] = res.DurationMs.ToString() });
            await TouchLeaseAsync(ct).ConfigureAwait(false);
            return res;
        }

        public async Task<ISandboxProcess> StartProcessAsync(SandboxProcessRequest request, CancellationToken ct = default)
        {
            EnsureLocalExecTrusted("child processes");
            var wd = ResolveWorkingDirectory(request.WorkingDirectory);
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

            ApplyEnvironment(psi.Environment, workspaceDir, Profile, ActiveHooks, request.ExtraEnv);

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

        public override Task<IReadOnlyList<SandboxFileEntry>> ListFilesAsync(string relativePath = ".", CancellationToken ct = default)
            => Task.FromResult(SandboxWorkspaceFiles.List(workspaceDir, relativePath, Profile.Workdir, ReadOnlyPaths));

        public override async Task<byte[]> ReadFileBytesAsync(string relativePath, long maxBytes = 10 * 1024 * 1024, CancellationToken ct = default)
        {
            var target = Resolve(relativePath);
            if (!File.Exists(target))
                throw new SandboxException(SandboxErrorCode.NotFound, $"File '{relativePath}' not found.");
            var info = new FileInfo(target);
            if (info.Length > maxBytes)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"File '{relativePath}' ({info.Length} bytes) exceeds max {maxBytes}.");
            return await File.ReadAllBytesAsync(target, ct).ConfigureAwait(false);
        }

        public override async Task WriteFileBytesAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            EnsureWritable(relativePath);
            var target = Resolve(relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllBytesAsync(target, bytes, ct).ConfigureAwait(false);
            await TouchLeaseAsync(ct).ConfigureAwait(false);
        }

        public override async Task<bool> DeleteFileAsync(string relativePath, CancellationToken ct = default)
        {
            EnsureWritable(relativePath, checkDescendants: true);
            var target = Resolve(relativePath);
            if (string.Equals(target, Path.GetFullPath(workspaceDir), StringComparison.Ordinal))
                throw new SandboxException(SandboxErrorCode.PathJailViolation, "Cannot delete workspace root.");
            if (File.Exists(target)) File.Delete(target);
            else if (Directory.Exists(target)) SandboxWorkspaceFiles.DeleteDirectoryForce(target);
            else return false;
            await TouchLeaseAsync(ct).ConfigureAwait(false);
            return true;
        }

        public override Task<byte[]> ExportWorkspaceTarGzAsync(CancellationToken ct = default)
            => SandboxConventions.CreateTarGzFromDirectoryAsync(workspaceDir, ct);

        public override Task ImportWorkspaceTarGzAsync(ReadOnlyMemory<byte> tarGzBytes, CancellationToken ct = default)
            => SandboxConventions.ExtractTarGzToDirectoryAsync(tarGzBytes, workspaceDir, ct);

        public override async Task<SandboxLeaseRef> SnapshotAsync(CancellationToken ct = default)
        {
            UpdateLease(await _provider.SnapshotWorkspaceAsync(CurrentLease, workspaceDir, metaDir, ct).ConfigureAwait(false));
            return CurrentLease;
        }

        private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
    }
}
