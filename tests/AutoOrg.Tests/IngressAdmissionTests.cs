using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Server;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>Phase-1 synchronous admission control: `[ingress] max_inflight` and `max_waiters_per_key`.</summary>
public sealed class IngressAdmissionTests
{
    private const string KeyCapSource = """
        org KeyCapOrg version "1.0.0" {
          msg Work(id: Id)
          msg Kick(id: Id)
          tool SlowApi {
            effect: read_only
            op wait(id: Id) -> Str
          }
          actor Slow keyed_by(id: Id) {
            state { done: Int = 0 }
            on w: Work from Client | Front {
              let ok = call SlowApi.wait(w.id)
              done = done + 1
            }
          }
          actor Front keyed_by(id: Id) {
            state { kicks: Int = 0 }
            on k: Kick from Client {
              kicks = kicks + 1
              emit Work(k.id) -> Slow
            }
          }
        }
        """;

    private const string ThreadCapSource = """
        org ThreadCapOrg version "1.0.0" {
          msg Ask(topic: Str)
          role Ops { sla: 1h on_timeout -> expire }
          agent Helper thread_by(topic) {
            harness { model: tier("m"), max_turns: 2 }
            memory_groups: []
            tools: []
            decisions: []
            receives: [Ask]
            emits: []
            escalates_to: Ops
            directive: "answer"
          }
        }
        """;

