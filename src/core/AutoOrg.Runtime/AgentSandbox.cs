using System.Collections.Concurrent;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public enum SandboxErrorCode
{
    PathJailViolation,
    ReadOnlyViolation,
    NotFound,
    ExecTimeout,
    EgressDenied,
    ProviderError
}

public sealed class SandboxException(SandboxErrorCode code, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public SandboxErrorCode Code { get; } = code;
}

public sealed record SandboxLeaseRef(
    int SchemaVersion,
    string AgentName,
    string ThreadKey,
    string ProfileName,
    string ProfileHash,
    string Backend,
    string SandboxId,
    string HostNode,
    string State, // "running" | "idle" | "snapshotted" | "archived" | "terminated"
    string? SnapshotId = null,
    string? WorkspaceArchiveFileId = null,
    string? WorkspaceArchiveScope = null,
    int MigrationCount = 0,
    DateTimeOffset? CreatedAtUtc = null,
    DateTimeOffset? LastActiveUtc = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record SandboxExecRequest(
    string Command,
    string? WorkingDirectory = null,
    int TimeoutSeconds = 60,
    IReadOnlyDictionary<string, string>? ExtraEnv = null,
    IReadOnlyList<string>? Argv = null);

public sealed record SandboxProcessRequest(
    string Command,
    IReadOnlyList<string>? Args = null,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string>? ExtraEnv = null);

public sealed record SandboxExecResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    long DurationMs,
    bool TimedOut = false);

/// <summary>
/// A live bidirectional stdio process running inside an <see cref="IAgentSandbox"/>
/// (used for persistent JSON-RPC 2.0 stdio MCP servers).
/// </summary>
public interface ISandboxProcess : IAsyncDisposable
{
    bool HasExited { get; }
    Task WriteLineAsync(string line, CancellationToken ct = default);
    Task<string?> ReadLineAsync(CancellationToken ct = default);
    Task KillAsync(CancellationToken ct = default);
}

/// <summary>
/// Optional capability interface implemented by sandbox backends that support persistent
/// bidirectional stdio streams (<c>docker</c>, <c>k8s_agent_sandbox</c>, <c>local_dir</c>).
/// </summary>
public interface IInteractiveExecSandbox : IAgentSandbox
{
    Task<ISandboxProcess> StartProcessAsync(SandboxProcessRequest request, CancellationToken ct = default);
}

public sealed record ActiveCallerSandbox(
    IAgentSandbox Sandbox,
    string OwnerName,
    string LeaseKey,
    SandboxProfileEntry Profile);

/// <summary>
/// Async-flow context carrying the calling agent's active sandbox so declarative tools configured with
/// <c>sandbox_scope = "caller"</c> execute inside the caller's bound workspace.
/// </summary>
public static class SandboxToolExecutionContext
{
    private static readonly AsyncLocal<ActiveCallerSandbox?> _current = new();

    public static ActiveCallerSandbox? Current => _current.Value;

    public static IDisposable Push(ActiveCallerSandbox active)
    {
        var previous = _current.Value;
        _current.Value = active;
        return new Scope(previous);
    }

    private sealed class Scope(ActiveCallerSandbox? previous) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _current.Value = previous;
        }
    }
}

public sealed record SandboxFileEntry(
    string Path,
    bool IsDirectory,
    long SizeBytes,
    DateTimeOffset ModifiedUtc,
    bool ReadOnly = false);

public sealed record SandboxAuditEvent(
    DateTimeOffset TimestampUtc,
    string Kind, // "exec" | "egress_allow" | "egress_deny" | "identity_mint" | "identity_revoke" | "snapshot" | "hydrate" | "lifecycle"
    string AgentName,
    string ThreadKey,
    string Summary,
    IReadOnlyDictionary<string, string>? Attributes = null);

public sealed record SandboxAcquireResult(
    IAgentSandbox Sandbox,
    SandboxLeaseRef Lease,
    bool Created,
    bool Hydrated);

