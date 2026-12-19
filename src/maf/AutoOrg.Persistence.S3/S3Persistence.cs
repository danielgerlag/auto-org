using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Persistence.S3;

public static class S3Persistence
{
    public static void Register()
    {
        FileStoreFactory.Register("s3", (binding, _) =>
        {
            var opts = binding.Options;
            var bucket = RequireOption(opts, "bucket", "files.s3");
            var prefix = opts?.GetValueOrDefault("prefix");
            var region = opts?.GetValueOrDefault("region");
            var endpoint = opts?.GetValueOrDefault("endpoint") ?? opts?.GetValueOrDefault("endpoint_url");
            bool? forcePathStyle = opts is not null && opts.TryGetValue("force_path_style", out var rawFps) && !string.IsNullOrWhiteSpace(rawFps)
                ? rawFps.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)
                : null;
            var accessKeyId = opts?.GetValueOrDefault("access_key_id");
            var secretAccessKey = opts?.GetValueOrDefault("secret_access_key");
            var sessionToken = opts?.GetValueOrDefault("session_token");
            var ttl = binding.TtlHours is { } h ? TimeSpan.FromHours(h) : (TimeSpan?)null;

            return new S3FileStore(
                bucketName: bucket,
                prefix: prefix,
                region: region,
                serviceUrl: endpoint,
                forcePathStyle: forcePathStyle,
                accessKeyId: accessKeyId,
                secretAccessKey: secretAccessKey,
                sessionToken: sessionToken,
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
/// Amazon S3 implementation of <see cref="IFileStore"/> for `.aorg` <c>File</c> fields and
/// cross-node sandbox workspace archives.
/// Stores file bytes as `<prefix>/<scopeHash>/<fileId>.bin` and metadata as `<prefix>/<scopeHash>/<fileId>.json`.
/// </summary>
public sealed class S3FileStore : IFileStore, IDisposable
{
    private sealed record StoredMeta(OrgFile Descriptor, DateTimeOffset StoredAtUtc);

    private readonly IAmazonS3 _client;
    private readonly bool _ownsClient;
    private readonly string _bucket;
    private readonly string _prefix;
    private readonly long _maxBytes;
    private readonly long _maxModelBytes;
    private readonly TimeSpan? _ttl;
    private readonly IReadOnlyList<string>? _allowedMediaTypes;

    public string BackendDescription => string.IsNullOrEmpty(_prefix) ? $"s3 ({_bucket})" : $"s3 ({_bucket}/{_prefix})";
    public long MaxBytes => _maxBytes;
    public long MaxModelBytes => _maxModelBytes;
    public IReadOnlyList<string>? AllowedMediaTypes => _allowedMediaTypes;

    public S3FileStore(
        string bucketName,
        string? prefix = null,
        string? region = null,
        string? serviceUrl = null,
        bool? forcePathStyle = null,
        string? accessKeyId = null,
        string? secretAccessKey = null,
        string? sessionToken = null,
        long maxBytes = FileStoreGuards.DefaultMaxBytes,
        long maxModelBytes = FileStoreGuards.DefaultMaxModelBytes,
        TimeSpan? ttl = null,
        IReadOnlyList<string>? allowedMediaTypes = null)
        : this(
            CreateClient(region, serviceUrl, forcePathStyle, accessKeyId, secretAccessKey, sessionToken),
            bucketName,
            prefix,
            maxBytes,
            maxModelBytes,
            ttl,
            allowedMediaTypes,
            ownsClient: true)
    {
    }

    public S3FileStore(
        IAmazonS3 client,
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
            throw new ArgumentException("S3FileStore requires a bucket name.", nameof(bucketName));
        _client = client;
        _ownsClient = ownsClient;
        _bucket = bucketName.Trim();
        _prefix = NormalizePrefix(prefix);
        _maxBytes = maxBytes;
        _maxModelBytes = maxModelBytes;
        _ttl = ttl;
        _allowedMediaTypes = allowedMediaTypes;
    }

    internal static AmazonS3Config BuildClientConfig(
        string? region,
        string? serviceUrl,
        bool? forcePathStyle)
    {
        var config = new AmazonS3Config();
        if (!string.IsNullOrWhiteSpace(serviceUrl))
        {
            config.ServiceURL = serviceUrl.Trim();
            config.ForcePathStyle = forcePathStyle ?? true;
            if (!string.IsNullOrWhiteSpace(region))
                config.AuthenticationRegion = region.Trim();
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(region))
                config.RegionEndpoint = RegionEndpoint.GetBySystemName(region.Trim());
            if (forcePathStyle.HasValue)
                config.ForcePathStyle = forcePathStyle.Value;
        }
        return config;
    }

    private static AmazonS3Client CreateClient(
        string? region,
        string? serviceUrl,
        bool? forcePathStyle,
        string? accessKeyId,
        string? secretAccessKey,
        string? sessionToken)
    {
        var config = BuildClientConfig(region, serviceUrl, forcePathStyle);

        if (!string.IsNullOrWhiteSpace(accessKeyId) && !string.IsNullOrWhiteSpace(secretAccessKey))
        {
            AWSCredentials creds = !string.IsNullOrWhiteSpace(sessionToken)
                ? new SessionAWSCredentials(accessKeyId.Trim(), secretAccessKey.Trim(), sessionToken.Trim())
                : new BasicAWSCredentials(accessKeyId.Trim(), secretAccessKey.Trim());
            return new AmazonS3Client(creds, config);
        }

        return new AmazonS3Client(config);
    }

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
            await _client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = _bucket,
                Key = dataKey,
                InputStream = dataStream,
                ContentType = mediaType,
                AutoCloseStream = false
            }, ct).ConfigureAwait(false);
        }

        var metaJson = JsonSerializer.Serialize(new StoredMeta(descriptor, DateTimeOffset.UtcNow));
        await _client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _bucket,
            Key = metaKey,
            ContentBody = metaJson,
            ContentType = "application/json"
        }, ct).ConfigureAwait(false);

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
        var (dataKey, _) = ObjectKeys(sc, id);
        try
        {
            var resp = await _client.GetObjectAsync(new GetObjectRequest { BucketName = _bucket, Key = dataKey }, ct).ConfigureAwait(false);
            return (meta.Descriptor, new ResponseDisposingStream(resp.ResponseStream, resp));
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            return null;
        }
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
            using var resp = await _client.GetObjectAsync(new GetObjectRequest { BucketName = _bucket, Key = metaKey }, ct).ConfigureAwait(false);
            using var reader = new StreamReader(resp.ResponseStream, Encoding.UTF8);
            var json = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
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
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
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
            await _client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = _bucket, Key = key }, ct).ConfigureAwait(false);
            return true;
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            return false;
        }
    }

    private async Task TryDeleteObjectAsync(string key, CancellationToken ct)
    {
        try
        {
            await _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = key }, ct).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
        }
    }

    private static bool IsNotFound(AmazonS3Exception ex) =>
        ex.StatusCode == HttpStatusCode.NotFound
        || string.Equals(ex.ErrorCode, "NoSuchKey", StringComparison.OrdinalIgnoreCase)
        || string.Equals(ex.ErrorCode, "NotFound", StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        if (_ownsClient)
            _client.Dispose();
    }

    private sealed class ResponseDisposingStream(Stream inner, IDisposable owner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                owner.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            owner.Dispose();
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
