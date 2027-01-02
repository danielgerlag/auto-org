using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using AutoOrg.Runtime;

namespace AutoOrg.Persistence.S3;

public static class S3Persistence
{
    public static void Register() => Register(RuntimeProviders.Global);

    public static void Register(RuntimeProviders providers)
    {
        providers.RegisterFile("s3", (binding, _) =>
        {
            var opts = binding.Options;
            var bucket = FileStoreFactory.RequireOption(binding, "bucket");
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
}

/// <summary>
/// Amazon S3 implementation of <see cref="IFileStore"/> for `.aorg` <c>File</c> fields and
/// cross-node sandbox workspace archives.
/// </summary>
public sealed class S3FileStore : ObjectFileStore, IFileStoreStartupCheck, IDisposable
{
    private readonly IAmazonS3 _client;
    private readonly bool _ownsClient;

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
        : base("s3", bucketName, prefix, maxBytes, maxModelBytes, ttl, allowedMediaTypes)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
        _ownsClient = ownsClient;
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

    protected override async Task PutObjectAsync(string key, byte[] content, string contentType, CancellationToken ct)
    {
        using var stream = new MemoryStream(content, writable: false);
        await CallAsync(() => _client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = Bucket,
            Key = key,
            InputStream = stream,
            ContentType = contentType,
            AutoCloseStream = false
        }, ct), ct, missingKeyAllowed: false).ConfigureAwait(false);
    }

    protected override async Task<Stream> OpenObjectAsync(string key, long maxBytes, CancellationToken ct)
    {
        var response = await CallAsync(() => _client.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = key }, ct), ct).ConfigureAwait(false);
        return await S3ReadStream.OpenAsync(response.ResponseStream, ct, TranslateStreamFailure).ConfigureAwait(false);
    }

    protected override async Task<bool> ObjectExistsAsync(string key, CancellationToken ct)
    {
        await CallAsync(() => _client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = Bucket, Key = key }, ct), ct).ConfigureAwait(false);
        return true;
    }

    protected override Task DeleteObjectAsync(string key, CancellationToken ct)
        => CallAsync(() => _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = Bucket, Key = key }, ct), ct);

    protected override bool IsNotFound(Exception exception)
        => exception is AmazonS3Exception ex
            && (string.Equals(ex.ErrorCode, "NoSuchKey", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ex.ErrorCode, "NotFound", StringComparison.OrdinalIgnoreCase)
                || (ex.StatusCode == HttpStatusCode.NotFound && string.IsNullOrEmpty(ex.ErrorCode)));

    public Task CheckAvailabilityAsync(CancellationToken ct = default)
        => CallAsync(() => _client.HeadBucketAsync(new HeadBucketRequest { BucketName = Bucket }, ct), ct, bucketProbe: true);

    private async Task<T> CallAsync<T>(Func<Task<T>> call, CancellationToken ct, bool bucketProbe = false, bool missingKeyAllowed = true)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (!bucketProbe && ex.StatusCode == HttpStatusCode.NotFound
            && (string.IsNullOrEmpty(ex.ErrorCode) || string.Equals(ex.ErrorCode, "NotFound", StringComparison.OrdinalIgnoreCase)))
        {
            // S3-compatible stores can return a generic 404 for both a missing key and a missing bucket.
            await CheckAvailabilityAsync(ct).ConfigureAwait(false);
            if (!missingKeyAllowed)
                throw new FileStoreException(FileStoreErrorKind.Unavailable, "S3 file store is unavailable (request failed).", ex);
            throw;
        }
        catch (AmazonS3Exception ex) when (!bucketProbe && missingKeyAllowed && IsNotFound(ex))
        {
            throw;
        }
        catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException)
        {
            var reason = ex is AmazonS3Exception s3 ? FailureReason(s3, bucketProbe) : "request failed";
            throw new FileStoreException(FileStoreErrorKind.Unavailable, $"S3 file store is unavailable ({reason}).", ex);
        }
    }

    private static string FailureReason(AmazonS3Exception ex, bool bucketProbe)
    {
        if (string.Equals(ex.ErrorCode, "NoSuchBucket", StringComparison.OrdinalIgnoreCase)
            || (bucketProbe && ex.StatusCode == HttpStatusCode.NotFound))
            return "bucket not found";
        if (ex.ErrorCode is not null && (ex.ErrorCode.Equals("InvalidAccessKeyId", StringComparison.OrdinalIgnoreCase)
            || ex.ErrorCode.Equals("SignatureDoesNotMatch", StringComparison.OrdinalIgnoreCase)
            || ex.ErrorCode.Equals("InvalidToken", StringComparison.OrdinalIgnoreCase)
            || ex.ErrorCode.Equals("ExpiredToken", StringComparison.OrdinalIgnoreCase)
            || ex.ErrorCode.Equals("TokenRefreshRequired", StringComparison.OrdinalIgnoreCase)
            || ex.ErrorCode.Equals("UnrecognizedClientException", StringComparison.OrdinalIgnoreCase)
            || ex.ErrorCode.Equals("InvalidClientTokenId", StringComparison.OrdinalIgnoreCase)
            || ex.ErrorCode.Equals("AuthFailure", StringComparison.OrdinalIgnoreCase))
            || ex.StatusCode == HttpStatusCode.Unauthorized)
            return "invalid credentials";
        if (ex.ErrorCode is not null && (ex.ErrorCode.Equals("AccessDenied", StringComparison.OrdinalIgnoreCase)
            || ex.ErrorCode.Equals("AllAccessDisabled", StringComparison.OrdinalIgnoreCase)
            || ex.ErrorCode.Equals("Forbidden", StringComparison.OrdinalIgnoreCase))
            || ex.StatusCode == HttpStatusCode.Forbidden)
            return "access denied";
        return "request failed";
    }

    private static Exception TranslateStreamFailure(Exception ex)
    {
        if (ex is AmazonS3Exception s3)
        {
            if (string.Equals(s3.ErrorCode, "NoSuchKey", StringComparison.OrdinalIgnoreCase))
                return ex;
            return new FileStoreException(FileStoreErrorKind.Unavailable, $"S3 file store is unavailable ({FailureReason(s3, bucketProbe: false)}).", ex);
        }
        if (ex is AmazonServiceException or AmazonClientException or IOException or HttpRequestException or TimeoutException or System.Net.Sockets.SocketException)
            return new FileStoreException(FileStoreErrorKind.Unavailable, "S3 file store is unavailable (request failed).", ex);
        return ex;
    }

    private sealed class S3ReadStream(Stream inner, byte[] prefix, bool eof, Func<Exception, Exception> translate) : Stream
    {
        private const int PrefixBytes = 64 * 1024;
        private int _prefixRead;

        public static async Task<Stream> OpenAsync(Stream inner, CancellationToken ct, Func<Exception, Exception> translate)
        {
            var buffer = new byte[PrefixBytes];
            var total = 0;
            try
            {
                while (total < buffer.Length)
                {
                    var read = await inner.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
                    if (read == 0) break;
                    total += read;
                }
            }
            catch (Exception ex)
            {
                await inner.DisposeAsync().ConfigureAwait(false);
                var translated = translate(ex);
                if (ReferenceEquals(translated, ex)) throw;
                throw translated;
            }
            var prefix = total == buffer.Length ? buffer : buffer.AsSpan(0, total).ToArray();
            return new S3ReadStream(inner, prefix, total < buffer.Length, translate);
        }

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => _prefixRead < prefix.Length ? _prefixRead : inner.Position; set => Seek(value, SeekOrigin.Begin); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            if (ReadPrefix(buffer, out var read)) return read;
            if (eof) return 0;
            try { return inner.Read(buffer); }
            catch (Exception ex)
            {
                var translated = translate(ex);
                if (ReferenceEquals(translated, ex)) throw;
                throw translated;
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty) return 0;
            if (ReadPrefix(buffer.Span, out var read)) return read;
            if (eof) return 0;
            try { return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex)
            {
                var translated = translate(ex);
                if (ReferenceEquals(translated, ex)) throw;
                throw translated;
            }
        }

        private bool ReadPrefix(Span<byte> buffer, out int read)
        {
            read = 0;
            if (_prefixRead == prefix.Length) return false;
            read = Math.Min(buffer.Length, prefix.Length - _prefixRead);
            prefix.AsSpan(_prefixRead, read).CopyTo(buffer);
            _prefixRead += read;
            return true;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (!CanSeek) throw new NotSupportedException();
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => Position + offset,
                SeekOrigin.End => Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (target < 0) throw new IOException("Cannot seek before the start of the stream.");
            if (target < prefix.Length)
            {
                inner.Position = prefix.Length;
                _prefixRead = (int)target;
            }
            else
            {
                _prefixRead = prefix.Length;
                inner.Position = target;
            }
            return target;
        }

        public override void Flush() => inner.Flush();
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

    public void Dispose()
    {
        if (_ownsClient)
            _client.Dispose();
    }
}
