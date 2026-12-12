using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using Xunit;

namespace AutoOrg.Tests;

public sealed class ActorPersistenceTests
{
    private const string SpecSource = """
        org PersistTest version "0.1.0" {
          msg PayOrder(order_id: Id, amount_usd: Int)
          msg Paid(order_id: Id, amount_usd: Int)

          tool PayoutApi {
            effect: external_irreversible
            op pay(order_id: Id, amount_usd: Int) -> Str
          }

          actor OrderActor keyed_by(order_id: Id) {
            state {
              paid: Bool = false
              amount: Int = 0
            }

            on p: PayOrder from Client {
              require !paid
              paid = true
              amount = p.amount_usd
              call PayoutApi.pay(order_id, p.amount_usd)
              emit Paid(order_id, p.amount_usd) -> External
            }
          }

          verify PayProof {
            bounds { Id: {"O1"} amount_usd: {25} MaxMailboxes: {3} MaxAgentSteps: {0} }
            world_emit Client : PayOrder -> OrderActor
            invariant PaidMatchesAmount:
              always forall o in OrderActor:
                o.paid implies o.amount > 0
          }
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
            var cfg = FoundryRuntimeConfig.FromBindingsFile(bindingsPath, bundle.Spec);

            var tool1 = new FlakyPayoutTool(failFirst: false);
            await using (var engine1 = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [tool1], new AutoApproveHumanHandler()))
            {
                await engine1.SubmitExternalAsync("O-1", "Client", "OrderActor", "PayOrder",
                    new() { ["order_id"] = "O-1", ["amount_usd"] = 75 }, envelopeId: "env-fixed-1");
                Assert.Single(tool1.Calls);
            }

            // Restart with brand new engine pointing at the same json_dir store
            var tool2 = new FlakyPayoutTool(failFirst: false);
            await using (var engine2 = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [tool2], new AutoApproveHumanHandler()))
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
            var cfg = new FoundryRuntimeConfig("", new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(),
                BaseDirectory: tmpDir, ActorBinding: new ActorStoreBindingEntry("json_dir", "actors"));

            // Engine 1 crashes during Phase 2B after Phase 2A already durably persisted state + pending outbox
            var flaky = new FlakyPayoutTool(failFirst: true);
            await using (var engine1 = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [flaky], new AutoApproveHumanHandler()))
            {
                await Assert.ThrowsAsync<IOException>(() =>
                    engine1.SubmitExternalAsync("O-2", "Client", "OrderActor", "PayOrder",
                        new() { ["order_id"] = "O-2", ["amount_usd"] = 90 }, envelopeId: "env-crash-2"));
                Assert.Empty(flaky.Calls);
            }

            // Engine 2 starts up and recovers the persisted pending outbox!
            var healthy = new FlakyPayoutTool(failFirst: false);
            await using (var engine2 = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [healthy], new AutoApproveHumanHandler()))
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
    public void BindingsLoader_RejectsUnknownActorBackend()
    {
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("""
            [actors]
            backend = "redis_magic"
            """));
    }
}
