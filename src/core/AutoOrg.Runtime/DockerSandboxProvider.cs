using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

/// <summary>
/// Cross-OS portable OCI container sandbox provider supporting Docker Desktop, Podman, OrbStack,
/// Rancher Desktop, and Linux Docker Engine on macOS, Linux, and Windows.
/// Features:
/// - Cached profile image baking (`image` + optional `devcontainer.json` + `setup_script`)
/// - Per-(agent, thread_key) persistent named volume at `/workspace` + workspace-local toolchains
/// - `[files]` tar.gz workspace archiving & hydration for seamless Node A -> Node B migration
/// - Optional overlayfs container image snapshotting (`snapshot_on_idle`)
/// - Hardened execution (`--cap-drop=ALL`, `no-new-privileges`, CPU/memory/PID limits, egress isolation)
/// </summary>
public sealed class DockerSandboxProvider : IAgentSandboxProvider
{
    private readonly SandboxProviderContext _ctx;
    private readonly string _cli;
    private readonly ConcurrentDictionary<string, DockerSandbox> _active = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _profileBuildLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<SandboxAuditEvent> _audit = new();
    private const int MaxAuditEvents = 1000;

    public string BackendName => "docker";
    public string BackendDescription => $"docker ({_cli})";

    public DockerSandboxProvider(SandboxProviderContext ctx)
    {
        _ctx = ctx;
        _cli = !string.IsNullOrWhiteSpace(ctx.Binding.ContainerCli)
            ? ctx.Binding.ContainerCli.Trim()
            : "docker";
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
        var existingLease = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        var sandboxId = existingLease?.SandboxId ?? SandboxConventions.ComputeSandboxId(BackendName, agentName, threadKey, _ctx.OrgScope);
        var containerName = sandboxId;
        var volumeName = $"aorg-ws-{sandboxId["aorg-sbx-".Length..]}";
        var workdir = string.IsNullOrWhiteSpace(profile.Workdir) ? "/workspace" : profile.Workdir;

        bool created = existingLease is null;
        bool hydrated = false;
        int migrationCount = existingLease?.MigrationCount ?? 0;

        var image = await EnsureProfileImageAsync(profile, profileHash, ct).ConfigureAwait(false);
        var hooks = _ctx.AttachRuntimeHooks?.Invoke(profile, agentName, threadKey);
        try
        {
            // Check if container already exists locally on this node.
            var inspect = await RunCliAsync(["inspect", "-f", "{{.State.Running}}", containerName], timeoutSec: 15, ct: ct).ConfigureAwait(false);
            bool containerExists = inspect.ExitCode == 0;
            bool containerRunning = containerExists && string.Equals(inspect.Stdout.Trim(), "true", StringComparison.OrdinalIgnoreCase);

            if (containerExists && !containerRunning)
            {
                var startRes = await RunCliAsync(["start", containerName], timeoutSec: 30, ct: ct).ConfigureAwait(false);
                if (startRes.ExitCode != 0)
                {
                    await RunCliAsync(["rm", "-f", containerName], timeoutSec: 15, ct: ct).ConfigureAwait(false);
                    containerExists = false;
                }
            }

            var readOnlySet = LoadReadOnlyPathsFromLease(existingLease);
            var roMountRels = CollectReadOnlyMountRels(profile, workdir, readOnlySet);
            bool volumeExisted = false;

            if (!containerExists)
            {
                // Ensure named volume exists
                var volInspect = await RunCliAsync(["volume", "inspect", volumeName], timeoutSec: 15, ct: ct).ConfigureAwait(false);
                volumeExisted = volInspect.ExitCode == 0;
                if (!volumeExisted)
                    await RunCliOrThrowAsync(["volume", "create", volumeName], "create sandbox volume", 15, ct).ConfigureAwait(false);

                var runImage = !string.IsNullOrWhiteSpace(existingLease?.SnapshotId)
                               && await ImageExistsAsync(existingLease.SnapshotId, ct).ConfigureAwait(false)
                    ? existingLease.SnapshotId
                    : image;

                var args = new List<string>
                {
                    "run", "-d",
                    "--name", containerName,
                    "--label", "autoorg.sandbox=true",
                    "--label", $"autoorg.agent={agentName}",
                    "--label", $"autoorg.thread={threadKey}",
                    "--label", $"autoorg.profile={profile.Name}",
                    "--cap-drop=ALL",
                    "--security-opt=no-new-privileges",
                    "--pids-limit=256",
                    $"--cpus={profile.Cpu.ToString(CultureInfo.InvariantCulture)}",
                    $"--memory={profile.MemoryMb}m",
                    "-v", $"{volumeName}:{workdir}",
                    "-w", workdir
                };

                // Kernel-enforced :ro bind mounts for readonly host seed_files (immutable even to sandbox_exec!).
                foreach (var (hostSrc, containerDest, _) in ResolveReadOnlyBindMounts(profile, workdir))
                    args.AddRange(["-v", $"{hostSrc}:{containerDest}:ro"]);

                if (string.Equals(profile.Egress, "deny_all", StringComparison.OrdinalIgnoreCase))
                {
                    args.Add("--network=none");
                }
                else if (string.Equals(profile.Egress, "proxy_only", StringComparison.OrdinalIgnoreCase))
                {
                    // Fail closed if the isolated internal network cannot be created or inspected!
                    var internalNet = await EnsureInternalNetworkOrThrowAsync(ct).ConfigureAwait(false);
                    args.Add($"--network={internalNet}");
                }

                if (hooks is not null && !string.Equals(profile.Egress, "deny_all", StringComparison.OrdinalIgnoreCase))
                    args.Add("--add-host=host.docker.internal:host-gateway");

                if (profile.PersistUserToolchains)
                {
                    var tc = SandboxConventions.BuildWorkspaceToolchainEnv(workdir, isWindowsHost: false);
                    foreach (var (ek, ev) in tc)
                        args.AddRange(["-e", $"{ek}={ev}"]);
                }

                if (profile.Env is { Count: > 0 })
                {
                    var secretNames = new HashSet<string>(
                        (profile.Credentials ?? []).Select(c => c.SecretEnv).Where(s => !string.IsNullOrWhiteSpace(s))!,
                        StringComparer.Ordinal);
                    foreach (var (ek, ev) in profile.Env)
                        if (!secretNames.Contains(ek))
                            args.AddRange(["-e", $"{ek}={ev}"]);
                }

                if (hooks is not null)
                    foreach (var (ek, ev) in hooks.ContainerEnv)
                        args.AddRange(["-e", $"{ek}={ev}"]);

                args.Add(runImage);
                args.AddRange(["sh", "-c", "mkdir -p \"$PWD\" && trap 'exit 0' TERM INT; while :; do sleep 3600 & wait $!; done"]);

                await RunCliOrThrowAsync(args, "start sandbox container", 60, ct).ConfigureAwait(false);
            }

            // A -> B -> A reconciliation: check workspace archive generation EVEN when reusing an existing container/volume!
            if (existingLease is { WorkspaceArchiveFileId: not null and not "" } && _ctx.FileStore is not null)
            {
                var localGen = await ReadContainerArchiveGenAsync(containerName, workdir, ct).ConfigureAwait(false);
                if (!string.Equals(localGen, existingLease.WorkspaceArchiveFileId, StringComparison.Ordinal))
                {
                    var scope = existingLease.WorkspaceArchiveScope ?? SandboxConventions.ArchiveScope(agentName, _ctx.OrgScope);
                    var archived = await _ctx.FileStore.ReadBytesAsync(scope, existingLease.WorkspaceArchiveFileId, ct: ct).ConfigureAwait(false);
                    if (archived is { Bytes.Length: > 0 })
                    {
                        await ClearContainerWorkspaceForHydrationAsync(containerName, workdir, roMountRels, ct).ConfigureAwait(false);
                        await ImportTarGzIntoContainerAsync(containerName, workdir, archived.Value.Bytes, ct).ConfigureAwait(false);
                        await WriteContainerArchiveGenAsync(containerName, workdir, existingLease.WorkspaceArchiveFileId, ct).ConfigureAwait(false);
                        hydrated = true;
                        if (!string.Equals(existingLease.HostNode, _ctx.HostNodeId, StringComparison.Ordinal))
                            migrationCount++;
                        RecordAudit("hydrate", agentName, threadKey,
                            $"Hydrated Docker sandbox '{containerName}' from archive '{existingLease.WorkspaceArchiveFileId}' (migrations={migrationCount}).",
                            new Dictionary<string, string> { ["archiveFileId"] = existingLease.WorkspaceArchiveFileId, ["fromNode"] = existingLease.HostNode });
                    }
                }
            }

            if (!containerExists && (created || !volumeExisted) && !hydrated && profile.SeedFiles is { Count: > 0 })
                await SeedFilesIntoContainerAsync(containerName, workdir, profile, readOnlySet, ct).ConfigureAwait(false);

            var meta = new Dictionary<string, string>
            {
                ["container"] = containerName,
                ["volume"] = volumeName,
                ["image"] = image
            };
            if (readOnlySet.Count > 0)
                meta["readonlyPaths"] = JsonSerializer.Serialize(readOnlySet.OrderBy(x => x, StringComparer.Ordinal));

            var lease = new SandboxLeaseRef(
                SchemaVersion: 1,
                AgentName: agentName,
                ThreadKey: threadKey,
                ProfileName: profile.Name,
                ProfileHash: profileHash,
                Backend: BackendName,
                SandboxId: sandboxId,
                HostNode: _ctx.HostNodeId,
                State: "running",
                SnapshotId: existingLease?.SnapshotId,
                WorkspaceArchiveFileId: existingLease?.WorkspaceArchiveFileId,
                WorkspaceArchiveScope: existingLease?.WorkspaceArchiveScope,
                MigrationCount: migrationCount,
                CreatedAtUtc: existingLease?.CreatedAtUtc ?? now,
                LastActiveUtc: now,
                Metadata: meta);

            await _ctx.LeaseStore.SaveAsync(lease, ct).ConfigureAwait(false);
            var sbx = new DockerSandbox(this, _ctx, profile, containerName, volumeName, workdir, readOnlySet, roMountRels, lease, hooks);
            _active.AddOrUpdate(key, sbx, (_, prev) => { prev.RevokeHooks(); return sbx; });
            RecordAudit("lifecycle", agentName, threadKey,
                created ? $"Created Docker sandbox '{containerName}' (image={image})."
                        : hydrated ? $"Migrated & hydrated Docker sandbox '{containerName}' on node '{_ctx.HostNodeId}'."
                                   : $"Reattached Docker sandbox '{containerName}'.",
                new Dictionary<string, string> { ["container"] = containerName, ["image"] = image, ["hydrated"] = hydrated.ToString() });
            return new SandboxAcquireResult(sbx, lease, created, hydrated);
        }
        catch
        {
            try { hooks?.Revoke(); } catch { }
            throw;
        }
    }

