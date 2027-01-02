using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using Xunit;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

public sealed class ActorPersistenceTests
{
    private const string SpecSource = """
        org PersistTest version "0.1.0"
          msg PayOrder(order_id: Id, amount_usd: Int)
          msg Paid(order_id: Id, amount_usd: Int)

          irreversible tool PayoutApi {
            pay(order_id: Id, amount_usd: Int) -> Str
          }

          actor OrderActor[order_id: Id] {
            state {
              paid: Bool = false
              amount: Int = 0
            }

            on p: PayOrder from Client {
              require !paid && p.amount_usd > 0
              paid = true
              amount = p.amount_usd
              call PayoutApi.pay(order_id, p.amount_usd)
              emit Paid(order_id, p.amount_usd) -> External
            }
          }

          verify PayProof {
            bounds { Id: {"O1"} amount_usd: {25} max_mailboxes: 3 max_agent_steps: 0 }
            input Client: PayOrder -> OrderActor
            invariant PaidMatchesAmount:
              forall o in OrderActor:
                o.paid implies o.amount > 0
          }
        """;

    private sealed class FlakyPayoutTool(bool failFirst) : IOrgToolAdapter
    {
        public string ToolName => "PayoutApi";
        public List<(string Key, int Amount)> Calls { get; } = [];
        private bool _shouldFail = failFirst;

        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            if (_shouldFail)
            {
                _shouldFail = false;
                throw new IOException("Simulated crash during Phase 2B outbox flush");
            }
            Calls.Add((ctx.IdempotencyKey ?? "", Convert.ToInt32(args["amount_usd"])));
            return Task.FromResult<object?>("ok");
        }
    }

    private static OrgBundle BuildVerifiedBundle()
    {
        var spec = AorgParser.Parse(SpecSource);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed);
        return OrgBundle.Build(spec, SpecSource, new ProofAttestation(
            "dev_bfs", true, rep.ExploredStates, rep.TransitionsExplored, ["PaidMatchesAmount"], "test"));
    }

    [Fact]
    public async Task JsonDirActorStore_PersistsStateAndDeduplicatesAcrossRestart()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-actor-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var bindingsPath = Path.Combine(tmpDir, "aorg.dev.toml");
            await File.WriteAllTextAsync(bindingsPath, """
                [actors]
                backend = "json_dir"
                path = "actors"
                """);

            var bundle = BuildVerifiedBundle();
            var cfg = OrgRuntimeConfig.FromBindingsFile(bindingsPath, bundle.Spec);

            var tool1 = new FlakyPayoutTool(failFirst: false);
            await using (var engine1 = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [tool1], new AutoRespondRoleTaskHandler()))
            {
                await engine1.SubmitExternalAsync("O-1", "Client", "OrderActor", "PayOrder",
                    new() { ["order_id"] = "O-1", ["amount_usd"] = 75 }, envelopeId: "env-fixed-1");
                Assert.Single(tool1.Calls);
            }

            // Restart with brand new engine pointing at the same json_dir store
            var tool2 = new FlakyPayoutTool(failFirst: false);
            await using (var engine2 = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [tool2], new AutoRespondRoleTaskHandler()))
            {
                var snap = engine2.GetActorState("OrderActor", "O-1");
                Assert.NotNull(snap);
                Assert.Equal(true, snap!["paid"]);
                Assert.Equal(75, Convert.ToInt32(snap["amount"]));

                // Re-delivering the exact same envelope ID must be deduplicated, zero double payout!
                await engine2.SubmitExternalAsync("O-1", "Client", "OrderActor", "PayOrder",
                    new() { ["order_id"] = "O-1", ["amount_usd"] = 75 }, envelopeId: "env-fixed-1");
                Assert.Empty(tool2.Calls);
                Assert.Contains(engine2.FlightLog, f => f.EventKind == "ACTOR_DEDUP");
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task JsonDirActorStore_RecoversPendingOutboxAfterCrash()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-outbox-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var bundle = BuildVerifiedBundle();
            var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(),
                BaseDirectory: tmpDir, ActorBinding: new ActorStoreBindingEntry("json_dir", "actors"));

            // Engine 1 crashes during Phase 2B after Phase 2A already durably persisted state + pending outbox
            var flaky = new FlakyPayoutTool(failFirst: true);
            await using (var engine1 = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [flaky], new AutoRespondRoleTaskHandler()) { OutboxRetry = OutboxRetryTests.WithoutWaiting(maxAttempts: 8) })
            {
                await Assert.ThrowsAsync<IOException>(() =>
                    engine1.SubmitExternalAsync("O-2", "Client", "OrderActor", "PayOrder",
                        new() { ["order_id"] = "O-2", ["amount_usd"] = 90 }, envelopeId: "env-crash-2"));
                Assert.Empty(flaky.Calls);
            }

            // Engine 2 starts up and recovers the persisted pending outbox!
            var healthy = new FlakyPayoutTool(failFirst: false);
            await using (var engine2 = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [healthy], new AutoRespondRoleTaskHandler()))
            {
                var recovered = await engine2.RecoverPendingOutboxesAsync();
                Assert.Equal(2, recovered); // PayoutApi.pay + emit Paid -> External
                Assert.Single(healthy.Calls);
                Assert.Equal(90, healthy.Calls[0].Amount);
                Assert.Contains("OrderActor:O-2:env-crash-2", healthy.Calls[0].Key);
                Assert.Single(engine2.GetExternalOutputs("O-2"));

                // Second recovery pass is idempotent (0 remaining pending items)
                Assert.Equal(0, await engine2.RecoverPendingOutboxesAsync());
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void ActorStateStoreFactory_RejectsUnregisteredBackend_AndAllowsCustomRegistration()
    {
        var parsed = OrgBindingsLoader.Parse("""
            [actors]
            backend = "redis_magic"
            """);
        Assert.Throws<NotSupportedException>(() => ActorStateStoreFactory.Create(parsed.Actors, null));

        ActorStateStoreFactory.Register("custom_test_mem", (_, _) => new InMemoryActorStateStore());
        var customParsed = OrgBindingsLoader.Parse("""
            [actors]
            backend = "custom_test_mem"
            """);
        Assert.IsType<InMemoryActorStateStore>(ActorStateStoreFactory.Create(customParsed.Actors, null));
    }

    [Fact]
    public void ActorStateCodec_RoundTripsSharedWireContract()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "tests/fixtures/persistence/actor-v1.json"))) root = root.Parent;
        var raw = File.ReadAllText(Path.Combine(root!.FullName, "tests/fixtures/persistence/actor-v1.json"));
        var entry = ActorStateCodec.DeserializeEntry(raw);
        Assert.Single(entry.State.StashedEnvelopes);
        Assert.Equal(10, Assert.Single(entry.PendingBatches).Effects.Count);
        Assert.Single(entry.PendingBatches[0].ReplayEnvelopes);
        var encoded = ActorStateCodec.SerializeEntry(entry);
        var expected = System.Text.Json.Nodes.JsonNode.Parse(raw)!;
        var actual = System.Text.Json.Nodes.JsonNode.Parse(encoded)!;
        expected["pending_batches"]![0]!["created_at_utc"] = actual["pending_batches"]![0]!["created_at_utc"]!.DeepClone();
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(
            expected, actual));

        var mutations = File.ReadAllText(Path.Combine(root.FullName, "tests/fixtures/persistence/actor-v1-invalid.json"));
        foreach (var mutation in System.Text.Json.Nodes.JsonNode.Parse(mutations)!.AsArray())
        {
            var invalid = expected.DeepClone();
            var record = invalid;
            foreach (var part in mutation!["path"]!.AsArray())
                record = part!.GetValueKind() == System.Text.Json.JsonValueKind.Number
                    ? record[part.GetValue<int>()]! : record[part.GetValue<string>()]!;
            if (mutation["remove"] is { } remove) Assert.True(record.AsObject().Remove(remove.GetValue<string>()));
            foreach (var (name, value) in mutation["add"]!.AsObject()) record[name] = value!.DeepClone();
            var error = Assert.Throws<System.Text.Json.JsonException>(() => ActorStateCodec.DeserializeEntry(invalid.ToJsonString()));
            Assert.Contains(mutation["error"]!.GetValue<string>(), error.Message);
        }

        var deadRaw = File.ReadAllText(Path.Combine(root.FullName, "tests/fixtures/persistence/actor-v1-dead-batch.json"));
        var deadEntry = ActorStateCodec.DeserializeEntry(deadRaw);
        var deadBatch = Assert.Single(deadEntry.PendingBatches);
        Assert.Equal((5, 4), (deadBatch.Attempts, deadBatch.LimitedAttempts));
        Assert.Equal(deadBatch.CreatedAtUtc.AddSeconds(1), deadBatch.FirstFailedAtUtc);
        Assert.Contains("RemovedReceiver", deadBatch.LastError);
        Assert.True(deadBatch.Dead);
        var deadEncoded = ActorStateCodec.SerializeEntry(deadEntry);
        var deadExpected = System.Text.Json.Nodes.JsonNode.Parse(deadRaw)!;
        var deadActual = System.Text.Json.Nodes.JsonNode.Parse(deadEncoded)!;
        foreach (var time in new[] { "created_at_utc", "first_failed_at_utc" })
            deadExpected["pending_batches"]![0]![time] = deadActual["pending_batches"]![0]![time]!.DeepClone();
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(deadExpected, deadActual));
    }

    [Fact]
    public async Task OrgClusterRouter_RendezvousMinimalChurn_And_ReentrantCrossPodCallbackDoesNotDeadlock()
    {
        var ring3 = new[]
        {
            new ClusterPeer("10.42.0.1", "http://10.42.0.1:8080"),
            new ClusterPeer("10.42.0.2", "http://10.42.0.2:8080"),
            new ClusterPeer("10.42.0.3", "http://10.42.0.3:8080"),
        };
        var ring5 = ring3.Concat([
            new ClusterPeer("10.42.0.4", "http://10.42.0.4:8080"),
            new ClusterPeer("10.42.0.5", "http://10.42.0.5:8080"),
        ]).ToArray();

        // Adding 2 nodes must NEVER move a key between two pre-existing nodes
        int movedToNew = 0;
        for (int i = 0; i < 100; i++)
        {
            var o3 = OrgClusterRouter.PickOwner("OrderIntakeActor", $"ord-{i}", ring3);
            var o5 = OrgClusterRouter.PickOwner("OrderIntakeActor", $"ord-{i}", ring5);
            if (o5.PeerId != o3.PeerId)
            {
                Assert.Contains(o5.PeerId, new[] { "10.42.0.4", "10.42.0.5" });
                movedToNew++;
            }
        }
        Assert.InRange(movedToNew, 15, 65);

        // Re-entrant Pod A -> Pod B -> Pod A chain for the same correlationId must complete without deadlocking
        const string chainSpec = """
            org RingChainOrg version "0.1.0"
              msg Start(order_id: Id)
              msg HopB(order_id: Id)
              msg DoneA(order_id: Id)

              actor ActorA[order_id: Id] {
                state { hops: Int = 0 }
                on s: Start from Gateway {
                  require hops == 0
                  hops = hops + 1
                  emit HopB(s.order_id) -> ActorB
                }
                on d: DoneA from ActorB {
                  hops = hops + 1
                }
              }

              actor ActorB[order_id: Id] {
                state { seen: Bool = false }
                on h: HopB from ActorA {
                  seen = true
                  emit DoneA(h.order_id) -> ActorA
                }
              }

              verify ChainProof {
                bounds { Id: {"O1"} max_mailboxes: 4 max_agent_steps: 0 }
                input Gateway: Start -> ActorA
                invariant BoundedHops: forall a in ActorA: a.hops <= 2
              }
            """;

        var spec = AorgParser.Parse(chainSpec);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(rep.Passed, rep.ViolatedProperty);
        var bundle = OrgBundle.Build(spec, chainSpec, new ProofAttestation(
            "dev_bfs", true, rep.ExploredStates, rep.TransitionsExplored, ["BoundedHops"], "test"));
        var cfg = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding>(),
            new Dictionary<string, DecisionTierBinding>());
        await using var podA = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [], new AutoRespondRoleTaskHandler());
        await using var podB = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [], new AutoRespondRoleTaskHandler());
        var executed = new List<string>();

        podA.ClusterActorForwarder = async (hop, ct) =>
        {
            if (hop.ActorName == "ActorB")
            {
                await podB.SubmitExternalAsync(hop.Envelope.CorrelationId, hop.Envelope.Sender, hop.Envelope.Target, hop.Envelope.MsgType, new Dictionary<string, object?>(hop.Envelope.Payload), hop.Envelope.EnvelopeId, ct);
                return new ActorForwardResult();
            }
            return null;
        };
        podB.ClusterActorForwarder = async (hop, ct) =>
        {
            if (hop.ActorName == "ActorA")
            {
                await podA.SubmitExternalAsync(hop.Envelope.CorrelationId, hop.Envelope.Sender, hop.Envelope.Target, hop.Envelope.MsgType, new Dictionary<string, object?>(hop.Envelope.Payload), hop.Envelope.EnvelopeId, ct);
                return new ActorForwardResult();
            }
            return null;
        };
        podA.OnActorTurnExecuted = (_, a, k, m, _) => executed.Add($"A:{a}[{k}]:{m}");
        podB.OnActorTurnExecuted = (_, a, k, m, _) => executed.Add($"B:{a}[{k}]:{m}");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await podA.SubmitExternalAsync("ord-loop", "Gateway", "ActorA", "Start", new() { ["order_id"] = "ord-loop" }, ct: cts.Token);

        Assert.Equal(["A:ActorA[ord-loop]:Start", "B:ActorB[ord-loop]:HopB", "A:ActorA[ord-loop]:DoneA"], executed);
        Assert.Equal(2, Convert.ToInt32(podA.GetActorState("ActorA", "ord-loop")!["hops"]));
        Assert.Equal(true, podB.GetActorState("ActorB", "ord-loop")!["seen"]);
    }
}