public interface IAgentSandbox : IAsyncDisposable
{
    string AgentName { get; }
    string ThreadKey { get; }
    string ProfileName { get; }
    string Backend { get; }
    string SandboxId { get; }
    string Workdir { get; }
    SandboxLeaseRef CurrentLease { get; }

    Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<SandboxFileEntry>> ListFilesAsync(string relativePath = ".", CancellationToken ct = default);
    Task<byte[]> ReadFileBytesAsync(string relativePath, long maxBytes = 10 * 1024 * 1024, CancellationToken ct = default);
    Task<string> ReadFileTextAsync(string relativePath, long maxBytes = 2 * 1024 * 1024, CancellationToken ct = default);
    Task WriteFileBytesAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken ct = default);
    Task WriteFileTextAsync(string relativePath, string content, CancellationToken ct = default);
    Task<bool> EditFileAsync(string relativePath, string oldText, string newText, CancellationToken ct = default);
    Task<bool> DeleteFileAsync(string relativePath, CancellationToken ct = default);
    Task<byte[]> ExportWorkspaceTarGzAsync(CancellationToken ct = default);
    Task ImportWorkspaceTarGzAsync(ReadOnlyMemory<byte> tarGzBytes, CancellationToken ct = default);
    Task<SandboxLeaseRef> SnapshotAsync(CancellationToken ct = default);
    Task DestroyAsync(bool purgeWorkspace = false, CancellationToken ct = default);
}

public interface ISandboxLeaseStore
{
    string BackendDescription { get; }
    Task<SandboxLeaseRef?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default);
    Task SaveAsync(SandboxLeaseRef lease, CancellationToken ct = default);
    Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default);
    Task<IReadOnlyList<SandboxLeaseRef>> ListAsync(string? agentName = null, CancellationToken ct = default);
}

public sealed record SandboxProviderContext(
    SandboxBindingEntry Binding,
    string? BaseDirectory,
    ISandboxLeaseStore LeaseStore,
    IFileStore? FileStore,
    string HostNodeId,
    Action<SandboxAuditEvent>? OnAuditEvent = null,
    Func<SandboxProfileEntry, string, string, SandboxRuntimeHooks?>? AttachRuntimeHooks = null,
    string? OrgScope = null)
{
    internal Func<string, string, bool>? IsTurnActive { get; init; }
    internal Func<string, string, bool>? IsOwnershipLockHeld { get; init; }
    internal Func<string, string>? ResolveTurnLockAgent { get; init; }
}

public sealed record SandboxRuntimeHooks(
    string LeaseToken,
    IReadOnlyDictionary<string, string> ContainerEnv,
    IReadOnlyDictionary<string, string> HostEnv,
    Action Revoke,
    string? ProxyCaCertificatePem = null);

public interface IAgentSandboxProvider : IAsyncDisposable
{
    string BackendName { get; }
    string BackendDescription { get; }
    Task<SandboxAcquireResult> AcquireAsync(
        string agentName,
        string threadKey,
        SandboxProfileEntry profile,
        CancellationToken ct = default);
    Task<SandboxLeaseRef?> SnapshotAsync(string agentName, string threadKey, CancellationToken ct = default);
    Task<bool> DestroyAsync(string agentName, string threadKey, bool purgeWorkspace = false, CancellationToken ct = default);
    Task<int> ReapIdleAsync(TimeSpan idleTtl, bool snapshotOnIdle, CancellationToken ct = default);
    Task<IReadOnlyList<SandboxLeaseRef>> ListLeasesAsync(string? agentName = null, CancellationToken ct = default);
    Task<IReadOnlyList<SandboxFileEntry>?> ListWorkspaceFilesAsync(string agentName, string threadKey, string relativePath = ".", CancellationToken ct = default);
    Task<(byte[] Bytes, string FileName)?> ReadWorkspaceFileAsync(string agentName, string threadKey, string relativePath, long maxBytes = 256 * 1024, CancellationToken ct = default);
    IReadOnlyList<SandboxAuditEvent> GetAuditEvents(string? agentName = null, string? threadKey = null, int limit = 200);
    bool RevokeActiveIdentity(string agentName, string threadKey);
}

