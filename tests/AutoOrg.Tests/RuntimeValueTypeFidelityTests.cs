using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

/// <summary>Values that cross JSON (ingress, outbox batches, persisted state) must keep their declared `.aorg` types.</summary>
public sealed class RuntimeValueTypeFidelityTests
{
    private const string Src = """
        org TypeFidelity version "0.1.0" {
          msg Seed(id: Id, note: Str, tags: Set<Str>, amount: Float)
          msg Relay(id: Id, note: Str, tags: Set<Str>, amount: Float)

          actor Source keyed_by(id: Id) {
            state { sent: Int = 0 }
            on s: Seed from Client {
              sent = sent + 1
              emit Relay(s.id, s.note, s.tags, s.amount) -> Sink
            }
          }

          actor Sink keyed_by(id: Id) {
            state {
              tags: Set<Str> = {}
              notes: Set<Str> = {}
              total: Float = 0.0
              matched: Bool = false
            }
            on r: Relay from Source {
              matched = "red" in r.tags && size(r.tags) == 2 && {"red"} subset_of r.tags && r.tags == {"red", "blue"}
              tags = r.tags
              tags += "green"
              notes += r.note
              total = r.amount + r.amount + total
            }
          }
        }
        """;

    private static OrgFabricEngine NewEngine(string? actorsDir = null)
    {
        var spec = AorgParser.Parse(Src);
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(),
            BaseDirectory: actorsDir, ActorBinding: actorsDir is null ? null : new ActorStoreBindingEntry("json_dir", "actors"));
        return new OrgFabricEngine(OrgBundle.Build(spec, Src), ProofPolicy.UnsafeUnverified, cfg, [], new AutoRespondRoleTaskHandler());
    }

    private static Dictionary<string, object?> Seed(string note, object? tags, object? amount)
        => new() { ["id"] = "k1", ["note"] = note, ["tags"] = tags, ["amount"] = amount };

    [Fact]
    public async Task JsonShapedIngressAndOutboxPayloads_KeepSetAndFloatSemantics()
    {
        await using var engine = NewEngine();
        // The shapes a JSON ingress produces for `["red","blue"]` and `2000000000.0` (serialized as 2000000000).
        await engine.SubmitExternalAsync("c1", "Client", "Source", "Seed", Seed("n1", new List<object?> { "red", "blue" }, 2_000_000_000));

        var sink = engine.GetActorState("Sink", "k1")!;
        Assert.Equal(true, sink["matched"]);
        Assert.Equal(["blue", "green", "red"], Assert.IsAssignableFrom<IEnumerable<string>>(sink["tags"]).Order());
        // Integer arithmetic on the Float payload would overflow int32 and fail the turn.
        Assert.Equal(4e9, Assert.IsType<double>(sink["total"]));
    }

    [Fact]
    public async Task PersistedSetAndFloatState_RehydrateWithDeclaredTypes()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-type-fidelity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            await using (var engine = NewEngine(dir))
                await engine.SubmitExternalAsync("c1", "Client", "Source", "Seed", Seed("n1", new HashSet<string> { "red", "blue" }, 1.0));

            await using (var restarted = NewEngine(dir))
            {
                var sink = restarted.GetActorState("Sink", "k1")!;
                Assert.Equal(2.0, Assert.IsType<double>(sink["total"]));

                await restarted.SubmitExternalAsync("c2", "Client", "Source", "Seed", Seed("n2", new List<object?> { "red", "blue" }, 1.0));
                sink = restarted.GetActorState("Sink", "k1")!;
                Assert.Equal(["n1", "n2"], Assert.IsAssignableFrom<IEnumerable<string>>(sink["notes"]).Order());
                Assert.Equal(4.0, Assert.IsType<double>(sink["total"]));
            }

            var spec = AorgParser.Parse(Src);
            var sinkDecl = spec.Actors.Single(a => a.Name == "Sink");
            var file = Directory.EnumerateFiles(dir, "*.actor.json", SearchOption.AllDirectories)
                .Single(f => File.ReadAllText(f).Contains("\"actor_name\":\"Sink\"", StringComparison.Ordinal));
            var entry = ActorStateCodec.DeserializeEntry(File.ReadAllText(file), sinkDecl);
            Assert.IsType<double>(entry.State.Fields["total"]);
            Assert.IsType<HashSet<string>>(entry.State.Fields["tags"]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("2", "Float", typeof(double))]
    [InlineData("2.0", "Int", typeof(int))]
    [InlineData("3000000000", "Int", typeof(long))]
    [InlineData("2", "Float?", typeof(double))]
    [InlineData("\"x\"", "Str", typeof(string))]
    [InlineData("7", null, typeof(int))]
    [InlineData("3000000000", null, typeof(long))]
    public void FromJson_UsesDeclaredScalarType(string json, string? type, Type expected)
        => Assert.IsType(expected, OrgValueTypes.FromJson(json, type));

    private const string ForwarderSrc = """
        org IntBoundary version "0.1.0" {
          msg In(id: Id, n: Int)
          msg Out(id: Id, n: Int)
          actor Fwd keyed_by(id: Id) {
            state { seen: Int = 0 }
            on m: In from Client {
              seen = m.n
              emit Out(m.id, m.n) -> External
            }
          }
        }
        """;

    [Theory]
    [InlineData(3_000_000_000L)]
    [InlineData(1.5)]
    [InlineData("7")]
    [InlineData(true)]
    public void MessagePayloads_RejectAnIntThatIsNotA32BitInteger(object value)
    {
        // The kernel computes a wider integer in unchecked doubles while the verifiers model Int as int32, so a proof
        // that `o.n <= 2147483647` would not hold for a forwarded 3000000000.
        var msg = AorgParser.Parse(ForwarderSrc).Messages.Single(m => m.Name == "In");
        var ex = Assert.Throws<OrgValueTypeException>(() => OrgValueTypes.CoercePayload(new Dictionary<string, object?> { ["id"] = "k", ["n"] = value }, msg));
        Assert.Equal("n", ex.Field);
        Assert.IsType<int>(OrgValueTypes.CoercePayload(new Dictionary<string, object?> { ["id"] = "k", ["n"] = 2.0 }, msg)["n"]);
    }

    [Fact]
    public void Orleans_RejectsAWideIntEnteringTheGrain_ButStillLoadsAStoredOne()
    {
        // A stashed envelope persisted before the int32 rule must not make every later delivery to the actor throw.
        var spec = AorgParser.Parse(ForwarderSrc);
        var json = new Dictionary<string, string> { ["id"] = "\"k\"", ["n"] = "3000000000" };
        Assert.Throws<OrgValueTypeException>(() => AutoOrg.Runtime.Orleans.OrleansWire.DecodePayload(spec, "In", json));
        Assert.Equal(3_000_000_000L, AutoOrg.Runtime.Orleans.OrleansWire.DecodeStoredPayload(spec, "In", json)["n"]);
    }
    [Fact]
    public async Task Ingress_RejectsAnOutOfRangeInt_WithoutRunningTheTurn()
    {
        var spec = AorgParser.Parse(ForwarderSrc);
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(OrgBundle.Build(spec, ForwarderSrc), ProofPolicy.UnsafeUnverified, cfg, [], new AutoRespondRoleTaskHandler());

        await Assert.ThrowsAsync<OrgValueTypeException>(() => engine.SubmitExternalAsync("c1", "Client", "Fwd", "In",
            new Dictionary<string, object?> { ["id"] = "k1", ["n"] = 3_000_000_000L }));
        Assert.Null(engine.GetActorState("Fwd", "k1"));
    }

    [Fact]
    public void FromJson_RestoresSetsWithEvaluatorMemberForms()
    {
        var ints = Assert.IsType<HashSet<string>>(OrgValueTypes.FromJson("[1, 2, 2]", "Set<Int>"));
        Assert.True(ExprEvaluator.ToBool(ExprEvaluator.Evaluate(
            new BinaryExpr("in", new LiteralExpr(2), new IdentExpr("s")), new Dictionary<string, object?> { ["s"] = ints })));
        Assert.Equal(2, ints.Count);
        Assert.Equal(["a", "b"], Assert.IsType<HashSet<string>>(OrgValueTypes.FromJson("[\"b\", \"a\"]", "Set<Str>")).Order());
    }

    [Fact]
    public async Task ExternalOutputs_CoerceDeclaredFieldTypes()
    {
        const string src = """
            org ExtCoerce version "0.1.0" {
              msg In(id: Id, count: Int)
              msg Out(id: Id, amount: Float, tags: Set<Str>)
              actor Worker keyed_by(id: Id) {
                state { sent: Int = 0 }
                on m: In from Client {
                  sent = sent + 1
                  emit Out(m.id, m.count + 1, {"a"}) -> External
                }
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(OrgBundle.Build(spec, src), ProofPolicy.UnsafeUnverified, cfg, [], new AutoRespondRoleTaskHandler());

        ExternalOutputEvent? observed = null;
        engine.OnExternalOutput += ev => observed = ev;

        await engine.SubmitExternalAsync("c1", "Client", "Worker", "In", new Dictionary<string, object?> { ["id"] = "k1", ["count"] = 4 });

        var outputs = engine.GetExternalOutputs("c1");
        Assert.Single(outputs);
        Assert.Equal(5.0, Assert.IsType<double>(outputs[0].Payload["amount"]));
        Assert.IsType<HashSet<string>>(outputs[0].Payload["tags"]);
        Assert.NotNull(observed);
        Assert.Equal(5.0, Assert.IsType<double>(observed!.Payload["amount"]));
    }

    private sealed class DelegateExternDispatcher(Func<string, object?> fn) : IOrgExternDispatcher
    {
        public Task<object?> InvokeAsync(string externName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
            => Task.FromResult(fn(externName));
    }

    private sealed class DelegateToolAdapter(string name, Func<string, object?> fn) : IOrgToolAdapter
    {
        public string ToolName => name;
        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
            => Task.FromResult(fn(opName));
    }

    [Theory]
    [InlineData(3_000_000_000L)]
    [InlineData(-3_000_000_000L)]
    [InlineData(1.5)]
    [InlineData("7")]
    [InlineData(true)]
    public async Task ExternAndTool_OutOfRangeIntResults_FailTurnAsContractViolation(object badReturn)
    {
        const string src = """
            org ReturnCheck version "0.1.0" {
              msg RunExtern(id: Id)
              msg RunTool(id: Id)
              extern fn calc(x: Int) -> Int
              tool CalcTool {
                effect: read_only
                op compute(x: Int) -> Int
              }
              actor Worker keyed_by(id: Id) {
                state { last: Int = 0 }
                on m: RunExtern from Client {
                  let r = extern calc(1)
                  last = r
                }
                on m: RunTool from Client {
                  let r = call CalcTool.compute(1)
                  last = r
                }
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(
            OrgBundle.Build(spec, src),
            ProofPolicy.UnsafeUnverified,
            cfg,
            [new DelegateToolAdapter("CalcTool", _ => badReturn)],
            new AutoRespondRoleTaskHandler(),
            externDispatcher: new DelegateExternDispatcher(_ => badReturn));

        var exExt = await Assert.ThrowsAsync<OrgSecurityViolationException>(() =>
            engine.SubmitExternalAsync("c1", "Client", "Worker", "RunExtern", new Dictionary<string, object?> { ["id"] = "k1" }));
        Assert.Contains("RETURN_TYPE_VIOLATION", exExt.Message);
        Assert.Equal(0, engine.GetActorState("Worker", "k1")!["last"]);

        var exTool = await Assert.ThrowsAsync<OrgSecurityViolationException>(() =>
            engine.SubmitExternalAsync("c2", "Client", "Worker", "RunTool", new Dictionary<string, object?> { ["id"] = "k2" }));
        Assert.Contains("RETURN_TYPE_VIOLATION", exTool.Message);
        Assert.Equal(0, engine.GetActorState("Worker", "k2")!["last"]);
    }

    [Fact]
    public async Task ExternAndTool_InRangeIntegralResults_CoerceToInt32()
    {
        const string src = """
            org ReturnCoerce version "0.1.0" {
              msg RunExtern(id: Id)
              msg RunTool(id: Id)
              extern fn calc(x: Int) -> Int
              tool CalcTool {
                effect: read_only
                op compute(x: Int) -> Int
              }
              actor Worker keyed_by(id: Id) {
                state { total: Int = 0 }
                on m: RunExtern from Client {
                  let r = extern calc(1)
                  total = total + r
                }
                on m: RunTool from Client {
                  let r = call CalcTool.compute(1)
                  total = total + r
                }
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(
            OrgBundle.Build(spec, src),
            ProofPolicy.UnsafeUnverified,
            cfg,
            [new DelegateToolAdapter("CalcTool", _ => 5.0)],
            new AutoRespondRoleTaskHandler(),
            externDispatcher: new DelegateExternDispatcher(_ => 7L));

        await engine.SubmitExternalAsync("c1", "Client", "Worker", "RunExtern", new Dictionary<string, object?> { ["id"] = "k1" });
        await engine.SubmitExternalAsync("c2", "Client", "Worker", "RunTool", new Dictionary<string, object?> { ["id"] = "k1" });
        Assert.Equal(12, Assert.IsType<int>(engine.GetActorState("Worker", "k1")!["total"]));
    }

    [Fact]
    public async Task LegacyStashedEnvelope_WithOutOfRangeInt_ReplaysLenientlyAndMarksNonVerified()
    {
        const string src = """
            org LegacyStash version "0.1.0" {
              msg Unlock(id: Id)
              msg Work(id: Id, n: Int)
              actor Gate keyed_by(id: Id) {
                state {
                  unlocked: Bool = false
                  replayed: Bool = false
                }
                on u: Unlock from Client {
                  unlocked = true
                }
                on w: Work from Client {
                  stash_until unlocked
                  replayed = w.n > 0
                }
              }
            }
            """;
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-legacy-stash-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var spec = AorgParser.Parse(src);
            var store = new JsonDirActorStateStore(Path.Combine(dir, "actors"));
            var legacyEnv = new OrgEnvelope("env_legacy_1", "c_legacy", "Client", "Gate", "Work",
                new Dictionary<string, object?> { ["id"] = "k1", ["n"] = 3_000_000_000L });
            var stashedState = new ActorInstanceState(
                new Dictionary<string, object?> { ["unlocked"] = false, ["replayed"] = false },
                new HashSet<string>(StringComparer.Ordinal),
                [legacyEnv]);
            await store.CommitAsync("Gate", "k1", stashedState);

            var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(),
                BaseDirectory: dir, ActorBinding: new ActorStoreBindingEntry("json_dir", "actors"));
            await using var engine = new OrgFabricEngine(OrgBundle.Build(spec, src), ProofPolicy.UnsafeUnverified, cfg, [], new AutoRespondRoleTaskHandler());

            // Valid submit must succeed without throwing OrgValueTypeException when replaying the legacy stash.
            await engine.SubmitExternalAsync("c2", "Client", "Gate", "Unlock", new Dictionary<string, object?> { ["id"] = "k1" });

            var state = engine.GetActorState("Gate", "k1")!;
            Assert.Equal(true, state["unlocked"]);
            Assert.Equal(true, state["replayed"]);
            Assert.Contains(engine.FlightLog, f => f.EventKind == "LEGACY_UNVERIFIED_REPLAY" && f.Detail.Contains("env_legacy_1"));

            var persisted = await store.LoadOneAsync("Gate", "k1", spec.Actors.Single());
            Assert.NotNull(persisted);
            Assert.Empty(persisted!.PendingBatches);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task LegacyStashedEnvelope_ForwardedFromNonOwnerPod_PreservesReplayProvenance()
    {
        const string src = """
            org LegacyStashCluster version "0.1.0" {
              msg Unlock(id: Id)
              msg Work(id: Id, n: Int)
              actor Gate keyed_by(id: Id) {
                state {
                  unlocked: Bool = false
                  replayed: Bool = false
                }
                on u: Unlock from Client {
                  unlocked = true
                }
                on w: Work from Client {
                  stash_until unlocked
                  replayed = w.n > 0
                }
              }
            }
            """;
        var spec = AorgParser.Parse(src);
        var bundle = OrgBundle.Build(spec, src);
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        var sharedStore = new InMemoryActorStateStore();

        var legacyEnv = new OrgEnvelope("env_legacy_fwd", "c_legacy", "Client", "Gate", "Work",
            new Dictionary<string, object?> { ["id"] = "k1", ["n"] = 3_000_000_000L });
        var unlockedState = new ActorInstanceState(
            new Dictionary<string, object?> { ["unlocked"] = true, ["replayed"] = false },
            new HashSet<string>(["env_unlock"], StringComparer.Ordinal),
            []);
        var unlockEnv = new OrgEnvelope("env_unlock", "c_unlock", "Client", "Gate", "Unlock",
            new Dictionary<string, object?> { ["id"] = "k1" });
        var batch = ActorStateCodec.Materialize(spec.Name, spec.Actors.Single(), "k1", unlockEnv,
            bundle.LawSha256, [], unlockedState, [], [legacyEnv]);
        await sharedStore.CommitAsync("Gate", "k1", unlockedState, batch);

        await using var owner = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, cfg, [], new AutoRespondRoleTaskHandler(), actorStateStore: sharedStore);
        await using var nonOwner = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, cfg, [], new AutoRespondRoleTaskHandler(), actorStateStore: sharedStore);

        bool sawReplayFlag = false;
        nonOwner.ClusterActorForwarder = async (_, _, env, _, ct) =>
        {
            sawReplayFlag = nonOwner.IsForwardingStashReplay;
            await owner.SubmitExternalWithHandoffAsync(env, ct, awaitForwardedCascade: false, stashReplay: sawReplayFlag);
            return true;
        };

        var recovered = await nonOwner.RecoverPendingOutboxesAsync();
        Assert.Equal(1, recovered);
        Assert.True(sawReplayFlag);
        Assert.Equal(true, owner.GetActorState("Gate", "k1")!["replayed"]);
        var persisted = await sharedStore.LoadOneAsync("Gate", "k1", spec.Actors.Single());
        Assert.Empty(persisted!.PendingBatches);
    }
}
