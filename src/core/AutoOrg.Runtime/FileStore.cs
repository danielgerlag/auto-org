using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public enum FileStoreErrorKind
{
    InvalidRequest,
    TooLarge,
    UnsupportedMediaType,
    NotFound,
    Unavailable
}

public sealed class FileStoreException : Exception
{
    public FileStoreException(FileStoreErrorKind kind, string message) : this(kind, message, null) { }

    public FileStoreException(FileStoreErrorKind kind, string message, Exception? innerException) : base(message, innerException)
        => Kind = kind;

    public FileStoreErrorKind Kind { get; }
}

/// <summary>
/// Pluggable content-addressed file storage backing `.aorg` <c>File</c> fields (claim-check pattern).
/// Raw bytes stay out of <see cref="OrgEnvelope"/> payloads, actor state, and inbox/outbox rows.
/// </summary>
public interface IFileStore
{
    string BackendDescription { get; }
    long MaxBytes { get; }
    long MaxModelBytes { get; }
    IReadOnlyList<string>? AllowedMediaTypes { get; }

    Task<OrgFile> PutAsync(string scope, Stream content, string mediaType, string? filename = null, CancellationToken ct = default);
    Task<OrgFile> PutBytesAsync(string scope, ReadOnlyMemory<byte> content, string mediaType, string? filename = null, CancellationToken ct = default);
    Task<OrgFile?> StatAsync(string scope, string fileId, CancellationToken ct = default);
    Task<(OrgFile Descriptor, Stream Content)?> OpenReadAsync(string scope, string fileId, CancellationToken ct = default);
    Task<(OrgFile Descriptor, byte[] Bytes)?> ReadBytesAsync(string scope, string fileId, long? maxBytes = null, CancellationToken ct = default);
    Task<bool> DeleteAsync(string scope, string fileId, CancellationToken ct = default);
}

/// <summary>Optional startup probe for stores whose configuration or credentials can prevent every operation.</summary>
public interface IFileStoreStartupCheck
{
    Task CheckAvailabilityAsync(CancellationToken ct = default);
}

public static class FileStoreGuards
{
    public const long DefaultMaxBytes = 25 * 1024 * 1024;
    public const long DefaultMaxModelBytes = 10 * 1024 * 1024;

    public static string NormalizeScope(string scope)
    {
        if (string.IsNullOrWhiteSpace(scope))
            throw new FileStoreException(FileStoreErrorKind.InvalidRequest, "File scope cannot be empty.");
        return scope.Trim();
    }

    public static string ValidateFileId(string fileId)
    {
        if (string.IsNullOrWhiteSpace(fileId)
            || fileId.Any(char.IsWhiteSpace)
            || fileId.Contains('/', StringComparison.Ordinal)
            || fileId.Contains('\\', StringComparison.Ordinal)
            || fileId.Contains("..", StringComparison.Ordinal))
            throw new FileStoreException(FileStoreErrorKind.InvalidRequest, $"Invalid file id '{fileId}'.");
        return fileId.Trim();
    }

    public static string ValidateMediaType(string mediaType, IReadOnlyList<string>? allowedMediaTypes)
    {
        var normalized = OrgFile.NormalizeMediaType(mediaType);
        var slash = normalized.IndexOf('/');
        if (slash <= 0 || slash == normalized.Length - 1 || normalized.Any(char.IsWhiteSpace))
            throw new FileStoreException(FileStoreErrorKind.UnsupportedMediaType, $"Invalid media_type '{mediaType}'.");

        if (allowedMediaTypes is { Count: > 0 } && !IsAllowed(normalized, allowedMediaTypes))
            throw new FileStoreException(FileStoreErrorKind.UnsupportedMediaType,
                $"Media type '{normalized}' is not permitted by [files].allowed_media_types.");

        return normalized;
    }

