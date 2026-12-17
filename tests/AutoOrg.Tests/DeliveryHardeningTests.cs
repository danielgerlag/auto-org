using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Server;
using AutoOrg.Verify;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutoOrg.Tests;

public sealed class DeliveryHardeningTests
{
    private const string SlowJudgeSpec = """
        org SlowJudgeOrg version "1.0.0" {
          msg Work(id: Id)
          msg Done(id: Id)
          judge SlowJudge(body: Str) {
            model: decision_tier("fast")
            questions { risky: noul("risky") }
          }
          actor Receiver keyed_by(id: Id) {
            state { commits: Int = 0 }
            on w: Work from Caller {
              let j = judge SlowJudge(w.id)
              if !j.risky {
                commits = commits + 1
                emit Done(w.id) -> External
              }
            }
          }
        }
        """;

    private const string CascadeAndAgentSpec = """
        org CascadeMetricsOrg version "1.0.0" {
          msg Hop(id: Id)
          msg Ping(id: Id)
          msg Pong(id: Id)
          role Ops { sla: 1h on_timeout -> expire }

          actor StepA keyed_by(id: Id) {
            state { count: Int = 0 }
            on h: Hop from Client {
              count = count + 1
              emit Hop(h.id) -> StepB
            }
          }
          actor StepB keyed_by(id: Id) {
            state { count: Int = 0 }
            on h: Hop from StepA {
              count = count + 1
              emit Hop(h.id) -> StepC
            }
          }
          actor StepC keyed_by(id: Id) {
            state { count: Int = 0 }
            on h: Hop from StepB {
              count = count + 1
              emit Pong(h.id) -> External
            }
          }
          agent EchoAgent {
            harness { model: tier("fast"), max_turns: 1 }
            memory_groups: []
            tools: []
            decisions: []
            receives: [Ping]
            emits: [Pong -> External]
            escalates_to: Ops
            directive: "echo"
          }
          verify CascadeBound {
            bounds {
              Id: {"k1"}
              MaxMailboxes: {2}
            }
            world_emit Client: Hop -> StepA
            invariant nonneg: always forall s in StepA: s.count >= 0
          }
        }
        """;

