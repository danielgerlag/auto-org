using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Amazon.S3;
using AutoOrg.Core;
using AutoOrg.Persistence.S3;
using AutoOrg.Runtime;
using AutoOrg.Server;
using Microsoft.Extensions.Logging;
using static AutoOrg.Tests.S3FileStoreTests;

namespace AutoOrg.Tests;

public sealed class FileStoreFailureTests : IDisposable
{
    private const string Spec = """
        org FileFailures version "1.0.0"
          msg Ping(id: Id)
          actor Echo[id: Id] {
            state { hits: Int = 0 }
            on p: Ping from External { hits = hits + 1 }
          }
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("aorg-file-failures-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void FileStoreException_PreservesBinaryConstructor()
    {
        var ctor = typeof(FileStoreException).GetConstructor([typeof(FileStoreErrorKind), typeof(string)]);
        Assert.NotNull(ctor);
        var inner = new InvalidOperationException("inner");
        var withInner = new FileStoreException(FileStoreErrorKind.Unavailable, "message", inner);
        Assert.Same(inner, withInner.InnerException);
        Assert.Equal(FileStoreErrorKind.Unavailable, withInner.Kind);
    }

    [Theory]
    [InlineData("NoSuchBucket", HttpStatusCode.NotFound, "bucket not found")]
    [InlineData("InvalidAccessKeyId", HttpStatusCode.Forbidden, "invalid credentials")]
    [InlineData("SignatureDoesNotMatch", HttpStatusCode.Forbidden, "invalid credentials")]
    [InlineData("AccessDenied", HttpStatusCode.Forbidden, "access denied")]
    [InlineData("SlowDown", HttpStatusCode.ServiceUnavailable, "request failed")]
    public async Task S3_ProviderFailures_AreUnavailable_NotMissingFiles_OrInternalErrors(string code, HttpStatusCode status, string reason)
    {
        var s3 = FakeS3Client.Create();
        using var store = new S3FileStore(s3.Proxy, "bucket");
        await store.CheckAvailabilityAsync();
        Assert.Equal(1, s3.HeadCalls);
        var file = await store.PutBytesAsync("scope", new byte[] { 1 }, "text/plain");
        s3.Failure = new AmazonS3Exception("provider-private-detail") { ErrorCode = code, StatusCode = status };

        var put = await Assert.ThrowsAsync<FileStoreException>(() => store.PutBytesAsync("scope", new byte[] { 1 }, "text/plain"));
        var get = await Assert.ThrowsAsync<FileStoreException>(() => store.OpenReadAsync("scope", file.Id));
        var stat = await Assert.ThrowsAsync<FileStoreException>(() => store.StatAsync("scope", file.Id));
        var delete = await Assert.ThrowsAsync<FileStoreException>(() => store.DeleteAsync("scope", file.Id));
        foreach (var ex in new[] { put, get, stat, delete })
        {
            Assert.Equal(FileStoreErrorKind.Unavailable, ex.Kind);
            Assert.Contains(reason, ex.Message);
            Assert.DoesNotContain("provider-private-detail", ex.Message);
            Assert.IsType<AmazonS3Exception>(ex.InnerException);
        }
        Assert.Equal(1, s3.HeadCalls);
    }

    [Fact]
    public async Task S3_Ambiguous404_ProbesBucket_AndMissingKeyStillReturnsNull()
    {
        var s3 = FakeS3Client.Create();
        using var store = new S3FileStore(s3.Proxy, "bucket");
        Assert.Null(await store.OpenReadAsync("scope", "missing"));
        Assert.Equal(0, s3.HeadCalls);

        s3.Failure = new AmazonS3Exception("generic 404") { StatusCode = HttpStatusCode.NotFound };
        s3.HeadFailure = new AmazonS3Exception("generic head 404") { StatusCode = HttpStatusCode.NotFound };
        var ex = await Assert.ThrowsAsync<FileStoreException>(() => store.OpenReadAsync("scope", "missing"));
        Assert.Equal(FileStoreErrorKind.Unavailable, ex.Kind);
        Assert.Contains("bucket not found", ex.Message);

        s3.HeadFailure = null;
        Assert.Null(await store.OpenReadAsync("scope", "missing"));
        Assert.Equal(2, s3.HeadCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("NotFound")]
    [InlineData("NoSuchKey")]
    public async Task S3_MissingKeyOnUpload_IsUnavailable_WhileReadAndDeleteKeepMissingSemantics(string? code)
    {
        var s3 = FakeS3Client.Create();
        using var store = new S3FileStore(s3.Proxy, "bucket");
        var file = await store.PutBytesAsync("scope", new byte[] { 1 }, "text/plain");
        s3.Failure = new AmazonS3Exception("private upload detail") { ErrorCode = code, StatusCode = HttpStatusCode.NotFound };

        var upload = await Assert.ThrowsAsync<FileStoreException>(() => store.PutBytesAsync("scope", new byte[] { 1 }, "text/plain"));
        Assert.Equal(FileStoreErrorKind.Unavailable, upload.Kind);
        Assert.DoesNotContain("private upload detail", upload.Message);
        Assert.IsType<AmazonS3Exception>(upload.InnerException);
        Assert.Equal(code == "NoSuchKey" ? 0 : 1, s3.HeadCalls);

        s3.Failure = null;
        Assert.Null(await store.OpenReadAsync("scope", "missing"));
        Assert.Null(await store.StatAsync("scope", "missing"));
        Assert.False(await store.DeleteAsync("scope", "missing"));
        Assert.NotNull(await store.StatAsync("scope", file.Id));
    }

    [Fact]
    public async Task Appliance_S3Generic404OnUpload_Returns503EvenWhenBucketProbeSucceeds()
    {
        var s3 = FakeS3Client.Create();
        using var store = new S3FileStore(s3.Proxy, "bucket");
        var port = FreePort();
        await using var server = await BuildAsync(port, "[files]\nbackend = \"s3\"\nbucket = \"bucket\"\n",
            providers => providers.RegisterFile("s3", (_, _) => store));
        await server.App.StartAsync();
        try
        {
            s3.Failure = new AmazonS3Exception("private upload detail") { StatusCode = HttpStatusCode.NotFound };
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            var response = await http.PostAsync("/v1/files", new ByteArrayContent([1]));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(1), response.Headers.RetryAfter?.Delta);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("store_unavailable", json.RootElement.GetProperty("code").GetString());
            Assert.DoesNotContain("private upload detail", json.RootElement.GetRawText());
            Assert.Equal(2, s3.HeadCalls);
        }
        finally { await server.App.StopAsync(); }
    }

    [Fact]
    public async Task S3_LazyReadFailures_AreTranslated_AndSeekableResponsesStillSupportRanges()
    {
        var s3 = FakeS3Client.Create();
        using var store = new S3FileStore(s3.Proxy, "bucket");
        var bytes = new byte[128 * 1024];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i % 251);
        var file = await store.PutBytesAsync("scope", bytes, "application/octet-stream");

        var seekable = await store.OpenReadAsync("scope", file.Id);
        Assert.NotNull(seekable);
        await using (var stream = seekable.Value.Content)
        {
            Assert.True(stream.CanSeek);
            Assert.Equal(bytes.Length, stream.Length);
            Assert.Equal(23, stream.Seek(23, SeekOrigin.Begin));
            Assert.Equal(bytes[23], stream.ReadByte());
            stream.Position = 70_000;
            Assert.Equal(bytes[70_000], stream.ReadByte());
            stream.Position = 0;
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            Assert.Equal(bytes, copy.ToArray());
        }

        s3.WrapResponse = (key, inner) => key.EndsWith(".bin", StringComparison.Ordinal)
            ? new FailingReadStream(inner, 70_000, new IOException("private lazy detail"))
            : inner;
        var opened = await store.OpenReadAsync("scope", file.Id);
        Assert.NotNull(opened);
        await using (var stream = opened.Value.Content)
        {
            Assert.False(stream.CanSeek);
            var buffer = new byte[16 * 1024];
            var late = await Assert.ThrowsAsync<FileStoreException>(async () =>
            {
                while (await stream.ReadAsync(buffer) > 0) { }
            });
            Assert.Equal(FileStoreErrorKind.Unavailable, late.Kind);
            Assert.DoesNotContain("private lazy detail", late.Message);
            Assert.IsType<IOException>(late.InnerException);
        }

        s3.WrapResponse = (key, inner) => key.EndsWith(".bin", StringComparison.Ordinal)
            ? new FailingReadStream(inner, 8, new AmazonS3Exception("private early detail") { ErrorCode = "NoSuchBucket", StatusCode = HttpStatusCode.NotFound })
            : inner;
        var early = await Assert.ThrowsAsync<FileStoreException>(() => store.OpenReadAsync("scope", file.Id));
        Assert.Equal(FileStoreErrorKind.Unavailable, early.Kind);
        Assert.Contains("bucket not found", early.Message);
        Assert.DoesNotContain("private early detail", early.Message);

        s3.WrapResponse = (key, inner) => key.EndsWith(".json", StringComparison.Ordinal)
            ? new FailingReadStream(inner, 8, new AmazonS3Exception("private metadata detail") { ErrorCode = "AccessDenied", StatusCode = HttpStatusCode.Forbidden })
            : inner;
        var metadata = await Assert.ThrowsAsync<FileStoreException>(() => store.StatAsync("scope", file.Id));
        Assert.Equal(FileStoreErrorKind.Unavailable, metadata.Kind);
        Assert.Contains("access denied", metadata.Message);
    }

    [Fact]
    public async Task Appliance_S3LazyReadFailure_Returns503BeforeStartingResponse()
    {
        var s3 = FakeS3Client.Create();
        using var store = new S3FileStore(s3.Proxy, "bucket");
        var port = FreePort();
        await using var server = await BuildAsync(port, "[files]\nbackend = \"s3\"\nbucket = \"bucket\"\n",
            providers => providers.RegisterFile("s3", (_, _) => store));
        var file = await store.PutBytesAsync("FileFailures", new byte[128], "text/plain");
        s3.WrapResponse = (key, inner) => key.EndsWith(".bin", StringComparison.Ordinal)
            ? new FailingReadStream(inner, 8, new AmazonS3Exception("private early detail") { ErrorCode = "AccessDenied", StatusCode = HttpStatusCode.Forbidden })
            : inner;
        await server.App.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            var response = await http.GetAsync($"/v1/files/{file.Id}");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(1), response.Headers.RetryAfter?.Delta);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("store_unavailable", json.RootElement.GetProperty("code").GetString());
            Assert.Contains("access denied", json.RootElement.GetProperty("error").GetString());
            Assert.DoesNotContain("private early detail", json.RootElement.GetRawText());
        }
        finally { await server.App.StopAsync(); }
    }

    [Theory]
    [InlineData("NoSuchBucket", HttpStatusCode.NotFound, "bucket not found")]
    [InlineData("InvalidAccessKeyId", HttpStatusCode.Forbidden, "invalid credentials")]
    [InlineData("AccessDenied", HttpStatusCode.Forbidden, "access denied")]
    public async Task Appliance_S3Failures_AreStructured503_AndStartupWarns(string code, HttpStatusCode status, string reason)
    {
        var s3 = FakeS3Client.Create();
        using var store = new S3FileStore(s3.Proxy, "bucket");
        var logs = new CaptureLogger();
        s3.HeadFailure = new AmazonS3Exception("private startup detail") { ErrorCode = code, StatusCode = status };
        var port = FreePort();
        await using var server = await BuildAsync(port, "[files]\nbackend = \"s3\"\nbucket = \"bucket\"\n",
            providers => providers.RegisterFile("s3", (_, _) => store));
        await FileStoreStartup.CheckAsync(store, logs, CancellationToken.None);
        Assert.Contains(logs.Messages, m => m.Contains("s3 (bucket)") && m.Contains(reason) && !m.Contains("private startup detail"));
        Assert.Equal(2, s3.HeadCalls);

        var file = await store.PutBytesAsync("FileFailures", new byte[] { 1 }, "text/plain");
        s3.Failure = new AmazonS3Exception("private operation detail") { ErrorCode = code, StatusCode = status };
        await server.App.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            var post = await http.PostAsync("/v1/files", new ByteArrayContent([1]));
            var get = await http.GetAsync($"/v1/files/{file.Id}");
            foreach (var response in new[] { post, get })
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.Equal(TimeSpan.FromSeconds(1), response.Headers.RetryAfter?.Delta);
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal("store_unavailable", json.RootElement.GetProperty("code").GetString());
                Assert.Contains(reason, json.RootElement.GetProperty("error").GetString());
                Assert.DoesNotContain("private operation detail", json.RootElement.GetRawText());
            }
        }
        finally { await server.App.StopAsync(); }
    }

    [Fact]
    public async Task Appliance_AboveKestrelDefault_Is413_AndConfiguredLargerUploadsWork()
    {
        var port = FreePort();
        await using var server = await BuildAsync(port, "[files]\nbackend = \"in_memory\"\nmax_bytes = 26214400\n");
        await server.App.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            var response = await http.PostAsync("/v1/files", Body(30_000_001, chunked: true));
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("file_too_large", json.RootElement.GetProperty("code").GetString());

            var knownLength = await http.PostAsync("/v1/files", Body(30_000_001, chunked: false));
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, knownLength.StatusCode);
            using var knownJson = JsonDocument.Parse(await knownLength.Content.ReadAsStringAsync());
            Assert.Equal("file_too_large", knownJson.RootElement.GetProperty("code").GetString());
            Assert.Equal("File exceeds max_bytes limit of 26214400 bytes.", knownJson.RootElement.GetProperty("error").GetString());

            var knownMultipart = await http.PostAsync("/v1/files", MultipartBody(30_000_001));
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, knownMultipart.StatusCode);
            using var multipartJson = JsonDocument.Parse(await knownMultipart.Content.ReadAsStringAsync());
            Assert.Equal("file_too_large", multipartJson.RootElement.GetProperty("code").GetString());
        }
        finally { await server.App.StopAsync(); }

        var largePort = FreePort();
        await using var large = await BuildAsync(largePort, "[files]\nbackend = \"in_memory\"\nmax_bytes = 33554432\n");
        await large.App.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{largePort}") };
            var response = await http.PostAsync("/v1/files", Body(30_000_001, chunked: false));
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(30_000_001, json.RootElement.GetProperty("size_bytes").GetInt64());
            var id = json.RootElement.GetProperty("id").GetString();
            var download = await http.GetAsync($"/v1/files/{id}");
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal(30_000_001, download.Content.Headers.ContentLength);

            var multipart = await http.PostAsync("/v1/files", MultipartBody(30_000_001));
            Assert.Equal(HttpStatusCode.Created, multipart.StatusCode);
            using var multipartJson = JsonDocument.Parse(await multipart.Content.ReadAsStringAsync());
            Assert.Equal(30_000_001, multipartJson.RootElement.GetProperty("size_bytes").GetInt64());
            var oversized = await http.PostAsync("/v1/files", Body(34_000_000, chunked: true));
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
            using var error = JsonDocument.Parse(await oversized.Content.ReadAsStringAsync());
            Assert.Equal("file_too_large", error.RootElement.GetProperty("code").GetString());
        }
        finally { await large.App.StopAsync(); }
    }

    [Fact]
    public async Task ServerCli_StartupAndOptionErrors_AreConciseAndExitOne()
    {
        var spec = Path.Combine(_dir, "org.aorg");
        await File.WriteAllTextAsync(spec, Spec);
        var bindings = Path.Combine(_dir, "missing-plugin.toml");
        await File.WriteAllTextAsync(bindings, "[files]\nbackend = \"s3\"\nbucket = \"bucket\"\n");
        var emptyBucket = Path.Combine(_dir, "empty-bucket.toml");
        await File.WriteAllTextAsync(emptyBucket, "[files]\nbackend = \"s3\"\nbucket = \"\"\n");
        var port = FreePort();

        var unknown = await RunCli("--frobnicate");
        Assert.Equal(1, unknown.Exit);
        Assert.Contains("error: Unknown option '--frobnicate'.", unknown.Error);
        Assert.DoesNotContain("Unhandled exception", unknown.Error);
        var badPort = await RunCli("--spec", spec, "--port", "99999");
        Assert.Equal(1, badPort.Exit);
        Assert.Contains("error: Invalid port '99999' for --port.", badPort.Error);
        Assert.DoesNotContain("Parameter", badPort.Error);
        var missing = await RunCli("--spec", spec, "--bindings", bindings, "--port", port.ToString());
        Assert.Equal(1, missing.Exit);
        Assert.Contains("error: File store plugin 's3' is not installed.", missing.Error);
        Assert.DoesNotContain("Unhandled exception", missing.Error);

        var options = new AutoOrgServerOptions
        {
            SpecPath = spec, BindingsPath = emptyBucket, Port = FreePort(),
            ConfigurePlugins = S3Persistence.Register
        };
        var bucket = await Assert.ThrowsAsync<InvalidOperationException>(() => ApplianceHostBuilder.BuildAsync(options));
        Assert.Equal("Missing required 'bucket' option for files.s3 backend.", bucket.Message);
    }

    [Fact]
    public async Task Appliance_CanceledS3StartupProbe_DisposesTrackedResources()
    {
        var s3 = FakeS3Client.Create();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s3.HeadProbe = async token =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new Amazon.S3.Model.HeadBucketResponse();
        };
        using var store = new S3FileStore(s3.Proxy, "bucket");
        var reminder = new TrackedReminderStore();
        var spec = Path.Combine(_dir, "org.aorg");
        var bindings = Path.Combine(_dir, "bindings.toml");
        await File.WriteAllTextAsync(spec, Spec);
        await File.WriteAllTextAsync(bindings, "[ingress]\ninbox = \"off\"\n[actors]\nbackend = \"tracked\"\n[files]\nbackend = \"s3\"\nbucket = \"bucket\"\n");
        using var cts = new CancellationTokenSource();
        var options = new AutoOrgServerOptions
        {
            SpecPath = spec, BindingsPath = bindings, Port = FreePort(), BindHost = "127.0.0.1",
            ConfigurePlugins = providers =>
            {
                providers.RegisterFile("s3", (_, _) => store);
                providers.RegisterActor("tracked", (_, _) => new InMemoryActorStateStore());
                providers.RegisterReminder("tracked", (_, _, _) => reminder);
            }
        };
        var build = ApplianceHostBuilder.BuildAsync(options, cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => build);
        Assert.True(reminder.Disposed);
    }

    private async Task<BuiltApplianceServer> BuildAsync(int port, string bindings, Action<AutoOrg.Plugin.Abstractions.ServerProviders>? configure = null)
    {
        var spec = Path.Combine(_dir, "org.aorg");
        var path = Path.Combine(_dir, $"bindings-{port}.toml");
        await File.WriteAllTextAsync(spec, Spec);
        await File.WriteAllTextAsync(path, "[ingress]\ninbox = \"off\"\n" + bindings);
        return await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            SpecPath = spec, BindingsPath = path, Port = port, BindHost = "127.0.0.1", ConfigurePlugins = configure
        });
    }

    private static HttpContent Body(int size, bool chunked)
    {
        var content = new StreamContent(new RepeatingStream(size));
        if (!chunked) content.Headers.ContentLength = size;
        return content;
    }

    private static HttpContent MultipartBody(int size) => new MultipartBodyContent(size);

    private sealed class MultipartBodyContent : HttpContent
    {
        const string boundary = "aorg-test-boundary";
        private readonly int _size;
        private static readonly byte[] Header = System.Text.Encoding.ASCII.GetBytes(
            $"--{boundary}\r\nContent-Type: application/octet-stream\r\nContent-Disposition: form-data; name=file; filename=large.bin\r\n\r\n");
        private static readonly byte[] Footer = System.Text.Encoding.ASCII.GetBytes($"\r\n--{boundary}--\r\n");

        public MultipartBodyContent(int size)
        {
            _size = size;
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("multipart/form-data") { Parameters = { new("boundary", boundary) } };
        }

        protected override bool TryComputeLength(out long length)
        {
            length = Header.Length + _size + Footer.Length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            await stream.WriteAsync(Header, ct);
            var buffer = new byte[16 * 1024];
            for (var left = _size; left > 0;)
            {
                var count = Math.Min(left, buffer.Length);
                await stream.WriteAsync(buffer.AsMemory(0, count), ct);
                left -= count;
            }
            await stream.WriteAsync(Footer, ct);
        }
    }

    private static int FreePort()
    {
        var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        return port;
    }

    private static async Task<(int Exit, string Error)> RunCli(params string[] args)
    {
        var runtime = Path.ChangeExtension(typeof(FileStoreFailureTests).Assembly.Location, ".runtimeconfig.json");
        var deps = Path.ChangeExtension(typeof(FileStoreFailureTests).Assembly.Location, ".deps.json");
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in new[] { "exec", "--runtimeconfig", runtime, "--depsfile", deps, typeof(AutoOrgServerOptions).Assembly.Location }.Concat(args))
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var stderr = process.StandardError.ReadToEndAsync();
        await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stderr);
    }

    private sealed class RepeatingStream(int size) : Stream
    {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => size;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = Math.Min(count, size - _position);
            Array.Clear(buffer, offset, read);
            _position += read;
            return read;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = Math.Min(buffer.Length, size - _position);
            buffer.Span[..read].Clear();
            _position += read;
            return ValueTask.FromResult(read);
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FailingReadStream(Stream inner, int failAfter, Exception failure) : Stream
    {
        private int _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (_read >= failAfter) throw failure;
            var count = inner.Read(buffer[..Math.Min(buffer.Length, failAfter - _read)]);
            _read += count;
            return count;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_read >= failAfter) return ValueTask.FromException<int>(failure);
            return ReadMoreAsync(buffer, cancellationToken);
        }
        private async ValueTask<int> ReadMoreAsync(Memory<byte> buffer, CancellationToken ct)
        {
            var count = await inner.ReadAsync(buffer[..Math.Min(buffer.Length, failAfter - _read)], ct);
            _read += count;
            return count;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class CaptureLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private sealed class TrackedReminderStore : IReminderStore, IDisposable
    {
        private readonly InMemoryReminderStore _inner = new();
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
        public TimeSpan LeaseDuration { get => _inner.LeaseDuration; set => _inner.LeaseDuration = value; }
        public Task ScheduleAsync(string actor, string key, string reminder, string correlation, TimeSpan after, TimeSpan? every = null, CancellationToken ct = default)
            => _inner.ScheduleAsync(actor, key, reminder, correlation, after, every, ct);
        public Task CancelAsync(string actor, string key, string reminder, CancellationToken ct = default) => _inner.CancelAsync(actor, key, reminder, ct);
        public Task<DateTimeOffset?> PeekNextDueAsync(string? prefix = null, CancellationToken ct = default) => _inner.PeekNextDueAsync(prefix, ct);
        public Task<IReadOnlyList<DueReminderTick>> ClaimDueAsync(string? prefix = null, CancellationToken ct = default) => _inner.ClaimDueAsync(prefix, ct);
        public Task<IReadOnlyList<ScheduledReminderInfo>> ListActiveAsync(string? prefix = null, CancellationToken ct = default) => _inner.ListActiveAsync(prefix, ct);
    }
}
