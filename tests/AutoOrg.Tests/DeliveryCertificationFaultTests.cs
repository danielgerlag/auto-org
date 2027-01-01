using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;
using System.Text.Json.Nodes;

namespace AutoOrg.Tests;

[Collection(nameof(SerialTimingCollection))]
[Trait("Category", "CertificationFault")]
public sealed class DeliveryCertificationFaultTests
{
    [Theory]
    [InlineData("reverse", "4.1", "matchCall=False")]
    [InlineData("forget", "4.2", "replayEvents")]
    [InlineData("extra-hop", "13.4", "DELIVERY_MAX_HOPS_EXCEEDED")]
    [InlineData("rotate", "13.11", "toolCalls[50]")]
    [InlineData("extend", "13.12", "dead")]
    [InlineData("overtake", "13.16", "\"toolCalls\":[{\"n\":3")]
    [InlineData("duplicate", "11.14", "\"commits\":[1,2]")]
    public async Task Maf_engine_fault_breaks_the_corresponding_delivery_guarantee(string fault, string check, string evidence)
    {
        await using var adapter = new FaultyDeliveryAdapter(fault);
        await CheckAsync(adapter, check, evidence);
    }

    [PythonLangGraphVenvFact]
    public async Task LangGraph_engine_faults_break_the_same_delivery_guarantees()
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "tck_delivery_fault.py"));
        foreach (var (fault, check, evidence) in new[]
        {
            ("reverse", "4.1", "matchCall=False"), ("forget", "4.2", "replayEvents"),
            ("extra-hop", "13.4", "DELIVERY_MAX_HOPS_EXCEEDED"), ("rotate", "13.11", "toolCalls[50]"), ("extend", "13.12", "dead"),
            ("overtake", "13.16", "\"toolCalls\":[{\"n\":3"), ("duplicate", "11.14", "\"commits\":[1,2]")
        })
        {
            await using var adapter = new StdioRuntimeTckAdapter($"\"{PythonLangGraphVenvFactAttribute.PythonPath}\" \"{script}\" {fault}");
            await CheckAsync(adapter, check, evidence);
        }
    }

    [Fact]
    public async Task Builtin_worker_can_be_stopped_during_unbounded_recovery()
    {
        await using var worker = CertificationWorker.Start(TimeSpan.FromSeconds(4));
        await CheckTimeoutAsync(worker);
    }

    [PythonLangGraphVenvFact]
    public async Task LangGraph_worker_can_be_stopped_during_unbounded_recovery()
    {
        await using var worker = new StdioRuntimeTckAdapter($"\"{PythonLangGraphVenvFactAttribute.PythonPath}\" -m autoorg.tck_adapter",
            timeout: TimeSpan.FromSeconds(8));
        await CheckTimeoutAsync(worker);
    }

    private static async Task CheckTimeoutAsync(StdioRuntimeTckAdapter worker)
    {
        Assert.True((await worker.InvokeAsync("hello", new())).Ok);
        const string source = RuntimeCertificationHarness.TckFailedDeliverySpec;
        var bundle = OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "TCK"));
        var timeout = await Assert.ThrowsAsync<TimeoutException>(() => worker.InvokeAsync("internal_delivery_test", new()
        {
            ["scenario"] = "failed_deliveries", ["bundle"] = JsonNode.Parse(bundle.ToManifestJson()),
            ["answers"] = new JsonArray(503),
            ["steps"] = new JsonArray(new JsonObject { ["recoveries"] = int.MaxValue, ["everySec"] = 0 })
        }).WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Contains("failed_deliveries", timeout.Message);
        await worker.StopAsync();
        worker.Restart();
        Assert.True((await worker.InvokeAsync("hello", new())).Ok);
    }

    private static async Task CheckAsync(IRuntimeTckAdapter adapter, string check, string evidence)
    {
        var report = await RuntimeCertificationHarness.RunAsync(adapter, check.Split('.')[0]);
        var checks = Assert.Single(report.Suites).Checks;
        string[] expected = check switch
        {
            "13.11" => ["13.11", "13.12"],
            "13.12" => ["13.12", "13.15"],
            _ => [check]
        };
        Assert.Equal(expected, checks.Where(c => !c.Passed).Select(c => c.Id));
        Assert.All(checks, c =>
        {
            Assert.False(c.NotRun);
            if (expected.Contains(c.Id))
            {
                Assert.False(c.Passed, c.Detail);
                Assert.Contains(evidence, c.Detail);
            }
            else Assert.True(c.Passed, $"{c.Id}: {c.Detail}");
        });
    }

    private sealed class FaultyDeliveryAdapter(string fault) : DotNetRuntimeTckAdapter
    {
        internal override IActorStateStore BindActorStore(IActorStateStore store) => new FaultyStore(store, fault);

        protected override IActorStateStore CreateRecoveryStore(OrgRuntimeConfig config)
            => new FaultyStore(base.CreateRecoveryStore(config), fault);

        protected override OrgFabricEngine CreateDeliveryEngine(OrgBundle bundle, OrgRuntimeConfig cfg)
        {
            if (fault == "extra-hop" && cfg.DeliveryBinding is { MaxHops: 3 } delivery)
                cfg = cfg with { DeliveryBinding = delivery with { MaxHops = 4 } };
            return base.CreateDeliveryEngine(bundle, cfg);
        }

        protected override OrgFabricEngine CreateRetryEngine(OrgBundle bundle, OrgRuntimeConfig cfg, IOrgToolAdapter ledger,
            IActorStateStore store, TimeProvider time)
        {
            if (fault == "extend")
                cfg = cfg with { DeliveryBinding = new DeliveryBindingEntry(FailureWindowHours: 24) };
            return base.CreateRetryEngine(bundle, cfg, ledger, new FaultyStore(store, fault), time);
        }
    }

    private sealed class FaultyStore(IActorStateStore inner, string fault) : ForwardingActorStateStore(inner)
    {
        public override Task CommitAsync(string actorName, string key, ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default)
        {
            if (fault == "duplicate" && actorName == "ConcurrentAcc" && key == "W2")
                state.ProcessedEnvelopeIds.Clear();
            return base.CommitAsync(actorName, key, state, batch, ct);
        }

        public override async Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(
            IReadOnlyDictionary<string, ActorDecl> actors, CancellationToken ct = default)
        {
            var entries = await base.LoadAllAsync(actors, ct);
            if (fault == "forget")
                foreach (var entry in entries) entry.State.ProcessedEnvelopeIds.Clear();
            return entries;
        }

        public override async Task<ActorDeliveryBatch?> LoadToolBatchHeadAsync(
            string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default)
        {
            if (fault == "overtake") return await base.LoadPendingBatchAsync(actorName, key, actor, batchId, ct);
            var batch = await base.LoadToolBatchHeadAsync(actorName, key, actor, batchId, ct);
            if (batch is null) return null;
            if (fault == "reverse") return batch with { Effects = batch.Effects.Reverse().ToArray() };
            if (fault != "rotate" || batch.Attempts != 50) return batch;
            var effects = batch.Effects.ToArray();
            var tool = (InvokeIrreversibleToolOutbox)effects[0].Effect;
            effects[0] = effects[0] with { Effect = tool with { IdempotencyKey = "rotated" } };
            return batch with { Effects = effects };
        }
    }
}
