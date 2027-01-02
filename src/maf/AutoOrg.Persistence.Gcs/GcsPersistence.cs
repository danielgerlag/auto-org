using System.Net;
using AutoOrg.Runtime;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.Storage.V1;

namespace AutoOrg.Persistence.Gcs;

public static class GcsPersistence
{
    public static void Register() => Register(RuntimeProviders.Global);

    public static void Register(RuntimeProviders providers)
    {
        providers.RegisterFile("gcs", (binding, _) =>
        {
            var opts = binding.Options;
            var bucket = FileStoreFactory.RequireOption(binding, "bucket");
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
}

/// <summary>
/// Google Cloud Storage implementation of <see cref="IFileStore"/> for `.aorg` <c>File</c> fields and
/// cross-node sandbox workspace archives.
/// </summary>
public sealed class GcsFileStore : ObjectFileStore, IDisposable
{
    private readonly StorageClient _client;
    private readonly bool _ownsClient;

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
        : base("gcs", bucketName, prefix, maxBytes, maxModelBytes, ttl, allowedMediaTypes)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
        _ownsClient = ownsClient;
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

    protected override async Task PutObjectAsync(string key, byte[] content, string contentType, CancellationToken ct)
    {
        using var stream = new MemoryStream(content, writable: false);
        await _client.UploadObjectAsync(Bucket, key, contentType, stream, cancellationToken: ct).ConfigureAwait(false);
    }

    /// <summary>The Google client writes a download into a stream rather than returning one, so the object is buffered here.</summary>
    protected override async Task<Stream> OpenObjectAsync(string key, long maxBytes, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        using var bounded = new BoundedWriteStream(buffer, maxBytes);
        await _client.DownloadObjectAsync(Bucket, key, bounded, cancellationToken: ct).ConfigureAwait(false);
        buffer.Position = 0;
        return buffer;
    }

    protected override async Task<bool> ObjectExistsAsync(string key, CancellationToken ct)
    {
        await _client.GetObjectAsync(Bucket, key, cancellationToken: ct).ConfigureAwait(false);
        return true;
    }

    protected override Task DeleteObjectAsync(string key, CancellationToken ct)
        => _client.DeleteObjectAsync(Bucket, key, cancellationToken: ct);

    protected override bool IsNotFound(Exception exception)
        => exception is GoogleApiException { HttpStatusCode: HttpStatusCode.NotFound };

    public void Dispose()
    {
        if (_ownsClient)
            _client.Dispose();
    }

    private sealed class BoundedWriteStream(Stream inner, long maxBytes) : Stream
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
                throw ReadLimitExceeded(maxBytes);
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
