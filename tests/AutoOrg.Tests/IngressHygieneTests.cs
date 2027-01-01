using System.Diagnostics;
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

public sealed class IngressHygieneTests
{
    private const string EchoSource = """
        org HygieneOrg version "1.0.0"
          msg Ping(id: Id)
          msg Pong(id: Id)
          actor Echo[id: Id] {
            state { hits: Int = 0 }
            on p: Ping from Client {
              hits = hits + 1
              emit Pong(p.id) -> External
            }
          }
          verify P {
            bounds { Id: {"1"} max_mailboxes: 2 max_agent_steps: 0 }
            input Client: Ping -> Echo
            invariant NonNeg: forall e in Echo: e.hits >= 0
          }
        """;

    private static OrgBundle Bundle(string source)
        => OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));

    private static OrgRuntimeConfig EmptyConfig => new(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());

    private static HttpRequestMessage Signed(string path, string body, string secret, string ts, string sender = "Client", string? correlationId = null, string? idempotencyKey = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        req.Headers.Add("X-AutoOrg-Timestamp", ts);
        req.Headers.Add("X-AutoOrg-Signature", SignedRoleTaskVerifier.ComputeIngressSignature(
            secret, "POST", path, sender, correlationId, idempotencyKey, ts, Encoding.UTF8.GetBytes(body)));
        return req;
    }

    private static string NowTs() => DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();

    [Fact]
    public void DeriveIngressEnvelopeId_MatchesTheSharedGoldenVectors()
    {
        Assert.Equal("ing_b8e858a28ee8651c04ef96f7114270bd", SignedRoleTaskVerifier.DeriveIngressEnvelopeId(
            "Acme", "post", "/v1/ingress/Intake/Submit", "Partner", null, "1700000000",
            Encoding.UTF8.GetBytes("""{"payload":{"id":"k-1"}}""")));
        Assert.Equal("ing_d0d87270be62f1d7a59baa16d8337b2b", SignedRoleTaskVerifier.DeriveIngressEnvelopeId(
            "org-über", "POST", "/v1/orgs/org-über/ingress/Intake/Submit", "Grüße", "corr-7", "1700000123",
            Encoding.UTF8.GetBytes("""{"payload":{"note":"hé"}}""")));
    }

    [Fact]
    public void ValidateTarget_RejectsExternalAndUnknownTargets()
    {
        var spec = AorgParser.Parse(EchoSource);
        Assert.True(ExternalIngressGuard.ValidateTarget(spec, "Echo", out _));
        Assert.False(ExternalIngressGuard.ValidateTarget(spec, "External", out var extErr));
        Assert.Contains("External", extErr);
        Assert.False(ExternalIngressGuard.ValidateTarget(spec, "Nope", out var unkErr));
        Assert.Contains("Nope", unkErr);
    }

    [Fact]
    public async Task ApplianceIngressRejectsInvalidEnumAndEmptyIdentifiers()
    {
        var tmpDir = Directory.CreateTempSubdirectory("aorg-ingress-types-");
        try
        {
            var specPath = Path.Combine(tmpDir.FullName, "org.aorg");
            await File.WriteAllTextAsync(specPath, EchoSource.Replace("msg Ping(id: Id)",
                "enum Priority { Low, High }\n  msg Ping(id: Id, priority: Priority)"));
            var tomlPath = Path.Combine(tmpDir.FullName, "aorg.toml");
            const string secret = "test-ingress";
            await File.WriteAllTextAsync(tomlPath, $"[server]\ningress_hmac_secret = \"{secret}\"");
            var port = GetFreePort();
            await using var srv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = tomlPath, BindHost = "127.0.0.1", Port = port
            });
            await srv.App.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            foreach (var (id, priority) in new[] { ("K", "low"), ("K", "Other"), ("", "Low"), (null, "High") })
            {
                var body = JsonSerializer.Serialize(new { sender = "Client", payload = new { id, priority } });
                using var req = Signed("/v1/ingress/Echo/Ping", body, secret, NowTs());
                using var resp = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
                Assert.Contains("invalid_payload", await resp.Content.ReadAsStringAsync());
            }
            await srv.App.StopAsync();
        }
        finally { tmpDir.Delete(recursive: true); }
    }

    [Fact]
    public async Task ApplianceIngress_404sUnknownAndExternalTargets_AndDedupsAKeylessSignedReplay()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-hygiene-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            const string secret = "hygiene-ingress-secret";
            var specPath = Path.Combine(tmpDir, "org.aorg");
            await File.WriteAllTextAsync(specPath, EchoSource);
            var tomlPath = Path.Combine(tmpDir, "aorg.toml");
            await File.WriteAllTextAsync(tomlPath, $"""
                [server]
                ingress_hmac_secret = "{secret}"
                """);

            var port = GetFreePort();
            await using var srv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = tomlPath, BindHost = "127.0.0.1", Port = port
            });
            await srv.App.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            const string body = """{"sender":"Client","payload":{"id":"K1"}}""";
            foreach (var target in new[] { "Nope", "External" })
            {
                using var req = Signed($"/v1/ingress/{target}/Ping", body, secret, NowTs());
                var resp = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
                Assert.False(JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.GetProperty("ok").GetBoolean());
            }

            var ts = NowTs();
            var expected = SignedRoleTaskVerifier.DeriveIngressEnvelopeId(
                "HygieneOrg", "POST", "/v1/ingress/Echo/Ping", "Client", "", ts, Encoding.UTF8.GetBytes(body));
            for (var i = 0; i < 2; i++)
            {
                using var req = Signed("/v1/ingress/Echo/Ping", body, secret, ts);
                var resp = await http.SendAsync(req);
                resp.EnsureSuccessStatusCode();
                Assert.Equal(expected, JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.GetProperty("envelopeId").GetString());
            }
            var state = JsonDocument.Parse(await http.GetStringAsync("/v1/state/Echo/K1")).RootElement;
            Assert.Equal(1, state.GetProperty("fields").GetProperty("hits").GetInt32());

            await srv.App.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ControlPlane_IgnoresPublicReceiverCommitOnly_HonorsItOnThePeerHop_And_RejectsBadTargets()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-hygiene-cp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            const string secret = "hygiene-cp-ingress-secret";
            const string clusterSecret = "hygiene-cluster-secret";
            var tomlPath = Path.Combine(tmpDir, "server.toml");
            await File.WriteAllTextAsync(tomlPath, $"""
                [server]
                ingress_hmac_secret = "{secret}"
                """);
            var port = GetFreePort();
            await using var srv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                Mode = "api", BindingsPath = tomlPath, ClusterMode = "rendezvous", ClusterSecret = clusterSecret,
                BindHost = "127.0.0.1", Port = port, PodIp = "cp-1", PodName = "cp-1",
                StaticPeers = [new ClusterPeer("cp-1", $"http://127.0.0.1:{port}")]
            });
            await srv.App.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            (await http.PostAsync("/v1/orgs/hyg/deploy", new StringContent(
                JsonSerializer.Serialize(new { aorgSource = EchoSource }), Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();

            const string body = """{"sender":"Client","payload":{"id":"K1"}}""";
            foreach (var target in new[] { "Nope", "External" })
            {
                using var req = Signed($"/v1/orgs/hyg/ingress/{target}/Ping", body, secret, NowTs());
                Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(req)).StatusCode);
            }

            const string rcBody = """{"sender":"Client","correlationId":"RC-PUB","envelopeId":"e-rc","receiverCommitOnly":true,"payload":{"id":"P1"}}""";
            using (var req = Signed("/v1/orgs/hyg/ingress/Echo/Ping", rcBody, secret, NowTs(), correlationId: "RC-PUB", idempotencyKey: "e-rc"))
            {
                var resp = await http.SendAsync(req);
                resp.EnsureSuccessStatusCode();
                var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
                Assert.Equal(1, doc.GetProperty("externalOutputs").GetArrayLength());
            }

            const string keylessBody = """{"sender":"Client","correlationId":"KL","payload":{"id":"K2"}}""";
            var ts = NowTs();
            using (var req = Signed("/v1/orgs/hyg/ingress/Echo/Ping", keylessBody, secret, ts, correlationId: "KL"))
            {
                var resp = await http.SendAsync(req);
                resp.EnsureSuccessStatusCode();
                Assert.Equal(
                    SignedRoleTaskVerifier.DeriveIngressEnvelopeId("hyg", "POST", "/v1/orgs/hyg/ingress/Echo/Ping", "Client", "KL", ts, Encoding.UTF8.GetBytes(keylessBody)),
                    JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.GetProperty("envelopeId").GetString());
            }

            using (var hop = new HttpRequestMessage(HttpMethod.Post, "/internal/orgs/hyg/deliver"))
            {
                hop.Headers.Add("X-AutoOrg-Cluster-Secret", clusterSecret);
                hop.Content = new StringContent(JsonSerializer.Serialize(new
                {
                    envelopeId = "e-hop", correlationId = "RC-HOP", sender = "Client", target = "Echo", msgType = "Ping",
                    payload = new { id = "H1" }, receiverCommitOnly = true
                }), Encoding.UTF8, "application/json");
                var hopResp = await http.SendAsync(hop);
                hopResp.EnsureSuccessStatusCode();
                // The hop answers at the owner's commit, then the owner delivers its committed batch itself (as the appliance does).
                Assert.Equal("committed", hopResp.Headers.GetValues("X-AutoOrg-Outcome").Single());
            }
            var hopState = JsonDocument.Parse(await http.GetStringAsync("/v1/orgs/hyg/state/Echo/H1")).RootElement;
            Assert.Equal(1, hopState.GetProperty("fields").GetProperty("hits").GetInt32());
            JsonElement flights = default;
            for (var i = 0; i < 100; i++)
            {
                flights = JsonDocument.Parse(await http.GetStringAsync("/v1/orgs/hyg/flights")).RootElement;
                if (flights.EnumerateArray().Any(f => f.GetProperty("correlationId").GetString() == "RC-HOP" && f.GetProperty("eventKind").GetString() == "EXTERNAL_OUT"))
                    break;
                await Task.Delay(20);
            }
            Assert.Contains(flights.EnumerateArray(), f =>
                f.GetProperty("correlationId").GetString() == "RC-HOP" && f.GetProperty("eventKind").GetString() == "EXTERNAL_OUT");
            Assert.Contains(flights.EnumerateArray(), f =>
                f.GetProperty("correlationId").GetString() == "RC-PUB" && f.GetProperty("eventKind").GetString() == "EXTERNAL_OUT");

            await srv.App.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task StandaloneIngressHost_404sBadTargets_AndDedupsAKeylessSignedReplay()
    {
        const string secret = "standalone-secret";
        await using var engine = new OrgFabricEngine(Bundle(EchoSource), ProofPolicy.DevBfs, EmptyConfig, [], new AutoRespondRoleTaskHandler());
        var port = GetFreePort();
        await using var host = new OrgHttpIngressHost(engine, port, secret);
        host.Start();
        using var http = new HttpClient();
        var raw = Encoding.UTF8.GetBytes("""{"id":"S1"}""");

        HttpRequestMessage Request(string target, string ts)
        {
            var path = $"/ingress/{target}/Ping";
            var req = new HttpRequestMessage(HttpMethod.Post, host.BaseUrl + path) { Content = new ByteArrayContent(raw) };
            req.Headers.Add("X-Sender", "Client");
            req.Headers.Add("X-AutoOrg-Timestamp", ts);
            req.Headers.Add("X-AutoOrg-Signature", SignedRoleTaskVerifier.ComputeIngressSignature(secret, "POST", path, "Client", null, null, ts, raw));
            return req;
        }

        foreach (var target in new[] { "Nope", "External" })
        {
            using var req = Request(target, NowTs());
            Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(req)).StatusCode);
        }

        // The inbox is on by default: the first request is durably queued (202); the replay is the same entry, answered
        // 202 or 200 by that entry's status and marked as an idempotent replay.
        var ts = NowTs();
        using (var first = Request("Echo", ts))
            Assert.Equal(HttpStatusCode.Accepted, (await http.SendAsync(first)).StatusCode);
        using (var replay = Request("Echo", ts))
        {
            var resp = await http.SendAsync(replay);
            Assert.Contains(resp.StatusCode, new[] { HttpStatusCode.Accepted, HttpStatusCode.OK });
            Assert.Equal("true", resp.Headers.GetValues("X-AutoOrg-Idempotent-Replay").Single());
        }
        for (var i = 0; i < 500 && engine.GetActorState("Echo", "S1") is null; i++) await Task.Delay(20);
        await Task.Delay(200);
        Assert.Equal(1, engine.GetActorState("Echo", "S1")!["hits"]);
    }

    [Fact]
    public async Task KeyedActor_WithoutItsKeyField_UsesTheSingletonInstance()
    {
        await using var engine = new OrgFabricEngine(Bundle(EchoSource), ProofPolicy.DevBfs, EmptyConfig, [], new AutoRespondRoleTaskHandler());
        await engine.SubmitExternalAsync("corr", "Client", "Echo", "Ping", new());
        Assert.Equal(1, engine.GetActorState("Echo", "__singleton__")!["hits"]);
    }

    private const string AgentChainSource = """
        org AgentChain version "1.0"
          msg Start(id: Id)
          msg Job(id: Id)
          msg Result(id: Id)
          role Ops sla 1h timeout expire
          actor Front[id: Id] {
            state { started: Int = 0 }
            on s: Start from Caller {
              started = started + 1
              emit Job(s.id) -> Worker
            }
          }
          agent Worker {
            model "m" turns 3
            receives Job
            emits Result -> Sink
            escalates Ops
            "emit the result"
          }
          actor Sink[id: Id] {
            state { results: Int = 0 }
            on r: Result from Worker { results = results + 1 }
          }
        """;

    private sealed class EmitResultChatClient : IChatClient
    {
        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var reply = messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any())
                ? new ChatMessage(ChatRole.Assistant, "done")
                : new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call_1", "emit_Result_to_Sink", new Dictionary<string, object?> { ["id"] = "k" })]);
            return Task.FromResult(new ChatResponse(reply));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
                yield return update;
        }
    }

    /// <summary>Records commits and acknowledgements in order, and can fail an acknowledgement to model a crash.</summary>
    private sealed class OrderRecordingStore(IActorStateStore inner) : ForwardingActorStateStore(inner)
    {
        public List<string> Events { get; } = [];
        public string? FailAckFor { get; set; }
        public override async Task CommitAsync(string actorName, string key, ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default)
        {
            await base.CommitAsync(actorName, key, state, batch, ct);
            lock (Events) Events.Add($"commit:{actorName}");
        }
        public override async Task<bool> TryAcknowledgeBatchAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        {
            if (actorName == FailAckFor)
                throw new InvalidOperationException("simulated crash at acknowledgement");
            var acknowledged = await base.TryAcknowledgeBatchAsync(actorName, key, batchId, owner, ct);
            if (acknowledged) lock (Events) Events.Add($"ack:{actorName}");
            return acknowledged;
        }
    }

    private static OrgFabricEngine AgentChainEngine(IActorStateStore store)
    {
        var cfg = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding> { ["m"] = new("fake") },
            new Dictionary<string, DecisionTierBinding>());
        var engine = new OrgFabricEngine(Bundle(AgentChainSource), ProofPolicy.DevBfs, cfg, [], new AutoRespondRoleTaskHandler(), actorStateStore: store) { OutboxRetry = OutboxRetryTests.WithoutWaiting(maxAttempts: 8) };
        engine.RegisterExternalAgent("Worker", shell =>
            new ChatClientAgent(new EmitResultChatClient(), instructions: shell.CompiledInstructions, name: shell.AgentName, tools: shell.BoundTools));
        return engine;
    }

    [Fact]
    public async Task AgentEmitsDuringAFlush_ReachTheirReceiver_BeforeTheBatchIsAcknowledged()
    {
        var store = new OrderRecordingStore(new InMemoryActorStateStore());
        await using var engine = AgentChainEngine(store);

        await engine.SubmitExternalAsync("corr", "Caller", "Front", "Start", new() { ["id"] = "k" }, envelopeId: "start-1");

        Assert.Equal(1, engine.GetActorState("Sink", "k")!["results"]);
        var sinkCommit = store.Events.IndexOf("commit:Sink");
        var frontAck = store.Events.IndexOf("ack:Front");
        Assert.True(sinkCommit >= 0 && frontAck >= 0, string.Join(",", store.Events));
        Assert.True(sinkCommit < frontAck, $"Sink must commit before Front's batch is acknowledged: {string.Join(",", store.Events)}");
    }

    [Fact]
    public async Task CrashAtAcknowledgement_StillLeavesTheAgentEmitDelivered_AndRedeliveryDedups()
    {
        var inner = new InMemoryActorStateStore();
        var store = new OrderRecordingStore(inner) { FailAckFor = "Front" };
        await using (var crashing = AgentChainEngine(store))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                crashing.SubmitExternalAsync("corr", "Caller", "Front", "Start", new() { ["id"] = "k" }, envelopeId: "start-1"));
        }
        var sink = (await inner.LoadOneAsync("Sink", "k", Bundle(AgentChainSource).Spec.Actors.First(a => a.Name == "Sink")))!;
        Assert.Equal(1, sink.State.Fields["results"]);

        store.FailAckFor = null;
        await using var recovered = AgentChainEngine(store);
        Assert.Equal(1, await recovered.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero));
        sink = (await inner.LoadOneAsync("Sink", "k", Bundle(AgentChainSource).Spec.Actors.First(a => a.Name == "Sink")))!;
        Assert.Equal(1, sink.State.Fields["results"]);
        Assert.Empty((await inner.LoadOneAsync("Front", "k", Bundle(AgentChainSource).Spec.Actors.First(a => a.Name == "Front")))!.PendingBatches);
    }

    [Fact]
    public void ServerBindings_ParseAndValidateTheTimeoutKeys()
    {
        var parsed = OrgBindingsLoader.Parse("""
            [server]
            cluster_forward_timeout_sec = 2.5
            orleans_response_timeout_sec = 45
            """);
        Assert.Equal(2.5, parsed.Server!.ClusterForwardTimeoutSeconds);
        Assert.Equal(45, parsed.Server.OrleansResponseTimeoutSeconds);

        var defaults = OrgBindingsLoader.Parse("""
            [server]
            admin_role = "ops"
            """);
        Assert.Null(defaults.Server!.ClusterForwardTimeoutSeconds);
        Assert.Null(defaults.Server.OrleansResponseTimeoutSeconds);

        foreach (var bad in new[] { "0", "-1", "\"soon\"" })
        {
            Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse($"""
                [server]
                cluster_forward_timeout_sec = {bad}
                """));
            Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse($"""
                [server]
                orleans_response_timeout_sec = {bad}
                """));
        }
    }

    [Fact]
    public async Task ClusterRouter_UsesTheConfiguredForwardTimeout()
    {
        using var silentPeer = new TcpListener(IPAddress.Loopback, 0);
        silentPeer.Start();
        var accepted = new List<TcpClient>();
        _ = Task.Run(async () =>
        {
            try { while (true) { var c = await silentPeer.AcceptTcpClientAsync(); lock (accepted) accepted.Add(c); } }
            catch { }
        });
        var peerUrl = $"http://127.0.0.1:{((IPEndPoint)silentPeer.LocalEndpoint).Port}";
        var ring = new[] { new ClusterPeer("self", "http://127.0.0.1:1"), new ClusterPeer("silent", peerUrl) };
        var key = Enumerable.Range(0, 100).Select(i => $"k{i}").First(k => OrgClusterRouter.PickOwner("Echo", k, ring).PeerId == "silent");
        var router = new OrgClusterRouter("self", "http://127.0.0.1:1", staticPeers: ring, forwardTimeout: TimeSpan.FromMilliseconds(300));

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<InvalidOperationException>(() => router.RouteOrForwardAsync(
            "Echo", key, new OrgEnvelope("e1", "c1", "Client", "Echo", "Ping", new Dictionary<string, object?> { ["id"] = key }), "self"));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"forwarding took {sw.Elapsed}");
        lock (accepted) foreach (var c in accepted) c.Dispose();
    }
}
