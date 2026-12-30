using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

/// <summary>
/// <see cref="IFileStore"/> over an object storage bucket. Owns object naming, metadata, limits, hashing and TTL expiry;
/// a provider supplies only the calls to its SDK.
/// Stores file bytes as `<c>&lt;prefix&gt;/&lt;scopeHash&gt;/&lt;fileId&gt;.bin</c>` and metadata as `<c>.json</c>` beside it,
/// in the same format as Python's <c>ObjectFileStore</c>.
/// </summary>
public abstract class ObjectFileStore : IFileStore
{
    private static readonly JsonDocumentOptions MetadataOptions = new() { AllowDuplicateProperties = false };

    private readonly string _prefix;
    private readonly TimeSpan? _ttl;

    protected ObjectFileStore(
        string backend,
        string bucket,
        string? prefix,
        long maxBytes,
        long maxModelBytes,
        TimeSpan? ttl,
        IReadOnlyList<string>? allowedMediaTypes)
    {
        if (string.IsNullOrWhiteSpace(bucket))
            throw new ArgumentException($"The {backend} file store requires a bucket name.", nameof(bucket));
        Bucket = bucket.Trim();
        _prefix = prefix?.Trim().Trim('/') ?? "";
        _ttl = ttl;
        MaxBytes = maxBytes;
        MaxModelBytes = maxModelBytes;
        AllowedMediaTypes = allowedMediaTypes;
        BackendDescription = _prefix.Length == 0 ? $"{backend} ({Bucket})" : $"{backend} ({Bucket}/{_prefix})";
    }

    protected string Bucket { get; }
    public string BackendDescription { get; }
    public long MaxBytes { get; }
    public long MaxModelBytes { get; }
    public IReadOnlyList<string>? AllowedMediaTypes { get; }

    protected abstract Task PutObjectAsync(string key, byte[] content, string contentType, CancellationToken ct);

    /// <summary>
    /// Opens an object for reading. The returned stream is bounded by the caller, so <paramref name="maxBytes"/> matters only
    /// to SDKs that download into a buffer: they must stop with <see cref="ReadLimitExceeded"/> once they pass it.
    /// Reading a stream that fetches lazily may also fail as not found, if the object is deleted after it was opened.
    /// </summary>
    protected abstract Task<Stream> OpenObjectAsync(string key, long maxBytes, CancellationToken ct);

    protected abstract Task<bool> ObjectExistsAsync(string key, CancellationToken ct);

    protected abstract Task DeleteObjectAsync(string key, CancellationToken ct);

    /// <summary>Whether an exception from one of the calls above means the object does not exist.</summary>
    protected abstract bool IsNotFound(Exception exception);

    protected static FileStoreException ReadLimitExceeded(long maxBytes)
        => new(FileStoreErrorKind.TooLarge, $"Stored file exceeds read limit of {maxBytes} bytes.");