    private static OrgBundle Bundle(string source)
        => OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));

    private static OrgRuntimeConfig Config(IngressBindingEntry? ingress = null) => new(
        new Dictionary<string, ModelTierBinding> { ["m"] = new("fake") },
        new Dictionary<string, DecisionTierBinding>(),
        IngressBinding: ingress);

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task Eventually(Func<bool> condition, string what)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition(), $"timed out waiting for {what}");
    }

    private static Dictionary<string, object?> Id(string id) => new() { ["id"] = id };

    private sealed class BlockingTool : IOrgToolAdapter
    {
        private int _entered;
        public string ToolName => "SlowApi";
        public int Entered => Volatile.Read(ref _entered);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _entered);
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            return "OK";
        }
    }

    /// <summary>An HTTP tool endpoint that holds every call until released, for `[tools.SlowApi] backend = "http"`.</summary>
    private sealed class BlockingHttpTool : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;
        private int _entered;
        public string Url { get; }
        public int Entered => Volatile.Read(ref _entered);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public BlockingHttpTool()
        {
            Url = $"http://127.0.0.1:{GetFreePort()}/";
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { break; }
                    _ = Task.Run(async () =>
                    {
                        Interlocked.Increment(ref _entered);
                        await Release.Task.WaitAsync(TimeSpan.FromSeconds(20));
                        var bytes = Encoding.UTF8.GetBytes("""{"result":"OK"}""");
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(bytes);
                        ctx.Response.Close();
                    });
                }
            });
        }

        public string Bindings(string extra = "") => $"""
            {extra}
            [tools.SlowApi]
            backend = "http"
            url = "{Url.TrimEnd('/')}"
            timeout_sec = 30
            """;

        public async ValueTask DisposeAsync()
        {
            Release.TrySetResult();
            try { _listener.Stop(); _listener.Close(); } catch { }
            try { await _loop; } catch { }
        }
    }

    private sealed class BlockingChatClient : IChatClient
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
                yield return update;
        }
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static async Task AssertBackpressure(HttpResponseMessage resp, string code)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, resp.StatusCode);
        Assert.True(resp.Headers.RetryAfter?.Delta?.TotalSeconds is >= 1 and <= 300, $"Retry-After: {resp.Headers.RetryAfter}");
        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
        Assert.False(doc.GetProperty("ok").GetBoolean());
        Assert.Equal(code, doc.GetProperty("code").GetString());
    }

    [Fact]
    public void IngressBindings_ParseValidate_AndAreNotAProviderBag()
    {
        var parsed = OrgBindingsLoader.Parse("""
            [ingress]
            max_inflight = 64
            max_waiters_per_key = 4
            """);
        Assert.Equal(new IngressBindingEntry(64, 4), parsed.Ingress);
        Assert.False(parsed.Providers.ContainsKey("ingress"));

        Assert.Null(OrgBindingsLoader.Parse("[server]\nadmin_role = \"ops\"").Ingress);
        Assert.Equal(new IngressBindingEntry(), OrgBindingsLoader.Parse("[ingress]").Ingress);

        foreach (var bad in new[] { "max_inflight = -1", "max_inflight = 1.5", "max_inflight = \"2\"", "max_waiters_per_key = -3", "inbox = \"sometimes\"" })
            Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse($"[ingress]\n{bad}"));
    }

    [Fact]
    public void RetryAfter_IsTheClampedEwmaFormula()
    {
        Assert.Equal(1, IngressAdmissionController.ComputeRetryAfterSeconds(null));
        Assert.Equal(1, IngressAdmissionController.ComputeRetryAfterSeconds(0.2));
        Assert.Equal(3, IngressAdmissionController.ComputeRetryAfterSeconds(2.3));
        Assert.Equal(7, IngressAdmissionController.ComputeRetryAfterSeconds(2.3, waiters: 3));
        Assert.Equal(300, IngressAdmissionController.ComputeRetryAfterSeconds(500));
    }

    [Fact]
    public void Admission_CapsInflight_AndPublishesMetrics()
    {
        var orgName = $"MetricsOrg-{Guid.NewGuid():N}";
        var measurements = new ConcurrentBag<(string Name, long Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (inst, l) => { if (inst.Meter.Name == OrgTelemetry.MeterName) l.EnableMeasurementEvents(inst); };
        void Record(Instrument inst, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
        {
            var d = new Dictionary<string, object?>();
            foreach (var t in tags) d[t.Key] = t.Value;
            if (Equals(d.GetValueOrDefault("org.name"), orgName)) measurements.Add((inst.Name, value, d));
        }
        listener.SetMeasurementEventCallback<long>(Record);
        listener.SetMeasurementEventCallback<int>((inst, v, tags, state) => Record(inst, v, tags, state));
        listener.Start();

        var admission = new IngressAdmissionController(orgName, new IngressBindingEntry(MaxInflight: 1));
        var lease = admission.Admit();
        var ex = Assert.Throws<IngressBackpressureException>(() => admission.Admit());
        Assert.Equal(IngressBackpressureException.IngressSaturated, ex.Code);
        Assert.Equal(1, ex.RetryAfterSeconds);
        lease.Dispose();
        lease.Dispose();
        Assert.Equal(0, admission.Inflight);
        admission.Admit().Dispose();

        using (admission.EnterKeyWait("Slow:k", lockBusy: true))
        {
            listener.RecordObservableInstruments();
            Assert.Contains(measurements, m => m.Name == "aorg.ingress.sync_waiters" && m.Value == 1);
        }

        Assert.Equal(2, measurements.Where(m => m.Name == "aorg.ingress.admitted").Sum(m => m.Value));
        Assert.Contains(measurements, m => m.Name == "aorg.ingress.rejected" && Equals(m.Tags["reason"], "ingress_saturated"));
        Assert.Equal(0, measurements.Where(m => m.Name == "aorg.ingress.inflight").Sum(m => m.Value));

        var unbounded = new IngressAdmissionController(orgName);
        var leases = Enumerable.Range(0, 50).Select(_ => unbounded.Admit()).ToList();
        Assert.Equal(50, unbounded.Inflight);
        Assert.Null(unbounded.EnterKeyWait("Slow:k", lockBusy: false));
        leases.ForEach(l => l.Dispose());
    }

    [Fact]
    public async Task KeyCap_ShedsIngressRootsWaitingOnABusyActorKey_ButNeverInternalEmitsOrNonIngressSubmits()
    {
        var tool = new BlockingTool();
        await using var engine = new OrgFabricEngine(Bundle(KeyCapSource), ProofPolicy.DevBfs,
            Config(new IngressBindingEntry(MaxWaitersPerKey: 1)), [tool], new AutoRespondRoleTaskHandler());

        var holder = engine.SubmitExternalAsync("c-a", "Client", "Slow", "Work", Id("K"), ingressRoot: true);
        await Eventually(() => tool.Entered == 1, "the first turn to hold the key");
        var waiter = engine.SubmitExternalAsync("c-b", "Client", "Slow", "Work", Id("K"), ingressRoot: true);
        await Eventually(() => engine.IngressAdmission.SyncWaiters == 1, "one queued ingress root");

        var shed = await Assert.ThrowsAsync<IngressBackpressureException>(() =>
            engine.SubmitExternalAsync("c-c", "Client", "Slow", "Work", Id("K"), ingressRoot: true));
        Assert.Equal(IngressBackpressureException.KeySaturated, shed.Code);
        Assert.InRange(shed.RetryAfterSeconds, 1, 300);

        var internalSubmit = engine.SubmitExternalAsync("c-d", "Client", "Slow", "Work", Id("K"));
        var cascade = engine.SubmitExternalAsync("c-e", "Client", "Front", "Kick", Id("K"), ingressRoot: true);
        await Eventually(() => engine.GetActorState("Front", "K") is not null, "Front to commit and emit");
        await Task.Delay(100);
        Assert.False(internalSubmit.IsCompleted);
        Assert.False(cascade.IsCompleted);
        Assert.Equal(1, engine.IngressAdmission.SyncWaiters);

        tool.Release.TrySetResult();
        await Task.WhenAll(holder, waiter, internalSubmit, cascade).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(4, engine.GetActorState("Slow", "K")!["done"]);
        Assert.Equal(0, engine.IngressAdmission.SyncWaiters);
    }

    [Fact]
    public async Task Defaults_NeverShed_ConcurrentIngressRootsOnOneKey()
    {
        var tool = new BlockingTool();
        await using var engine = new OrgFabricEngine(Bundle(KeyCapSource), ProofPolicy.DevBfs, Config(), [tool], new AutoRespondRoleTaskHandler());
        Assert.Equal(0, engine.IngressAdmission.MaxInflight);
        Assert.Equal(0, engine.IngressAdmission.MaxWaitersPerKey);

        var first = engine.SubmitExternalAsync("c-0", "Client", "Slow", "Work", Id("K"), ingressRoot: true);
        await Eventually(() => tool.Entered == 1, "the first turn to hold the key");
        var rest = Enumerable.Range(1, 5).Select(i => engine.SubmitExternalAsync($"c-{i}", "Client", "Slow", "Work", Id("K"), ingressRoot: true)).ToList();
        await Eventually(() => engine.IngressAdmission.SyncWaiters == 5, "five queued roots");
        tool.Release.TrySetResult();
        await Task.WhenAll(rest.Append(first)).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(6, engine.GetActorState("Slow", "K")!["done"]);
    }

    [Fact]
    public async Task KeyCap_ShedsIngressRootsWaitingOnABusyThreadByAgentThread()
    {
        var chat = new BlockingChatClient();
        await using var engine = new OrgFabricEngine(Bundle(ThreadCapSource), ProofPolicy.DevBfs,
            Config(new IngressBindingEntry(MaxWaitersPerKey: 1)), [], new AutoRespondRoleTaskHandler());
        engine.RegisterExternalAgent("Helper", shell => new ChatClientAgent(chat, instructions: shell.CompiledInstructions, name: shell.AgentName));
        Dictionary<string, object?> Topic(string t) => new() { ["topic"] = t };

        var holder = engine.SubmitExternalAsync("t-a", "User", "Helper", "Ask", Topic("T1"), ingressRoot: true);
        await Eventually(() => chat.Calls == 1, "the first run to hold the thread");
        var waiter = engine.SubmitExternalAsync("t-b", "User", "Helper", "Ask", Topic("T1"), ingressRoot: true);
        await Eventually(() => engine.IngressAdmission.SyncWaiters == 1, "one queued ingress root");

        var shed = await Assert.ThrowsAsync<IngressBackpressureException>(() =>
            engine.SubmitExternalAsync("t-c", "User", "Helper", "Ask", Topic("T1"), ingressRoot: true));
        Assert.Equal(IngressBackpressureException.KeySaturated, shed.Code);
        Assert.Equal(1, chat.Calls);

        var otherThread = engine.SubmitExternalAsync("t-d", "User", "Helper", "Ask", Topic("T2"), ingressRoot: true);
        var internalSubmit = engine.SubmitExternalAsync("t-e", "User", "Helper", "Ask", Topic("T1"));
        await Eventually(() => chat.Calls == 2, "the other thread to run");

        chat.Release.TrySetResult();
        await Task.WhenAll(holder, waiter, otherThread, internalSubmit).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, engine.IngressAdmission.SyncWaiters);
    }

    [Fact]
    public async Task ClusterForwarder_SeesTheIngressRootFlag_OnlyForTheRoot()
    {
        await using var engine = new OrgFabricEngine(Bundle(KeyCapSource), ProofPolicy.DevBfs, Config(), [new BlockingTool()], new AutoRespondRoleTaskHandler());
        var seen = new ConcurrentQueue<(string Actor, bool Root)>();
        engine.ClusterActorForwarder = (actor, _, _, _, _) =>
        {
            seen.Enqueue((actor, engine.IsForwardingIngressRoot));
            return Task.FromResult(actor == "Slow");
        };
        await engine.SubmitExternalAsync("f-1", "Client", "Front", "Kick", Id("K"), ingressRoot: true);
        await engine.SubmitExternalAsync("f-2", "Client", "Front", "Kick", Id("K2"));
        Assert.Equal([("Front", true), ("Slow", false), ("Front", false), ("Slow", false)], seen.ToArray());
    }

    [Fact]
    public async Task ClusterRouter_SurfacesAnOwner429_AsBackpressure()
    {
        var peerPort = GetFreePort();
        using var peer = new HttpListener();
        peer.Prefixes.Add($"http://127.0.0.1:{peerPort}/");
        peer.Start();
        string? forwardedBody = null;
        _ = Task.Run(async () =>
        {
            var ctx = await peer.GetContextAsync();
            using (var reader = new StreamReader(ctx.Request.InputStream)) forwardedBody = await reader.ReadToEndAsync();
            ctx.Response.StatusCode = 429;
            ctx.Response.Headers["Retry-After"] = "7";
            var bytes = Encoding.UTF8.GetBytes("""{"ok":false,"code":"key_saturated","error":"busy key"}""");
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        });
        var ring = new[] { new ClusterPeer("self", "http://127.0.0.1:1"), new ClusterPeer("owner", $"http://127.0.0.1:{peerPort}") };
        var key = Enumerable.Range(0, 200).Select(i => $"k{i}").First(k => OrgClusterRouter.PickOwner("Slow", k, ring).PeerId == "owner");
        var router = new OrgClusterRouter("self", "http://127.0.0.1:1", staticPeers: ring);

        var ex = await Assert.ThrowsAsync<IngressBackpressureException>(() => router.RouteOrForwardAsync(
            "Slow", key, new OrgEnvelope("e1", "c1", "Client", "Slow", "Work", new Dictionary<string, object?> { ["id"] = key }), "self", ingressRoot: true));
        Assert.Equal(IngressBackpressureException.KeySaturated, ex.Code);
        Assert.Equal(7, ex.RetryAfterSeconds);
        Assert.True(JsonDocument.Parse(forwardedBody!).RootElement.GetProperty("ingressRoot").GetBoolean());
    }

    [Fact]
    public async Task ApplianceFabric_429sWhenInflightIsSaturated_AfterTargetChecks_AndReportsHealth()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-adm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var specPath = Path.Combine(tmpDir, "org.aorg");
            await File.WriteAllTextAsync(specPath, KeyCapSource);
            var tomlPath = Path.Combine(tmpDir, "aorg.toml");
            await File.WriteAllTextAsync(tomlPath, "[ingress]\ninbox = \"off\"\nmax_inflight = 1\nmax_waiters_per_key = 2\n");
            var port = GetFreePort();
            await using var srv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = tomlPath, MockTools = true, BindHost = "127.0.0.1", Port = port
            });
            await srv.App.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            var body = new { sender = "Client", correlationId = "C1", payload = new { id = "K1" } };

            var lease = srv.Engine!.IngressAdmission.Admit();
            var health = JsonDocument.Parse(await http.GetStringAsync("/healthz")).RootElement.GetProperty("ingress");
            Assert.Equal(1, health.GetProperty("inflight").GetInt32());
            Assert.Equal(1, health.GetProperty("maxInflight").GetInt32());
            Assert.Equal(2, health.GetProperty("maxWaitersPerKey").GetInt32());

            Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync("/v1/ingress/Nope/Work", Json(body))).StatusCode);
            var shed = await http.PostAsync("/v1/ingress/Front/Kick", Json(body));
            await AssertBackpressure(shed, "ingress_saturated");
            Assert.Equal("C1", JsonDocument.Parse(await shed.Content.ReadAsStringAsync()).RootElement.GetProperty("correlationId").GetString());
            Assert.Null(srv.Engine.GetActorState("Front", "K1"));

            lease.Dispose();
            (await http.PostAsync("/v1/ingress/Front/Kick", Json(body))).EnsureSuccessStatusCode();
            Assert.Equal(1, srv.Engine.GetActorState("Front", "K1")!["kicks"]);
            Assert.Equal(0, JsonDocument.Parse(await http.GetStringAsync("/healthz")).RootElement.GetProperty("ingress").GetProperty("inflight").GetInt32());
            await srv.App.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ApplianceFabric_429sKeySaturated_ForABusyActorKey()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-adm-key-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        await using var tool = new BlockingHttpTool();
        try
        {
            var specPath = Path.Combine(tmpDir, "org.aorg");
            await File.WriteAllTextAsync(specPath, KeyCapSource);
            var tomlPath = Path.Combine(tmpDir, "aorg.toml");
            await File.WriteAllTextAsync(tomlPath, tool.Bindings("[ingress]\ninbox = \"off\"\nmax_waiters_per_key = 1"));
            var port = GetFreePort();
            await using var srv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = tomlPath, BindHost = "127.0.0.1", Port = port
            });
            await srv.App.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(30) };
            object Work(string corr) => new { sender = "Client", correlationId = corr, payload = new { id = "K" } };

            var holder = http.PostAsync("/v1/ingress/Slow/Work", Json(Work("a")));
            await Eventually(() => tool.Entered == 1, "the first turn to hold the key");
            var waiter = http.PostAsync("/v1/ingress/Slow/Work", Json(Work("b")));
            await Eventually(() => srv.Engine!.IngressAdmission.SyncWaiters == 1, "one queued ingress root");
            await AssertBackpressure(await http.PostAsync("/v1/ingress/Slow/Work", Json(Work("c"))), "key_saturated");

            var cascade = http.PostAsync("/v1/ingress/Front/Kick", Json(Work("d")));
            await Eventually(() => srv.Engine!.GetActorState("Front", "K") is not null, "Front to commit and emit");

            tool.Release.TrySetResult();
            foreach (var resp in await Task.WhenAll(holder, waiter, cascade))
                resp.EnsureSuccessStatusCode();
            Assert.Equal(3, srv.Engine!.GetActorState("Slow", "K")!["done"]);
            await srv.App.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Rendezvous_OwnerKeyCap429_SurfacesAs429AtTheIngressPod()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-adm-rdv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        await using var tool = new BlockingHttpTool();
        try
        {
            var specPath = Path.Combine(tmpDir, "org.aorg");
            await File.WriteAllTextAsync(specPath, KeyCapSource);
            var tomlPath = Path.Combine(tmpDir, "aorg.toml");
            await File.WriteAllTextAsync(tomlPath, tool.Bindings("[ingress]\ninbox = \"off\"\nmax_waiters_per_key = 1"));
            var p1 = GetFreePort();
            var p2 = GetFreePort();
            var ring = new[] { new ClusterPeer("node-1", $"http://127.0.0.1:{p1}"), new ClusterPeer("node-2", $"http://127.0.0.1:{p2}") };
            await using var node1 = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = tomlPath, ClusterMode = "rendezvous",
                BindHost = "127.0.0.1", Port = p1, PodIp = "node-1", PodName = "node-1", StaticPeers = ring
            });
            await using var node2 = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = tomlPath, ClusterMode = "rendezvous",
                BindHost = "127.0.0.1", Port = p2, PodIp = "node-2", PodName = "node-2", StaticPeers = ring
            });
            await node1.App.StartAsync();
            await node2.App.StartAsync();
            var key = Enumerable.Range(1, 200).Select(i => $"k-{i}").First(k => OrgClusterRouter.PickOwner("Slow", k, ring).PeerId == "node-2");
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{p1}"), Timeout = TimeSpan.FromSeconds(30) };
            object Work(string corr) => new { sender = "Client", correlationId = corr, payload = new { id = key } };

            var holder = http.PostAsync("/v1/ingress/Slow/Work", Json(Work("a")));
            await Eventually(() => tool.Entered == 1, "the owner turn to hold the key");
            var waiter = http.PostAsync("/v1/ingress/Slow/Work", Json(Work("b")));
            await Eventually(() => node2.Engine!.IngressAdmission.SyncWaiters == 1, "one queued root on the owner");
            Assert.Equal(0, node1.Engine!.IngressAdmission.SyncWaiters);

            await AssertBackpressure(await http.PostAsync("/v1/ingress/Slow/Work", Json(Work("c"))), "key_saturated");

            tool.Release.TrySetResult();
            foreach (var resp in await Task.WhenAll(holder, waiter))
                resp.EnsureSuccessStatusCode();
            Assert.Equal(2, node2.Engine!.GetActorState("Slow", key)!["done"]);
            await node1.App.StopAsync();
            await node2.App.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ControlPlane_429sPerMountedOrg_UsesHostLimits_AndRejectsDeployedIngressBindings()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-adm-cp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        await using var tool = new BlockingHttpTool();
        try
        {
            var tomlPath = Path.Combine(tmpDir, "server.toml");
            await File.WriteAllTextAsync(tomlPath, tool.Bindings("[ingress]\ninbox = \"off\"\nmax_inflight = 1"));
            var port = GetFreePort();
            await using var srv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                Mode = "api", BindingsPath = tomlPath, BindHost = "127.0.0.1", Port = port
            });
            await srv.App.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(30) };
            (await http.PostAsync("/v1/orgs/kc/deploy", Json(new { aorgSource = KeyCapSource }))).EnsureSuccessStatusCode();
            Assert.False((await http.PostAsync("/v1/orgs/bad/deploy", Json(new { aorgSource = KeyCapSource, bindingsToml = "[ingress]\nmax_inflight = 0" }))).IsSuccessStatusCode);

            object Work(string id) => new { sender = "Client", payload = new { id } };
            var holder = http.PostAsync("/v1/orgs/kc/ingress/Slow/Work", Json(Work("K1")));
            await Eventually(() => tool.Entered == 1, "the first request to be in flight");
            var health = JsonDocument.Parse(await http.GetStringAsync("/healthz")).RootElement.GetProperty("ingress");
            Assert.Equal(1, health.GetProperty("inflight").GetInt32());
            Assert.Equal(1, health.GetProperty("maxInflight").GetInt32());

            Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync("/v1/orgs/kc/ingress/Nope/Work", Json(Work("K2")))).StatusCode);
            var shed = await http.PostAsync("/v1/orgs/kc/ingress/Slow/Work", Json(Work("K2")));
            await AssertBackpressure(shed, "ingress_saturated");
            Assert.Equal("kc", JsonDocument.Parse(await shed.Content.ReadAsStringAsync()).RootElement.GetProperty("orgId").GetString());

            tool.Release.TrySetResult();
            (await holder).EnsureSuccessStatusCode();
            (await http.PostAsync("/v1/orgs/kc/ingress/Slow/Work", Json(Work("K2")))).EnsureSuccessStatusCode();
            await srv.App.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task StandaloneHost_429sOnInflightAndKeyCaps_AndHoldsTheLeaseUntilTheSubmitEnds()
    {
        var tool = new BlockingTool();
        await using var engine = new OrgFabricEngine(Bundle(KeyCapSource), ProofPolicy.DevBfs,
            Config(new IngressBindingEntry(MaxInflight: 3, MaxWaitersPerKey: 1)), [tool], new AutoRespondRoleTaskHandler());
        var port = GetFreePort();
        await using var host = new OrgHttpIngressHost(engine, port, inboxBinding: new IngressBindingEntry(Inbox: "off"));
        host.Start();
        using var http = new HttpClient();

        Task<HttpResponseMessage> Post(string target, string msgType, string id)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"{host.BaseUrl}/ingress/{target}/{msgType}")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { id }), Encoding.UTF8, "application/json")
            };
            req.Headers.Add("X-Sender", "Client");
            return http.SendAsync(req);
        }

        Assert.Equal(HttpStatusCode.Accepted, (await Post("Slow", "Work", "K")).StatusCode);
        await Eventually(() => tool.Entered == 1, "the first turn to hold the key");
        Assert.Equal(HttpStatusCode.Accepted, (await Post("Slow", "Work", "K")).StatusCode);
        await Eventually(() => engine.IngressAdmission.SyncWaiters == 1, "one queued ingress root");
        Assert.Equal(2, engine.IngressAdmission.Inflight);

        await AssertBackpressure(await Post("Slow", "Work", "K"), "key_saturated");
        Assert.Equal(HttpStatusCode.Accepted, (await Post("Slow", "Work", "K2")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Post("Nope", "Work", "K3")).StatusCode);
        await AssertBackpressure(await Post("Slow", "Work", "K3"), "ingress_saturated");

        tool.Release.TrySetResult();
        await Eventually(() => engine.IngressAdmission.Inflight == 0, "every lease to be released");
        Assert.Equal(2, engine.GetActorState("Slow", "K")!["done"]);
        Assert.Equal(1, engine.GetActorState("Slow", "K2")!["done"]);
    }
}