public static class SandboxConventions
{
    public const string LeaseAgentPrefix = "__sandbox_lease__:";
    public const string LeaseIndexAgent = "__sandbox_lease_index__";
    public const string LeaseIndexKey = "agents";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    public static string SafeToken(string value)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..16];
        var prefix = new string(value.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_').Take(20).ToArray()).ToLowerInvariant();
        return string.IsNullOrEmpty(prefix) ? hash : $"{prefix}-{hash}";
    }

    public static string ComputeSandboxId(string backend, string agentName, string threadKey, string? orgScope = null)
    {
        var input = string.IsNullOrWhiteSpace(orgScope)
            ? $"autoorg.sandbox.v1|{backend}|{agentName}|{threadKey}"
            : $"autoorg.sandbox.v2|{orgScope.Trim()}|{backend}|{agentName}|{threadKey}";
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant()[..24];
        return $"aorg-sbx-{digest}";
    }

    public static string ArchiveScope(string agentName, string? orgScope = null)
        => string.IsNullOrWhiteSpace(orgScope)
            ? $"__sandbox__:{agentName}"
            : $"__sandbox__:{orgScope.Trim()}:{agentName}";

    public static string ComputeProfileHash(SandboxProfileEntry profile, string? baseDirectory)
    {
        var sb = new StringBuilder();
        sb.Append("v1|img=").Append(profile.Image ?? "");
        sb.Append("|dc=").Append(profile.DevcontainerPath ?? "");
        sb.Append("|wd=").Append(profile.Workdir);
        sb.Append("|tc=").Append(profile.PersistUserToolchains);
        sb.Append("|eg=").Append(profile.Egress);
        if (!string.IsNullOrWhiteSpace(profile.SetupScript))
        {
            var resolved = ResolvePath(profile.SetupScript, baseDirectory);
            sb.Append("|setup=").Append(File.Exists(resolved)
                ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(resolved))).ToLowerInvariant()
                : profile.SetupScript);
        }
        if (profile.DevcontainerPath is not null)
        {
            var resolvedDc = ResolvePath(profile.DevcontainerPath, baseDirectory);
            if (File.Exists(resolvedDc))
                sb.Append("|dcsha=").Append(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(resolvedDc))).ToLowerInvariant());
        }
        if (profile.SeedFiles is { Count: > 0 })
        {
            foreach (var sf in profile.SeedFiles)
                sb.Append("|seed=").Append(sf.SourcePath ?? sf.FileStoreScope).Append("->").Append(sf.DestinationPath).Append(':').Append(sf.ReadOnly);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant()[..24];
    }

    public static string ResolvePath(string path, string? baseDirectory)
    {
        if (Path.IsPathRooted(path)) return Path.GetFullPath(path);
        var root = string.IsNullOrWhiteSpace(baseDirectory) ? Directory.GetCurrentDirectory() : baseDirectory;
        return Path.GetFullPath(Path.Combine(root, path));
    }

    /// <summary>
    /// Validates and resolves a sandbox-relative path inside <paramref name="workspaceRoot"/>.
    /// Rejects traversal (`..`), absolute escapes, Windows/POSIX separator tricks, and symlink escapes.
    /// </summary>
    public static string ResolveJailedPath(string workspaceRoot, string relativePath, string virtualWorkdir = "/workspace")
    {
        var rootFull = Path.GetFullPath(workspaceRoot);
        var rootWithSep = rootFull.EndsWith(Path.DirectorySeparatorChar) ? rootFull : rootFull + Path.DirectorySeparatorChar;

        var raw = (relativePath ?? ".").Trim();
        if (raw.Contains('\0', StringComparison.Ordinal))
            throw new SandboxException(SandboxErrorCode.PathJailViolation, "Path contains null byte.");

        // Normalize Windows backslashes to POSIX separators before inspecting segments.
        var normalized = raw.Replace('\\', '/');

        // Reject Windows drive-letter paths (e.g. C:/Windows/...)
        if (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
            throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Absolute drive path '{relativePath}' escapes workspace.");

        // Allow virtual workdir prefix ("/workspace" or "/workspace/foo") cleanly.
        var vwd = virtualWorkdir.Replace('\\', '/').TrimEnd('/');
        if (normalized.StartsWith('/'))
        {
            if (string.Equals(normalized, vwd, StringComparison.Ordinal))
                normalized = ".";
            else if (normalized.StartsWith(vwd + "/", StringComparison.Ordinal))
                normalized = normalized[(vwd.Length + 1)..];
            else
                throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Absolute path '{relativePath}' is outside '{virtualWorkdir}'.");
        }

        // Reject any explicit '..' traversal segment before touching the OS filesystem.
        foreach (var seg in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == "..")
                throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Path traversal segment '..' denied in '{relativePath}'.");
        }

        var combined = normalized is "" or "."
            ? rootFull
            : Path.GetFullPath(Path.Combine(rootFull, normalized.Replace('/', Path.DirectorySeparatorChar)));

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(combined, rootFull, comparison) && !combined.StartsWith(rootWithSep, comparison))
            throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Path '{relativePath}' escapes workspace root.");

        // Walk existing ancestor path components to detect symlinks escaping workspaceRoot.
        EnsureNoSymlinkEscape(rootFull, rootWithSep, combined, comparison);
        return combined;
    }

    /// <summary>
    /// Pure POSIX path-jail for container &amp; remote Linux sandboxes (no host filesystem access).
    /// Rejects null bytes, drive prefixes, `..` segments, and absolute paths outside <paramref name="virtualWorkdir"/>.
    /// Returns both the canonical POSIX absolute path and the relative path under workdir (or ".").
    /// </summary>
    public static (string AbsolutePath, string RelativePath) ResolveJailedPosixPath(string virtualWorkdir, string relativePath)
    {
        var vwd = (string.IsNullOrWhiteSpace(virtualWorkdir) ? "/workspace" : virtualWorkdir).Replace('\\', '/').TrimEnd('/');
        if (!vwd.StartsWith('/')) vwd = "/" + vwd;

        var raw = (relativePath ?? ".").Trim();
        if (raw.Contains('\0', StringComparison.Ordinal) || raw.Contains('\r', StringComparison.Ordinal) || raw.Contains('\n', StringComparison.Ordinal))
            throw new SandboxException(SandboxErrorCode.PathJailViolation, "Path contains illegal control character.");

        var normalized = raw.Replace('\\', '/');
        if (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
            throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Absolute drive path '{relativePath}' escapes workspace.");

        if (normalized.StartsWith('/'))
        {
            if (string.Equals(normalized, vwd, StringComparison.Ordinal))
                normalized = ".";
            else if (normalized.StartsWith(vwd + "/", StringComparison.Ordinal))
                normalized = normalized[(vwd.Length + 1)..];
            else
                throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Absolute path '{relativePath}' is outside '{vwd}'.");
        }

        var parts = new List<string>();
        foreach (var seg in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".") continue;
            if (seg == "..")
                throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Path traversal segment '..' denied in '{relativePath}'.");
            parts.Add(seg);
        }

        if (parts.Count == 0)
            return (vwd, ".");
        var rel = string.Join("/", parts);
        return ($"{vwd}/{rel}", rel);
    }

    private static void EnsureNoSymlinkEscape(string rootFull, string rootWithSep, string targetFull, StringComparison comparison)
    {
        // Canonicalize workspace root in case an ancestor (e.g. /var -> /private/var on macOS) is itself a symlink.
        var canonicalRoot = CanonicalizeExistingPath(rootFull);
        var canonicalRootWithSep = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
            ? canonicalRoot
            : canonicalRoot + Path.DirectorySeparatorChar;

        var rel = Path.GetRelativePath(rootFull, targetFull);
        if (rel is "." or "") return;
        var current = rootFull;
        foreach (var part in rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            // Inspect via FileInfo.LinkTarget (lstat), which catches BOTH live and dangling symlinks!
            string? linkTarget = null;
            try { linkTarget = new FileInfo(current).LinkTarget; } catch { }
            if (linkTarget is null)
            {
                try { linkTarget = new DirectoryInfo(current).LinkTarget; } catch { }
            }

            if (linkTarget is not null)
            {
                // Resolve relative link targets against the symlink's parent directory, even if target doesn't exist yet (dangling).
                var parentDir = Path.GetDirectoryName(current) ?? rootFull;
                var candidate = Path.IsPathRooted(linkTarget)
                    ? Path.GetFullPath(linkTarget)
                    : Path.GetFullPath(Path.Combine(parentDir, linkTarget));
                var resolved = File.ResolveLinkTarget(current, returnFinalTarget: true)?.FullName ?? candidate;
                var resolvedCanonical = CanonicalizeExistingPath(Path.GetFullPath(resolved));

                bool insideRaw = string.Equals(resolvedCanonical, rootFull, comparison)
                                 || resolvedCanonical.StartsWith(rootWithSep, comparison);
                bool insideCanonical = string.Equals(resolvedCanonical, canonicalRoot, comparison)
                                       || resolvedCanonical.StartsWith(canonicalRootWithSep, comparison);
                if (!insideRaw && !insideCanonical)
                    throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Symlink '{part}' points outside workspace root.");
            }
            else if (!File.Exists(current) && !Directory.Exists(current))
            {
                break;
            }
        }
    }

    private static string CanonicalizeExistingPath(string path)
    {
        try
        {
            var resolved = Directory.Exists(path)
                ? new DirectoryInfo(path).ResolveLinkTarget(true)?.FullName
                : File.Exists(path)
                    ? new FileInfo(path).ResolveLinkTarget(true)?.FullName
                    : null;
            if (!string.IsNullOrEmpty(resolved)) return Path.GetFullPath(resolved);
        }
        catch { }
        return Path.GetFullPath(path);
    }

    public static Dictionary<string, string> BuildWorkspaceToolchainEnv(string workdir, bool isWindowsHost)
    {
        var sep = isWindowsHost ? "\\" : "/";
        var toolsRoot = $"{workdir.TrimEnd('/', '\\')}{sep}.aorg-tools";
        var pathSep = isWindowsHost ? ";" : ":";
        var binDirs = new[]
        {
            $"{toolsRoot}{sep}bin",
            $"{toolsRoot}{sep}venv{sep}{(isWindowsHost ? "Scripts" : "bin")}",
            $"{toolsRoot}{sep}pip{sep}bin",
            $"{toolsRoot}{sep}npm{sep}bin",
            $"{toolsRoot}{sep}cargo{sep}bin",
            $"{toolsRoot}{sep}go{sep}bin"
        };
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["AORG_WORKSPACE"] = workdir,
            ["AORG_TOOLS_DIR"] = toolsRoot,
            ["UV_PROJECT_ENVIRONMENT"] = $"{toolsRoot}{sep}venv",
            ["UV_CACHE_DIR"] = $"{toolsRoot}{sep}uv-cache",
            ["PIP_TARGET"] = $"{toolsRoot}{sep}pip",
            ["PYTHONPATH"] = $"{toolsRoot}{sep}pip",
            ["NPM_CONFIG_PREFIX"] = $"{toolsRoot}{sep}npm",
            ["NPM_CONFIG_CACHE"] = $"{toolsRoot}{sep}npm-cache",
            ["CARGO_HOME"] = $"{toolsRoot}{sep}cargo",
            ["GOPATH"] = $"{toolsRoot}{sep}go",
            ["XDG_CACHE_HOME"] = $"{toolsRoot}{sep}cache",
            ["AORG_TOOLS_PATH_PREFIX"] = string.Join(pathSep, binDirs)
        };
    }

    public static bool IsSafeInternalRelativeSymlink(string rootFull, string linkFullPath, string linkTarget)
    {
        if (string.IsNullOrWhiteSpace(linkTarget) || linkTarget.Contains('\0', StringComparison.Ordinal))
            return false;
        var normTarget = linkTarget.Replace('\\', '/');
        if (normTarget.StartsWith('/') || (normTarget.Length >= 2 && char.IsAsciiLetter(normTarget[0]) && normTarget[1] == ':'))
            return false;
        var root = Path.GetFullPath(rootFull);
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var parent = Path.GetDirectoryName(Path.GetFullPath(linkFullPath)) ?? root;
        var resolved = Path.GetFullPath(Path.Combine(parent, normTarget.Replace('/', Path.DirectorySeparatorChar)));
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(resolved, root, cmp) || resolved.StartsWith(rootWithSep, cmp);
    }

    public static async Task<byte[]> CreateTarGzFromDirectoryAsync(string directory, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await using (var gzip = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        await using (var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            var root = Path.GetFullPath(directory);
            foreach (var entryPath in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var rel = Path.GetRelativePath(root, entryPath).Replace('\\', '/');
                if (rel.StartsWith(".aorg-meta", StringComparison.Ordinal) || rel == ".aorg-archive-gen") continue;

                string? linkTarget = null;
                try { linkTarget = new FileInfo(entryPath).LinkTarget; } catch { }
                if (linkTarget is null) { try { linkTarget = new DirectoryInfo(entryPath).LinkTarget; } catch { } }

                if (linkTarget is not null)
                {
                    if (!IsSafeInternalRelativeSymlink(root, entryPath, linkTarget))
                        continue; // drop escaping or absolute symlinks
                    var symEntry = new PaxTarEntry(TarEntryType.SymbolicLink, rel) { LinkName = linkTarget.Replace('\\', '/') };
                    await writer.WriteEntryAsync(symEntry, ct).ConfigureAwait(false);
                    continue;
                }

                if (Directory.Exists(entryPath))
                {
                    await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.Directory, rel.TrimEnd('/') + "/"), ct).ConfigureAwait(false);
                }
                else if (File.Exists(entryPath))
                {
                    await writer.WriteEntryAsync(entryPath, rel, ct).ConfigureAwait(false);
                }
            }
        }
        return ms.ToArray();
    }

    public static async Task ExtractTarGzToDirectoryAsync(ReadOnlyMemory<byte> tarGzBytes, string directory, CancellationToken ct = default)
    {
        Directory.CreateDirectory(directory);
        var rootFull = Path.GetFullPath(directory);
        var deferredSymlinks = new List<(string DestPath, string LinkTarget)>();
        using var ms = new MemoryStream(tarGzBytes.ToArray());
        await using var gzip = new GZipStream(ms, CompressionMode.Decompress);
        await using var reader = new TarReader(gzip);
        while (await reader.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false) is { } entry)
        {
            if (entry.EntryType == TarEntryType.HardLink)
                continue;
            var name = entry.Name.TrimStart('/');
            if (string.IsNullOrWhiteSpace(name) || name == "." || name.StartsWith(".aorg-meta", StringComparison.Ordinal) || name == ".aorg-archive-gen")
                continue;
            var destPath = ResolveJailedPath(rootFull, name);
            if (entry.EntryType == TarEntryType.SymbolicLink)
            {
                var target = entry.LinkName ?? "";
                if (!IsSafeInternalRelativeSymlink(rootFull, destPath, target))
                    throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Archive symlink '{name}' -> '{target}' escapes workspace root.");
                deferredSymlinks.Add((destPath, target));
                continue;
            }
            if (entry.EntryType == TarEntryType.Directory)
            {
                Directory.CreateDirectory(destPath);
            }
            else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
            {
                var parent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                if (File.Exists(destPath))
                {
                    try { File.SetAttributes(destPath, FileAttributes.Normal); } catch { }
                }
                await using (var fs = File.Create(destPath))
                {
                    if (entry.DataStream is not null)
                        await entry.DataStream.CopyToAsync(fs, ct).ConfigureAwait(false);
                }
                if (!OperatingSystem.IsWindows())
                {
                    var safeMode = entry.Mode & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                                | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                                                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
                    if (safeMode != UnixFileMode.None)
                    {
                        try { File.SetUnixFileMode(destPath, safeMode); } catch { }
                    }
                }
            }
        }

        foreach (var (destPath, target) in deferredSymlinks)
        {
            var parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            if (File.Exists(destPath) || Directory.Exists(destPath) || new FileInfo(destPath).LinkTarget is not null)
            {
                try { File.Delete(destPath); } catch { }
            }
            try { File.CreateSymbolicLink(destPath, target); } catch (UnauthorizedAccessException) { /* unprivileged Windows */ }
        }
    }
}

