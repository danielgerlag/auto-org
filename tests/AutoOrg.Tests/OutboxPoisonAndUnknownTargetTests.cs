using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Server;
using AutoOrg.Verify;
using Xunit;

namespace AutoOrg.Tests;

public sealed class OutboxPoisonAndUnknownTargetTests
{
    private const string PoisonSpec = """
        org PoisonOutboxOrg version "0.1.0" {
          msg PayOrder(order_id: Id)
          msg Paid(order_id: Id)

          tool PayoutApi {
            effect: external_irreversible
            op pay(order_id: Id) -> Str
          }

          actor OrderActor keyed_by(order_id: Id) {
            state {
              paid: Bool = false
            }

            on p: PayOrder from Client {
              require !paid
              paid = true
              call PayoutApi.pay(order_id)
              emit Paid(order_id) -> External
            }
          }

          verify PayProof {
            bounds { Id: {"O1"} MaxMailboxes: {3} MaxAgentSteps: {0} }
            world_emit Client : PayOrder -> OrderActor
            invariant PaidOk:
              always forall o in OrderActor:
                o.paid || !o.paid
          }
        }
        """;

    private const string HotSwapV1Spec = """
        org HotSwapTargetOrg version "0.1.0" {
          msg Start(item_id: Id)
          msg Forward(item_id: Id)
          msg Done(item_id: Id)

          actor SenderActor keyed_by(item_id: Id) {
            state {
              sent: Bool = false
            }

            on s: Start from Client {
              require !sent
              sent = true
              emit Forward(item_id) -> ReceiverActor
            }
          }

          actor ReceiverActor keyed_by(item_id: Id) {
            state {
              received: Bool = false
            }

            on f: Forward from SenderActor {
              require !received
              received = true
              emit Done(item_id) -> External
            }
          }

          verify V1Proof {
            bounds { Id: {"I1"} MaxMailboxes: {4} MaxAgentSteps: {0} }
            world_emit Client : Start -> SenderActor
            invariant SentOk:
              always forall s in SenderActor:
                s.sent || !s.sent
          }
        }
        """;

    private const string HotSwapV2Spec = """
        org HotSwapTargetOrg version "0.2.0" {
          msg Start(item_id: Id)
          msg Forward(item_id: Id)
          msg Done(item_id: Id)

          actor SenderActor keyed_by(item_id: Id) {
            state {
              sent: Bool = false
            }

            on s: Start from Client {
              require !sent
              sent = true
              emit Done(item_id) -> External
            }
          }

          verify V2Proof {
            bounds { Id: {"I1"} MaxMailboxes: {4} MaxAgentSteps: {0} }
            world_emit Client : Start -> SenderActor
            invariant SentOk:
              always forall s in SenderActor:
                s.sent || !s.sent
          }
        }
        """;

    private sealed class SelectiveFailingTool : IOrgToolAdapter
    {
        public string ToolName => "PayoutApi";
        public HashSet<string> FailingKeys { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> Attempts { get; } = new(StringComparer.Ordinal);
        public List<string> SucceededKeys { get; } = [];

        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            var key = args["order_id"]?.ToString() ?? "";
            Attempts[key] = Attempts.GetValueOrDefault(key) + 1;
            if (FailingKeys.Contains(key))
                throw new InvalidOperationException($"Permanent failure for {key}");
            SucceededKeys.Add(key);
            return Task.FromResult<object?>("ok");
        }
    }

    private static OrgBundle BuildBundle(string source)
    {
        var spec = AorgParser.Parse(source);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed);
        return OrgBundle.Build(spec, source, new ProofAttestation(
            "dev_bfs", true, rep.ExploredStates, rep.TransitionsExplored,
            spec.Verifications[0].Invariants.Select(i => i.Name).ToArray(), "test"));
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task PoisonBatch_ReachesDead_DoesNotAbortOtherBatches_AndAdminRequeueDeliversAfterFix()
    {
        var bundle = BuildBundle(PoisonSpec);
        var store = new InMemoryActorStateStore();
        var tool = new SelectiveFailingTool();
        tool.FailingKeys.Add("poison-1");

        var emptyCfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, emptyCfg, [tool], new AutoRespondRoleTaskHandler(), actorStateStore: store);
        engine.OutboxMaxAttempts = 3;

