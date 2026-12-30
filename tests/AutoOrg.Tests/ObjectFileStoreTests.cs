using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Tests;

public class ObjectFileStoreTests
{
    [Fact]
    public async Task EnforcesMaxBytesAllowedMediaTypesAndTtlExpiry()
    {
        var store = new InMemoryObjects(maxBytes: 16, ttl: TimeSpan.FromHours(1), allowedMediaTypes: ["application/gzip", "text/*"]);

        var tooLarge = await Assert.ThrowsAsync<FileStoreException>(() => store.PutBytesAsync("scope", new byte[17], "application/gzip"));
        Assert.Equal(FileStoreErrorKind.TooLarge, tooLarge.Kind);
        var badType = await Assert.ThrowsAsync<FileStoreException>(() => store.PutBytesAsync("scope", new byte[4], "image/png"));
        Assert.Equal(FileStoreErrorKind.UnsupportedMediaType, badType.Kind);

        var desc = await store.PutBytesAsync("scope", "short"u8.ToArray(), "text/plain");
        Assert.Equal(desc, await store.StatAsync("scope", desc.Id));

        store.PutMetadata("scope", desc.Id, sizeBytes: 5, storedAt: DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds());
        Assert.Null(await store.StatAsync("scope", desc.Id));
        Assert.Empty(store.Objects);
    }