/// <summary>
/// Cross-runtime durable lease store backed by any <see cref="IAgentThreadStore"/>
/// (`in_memory`, `json_dir`, `postgres`, `azure_table`, `cosmos`).
/// Stores each lease as a 1-element JSON array so `.NET` and `Python` share the exact same `autoorg_threads` rows.
/// </summary>
public sealed class ThreadBackedSandboxLeaseStore(IAgentThreadStore threads, string? orgScope = null) : ISandboxLeaseStore
{
    private readonly ConcurrentDictionary<string, byte> _knownAgents = new(StringComparer.Ordinal);
    private readonly string _agentPrefix = string.IsNullOrWhiteSpace(orgScope)
        ? SandboxConventions.LeaseAgentPrefix
        : $"{SandboxConventions.LeaseAgentPrefix}{orgScope.Trim()}:";
    private readonly string _indexAgent = string.IsNullOrWhiteSpace(orgScope)
        ? SandboxConventions.LeaseIndexAgent
        : $"{SandboxConventions.LeaseIndexAgent}:{orgScope.Trim()}";

    public string BackendDescription => $"thread_backed ({threads.BackendDescription})";

    internal Task<IAsyncDisposable> LockSandboxAsync(string lockAgent, string threadKey, CancellationToken ct)
        => threads.AcquireDistributedLockAsync(lockAgent, threadKey, ct);

