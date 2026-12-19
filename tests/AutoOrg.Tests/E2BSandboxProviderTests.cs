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
                using var start = DecodeRequestFrame(captured.Body);
                var cmd = start.RootElement.GetProperty("process").GetProperty("cmd").GetString();
                return cmd == "/bin/mkdir"
                    ? ProcessResponse(
                        """{"event":{"start":{"pid":1}}}""",
                        """{"event":{"end":{"exit_code":1,"exited":true,"status":"failed"}}}""")
                    : ProcessResponse("""{"event":{"end":{"exit_code":0}}}""");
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
        Assert.Equal(["0.0.0.0/0", "::/0"],
            network.GetProperty("denyOut").EnumerateArray().Select(e => e.GetString()!).ToArray());
        var envVars = body.RootElement.GetProperty("envVars");
        Assert.Equal("https://aorg:aorg_px_tok123@proxy.example.test:8888", envVars.GetProperty("HTTP_PROXY").GetString());
        Assert.False(envVars.TryGetProperty("SECRET_ENV", out _));
        Assert.Contains(processCmds, c => c.Contains("/tmp/.aorg-proxy-ca-bundle.pem", StringComparison.Ordinal));
    }
}