    [Fact]
    public async Task WritesTheMetadataFormatPythonReads()
    {
        var store = new InMemoryObjects();
        var desc = await store.PutBytesAsync("scope", "hello"u8.ToArray(), "text/plain", "a.txt");

        using var doc = JsonDocument.Parse(store.Objects[store.ObjectKeys("scope", desc.Id).MetaKey]);
        Assert.Equal(["descriptor", "stored_at"], doc.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(["id", "sha256", "media_type", "size_bytes", "filename"],
            doc.RootElement.GetProperty("descriptor").EnumerateObject().Select(p => p.Name));
        Assert.InRange(doc.RootElement.GetProperty("stored_at").GetDouble(),
            DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds(), DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds());
    }

    [Theory]
    [InlineData("{not-json")]
    [InlineData("[]")]
    [InlineData("""{"descriptor":{"id":"file_x","sha256":"abc","media_type":"text/plain","size_bytes":1}}""")]
    [InlineData("""{"descriptor":{"id":"file_x","sha256":"abc","media_type":"text/plain","size_bytes":-1},"stored_at":1700000000}""")]
    [InlineData("""{"descriptor":{"id":"file_y","id":"file_x","sha256":"abc","media_type":"text/plain","size_bytes":1},"stored_at":1700000000}""")]
    [InlineData("""{"descriptor":{"id":"file_x","sha256":"abc","media_type":"text/plain","size_bytes":1,"filename":"\ud800"},"stored_at":1700000000}""")]
    public async Task UnreadableMetadata_ReadsAsMissingButCanStillBeDeleted(string metadata)
    {
        var store = new InMemoryObjects();
        var (dataKey, metaKey) = store.ObjectKeys("scope", "file_x");
        store.Objects[dataKey] = [1];
        store.Objects[metaKey] = Encoding.UTF8.GetBytes(metadata);

        Assert.Null(await store.StatAsync("scope", "file_x"));
        Assert.Null(await store.ReadBytesAsync("scope", "file_x"));
        Assert.True(await store.DeleteAsync("scope", "file_x"));
        Assert.Empty(store.Objects);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ObjectLargerThanItsMetadataClaims_IsNeverReadPastTheLimit(bool seekable)
    {
        var store = new InMemoryObjects(maxBytes: 8, seekable: seekable);
        store.Objects[store.ObjectKeys("scope", "file_big").DataKey] = new byte[64];
        store.PutMetadata("scope", "file_big", sizeBytes: 4);

        var read = await Assert.ThrowsAsync<FileStoreException>(() => store.ReadBytesAsync("scope", "file_big"));
        Assert.Equal(FileStoreErrorKind.TooLarge, read.Kind);
        Assert.True(store.LastOpened!.Disposed);

        var open = await Assert.ThrowsAsync<FileStoreException>(async () =>
        {
            var opened = await store.OpenReadAsync("scope", "file_big");
            await using var content = opened!.Value.Content;
            await content.CopyToAsync(Stream.Null);
        });
        Assert.Equal(FileStoreErrorKind.TooLarge, open.Kind);
        Assert.True(store.LastOpened!.Disposed);
    }

    [Fact]
    public async Task DeclaredSizeOverTheLimit_IsRejectedWithoutOpeningTheObject()
    {
        var store = new InMemoryObjects(maxBytes: 8);
        store.PutMetadata("scope", "file_big", sizeBytes: 9);

        // The data object is absent, so opening it would report a missing file instead of the size error.
        Assert.Equal(FileStoreErrorKind.TooLarge,
            (await Assert.ThrowsAsync<FileStoreException>(() => store.OpenReadAsync("scope", "file_big"))).Kind);
        Assert.Equal(FileStoreErrorKind.TooLarge,
            (await Assert.ThrowsAsync<FileStoreException>(() => store.ReadBytesAsync("scope", "file_big"))).Kind);
        Assert.Null(await store.ReadBytesAsync("scope", "file_big", maxReadBytes: 9));
    }

    [Theory]
    [InlineData(".json")]
    [InlineData(".bin")]
    public async Task ObjectDeletedAfterItWasOpened_ReadsAsMissing(string suffix)
    {
        var store = new InMemoryObjects(seekable: false);
        var desc = await store.PutBytesAsync("scope", "hello"u8.ToArray(), "text/plain");
        store.DeletedWhileReading = suffix;
        Assert.Null(await store.ReadBytesAsync("scope", desc.Id));
    }

    private sealed class InMemoryObjects(
        long maxBytes = 1024,
        TimeSpan? ttl = null,
        IReadOnlyList<string>? allowedMediaTypes = null,
        bool seekable = true)
        : ObjectFileStore("test", "bucket", null, maxBytes, maxBytes, ttl, allowedMediaTypes)
    {
        public Dictionary<string, byte[]> Objects { get; } = [];
        public TrackedStream? LastOpened { get; private set; }
        public string? DeletedWhileReading { get; set; }

        public void PutMetadata(string scope, string fileId, long sizeBytes, long storedAt = 1700000000)
            => Objects[ObjectKeys(scope, fileId).MetaKey] = Encoding.UTF8.GetBytes(
                $$"""{"descriptor":{"id":"{{fileId}}","sha256":"abc","media_type":"text/plain","size_bytes":{{sizeBytes}},"filename":""},"stored_at":{{storedAt}}}""");

        protected override Task PutObjectAsync(string key, byte[] content, string contentType, CancellationToken ct)
        {
            Objects[key] = content;
            return Task.CompletedTask;
        }

        protected override Task<Stream> OpenObjectAsync(string key, long maxBytes, CancellationToken ct)
            => Task.FromResult<Stream>(LastOpened = new TrackedStream(
                Objects[key], seekable, deleted: DeletedWhileReading is { } suffix && key.EndsWith(suffix, StringComparison.Ordinal)));

        protected override Task<bool> ObjectExistsAsync(string key, CancellationToken ct) => Task.FromResult(Objects.ContainsKey(key));

        protected override Task DeleteObjectAsync(string key, CancellationToken ct)
            => Objects.Remove(key) ? Task.CompletedTask : throw new KeyNotFoundException();

        protected override bool IsNotFound(Exception exception) => exception is KeyNotFoundException;
    }

    private sealed class TrackedStream(byte[] bytes, bool seekable, bool deleted) : MemoryStream(bytes, writable: false)
    {
        public bool Disposed { get; private set; }
        public override bool CanSeek => seekable;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => deleted ? throw new KeyNotFoundException() : base.ReadAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
