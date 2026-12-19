using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using AutoOrg.Core;
using AutoOrg.Persistence.S3;
using AutoOrg.Runtime;

namespace AutoOrg.Tests;

public class S3FileStoreTests
{
    [Fact]
    public async Task PutStatOpenReadAndDelete_RoundTripsBytesAndMetadata()
    {
        var s3 = FakeS3Client.Create();
        using var store = new S3FileStore(s3.Proxy, "my-files-bucket", prefix: "/archives/");

        Assert.Equal("s3 (my-files-bucket/archives)", store.BackendDescription);

        var payload = Encoding.UTF8.GetBytes("hello workspace archive");
        var desc = await store.PutBytesAsync("orgA:BuilderAgent", payload, "application/gzip", "workspace.tar.gz");

        Assert.StartsWith("file_", desc.Id, StringComparison.Ordinal);
        Assert.Equal("application/gzip", desc.MediaType);
        Assert.Equal(payload.LongLength, desc.SizeBytes);
        Assert.Equal("workspace.tar.gz", desc.Filename);
        Assert.Equal(OrgFile.ComputeSha256Hex(payload), desc.Sha256);

        var (dataKey, metaKey) = store.ObjectKeys("orgA:BuilderAgent", desc.Id);
        Assert.StartsWith("archives/", dataKey, StringComparison.Ordinal);
        Assert.True(s3.Objects.ContainsKey(("my-files-bucket", dataKey)));
        Assert.True(s3.Objects.ContainsKey(("my-files-bucket", metaKey)));

        var stat = await store.StatAsync("orgA:BuilderAgent", desc.Id);
        Assert.NotNull(stat);
        Assert.Equal(desc.Sha256, stat!.Sha256);

        // Scope isolation: another scope cannot read the file
        Assert.Null(await store.StatAsync("orgB:BuilderAgent", desc.Id));
        Assert.Null(await store.ReadBytesAsync("orgB:BuilderAgent", desc.Id));

        var read = await store.ReadBytesAsync("orgA:BuilderAgent", desc.Id);
        Assert.NotNull(read);
        Assert.Equal(payload, read!.Value.Bytes);

        // OpenReadAsync also streams full bytes cleanly
        var opened = await store.OpenReadAsync("orgA:BuilderAgent", desc.Id);
        Assert.NotNull(opened);
        await using (opened!.Value.Content)
        {
            using var ms = new MemoryStream();
            await opened.Value.Content.CopyToAsync(ms);
            Assert.Equal(payload, ms.ToArray());
        }

        Assert.True(await store.DeleteAsync("orgA:BuilderAgent", desc.Id));
        Assert.False(await store.DeleteAsync("orgA:BuilderAgent", desc.Id));
        Assert.Null(await store.StatAsync("orgA:BuilderAgent", desc.Id));
    }

    [Fact]
    public async Task EnforcesMaxBytesAllowedMediaTypesAndTtlExpiry()
    {
        var s3 = FakeS3Client.Create();
        using var store = new S3FileStore(
            s3.Proxy,
            "my-files-bucket",
            maxBytes: 16,
            ttl: TimeSpan.FromMilliseconds(150),
            allowedMediaTypes: ["application/gzip", "text/*"]);

        var tooLarge = await Assert.ThrowsAsync<FileStoreException>(
            () => store.PutBytesAsync("scope", new byte[17], "application/gzip"));
        Assert.Equal(FileStoreErrorKind.TooLarge, tooLarge.Kind);

        var badType = await Assert.ThrowsAsync<FileStoreException>(
            () => store.PutBytesAsync("scope", new byte[4], "image/png"));
        Assert.Equal(FileStoreErrorKind.UnsupportedMediaType, badType.Kind);

        var desc = await store.PutBytesAsync("scope", Encoding.UTF8.GetBytes("short"), "text/plain");
        var readTooLarge = await Assert.ThrowsAsync<FileStoreException>(
            () => store.ReadBytesAsync("scope", desc.Id, maxReadBytes: 2));
        Assert.Equal(FileStoreErrorKind.TooLarge, readTooLarge.Kind);

        await Task.Delay(220);
        Assert.Null(await store.StatAsync("scope", desc.Id));
        Assert.Empty(s3.Objects);
    }