    public static bool IsAllowed(string normalizedMediaType, IReadOnlyList<string> patterns)
    {
        var slash = normalizedMediaType.IndexOf('/');
        var typePrefix = slash > 0 ? normalizedMediaType[..slash] : normalizedMediaType;
        foreach (var raw in patterns)
        {
            var pat = OrgFile.NormalizeMediaType(raw);
            if (pat is "*" or "*/*") return true;
            if (pat.EndsWith("/*", StringComparison.Ordinal))
            {
                if (string.Equals(typePrefix, pat[..^2], StringComparison.Ordinal))
                    return true;
            }
            else if (string.Equals(normalizedMediaType, pat, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    public static async Task<(byte[] Bytes, string Sha256)> ReadBoundedAndHashAsync(
        Stream stream,
        long maxBytes,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[16 * 1024];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                throw new FileStoreException(FileStoreErrorKind.TooLarge, $"File exceeds max_bytes limit of {maxBytes} bytes.");
            hasher.AppendData(buffer, 0, read);
            ms.Write(buffer, 0, read);
        }
        var hash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        return (ms.ToArray(), hash);
    }

    public static string NewFileId() => "file_" + Guid.NewGuid().ToString("N");
}

public sealed class InMemoryFileStore(
    long maxBytes = FileStoreGuards.DefaultMaxBytes,
    long maxModelBytes = FileStoreGuards.DefaultMaxModelBytes,
    TimeSpan? ttl = null,
    IReadOnlyList<string>? allowedMediaTypes = null) : IFileStore
{
    private readonly ConcurrentDictionary<(string Scope, string Id), (OrgFile Descriptor, byte[] Bytes, DateTimeOffset StoredAt)> _items = new();

    public string BackendDescription => ttl is { } t ? $"in_memory (ttl={t.TotalHours:0.##}h)" : "in_memory";
    public long MaxBytes => maxBytes;
    public long MaxModelBytes => maxModelBytes;
    public IReadOnlyList<string>? AllowedMediaTypes => allowedMediaTypes;

    public async Task<OrgFile> PutAsync(string scope, Stream content, string mediaType, string? filename = null, CancellationToken ct = default)
    {
        var sc = FileStoreGuards.NormalizeScope(scope);
        var mt = FileStoreGuards.ValidateMediaType(mediaType, allowedMediaTypes);
        var (bytes, sha) = await FileStoreGuards.ReadBoundedAndHashAsync(content, maxBytes, ct).ConfigureAwait(false);
        return StoreBytes(sc, bytes, sha, mt, filename);
    }

    public Task<OrgFile> PutBytesAsync(string scope, ReadOnlyMemory<byte> content, string mediaType, string? filename = null, CancellationToken ct = default)
    {
        var sc = FileStoreGuards.NormalizeScope(scope);
        var mt = FileStoreGuards.ValidateMediaType(mediaType, allowedMediaTypes);
        if (content.Length > maxBytes)
            throw new FileStoreException(FileStoreErrorKind.TooLarge, $"File exceeds max_bytes limit of {maxBytes} bytes.");
        var bytes = content.ToArray();
        var sha = OrgFile.ComputeSha256Hex(bytes);
        return Task.FromResult(StoreBytes(sc, bytes, sha, mt, filename));
    }

    private OrgFile StoreBytes(string scope, byte[] bytes, string sha, string mediaType, string? filename)
    {
        var descriptor = new OrgFile(
            Id: FileStoreGuards.NewFileId(),
            Sha256: sha,
            MediaType: mediaType,
            SizeBytes: bytes.LongLength,
            Filename: OrgFile.SanitizeFilename(filename));
        _items[(scope, descriptor.Id)] = (descriptor, bytes, DateTimeOffset.UtcNow);
        return descriptor;
    }

    public Task<OrgFile?> StatAsync(string scope, string fileId, CancellationToken ct = default)
    {
        var entry = TryGetValid(FileStoreGuards.NormalizeScope(scope), FileStoreGuards.ValidateFileId(fileId));
        return Task.FromResult(entry?.Descriptor);
    }

    public Task<(OrgFile Descriptor, Stream Content)?> OpenReadAsync(string scope, string fileId, CancellationToken ct = default)
    {
        var entry = TryGetValid(FileStoreGuards.NormalizeScope(scope), FileStoreGuards.ValidateFileId(fileId));
        if (entry is null) return Task.FromResult<(OrgFile, Stream)?>(null);
        return Task.FromResult<(OrgFile, Stream)?>((entry.Value.Descriptor, new MemoryStream(entry.Value.Bytes, writable: false)));
    }

    public Task<(OrgFile Descriptor, byte[] Bytes)?> ReadBytesAsync(string scope, string fileId, long? maxReadBytes = null, CancellationToken ct = default)
    {
        var entry = TryGetValid(FileStoreGuards.NormalizeScope(scope), FileStoreGuards.ValidateFileId(fileId));
        if (entry is null) return Task.FromResult<(OrgFile, byte[])?>(null);
        var cap = maxReadBytes ?? maxBytes;
        if (entry.Value.Bytes.LongLength > cap)
            throw new FileStoreException(FileStoreErrorKind.TooLarge, $"File '{fileId}' ({entry.Value.Bytes.LongLength} bytes) exceeds read limit of {cap} bytes.");
        return Task.FromResult<(OrgFile, byte[])?>((entry.Value.Descriptor, entry.Value.Bytes.ToArray()));
    }

    public Task<bool> DeleteAsync(string scope, string fileId, CancellationToken ct = default)
        => Task.FromResult(_items.TryRemove((FileStoreGuards.NormalizeScope(scope), FileStoreGuards.ValidateFileId(fileId)), out _));

    private (OrgFile Descriptor, byte[] Bytes, DateTimeOffset StoredAt)? TryGetValid(string scope, string fileId)
    {
        if (!_items.TryGetValue((scope, fileId), out var entry)) return null;
        if (ttl is { } t && DateTimeOffset.UtcNow - entry.StoredAt > t)
        {
            _items.TryRemove((scope, fileId), out _);
            return null;
        }
        return entry;
    }
}

/// <summary>
/// Local filesystem file store. Isolates each scope into a hashed subdirectory and writes both
/// content bytes (`&lt;id&gt;.bin`) and descriptor metadata (`&lt;id&gt;.json`) atomically via temp-file rename.
/// </summary>
public sealed class LocalFileStore : IFileStore
{
    private sealed record StoredMeta(OrgFile Descriptor, DateTimeOffset StoredAtUtc);

    private readonly string _rootDir;
    private readonly long _maxBytes;
    private readonly long _maxModelBytes;
    private readonly TimeSpan? _ttl;
    private readonly IReadOnlyList<string>? _allowedMediaTypes;

    public string BackendDescription => $"local ({_rootDir})";
    public long MaxBytes => _maxBytes;
    public long MaxModelBytes => _maxModelBytes;
    public IReadOnlyList<string>? AllowedMediaTypes => _allowedMediaTypes;

    public LocalFileStore(
        string rootDirectory,
        long maxBytes = FileStoreGuards.DefaultMaxBytes,
        long maxModelBytes = FileStoreGuards.DefaultMaxModelBytes,
        TimeSpan? ttl = null,
        IReadOnlyList<string>? allowedMediaTypes = null)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
            throw new ArgumentException("LocalFileStore requires a root directory.", nameof(rootDirectory));
        _rootDir = Path.GetFullPath(rootDirectory);
        _maxBytes = maxBytes;
        _maxModelBytes = maxModelBytes;
        _ttl = ttl;
        _allowedMediaTypes = allowedMediaTypes;
        Directory.CreateDirectory(_rootDir);
    }

    private string ScopeDir(string scope)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope))).ToLowerInvariant()[..24];
        var dir = Path.Combine(_rootDir, hash);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private (string DataPath, string MetaPath) PathsFor(string scope, string fileId)
    {
        var dir = ScopeDir(scope);
        return (Path.Combine(dir, $"{fileId}.bin"), Path.Combine(dir, $"{fileId}.json"));
    }

    public async Task<OrgFile> PutAsync(string scope, Stream content, string mediaType, string? filename = null, CancellationToken ct = default)
    {
        var sc = FileStoreGuards.NormalizeScope(scope);
        var mt = FileStoreGuards.ValidateMediaType(mediaType, _allowedMediaTypes);
        var fileId = FileStoreGuards.NewFileId();
        var (dataPath, metaPath) = PathsFor(sc, fileId);
        var tmpData = dataPath + ".tmp." + Guid.NewGuid().ToString("N");
        var tmpMeta = metaPath + ".tmp." + Guid.NewGuid().ToString("N");

        long total = 0;
        string sha;
        try
        {
            await using (var fs = new FileStream(tmpData, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16 * 1024, useAsync: true))
            using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[16 * 1024];
                while (true)
                {
                    var read = await content.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read == 0) break;
                    total += read;
                    if (total > _maxBytes)
                        throw new FileStoreException(FileStoreErrorKind.TooLarge, $"File exceeds max_bytes limit of {_maxBytes} bytes.");
                    hasher.AppendData(buffer, 0, read);
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
                sha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            }

            var descriptor = new OrgFile(fileId, sha, mt, total, OrgFile.SanitizeFilename(filename));
            var metaJson = JsonSerializer.Serialize(new StoredMeta(descriptor, DateTimeOffset.UtcNow));
            await File.WriteAllTextAsync(tmpMeta, metaJson, Encoding.UTF8, ct).ConfigureAwait(false);
            await AtomicFileIO.ReplaceAsync(tmpData, dataPath, ct).ConfigureAwait(false);
            await AtomicFileIO.ReplaceAsync(tmpMeta, metaPath, ct).ConfigureAwait(false);
            return descriptor;
        }
        catch
        {
            TryDeleteQuietly(tmpData);
            TryDeleteQuietly(tmpMeta);
            TryDeleteQuietly(dataPath);
            throw;
        }
    }

    public async Task<OrgFile> PutBytesAsync(string scope, ReadOnlyMemory<byte> content, string mediaType, string? filename = null, CancellationToken ct = default)
    {
        if (content.Length > _maxBytes)
            throw new FileStoreException(FileStoreErrorKind.TooLarge, $"File exceeds max_bytes limit of {_maxBytes} bytes.");
        using var ms = new MemoryStream(content.ToArray(), writable: false);
        return await PutAsync(scope, ms, mediaType, filename, ct).ConfigureAwait(false);
    }

    public async Task<OrgFile?> StatAsync(string scope, string fileId, CancellationToken ct = default)
    {
        var sc = FileStoreGuards.NormalizeScope(scope);
        var id = FileStoreGuards.ValidateFileId(fileId);
        var (dataPath, metaPath) = PathsFor(sc, id);
        var meta = await ReadMetaIfValidAsync(dataPath, metaPath, ct).ConfigureAwait(false);
        return meta?.Descriptor;
    }

    public async Task<(OrgFile Descriptor, Stream Content)?> OpenReadAsync(string scope, string fileId, CancellationToken ct = default)
    {
        var sc = FileStoreGuards.NormalizeScope(scope);
        var id = FileStoreGuards.ValidateFileId(fileId);
        var (dataPath, metaPath) = PathsFor(sc, id);
        var meta = await ReadMetaIfValidAsync(dataPath, metaPath, ct).ConfigureAwait(false);
        if (meta is null || !File.Exists(dataPath)) return null;
        return (meta.Descriptor, await AtomicFileIO.OpenReadAsync(dataPath, ct).ConfigureAwait(false));
    }

    public async Task<(OrgFile Descriptor, byte[] Bytes)?> ReadBytesAsync(string scope, string fileId, long? maxReadBytes = null, CancellationToken ct = default)
    {
        var opened = await OpenReadAsync(scope, fileId, ct).ConfigureAwait(false);
        if (opened is null) return null;
        await using var stream = opened.Value.Content;
        var cap = maxReadBytes ?? _maxBytes;
        if (opened.Value.Descriptor.SizeBytes > cap)
            throw new FileStoreException(FileStoreErrorKind.TooLarge, $"File '{fileId}' ({opened.Value.Descriptor.SizeBytes} bytes) exceeds read limit of {cap} bytes.");
        var (bytes, _) = await FileStoreGuards.ReadBoundedAndHashAsync(stream, cap, ct).ConfigureAwait(false);
        return (opened.Value.Descriptor, bytes);
    }

    public Task<bool> DeleteAsync(string scope, string fileId, CancellationToken ct = default)
    {
        var sc = FileStoreGuards.NormalizeScope(scope);
        var id = FileStoreGuards.ValidateFileId(fileId);
        var (dataPath, metaPath) = PathsFor(sc, id);
        bool existed = File.Exists(dataPath) || File.Exists(metaPath);
        TryDeleteQuietly(dataPath);
        TryDeleteQuietly(metaPath);
        return Task.FromResult(existed);
    }

    private async Task<StoredMeta?> ReadMetaIfValidAsync(string dataPath, string metaPath, CancellationToken ct)
    {
        if (!File.Exists(metaPath) || !File.Exists(dataPath)) return null;
        try
        {
            var json = await AtomicFileIO.ReadAllTextAsync(metaPath, ct).ConfigureAwait(false);
            var meta = JsonSerializer.Deserialize<StoredMeta>(json);
            if (meta is null) return null;
            if (_ttl is { } t && DateTimeOffset.UtcNow - meta.StoredAtUtc > t)
            {
                TryDeleteQuietly(dataPath);
                TryDeleteQuietly(metaPath);
                return null;
            }
            return meta;
        }
        // Deleted since the check above. A file that is only in use isn't missing.
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

public static class FileStoreFactory
{
    public delegate IFileStore FactoryFunc(FileStoreBindingEntry binding, string? baseDirectory);

    private static readonly ConcurrentDictionary<string, FactoryFunc> Registry = new(StringComparer.OrdinalIgnoreCase);

    public static void Register(string backend, FactoryFunc factory) => Registry[backend] = factory;

    public static IFileStore Create(FileStoreBindingEntry? binding, string? baseDirectory = null)
        => Create(binding, baseDirectory, null);

    public static IFileStore Create(FileStoreBindingEntry? binding, string? baseDirectory, RuntimeProviders? plugins)
    {
        var cfg = binding ?? new FileStoreBindingEntry();
        var ttl = cfg.TtlHours is { } h ? TimeSpan.FromHours(h) : (TimeSpan?)null;
        var backend = cfg.Backend.Trim().ToLowerInvariant();
        if ((plugins?.File.GetValueOrDefault(backend) ?? Registry.GetValueOrDefault(backend)) is { } custom)
            return custom(cfg, baseDirectory);

        return backend switch
        {
            "in_memory" or "memory" => new InMemoryFileStore(cfg.MaxBytes, cfg.MaxModelBytes, ttl, cfg.AllowedMediaTypes),
            "local" or "file" or "filesystem" => new LocalFileStore(
                ResolvePath(cfg.Path ?? ".aorg-files", baseDirectory),
                cfg.MaxBytes, cfg.MaxModelBytes, ttl, cfg.AllowedMediaTypes),
            "s3" or "gcs" or "azure_blob" => throw new NotSupportedException(
                $"File store plugin '{backend}' is not installed. Install it with 'aorg-server plugin install <package> --plugin-dir <dir>'."),
            _ => throw new NotSupportedException(
                $".NET host: unknown [files].backend '{cfg.Backend}'. Built-in backends: 'in_memory', 'local'; file store plugins: 's3', 'gcs', 'azure_blob'.")
        };
    }

    /// <summary>Reads a non-empty `[files]` option, or throws naming the backend and the missing key.</summary>
    public static string RequireOption(FileStoreBindingEntry binding, string key)
        => binding.Options is not null && binding.Options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : throw new InvalidOperationException($"Missing required '{key}' option for files.{binding.Backend} backend.");

    private static string ResolvePath(string path, string? baseDirectory)
        => Path.IsPathRooted(path) || string.IsNullOrWhiteSpace(baseDirectory)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(baseDirectory, path));
}
