using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.Storage.V1;

namespace AutoOrg.Persistence.Gcs;

public static class GcsPersistence
{
    public static void Register()
    {
        FileStoreFactory.Register("gcs", (binding, _) =>
        {
            var opts = binding.Options;
            var bucket = RequireOption(opts, "bucket", "files.gcs");
            var prefix = opts?.GetValueOrDefault("prefix");
            var endpoint = opts?.GetValueOrDefault("endpoint") ?? opts?.GetValueOrDefault("endpoint_url");
            var credentialsPath = opts?.GetValueOrDefault("credentials_path") ?? opts?.GetValueOrDefault("credentials_file");
            var unauthenticated = opts is not null
                && opts.TryGetValue("unauthenticated", out var rawUnauth)
                && !string.IsNullOrWhiteSpace(rawUnauth)
                && rawUnauth.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
            var ttl = binding.TtlHours is { } h ? TimeSpan.FromHours(h) : (TimeSpan?)null;

            return new GcsFileStore(
                bucketName: bucket,
                prefix: prefix,
                endpointUrl: endpoint,
                credentialsPath: credentialsPath,
                unauthenticated: unauthenticated,
                maxBytes: binding.MaxBytes,
                maxModelBytes: binding.MaxModelBytes,
                ttl: ttl,
                allowedMediaTypes: binding.AllowedMediaTypes);
        });
    }

    private static string RequireOption(IReadOnlyDictionary<string, string>? options, string key, string context)
        => options is not null && options.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)
            ? v.Trim()
            : throw new InvalidOperationException($"Missing required '{key}' option for {context} backend.");
}

/// <summary>
/// Google Cloud Storage implementation of <see cref="IFileStore"/> for `.aorg` <c>File</c> fields and
/// cross-node sandbox workspace archives.
/// Stores file bytes as `<prefix>/<scopeHash>/<fileId>.bin` and metadata as `<prefix>/<scopeHash>/<fileId>.json`.
/// </summary>
public sealed class GcsFileStore : IFileStore, IDisposable
{
    private sealed record StoredMeta(OrgFile Descriptor, DateTimeOffset StoredAtUtc);

    private readonly StorageClient _client;
    private readonly bool _ownsClient;
    private readonly string _bucket;
    private readonly string _prefix;
    private readonly long _maxBytes;
    private readonly long _maxModelBytes;
    private readonly TimeSpan? _ttl;
    private readonly IReadOnlyList<string>? _allowedMediaTypes;

    public string BackendDescription => string.IsNullOrEmpty(_prefix) ? $"gcs ({_bucket})" : $"gcs ({_bucket}/{_prefix})";
    public long MaxBytes => _maxBytes;
    public long MaxModelBytes => _maxModelBytes;
    public IReadOnlyList<string>? AllowedMediaTypes => _allowedMediaTypes;

    public GcsFileStore(
        string bucketName,
        string? prefix = null,
        string? endpointUrl = null,
        string? credentialsPath = null,
        bool unauthenticated = false,
        long maxBytes = FileStoreGuards.DefaultMaxBytes,
        long maxModelBytes = FileStoreGuards.DefaultMaxModelBytes,
        TimeSpan? ttl = null,
        IReadOnlyList<string>? allowedMediaTypes = null)
        : this(
            CreateClient(endpointUrl, credentialsPath, unauthenticated),
            bucketName,
            prefix,
            maxBytes,
            maxModelBytes,
            ttl,
            allowedMediaTypes,
            ownsClient: true)
    {
    }

