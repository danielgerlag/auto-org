using System.Collections.Concurrent;
using System.Text;
using AutoOrg.Persistence.AzureStorage;
using AutoOrg.Runtime;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace AutoOrg.Tests;

public class AzureBlobFileStoreTests
{
    [Fact]
    public async Task PutStatReadAndDelete_RoundTripsBytesAndContentType()
    {
        var blobs = new FakeBlobService();
        var store = new AzureBlobFileStore(blobs, "my-files");
        Assert.Equal("azure_blob (my-files)", store.BackendDescription);

        var payload = Encoding.UTF8.GetBytes("hello workspace archive");
        var desc = await store.PutBytesAsync("orgA:BuilderAgent", payload, "application/gzip", "workspace.tar.gz");

        var (dataKey, metaKey) = store.ObjectKeys("orgA:BuilderAgent", desc.Id);
        Assert.Equal("application/gzip", blobs.Objects[dataKey].ContentType);
        Assert.Equal("application/json", blobs.Objects[metaKey].ContentType);

        Assert.Equal(desc, await store.StatAsync("orgA:BuilderAgent", desc.Id));
        Assert.Null(await store.StatAsync("orgB:BuilderAgent", desc.Id));
        Assert.Equal(payload, (await store.ReadBytesAsync("orgA:BuilderAgent", desc.Id))!.Value.Bytes);

        Assert.True(await store.DeleteAsync("orgA:BuilderAgent", desc.Id));
        Assert.False(await store.DeleteAsync("orgA:BuilderAgent", desc.Id));
        Assert.Empty(blobs.Objects);
    }

    private sealed class FakeBlobService : BlobServiceClient
    {
        public ConcurrentDictionary<string, (byte[] Bytes, string? ContentType)> Objects { get; } = new();
        public override BlobContainerClient GetBlobContainerClient(string blobContainerName) => new FakeContainer(this, blobContainerName);
    }

    private sealed class FakeContainer(FakeBlobService service, string name) : BlobContainerClient
    {
        public override string Name => name;
        public override BlobClient GetBlobClient(string blobName) => new FakeBlob(service, blobName);

        public override Response<BlobContainerInfo> CreateIfNotExists(
            PublicAccessType publicAccessType = PublicAccessType.None,
            IDictionary<string, string>? metadata = null,
            BlobContainerEncryptionScopeOptions? encryptionScopeOptions = null,
            CancellationToken cancellationToken = default) => null!;
    }

    private sealed class FakeBlob(FakeBlobService service, string key) : BlobClient
    {
        public override Task<Response<BlobContentInfo>> UploadAsync(BinaryData content, BlobUploadOptions options, CancellationToken cancellationToken = default)
        {
            service.Objects[key] = (content.ToArray(), options.HttpHeaders?.ContentType);
            return Task.FromResult<Response<BlobContentInfo>>(null!);
        }

        public override Task<Stream> OpenReadAsync(
            long position = 0,
            int? bufferSize = null,
            BlobRequestConditions? conditions = null,
            CancellationToken cancellationToken = default)
            => service.Objects.TryGetValue(key, out var entry)
                ? Task.FromResult<Stream>(new MemoryStream(entry.Bytes, writable: false))
                : Task.FromException<Stream>(new RequestFailedException(404, "The specified blob does not exist."));

        public override Task<Response<bool>> ExistsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Response.FromValue(service.Objects.ContainsKey(key), null!));

        public override Task<Response<bool>> DeleteIfExistsAsync(
            DeleteSnapshotsOption snapshotsOption = DeleteSnapshotsOption.None,
            BlobRequestConditions? conditions = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Response.FromValue(service.Objects.TryRemove(key, out _), null!));
    }
}