        // Commit two pending batches directly (simulating two stale batches after a crash).
        var actor = bundle.Spec.Actors[0];
        var poisonBatch = ActorStateCodec.Materialize(bundle.Spec.Name, actor, "poison-1",
            new OrgEnvelope("env-p", "corr-p", "Client", "OrderActor", "PayOrder", new Dictionary<string, object?> { ["order_id"] = "poison-1" }),
            bundle.LawSha256, [], new ActorInstanceState(new() { ["paid"] = true }),
            [new InvokeIrreversibleToolOutbox("idem-p", "PayoutApi", "pay", new Dictionary<string, object?> { ["order_id"] = "poison-1" }),
             new EmitMessageOutbox("External", "Paid", new Dictionary<string, object?> { ["order_id"] = "poison-1" })], [])
            with { CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5) };
        var healthyBatch = ActorStateCodec.Materialize(bundle.Spec.Name, actor, "good-1",
            new OrgEnvelope("env-g", "corr-g", "Client", "OrderActor", "PayOrder", new Dictionary<string, object?> { ["order_id"] = "good-1" }),
            bundle.LawSha256, [], new ActorInstanceState(new() { ["paid"] = true }),
            [new InvokeIrreversibleToolOutbox("idem-g", "PayoutApi", "pay", new Dictionary<string, object?> { ["order_id"] = "good-1" }),
             new EmitMessageOutbox("External", "Paid", new Dictionary<string, object?> { ["order_id"] = "good-1" })], [])
            with { CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5) };

        await store.CommitAsync("OrderActor", "poison-1", new ActorInstanceState(new() { ["paid"] = true }), poisonBatch);
        await store.CommitAsync("OrderActor", "good-1", new ActorInstanceState(new() { ["paid"] = true }), healthyBatch);

        // Tick 1: poison fails (attempt 1), healthy STILL delivers in the same tick!
        var tick1 = await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, tick1);
        Assert.Equal(["good-1"], tool.SucceededKeys);
        Assert.Equal(1, tool.Attempts["poison-1"]);

        // Ticks 2 & 3: poison reaches OutboxMaxAttempts (3) and is parked as dead.
        Assert.Equal(0, await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(0, await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(3, tool.Attempts["poison-1"]);

        var persisted = await store.LoadOneAsync("OrderActor", "poison-1", actor);
        var dead = Assert.Single(persisted!.PendingBatches);
        Assert.True(dead.Dead);
        Assert.Equal(3, dead.Attempts);
        Assert.Contains("Permanent failure for poison-1", dead.LastError);
        Assert.Contains(engine.FlightLog, f => f.EventKind == "OUTBOX_BATCH_DEAD");

        // Tick 4: dead batch is skipped by the reaper (no further tool invocations).
        Assert.Equal(0, await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(3, tool.Attempts["poison-1"]);

        // Fix the underlying issue, requeue the dead batch, and verify delivery succeeds!
        tool.FailingKeys.Remove("poison-1");
        var (changed, found, _, _) = await engine.RequeueDeadOutboxBatchAsync(poisonBatch.BatchId);
        Assert.True(found && changed);

        Assert.Equal(1, await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.FromSeconds(1)));
        Assert.Contains("poison-1", tool.SucceededKeys);
        var afterFix = await store.LoadOneAsync("OrderActor", "poison-1", actor);
        Assert.Empty(afterFix!.PendingBatches);
    }

    [Fact]
    public async Task HotSwapRemovesTarget_PendingEmitRecordedAndDeadLettered_NotSilentlyAcked()
    {
        var v1 = BuildBundle(HotSwapV1Spec);
        var v2 = BuildBundle(HotSwapV2Spec);
        var store = new InMemoryActorStateStore();

        long droppedMetric = 0;
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (inst, listener) =>
        {
            if (inst.Meter.Name == OrgTelemetry.MeterName && inst.Name == "aorg.delivery.dropped_unknown_target")
                listener.EnableMeasurementEvents(inst);
        };
        meterListener.SetMeasurementEventCallback<long>((inst, val, tags, _) =>
        {
            if (inst.Name == "aorg.delivery.dropped_unknown_target")
                Interlocked.Add(ref droppedMetric, val);
        });
        meterListener.Start();

        var emptyCfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(v1, ProofPolicy.DevBfs, emptyCfg, [], new AutoRespondRoleTaskHandler(), actorStateStore: store);

        // Persist a pending batch from SenderActor -> ReceiverActor (as if committed before hot-swap).
        var senderV1 = v1.Spec.Actors.First(a => a.Name == "SenderActor");
        var batch = ActorStateCodec.Materialize(v1.Spec.Name, senderV1, "I-1",
            new OrgEnvelope("env-1", "corr-1", "Client", "SenderActor", "Start", new Dictionary<string, object?> { ["item_id"] = "I-1" }),
            v1.LawSha256, [], new ActorInstanceState(new() { ["sent"] = true }),
            [new EmitMessageOutbox("ReceiverActor", "Forward", new Dictionary<string, object?> { ["item_id"] = "I-1" })], [])
            with { CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5) };
        await store.CommitAsync("SenderActor", "I-1", new ActorInstanceState(new() { ["sent"] = true }), batch);

        // Hot-swap to v2 which removes ReceiverActor!
        engine.HotSwapBundle(v2);

        // Reaper attempts delivery: must NOT silently ack! Must record EMIT_TARGET_REMOVED + metric + dead-letter immediately.
        var recovered = await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(0, recovered);
        Assert.True(Interlocked.Read(ref droppedMetric) >= 1);
        Assert.Contains(engine.FlightLog, f => f.EventKind == "EMIT_TARGET_REMOVED" && f.Detail.Contains("ReceiverActor"));
        Assert.Contains(engine.FlightLog, f => f.EventKind == "OUTBOX_BATCH_DEAD");

        var senderV2 = v2.Spec.Actors.First(a => a.Name == "SenderActor");
        var persisted = await store.LoadOneAsync("SenderActor", "I-1", senderV2);
        var dead = Assert.Single(persisted!.PendingBatches);
        Assert.True(dead.Dead);
        Assert.Equal(1, dead.Attempts);
        Assert.Contains("ReceiverActor", dead.LastError);
    }

    [Fact]
    public async Task OrleansEffectHost_UnknownEmitTarget_ThrowsAndRecordsMetric()
    {
        var v2 = BuildBundle(HotSwapV2Spec);
        long droppedMetric = 0;
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (inst, listener) =>
        {
            if (inst.Meter.Name == OrgTelemetry.MeterName && inst.Name == "aorg.delivery.dropped_unknown_target")
                listener.EnableMeasurementEvents(inst);
        };
        meterListener.SetMeasurementEventCallback<long>((inst, val, tags, _) =>
        {
            if (inst.Name == "aorg.delivery.dropped_unknown_target")
                Interlocked.Add(ref droppedMetric, val);
        });
        meterListener.Start();

        var emptyCfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        await using var agentEngine = new OrgFabricEngine(v2, ProofPolicy.DevBfs, emptyCfg, [], new AutoRespondRoleTaskHandler());
        var host = new DeclarativeOrleansEffectHost(
            v2, grains: null!, [], externs: null, memory: new ScopedMemoryBroker(v2.Spec), agentEngine: agentEngine);

        var item = new PendingOutboxItemDto
        {
            Kind = "emit",
            IdempotencyKey = "em-removed-1",
            TargetOrTool = "ReceiverActor",
            OpOrMsgType = "Forward",
            ArgsJson = new() { ["item_id"] = "\"I-1\"" },
            CorrelationId = "corr-orleans-1",
        };

        await Assert.ThrowsAsync<UnknownEmitTargetException>(() =>
            host.DispatchOutboxItemAsync("corr-orleans-1", "SenderActor", "I-1", item));

        Assert.True(Interlocked.Read(ref droppedMetric) >= 1);
        Assert.Contains(agentEngine.FlightLog, f => f.EventKind == "EMIT_TARGET_REMOVED" && f.Detail.Contains("ReceiverActor"));
    }

    [Fact]
    public async Task OutboxAdminHttpEndpoints_ListRequeueAndDiscardDeadBatches()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-outbox-http-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var specPath = Path.Combine(tmpDir, "org.aorg");
            var bindingsPath = Path.Combine(tmpDir, "aorg.toml");
            await File.WriteAllTextAsync(specPath, HotSwapV2Spec);
            await File.WriteAllTextAsync(bindingsPath, """
                [actors]
                backend = "json_dir"
                path = "actors"

                [server]
                admin_api_key = "test-admin-secret"
                """);

            // Pre-seed a dead batch in the json_dir actor store.
            var v2 = BuildBundle(HotSwapV2Spec);
            var sender = v2.Spec.Actors[0];
            var seedStore = new JsonDirActorStateStore(Path.Combine(tmpDir, "actors"));
            var deadBatch = ActorStateCodec.Materialize(v2.Spec.Name, sender, "I-99",
                new OrgEnvelope("env-99", "corr-99", "Client", "SenderActor", "Start", new Dictionary<string, object?> { ["item_id"] = "I-99" }),
                v2.LawSha256, [], new ActorInstanceState(new() { ["sent"] = true }),
                [new EmitMessageOutbox("External", "Done", new Dictionary<string, object?> { ["item_id"] = "I-99" })], [])
                with { CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5), Attempts = 8, LastError = "boom", Dead = true };
            await seedStore.CommitAsync("SenderActor", "I-99", new ActorInstanceState(new() { ["sent"] = true }), deadBatch);

            var port = FreePort();
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                Mode = "appliance",
                SpecPath = specPath,
                BindingsPath = bindingsPath,
                BindHost = "127.0.0.1",
                Port = port,
                Watch = false,
            });
            await server.App.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            // Unauthenticated request is rejected with 401.
            var unauth = await http.GetAsync("/v1/outbox/dead");
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-admin-secret");

            // List dead batches.
            var listResp = await http.GetAsync("/v1/outbox/dead");
            Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
            using (var doc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync()))
            {
                var batches = doc.RootElement.GetProperty("batches");
                Assert.Equal(1, batches.GetArrayLength());
                Assert.Equal(deadBatch.BatchId, batches[0].GetProperty("batchId").GetString());
                Assert.Equal(8, batches[0].GetProperty("attempts").GetInt32());
            }

            // Discard the dead batch.
            var delResp = await http.DeleteAsync($"/v1/outbox/dead/{deadBatch.BatchId}");
            Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);

            var listAfter = await http.GetAsync("/v1/outbox/dead");
            using (var doc = JsonDocument.Parse(await listAfter.Content.ReadAsStringAsync()))
            {
                Assert.Equal(0, doc.RootElement.GetProperty("batches").GetArrayLength());
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }
}