    [Fact]
    public void RegisterAndFactory_CreatesS3StoreFromTomlBindings_AndRequiresBucket()
    {
        S3Persistence.Register();

        var bindings = OrgBindingsLoader.Parse("""
            [files]
            backend = "s3"
            bucket = "aorg-prod-files"
            prefix = "sandboxes"
            region = "us-west-2"
            max_bytes = 1048576
            """);

        using var store = Assert.IsType<S3FileStore>(FileStoreFactory.Create(bindings.Files));
        Assert.Equal("s3 (aorg-prod-files/sandboxes)", store.BackendDescription);
        Assert.Equal(1048576, store.MaxBytes);

        var missingBucket = OrgBindingsLoader.Parse("""
            [files]
            backend = "s3"
            region = "us-west-2"
            """);
        var ex = Assert.Throws<InvalidOperationException>(() => FileStoreFactory.Create(missingBucket.Files));
        Assert.Contains("bucket", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadsPythonFormattedMetadata_IgnoresCorruptJson_AndSetsAuthenticationRegionForServiceUrl()
    {
        var cfg = S3FileStore.BuildClientConfig(region: "eu-central-1", serviceUrl: "http://localhost:9000", forcePathStyle: null);
        Assert.Equal("http://localhost:9000/", cfg.ServiceURL);
        Assert.True(cfg.ForcePathStyle);
        Assert.Equal("eu-central-1", cfg.AuthenticationRegion);

        var s3 = FakeS3Client.Create();
        using var store = new S3FileStore(s3.Proxy, "my-files-bucket", ttl: TimeSpan.FromHours(1));
        var payload = Encoding.UTF8.GetBytes("from python");
        var (dataKey, metaKey) = store.ObjectKeys("org:agent", "file_py123");
        s3.Objects[("my-files-bucket", dataKey)] = (payload, "application/gzip");
        var pythonMeta = $$"""
            {"descriptor":{"id":"file_py123","sha256":"{{OrgFile.ComputeSha256Hex(payload)}}","media_type":"application/gzip","size_bytes":{{payload.Length}},"filename":"ws.tar.gz"},"stored_at":{{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}}}
            """;
        s3.Objects[("my-files-bucket", metaKey)] = (Encoding.UTF8.GetBytes(pythonMeta), "application/json");

        var read = await store.ReadBytesAsync("org:agent", "file_py123");
        Assert.NotNull(read);
        Assert.Equal("file_py123", read!.Value.Descriptor.Id);
        Assert.Equal(payload, read.Value.Bytes);

        // Corrupt JSON returns null rather than throwing
        s3.Objects[("my-files-bucket", metaKey)] = (Encoding.UTF8.GetBytes("{not-json"), "application/json");
        Assert.Null(await store.StatAsync("org:agent", "file_py123"));
    }

    public class FakeS3Client : DispatchProxy
    {
        public ConcurrentDictionary<(string Bucket, string Key), (byte[] Bytes, string ContentType)> Objects { get; } = new();
        public IAmazonS3 Proxy => (IAmazonS3)(object)this;

        public static FakeS3Client Create() => (FakeS3Client)(object)DispatchProxy.Create<IAmazonS3, FakeS3Client>();

        public FakeS3Client() { }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod?.Name switch
            {
                nameof(IAmazonS3.PutObjectAsync) => HandlePut((PutObjectRequest)args![0]!),
                nameof(IAmazonS3.GetObjectAsync) => HandleGet((GetObjectRequest)args![0]!),
                nameof(IAmazonS3.GetObjectMetadataAsync) => HandleHead((GetObjectMetadataRequest)args![0]!),
                nameof(IAmazonS3.DeleteObjectAsync) => HandleDelete((DeleteObjectRequest)args![0]!),
                nameof(IDisposable.Dispose) => null,
                _ => throw new NotSupportedException($"Unexpected IAmazonS3 call: {targetMethod?.Name}")
            };
        }

        private Task<PutObjectResponse> HandlePut(PutObjectRequest req)
        {
            byte[] bytes;
            if (req.InputStream is not null)
            {
                using var ms = new MemoryStream();
                req.InputStream.CopyTo(ms);
                bytes = ms.ToArray();
            }
            else
            {
                bytes = Encoding.UTF8.GetBytes(req.ContentBody ?? string.Empty);
            }
            Objects[(req.BucketName, req.Key)] = (bytes, req.ContentType ?? "application/octet-stream");
            return Task.FromResult(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK });
        }

        private Task<GetObjectResponse> HandleGet(GetObjectRequest req)
        {
            if (!Objects.TryGetValue((req.BucketName, req.Key), out var entry))
                return Task.FromException<GetObjectResponse>(NotFound(req.Key));
            return Task.FromResult(new GetObjectResponse
            {
                BucketName = req.BucketName,
                Key = req.Key,
                HttpStatusCode = HttpStatusCode.OK,
                ResponseStream = new MemoryStream(entry.Bytes, writable: false)
            });
        }

        private Task<GetObjectMetadataResponse> HandleHead(GetObjectMetadataRequest req)
        {
            if (!Objects.TryGetValue((req.BucketName, req.Key), out var entry))
                return Task.FromException<GetObjectMetadataResponse>(NotFound(req.Key));
            return Task.FromResult(new GetObjectMetadataResponse
            {
                HttpStatusCode = HttpStatusCode.OK,
                ContentLength = entry.Bytes.LongLength
            });
        }

        private Task<DeleteObjectResponse> HandleDelete(DeleteObjectRequest req)
        {
            Objects.TryRemove((req.BucketName, req.Key), out _);
            return Task.FromResult(new DeleteObjectResponse { HttpStatusCode = HttpStatusCode.NoContent });
        }

        private static AmazonS3Exception NotFound(string key) =>
            new($"The specified key '{key}' does not exist.")
            {
                StatusCode = HttpStatusCode.NotFound,
                ErrorCode = "NoSuchKey"
            };
    }
}
