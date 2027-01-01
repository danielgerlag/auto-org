using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Xunit;

namespace AutoOrg.Tests;

public sealed class InternalDeliveryFlowControlTests
{
    private const string FanInSpecSource = """
        org FanInTest version "1.0.0"
          memory AuditLog: log Internal
          group Ops { AuditLog: read | append }
          msg Trigger(src: Id, sink: Id, n: Int)
          msg Deliver(sink: Id, n: Int)
          actor Producer[src: Id] {
            memory Ops
            state { sent: Int = 0 }
            on t: Trigger from Client {
              sent = sent + 1
              append AuditLog("p")
              emit Deliver(t.sink, t.n) -> Sink
            }
          }
          actor Sink[sink: Id] {
            state { count: Int = 0 sum: Int = 0 }
            on d: Deliver from Producer {
              count = count + 1
              sum = sum + d.n
            }
          }
          verify V {
            bounds { Id: {"S1"} max_mailboxes: 4 max_agent_steps: 0 }
            input Client: Trigger -> Producer
            invariant NonNeg: forall s in Sink: s.count >= 0
          }
        """;

    private const string TwoCycleFanOut2SpecSource = """
        org CycleFanOut2 version "1.0.0"
          msg Kick(id: Id, n: Int)
          msg PingMsg(id: Id, n: Int)
          msg PongMsg(id: Id, n: Int)
          actor NodeA[id: Id] {
            state { hits: Int = 0 }
            on k: Kick from Client {
              hits = hits + 1
              emit PongMsg(k.id, k.n) -> NodeB
              emit PongMsg(k.id, k.n + 1) -> NodeB
            }
            on p: PingMsg from NodeB {
              hits = hits + 1
              emit PongMsg(p.id, p.n) -> NodeB
              emit PongMsg(p.id, p.n + 1) -> NodeB
            }
          }
          actor NodeB[id: Id] {
            state { hits: Int = 0 }
            on p: PongMsg from NodeA {
              hits = hits + 1
              emit PingMsg(p.id, p.n) -> NodeA
              emit PingMsg(p.id, p.n + 1) -> NodeA
            }
          }
          verify V {
            bounds { Id: {"K"} max_mailboxes: 4 max_agent_steps: 0 }
            input Client: Kick -> NodeA
            invariant NonNeg: forall a in NodeA: a.hits >= 0
          }
        """;

