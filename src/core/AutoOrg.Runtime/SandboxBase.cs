using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

/// <summary>Lease identity, runtime hooks and text helpers shared by every built-in sandbox handle.</summary>
internal abstract class SandboxBase(
    SandboxProviderBase provider,
    SandboxProfileEntry profile,
    HashSet<string> readOnlyPaths,
    SandboxLeaseRef lease,
    SandboxRuntimeHooks? hooks) : IAgentSandbox
{
    private SandboxLeaseRef _lease = lease;
    private SandboxRuntimeHooks? _hooks = hooks;
    private long _lastExecTicks;

    protected SandboxProviderContext Context => provider.Context;
    protected SandboxProfileEntry Profile { get; set; } = profile;
    protected HashSet<string> ReadOnlyPaths { get; set; } = readOnlyPaths;

    public string AgentName => _lease.AgentName;
    public string ThreadKey => _lease.ThreadKey;
    public string ProfileName => _lease.ProfileName;
    public string Backend => _lease.Backend;
    public string SandboxId => _lease.SandboxId;
    public virtual string Workdir => string.IsNullOrWhiteSpace(Profile.Workdir) ? "/workspace" : Profile.Workdir;
    public SandboxLeaseRef CurrentLease => _lease;

    internal void UpdateLease(SandboxLeaseRef updated) => _lease = updated;

    internal SandboxRuntimeHooks? ActiveHooks => Volatile.Read(ref _hooks);
    internal DateTimeOffset HooksAttachedAtUtc { get; private set; } = DateTimeOffset.UtcNow;

    /// <summary>Swaps in new hooks without revoking the previous ones, which are returned.</summary>
    internal SandboxRuntimeHooks? ExchangeHooks(SandboxRuntimeHooks? next)
    {
        HooksAttachedAtUtc = DateTimeOffset.UtcNow;
        return Interlocked.Exchange(ref _hooks, next);
    }

    internal void RevokeHooks() => SandboxProviderBase.RevokeQuietly(Interlocked.Exchange(ref _hooks, null));

    /// <summary>Last command run through this handle, or null when only provider setup has run.</summary>
    internal DateTimeOffset? LastExecUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastExecTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    internal void TouchLastExecUtc() => Interlocked.Exchange(ref _lastExecTicks, DateTimeOffset.UtcNow.UtcTicks);
    internal void ResetLastExecUtc() => Interlocked.Exchange(ref _lastExecTicks, 0);

    protected async Task TouchLeaseAsync(CancellationToken ct)
    {
        _lease = _lease with { LastActiveUtc = DateTimeOffset.UtcNow, State = "running" };
        await Context.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
    }

    protected virtual void EnsureWritable(string relativePath, bool checkDescendants = false)
        => CloudSandboxHelpers.CheckNotReadOnly(Workdir, relativePath, ReadOnlyPaths, checkDescendants);

    public abstract Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default);
    public abstract Task<IReadOnlyList<SandboxFileEntry>> ListFilesAsync(string relativePath = ".", CancellationToken ct = default);
    public abstract Task<byte[]> ReadFileBytesAsync(string relativePath, long maxBytes = 10 * 1024 * 1024, CancellationToken ct = default);
    public abstract Task WriteFileBytesAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken ct = default);
    public abstract Task<bool> DeleteFileAsync(string relativePath, CancellationToken ct = default);
    public abstract Task<byte[]> ExportWorkspaceTarGzAsync(CancellationToken ct = default);
    public abstract Task ImportWorkspaceTarGzAsync(ReadOnlyMemory<byte> tarGzBytes, CancellationToken ct = default);
    public abstract Task<SandboxLeaseRef> SnapshotAsync(CancellationToken ct = default);

    public async Task<string> ReadFileTextAsync(string relativePath, long maxBytes = 2 * 1024 * 1024, CancellationToken ct = default)
        => Encoding.UTF8.GetString(await ReadFileBytesAsync(relativePath, maxBytes, ct).ConfigureAwait(false));

    public Task WriteFileTextAsync(string relativePath, string content, CancellationToken ct = default)
        => WriteFileBytesAsync(relativePath, Encoding.UTF8.GetBytes(content), ct);

    /// <summary>
    /// Replaces the first occurrence of <paramref name="oldText"/>. Works on bytes so a byte order mark, line endings
    /// and any content that is not valid UTF-8 survive the edit.
    /// </summary>
    public async Task<bool> EditFileAsync(string relativePath, string oldText, string newText, CancellationToken ct = default)
    {
        EnsureWritable(relativePath);
        var current = await ReadFileBytesAsync(relativePath, ct: ct).ConfigureAwait(false);
        var oldBytes = Encoding.UTF8.GetBytes(oldText);
        int index = current.AsSpan().IndexOf(oldBytes);
        if (index < 0) return false;
        byte[] updated = [.. current.AsSpan(0, index), .. Encoding.UTF8.GetBytes(newText), .. current.AsSpan(index + oldBytes.Length)];
        await WriteFileBytesAsync(relativePath, updated, ct).ConfigureAwait(false);
        return true;
    }

    public async Task DestroyAsync(bool purgeWorkspace = false, CancellationToken ct = default)
    {
        await using var exclusive = await provider.EnterExclusiveAsync(AgentName, ThreadKey, ct).ConfigureAwait(false);
        await DestroyUnderGateAsync(purgeWorkspace, ct).ConfigureAwait(false);
    }

    /// <summary>Destroys the sandbox, or only retires this handle and returns false if another sandbox replaced it.</summary>
    internal virtual async Task<bool> DestroyUnderGateAsync(bool purgeWorkspace, CancellationToken ct)
    {
        if (await provider.FindReplacementIdAsync(this, ct).ConfigureAwait(false) is not null)
        {
            provider.Deactivate(this);
            RevokeHooks();
            return false;
        }
        // A newer handle to the same sandbox loses it too.
        provider.Deactivate(AgentName, ThreadKey)?.RevokeHooks();
        RevokeHooks();
        await provider.DestroyBackendAsync(_lease, purgeWorkspace, ct).ConfigureAwait(false);
        _lease = await provider.RetireLeaseAsync(_lease, purgeWorkspace, ct).ConfigureAwait(false);
        return true;
    }

    public virtual ValueTask DisposeAsync()
    {
        RevokeHooks();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Sandbox whose file operations run as path-jailed POSIX shell commands inside the sandbox.
/// </summary>
internal abstract class ShellSandbox(
    SandboxProviderBase provider,
    SandboxProfileEntry profile,
    HashSet<string> readOnlyPaths,
    SandboxLeaseRef lease,
    SandboxRuntimeHooks? hooks) : SandboxBase(provider, profile, readOnlyPaths, lease, hooks)
{
    protected virtual Task<SandboxExecResult> RunFileCommandAsync(string command, CancellationToken ct)
        => ExecAsync(new SandboxExecRequest(command), ct);

    protected virtual Task<SandboxExecResult> RunWriteCommandAsync(string target, ReadOnlyMemory<byte> bytes, CancellationToken ct)
        => RunFileCommandAsync(CloudSandboxHelpers.BuildJailedWriteCmd(Workdir, target, CloudSandboxHelpers.BuildDecodeCmd(bytes.Span)), ct);

    protected virtual Task OnWorkspaceChangedAsync(CancellationToken ct) => Task.CompletedTask;

    protected string ResolveExecDirectory(string? workingDirectory)
        => string.IsNullOrWhiteSpace(workingDirectory)
            ? Workdir
            : SandboxConventions.ResolveJailedPosixPath(Workdir, workingDirectory).AbsolutePath;

    private static void ThrowIfFailed(SandboxExecResult result, string operation, string relativePath, long maxBytes = 0)
    {
        if (result.ExitCode == 0 && !result.TimedOut) return;
        throw result.ExitCode switch
        {
            CloudSandboxHelpers.ExitNotFound => new SandboxException(SandboxErrorCode.NotFound, $"Path '{relativePath}' not found."),
            CloudSandboxHelpers.ExitPathJail => new SandboxException(SandboxErrorCode.PathJailViolation,
                $"Path '{relativePath}' escapes workspace via symlink."),
            CloudSandboxHelpers.ExitReadOnly => new SandboxException(SandboxErrorCode.ReadOnlyViolation, $"Path '{relativePath}' is read-only."),
            CloudSandboxHelpers.ExitTooLarge => new SandboxException(SandboxErrorCode.ProviderError,
                $"File '{relativePath}' exceeds max {maxBytes} bytes."),
            _ => new SandboxException(SandboxErrorCode.ProviderError,
                $"Failed to {operation} '{relativePath}': {CloudSandboxHelpers.ErrorDetail(result)}")
        };
    }

    public override async Task<IReadOnlyList<SandboxFileEntry>> ListFilesAsync(string relativePath = ".", CancellationToken ct = default)
    {
        var (target, _) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
        var res = await RunFileCommandAsync(CloudSandboxHelpers.BuildJailedListCmd(Workdir, target), ct).ConfigureAwait(false);
        ThrowIfFailed(res, "list", relativePath);
        return CloudSandboxHelpers.ParseListOutput(res.Stdout, ReadOnlyPaths);
    }

    public override async Task<byte[]> ReadFileBytesAsync(
        string relativePath, long maxBytes = 10 * 1024 * 1024, CancellationToken ct = default)
    {
        var (target, _) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
        var res = await RunFileCommandAsync(CloudSandboxHelpers.BuildJailedReadCmd(Workdir, target, maxBytes), ct).ConfigureAwait(false);
        ThrowIfFailed(res, "read", relativePath, maxBytes);
        return Convert.FromBase64String(res.Stdout.Trim());
    }

    public override async Task WriteFileBytesAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
    {
        EnsureWritable(relativePath);
        var (target, _) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
        var res = await RunWriteCommandAsync(target, bytes, ct).ConfigureAwait(false);
        ThrowIfFailed(res, "write", relativePath);
        await OnWorkspaceChangedAsync(ct).ConfigureAwait(false);
    }

    public override async Task<bool> DeleteFileAsync(string relativePath, CancellationToken ct = default)
    {
        EnsureWritable(relativePath, checkDescendants: true);
        var (target, rel) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
        if (rel == ".") throw new SandboxException(SandboxErrorCode.PathJailViolation, "Cannot delete workspace root.");
        var res = await RunFileCommandAsync(CloudSandboxHelpers.BuildJailedDeleteCmd(Workdir, target), ct).ConfigureAwait(false);
        if (res.ExitCode == CloudSandboxHelpers.ExitNotFound) return false;
        ThrowIfFailed(res, "delete", relativePath);
        await OnWorkspaceChangedAsync(ct).ConfigureAwait(false);
        return true;
    }

    public override async Task<byte[]> ExportWorkspaceTarGzAsync(CancellationToken ct = default)
        => CloudSandboxHelpers.ParseExportResult(
            await ExecAsync(new SandboxExecRequest(CloudSandboxHelpers.BuildExportTarGzCmd(Workdir)), ct).ConfigureAwait(false));

    public override async Task ImportWorkspaceTarGzAsync(ReadOnlyMemory<byte> tarGzBytes, CancellationToken ct = default)
    {
        var res = await ExecAsync(new SandboxExecRequest(
            $"{CloudSandboxHelpers.BuildDecodeCmd(SandboxArchive.WithoutRootEntry(tarGzBytes).Span)} | tar -xzf - -C {CloudSandboxHelpers.ShellQuote(Workdir)}"), ct).ConfigureAwait(false);
        if (res.ExitCode != 0 || res.TimedOut)
            throw new SandboxException(SandboxErrorCode.ProviderError, $"Import failed: {CloudSandboxHelpers.ErrorDetail(res)}");
    }
}

/// <summary>
/// Counts nested provisioning scopes during which a remote sandbox must report a lost backend instead of
/// replacing it, because the provider already holds the gate that recovery needs.
/// </summary>
internal sealed class RecoverySuppression
{
    private int _depth;

    public bool IsActive => Volatile.Read(ref _depth) > 0;

    public IDisposable Enter()
    {
        Interlocked.Increment(ref _depth);
        return new Scope(this);
    }

    private sealed class Scope(RecoverySuppression owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Interlocked.Decrement(ref owner._depth);
        }
    }
}