    public async Task<SandboxLeaseRef?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        var el = await threads.LoadAsync(_agentPrefix + agentName, threadKey, ct).ConfigureAwait(false);
        return ParseLease(el);
    }

    public async Task SaveAsync(SandboxLeaseRef lease, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(new[] { lease }, SandboxConventions.JsonOptions);
        using var doc = JsonDocument.Parse(json);
        await threads.SaveAsync(_agentPrefix + lease.AgentName, lease.ThreadKey, doc.RootElement.Clone(), ct).ConfigureAwait(false);
        if (_knownAgents.TryAdd(lease.AgentName, 0))
            await PersistKnownAgentsAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        await threads.DeleteAsync(_agentPrefix + agentName, threadKey, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SandboxLeaseRef>> ListAsync(string? agentName = null, CancellationToken ct = default)
    {
        var agents = new HashSet<string>(_knownAgents.Keys, StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(agentName))
        {
            agents.Clear();
            agents.Add(agentName);
        }
        else
        {
            var idx = await threads.LoadAsync(_indexAgent, SandboxConventions.LeaseIndexKey, ct).ConfigureAwait(false);
            if (idx is { ValueKind: JsonValueKind.Array } arr)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                        agents.Add(s);
                    else if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("agentName", out var an) && an.GetString() is { } anStr)
                        agents.Add(anStr);
                }
            }
        }

        var results = new List<SandboxLeaseRef>();
        foreach (var ag in agents.OrderBy(a => a, StringComparer.Ordinal))
        {
            var keys = threads.ListThreadKeys(_agentPrefix + ag);
            foreach (var key in keys)
            {
                var lease = await LoadAsync(ag, key, ct).ConfigureAwait(false);
                if (lease is not null) results.Add(lease);
            }
        }
        return results;
    }

    private async Task PersistKnownAgentsAsync(CancellationToken ct)
    {
        try
        {
            var agents = new HashSet<string>(_knownAgents.Keys, StringComparer.Ordinal);
            var existing = await threads.LoadAsync(_indexAgent, SandboxConventions.LeaseIndexKey, ct).ConfigureAwait(false);
            if (existing is { ValueKind: JsonValueKind.Array } arr)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("agentName", out var an) && an.GetString() is { } s)
                        agents.Add(s);
                    else if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s2)
                        agents.Add(s2);
                }
            }
            var payload = agents.OrderBy(a => a, StringComparer.Ordinal).Select(a => new { agentName = a }).ToArray();
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(payload, SandboxConventions.JsonOptions));
            await threads.SaveAsync(_indexAgent, SandboxConventions.LeaseIndexKey, doc.RootElement.Clone(), ct).ConfigureAwait(false);
        }
        catch { /* index update is best-effort */ }
    }

    private static SandboxLeaseRef? ParseLease(JsonElement? el)
    {
        if (el is not { } root) return null;
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object)
                    return JsonSerializer.Deserialize<SandboxLeaseRef>(item.GetRawText(), SandboxConventions.JsonOptions);
            return null;
        }
        if (root.ValueKind == JsonValueKind.Object)
            return JsonSerializer.Deserialize<SandboxLeaseRef>(root.GetRawText(), SandboxConventions.JsonOptions);
        return null;
    }
}

