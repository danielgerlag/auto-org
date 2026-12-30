using System.Collections.Concurrent;
using System.Net;
using System.Text;
using AutoOrg.Core;
using AutoOrg.Persistence.Gcs;
using AutoOrg.Runtime;
using Google;
using Google.Cloud.Storage.V1;
using GcsObject = Google.Apis.Storage.v1.Data.Object;

namespace AutoOrg.Tests;

public class GcsFileStoreTests
{
    [Fact]
    public async Task PutStatOpenReadAndDelete_RoundTripsBytesAndMetadata()
    {
        var gcs = new FakeStorageClient();
        using var store = new GcsFileStore(gcs, "my-gcs-bucket", prefix: "/archives/");

        Assert.Equal("gcs (my-gcs-bucket/archives)", store.BackendDescription);

        var payload = Encoding.UTF8.GetBytes("hello workspace archive");
        var desc = await store.PutBytesAsync("orgA:BuilderAgent", payload, "application/gzip", "workspace.tar.gz");

        Assert.StartsWith("file_", desc.Id, StringComparison.Ordinal);
        Assert.Equal("application/gzip", desc.MediaType);
        Assert.Equal(payload.LongLength, desc.SizeBytes);
        Assert.Equal("workspace.tar.gz", desc.Filename);
        Assert.Equal(OrgFile.ComputeSha256Hex(payload), desc.Sha256);

        var (dataKey, metaKey) = store.ObjectKeys("orgA:BuilderAgent", desc.Id);
        Assert.StartsWith("archives/", dataKey, StringComparison.Ordinal);
        Assert.True(gcs.Objects.ContainsKey(("my-gcs-bucket", dataKey)));
        Assert.True(gcs.Objects.ContainsKey(("my-gcs-bucket", metaKey)));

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
    public void RegisterAndFactory_CreatesGcsStoreFromTomlBindings_AndRequiresBucket()
    {
        GcsPersistence.Register();

        var bindings = OrgBindingsLoader.Parse("""
            [files]
            backend = "gcs"
            bucket = "aorg-prod-files"
            prefix = "sandboxes"
            endpoint = "http://localhost:4443/storage/v1/"
            unauthenticated = "true"
            max_bytes = 1048576
            """);

        using var store = Assert.IsType<GcsFileStore>(FileStoreFactory.Create(bindings.Files));
        Assert.Equal("gcs (aorg-prod-files/sandboxes)", store.BackendDescription);
        Assert.Equal(1048576, store.MaxBytes);

        var missingBucket = OrgBindingsLoader.Parse("""
            [files]
            backend = "gcs"
            prefix = "sandboxes"
            """);
        var ex = Assert.Throws<InvalidOperationException>(() => FileStoreFactory.Create(missingBucket.Files));
        Assert.Contains("bucket", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildClientBuilder_AppliesEndpointAndUnauthenticatedAccess()
    {
        var builder = GcsFileStore.BuildClientBuilder(
            endpointUrl: "http://localhost:4443/storage/v1/",
            credentialsPath: null,
            unauthenticated: true);
        Assert.Equal("http://localhost:4443/storage/v1/", builder.BaseUri);
        Assert.True(builder.UnauthenticatedAccess);
    }

    [Fact]
    public async Task ReadAndOpenRead_RejectOversizedBlobEvenWhenMetadataUnderreportsSize()
    {
        var gcs = new FakeStorageClient();
        using var store = new GcsFileStore(gcs, "my-gcs-bucket", maxBytes: 8);
        var (dataKey, metaKey) = store.ObjectKeys("org:agent", "file_big");
        gcs.Objects[("my-gcs-bucket", dataKey)] = (new byte[64], "application/octet-stream");
        gcs.Objects[("my-gcs-bucket", metaKey)] = (
            Encoding.UTF8.GetBytes("""{"descriptor":{"id":"file_big","sha256":"abc","media_type":"application/octet-stream","size_bytes":4,"filename":"big.bin"},"stored_at":1700000000}"""),
            "application/json");

        var readEx = await Assert.ThrowsAsync<FileStoreException>(() => store.ReadBytesAsync("org:agent", "file_big"));
        Assert.Equal(FileStoreErrorKind.TooLarge, readEx.Kind);

        var openEx = await Assert.ThrowsAsync<FileStoreException>(() => store.OpenReadAsync("org:agent", "file_big"));
        Assert.Equal(FileStoreErrorKind.TooLarge, openEx.Kind);
    }

    private sealed class FakeStorageClient : StorageClient
    {
        public ConcurrentDictionary<(string Bucket, string Key), (byte[] Bytes, string ContentType)> Objects { get; } = new();

        public override Task<GcsObject> UploadObjectAsync(
            string bucket,
            string objectName,
            string? contentType,
            Stream source,
            UploadObjectOptions? options = null,
            CancellationToken cancellationToken = default,
            IProgress<Google.Apis.Upload.IUploadProgress>? progress = null)
        {
            using var ms = new MemoryStream();
            source.CopyTo(ms);
            Objects[(bucket, objectName)] = (ms.ToArray(), contentType ?? "application/octet-stream");
            return Task.FromResult(new GcsObject { Bucket = bucket, Name = objectName, ContentType = contentType });
        }

        public override Task<GcsObject> DownloadObjectAsync(
            string bucket,
            string objectName,
            Stream destination,
            DownloadObjectOptions? options = null,
            CancellationToken cancellationToken = default,
            IProgress<Google.Apis.Download.IDownloadProgress>? progress = null)
        {
            if (!Objects.TryGetValue((bucket, objectName), out var entry))
                return Task.FromException<GcsObject>(NotFound(objectName));
            destination.Write(entry.Bytes, 0, entry.Bytes.Length);
            return Task.FromResult(new GcsObject { Bucket = bucket, Name = objectName, ContentType = entry.ContentType });
        }

        public override Task<GcsObject> GetObjectAsync(
            string bucket,
            string objectName,
            GetObjectOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (!Objects.TryGetValue((bucket, objectName), out var entry))
                return Task.FromException<GcsObject>(NotFound(objectName));
            return Task.FromResult(new GcsObject
            {
                Bucket = bucket,
                Name = objectName,
                ContentType = entry.ContentType,
                Size = (ulong)entry.Bytes.LongLength
            });
        }

        public override Task DeleteObjectAsync(
            string bucket,
            string objectName,
            DeleteObjectOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (!Objects.TryRemove((bucket, objectName), out _))
                return Task.FromException(NotFound(objectName));
            return Task.CompletedTask;
        }

        private static GoogleApiException NotFound(string key) =>
            new("storage", $"No such object: {key}") { HttpStatusCode = HttpStatusCode.NotFound };
    }
}