    internal (string DataKey, string MetaKey) ObjectKeys(string scope, string fileId)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope)))[..24];
        var lead = _prefix.Length == 0 ? hash : $"{_prefix}/{hash}";
        return ($"{lead}/{fileId}.bin", $"{lead}/{fileId}.json");
    }

    public async Task<OrgFile> PutAsync(string scope, Stream content, string mediaType, string? filename = null, CancellationToken ct = default)
    {
        var sc = FileStoreGuards.NormalizeScope(scope);
        var mt = FileStoreGuards.ValidateMediaType(mediaType, AllowedMediaTypes);
        var (bytes, sha) = await FileStoreGuards.ReadBoundedAndHashAsync(content, MaxBytes, ct).ConfigureAwait(false);
        return await UploadAsync(sc, bytes, sha, mt, filename, ct).ConfigureAwait(false);
    }

    public async Task<OrgFile> PutBytesAsync(string scope, ReadOnlyMemory<byte> content, string mediaType, string? filename = null, CancellationToken ct = default)
    {
        var sc = FileStoreGuards.NormalizeScope(scope);
        var mt = FileStoreGuards.ValidateMediaType(mediaType, AllowedMediaTypes);
        if (content.Length > MaxBytes)
            throw new FileStoreException(FileStoreErrorKind.TooLarge, $"File exceeds max_bytes limit of {MaxBytes} bytes.");
        var bytes = content.ToArray();
        return await UploadAsync(sc, bytes, OrgFile.ComputeSha256Hex(bytes), mt, filename, ct).ConfigureAwait(false);
    }

    private async Task<OrgFile> UploadAsync(string scope, byte[] bytes, string sha, string mediaType, string? filename, CancellationToken ct)
    {
        var descriptor = new OrgFile(FileStoreGuards.NewFileId(), sha, mediaType, bytes.LongLength, OrgFile.SanitizeFilename(filename));
        var (dataKey, metaKey) = ObjectKeys(scope, descriptor.Id);
        await PutObjectAsync(dataKey, bytes, mediaType, ct).ConfigureAwait(false);
        var metadata = JsonSerializer.SerializeToUtf8Bytes(new { descriptor, stored_at = UnixSecondsNow() });
        await PutObjectAsync(metaKey, metadata, "application/json", ct).ConfigureAwait(false);
        return descriptor;
    }

    public Task<OrgFile?> StatAsync(string scope, string fileId, CancellationToken ct = default)
        => ReadDescriptorAsync(FileStoreGuards.NormalizeScope(scope), FileStoreGuards.ValidateFileId(fileId), ct);

    public Task<(OrgFile Descriptor, Stream Content)?> OpenReadAsync(string scope, string fileId, CancellationToken ct = default)
        => OpenAsync(scope, fileId, MaxBytes, ct);

    public async Task<(OrgFile Descriptor, byte[] Bytes)?> ReadBytesAsync(string scope, string fileId, long? maxReadBytes = null, CancellationToken ct = default)
    {
        if (await OpenAsync(scope, fileId, maxReadBytes ?? MaxBytes, ct).ConfigureAwait(false) is not var (descriptor, content))
            return null;
        await using (content.ConfigureAwait(false))
        {
            if (content is MemoryStream buffered)
                return (descriptor, buffered.ToArray());
            using var ms = new MemoryStream();
            try
            {
                await content.CopyToAsync(ms, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsNotFound(ex))
            {
                return null;
            }
            return (descriptor, ms.ToArray());
        }
    }

    private async Task<(OrgFile Descriptor, Stream Content)?> OpenAsync(string scope, string fileId, long maxBytes, CancellationToken ct)
    {
        var sc = FileStoreGuards.NormalizeScope(scope);
        var id = FileStoreGuards.ValidateFileId(fileId);
        if (await ReadDescriptorAsync(sc, id, ct).ConfigureAwait(false) is not { } descriptor)
            return null;
        if (descriptor.SizeBytes > maxBytes)
            throw new FileStoreException(FileStoreErrorKind.TooLarge, $"File '{id}' ({descriptor.SizeBytes} bytes) exceeds read limit of {maxBytes} bytes.");
        if (await TryOpenObjectAsync(ObjectKeys(sc, id).DataKey, maxBytes, ct).ConfigureAwait(false) is not { } content)
            return null;

        // The stored object can be larger than its metadata claims. Seekable streams stay seekable so HTTP range requests work.
        if (!content.CanSeek)
            return (descriptor, new BoundedReadStream(content, maxBytes));
        if (content.Length <= maxBytes)
            return (descriptor, content);
        await content.DisposeAsync().ConfigureAwait(false);
        throw ReadLimitExceeded(maxBytes);
    }

    public async Task<bool> DeleteAsync(string scope, string fileId, CancellationToken ct = default)
    {
        var (dataKey, metaKey) = ObjectKeys(FileStoreGuards.NormalizeScope(scope), FileStoreGuards.ValidateFileId(fileId));
        if (!await ExistsAsync(metaKey, ct).ConfigureAwait(false) && !await ExistsAsync(dataKey, ct).ConfigureAwait(false))
            return false;
        await DeletePairAsync(dataKey, metaKey, ct).ConfigureAwait(false);
        return true;
    }

    private async Task<OrgFile?> ReadDescriptorAsync(string scope, string fileId, CancellationToken ct)
    {
        var (dataKey, metaKey) = ObjectKeys(scope, fileId);
        if (await TryOpenObjectAsync(metaKey, long.MaxValue, ct).ConfigureAwait(false) is not { } content)
            return null;

        OrgFile? descriptor;
        double storedAt;
        await using (content.ConfigureAwait(false))
        {
            try
            {
                using var doc = await JsonDocument.ParseAsync(content, MetadataOptions, ct).ConfigureAwait(false);
                if (!TryReadMetadata(doc.RootElement, out descriptor, out storedAt))
                    return null;
            }
            catch (Exception ex) when (ex is JsonException || IsNotFound(ex))
            {
                return null;
            }
        }

        if (_ttl is { } ttl && UnixSecondsNow() - storedAt > ttl.TotalSeconds)
        {
            await DeletePairAsync(dataKey, metaKey, ct).ConfigureAwait(false);
            return null;
        }
        return descriptor;
    }

    private static bool TryReadMetadata(JsonElement root, out OrgFile? descriptor, out double storedAt)
    {
        descriptor = null;
        storedAt = 0;
        try
        {
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("stored_at", out var storedAtElement)
                && storedAtElement.ValueKind == JsonValueKind.Number
                && storedAtElement.TryGetDouble(out storedAt)
                && double.IsFinite(storedAt)
                && root.TryGetProperty("descriptor", out var descriptorElement)
                && OrgFile.TryFromObject(descriptorElement, out descriptor, out _);
        }
        catch (InvalidOperationException)
        {
            // JsonElement accepts a string with an unpaired surrogate escape when parsing but throws when it is read.
            return false;
        }
    }

    private static double UnixSecondsNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private async Task<Stream?> TryOpenObjectAsync(string key, long maxBytes, CancellationToken ct)
    {
        try
        {
            return await OpenObjectAsync(key, maxBytes, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            return null;
        }
    }

    private async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        try
        {
            return await ObjectExistsAsync(key, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            return false;
        }
    }

    /// <summary>Deletes the data first, so an interrupted delete leaves metadata that a later delete or expiry can find.</summary>
    private async Task DeletePairAsync(string dataKey, string metaKey, CancellationToken ct)
    {
        foreach (var key in (string[])[dataKey, metaKey])
        {
            try
            {
                await DeleteObjectAsync(key, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsNotFound(ex))
            {
            }
        }
    }

    private sealed class BoundedReadStream(Stream inner, long maxBytes) : Stream
    {
        private long _read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Account(inner.Read(buffer, offset, count));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => Account(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        private int Account(int count)
        {
            _read += count;
            return _read <= maxBytes ? count : throw ReadLimitExceeded(maxBytes);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