    private static OrgBundle BuildBundle(string source)
    {
        var spec = AorgParser.Parse(source);
        return OrgBundle.Build(spec, source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
    }

    [Fact]
    public void DeliveryBindings_Parse_Validate_And_Exclude_From_ProviderSections()
    {
        var parsed = OrgBindingsLoader.Parse("""
            [delivery]
            receiver_wait_ms = 50
            max_waiters_per_key = 4
            max_hops = 8
            internal_concurrency = 32
            retry_concurrency = 16
            retry_backoff_ms = [10, 500]
            failure_backoff_sec = [2, 60]
            failure_window_hours = 1.5
            failure_max_attempts = 3
            orleans_hold_dead_tools = true

            [delivery.targets.Sink]
            max_concurrency = 2
            """);

        Assert.False(parsed.Providers.ContainsKey("delivery"));
        Assert.NotNull(parsed.Delivery);
        Assert.True(parsed.Delivery!.OrleansHoldDeadTools);
        Assert.False(DeliveryBindingEntry.Default.OrleansHoldDeadTools);
        Assert.Equal(50, parsed.Delivery!.ReceiverWaitMs);
        Assert.Equal(4, parsed.Delivery.MaxWaitersPerKey);
        Assert.Equal(8, parsed.Delivery.MaxHops);
        Assert.Equal(32, parsed.Delivery.InternalConcurrency);
        Assert.Equal(16, parsed.Delivery.RetryConcurrency);
        Assert.Equal(10, parsed.Delivery.RetryBackoffMinMs);
        Assert.Equal(500, parsed.Delivery.RetryBackoffMaxMs);
        Assert.Equal((2, 60, 1.5, 3), (parsed.Delivery.FailureBackoffMinSeconds, parsed.Delivery.FailureBackoffMaxSeconds,
            parsed.Delivery.FailureWindowHours, parsed.Delivery.FailureMaxAttempts));
        foreach (var bad in new[] { "failure_backoff_sec = [9, 1]", "failure_window_hours = -1", "failure_window_hours = NaN", "failure_max_attempts = 0", "orleans_hold_dead_tools = on" })
            Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse($"[delivery]\n{bad}\n"));
        Assert.Equal(2, parsed.Delivery.TargetMaxConcurrency("Sink"));
        Assert.Equal(0, parsed.Delivery.TargetMaxConcurrency("Other"));

        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("[delivery]\nreceiver_wait_ms = -1\n"));
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("[delivery]\nunknown_key = 1\n"));
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("[delivery]\nretry_backoff_ms = [500, 10]\n"));
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("[delivery.targets.Sink]\nmax_concurrency = -2\n"));
    }

    [Fact]
    public async Task PriorityPermitGate_Aging_Serves_Deferred_Retries_Before_Fresh_Work()
    {
        var gate = new PriorityPermitGate(1);
        var held = await gate.AcquireUnboundedAsync(isRetry: false, CancellationToken.None);
        var order = new ConcurrentQueue<string>();

        var freshTask = Task.Run(async () =>
        {
            using var p = await gate.TryAcquireAsync(isRetry: false, waitMs: 5000, maxWaiters: 0, TimeProvider.System, CancellationToken.None);
            Assert.NotNull(p);
            order.Enqueue("fresh");
        });
        // Give freshTask a moment to enqueue first.
        while (gate.WaiterCount < 1) await Task.Delay(5);

        var retryTask = Task.Run(async () =>
        {
            using var p = await gate.TryAcquireAsync(isRetry: true, waitMs: 5000, maxWaiters: 0, TimeProvider.System, CancellationToken.None);
            Assert.NotNull(p);
            order.Enqueue("retry");
        });
        while (gate.WaiterCount < 2) await Task.Delay(5);

        held.Dispose();
        await Task.WhenAll(freshTask, retryTask);

        Assert.Equal(["retry", "fresh"], order.ToArray());
    }

    [Fact]
    public async Task LeaseFenced_TryCheckpointBatch_Rejects_Stale_Owner_And_Advances_Monotonically()
    {
        var bundle = BuildBundle(FanInSpecSource);
        var producer = bundle.Spec.Actors.First(a => a.Name == "Producer");
        var state = ActorInstanceState.CreateInitial(producer);
        var env = new OrgEnvelope("e1", "c1", "Client", "Producer", "Trigger",
            new Dictionary<string, object?> { ["src"] = "P1", ["sink"] = "HOT", ["n"] = 1 });
        var batch = ActorStateCodec.Materialize(
            bundle.Spec.Name, producer, "P1", env, bundle.LawSha256, producer.MemoryGroups, state,
            [new AppendMemoryOutbox("AuditLog", "p"), new EmitMessageOutbox("Sink", "Deliver", new Dictionary<string, object?> { ["sink"] = "HOT", ["n"] = 1 })],
            []);

        var store = new InMemoryActorStateStore();
        await store.CommitAsync("Producer", "P1", state, batch);

        // Unclaimed checkpoint must fail.
        Assert.False(await store.TryCheckpointBatchAsync("Producer", "P1", batch.BatchId, "owner-A", 1));

        // Claimed by owner-A: checkpoint succeeds and advances monotonically.
        Assert.True(await store.TryClaimBatchAsync("Producer", "P1", batch.BatchId, "owner-A", TimeSpan.FromSeconds(30)));
        Assert.True(await store.TryCheckpointBatchAsync("Producer", "P1", batch.BatchId, "owner-A", 2));
        // Wrong owner cannot write or regress cursor.
        Assert.False(await store.TryCheckpointBatchAsync("Producer", "P1", batch.BatchId, "owner-B", 1));
        // Same owner cannot regress cursor.
        Assert.True(await store.TryCheckpointBatchAsync("Producer", "P1", batch.BatchId, "owner-A", 1));

        var loaded = await store.LoadOneAsync("Producer", "P1", producer);
        Assert.Equal(2, loaded!.PendingBatches[0].DeliveredThrough);
    }

    [Fact]
    public async Task LoadTest_50_To_1_FanIn_To_One_Key_Delivers_All_Without_Loss_Or_Duplicate_Memory()
    {
        var bundle = BuildBundle(FanInSpecSource);
        var actorsMap = bundle.Spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var delivery = new DeliveryBindingEntry(
            ReceiverWaitMs: 5,
            MaxWaitersPerKey: 2,
            RetryConcurrency: 16,
            RetryBackoffMinMs: 5,
            RetryBackoffMaxMs: 60,
            Targets: new Dictionary<string, DeliveryTargetEntry>(StringComparer.Ordinal) { ["Sink"] = new(MaxConcurrency: 2) });
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(), DeliveryBinding: delivery);
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, cfg, [], new AutoRespondRoleTaskHandler());

        const int fanIn = 50;
        var tasks = Enumerable.Range(1, fanIn).Select(i =>
            engine.SubmitExternalAsync($"corr-{i}", "Client", "Producer", "Trigger",
                new Dictionary<string, object?> { ["src"] = $"P{i}", ["sink"] = "HOT_KEY", ["n"] = i },
                $"env-fanin-{i}"));
        await Task.WhenAll(tasks);

        await engine.InternalDelivery.WaitForDeferredDeliveriesAsync(TimeSpan.FromSeconds(15));
        // Also verify reaper finds zero stale batches left behind.
        var remaining = (await engine.ActorStore.LoadAllAsync(actorsMap)).Sum(e => e.PendingBatches.Count);
        Assert.Equal(0, remaining);

        var sinkState = engine.GetActorState("Sink", "HOT_KEY");
        Assert.NotNull(sinkState);
        Assert.Equal(fanIn, Convert.ToInt32(sinkState!["count"]));
        Assert.Equal(fanIn * (fanIn + 1) / 2, Convert.ToInt32(sinkState["sum"]));
        // Every producer appended to AuditLog exactly once even when its emit to Sink deferred!
        Assert.Equal(fanIn, engine.Memory.PeekCanonical("AuditLog").Count);
    }

    [Fact]
    public async Task LoadTest_TwoCycle_With_FanOut_2_Completes_Without_Deadlock()
    {
        var bundle = BuildBundle(TwoCycleFanOut2SpecSource);
        var actorsMap = bundle.Spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var delivery = new DeliveryBindingEntry(
            ReceiverWaitMs: 10,
            MaxWaitersPerKey: 2,
            MaxHops: 4,
            InternalConcurrency: 16,
            RetryConcurrency: 16,
            RetryBackoffMinMs: 5,
            RetryBackoffMaxMs: 60,
            Targets: new Dictionary<string, DeliveryTargetEntry>(StringComparer.Ordinal)
            {
                ["NodeA"] = new(MaxConcurrency: 1),
                ["NodeB"] = new(MaxConcurrency: 1),
            });
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(), DeliveryBinding: delivery);
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, cfg, [], new AutoRespondRoleTaskHandler());

        var tasks = Enumerable.Range(0, 4).Select(i =>
            engine.SubmitExternalAsync($"cyc-{i}", "Client", "NodeA", "Kick",
                new Dictionary<string, object?> { ["id"] = "CYCLE_KEY", ["n"] = i },
                $"env-cyc2-{i}"));
        await Task.WhenAll(tasks);

        await engine.InternalDelivery.WaitForDeferredDeliveriesAsync(TimeSpan.FromSeconds(20));
        var remaining = (await engine.ActorStore.LoadAllAsync(actorsMap)).Sum(e => e.PendingBatches.Count);
        Assert.Equal(0, remaining);
        Assert.True(engine.InternalDelivery.MaxHopsExceededCount > 0);
        Assert.True(Convert.ToInt32(engine.GetActorState("NodeA", "CYCLE_KEY")!["hits"]) > 0);
        Assert.True(Convert.ToInt32(engine.GetActorState("NodeB", "CYCLE_KEY")!["hits"]) > 0);
    }
}