    private const string InternalNetworkName = "aorg-sbx-internal";

    private async Task<string> EnsureInternalNetworkOrThrowAsync(CancellationToken ct)
    {
        var inspect = await RunCliAsync(["network", "inspect", InternalNetworkName], timeoutSec: 10, ct: ct).ConfigureAwait(false);
        if (inspect.ExitCode == 0) return InternalNetworkName;
        var create = await RunCliAsync(["network", "create", "--internal", InternalNetworkName], timeoutSec: 15, ct: ct).ConfigureAwait(false);
        if (create.ExitCode == 0) return InternalNetworkName;
        // Handle concurrent create race by re-inspecting before failing closed.
        var reinspect = await RunCliAsync(["network", "inspect", InternalNetworkName], timeoutSec: 10, ct: ct).ConfigureAwait(false);
        if (reinspect.ExitCode == 0) return InternalNetworkName;
        throw new SandboxException(SandboxErrorCode.ProviderError,
            $"Failed to create or inspect isolated Docker internal network '{InternalNetworkName}'; refusing to fall back to default bridge for egress='proxy_only'. Detail: {create.Stderr.Trim()}");
    }

    private List<(string HostSrc, string ContainerDest, string RelPath)> ResolveReadOnlyBindMounts(SandboxProfileEntry profile, string workdir)
    {
        var mounts = new List<(string, string, string)>();
        if (profile.SeedFiles is null) return mounts;
        foreach (var sf in profile.SeedFiles)
        {
            if (!sf.ReadOnly || string.IsNullOrWhiteSpace(sf.SourcePath)) continue;
            var srcFull = SandboxConventions.ResolvePath(sf.SourcePath, _ctx.BaseDirectory);
            if (!Directory.Exists(srcFull) && !File.Exists(srcFull)) continue;
            var (destAbs, destRel) = SandboxConventions.ResolveJailedPosixPath(workdir, sf.DestinationPath);
            if (destRel == ".") continue;
            mounts.Add((srcFull, destAbs, destRel));
        }
        return mounts;
    }