    private sealed class AutoApproveHandler : IRoleTaskHandler
    {
        public Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest req, CancellationToken ct = default)
            => Task.FromResult(new RoleTaskResponse(new Dictionary<string, object?> { ["approved"] = true }, "test", Reason: "ok"));
    }

    private sealed class SlowJudgeDriver(TimeSpan delay) : IOrgModelDriver
    {
        public string Name => "slow-judge";
        public int Invocations;
        public int Cancellations;

        public void Validate(OrgRuntimeConfig config) { }
        public IChatClient? TryCreateChatClient(ModelTierBinding tier) => null;
        public bool HandlesJudge(DecisionTierBinding tier) => true;
        public Func<string, string, float[]?>? TryCreateEmbedder() => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest req)
            => throw new NotSupportedException();

        public async Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Invocations);
            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref Cancellations);
                throw;
            }
            return new JudgeExecutionResult(new Dictionary<string, object?> { ["risky"] = false }, (long)delay.TotalMilliseconds, 1, 1, "not risky");
        }
    }

    private sealed class StubAgentChatClient : IChatClient
    {
        public ChatClientMetadata Metadata => new("stub");
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static int GetFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static OrgBundle BuildDevBundle(string source)
        => OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));

    [Fact]
    public async Task Rendezvous_SlowPreCommitJudge_ExceedingForwardTimeout_CommitsOnceAndDoesNotRerunJudge()
    {
        var bundle = BuildDevBundle(SlowJudgeSpec);
        var slowDriver = new SlowJudgeDriver(TimeSpan.FromMilliseconds(550));
        var config = new OrgRuntimeConfig(
            ModelTiers: new Dictionary<string, ModelTierBinding>(StringComparer.Ordinal),
            DecisionTiers: new Dictionary<string, DecisionTierBinding>(StringComparer.Ordinal)
            {
                ["fast"] = new("slow-judge", "stub-model")
            });
        await using var ownerEngine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, config,
            toolAdapters: [], roleTaskHandler: new AutoApproveHandler(), modelDrivers: [slowDriver]);

        var port = GetFreePort();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        await using var app = builder.Build();
        var ownerCascade = new SemaphoreSlim(4, 4);

        app.MapPost("/internal/deliver", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var rawBody = await reader.ReadToEndAsync(ctx.RequestAborted);
            var obj = JsonNode.Parse(rawBody)!.AsObject();
            var env = new OrgEnvelope(
                obj["envelopeId"]!.GetValue<string>(),
                obj["correlationId"]!.GetValue<string>(),
                obj["sender"]!.GetValue<string>(),
                obj["target"]!.GetValue<string>(),
                obj["msgType"]!.GetValue<string>(),
                ServerJsonHelpers.ConvertPayload(obj["payload"]?.AsObject()));
            await ClusterDeliverHop.RunAsync(ownerEngine, null, env, new Dictionary<string, object?>(env.Payload), obj,
                ctx, ownerCascade, app.Lifetime.ApplicationStopping, NullLogger.Instance);
            if (!ctx.Response.HasStarted)
                ctx.Response.Headers["X-AutoOrg-Executed-Pod"] = "node-2";
            return Results.Json(new { ok = true });
        });
        await app.StartAsync();

        var forwardTimeouts = 0L;
        var forwardLatencies = new ConcurrentBag<(double Seconds, string? Outcome)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == OrgTelemetry.MeterName) l.EnableMeasurementEvents(inst);
        };
        listener.SetMeasurementEventCallback<long>((inst, val, _, _) =>
        {
            if (inst.Name == "aorg.cluster.forward_timeouts") Interlocked.Add(ref forwardTimeouts, val);
        });
        listener.SetMeasurementEventCallback<double>((inst, val, tags, _) =>
        {
            if (inst.Name == "aorg.cluster.forward_latency")
            {
                string? outcome = null;
                foreach (var t in tags) if (t.Key == "outcome") outcome = t.Value?.ToString();
                forwardLatencies.Add((val, outcome));
            }
        });
        listener.Start();

        var ring = new[]
        {
            new ClusterPeer("node-1", "http://127.0.0.1:1"),
            new ClusterPeer("node-2", $"http://127.0.0.1:{port}")
        };
        string keyForNode2 = Enumerable.Range(1, 100)
            .Select(i => $"work-{i}")
            .First(k => OrgClusterRouter.PickOwner("Receiver", k, ring).PeerId == "node-2");

        var router = new OrgClusterRouter("node-1", "http://127.0.0.1:1", staticPeers: ring,
            forwardTimeout: TimeSpan.FromMilliseconds(300));

        string? lastOutcome = null;
        var env = new OrgEnvelope($"env-{keyForNode2}", keyForNode2, "Caller", "Receiver", "Work",
            new Dictionary<string, object?> { ["id"] = keyForNode2 });

        var (forwarded, executedOn) = await router.RouteOrForwardAsync(
            "Receiver", keyForNode2, env, "node-1", receiverCommitOnly: true, onOutcome: o => lastOutcome = o);

        Assert.True(forwarded);
        Assert.Equal("node-2", executedOn);
        Assert.Equal(InboxOutcome.DuplicateIgnored, lastOutcome);
        Assert.Equal(1, Volatile.Read(ref slowDriver.Invocations));
        Assert.Equal(0, Volatile.Read(ref slowDriver.Cancellations));

        var state = ownerEngine.GetActorState("Receiver", keyForNode2);
        Assert.NotNull(state);
        Assert.Equal(1, Convert.ToInt32(state!["commits"]));
        Assert.True(Volatile.Read(ref forwardTimeouts) >= 1, "Expected at least one forward timeout metric.");
        Assert.Contains(forwardLatencies, m => m.Outcome == "timeout");
        Assert.Contains(forwardLatencies, m => m.Outcome == "ok");

        await app.StopAsync();
    }

    [Fact]
    public async Task DeliveryMetrics_AndSpan_AndCascadeBound_AndAgentReruns_Recorded()
    {
        var bundle = BuildDevBundle(CascadeAndAgentSpec);
        var orgName = bundle.Spec.Name;
        var config = new OrgRuntimeConfig(
            ModelTiers: new Dictionary<string, ModelTierBinding>(StringComparer.Ordinal)
            {
                ["fast"] = new("stub-model", "chat_completions")
            },
            DecisionTiers: new Dictionary<string, DecisionTierBinding>(StringComparer.Ordinal));

        var longMeasurements = new ConcurrentBag<(string Name, long Value, Dictionary<string, object?> Tags)>();
        var doubleMeasurements = new ConcurrentBag<(string Name, double Value, Dictionary<string, object?> Tags)>();
        var deliverySpans = new ConcurrentBag<Activity>();

        using var activityListener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == OrgTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { if (a.OperationName == "org.delivery") deliverySpans.Add(a); }
        };
        ActivitySource.AddActivityListener(activityListener);

        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == OrgTelemetry.MeterName) l.EnableMeasurementEvents(inst);
        };
        meterListener.SetMeasurementEventCallback<long>((inst, val, tags, _) =>
        {
            var d = new Dictionary<string, object?>();
            foreach (var t in tags) d[t.Key] = t.Value;
            if (Equals(d.GetValueOrDefault("org.name"), orgName))
                longMeasurements.Add((inst.Name, val, d));
        });
        meterListener.SetMeasurementEventCallback<double>((inst, val, tags, _) =>
        {
            var d = new Dictionary<string, object?>();
            foreach (var t in tags) d[t.Key] = t.Value;
            if (Equals(d.GetValueOrDefault("org.name"), orgName))
                doubleMeasurements.Add((inst.Name, val, d));
        });
        meterListener.Start();

        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, config,
            toolAdapters: [], roleTaskHandler: new AutoApproveHandler());
        engine.RegisterExternalAgent("EchoAgent", shell => new ChatClientAgent(new StubAgentChatClient(), name: shell.AgentName));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        // 1. Cascade StepA -> StepB -> StepC -> External (depth 4 > verified MaxMailboxes 2)
        await engine.SubmitExternalAsync("c-1", "Client", "StepA", "Hop",
            new Dictionary<string, object?> { ["id"] = "k1" }, "env-cascade-1", ct: cts.Token);

        Assert.Contains(engine.FlightLog, f => f.EventKind == "CASCADE_BOUND_EXCEEDED");
        Assert.Contains(longMeasurements, m => m.Name == "aorg.cascade.depth" && m.Value >= 3);
        Assert.Contains(doubleMeasurements, m => m.Name == "aorg.delivery.receiver_wait" && Equals(m.Tags.GetValueOrDefault("target.kind"), "actor"));
        Assert.Contains(doubleMeasurements, m => m.Name == "aorg.delivery.lease_hold");
        Assert.Contains(doubleMeasurements, m => m.Name == "aorg.delivery.effect_latency" && Equals(m.Tags.GetValueOrDefault("effect.kind"), "emit_message"));
        Assert.Equal(0, longMeasurements.Where(m => m.Name == "aorg.delivery.waiters").Sum(m => m.Value));
        Assert.Equal(0, engine.DeliveryWaiters);
        Assert.True(deliverySpans.Count >= 4, $"Expected at least 4 org.delivery spans, got {deliverySpans.Count}");

        // 2. Agent rerun detection (bounded per-pod LRU)
        await engine.SubmitExternalAsync("c-ag", "Client", "EchoAgent", "Ping",
            new Dictionary<string, object?> { ["id"] = "a1" }, "env-agent-dup", ct: cts.Token);
        Assert.DoesNotContain(longMeasurements, m => m.Name == "aorg.agent.reruns");

        await engine.SubmitExternalAsync("c-ag", "Client", "EchoAgent", "Ping",
            new Dictionary<string, object?> { ["id"] = "a1" }, "env-agent-dup", ct: cts.Token);
        Assert.Equal(1, longMeasurements.Where(m => m.Name == "aorg.agent.reruns" && Equals(m.Tags.GetValueOrDefault("org.agent"), "EchoAgent")).Sum(m => m.Value));

        // 3. Pending outbox gauges + startup & reaper recovery counters
        await engine.SubmitExternalAsync("c-pending", "Client", "StepA", "Hop",
            new Dictionary<string, object?> { ["id"] = "k-pend" }, "env-pend-1", ct: cts.Token, receiverCommitOnly: true);

        meterListener.RecordObservableInstruments();
        Assert.Contains(longMeasurements, m => m.Name == "aorg.outbox.pending" && m.Value >= 1);
        Assert.Contains(doubleMeasurements, m => m.Name == "aorg.outbox.oldest_pending_age_seconds" && m.Value >= 0);

        int recoveredStartup = await engine.RecoverPendingOutboxesAsync(cts.Token);
        Assert.True(recoveredStartup > 0);
        Assert.Contains(longMeasurements, m => m.Name == "aorg.outbox.recovered" && Equals(m.Tags.GetValueOrDefault("reason"), "startup"));

        await engine.SubmitExternalAsync("c-reap", "Client", "StepA", "Hop",
            new Dictionary<string, object?> { ["id"] = "k-reap" }, "env-reap-1", ct: cts.Token, receiverCommitOnly: true);
        int recoveredReaper = await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero, cts.Token);
        Assert.True(recoveredReaper > 0);
        Assert.Contains(longMeasurements, m => m.Name == "aorg.outbox.recovered" && Equals(m.Tags.GetValueOrDefault("reason"), "reaper"));
    }

    [Fact]
    public async Task Healthz_IncludesDeliveryBlock()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-healthz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var specPath = Path.Combine(tmp, "org.aorg");
            var bindingsPath = Path.Combine(tmp, "aorg.toml");
            await File.WriteAllTextAsync(specPath, """
                org HealthzDeliveryOrg version "1.0.0" {
                  msg Ping(id: Id)
                  actor Box keyed_by(id: Id) {
                    state { n: Int = 0 }
                    on p: Ping from Client { n = n + 1 }
                  }
                }
                """);
            await File.WriteAllTextAsync(bindingsPath, "[actors]\nbackend = \"in_memory\"\n");

            var port = GetFreePort();
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindingsPath = bindingsPath, ClusterMode = "none",
                BindHost = "127.0.0.1", Port = port, PodIp = "127.0.0.1", PodName = "test-pod"
            });
            await server.App.StartAsync();

            using var http = new HttpClient();
            var health = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/healthz")).RootElement;
            Assert.True(health.TryGetProperty("delivery", out var delivery), "Expected /healthz to include a delivery block.");
            Assert.Equal(0, delivery.GetProperty("pendingBatches").GetInt64());
            Assert.Equal(0, delivery.GetProperty("waiters").GetInt64());
            Assert.True(delivery.TryGetProperty("oldestPendingAgeSec", out _));

            await server.App.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }
}
