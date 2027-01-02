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
public sealed class S3FileStore : ObjectFileStore, IDisposable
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
        await _client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = Bucket,
            Key = key,
            InputStream = stream,
            ContentType = contentType,
            AutoCloseStream = false
        }, ct).ConfigureAwait(false);
    }

    protected override async Task<Stream> OpenObjectAsync(string key, long maxBytes, CancellationToken ct)
        => (await _client.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = key }, ct).ConfigureAwait(false)).ResponseStream;

    protected override async Task<bool> ObjectExistsAsync(string key, CancellationToken ct)
    {
        await _client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = Bucket, Key = key }, ct).ConfigureAwait(false);
        return true;
    }

    protected override Task DeleteObjectAsync(string key, CancellationToken ct)
        => _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = Bucket, Key = key }, ct);

    protected override bool IsNotFound(Exception exception)
        => exception is AmazonS3Exception ex
            && (ex.StatusCode == HttpStatusCode.NotFound
                || string.Equals(ex.ErrorCode, "NoSuchKey", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ex.ErrorCode, "NotFound", StringComparison.OrdinalIgnoreCase));

    public void Dispose()
    {
        if (_ownsClient)
            _client.Dispose();
    }
}