    public GcsFileStore(
        StorageClient client,
        string bucketName,
        string? prefix = null,
        long maxBytes = FileStoreGuards.DefaultMaxBytes,
        long maxModelBytes = FileStoreGuards.DefaultMaxModelBytes,
        TimeSpan? ttl = null,
        IReadOnlyList<string>? allowedMediaTypes = null,
        bool ownsClient = false)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (string.IsNullOrWhiteSpace(bucketName))
            throw new ArgumentException("GcsFileStore requires a bucket name.", nameof(bucketName));
        _client = client;
        _ownsClient = ownsClient;
        _bucket = bucketName.Trim();
        _prefix = NormalizePrefix(prefix);
        _maxBytes = maxBytes;
        _maxModelBytes = maxModelBytes;
        _ttl = ttl;
        _allowedMediaTypes = allowedMediaTypes;
    }

    internal static StorageClientBuilder BuildClientBuilder(
        string? endpointUrl,
        string? credentialsPath,
        bool unauthenticated)
    {
        var builder = new StorageClientBuilder();
        if (!string.IsNullOrWhiteSpace(endpointUrl))
            builder.BaseUri = endpointUrl.Trim();
        if (unauthenticated)
            builder.UnauthenticatedAccess = true;
        else if (!string.IsNullOrWhiteSpace(credentialsPath))
            builder.GoogleCredential = CredentialFactory.FromFile<ServiceAccountCredential>(credentialsPath.Trim()).ToGoogleCredential();
        return builder;
    }

    private static StorageClient CreateClient(string? endpointUrl, string? credentialsPath, bool unauthenticated)
        => BuildClientBuilder(endpointUrl, credentialsPath, unauthenticated).Build();

    private static string NormalizePrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return string.Empty;
        return prefix.Trim().Trim('/');
    }

    internal (string DataKey, string MetaKey) ObjectKeys(string scope, string fileId)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope))).ToLowerInvariant()[..24];
        var lead = string.IsNullOrEmpty(_prefix) ? hash : $"{_prefix}/{hash}";
        return ($"{lead}/{fileId}.bin", $"{lead}/{fileId}.json");
    }

    public async Task<OrgFile> PutAsync(string scope, Stream content, string mediaType, string? filename = null, CancellationToken ct = default)
    {
        var sc = FileStoreGuards.NormalizeScope(scope);
        var mt = FileStoreGuards.ValidateMediaType(mediaType, _allowedMediaTypes);
        var (bytes, sha) = await FileStoreGuards.ReadBoundedAndHashAsync(content, _maxBytes, ct).ConfigureAwait(false);
        return await UploadAsync(sc, bytes, sha, mt, filename, ct).ConfigureAwait(false);
    }

    public async Task<OrgFile> PutBytesAsync(string scope, ReadOnlyMemory<byte> content, string mediaType, string? filename = null, CancellationToken ct = default)
    {
        var sc = FileStoreGuards.NormalizeScope(scope);
        var mt = FileStoreGuards.ValidateMediaType(mediaType, _allowedMediaTypes);
        if (content.Length > _maxBytes)
            throw new FileStoreException(FileStoreErrorKind.TooLarge, $"File exceeds max_bytes limit of {_maxBytes} bytes.");
        var bytes = content.ToArray();
        return await UploadAsync(sc, bytes, OrgFile.ComputeSha256Hex(bytes), mt, filename, ct).ConfigureAwait(false);
    }

    private async Task<OrgFile> UploadAsync(string scope, byte[] bytes, string sha, string mediaType, string? filename, CancellationToken ct)
    {
        var fileId = FileStoreGuards.NewFileId();
        var (dataKey, metaKey) = ObjectKeys(scope, fileId);
        var descriptor = new OrgFile(fileId, sha, mediaType, bytes.LongLength, OrgFile.SanitizeFilename(filename));

        using (var dataStream = new MemoryStream(bytes, writable: false))
        {
            await _client.UploadObjectAsync(_bucket, dataKey, mediaType, dataStream, cancellationToken: ct).ConfigureAwait(false);
        }

        var metaBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new StoredMeta(descriptor, DateTimeOffset.UtcNow)));
        using (var metaStream = new MemoryStream(metaBytes, writable: false))
        {
            await _client.UploadObjectAsync(_bucket, metaKey, "application/json", metaStream, cancellationToken: ct).ConfigureAwait(false);
        }

        return descriptor;
    }

    public async Task<OrgFile?> StatAsync(string scope, string fileId, CancellationToken ct = default)
    {
        var meta = await ReadMetaIfValidAsync(FileStoreGuards.NormalizeScope(scope), FileStoreGuards.ValidateFileId(fileId), ct).ConfigureAwait(false);
        return meta?.Descriptor;
    }

    public async Task<(OrgFile Descriptor, Stream Content)?> OpenReadAsync(string scope, string fileId, CancellationToken ct = default)
    {
        var sc = FileStoreGuards.NormalizeScope(scope);
        var id = FileStoreGuards.ValidateFileId(fileId);
        var meta = await ReadMetaIfValidAsync(sc, id, ct).ConfigureAwait(false);
        if (meta is null) return null;
        if (meta.Descriptor.SizeBytes > _maxBytes)
            throw new FileStoreException(FileStoreErrorKind.TooLarge, $"File '{fileId}' ({meta.Descriptor.SizeBytes} bytes) exceeds read limit of {_maxBytes} bytes.");
        var (dataKey, _) = ObjectKeys(sc, id);
        var ms = new MemoryStream();
        try
        {
            using var bounded = new BoundedWriteStream(ms, _maxBytes, fileId);
            await _client.DownloadObjectAsync(_bucket, dataKey, bounded, cancellationToken: ct).ConfigureAwait(false);
            ms.Position = 0;
            return (meta.Descriptor, ms);
        }
        catch (GoogleApiException ex) when (IsNotFound(ex))
        {
            ms.Dispose();
            return null;
        }
        catch
        {
            ms.Dispose();
            throw;
        }
    }

    public async Task<(OrgFile Descriptor, byte[] Bytes)?> ReadBytesAsync(string scope, string fileId, long? maxReadBytes = null, CancellationToken ct = default)
    {
        var sc = FileStoreGuards.NormalizeScope(scope);
        var id = FileStoreGuards.ValidateFileId(fileId);
        var meta = await ReadMetaIfValidAsync(sc, id, ct).ConfigureAwait(false);
        if (meta is null) return null;
        var cap = maxReadBytes ?? _maxBytes;
        if (meta.Descriptor.SizeBytes > cap)
            throw new FileStoreException(FileStoreErrorKind.TooLarge, $"File '{fileId}' ({meta.Descriptor.SizeBytes} bytes) exceeds read limit of {cap} bytes.");
        var (dataKey, _) = ObjectKeys(sc, id);
        using var ms = new MemoryStream();
        try
        {
            using var bounded = new BoundedWriteStream(ms, cap, fileId);
            await _client.DownloadObjectAsync(_bucket, dataKey, bounded, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (GoogleApiException ex) when (IsNotFound(ex))
        {
            return null;
        }
        return (meta.Descriptor, ms.ToArray());
    }

    public async Task<bool> DeleteAsync(string scope, string fileId, CancellationToken ct = default)
    {
        var (dataKey, metaKey) = ObjectKeys(FileStoreGuards.NormalizeScope(scope), FileStoreGuards.ValidateFileId(fileId));
        var existed = await ObjectExistsAsync(metaKey, ct).ConfigureAwait(false)
                      || await ObjectExistsAsync(dataKey, ct).ConfigureAwait(false);
        if (!existed) return false;
        await TryDeleteObjectAsync(dataKey, ct).ConfigureAwait(false);
        await TryDeleteObjectAsync(metaKey, ct).ConfigureAwait(false);
        return true;
    }

    private async Task<StoredMeta?> ReadMetaIfValidAsync(string scope, string fileId, CancellationToken ct)
    {
        var (dataKey, metaKey) = ObjectKeys(scope, fileId);
        try
        {
            using var ms = new MemoryStream();
            await _client.DownloadObjectAsync(_bucket, metaKey, ms, cancellationToken: ct).ConfigureAwait(false);
            var json = Encoding.UTF8.GetString(ms.ToArray());
            var meta = ParseStoredMeta(json);
            if (meta is null) return null;
            if (_ttl is { } t && meta.StoredAtUtc != default && DateTimeOffset.UtcNow - meta.StoredAtUtc > t)
            {
                await TryDeleteObjectAsync(dataKey, ct).ConfigureAwait(false);
                await TryDeleteObjectAsync(metaKey, ct).ConfigureAwait(false);
                return null;
            }
            return meta;
        }
        catch (GoogleApiException ex) when (IsNotFound(ex))
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static StoredMeta? ParseStoredMeta(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;

        OrgFile? descriptor = null;
        if (doc.RootElement.TryGetProperty("Descriptor", out var descEl)
            || doc.RootElement.TryGetProperty("descriptor", out descEl))
        {
            descriptor = descEl.Deserialize<OrgFile>();
        }
        if (descriptor is null || string.IsNullOrWhiteSpace(descriptor.Id)) return null;

        DateTimeOffset storedAt = default;
        if (doc.RootElement.TryGetProperty("StoredAtUtc", out var dtEl)
            && dtEl.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(dtEl.GetString(), out var parsedDto))
        {
            storedAt = parsedDto;
        }
        else if (doc.RootElement.TryGetProperty("stored_at", out var epochEl)
                 && epochEl.ValueKind == JsonValueKind.Number
                 && epochEl.TryGetDouble(out var epochSec)
                 && double.IsFinite(epochSec)
                 && epochSec > 0)
        {
            storedAt = DateTimeOffset.FromUnixTimeMilliseconds((long)(epochSec * 1000.0));
        }

        return new StoredMeta(descriptor, storedAt);
    }

    private async Task<bool> ObjectExistsAsync(string key, CancellationToken ct)
    {
        try
        {
            await _client.GetObjectAsync(_bucket, key, cancellationToken: ct).ConfigureAwait(false);
            return true;
        }
        catch (GoogleApiException ex) when (IsNotFound(ex))
        {
            return false;
        }
    }

    private async Task TryDeleteObjectAsync(string key, CancellationToken ct)
    {
        try
        {
            await _client.DeleteObjectAsync(_bucket, key, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (GoogleApiException ex) when (IsNotFound(ex))
        {
        }
    }

    private static bool IsNotFound(GoogleApiException ex) => ex.HttpStatusCode == HttpStatusCode.NotFound;

    public void Dispose()
    {
        if (_ownsClient)
            _client.Dispose();
    }

    private sealed class BoundedWriteStream(Stream inner, long maxBytes, string fileId) : Stream
    {
        private long _written;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _written;
        public override long Position { get => _written; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private void Account(int count)
        {
            if (_written + count > maxBytes)
                throw new FileStoreException(FileStoreErrorKind.TooLarge, $"File '{fileId}' exceeds read limit of {maxBytes} bytes.");
            _written += count;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Account(count);
            inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Account(buffer.Length);
            inner.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Account(count);
            return inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Account(buffer.Length);
            return inner.WriteAsync(buffer, cancellationToken);
        }
    }
}