    private HashSet<string> CollectReadOnlyMountRels(SandboxProfileEntry profile, string workdir, HashSet<string> readOnlySet)
    {
        var rels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (hostSrc, _, destRel) in ResolveReadOnlyBindMounts(profile, workdir))
        {
            rels.Add(destRel);
            readOnlySet.Add(destRel);
            if (Directory.Exists(hostSrc))
            {
                foreach (var file in Directory.EnumerateFiles(hostSrc, "*", SearchOption.AllDirectories))
                {
                    var sub = Path.GetRelativePath(hostSrc, file).Replace('\\', '/');
                    readOnlySet.Add($"{destRel}/{sub}");
                }
            }
        }
        return rels;
    }

    internal async Task<string?> ReadContainerArchiveGenAsync(string containerName, string workdir, CancellationToken ct)
    {
        var r = await RunCliAsync(["exec", containerName, "sh", "-c", "cat \"$1/.aorg-archive-gen\" 2>/dev/null || true", "_", workdir.TrimEnd('/')], timeoutSec: 10, ct: ct).ConfigureAwait(false);
        var val = r.Stdout.Trim();
        return string.IsNullOrEmpty(val) ? null : val;
    }

    internal Task WriteContainerArchiveGenAsync(string containerName, string workdir, string archiveId, CancellationToken ct)
        => RunCliAsync(["exec", containerName, "sh", "-c", "printf '%s' \"$2\" > \"$1/.aorg-archive-gen\"", "_", workdir.TrimEnd('/'), archiveId], timeoutSec: 10, ct: ct);

    private async Task ClearContainerWorkspaceForHydrationAsync(string containerName, string workdir, HashSet<string> roMountRels, CancellationToken ct)
    {
        // Delete all mutable workspace entries while leaving kernel :ro bind-mount paths intact.
        var skipArgs = new List<string> { "exec", containerName, "sh", "-c",
            "w=\"$1\"; shift; for p in \"$w\"/* \"$w\"/.[!.]* \"$w\"/..?*; do [ -e \"$p\" ] || [ -L \"$p\" ] || continue; rel=\"${p#$w/}\"; skip=0; for r in \"$@\"; do case \"$rel\" in \"$r\"|\"$r\"/*) skip=1 ;; esac; done; [ \"$skip\" -eq 0 ] && rm -rf \"$p\" 2>/dev/null || true; done",
            "_", workdir.TrimEnd('/') };
        foreach (var r in roMountRels) skipArgs.Add(r);
        await RunCliAsync(skipArgs, timeoutSec: 30, ct: ct).ConfigureAwait(false);
    }

    private static HashSet<string> LoadReadOnlyPathsFromLease(SandboxLeaseRef? lease)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (lease?.Metadata is null || !lease.Metadata.TryGetValue("readonlyPaths", out var raw) || string.IsNullOrWhiteSpace(raw))
            return set;
        try
        {
            var items = JsonSerializer.Deserialize<List<string>>(raw);
            if (items is not null) foreach (var s in items) set.Add(s);
        }
        catch { }
        return set;
    }

    private async Task<string> EnsureProfileImageAsync(SandboxProfileEntry profile, string profileHash, CancellationToken ct)
    {
        var (baseImage, postCreateCmd) = ResolveImageAndDevcontainer(profile);
        var hasSetup = !string.IsNullOrWhiteSpace(profile.SetupScript) || !string.IsNullOrWhiteSpace(postCreateCmd);
        if (!hasSetup) return baseImage;

        var cachedTag = $"aorg-sbx-profile:{profileHash[..12]}";
        if (await ImageExistsAsync(cachedTag, ct).ConfigureAwait(false))
            return cachedTag;

        var gate = _profileBuildLocks.GetOrAdd(profileHash, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await ImageExistsAsync(cachedTag, ct).ConfigureAwait(false))
                return cachedTag;

            var builderName = $"aorg-sbx-bake-{profileHash[..12]}-{Guid.NewGuid().ToString("N")[..6]}";
            try
            {
                var setupCommands = new List<string>();
                if (!string.IsNullOrWhiteSpace(postCreateCmd))
                    setupCommands.Add(postCreateCmd);
                if (!string.IsNullOrWhiteSpace(profile.SetupScript))
                {
                    var scriptPath = SandboxConventions.ResolvePath(profile.SetupScript, _ctx.BaseDirectory);
                    var scriptBody = File.Exists(scriptPath)
                        ? await File.ReadAllTextAsync(scriptPath, ct).ConfigureAwait(false)
                        : profile.SetupScript;
                    setupCommands.Add(scriptBody);
                }
                var combinedScript = string.Join("\n", setupCommands);
                var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(combinedScript));
                await RunCliOrThrowAsync(
                    ["run", "--name", builderName, baseImage, "sh", "-ec", $"echo '{b64}' | base64 -d | sh -e"],
                    "bake sandbox profile image",
                    300,
                    ct).ConfigureAwait(false);
                await RunCliOrThrowAsync(["commit", builderName, cachedTag], "commit sandbox profile image", 60, ct).ConfigureAwait(false);
                return cachedTag;
            }
            finally
            {
                await RunCliAsync(["rm", "-f", builderName], timeoutSec: 15, ct: CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private (string Image, string? PostCreateCommand) ResolveImageAndDevcontainer(SandboxProfileEntry profile)
    {
        string? image = profile.Image;
        string? postCreate = null;
        if (!string.IsNullOrWhiteSpace(profile.DevcontainerPath))
        {
            var dcPath = SandboxConventions.ResolvePath(profile.DevcontainerPath, _ctx.BaseDirectory);
            if (File.Exists(dcPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(dcPath));
                if (string.IsNullOrWhiteSpace(image) && doc.RootElement.TryGetProperty("image", out var imgEl) && imgEl.ValueKind == JsonValueKind.String)
                    image = imgEl.GetString();
                if (doc.RootElement.TryGetProperty("postCreateCommand", out var pcEl))
                {
                    if (pcEl.ValueKind == JsonValueKind.String)
                        postCreate = pcEl.GetString();
                    else if (pcEl.ValueKind == JsonValueKind.Array)
                        postCreate = string.Join(" ", pcEl.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrEmpty(x)));
                }
            }
        }
        return (string.IsNullOrWhiteSpace(image) ? "python:3.12-slim" : image.Trim(), postCreate);
    }

    private async Task<bool> ImageExistsAsync(string tag, CancellationToken ct)
    {
        var r = await RunCliAsync(["image", "inspect", tag], timeoutSec: 15, ct: ct).ConfigureAwait(false);
        return r.ExitCode == 0;
    }

    private async Task SeedFilesIntoContainerAsync(
        string containerName,
        string workdir,
        SandboxProfileEntry profile,
        HashSet<string> readOnlySet,
        CancellationToken ct)
    {
        var staging = Path.Combine(Path.GetTempPath(), $"aorg-sbx-seed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            bool anyCopied = false;
            foreach (var sf in profile.SeedFiles!)
            {
                // Host readonly seeds are already kernel-enforced via `-v <src>:<dest>:ro` bind mounts!
                if (sf.ReadOnly && !string.IsNullOrWhiteSpace(sf.SourcePath)) continue;
                var dest = SandboxConventions.ResolveJailedPath(staging, sf.DestinationPath, workdir);
                if (!string.IsNullOrWhiteSpace(sf.SourcePath))
                {
                    var srcFull = SandboxConventions.ResolvePath(sf.SourcePath, _ctx.BaseDirectory);
                    if (Directory.Exists(srcFull))
                    {
                        Directory.CreateDirectory(dest);
                        foreach (var file in Directory.EnumerateFiles(srcFull, "*", SearchOption.AllDirectories))
                        {
                            var relSub = Path.GetRelativePath(srcFull, file);
                            var outFile = SandboxConventions.ResolveJailedPath(staging,
                                Path.Combine(Path.GetRelativePath(staging, dest), relSub), workdir);
                            var parent = Path.GetDirectoryName(outFile);
                            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                            File.Copy(file, outFile, overwrite: true);
                            anyCopied = true;
                        }
                    }
                    else if (File.Exists(srcFull))
                    {
                        var outFile = Directory.Exists(dest) ? Path.Combine(dest, Path.GetFileName(srcFull)) : dest;
                        var parent = Path.GetDirectoryName(outFile);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                        File.Copy(srcFull, outFile, overwrite: true);
                        anyCopied = true;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(sf.FileStoreScope) && !string.IsNullOrWhiteSpace(sf.FileId) && _ctx.FileStore is not null)
                {
                    var loaded = await _ctx.FileStore.ReadBytesAsync(sf.FileStoreScope, sf.FileId, ct: ct).ConfigureAwait(false);
                    if (loaded is { } item)
                    {
                        var outFile = Directory.Exists(dest) ? Path.Combine(dest, item.Descriptor.Filename ?? item.Descriptor.Id) : dest;
                        var parent = Path.GetDirectoryName(outFile);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                        await File.WriteAllBytesAsync(outFile, item.Bytes, ct).ConfigureAwait(false);
                        anyCopied = true;
                        if (sf.ReadOnly) readOnlySet.Add(Path.GetRelativePath(staging, outFile).Replace('\\', '/'));
                    }
                }
            }

            if (anyCopied)
            {
                var tarGz = await SandboxConventions.CreateTarGzFromDirectoryAsync(staging, ct).ConfigureAwait(false);
                await ImportTarGzIntoContainerAsync(containerName, workdir, tarGz, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (Directory.Exists(staging)) LocalDirSandboxProvider.DeleteDirectoryForce(staging);
        }
    }

    internal async Task<byte[]> ExportTarGzFromContainerAsync(string containerName, string workdir, HashSet<string>? excludeRels, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(_cli)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add(containerName);
        psi.ArgumentList.Add("tar");
        psi.ArgumentList.Add("-czf");
        psi.ArgumentList.Add("-");
        psi.ArgumentList.Add("--exclude=./.aorg-archive-gen");
        if (excludeRels is { Count: > 0 })
            foreach (var rel in excludeRels)
                psi.ArgumentList.Add($"--exclude=./{rel}");
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(workdir);
        psi.ArgumentList.Add(".");
        using var proc = Process.Start(psi) ?? throw new SandboxException(SandboxErrorCode.ProviderError, "Failed to export container workspace.");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));
        using var ms = new MemoryStream();
        var copyTask = proc.StandardOutput.BaseStream.CopyToAsync(ms, timeoutCts.Token);
        var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
        try
        {
            await Task.WhenAll(copyTask, errTask, proc.WaitForExitAsync(timeoutCts.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new SandboxException(SandboxErrorCode.ExecTimeout, "tar export timed out.");
        }
        var err = await errTask.ConfigureAwait(false);
        if (proc.ExitCode != 0)
            throw new SandboxException(SandboxErrorCode.ProviderError, $"tar export failed (exit={proc.ExitCode}): {err}");
        return ms.ToArray();
    }

    internal async Task ImportTarGzIntoContainerAsync(string containerName, string workdir, ReadOnlyMemory<byte> tarGz, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(_cli)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in new[] { "exec", "-i", containerName, "tar", "-xzf", "-", "-C", workdir })
            psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new SandboxException(SandboxErrorCode.ProviderError, "Failed to import container workspace.");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));

        // Drain stdout & stderr concurrently while writing stdin to prevent OS pipe buffer deadlocks.
        var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
        try
        {
            await proc.StandardInput.BaseStream.WriteAsync(tarGz, timeoutCts.Token).ConfigureAwait(false);
            await proc.StandardInput.BaseStream.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
            proc.StandardInput.Close();
            await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(timeoutCts.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new SandboxException(SandboxErrorCode.ExecTimeout, "tar import timed out.");
        }
        var err = await errTask.ConfigureAwait(false);
        if (proc.ExitCode != 0)
            throw new SandboxException(SandboxErrorCode.ProviderError, $"tar import failed (exit={proc.ExitCode}): {err}");
    }

    public async Task<SandboxLeaseRef?> SnapshotAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        if (_active.TryGetValue(ActiveKey(agentName, threadKey), out var sbx))
            return await sbx.SnapshotAsync(ct).ConfigureAwait(false);
        return await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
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
        await RunCliAsync(["rm", "-f", existing.SandboxId], timeoutSec: 20, ct: ct).ConfigureAwait(false);
        if (purgeWorkspace)
        {
            var vol = existing.Metadata?.GetValueOrDefault("volume") ?? $"aorg-ws-{existing.SandboxId["aorg-sbx-".Length..]}";
            await RunCliAsync(["volume", "rm", "-f", vol], timeoutSec: 15, ct: ct).ConfigureAwait(false);
            await _ctx.LeaseStore.DeleteAsync(agentName, threadKey, ct).ConfigureAwait(false);
        }
        else
        {
            await _ctx.LeaseStore.SaveAsync(existing with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow }, ct).ConfigureAwait(false);
        }
        RecordAudit("lifecycle", agentName, threadKey, $"Destroyed Docker sandbox '{existing.SandboxId}' (purge={purgeWorkspace}).");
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
                await RunCliAsync(["stop", "-t", "5", sbx.SandboxId], timeoutSec: 15, ct: ct).ConfigureAwait(false);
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

        var lease = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (lease?.WorkspaceArchiveFileId is not null && _ctx.FileStore is not null)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"aorg-dsbx-list-{Guid.NewGuid():N}");
            try
            {
                var data = await _ctx.FileStore.ReadBytesAsync(lease.WorkspaceArchiveScope ?? $"__sandbox__:{agentName}", lease.WorkspaceArchiveFileId, ct: ct).ConfigureAwait(false);
                if (data is null) return null;
                await SandboxConventions.ExtractTarGzToDirectoryAsync(data.Value.Bytes, tempDir, ct).ConfigureAwait(false);
                return LocalDirSandboxProvider.ListDirectoryEntries(tempDir, relativePath, "/workspace", new HashSet<string>(StringComparer.Ordinal));
            }
            finally { if (Directory.Exists(tempDir)) LocalDirSandboxProvider.DeleteDirectoryForce(tempDir); }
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

        var lease = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (lease?.WorkspaceArchiveFileId is not null && _ctx.FileStore is not null)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"aorg-dsbx-read-{Guid.NewGuid():N}");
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
            finally { if (Directory.Exists(tempDir)) LocalDirSandboxProvider.DeleteDirectoryForce(tempDir); }
        }
        return null;
    }

    public IReadOnlyList<SandboxAuditEvent> GetAuditEvents(string? agentName = null, string? threadKey = null, int limit = 200)
        => _audit
            .Where(e => (string.IsNullOrWhiteSpace(agentName) || string.Equals(e.AgentName, agentName, StringComparison.Ordinal))
                     && (string.IsNullOrWhiteSpace(threadKey) || string.Equals(e.ThreadKey, threadKey, StringComparison.Ordinal)))
            .TakeLast(Math.Clamp(limit, 1, MaxAuditEvents))
            .ToList();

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

    internal async Task<SandboxExecResult> RunCliAsync(IReadOnlyList<string> args, int timeoutSec = 60, byte[]? stdinBytes = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var psi = new ProcessStartInfo(_cli)
        {
            RedirectStandardInput = stdinBytes is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new SandboxException(SandboxErrorCode.ProviderError, $"Failed to start container CLI '{_cli}'.");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSec, 1, 600)));

        // Start draining stdout & stderr BEFORE writing stdin to prevent pipe buffer deadlocks.
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

        bool timedOut = false;
        try
        {
            if (stdinBytes is not null)
            {
                await proc.StandardInput.BaseStream.WriteAsync(stdinBytes, timeoutCts.Token).ConfigureAwait(false);
                await proc.StandardInput.BaseStream.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
                proc.StandardInput.Close();
            }
            await Task.WhenAll(stdoutTask, stderrTask, proc.WaitForExitAsync(timeoutCts.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            timedOut = true;
            try { proc.Kill(entireProcessTree: true); } catch { }
        }
        var stdout = timedOut ? "" : await stdoutTask.ConfigureAwait(false);
        var stderr = timedOut ? $"Container CLI timed out after {timeoutSec}s." : await stderrTask.ConfigureAwait(false);
        sw.Stop();
        return new SandboxExecResult(timedOut ? -1 : proc.ExitCode, stdout, stderr, sw.ElapsedMilliseconds, timedOut);
    }

    private async Task<SandboxExecResult> RunCliOrThrowAsync(IReadOnlyList<string> args, string action, int timeoutSec, CancellationToken ct)
    {
        var r = await RunCliAsync(args, timeoutSec, ct: ct).ConfigureAwait(false);
        if (r.ExitCode != 0)
            throw new SandboxException(SandboxErrorCode.ProviderError, $"Failed to {action} (exit={r.ExitCode}): {r.Stderr.Trim()}");
        return r;
    }

    private static string ResolveContainerPath(string workdir, string relativePath)
        => SandboxConventions.ResolveJailedPosixPath(workdir, relativePath).AbsolutePath;

    private sealed class DockerSandbox : IAgentSandbox
    {
        private readonly DockerSandboxProvider _provider;
        private readonly SandboxProviderContext _ctx;
        private readonly SandboxProfileEntry _profile;
        private readonly string _containerName;
        private readonly string _volumeName;
        private readonly string _workdir;
        private readonly HashSet<string> _readOnlySet;
        private readonly HashSet<string> _roMountRels;
        private SandboxLeaseRef _lease;
        private SandboxRuntimeHooks? _hooks;

        public DockerSandbox(
            DockerSandboxProvider provider,
            SandboxProviderContext ctx,
            SandboxProfileEntry profile,
            string containerName,
            string volumeName,
            string workdir,
            HashSet<string> readOnlySet,
            HashSet<string> roMountRels,
            SandboxLeaseRef lease,
            SandboxRuntimeHooks? hooks)
        {
            _provider = provider;
            _ctx = ctx;
            _profile = profile;
            _containerName = containerName;
            _volumeName = volumeName;
            _workdir = workdir;
            _readOnlySet = readOnlySet;
            _roMountRels = roMountRels;
            _lease = lease;
            _hooks = hooks;
        }

        public string AgentName => _lease.AgentName;
        public string ThreadKey => _lease.ThreadKey;
        public string ProfileName => _lease.ProfileName;
        public string Backend => _lease.Backend;
        public string SandboxId => _lease.SandboxId;
        public string Workdir => _workdir;
        public SandboxLeaseRef CurrentLease => _lease;

        internal void RevokeHooks()
        {
            var h = Interlocked.Exchange(ref _hooks, null);
            try { h?.Revoke(); } catch { }
        }

        private void CheckNotReadOnly(string relativePath, bool checkDescendants = false)
        {
            var (_, rel) = SandboxConventions.ResolveJailedPosixPath(_workdir, relativePath);
            if (_readOnlySet.Contains(rel))
                throw new SandboxException(SandboxErrorCode.ReadOnlyViolation, $"Path '{relativePath}' is read-only.");
            if (checkDescendants)
            {
                var prefix = rel == "." ? "" : rel + "/";
                if (_readOnlySet.Any(ro => prefix.Length == 0 || ro.StartsWith(prefix, StringComparison.Ordinal)))
                    throw new SandboxException(SandboxErrorCode.ReadOnlyViolation, $"Directory '{relativePath}' contains read-only files.");
            }
        }

        private async Task TouchAsync(CancellationToken ct)
        {
            _lease = _lease with { LastActiveUtc = DateTimeOffset.UtcNow, State = "running" };
            await _ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
        }

        public async Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
        {
            var execDir = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? _workdir
                : ResolveContainerPath(_workdir, request.WorkingDirectory);

            var args = new List<string> { "exec", "-w", execDir };
            // Always pass active runtime hooks (proxy/identity tokens + ports) so reattached containers never use stale tokens.
            var hookKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_hooks is not null)
            {
                foreach (var (k, v) in _hooks.ContainerEnv)
                {
                    hookKeys.Add(k);
                    args.AddRange(["-e", $"{k}={v}"]);
                }
            }
            if (request.ExtraEnv is { Count: > 0 })
                foreach (var (k, v) in request.ExtraEnv)
                    if (!hookKeys.Contains(k))
                        args.AddRange(["-e", $"{k}={v}"]);
            var shellCmd = _profile.PersistUserToolchains
                ? $"export PATH=\"${{AORG_TOOLS_PATH_PREFIX}}:$PATH\"; {request.Command}"
                : request.Command;
            args.AddRange([_containerName, "sh", "-c", shellCmd]);

            var res = await _provider.RunCliAsync(args, request.TimeoutSeconds, ct: ct).ConfigureAwait(false);
            _provider.RecordAudit("exec", AgentName, ThreadKey,
                $"docker exec exit={res.ExitCode} ({res.DurationMs}ms): {(request.Command.Length <= 120 ? request.Command : request.Command[..120] + "...")}",
                new Dictionary<string, string> { ["exitCode"] = res.ExitCode.ToString(), ["durationMs"] = res.DurationMs.ToString() });
            await TouchAsync(ct).ConfigureAwait(false);
            return res;
        }

        public async Task<IReadOnlyList<SandboxFileEntry>> ListFilesAsync(string relativePath = ".", CancellationToken ct = default)
        {
            var cpath = ResolveContainerPath(_workdir, relativePath);
            var script = """
                d="$1"; w=$(cd "$2" && pwd -P)
                [ -d "$d" ] || { echo "NOT_FOUND" >&2; exit 44; }
                rp=$(cd "$d" 2>/dev/null && pwd -P) || exit 45
                case "$rp" in "$w"|"$w"/*) ;; *) exit 45 ;; esac
                for p in "$d"/* "$d"/.[!.]* "$d"/..?*; do
                  [ -e "$p" ] || continue
                  rel="${p#$w/}"
                  [ -d "$p" ] && t=d || t=f
                  sz=$(wc -c < "$p" 2>/dev/null || echo 0)
                  printf '%s\t%s\t%s\n' "$t" "$sz" "$rel"
                done
                """;
            var res = await _provider.RunCliAsync(["exec", _containerName, "sh", "-c", script, "_", cpath, _workdir.TrimEnd('/')], timeoutSec: 15, ct: ct).ConfigureAwait(false);
            if (res.ExitCode == 44)
                throw new SandboxException(SandboxErrorCode.NotFound, $"Directory '{relativePath}' not found.");
            if (res.ExitCode == 45)
                throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Directory '{relativePath}' escapes workspace via symlink.");
            if (res.ExitCode != 0)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"list_files failed: {res.Stderr}");

            var outList = new List<SandboxFileEntry>();
            foreach (var line in res.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('\t');
                if (parts.Length < 3) continue;
                var isDir = parts[0] == "d";
                long.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sz);
                var rel = parts[2].Trim();
                if (rel == ".aorg-archive-gen") continue;
                outList.Add(new SandboxFileEntry(rel, isDir, isDir ? 0 : sz, DateTimeOffset.UtcNow, _readOnlySet.Contains(rel)));
            }
            return outList.OrderBy(e => e.Path, StringComparer.Ordinal).ToList();
        }

        public async Task<byte[]> ReadFileBytesAsync(string relativePath, long maxBytes = 10 * 1024 * 1024, CancellationToken ct = default)
        {
            var cpath = ResolveContainerPath(_workdir, relativePath);
            var script = """
                f="$1"; w=$(cd "$2" && pwd -P); maxb="$3"
                [ ! -L "$f" ] || exit 45
                [ -f "$f" ] || exit 44
                rp=$(readlink -f "$f" 2>/dev/null) || exit 45
                case "$rp" in "$w"/*) ;; *) exit 45 ;; esac
                sz=$(wc -c < "$f")
                [ "$sz" -le "$maxb" ] || exit 47
                base64 "$f" | tr -d '\n'
                """;
            var res = await _provider.RunCliAsync(
                ["exec", _containerName, "sh", "-c", script, "_", cpath, _workdir.TrimEnd('/'), maxBytes.ToString(CultureInfo.InvariantCulture)],
                timeoutSec: 30, ct: ct).ConfigureAwait(false);
            if (res.ExitCode == 44)
                throw new SandboxException(SandboxErrorCode.NotFound, $"File '{relativePath}' not found.");
            if (res.ExitCode == 45)
                throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Symlink or path-jail escape denied for '{relativePath}'.");
            if (res.ExitCode == 47)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"File '{relativePath}' exceeds max {maxBytes} bytes.");
            if (res.ExitCode != 0)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"read_file failed: {res.Stderr}");
            return Convert.FromBase64String(res.Stdout.Trim());
        }

        public async Task<string> ReadFileTextAsync(string relativePath, long maxBytes = 2 * 1024 * 1024, CancellationToken ct = default)
            => Encoding.UTF8.GetString(await ReadFileBytesAsync(relativePath, maxBytes, ct).ConfigureAwait(false));

        public async Task WriteFileBytesAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            CheckNotReadOnly(relativePath);
            var cpath = ResolveContainerPath(_workdir, relativePath);
            var script = """
                f="$1"; w=$(cd "$2" && pwd -P)
                [ ! -L "$f" ] || exit 45
                anc=$(dirname "$f")
                while [ ! -e "$anc" ] && [ "$anc" != "/" ]; do anc=$(dirname "$anc"); done
                [ ! -L "$anc" ] || exit 45
                rp=$(cd "$anc" 2>/dev/null && pwd -P) || exit 45
                case "$rp" in "$w"|"$w"/*) ;; *) exit 45 ;; esac
                if [ -e "$f" ] && [ ! -w "$f" ]; then exit 46; fi
                mkdir -p "$(dirname "$f")" && cat > "$f"
                """;
            var res = await _provider.RunCliAsync(
                ["exec", "-i", _containerName, "sh", "-c", script, "_", cpath, _workdir.TrimEnd('/')],
                timeoutSec: 30,
                stdinBytes: bytes.ToArray(),
                ct: ct).ConfigureAwait(false);
            if (res.ExitCode == 45)
                throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Symlink write denied for '{relativePath}'.");
            if (res.ExitCode == 46)
                throw new SandboxException(SandboxErrorCode.ReadOnlyViolation, $"Path '{relativePath}' is read-only.");
            if (res.ExitCode != 0)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"write_file failed: {res.Stderr}");
            await TouchAsync(ct).ConfigureAwait(false);
        }

        public Task WriteFileTextAsync(string relativePath, string content, CancellationToken ct = default)
            => WriteFileBytesAsync(relativePath, Encoding.UTF8.GetBytes(content), ct);

        public async Task<bool> EditFileAsync(string relativePath, string oldText, string newText, CancellationToken ct = default)
        {
            CheckNotReadOnly(relativePath);
            var text = await ReadFileTextAsync(relativePath, ct: ct).ConfigureAwait(false);
            int idx = text.IndexOf(oldText, StringComparison.Ordinal);
            if (idx < 0) return false;
            await WriteFileTextAsync(relativePath, text[..idx] + newText + text[(idx + oldText.Length)..], ct).ConfigureAwait(false);
            return true;
        }

        public async Task<bool> DeleteFileAsync(string relativePath, CancellationToken ct = default)
        {
            CheckNotReadOnly(relativePath, checkDescendants: true);
            var cpath = ResolveContainerPath(_workdir, relativePath);
            if (string.Equals(cpath.TrimEnd('/'), _workdir.TrimEnd('/'), StringComparison.Ordinal))
                throw new SandboxException(SandboxErrorCode.PathJailViolation, "Cannot delete workspace root.");
            var script = """
                f="$1"; w=$(cd "$2" && pwd -P)
                [ -e "$f" ] || [ -L "$f" ] || exit 44
                anc=$(dirname "$f")
                rp=$(cd "$anc" 2>/dev/null && pwd -P) || exit 45
                case "$rp" in "$w"|"$w"/*) ;; *) exit 45 ;; esac
                rm -rf "$f"
                """;
            var res = await _provider.RunCliAsync(
                ["exec", _containerName, "sh", "-c", script, "_", cpath, _workdir.TrimEnd('/')],
                timeoutSec: 15, ct: ct).ConfigureAwait(false);
            if (res.ExitCode == 44) return false;
            if (res.ExitCode == 45)
                throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Delete path '{relativePath}' escapes workspace via symlink.");
            if (res.ExitCode != 0)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"delete_file failed: {res.Stderr}");
            await TouchAsync(ct).ConfigureAwait(false);
            return true;
        }

        public Task<byte[]> ExportWorkspaceTarGzAsync(CancellationToken ct = default)
            => _provider.ExportTarGzFromContainerAsync(_containerName, _workdir, _roMountRels, ct);

        public Task ImportWorkspaceTarGzAsync(ReadOnlyMemory<byte> tarGzBytes, CancellationToken ct = default)
            => _provider.ImportTarGzIntoContainerAsync(_containerName, _workdir, tarGzBytes, ct);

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
                await _provider.WriteContainerArchiveGenAsync(_containerName, _workdir, archiveId, ct).ConfigureAwait(false);
            }

            string? snapId = _lease.SnapshotId;
            if (_ctx.Binding.SnapshotOnIdle)
            {
                var tag = $"aorg-sbx-snap:{SandboxId}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
                var commitRes = await _provider.RunCliAsync(["commit", _containerName, tag], timeoutSec: 60, ct: ct).ConfigureAwait(false);
                if (commitRes.ExitCode == 0) snapId = tag;
            }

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
                $"Snapshotted Docker sandbox '{_containerName}' -> image={snapId ?? "none"}, archive={archiveId ?? "none"}.",
                new Dictionary<string, string> { ["snapshotId"] = snapId ?? "", ["archiveFileId"] = archiveId ?? "" });
            return _lease;
        }

        public async Task DestroyAsync(bool purgeWorkspace = false, CancellationToken ct = default)
        {
            RevokeHooks();
            await _provider.RunCliAsync(["rm", "-f", _containerName], timeoutSec: 20, ct: ct).ConfigureAwait(false);
            if (purgeWorkspace)
            {
                await _provider.RunCliAsync(["volume", "rm", "-f", _volumeName], timeoutSec: 15, ct: ct).ConfigureAwait(false);
                await _ctx.LeaseStore.DeleteAsync(AgentName, ThreadKey, ct).ConfigureAwait(false);
            }
            else
            {
                _lease = _lease with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow };
                await _ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
            }
            _provider.RecordAudit("lifecycle", AgentName, ThreadKey, $"Destroyed Docker sandbox '{_containerName}' (purge={purgeWorkspace}).");
        }

        public ValueTask DisposeAsync()
        {
            RevokeHooks();
            return ValueTask.CompletedTask;
        }
    }
}