/// <summary>
/// Pluggable registry &amp; factory for `[sandboxes]` providers (`local_dir` and `aca_sandbox` built in;
/// `docker`/`oci`, `daytona`, `e2b`, and `k8s_agent_sandbox` via optional sandbox packages).
/// </summary>
public static class AgentSandboxFactory
{
    private static readonly ConcurrentDictionary<string, Func<SandboxProviderContext, IAgentSandboxProvider>> _plugins =
        new(StringComparer.OrdinalIgnoreCase);

    public static void Register(string backendName, Func<SandboxProviderContext, IAgentSandboxProvider> factory)
        => _plugins[backendName.Trim()] = factory;

    public static bool IsRegistered(string backendName)
    {
        var b = backendName.Trim().ToLowerInvariant();
        return b is "local_dir" or "aca_sandbox"
            || _plugins.ContainsKey(b);
    }

    public static IAgentSandboxProvider Create(SandboxProviderContext ctx)
        => Create(ctx, null);

    public static IAgentSandboxProvider Create(SandboxProviderContext ctx, RuntimeProviders? plugins)
    {
        var backend = ctx.Binding.Backend.Trim().ToLowerInvariant();
        if ((plugins?.Sandbox.GetValueOrDefault(backend) ?? _plugins.GetValueOrDefault(backend)) is { } custom)
            return custom(ctx);

        return backend switch
        {
            "local_dir" => new LocalDirSandboxProvider(ctx),
            "docker" or "oci" => throw new OrgBindingsValidationException(
                "Sandbox backend 'docker' requires package AutoOrg.Sandbox.Docker (call DockerSandboxProviders.Register() at startup). " +
                "Built-in zero-dependency backends: local_dir, aca_sandbox."),
            "k8s_agent_sandbox" => throw new OrgBindingsValidationException(
                "Sandbox backend 'k8s_agent_sandbox' requires package AutoOrg.Sandbox.Kubernetes (call KubernetesSandboxProviders.Register() at startup). " +
                "Built-in zero-dependency backends: local_dir, aca_sandbox."),
            "aca_sandbox" when plugins != null => throw new OrgBindingsValidationException(
                "Sandbox backend 'aca_sandbox' requires the azure plugin."),
            "aca_sandbox" => new AzureAcaSandboxProvider(ctx),
            "daytona" => throw new OrgBindingsValidationException(
                "Sandbox backend 'daytona' requires package AutoOrg.Sandbox.Daytona (call DaytonaSandboxProviders.Register() at startup). " +
                "Built-in zero-dependency backends: local_dir, aca_sandbox."),
            "e2b" => throw new OrgBindingsValidationException(
                "Sandbox backend 'e2b' requires package AutoOrg.Sandbox.E2B (call E2BSandboxProviders.Register() at startup). " +
                "Built-in zero-dependency backends: local_dir, aca_sandbox."),
            _ => throw new OrgBindingsValidationException(
                $"Unknown [sandboxes].backend '{ctx.Binding.Backend}'. Built-in backends: local_dir, aca_sandbox; optional packages: daytona (AutoOrg.Sandbox.Daytona), docker (AutoOrg.Sandbox.Docker), e2b (AutoOrg.Sandbox.E2B), k8s_agent_sandbox (AutoOrg.Sandbox.Kubernetes).")
        };
    }
}
