using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Sandbox.Daytona;
using AutoOrg.Sandbox.E2B;
using Xunit;

namespace AutoOrg.Tests;

public sealed class E2BSandboxProviderTests
{
    [Fact]
    public async Task AcquireAndExec_UsesCurrentPlatformAndConnectContracts()
    {
        var requests = new List<CapturedRequest>();
        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            requests.Add(captured);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
                return JsonResponse("""{"sandboxID":"remote-sbx","envdAccessToken":"envd-secret","domain":"ignored.e2b.app"}""");
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
            {
                var call = DecodeRequestFrame(captured.Body);
                var cmd = call.RootElement.GetProperty("process").GetProperty("cmd").GetString();
                if (cmd == "/bin/mkdir")
                    return ProcessResponse(
                        """{"event":{"start":{"pid":10}}}""",
                        """{"event":{"end":{"exit_code":0}}}""");
                var outputEvent = JsonSerializer.Serialize(new
                {
                    @event = new
                    {
                        data = new
                        {
                            stdout = Convert.ToBase64String(Encoding.UTF8.GetBytes("out")),
                            stderr = Convert.ToBase64String(Encoding.UTF8.GetBytes("warn"))
                        }
                    }
                });
                return ProcessResponse(
                    """{"event":{"start":{"pid":11}}}""",
                    outputEvent,
                    """{"event":{"end":{"exit_code":7,"exited":true,"status":"done"}}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var leases = new TestLeaseStore();
        var binding = new SandboxBindingEntry("e2b", Options: new Dictionary<string, string>
        {
            ["api_url"] = "https://platform.test/",
            ["api_key"] = "platform-key",
            ["timeout_seconds"] = "123"
        });
        var context = new SandboxProviderContext(binding, null, leases, null, "node",
            AttachRuntimeHooks: (_, _, _) => new SandboxRuntimeHooks("lease", new Dictionary<string, string>
            {
                ["HOOK_ENV"] = "hook-value"
            }, new Dictionary<string, string>(), () => { }));
        await using var provider = new E2BSandboxProvider(context, http);
        var profile = new SandboxProfileEntry("e2b-profile", Image: "template-from-profile",
            Workdir: "/workspace; touch never-run", Egress: "allow_all",
            Env: new Dictionary<string, string> { ["PROFILE_ENV"] = "profile-value" });

        var acquired = await provider.AcquireAsync("agent", "thread", profile);
        var result = await acquired.Sandbox.ExecAsync(new SandboxExecRequest(
            "echo hello", WorkingDirectory: "src", TimeoutSeconds: 30,
            ExtraEnv: new Dictionary<string, string> { ["EXTRA_ENV"] = "extra-value" }));

        Assert.True(acquired.Created);
        Assert.Equal("remote-sbx", acquired.Lease.SandboxId);
        Assert.DoesNotContain("envd-secret", JsonSerializer.Serialize(acquired.Lease));
        Assert.Equal(7, result.ExitCode);
        Assert.Equal("out", result.Stdout);
        Assert.Equal("warn", result.Stderr);

        var create = Assert.Single(requests, r => r.Uri.AbsolutePath == "/v2/sandboxes");
        Assert.Equal(HttpMethod.Post, create.Method);
        Assert.Equal("platform-key", Header(create, "X-API-Key"));
        Assert.Null(Header(create, "Authorization"));
        using (var body = JsonDocument.Parse(create.Body))
        {
            var root = body.RootElement;
            Assert.Equal("template-from-profile", root.GetProperty("templateID").GetString());
            Assert.Equal(123, root.GetProperty("timeout").GetInt32());
            Assert.Equal("profile-value", root.GetProperty("envVars").GetProperty("PROFILE_ENV").GetString());
            Assert.Equal("hook-value", root.GetProperty("envVars").GetProperty("HOOK_ENV").GetString());
            Assert.True(root.GetProperty("allow_internet_access").GetBoolean());
            Assert.False(root.GetProperty("network").TryGetProperty("allow_internet_access", out _));
            Assert.Empty(root.GetProperty("network").GetProperty("allowOut").EnumerateArray());
            Assert.Empty(root.GetProperty("network").GetProperty("denyOut").EnumerateArray());
        }

        var starts = requests.Where(r => r.Uri.AbsolutePath == "/process.Process/Start").ToArray();
        Assert.Equal(2, starts.Length);
        foreach (var start in starts)
        {
            Assert.Equal(HttpMethod.Post, start.Method);
            Assert.Equal("1", Header(start, "Connect-Protocol-Version"));
            Assert.Equal("remote-sbx", Header(start, "E2b-Sandbox-Id"));
            Assert.Equal("49983", Header(start, "E2b-Sandbox-Port"));
            Assert.Equal("envd-secret", Header(start, "X-Access-Token"));
            Assert.Equal("application/connect+json", Header(start, "Content-Type"));
        }
        using (var mkdir = DecodeRequestFrame(starts[0].Body))
        {
            var process = mkdir.RootElement.GetProperty("process");
            Assert.Equal("/bin/mkdir", process.GetProperty("cmd").GetString());
            Assert.Equal("/", process.GetProperty("cwd").GetString());
            Assert.Equal("-p", process.GetProperty("args")[0].GetString());
            Assert.Equal(profile.Workdir, process.GetProperty("args")[1].GetString());
            Assert.False(mkdir.RootElement.GetProperty("stdin").GetBoolean());
        }
        using (var exec = DecodeRequestFrame(starts[1].Body))
        {
            var process = exec.RootElement.GetProperty("process");
            Assert.Equal("/bin/sh", process.GetProperty("cmd").GetString());
            Assert.Equal("-c", process.GetProperty("args")[0].GetString());
            Assert.Equal("echo hello", process.GetProperty("args")[1].GetString());
            Assert.Equal("/workspace; touch never-run/src", process.GetProperty("cwd").GetString());
            Assert.Equal("profile-value", process.GetProperty("envs").GetProperty("PROFILE_ENV").GetString());
            Assert.Equal("hook-value", process.GetProperty("envs").GetProperty("HOOK_ENV").GetString());
            Assert.Equal("extra-value", process.GetProperty("envs").GetProperty("EXTRA_ENV").GetString());
        }

        var defaultBinding = new SandboxBindingEntry("e2b", Options: new Dictionary<string, string>
        {
            ["api_url"] = "https://platform.test/",
            ["api_key"] = "platform-key"
        });
        var defaultContext = new SandboxProviderContext(defaultBinding, null, new TestLeaseStore(), null, "node");
        await using var defaultProvider = new E2BSandboxProvider(defaultContext, http);
        await defaultProvider.AcquireAsync("default-agent", "thread", profile);
        var creates = requests.Where(r => r.Uri.AbsolutePath == "/v2/sandboxes").ToArray();
        Assert.Equal(2, creates.Length);
        using var defaultBody = JsonDocument.Parse(creates[1].Body);
        Assert.Equal(300, defaultBody.RootElement.GetProperty("timeout").GetInt32());
    }

    [Fact]
    public async Task AcquireExistingLease_ConnectsRefreshesTokenAndCanPauseAndDelete()
    {
        var requests = new List<CapturedRequest>();
        var sandboxId = "stored-sandbox";
        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            requests.Add(captured);
            if (captured.Uri.AbsolutePath == $"/v2/sandboxes/{sandboxId}/connect")
                return JsonResponse(HttpStatusCode.Created,
                    """{"sandboxID":"stored-sandbox","envdAccessToken":"fresh-token","domain":"unused"}""");
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
                return ProcessResponse(
                    """{"event":{"event":{"case":"start","value":{"pid":10}}}}""",
                    """{"event":{"event":{"case":"end","value":{"exit_code":0}}}}""");
            if (captured.Uri.AbsolutePath == $"/sandboxes/{sandboxId}/pause")
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (captured.Uri.AbsolutePath == $"/v2/sandboxes/{sandboxId}")
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var leaseStore = new TestLeaseStore();
        var lease = new SandboxLeaseRef(1, "agent", "thread", "profile", "hash", "e2b", sandboxId,
            "node", "snapshotted");
        await leaseStore.SaveAsync(lease);
        var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, leaseStore, null, "node"), http);

        var acquired = await provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "the-existing-template", Egress: "allow_all"));
        Assert.False(acquired.Created);
        Assert.Equal("running", acquired.Lease.State);
        Assert.Equal("fresh-token", Header(Assert.Single(requests, r => r.Uri.AbsolutePath == "/process.Process/Start"), "X-Access-Token"));
        Assert.Equal(HttpMethod.Post,
            Assert.Single(requests, r => r.Uri.AbsolutePath == $"/v2/sandboxes/{sandboxId}/connect").Method);
        Assert.Equal("key", Header(Assert.Single(requests,
            r => r.Uri.AbsolutePath == $"/v2/sandboxes/{sandboxId}/connect"), "X-API-Key"));

        var paused = await acquired.Sandbox.SnapshotAsync();
        Assert.Equal("snapshotted", paused.State);
        var pause = Assert.Single(requests, r => r.Uri.AbsolutePath == $"/sandboxes/{sandboxId}/pause");
        Assert.Equal(HttpMethod.Post, pause.Method);
        Assert.Equal("key", Header(pause, "X-API-Key"));
        using (var body = JsonDocument.Parse(pause.Body))
            Assert.True(body.RootElement.GetProperty("memory").GetBoolean());

        Assert.True(await provider.DestroyAsync("agent", "thread", purgeWorkspace: true));
        var delete = Assert.Single(requests, r => r.Method == HttpMethod.Delete
            && r.Uri.AbsolutePath == $"/sandboxes/{sandboxId}");
        Assert.Equal("key", Header(delete, "X-API-Key"));
        Assert.Null(await leaseStore.LoadAsync("agent", "thread"));
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task ProxyOnlyPolicyMapsAllowListAndRejectsPortRestrictions()
    {
        CapturedRequest? create = null;
        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
            {
                create = captured;
                return JsonResponse("""{"sandboxID":"id","envdAccessToken":"token"}""");
            }
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
                return ProcessResponse("""{"event":{"start":{"pid":1}}}""",
                    """{"event":{"end":{"exit_code":0}}}""");
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        using var http = new HttpClient(handler);
        var context = new SandboxProviderContext(new SandboxBindingEntry("e2b", Options:
            new Dictionary<string, string> { ["api_key"] = "key" }), null, new TestLeaseStore(), null, "node");
        await using var provider = new E2BSandboxProvider(context, http);
        await provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "template", Egress: "proxy_only",
                AllowedHosts: ["api.example.com", "*.trusted.example"],
                Credentials: [new SandboxCredentialRuleEntry("token", ["auth.example.com"])]));
        Assert.NotNull(create);
        using (var body = JsonDocument.Parse(create!.Body))
        {
            Assert.False(body.RootElement.GetProperty("allow_internet_access").GetBoolean());
            var network = body.RootElement.GetProperty("network");
            Assert.False(network.TryGetProperty("allow_internet_access", out _));
            Assert.Equal(new[] { "*.trusted.example", "api.example.com", "auth.example.com" },
                network.GetProperty("allowOut").EnumerateArray().Select(value => value.GetString()!).ToArray());
            Assert.Contains("0.0.0.0/0", network.GetProperty("denyOut").EnumerateArray().Select(value => value.GetString()));
        }
        await provider.DestroyAsync("agent", "thread", purgeWorkspace: true);

        var rejectingProvider = new E2BSandboxProvider(context with { LeaseStore = new TestLeaseStore() }, http);
        var exception = await Assert.ThrowsAsync<SandboxException>(() => rejectingProvider.AcquireAsync(
            "another", "thread", new SandboxProfileEntry("profile", Image: "template",
                Egress: "proxy_only", AllowedHosts: ["api.example.com:8443"])));
        Assert.Contains("port restriction", exception.Message);
        await rejectingProvider.DisposeAsync();
    }

    [Fact]
    public async Task AcquireFailureAfterCreate_DeletesRemoteSandbox()
    {
        var requests = new List<CapturedRequest>();
        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            requests.Add(captured);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
                return JsonResponse("""{"sandboxID":"created-sbx","envdAccessToken":"token"}""");
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
            {
                return ProcessResponse(
                    """{"event":{"start":{"pid":1}}}""",
                    """{"event":{"end":{"exit_code":1,"exited":true,"status":"failed"}}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        using var http = new HttpClient(handler);
        var context = new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string>
            {
                ["api_key"] = "key"
            }),
            null,
            new TestLeaseStore(),
            null,
            "node");
        await using var provider = new E2BSandboxProvider(context, http);

        await Assert.ThrowsAsync<SandboxException>(() => provider.AcquireAsync(
            "agent",
            "thread",
            new SandboxProfileEntry("profile", Image: "template", Workdir: "/workspace", Egress: "allow_all")));

        var delete = Assert.Single(requests, request => request.Method == HttpMethod.Delete);
        Assert.Equal("/sandboxes/created-sbx", delete.Uri.AbsolutePath);
        Assert.Equal("key", Header(delete, "X-API-Key"));
    }

    [Fact]
    public async Task ProcessStart_PropagatesConnectTerminalErrors()
    {
        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
                return JsonResponse("""{"sandboxID":"id","envdAccessToken":"token"}""");
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
            {
                using var start = DecodeRequestFrame(captured.Body);
                var cmd = start.RootElement.GetProperty("process").GetProperty("cmd").GetString();
                return cmd == "/bin/mkdir"
                    ? ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exit_code":0}}}""")
                    : ProcessResponse("""{"error":{"code":"invalid_argument","message":"bad command"}}""", flags: 2);
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        using var http = new HttpClient(handler);
        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, new TestLeaseStore(), null, "node"), http);
        var sandbox = (await provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "template", Egress: "allow_all"))).Sandbox;

        var exception = await Assert.ThrowsAsync<SandboxException>(() =>
            sandbox.ExecAsync(new SandboxExecRequest("invalid")));
        Assert.Contains("invalid_argument", exception.Message);
        Assert.Contains("bad command", exception.Message);
    }

    [Fact]
    public async Task CancellingRunningProcess_SendsTermThenKillToEnvd()
    {
        var blockedRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signals = new List<string>();
        var handler = new MockHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath == "/v2/sandboxes")
                return JsonResponse("""{"sandboxID":"id","envdAccessToken":"token"}""");
            if (request.RequestUri.AbsolutePath == "/process.Process/Start")
            {
                var captured = await CaptureAsync(request, ct);
                using var start = DecodeRequestFrame(captured.Body);
                var cmd = start.RootElement.GetProperty("process").GetProperty("cmd").GetString();
                if (cmd == "/bin/mkdir")
                    return ProcessResponse("""{"event":{"start":{"pid":1}}}""",
                        """{"event":{"end":{"exit_code":0}}}""");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new BlockingAfterPrefixStream(
                        EncodeFrame(Encoding.UTF8.GetBytes("""{"event":{"start":{"pid":42}}}""")), blockedRead))
                };
            }
            if (request.RequestUri.AbsolutePath == "/process.Process/SendSignal")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                signals.Add(body.RootElement.GetProperty("signal").GetString()!);
                return JsonResponse("{}");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, new TestLeaseStore(), null, "node"), http);
        var sandbox = (await provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "template", Egress: "allow_all"))).Sandbox;
        using var cancellation = new CancellationTokenSource();

        var exec = sandbox.ExecAsync(new SandboxExecRequest("sleep forever"), cancellation.Token);
        await blockedRead.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exec);

        Assert.Equal(new[] { "SIGNAL_SIGTERM", "SIGNAL_SIGKILL" }, signals);
    }

    [Fact]
    public async Task RegisteredDaytonaBackendUsesTheDaytonaProvider()
    {
        DaytonaSandboxProviders.Register();

        var context = new SandboxProviderContext(new SandboxBindingEntry("daytona"), null,
            new TestLeaseStore(), null, "node");
        Assert.True(AgentSandboxFactory.IsRegistered(context.Binding.Backend));
        await using var provider = AgentSandboxFactory.Create(context);
        Assert.IsType<DaytonaSandboxProvider>(provider);
    }

    [Fact]
    public async Task RegisteredE2BBackendUsesTheE2BProvider()
    {
        E2BSandboxProviders.Register();

        var context = new SandboxProviderContext(new SandboxBindingEntry("e2b"), null,
            new TestLeaseStore(), null, "node");
        Assert.True(AgentSandboxFactory.IsRegistered(context.Binding.Backend));
        await using var provider = AgentSandboxFactory.Create(context);
        Assert.IsType<E2BSandboxProvider>(provider);
    }

    private static string? Header(CapturedRequest request, string name)
        => request.Headers.TryGetValue(name, out var value) ? value : null;

    private static async Task<CapturedRequest> CaptureAsync(HttpRequestMessage request, CancellationToken ct)
    {
        IEnumerable<KeyValuePair<string, IEnumerable<string>>> headerPairs = request.Headers;
        if (request.Content is not null)
            headerPairs = headerPairs.Concat(request.Content.Headers);
        var headers = headerPairs
            .ToDictionary(header => header.Key, header => string.Join(",", header.Value),
                StringComparer.OrdinalIgnoreCase);
        var body = "";
        if (request.Content is not null)
        {
            var bytes = await request.Content.ReadAsByteArrayAsync(ct);
            body = request.Content.Headers.ContentType?.MediaType == "application/connect+json"
                ? Convert.ToBase64String(bytes)
                : Encoding.UTF8.GetString(bytes);
        }
        return new CapturedRequest(request.Method, request.RequestUri!, headers, body);
    }

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage ProcessResponse(string terminalJson, byte flags)
        => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(EncodeFrame(Encoding.UTF8.GetBytes(terminalJson), flags))
        };

    private static HttpResponseMessage ProcessResponse(params string[] eventJson)
    {
        using var body = new MemoryStream();
        foreach (var json in eventJson)
            body.Write(EncodeFrame(Encoding.UTF8.GetBytes(json), flags: 0));
        body.Write(EncodeFrame([], flags: 2));
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body.ToArray()) };
    }

    private static byte[] EncodeFrame(byte[] payload, byte flags = 0)
    {
        var frame = new byte[5 + payload.Length];
        frame[0] = flags;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1, 4), (uint)payload.Length);
        payload.CopyTo(frame.AsSpan(5));
        return frame;
    }

    private static JsonDocument DecodeRequestFrame(string frame)
    {
        var bytes = Convert.FromBase64String(frame);
        Assert.Equal(0, bytes[0]);
        var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(1, 4));
        Assert.Equal(length, (uint)(bytes.Length - 5));
        return JsonDocument.Parse(bytes.AsMemory(5));
    }

    private sealed record CapturedRequest(HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, string Body);

    private sealed class MockHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private sealed class BlockingAfterPrefixStream(byte[] prefix, TaskCompletionSource blockedRead) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => prefix.Length;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < prefix.Length)
            {
                var count = Math.Min(buffer.Length, prefix.Length - _offset);
                prefix.AsMemory(_offset, count).CopyTo(buffer);
                _offset += count;
                return ValueTask.FromResult(count);
            }

            blockedRead.TrySetResult();
            return WaitForCancellationAsync(cancellationToken);
        }

        private static async ValueTask<int> WaitForCancellationAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class TestLeaseStore : ISandboxLeaseStore
    {
        private readonly Dictionary<string, SandboxLeaseRef> _leases = new(StringComparer.Ordinal);
        public string BackendDescription => "test";

        public Task<SandboxLeaseRef?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default)
        {
            _leases.TryGetValue(Key(agentName, threadKey), out var lease);
            return Task.FromResult(lease);
        }

        public Task SaveAsync(SandboxLeaseRef lease, CancellationToken ct = default)
        {
            _leases[Key(lease.AgentName, lease.ThreadKey)] = lease;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default)
        {
            _leases.Remove(Key(agentName, threadKey));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SandboxLeaseRef>> ListAsync(string? agentName = null, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SandboxLeaseRef>>(_leases.Values
                .Where(lease => agentName is null || lease.AgentName == agentName).ToArray());

        private static string Key(string agentName, string threadKey) => $"{agentName}::{threadKey}";
    }

    [Fact]
    public async Task ProxyOnlyWithProxyHost_WiresProxyIpCidrAllowOut_PreservesLeaseToken_AndProvisionsCaBundle()
    {
        CapturedRequest? create = null;
        var processCmds = new List<string>();
        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
            {
                create = captured;
                return JsonResponse("""{"sandboxID":"sbx-px","envdAccessToken":"token"}""");
            }
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
            {
                using var frame = DecodeRequestFrame(captured.Body);
                var proc = frame.RootElement.GetProperty("process");
                processCmds.Add($"{proc.GetProperty("cmd").GetString()} {string.Join(" ", proc.GetProperty("args").EnumerateArray().Select(a => a.GetString()))}");
                return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exit_code":0}}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        using var http = new HttpClient(handler);
        var binding = new SandboxBindingEntry("e2b", Options: new Dictionary<string, string>
        {
            ["api_key"] = "key",
            ["proxy_public_url"] = "https://proxy.example.test:8888",
            ["proxy_tls"] = "true"
        });
        var hooks = new SandboxRuntimeHooks(
            "aorg_px_tok123",
            new Dictionary<string, string>
            {
                ["HTTP_PROXY"] = "https://aorg:aorg_px_tok123@proxy.example.test:8888",
                ["HTTPS_PROXY"] = "https://aorg:aorg_px_tok123@proxy.example.test:8888",
                ["AORG_CRED_GATEWAY_GITHUB"] = "https://proxy.example.test:8888/_aorg_gateway/github",
                ["SSL_CERT_FILE"] = "/tmp/.aorg-proxy-ca-bundle.pem"
            },
            new Dictionary<string, string>(),
            () => { },
            ProxyCaCertificatePem: "-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----\n");

        var context = new SandboxProviderContext(binding, null, new TestLeaseStore(), null, "node",
            AttachRuntimeHooks: (_, _, _) => hooks);
        await using var provider = new E2BSandboxProvider(context, http)
        {
            ProxyHostResolver = (_, _) => Task.FromResult(new[]
            {
                IPAddress.Parse("198.51.100.20"),
                IPAddress.Parse("198.51.100.10"),
                IPAddress.Loopback
            })
        };

        await provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "template", Egress: "proxy_only",
                AllowedHosts: ["example.com"],
                Credentials: [new SandboxCredentialRuleEntry("github", ["api.github.com"], "Authorization", "Bearer", "SECRET_ENV")],
                Env: new Dictionary<string, string> { ["SECRET_ENV"] = "scrub-me" }));

        Assert.NotNull(create);
        using var body = JsonDocument.Parse(create!.Body);
        Assert.False(body.RootElement.GetProperty("allow_internet_access").GetBoolean());
        var network = body.RootElement.GetProperty("network");
        Assert.Equal(["198.51.100.10/32", "198.51.100.20/32"],
            network.GetProperty("allowOut").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Equal(["0.0.0.0/0"],
            network.GetProperty("denyOut").EnumerateArray().Select(e => e.GetString()!).ToArray());
        var envVars = body.RootElement.GetProperty("envVars");
        Assert.Equal("https://aorg:aorg_px_tok123@proxy.example.test:8888", envVars.GetProperty("HTTP_PROXY").GetString());
        Assert.False(envVars.TryGetProperty("SECRET_ENV", out _));
        Assert.Contains(processCmds, c => c.Contains("/tmp/.aorg-proxy-ca-bundle.pem", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EndEvent_HandlesProto3OmittedExitCodeZero_AndNonZeroEndErrorWithoutThrowing()
    {
        var startCount = 0;
        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
                return JsonResponse("""{"sandboxID":"sbx-proto3","envdAccessToken":"token"}""");
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
            {
                startCount++;
                // 1: mkdir with omitted exitCode (Proto3 default 0)
                if (startCount == 1)
                    return ProcessResponse(
                        """{"event":{"start":{"pid":1}}}""",
                        """{"event":{"end":{"exited":true,"status":"exit status 0"}}}""");
                // 2: normal exit 0 with omitted exitCode
                if (startCount == 2)
                    return ProcessResponse(
                        """{"event":{"start":{"pid":2}}}""",
                        """{"event":{"data":{"stdout":"b2s="}}}""",
                        """{"event":{"end":{"exited":true,"status":"exit status 0"}}}""");
                // 3: non-zero exit with both exitCode and error (like envd sends)
                if (startCount == 3)
                    return ProcessResponse(
                        """{"event":{"start":{"pid":3}}}""",
                        """{"event":{"end":{"exitCode":44,"exited":true,"status":"exit status 44","error":"exit status 44"}}}""");
                // 4: exited=true without exitCode but error="exit status 127"
                return ProcessResponse(
                    """{"event":{"start":{"pid":4}}}""",
                    """{"event":{"end":{"exited":true,"error":"exit status 127"}}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        using var http = new HttpClient(handler);
        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, new TestLeaseStore(), null, "node"), http);

        var sandbox = (await provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all"))).Sandbox;

        var ok = await sandbox.ExecAsync(new SandboxExecRequest("echo ok"));
        Assert.Equal(0, ok.ExitCode);
        Assert.Equal("ok", ok.Stdout);

        var notFound = await Assert.ThrowsAsync<SandboxException>(() => sandbox.ReadFileBytesAsync("missing.txt"));
        Assert.Equal(SandboxErrorCode.NotFound, notFound.Code);

        var missingCmd = await sandbox.ExecAsync(new SandboxExecRequest("no-such-cmd"));
        Assert.Equal(127, missingCmd.ExitCode);
    }

    [Fact]
    public async Task EnsureWorkdir_FallsBackToSudoWhenMkdirPermissionDenied()
    {
        var startCalls = new List<(string Cmd, string[] Args)>();
        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
                return JsonResponse("""{"sandboxID":"sbx-sudo","envdAccessToken":"token"}""");
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
            {
                using var frame = DecodeRequestFrame(captured.Body);
                var proc = frame.RootElement.GetProperty("process");
                var cmd = proc.GetProperty("cmd").GetString()!;
                var args = proc.GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToArray();
                startCalls.Add((cmd, args));
                if (cmd == "/bin/mkdir")
                {
                    var err = Convert.ToBase64String(Encoding.UTF8.GetBytes("mkdir: cannot create directory '/workspace': Permission denied"));
                    var errEvent = JsonSerializer.Serialize(new { @event = new { data = new { stderr = err } } });
                    return ProcessResponse(
                        """{"event":{"start":{"pid":1}}}""",
                        errEvent,
                        """{"event":{"end":{"exitCode":1,"exited":true,"error":"exit status 1"}}}""");
                }
                return ProcessResponse(
                    """{"event":{"start":{"pid":2}}}""",
                    """{"event":{"end":{"exited":true,"status":"exit status 0"}}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        using var http = new HttpClient(handler);
        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, new TestLeaseStore(), null, "node"), http);

        var acquired = await provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "base", Workdir: "/workspace", Egress: "allow_all"));
        Assert.True(acquired.Created);
        Assert.Equal(2, startCalls.Count);
        Assert.Equal("/bin/mkdir", startCalls[0].Cmd);
        Assert.Equal("/bin/sh", startCalls[1].Cmd);
        Assert.Contains("sudo -n mkdir -p", startCalls[1].Args[1]);
        Assert.Contains("sudo -n chown", startCalls[1].Args[1]);
        Assert.Equal("/workspace", startCalls[1].Args[^1]);
    }

    [Fact]
    public async Task DenyAllPolicy_OmitsIpv6CidrFromDenyOut()
    {
        CapturedRequest? create = null;
        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
            {
                create = captured;
                return JsonResponse("""{"sandboxID":"sbx-deny","envdAccessToken":"token"}""");
            }
            return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exited":true}}}""");
        });
        using var http = new HttpClient(handler);
        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, new TestLeaseStore(), null, "node"), http);

        await provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "base", Egress: "deny_all"));

        Assert.NotNull(create);
        using var body = JsonDocument.Parse(create!.Body);
        Assert.False(body.RootElement.GetProperty("allow_internet_access").GetBoolean());
        var denyOut = body.RootElement.GetProperty("network").GetProperty("denyOut")
            .EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Equal(["0.0.0.0/0"], denyOut);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task AcquireExistingLease_RecoversStaleLeaseOnConnect404Or502(HttpStatusCode staleStatus)
    {
        var requests = new List<CapturedRequest>();
        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            requests.Add(captured);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes/stale-sbx/connect")
                return new HttpResponseMessage(staleStatus) { Content = new StringContent("sandbox not found") };
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
                return JsonResponse("""{"sandboxID":"fresh-sbx","envdAccessToken":"fresh-token"}""");
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
                return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exited":true}}}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var leaseStore = new TestLeaseStore();
        await leaseStore.SaveAsync(new SandboxLeaseRef(1, "agent", "thread", "profile", "hash", "e2b", "stale-sbx", "node", "running"));
        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, leaseStore, null, "node"), http);

        var acquired = await provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all"));

        Assert.True(acquired.Created);
        Assert.Equal("fresh-sbx", acquired.Lease.SandboxId);
        Assert.Equal("running", acquired.Lease.State);
        Assert.Single(requests, r => r.Uri.AbsolutePath == "/v2/sandboxes/stale-sbx/connect");
        Assert.Single(requests, r => r.Uri.AbsolutePath == "/v2/sandboxes");
        Assert.Equal("fresh-sbx", (await leaseStore.LoadAsync("agent", "thread"))?.SandboxId);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task ExecAsync_RecoversStaleSandboxOnProcessStart404Or502(HttpStatusCode staleStatus)
    {
        var createCount = 0;
        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
            {
                createCount++;
                return JsonResponse($$"""{"sandboxID":"sbx-{{createCount}}","envdAccessToken":"tok-{{createCount}}"}""");
            }
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
            {
                var sbxId = Header(captured, "E2b-Sandbox-Id");
                using var frame = DecodeRequestFrame(captured.Body);
                var cmd = frame.RootElement.GetProperty("process").GetProperty("cmd").GetString();
                if (sbxId == "sbx-1" && cmd == "/bin/sh")
                    return new HttpResponseMessage(staleStatus) { Content = new StringContent("sandbox expired") };
                return ProcessResponse(
                    """{"event":{"start":{"pid":5}}}""",
                    """{"event":{"data":{"stdout":"cmVjb3ZlcmVk"}}}""",
                    """{"event":{"end":{"exited":true,"status":"exit status 0"}}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var leaseStore = new TestLeaseStore();
        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, leaseStore, null, "node"), http);

        var acquired = await provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all"));
        Assert.Equal("sbx-1", acquired.Sandbox.SandboxId);

        var res = await acquired.Sandbox.ExecAsync(new SandboxExecRequest("echo recovered"));
        Assert.Equal(0, res.ExitCode);
        Assert.Equal("recovered", res.Stdout);
        Assert.Equal("sbx-2", acquired.Sandbox.SandboxId);
        Assert.Equal("sbx-2", (await leaseStore.LoadAsync("agent", "thread"))?.SandboxId);
    }

    [Fact]
    public async Task ReapIdleAsync_DestroysOrPausesIdleSandboxesAndSkipsActiveTurns()
    {
        var deleted = new List<string>();
        var paused = new List<string>();
        var handler = new MockHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Delete && path.StartsWith("/sandboxes/", StringComparison.Ordinal))
            {
                deleted.Add(path["/sandboxes/".Length..]);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/pause", StringComparison.Ordinal))
            {
                paused.Add(path["/sandboxes/".Length..^"/pause".Length]);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using var http = new HttpClient(handler);
        var leaseStore = new TestLeaseStore();
        var oldTime = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(15);
        var freshTime = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1);
        await leaseStore.SaveAsync(new SandboxLeaseRef(1, "agent", "idle-1", "p", "h", "e2b", "sbx-idle-1", "node", "running", CreatedAtUtc: oldTime, LastActiveUtc: oldTime));
        await leaseStore.SaveAsync(new SandboxLeaseRef(1, "agent", "active-turn", "p", "h", "e2b", "sbx-active", "node", "running", CreatedAtUtc: oldTime, LastActiveUtc: oldTime));
        await leaseStore.SaveAsync(new SandboxLeaseRef(1, "agent", "recent", "p", "h", "e2b", "sbx-recent", "node", "running", CreatedAtUtc: freshTime, LastActiveUtc: freshTime));

        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, leaseStore, null, "node")
        {
            IsTurnActive = (_, thread) => thread == "active-turn"
        }, http);

        // snapshotOnIdle = true pauses idle-1 without deleting it
        var pausedCount = await provider.ReapIdleAsync(TimeSpan.FromMinutes(5), snapshotOnIdle: true);
        Assert.Equal(1, pausedCount);
        Assert.Equal(["sbx-idle-1"], paused);
        Assert.Empty(deleted);
        Assert.Equal("snapshotted", (await leaseStore.LoadAsync("agent", "idle-1"))?.State);

        // Calling again with snapshotOnIdle = true does not re-pause already-snapshotted lease
        Assert.Equal(0, await provider.ReapIdleAsync(TimeSpan.FromMinutes(5), snapshotOnIdle: true));

        // snapshotOnIdle = false destroys idle running/snapshotted sandboxes
        await leaseStore.SaveAsync(new SandboxLeaseRef(1, "agent", "idle-2", "p", "h", "e2b", "sbx-idle-2", "node", "running", CreatedAtUtc: oldTime, LastActiveUtc: oldTime));
        var destroyedCount = await provider.ReapIdleAsync(TimeSpan.FromMinutes(5), snapshotOnIdle: false);
        Assert.Equal(1, destroyedCount);
        Assert.Equal(["sbx-idle-2"], deleted);
        Assert.Equal("terminated", (await leaseStore.LoadAsync("agent", "idle-2"))?.State);
        Assert.Equal("running", (await leaseStore.LoadAsync("agent", "active-turn"))?.State);
        Assert.Equal("running", (await leaseStore.LoadAsync("agent", "recent"))?.State);
    }

    [Fact]
    public async Task SeedWriteStale404DuringProvisioning_DoesNotDeadlockAndCleansUpRemoteSandbox()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"e2b-seed-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(tempFile, "seed-content");
        try
        {
            var deleted = new List<string>();
            var hooksRevoked = false;
            var handler = new MockHandler(async (request, ct) =>
            {
                var captured = await CaptureAsync(request, ct);
                if (captured.Uri.AbsolutePath == "/v2/sandboxes")
                    return JsonResponse("""{"sandboxID":"sbx-seed-fail","envdAccessToken":"token"}""");
                if (captured.Uri.AbsolutePath == "/process.Process/Start")
                {
                    using var frame = DecodeRequestFrame(captured.Body);
                    var cmd = frame.RootElement.GetProperty("process").GetProperty("cmd").GetString();
                    if (cmd == "/bin/mkdir")
                        return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exited":true}}}""");
                    // Seed write via /bin/sh returns 404; must not re-enter recovery and deadlock on per-thread lock.
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("gone") };
                }
                if (captured.Method == HttpMethod.Delete && captured.Uri.AbsolutePath.StartsWith("/sandboxes/", StringComparison.Ordinal))
                {
                    deleted.Add(captured.Uri.AbsolutePath["/sandboxes/".Length..]);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            using var http = new HttpClient(handler);
            var context = new SandboxProviderContext(
                new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
                null, new TestLeaseStore(), null, "node",
                AttachRuntimeHooks: (_, _, _) => new SandboxRuntimeHooks("lease", new Dictionary<string, string>(),
                    new Dictionary<string, string>(), () => hooksRevoked = true));
            await using var provider = new E2BSandboxProvider(context, http);
            var profile = new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all",
                SeedFiles: [new SandboxSeedFileEntry(SourcePath: tempFile, DestinationPath: "/workspace/seed.txt", ReadOnly: false)]);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<SandboxException>(() => provider.AcquireAsync("agent", "thread", profile, cts.Token));
            Assert.False(cts.IsCancellationRequested);
            Assert.True(hooksRevoked);
            Assert.Equal(["sbx-seed-fail"], deleted);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task LeaseSaveFailureAfterCreate_DeletesRemoteSandboxAndRevokesHooks()
    {
        var deleted = new List<string>();
        var hooksRevoked = false;
        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
                return JsonResponse("""{"sandboxID":"sbx-save-fail","envdAccessToken":"token"}""");
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
                return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exited":true}}}""");
            if (captured.Method == HttpMethod.Delete && captured.Uri.AbsolutePath.StartsWith("/sandboxes/", StringComparison.Ordinal))
            {
                deleted.Add(captured.Uri.AbsolutePath["/sandboxes/".Length..]);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var failingStore = new ThrowingSaveLeaseStore();
        var context = new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, failingStore, null, "node",
            AttachRuntimeHooks: (_, _, _) => new SandboxRuntimeHooks("lease", new Dictionary<string, string>(),
                new Dictionary<string, string>(), () => hooksRevoked = true));
        await using var provider = new E2BSandboxProvider(context, http);

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all")));
        Assert.True(hooksRevoked);
        Assert.Equal(["sbx-save-fail"], deleted);
    }

    [Fact]
    public async Task ReapIdleAsync_SkipsOtherHostNodes_InFlightCommands_AndRecentTimeouts()
    {
        var deleted = new List<string>();
        var execStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseExec = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new MockHandler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v2/sandboxes")
                return JsonResponse("""{"sandboxID":"sbx-inflight","envdAccessToken":"token"}""");
            if (path == "/process.Process/Start")
            {
                var captured = await CaptureAsync(request, ct);
                using var frame = DecodeRequestFrame(captured.Body);
                var cmd = frame.RootElement.GetProperty("process").GetProperty("cmd").GetString();
                if (cmd == "/bin/mkdir")
                    return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exited":true}}}""");
                var arg = frame.RootElement.GetProperty("process").GetProperty("args")[1].GetString();
                if (arg == "hold")
                {
                    execStarted.TrySetResult();
                    await releaseExec.Task.WaitAsync(ct);
                    return ProcessResponse("""{"event":{"start":{"pid":2}}}""", """{"event":{"end":{"exited":true}}}""");
                }
                if (arg == "timeout-me")
                {
                    var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(new BlockingAfterPrefixStream(
                            EncodeFrame(Encoding.UTF8.GetBytes("""{"event":{"start":{"pid":3}}}""")), blocked))
                    };
                }
            }
            if (path == "/process.Process/SendSignal")
                return JsonResponse("{}");
            if (request.Method == HttpMethod.Delete && path.StartsWith("/sandboxes/", StringComparison.Ordinal))
            {
                deleted.Add(path["/sandboxes/".Length..]);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var leaseStore = new TestLeaseStore();
        var oldTime = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(30);
        await leaseStore.SaveAsync(new SandboxLeaseRef(1, "agent", "remote-node", "p", "h", "e2b", "sbx-other-node",
            "other-node", "running", CreatedAtUtc: oldTime, LastActiveUtc: oldTime));

        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, leaseStore, null, "node-a"), http);

        var acquired = await provider.AcquireAsync("agent", "local-thread",
            new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all"));
        // Backdate stored lease so only in-flight tracking / timeout refresh prevents reaping.
        await leaseStore.SaveAsync(acquired.Lease with { CreatedAtUtc = oldTime, LastActiveUtc = oldTime });

        // 1. In-flight command blocks reaping (even without IsTurnActive) and other-node lease is skipped.
        var inFlight = acquired.Sandbox.ExecAsync(new SandboxExecRequest("hold", TimeoutSeconds: 30));
        await execStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await provider.ReapIdleAsync(TimeSpan.Zero, snapshotOnIdle: false));
        Assert.Empty(deleted);
        releaseExec.TrySetResult();
        Assert.Equal(0, (await inFlight).ExitCode);

        // 2. Timeout updates LastExecUtc so a sandbox whose command just timed out is not treated as idle.
        await leaseStore.SaveAsync(acquired.Lease with { CreatedAtUtc = oldTime, LastActiveUtc = oldTime });
        var timedOut = await acquired.Sandbox.ExecAsync(new SandboxExecRequest("timeout-me", TimeoutSeconds: 1));
        Assert.True(timedOut.TimedOut);
        Assert.Equal(0, await provider.ReapIdleAsync(TimeSpan.FromMinutes(5), snapshotOnIdle: false));
        Assert.Empty(deleted);
        Assert.Equal("running", (await leaseStore.LoadAsync("agent", "remote-node"))?.State);
    }

    [Fact]
    public async Task ObsoleteHandleReceiving404_IsRejectedWithoutReplacingActiveSandboxOrLease()
    {
        var createCount = 0;
        var hooksRevoked = new List<string>();
        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
            {
                createCount++;
                return JsonResponse($$"""{"sandboxID":"sbx-{{createCount}}","envdAccessToken":"tok-{{createCount}}"}""");
            }
            if (captured.Uri.AbsolutePath == "/v2/sandboxes/sbx-1/connect")
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("gone") };
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
            {
                var sbxId = Header(captured, "E2b-Sandbox-Id");
                if (sbxId == "sbx-1")
                {
                    using var frame = DecodeRequestFrame(captured.Body);
                    if (frame.RootElement.GetProperty("process").GetProperty("cmd").GetString() == "/bin/sh")
                        return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("gone") };
                }
                return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exited":true}}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var leaseStore = new TestLeaseStore();
        var hookSeq = 0;
        var context = new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, leaseStore, null, "node",
            AttachRuntimeHooks: (_, _, _) =>
            {
                var id = $"hook-{++hookSeq}";
                return new SandboxRuntimeHooks(id, new Dictionary<string, string>(), new Dictionary<string, string>(),
                    () => hooksRevoked.Add(id));
            });
        await using var provider = new E2BSandboxProvider(context, http);
        var profile = new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all");

        var oldAcquired = await provider.AcquireAsync("agent", "thread", profile);
        Assert.Equal("sbx-1", oldAcquired.Sandbox.SandboxId);

        // AcquireAsync detects sbx-1 is gone on connect and replaces it with sbx-2.
        var newAcquired = await provider.AcquireAsync("agent", "thread", profile);
        Assert.Equal("sbx-2", newAcquired.Sandbox.SandboxId);

        // Old handle receives 404 on exec: must be rejected as obsolete without touching sbx-2.
        var ex = await Assert.ThrowsAsync<SandboxException>(() => oldAcquired.Sandbox.ExecAsync(new SandboxExecRequest("echo stale")));
        Assert.Contains("obsolete", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, createCount);
        Assert.Equal("sbx-2", (await leaseStore.LoadAsync("agent", "thread"))?.SandboxId);
        Assert.DoesNotContain("hook-2", hooksRevoked);
    }

    [Fact]
    public async Task RetainedHandleAfterIdlePause_ReconnectsSnapshottedSandboxWithoutCreatingReplacement()
    {
        var createCount = 0;
        var connectCount = 0;
        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
            {
                createCount++;
                return JsonResponse($$"""{"sandboxID":"sbx-paused-{{createCount}}","envdAccessToken":"tok-init"}""");
            }
            if (captured.Uri.AbsolutePath == "/sandboxes/sbx-paused-1/pause")
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes/sbx-paused-1/connect")
            {
                connectCount++;
                return JsonResponse("""{"sandboxID":"sbx-paused-1","envdAccessToken":"tok-resumed"}""");
            }
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
                return ProcessResponse(
                    """{"event":{"start":{"pid":1}}}""",
                    """{"event":{"data":{"stdout":"cmVzdW1lZA=="}}}""",
                    """{"event":{"end":{"exited":true,"status":"exit status 0"}}}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var leaseStore = new TestLeaseStore();
        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, leaseStore, null, "node"), http);

        var acquired = await provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all"));
        var oldTime = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(30);
        await leaseStore.SaveAsync(acquired.Lease with { CreatedAtUtc = oldTime, LastActiveUtc = oldTime });

        Assert.Equal(1, await provider.ReapIdleAsync(TimeSpan.FromMinutes(5), snapshotOnIdle: true));
        Assert.Equal("snapshotted", (await leaseStore.LoadAsync("agent", "thread"))?.State);

        // Next command on the retained handle reconnects the paused sandbox instead of creating a new one.
        var res = await acquired.Sandbox.ExecAsync(new SandboxExecRequest("echo resumed"));
        Assert.Equal(0, res.ExitCode);
        Assert.Equal("resumed", res.Stdout);
        Assert.Equal(1, createCount);
        Assert.Equal(1, connectCount);
        Assert.Equal("sbx-paused-1", acquired.Sandbox.SandboxId);
        Assert.Equal("running", (await leaseStore.LoadAsync("agent", "thread"))?.State);
    }

    [Fact]
    public async Task ConcurrentCommandsAfterIdlePause_ReuseSingleReconnectWithoutCreatingReplacement()
    {
        var createCount = 0;
        var connectCount = 0;
        var connectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revokedHooks = new List<string>();
        var hookSeq = 0;

        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
            {
                var id = Interlocked.Increment(ref createCount);
                return JsonResponse($$"""{"sandboxID":"sbx-paused-{{id}}","envdAccessToken":"tok-init"}""");
            }
            if (captured.Uri.AbsolutePath == "/sandboxes/sbx-paused-1/pause")
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes/sbx-paused-1/connect")
            {
                Interlocked.Increment(ref connectCount);
                connectEntered.TrySetResult();
                await releaseConnect.Task.WaitAsync(ct);
                return JsonResponse("""{"sandboxID":"sbx-paused-1","envdAccessToken":"tok-resumed"}""");
            }
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
                return ProcessResponse(
                    """{"event":{"start":{"pid":1}}}""",
                    """{"event":{"data":{"stdout":"b2s="}}}""",
                    """{"event":{"end":{"exited":true,"status":"exit status 0"}}}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var leaseStore = new TestLeaseStore();
        var context = new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, leaseStore, null, "node",
            AttachRuntimeHooks: (_, _, _) =>
            {
                var hid = $"hook-{Interlocked.Increment(ref hookSeq)}";
                return new SandboxRuntimeHooks(hid, new Dictionary<string, string>(), new Dictionary<string, string>(),
                    () => { lock (revokedHooks) revokedHooks.Add(hid); });
            });
        await using var provider = new E2BSandboxProvider(context, http);

        var acquired = await provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all"));
        var oldTime = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(30);
        await leaseStore.SaveAsync(acquired.Lease with { CreatedAtUtc = oldTime, LastActiveUtc = oldTime });

        Assert.Equal(1, await provider.ReapIdleAsync(TimeSpan.FromMinutes(5), snapshotOnIdle: true));

        var first = acquired.Sandbox.ExecAsync(new SandboxExecRequest("echo one"));
        await connectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Second command enters while the handle is still reaped and queues on the lifecycle lock.
        var second = acquired.Sandbox.ExecAsync(new SandboxExecRequest("echo two"));
        await Task.Delay(50);
        releaseConnect.TrySetResult();

        var results = await Task.WhenAll(first, second);
        Assert.All(results, r =>
        {
            Assert.Equal(0, r.ExitCode);
            Assert.Equal("ok", r.Stdout);
        });
        Assert.Equal(1, createCount);
        Assert.Equal(1, connectCount);
        Assert.Equal("sbx-paused-1", acquired.Sandbox.SandboxId);
        Assert.Equal("running", (await leaseStore.LoadAsync("agent", "thread"))?.State);
        Assert.DoesNotContain("hook-2", revokedHooks);
    }

    [Fact]
    public async Task ConcurrentCommandDuringRecoveryWorkdirSetup_WaitsUntilProvisioningCommits()
    {
        var mkdirEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMkdir = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var setupPhase = false;
        var executedDuringSetup = false;

        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
                return JsonResponse("""{"sandboxID":"sbx-gated","envdAccessToken":"tok-1"}""");
            if (captured.Uri.AbsolutePath == "/sandboxes/sbx-gated/pause")
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes/sbx-gated/connect")
            {
                Volatile.Write(ref setupPhase, true);
                return JsonResponse("""{"sandboxID":"sbx-gated","envdAccessToken":"tok-2"}""");
            }
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
            {
                using var frame = DecodeRequestFrame(captured.Body);
                var cmd = frame.RootElement.GetProperty("process").GetProperty("cmd").GetString();
                if (cmd == "/bin/mkdir" && Volatile.Read(ref setupPhase))
                {
                    mkdirEntered.TrySetResult();
                    await releaseMkdir.Task.WaitAsync(ct);
                    Volatile.Write(ref setupPhase, false);
                }
                else if (cmd == "/bin/sh" && Volatile.Read(ref setupPhase))
                {
                    executedDuringSetup = true;
                }
                return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exited":true}}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var leaseStore = new TestLeaseStore();
        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, leaseStore, null, "node"), http);

        var acquired = await provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all"));
        var oldTime = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(30);
        await leaseStore.SaveAsync(acquired.Lease with { CreatedAtUtc = oldTime, LastActiveUtc = oldTime });
        Assert.Equal(1, await provider.ReapIdleAsync(TimeSpan.FromMinutes(5), snapshotOnIdle: true));

        var first = acquired.Sandbox.ExecAsync(new SandboxExecRequest("echo one"));
        await mkdirEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Second command arrives after /connect returned while EnsureWorkdirAsync is still running.
        var second = acquired.Sandbox.ExecAsync(new SandboxExecRequest("echo two"));
        await Task.Delay(50);
        Assert.False(executedDuringSetup);
        releaseMkdir.TrySetResult();

        var results = await Task.WhenAll(first, second);
        Assert.All(results, r => Assert.Equal(0, r.ExitCode));
        Assert.False(executedDuringSetup);
    }

    [Fact]
    public async Task Recovery_RejectsPurgedLeaseOnLate404WithoutRecreatingSandbox()
    {
        var createCount = 0;
        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
            {
                createCount++;
                return JsonResponse("""{"sandboxID":"sbx-purged","envdAccessToken":"tok-1"}""");
            }
            if (captured.Method == HttpMethod.Delete && captured.Uri.AbsolutePath == "/sandboxes/sbx-purged")
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
            {
                using var frame = DecodeRequestFrame(captured.Body);
                if (frame.RootElement.GetProperty("process").GetProperty("cmd").GetString() == "/bin/mkdir")
                    return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exited":true}}}""");
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("purged") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var leaseStore = new TestLeaseStore();
        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, leaseStore, null, "node"), http);

        var acquired = await provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all"));
        // Remove the persisted lease (as happens on purge) while handle still has its token.
        await leaseStore.DeleteAsync("agent", "thread");

        var ex = await Assert.ThrowsAsync<SandboxException>(() => acquired.Sandbox.ExecAsync(new SandboxExecRequest("echo late")));
        Assert.Contains("removed", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, createCount);
        Assert.Null(await leaseStore.LoadAsync("agent", "thread"));
    }

    [Fact]
    public async Task RecoveryOn502_GatesConcurrentCommands_UsesFreshHookEnv_AndSignalsCapturedIdentity()
    {
        var createCount = 0;
        var hookSeq = 0;
        var secondCreateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var concurrentCmdSandboxIds = new List<string>();
        var concurrentCmdHookEnvs = new List<string?>();
        var signalHeaders = new List<(string SandboxId, string Token)>();

        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
            {
                var id = Interlocked.Increment(ref createCount);
                if (id == 2)
                {
                    secondCreateEntered.TrySetResult();
                    await releaseSecondCreate.Task.WaitAsync(ct);
                }
                return JsonResponse($$"""{"sandboxID":"sbx-{{id}}","envdAccessToken":"tok-{{id}}"}""");
            }
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
            {
                var sbxId = Header(captured, "E2b-Sandbox-Id")!;
                using var frame = DecodeRequestFrame(captured.Body);
                var proc = frame.RootElement.GetProperty("process");
                var cmd = proc.GetProperty("cmd").GetString();
                if (cmd == "/bin/mkdir")
                    return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exited":true}}}""");
                var shellCmd = proc.GetProperty("args")[1].GetString();
                if (shellCmd == "slow-cmd")
                {
                    slowStarted.TrySetResult();
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(new BlockingAfterPrefixStream(
                            EncodeFrame(Encoding.UTF8.GetBytes("""{"event":{"start":{"pid":77}}}""")), slowBlocked))
                    };
                }
                if (shellCmd == "trigger-502" && sbxId == "sbx-1")
                    return new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("bad gateway") };
                if (shellCmd == "concurrent-cmd")
                {
                    lock (concurrentCmdSandboxIds)
                    {
                        concurrentCmdSandboxIds.Add(sbxId);
                        var hookEnv = proc.GetProperty("envs").TryGetProperty("HOOK_CRED", out var val) ? val.GetString() : null;
                        concurrentCmdHookEnvs.Add(hookEnv);
                    }
                }
                return ProcessResponse("""{"event":{"start":{"pid":2}}}""", """{"event":{"end":{"exited":true}}}""");
            }
            if (captured.Uri.AbsolutePath == "/process.Process/SendSignal")
            {
                lock (signalHeaders)
                    signalHeaders.Add((Header(captured, "E2b-Sandbox-Id")!, Header(captured, "X-Access-Token")!));
                return JsonResponse("{}");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var context = new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, new TestLeaseStore(), null, "node",
            AttachRuntimeHooks: (_, _, _) =>
            {
                var seq = Interlocked.Increment(ref hookSeq);
                return new SandboxRuntimeHooks($"lease-{seq}",
                    new Dictionary<string, string> { ["HOOK_CRED"] = $"cred-{seq}" },
                    new Dictionary<string, string>(), () => { });
            });
        await using var provider = new E2BSandboxProvider(context, http);

        var acquired = await provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all"));

        // Start a slow command on sbx-1 with tok-1.
        using var slowCts = new CancellationTokenSource();
        var slowTask = acquired.Sandbox.ExecAsync(new SandboxExecRequest("slow-cmd", TimeoutSeconds: 30), slowCts.Token);
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await slowBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Trigger 502 recovery on a second command; pause while replacement sbx-2 is being provisioned.
        var triggerTask = acquired.Sandbox.ExecAsync(new SandboxExecRequest("trigger-502"));
        await secondCreateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // A concurrent command arriving during 502 recovery must be gated until sbx-2 commits and receive cred-2.
        var concurrentTask = acquired.Sandbox.ExecAsync(new SandboxExecRequest("concurrent-cmd"));
        await Task.Delay(50);
        Assert.Empty(concurrentCmdSandboxIds);

        releaseSecondCreate.TrySetResult();
        Assert.Equal(0, (await triggerTask).ExitCode);
        Assert.Equal(0, (await concurrentTask).ExitCode);
        Assert.Equal(["sbx-2"], concurrentCmdSandboxIds);
        Assert.Equal(["cred-2"], concurrentCmdHookEnvs);

        // Now cancel slowTask (started on sbx-1); SendSignal must target sbx-1 / tok-1, NOT sbx-2 / tok-2.
        slowCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slowTask);
        Assert.NotEmpty(signalHeaders);
        Assert.All(signalHeaders, h => Assert.Equal(("sbx-1", "tok-1"), h));
    }

    [Fact]
    public async Task InFlightCommandSpanningReacquire_BlocksReapIdleAsync()
    {
        var deleted = new List<string>();
        var execStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseExec = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
                return JsonResponse("""{"sandboxID":"sbx-span","envdAccessToken":"tok-1"}""");
            if (captured.Uri.AbsolutePath == "/v2/sandboxes/sbx-span/connect")
                return JsonResponse("""{"sandboxID":"sbx-span","envdAccessToken":"tok-2"}""");
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
            {
                using var frame = DecodeRequestFrame(captured.Body);
                var proc = frame.RootElement.GetProperty("process");
                if (proc.GetProperty("cmd").GetString() == "/bin/mkdir")
                    return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exited":true}}}""");
                if (proc.GetProperty("args")[1].GetString() == "span-cmd")
                {
                    execStarted.TrySetResult();
                    await releaseExec.Task.WaitAsync(ct);
                    return ProcessResponse("""{"event":{"start":{"pid":2}}}""", """{"event":{"end":{"exited":true}}}""");
                }
            }
            if (captured.Method == HttpMethod.Delete && captured.Uri.AbsolutePath.StartsWith("/sandboxes/", StringComparison.Ordinal))
            {
                deleted.Add(captured.Uri.AbsolutePath["/sandboxes/".Length..]);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var leaseStore = new TestLeaseStore();
        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, leaseStore, null, "node"), http);
        var profile = new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all");

        var first = await provider.AcquireAsync("agent", "thread", profile);
        var inFlight = first.Sandbox.ExecAsync(new SandboxExecRequest("span-cmd", TimeoutSeconds: 30));
        await execStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = await provider.AcquireAsync("agent", "thread", profile);
        Assert.Same(first.Sandbox, second.Sandbox);

        var oldTime = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(30);
        await leaseStore.SaveAsync(second.Lease with { CreatedAtUtc = oldTime, LastActiveUtc = oldTime });

        Assert.Equal(0, await provider.ReapIdleAsync(TimeSpan.Zero, snapshotOnIdle: false));
        Assert.Empty(deleted);

        releaseExec.TrySetResult();
        Assert.Equal(0, (await inFlight).ExitCode);
    }

    [Fact]
    public async Task ExplicitDestroyWithoutPurge_RejectsLate404RecoveryAndAllowsFreshAcquire()
    {
        var createCount = 0;
        var execStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release404 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
            {
                var id = Interlocked.Increment(ref createCount);
                return JsonResponse($$"""{"sandboxID":"sbx-{{id}}","envdAccessToken":"tok-{{id}}"}""");
            }
            if (captured.Method == HttpMethod.Delete && captured.Uri.AbsolutePath == "/sandboxes/sbx-1")
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
            {
                using var frame = DecodeRequestFrame(captured.Body);
                var proc = frame.RootElement.GetProperty("process");
                if (proc.GetProperty("cmd").GetString() == "/bin/mkdir")
                    return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exited":true}}}""");
                if (proc.GetProperty("args")[1].GetString() == "late-404")
                {
                    execStarted.TrySetResult();
                    await release404.Task.WaitAsync(ct);
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("destroyed") };
                }
                return ProcessResponse("""{"event":{"start":{"pid":2}}}""", """{"event":{"end":{"exited":true}}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var leaseStore = new TestLeaseStore();
        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, leaseStore, null, "node"), http);
        var profile = new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all");

        var acquired = await provider.AcquireAsync("agent", "thread", profile);
        var lateCmd = acquired.Sandbox.ExecAsync(new SandboxExecRequest("late-404"));
        await execStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(await provider.DestroyAsync("agent", "thread", purgeWorkspace: false));
        Assert.Equal("terminated", (await leaseStore.LoadAsync("agent", "thread"))?.State);

        release404.TrySetResult();
        var ex = await Assert.ThrowsAsync<SandboxException>(() => lateCmd);
        Assert.Contains("destroyed", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, createCount);
        Assert.Equal("terminated", (await leaseStore.LoadAsync("agent", "thread"))?.State);

        // Fresh acquisition after explicit destroy succeeds with a new sandbox.
        var fresh = await provider.AcquireAsync("agent", "thread", profile);
        Assert.True(fresh.Created);
        Assert.Equal("sbx-2", fresh.Sandbox.SandboxId);
    }

    [Fact]
    public async Task ReacquireAllowAllWithUpdatedProfile_UpdatesReusedHandleWorkdirProfileNameAndEnv()
    {
        string? observedCwd = null;
        string? observedVer = null;

        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
                return JsonResponse("""{"sandboxID":"sbx-reuse","envdAccessToken":"tok-1"}""");
            if (captured.Uri.AbsolutePath == "/v2/sandboxes/sbx-reuse/connect")
                return JsonResponse("""{"sandboxID":"sbx-reuse","envdAccessToken":"tok-2"}""");
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
            {
                using var frame = DecodeRequestFrame(captured.Body);
                var proc = frame.RootElement.GetProperty("process");
                if (proc.GetProperty("cmd").GetString() == "/bin/sh")
                {
                    observedCwd = proc.GetProperty("cwd").GetString();
                    observedVer = proc.GetProperty("envs").GetProperty("VER").GetString();
                }
                return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exited":true}}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, new TestLeaseStore(), null, "node"), http);

        var p1 = new SandboxProfileEntry("profile-v1", Image: "base", Workdir: "/workspace/v1", Egress: "allow_all",
            Env: new Dictionary<string, string> { ["VER"] = "1" });
        var p2 = new SandboxProfileEntry("profile-v2", Image: "base", Workdir: "/workspace/v2", Egress: "allow_all",
            Env: new Dictionary<string, string> { ["VER"] = "2" });

        var first = await provider.AcquireAsync("agent", "thread", p1);
        var second = await provider.AcquireAsync("agent", "thread", p2);
        Assert.Same(first.Sandbox, second.Sandbox);
        Assert.Equal("/workspace/v2", second.Sandbox.Workdir);
        Assert.Equal("profile-v2", second.Sandbox.ProfileName);

        var res = await second.Sandbox.ExecAsync(new SandboxExecRequest("echo hi"));
        Assert.Equal(0, res.ExitCode);
        Assert.Equal("/workspace/v2", observedCwd);
        Assert.Equal("2", observedVer);
    }

    [Fact]
    public async Task PauseThenDestroyWithoutPurge_RejectsRetainedHandleExecutionWithoutRecreatingSandbox()
    {
        var createCount = 0;
        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
            {
                var id = Interlocked.Increment(ref createCount);
                return JsonResponse($$"""{"sandboxID":"sbx-pd-{{id}}","envdAccessToken":"tok-{{id}}"}""");
            }
            if (captured.Uri.AbsolutePath == "/sandboxes/sbx-pd-1/pause")
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (captured.Method == HttpMethod.Delete && captured.Uri.AbsolutePath == "/sandboxes/sbx-pd-1")
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
                return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exited":true}}}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var leaseStore = new TestLeaseStore();
        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, leaseStore, null, "node"), http);
        var profile = new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all");

        var acquired = await provider.AcquireAsync("agent", "thread", profile);
        var oldTime = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(30);
        await leaseStore.SaveAsync(acquired.Lease with { CreatedAtUtc = oldTime, LastActiveUtc = oldTime });

        // 1. Idle pause removes handle from _active.
        Assert.Equal(1, await provider.ReapIdleAsync(TimeSpan.FromMinutes(5), snapshotOnIdle: true));
        Assert.Equal("snapshotted", (await leaseStore.LoadAsync("agent", "thread"))?.State);

        // 2. Non-purging destroy takes the lease-only branch and marks the lease explicitly destroyed.
        Assert.True(await provider.DestroyAsync("agent", "thread", purgeWorkspace: false));
        Assert.Equal("terminated", (await leaseStore.LoadAsync("agent", "thread"))?.State);

        // 3. Retained handle execution must be rejected without creating a replacement sandbox.
        var ex = await Assert.ThrowsAsync<SandboxException>(() => acquired.Sandbox.ExecAsync(new SandboxExecRequest("echo nope")));
        Assert.Contains("destroyed", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, createCount);
        Assert.Equal("terminated", (await leaseStore.LoadAsync("agent", "thread"))?.State);

        // 4. Fresh acquisition after explicit destroy succeeds.
        var fresh = await provider.AcquireAsync("agent", "thread", profile);
        Assert.True(fresh.Created);
        Assert.Equal("sbx-pd-2", fresh.Sandbox.SandboxId);
    }

    [Fact]
    public async Task Connect502Replacement_GatesOldHandleCommands_AndObsoleteHandleDestroyPreservesReplacementLease()
    {
        var createCount = 0;
        var secondCreateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executedOnOldAfter502 = false;
        var deletedIds = new List<string>();

        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
            {
                var id = Interlocked.Increment(ref createCount);
                if (id == 2)
                {
                    secondCreateEntered.TrySetResult();
                    await releaseSecondCreate.Task.WaitAsync(ct);
                }
                return JsonResponse($$"""{"sandboxID":"sbx-{{id}}","envdAccessToken":"tok-{{id}}"}""");
            }
            if (captured.Uri.AbsolutePath == "/v2/sandboxes/sbx-1/connect")
                return new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("bad gateway") };
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
            {
                var sbxId = Header(captured, "E2b-Sandbox-Id");
                using var frame = DecodeRequestFrame(captured.Body);
                var proc = frame.RootElement.GetProperty("process");
                if (sbxId == "sbx-1" && proc.GetProperty("cmd").GetString() == "/bin/sh")
                    executedOnOldAfter502 = true;
                return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exited":true}}}""");
            }
            if (captured.Method == HttpMethod.Delete && captured.Uri.AbsolutePath.StartsWith("/sandboxes/", StringComparison.Ordinal))
            {
                deletedIds.Add(captured.Uri.AbsolutePath["/sandboxes/".Length..]);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var leaseStore = new TestLeaseStore();
        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, leaseStore, null, "node"), http);
        var profile = new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all");

        var first = await provider.AcquireAsync("agent", "thread", profile);
        Assert.Equal("sbx-1", first.Sandbox.SandboxId);

        // Second acquire gets 502 on /connect and pauses during replacement creation.
        var reacquireTask = provider.AcquireAsync("agent", "thread", profile);
        await secondCreateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Command on old handle arriving during replacement must be gated and never hit sbx-1.
        var oldExecTask = first.Sandbox.ExecAsync(new SandboxExecRequest("echo write-old"));
        await Task.Delay(50);
        Assert.False(executedOnOldAfter502);

        releaseSecondCreate.TrySetResult();
        var replacement = await reacquireTask;
        Assert.Equal("sbx-2", replacement.Sandbox.SandboxId);

        var ex = await Assert.ThrowsAsync<SandboxException>(() => oldExecTask);
        Assert.Contains("obsolete", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(executedOnOldAfter502);

        // Destroying the retained obsolete handle must NOT delete or overwrite sbx-2's lease.
        await first.Sandbox.DestroyAsync(purgeWorkspace: true);
        await first.Sandbox.DestroyAsync(purgeWorkspace: false);
        var persisted = await leaseStore.LoadAsync("agent", "thread");
        Assert.NotNull(persisted);
        Assert.Equal("sbx-2", persisted!.SandboxId);
        Assert.Equal("running", persisted.State);
        Assert.Empty(deletedIds);
    }

    [Fact]
    public async Task PostPauseLeaseSaveFailure_ReconnectsPausedSandboxInsteadOfCreatingReplacement()
    {
        var createCount = 0;
        var connectCount = 0;
        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
            {
                var id = Interlocked.Increment(ref createCount);
                return JsonResponse($$"""{"sandboxID":"sbx-pf-{{id}}","envdAccessToken":"tok-init"}""");
            }
            if (captured.Uri.AbsolutePath == "/sandboxes/sbx-pf-1/pause")
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes/sbx-pf-1/connect")
            {
                Interlocked.Increment(ref connectCount);
                return JsonResponse("""{"sandboxID":"sbx-pf-1","envdAccessToken":"tok-reconnected"}""");
            }
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
                return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exited":true}}}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var innerStore = new TestLeaseStore();
        var failSnapshottedSave = true;
        var leaseStore = new ConditionalThrowingLeaseStore(innerStore, lease =>
            failSnapshottedSave && string.Equals(lease.State, "snapshotted", StringComparison.OrdinalIgnoreCase));

        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, leaseStore, null, "node"), http);

        var acquired = await provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all"));
        var oldTime = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(30);
        await innerStore.SaveAsync(acquired.Lease with { CreatedAtUtc = oldTime, LastActiveUtc = oldTime });

        // Remote pause succeeds, but saving snapshotted lease fails; lease remains "running".
        Assert.Equal(0, await provider.ReapIdleAsync(TimeSpan.FromMinutes(5), snapshotOnIdle: true));
        Assert.Equal("running", (await innerStore.LoadAsync("agent", "thread"))?.State);

        failSnapshottedSave = false;
        // Next command must reconnect sbx-pf-1 via /connect instead of creating sbx-pf-2.
        var res = await acquired.Sandbox.ExecAsync(new SandboxExecRequest("echo ok"));
        Assert.Equal(0, res.ExitCode);
        Assert.Equal(1, createCount);
        Assert.Equal(1, connectCount);
        Assert.Equal("sbx-pf-1", acquired.Sandbox.SandboxId);
    }

    [Fact]
    public async Task QueuedCommandDuringFailedIdlePause_ReusesOriginalSandboxWithoutReplacement()
    {
        var createCount = 0;
        var connectCount = 0;
        var pauseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
            {
                var id = Interlocked.Increment(ref createCount);
                return JsonResponse($$"""{"sandboxID":"sbx-cf-{{id}}","envdAccessToken":"tok-{{id}}"}""");
            }
            if (captured.Uri.AbsolutePath == "/sandboxes/sbx-cf-1/pause")
            {
                pauseEntered.TrySetResult();
                await releasePause.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("pause failed") };
            }
            if (captured.Uri.AbsolutePath == "/v2/sandboxes/sbx-cf-1/connect")
            {
                Interlocked.Increment(ref connectCount);
                return JsonResponse("""{"sandboxID":"sbx-cf-1","envdAccessToken":"tok-connect"}""");
            }
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
                return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exited":true}}}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var leaseStore = new TestLeaseStore();
        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, leaseStore, null, "node"), http);

        var acquired = await provider.AcquireAsync("agent", "thread",
            new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all"));
        var oldTime = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(30);
        await leaseStore.SaveAsync(acquired.Lease with { CreatedAtUtc = oldTime, LastActiveUtc = oldTime });

        var reapTask = provider.ReapIdleAsync(TimeSpan.FromMinutes(5), snapshotOnIdle: true);
        await pauseEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Command arrives while _reaped is true and queues on lifecycle lock.
        var cmdTask = acquired.Sandbox.ExecAsync(new SandboxExecRequest("echo still-alive"));
        await Task.Delay(50);
        releasePause.TrySetResult();

        Assert.Equal(0, await reapTask);
        var res = await cmdTask;
        Assert.Equal(0, res.ExitCode);
        Assert.Equal(1, createCount);
        Assert.Equal(0, connectCount);
        Assert.Equal("sbx-cf-1", acquired.Sandbox.SandboxId);
    }

    [Fact]
    public async Task SnapshotAsync_SerializesWithRecoveryAndRejectsObsoleteHandle()
    {
        var createCount = 0;
        var pauseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pausedIds = new List<string>();

        var handler = new MockHandler(async (request, ct) =>
        {
            var captured = await CaptureAsync(request, ct);
            if (captured.Uri.AbsolutePath == "/v2/sandboxes")
            {
                var id = Interlocked.Increment(ref createCount);
                return JsonResponse($$"""{"sandboxID":"sbx-{{id}}","envdAccessToken":"tok-{{id}}"}""");
            }
            if (captured.Uri.AbsolutePath.EndsWith("/pause", StringComparison.Ordinal))
            {
                var sbxId = captured.Uri.AbsolutePath["/sandboxes/".Length..^"/pause".Length];
                lock (pausedIds) pausedIds.Add(sbxId);
                if (sbxId == "sbx-1")
                {
                    pauseEntered.TrySetResult();
                    await releasePause.Task.WaitAsync(ct);
                }
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (captured.Uri.AbsolutePath == "/v2/sandboxes/sbx-1/connect")
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("gone") };
            if (captured.Uri.AbsolutePath == "/v2/sandboxes/sbx-2/connect")
                return JsonResponse("""{"sandboxID":"sbx-2","envdAccessToken":"tok-2"}""");
            if (captured.Uri.AbsolutePath == "/process.Process/Start")
            {
                var sbxId = Header(captured, "E2b-Sandbox-Id");
                using var frame = DecodeRequestFrame(captured.Body);
                if (sbxId == "sbx-1" && frame.RootElement.GetProperty("process").GetProperty("cmd").GetString() == "/bin/sh")
                    return new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("bad gateway") };
                return ProcessResponse("""{"event":{"start":{"pid":1}}}""", """{"event":{"end":{"exited":true}}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var leaseStore = new TestLeaseStore();
        await using var provider = new E2BSandboxProvider(new SandboxProviderContext(
            new SandboxBindingEntry("e2b", Options: new Dictionary<string, string> { ["api_key"] = "key" }),
            null, leaseStore, null, "node"), http);
        var profile = new SandboxProfileEntry("profile", Image: "base", Egress: "allow_all");

        var acquired = await provider.AcquireAsync("agent", "thread", profile);
        var snapTask = acquired.Sandbox.SnapshotAsync();
        await pauseEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 502 recovery must wait for SnapshotAsync's lifecycle lock so sbx-2 is not marked snapshotted.
        var execTask = acquired.Sandbox.ExecAsync(new SandboxExecRequest("echo recover"));
        await Task.Delay(50);
        releasePause.TrySetResult();

        var snapLease = await snapTask;
        Assert.Equal("sbx-1", snapLease.SandboxId);
        Assert.Equal("snapshotted", snapLease.State);

        var execRes = await execTask;
        Assert.Equal(0, execRes.ExitCode);
        Assert.Equal("sbx-2", acquired.Sandbox.SandboxId);
        var persisted = await leaseStore.LoadAsync("agent", "thread");
        Assert.Equal("sbx-2", persisted?.SandboxId);
        Assert.Equal("running", persisted?.State);

        // An obsolete handle (replaced via AcquireAsync) cannot snapshot or overwrite the replacement lease.
        var oldHandle = acquired.Sandbox;
        await leaseStore.SaveAsync(persisted! with { SandboxId = "sbx-3" });
        var ex = await Assert.ThrowsAsync<SandboxException>(() => oldHandle.SnapshotAsync());
        Assert.Contains("obsolete", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["sbx-1"], pausedIds);

        // Reaping and reconnecting the same sandbox publishes a new handle; the old one would save outdated lease data.
        await leaseStore.SaveAsync(persisted! with { LastActiveUtc = DateTimeOffset.UtcNow.AddHours(-2) });
        await Task.Delay(20);
        Assert.Equal(1, await provider.ReapIdleAsync(TimeSpan.Zero, snapshotOnIdle: true));
        var reconnected = await provider.AcquireAsync("agent", "thread", profile);
        Assert.Equal("sbx-2", reconnected.Sandbox.SandboxId);
        Assert.NotSame(oldHandle, reconnected.Sandbox);
        await Assert.ThrowsAsync<SandboxException>(() => oldHandle.SnapshotAsync());
        Assert.Equal("running", (await leaseStore.LoadAsync("agent", "thread"))?.State);
    }

    private sealed class ConditionalThrowingLeaseStore(ISandboxLeaseStore inner, Func<SandboxLeaseRef, bool> shouldThrow) : ISandboxLeaseStore
    {
        public string BackendDescription => inner.BackendDescription;
        public Task<SandboxLeaseRef?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default)
            => inner.LoadAsync(agentName, threadKey, ct);
        public Task SaveAsync(SandboxLeaseRef lease, CancellationToken ct = default)
            => shouldThrow(lease) ? throw new InvalidOperationException("save failed") : inner.SaveAsync(lease, ct);
        public Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default)
            => inner.DeleteAsync(agentName, threadKey, ct);
        public Task<IReadOnlyList<SandboxLeaseRef>> ListAsync(string? agentName = null, CancellationToken ct = default)
            => inner.ListAsync(agentName, ct);
    }

    private sealed class ThrowingSaveLeaseStore : ISandboxLeaseStore
    {
        public string BackendDescription => "throwing-test";
        public Task<SandboxLeaseRef?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default)
            => Task.FromResult<SandboxLeaseRef?>(null);
        public Task SaveAsync(SandboxLeaseRef lease, CancellationToken ct = default)
            => throw new InvalidOperationException("lease save failed");
        public Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task<IReadOnlyList<SandboxLeaseRef>> ListAsync(string? agentName = null, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SandboxLeaseRef>>([]);
    }
}
