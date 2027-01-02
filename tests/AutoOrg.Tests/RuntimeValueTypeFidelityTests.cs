using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

/// <summary>Values that cross JSON (ingress, outbox batches, persisted state) must keep their declared `.aorg` types.</summary>
public sealed class RuntimeValueTypeFidelityTests
{
    private const string Numbers = """
        org Numbers version "1.0.0"
          msg Put(id: Id, n: Float, items: List<Int>, missing: Float?)
          actor Counter[id: Id] {
            state {
              amount: Float? = 1
              count: Int? = 2.0
              label: Str = ""
              code: Id = ""
              ints: Set<Int> = {}
              floats: Set<Float?> = {}
              values: List<Float> = {}
            }
            on m: Put from Client {
              amount = 2000000000
              label = m.n
              code = m.n
              ints += m.n
              floats += 2
              floats += m.missing
              values = m.items
              count = m.n
            }
          }
        """;

    private static OrgEnvelope Put(double n) => new("e", "c", "Client", "Counter", "Put",
        new Dictionary<string, object?> { ["id"] = "k", ["n"] = n, ["items"] = new List<object?> { 3 }, ["missing"] = null });

    [Fact]
    public void SignedZeroAndStructuredText_AgreeBeforeAndAfterReload()
    {
        var spec = AorgParser.Parse("""
            org Fidelity
              msg Put(id: Id, write: Bool, x: Float, s: Str)
              actor Counter[id: Id] {
                state { f: Set<Float> = {} n: Float = 1 hit: Bool = false label: Str = "" labels: Set<Str> = {} }
                on m: Put from Client {
                  if m.write { f = {2000000000, m.x} n = m.x label = {true, m.s} labels += {true, m.s} }
                  hit = m.x in f && -0.0 in f && 0.0 in {-0.0}
                }
              }
            """);
        const string input = "\U0001F600\u2028\u007F\u0001\n\u200D\uFEFF\"\\";
        const string expected = """[true,"\uD83D\uDE00\u2028\u007F\u0001\n""" + "\u200D" + """\uFEFF\"\\"]""";
        Assert.Equal(expected, OrgValueTypes.Coerce(new object[] { true, input }, "Str"));
        var actor = spec.Actors.Single();
        var kernel = new OrgStepKernel(spec);
        var state = ActorInstanceState.CreateInitial(actor);
        foreach (var write in new[] { true, false })
        {
            var env = Put(-0.0) with { EnvelopeId = write.ToString(), Payload = new Dictionary<string, object?>
                { ["id"] = "k", ["write"] = write, ["x"] = -0.0, ["s"] = input } };
            state = Assert.IsType<Committed>(kernel.BeginTurn(actor, "k", state, env).Advance()).NewState;
            Assert.Equal(true, state.Fields["hit"]);
            Assert.False(double.IsNegative(Assert.IsType<double>(state.Fields["n"])));
            Assert.DoesNotContain(Assert.IsType<HashSet<object?>>(state.Fields["f"]), x => double.IsNegative(Assert.IsType<double>(x)));
            Assert.Equal(expected, state.Fields["label"]);
            Assert.Equal(expected, Assert.Single(Assert.IsType<HashSet<string>>(state.Fields["labels"])));
            var json = ActorStateCodec.SerializeEntry(new ActorPersistedEntry("Counter", "k", state, []));
            state = ActorStateCodec.DeserializeEntry(json, actor).State;
        }
    }

    [Fact]
    public async Task StepTurn_InvalidRestoredIntegerReportsEvaluationError()
    {
        var bundle = OrgBundle.Build(AorgParser.Parse(Numbers), Numbers);
        var response = await new DotNetRuntimeTckAdapter().InvokeAsync("step_turn", new JsonObject
        {
            ["bundle"] = JsonNode.Parse(bundle.ToManifestJson()), ["actorName"] = "Counter", ["key"] = "k",
            ["state"] = new JsonObject { ["fields"] = new JsonObject { ["count"] = 2.5 } },
            ["envelope"] = new JsonObject
            {
                ["envelopeId"] = "e", ["correlationId"] = "c", ["sender"] = "Client",
                ["target"] = "Counter", ["msgType"] = "Put", ["payload"] = new JsonObject()
            }
        });
        Assert.True(response.Ok);
        Assert.Equal("contract_violation", response.Result?["outcome"]?.ToString());
        Assert.Equal("EVAL_ERROR", response.Result?["errorCode"]?.ToString());
    }

    [Theory]
    [InlineData("{m.n + m.n}")]
    [InlineData("{{m.n + m.n}}")]
    public void NonFiniteStructuredText_RollsBack(string expression)
    {
        var spec = AorgParser.Parse(Numbers.Replace("label = m.n", $"label = {expression}")
            .Replace("ints += m.n", "ints += 1").Replace("count = m.n", "count = 1"));
        var actor = spec.Actors.Single();
        var initial = ActorInstanceState.CreateInitial(actor);
        var turn = new OrgStepKernel(spec).BeginTurn(actor, "k", initial, Put(1.7e308));
        Assert.Equal("EVAL_ERROR", Assert.IsType<ContractViolation>(turn.Advance()).Code);
        Assert.Equal(1.0, initial.Fields["amount"]);
    }

    [Fact]
    public void JsonProjection_OrdersNestedSetsButNotLists()
    {
        var value = OrgValueTypes.CoerceState(new[] { new[] { 3, 2 }, new[] { 1 } }, "List<Set<Int>>");
        Assert.Equal("[[2,3],[1]]", JsonSerializer.Serialize(OrgValueTypes.JsonProjection(value)));
    }

    [Fact]
    public void CollectAndRepeatedStructuredAdds_PreserveSetMembership()
    {
        var spec = AorgParser.Parse("""
            org Nested
              msg Put(id: Id, items: List<Int>)
              decision Pick() -> Set<Int> collect { true => {1, 2} true => 2 }
              actor Counter[id: Id] {
                state { nums: Set<Int> = {} groups: Set<List<Int>> = {} }
                on m: Put from Client {
                  nums = Pick()
                  groups += m.items
                  groups += m.items
                }
              }
            """);
        var actor = spec.Actors.Single();
        var kernel = new OrgStepKernel(spec);
        var state = ActorInstanceState.CreateInitial(actor);
        foreach (var n in new[] { 2, 1, 2 })
        {
            var env = Put(n) with { EnvelopeId = Guid.NewGuid().ToString(), Payload = new Dictionary<string, object?> { ["id"] = "k", ["items"] = new[] { n } } };
            state = Assert.IsType<Committed>(kernel.BeginTurn(actor, "k", state, env).Advance()).NewState;
            var json = ActorStateCodec.SerializeEntry(new ActorPersistedEntry("Counter", "k", state, []));
            state = ActorStateCodec.DeserializeEntry(json, actor).State;
        }
        Assert.True(Assert.IsType<HashSet<object?>>(state.Fields["nums"]).SetEquals([1, 2]));
        var groups = Assert.IsType<HashSet<object?>>(state.Fields["groups"]);
        Assert.Equal("[[1],[2]]", JsonSerializer.Serialize(OrgValueTypes.OrderedMembers(groups)));
    }

    [Fact]
    public void Rebase_ReplaysTypedWritesAndMergesTypedSetMembers()
    {
        var spec = AorgParser.Parse(Numbers
            .Replace("actor Counter", "extern wait() -> Int\nreentrant actor Counter")
            .Replace("count = m.n", "count = m.n\nlet result = extern wait()"));
        var actor = spec.Actors.Single();
        var initial = ActorInstanceState.CreateInitial(actor);
        var turn = new OrgStepKernel(spec).BeginTurn(actor, "k", initial, Put(2));
        var effect = Assert.IsType<NeedPreCommitEffect>(turn.Advance());
        var fresh = ActorInstanceState.CreateInitial(actor);
        fresh.Fields["floats"] = new HashSet<object?> { 9 };
        turn.RebaseState(fresh);
        var fields = Assert.IsType<Committed>(turn.Resume(effect.ContinuationId, 0)).NewState.Fields;
        Assert.Equal(2e9, Assert.IsType<double>(fields["amount"]));
        Assert.Equal(2, Assert.IsType<int>(fields["count"]));
        Assert.True(Assert.IsType<HashSet<object?>>(fields["floats"]).SetEquals([9.0, 2.0, null]));
        Assert.Single(Assert.IsType<HashSet<object?>>(fresh.Fields["floats"]));
    }

    [Theory]
    [InlineData(1.25)]
    [InlineData(2147483648.0)]
    [InlineData(-2147483649.0)]
    public void UnrepresentableInt_RollsBackScalarAndCollectionWrites(double n)
    {
        foreach (var source in new[] { Numbers, Numbers.Replace("ints += m.n", "ints += 1") })
        {
            var spec = AorgParser.Parse(source);
            var actor = spec.Actors.Single();
            var initial = ActorInstanceState.CreateInitial(actor);
            var turn = new OrgStepKernel(spec).BeginTurn(actor, "k", initial, Put(n));
            Assert.Equal("EVAL_ERROR", Assert.IsType<ContractViolation>(turn.Advance()).Code);
            Assert.Empty(Assert.IsType<HashSet<object?>>(initial.Fields["ints"]));
            Assert.Equal(1.0, initial.Fields["amount"]);
            Assert.Empty(initial.ProcessedEnvelopeIds);
        }
    }

    [Fact]
    public void FractionalIntDefault_IsRejectedAtCompileTime()
        => Assert.Throws<FormatException>(() => AorgParser.Parse(Numbers.Replace("Int? = 2.0", "Int? = 2.5")));

    [Fact]
    public void NumericState_TypedBeforeAndAfterPersistence()
    {
        var spec = AorgParser.Parse(Numbers);
        var actor = spec.Actors.Single();
        var initial = ActorInstanceState.CreateInitial(actor);
        var turn = new OrgStepKernel(spec).BeginTurn(actor, "k", initial, Put(2.0));
        var state = Assert.IsType<Committed>(turn.Advance()).NewState;
        var json = ActorStateCodec.SerializeEntry(new ActorPersistedEntry("Counter", "k", state, []));
        var loaded = ActorStateCodec.DeserializeEntry(json, actor).State;
        foreach (var fields in new[] { state.Fields, loaded.Fields })
        {
            Assert.Equal(2, Assert.Single(Assert.IsType<HashSet<object?>>(fields["ints"])));
            var floats = Assert.IsType<HashSet<object?>>(fields["floats"]);
            Assert.Contains(null, floats);
            Assert.Contains(2.0, floats);
            Assert.Equal("2", fields["label"]);
            Assert.Equal("2", fields["code"]);
            Assert.Equal(3.0, Assert.Single(Assert.IsType<List<object?>>(fields["values"])));
            Assert.Equal(2, Assert.IsType<int>(fields["count"]));
            Assert.Equal(2e9, Assert.IsType<double>(fields["amount"]));
        }
        Assert.Equal(1.0, Assert.IsType<double>(initial.Fields["amount"]));
        Assert.Equal(2, Assert.IsType<int>(initial.Fields["count"]));
    }

    private const string Src = """
        org TypeFidelity version "0.1.0"
          msg Seed(id: Id, note: Str, tags: Set<Str>, amount: Float)
          msg Relay(id: Id, note: Str, tags: Set<Str>, amount: Float)

          actor Source[id: Id] {
            state { sent: Int = 0 }
            on s: Seed from Client {
              sent = sent + 1
              emit Relay(s.id, s.note, s.tags, s.amount) -> Sink
            }
          }

          actor Sink[id: Id] {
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
        org IntBoundary version "0.1.0"
          msg In(id: Id, n: Int)
          msg Out(id: Id, n: Int)
          actor Fwd[id: Id] {
            state { seen: Int = 0 }
            on m: In from Client {
              seen = m.n
              emit Out(m.id, m.n) -> External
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
    public void Orleans_RejectsAWideIntWhenDecodingPayloads()
    {
        var spec = AorgParser.Parse(ForwarderSrc);
        var json = new Dictionary<string, string> { ["id"] = "\"k\"", ["n"] = "3000000000" };
        Assert.Throws<OrgValueTypeException>(() => AutoOrg.Runtime.Orleans.OrleansWire.DecodePayload(spec, "In", json));
    }

    [Fact]
    public async Task InvalidArgumentsAndScalarFieldsNeverReachExterns()
    {
        const string src = """
            org CheckedInputs
              enum Priority { Low, High }
              msg Work(id: Id, score: Float, flag: Bool, priority: Priority, note: Str, opt: Priority?)
              extern calc(x: Int) -> Int
              actor Worker[id: Id] {
                state { last: Int = 0 }
                on m: Work from Client { let r = extern calc(1) last = r }
              }
            """;
        var calls = 0;
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(OrgBundle.Build(AorgParser.Parse(src), src), ProofPolicy.UnsafeUnverified,
            cfg, [], new AutoRespondRoleTaskHandler(), externDispatcher: new DelegateExternDispatcher(_ => ++calls));
        var payload = new Dictionary<string, object?> { ["id"] = "K", ["score"] = 2, ["flag"] = true,
            ["priority"] = "Low", ["note"] = "ok", ["opt"] = null };
        Task Submit(string correlationId, Dictionary<string, object?> data) =>
            engine.SubmitExternalAsync(correlationId, "Client", "Worker", "Work", data);
        await Assert.ThrowsAsync<ArgumentNullException>("payload", () => Submit("c", null!));
        await Assert.ThrowsAsync<ArgumentNullException>("correlationId", () => Submit(null!, payload));
        await Assert.ThrowsAsync<ArgumentException>("correlationId", () => Submit("", payload));
        foreach (var (field, value) in new (string, object?)[] { ("id", null), ("id", ""), ("score", true),
            ("score", double.NaN), ("flag", 1), ("flag", "true"), ("priority", "low"), ("priority", null),
            ("priority", "Other"), ("note", 1), ("opt", "Bad") })
        {
            var error = await Assert.ThrowsAsync<OrgValueTypeException>(() =>
                Submit("c", new Dictionary<string, object?>(payload) { [field] = value }));
            Assert.Equal(field, error.Field);
        }
        Assert.Equal(0, calls);
        Assert.Null(engine.GetActorState("Worker", "K"));
        await Submit("c", payload);
        Assert.Equal(1, calls);
        Assert.Null(OrgValueTypes.CoerceReturnValue("calc", "Int?", null));
        await Task.WhenAll(engine.DisposeAsync().AsTask(), engine.DisposeAsync().AsTask());
        var disposed = await Assert.ThrowsAsync<ObjectDisposedException>(() => Submit("c", payload));
        Assert.Equal(nameof(OrgFabricEngine), disposed.ObjectName);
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
    public void FromJson_RestoresTypedSetMembers()
    {
        var ints = Assert.IsType<HashSet<object?>>(OrgValueTypes.FromJson("[1, 2, 2]", "Set<Int>"));
        Assert.True(ExprEvaluator.ToBool(ExprEvaluator.Evaluate(
            new BinaryExpr("in", new LiteralExpr(2), new IdentExpr("s")), new Dictionary<string, object?> { ["s"] = ints })));
        Assert.Equal(2, ints.Count);
        Assert.Equal(["a", "b"], Assert.IsType<HashSet<string>>(OrgValueTypes.FromJson("[\"b\", \"a\"]", "Set<Str>")).Order());
    }

    [Fact]
    public async Task ExternalOutputs_CoerceDeclaredFieldTypes()
    {
        const string src = """
            org ExtCoerce version "0.1.0"
              msg In(id: Id, count: Int)
              msg Out(id: Id, amount: Float, tags: Set<Str>)
              actor Worker[id: Id] {
                state { sent: Int = 0 }
                on m: In from Client {
                  sent = sent + 1
                  emit Out(m.id, m.count + 1, {"a"}) -> External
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
    [InlineData(null)]
    public async Task ExternAndTool_OutOfRangeIntResults_FailTurnAsContractViolation(object? badReturn)
    {
        const string src = """
            org ReturnCheck version "0.1.0"
              msg RunExtern(id: Id)
              msg RunTool(id: Id)
              extern calc(x: Int) -> Int
              readonly tool CalcTool {
                compute(x: Int) -> Int
              }
              actor Worker[id: Id] {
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
            org ReturnCoerce version "0.1.0"
              msg RunExtern(id: Id)
              msg RunTool(id: Id)
              extern calc(x: Int) -> Int
              readonly tool CalcTool {
                compute(x: Int) -> Int
              }
              actor Worker[id: Id] {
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
    public async Task StashedEnvelope_WithOutOfRangeInt_FailsReplayAndRemainsPending()
    {
        const string src = """
            org InvalidStash version "0.1.0"
              msg Unlock(id: Id)
              msg Work(id: Id, n: Int)
              actor Gate[id: Id] {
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
            """;
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-invalid-stash-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var spec = AorgParser.Parse(src);
            var store = new JsonDirActorStateStore(Path.Combine(dir, "actors"));
            var invalid = new OrgEnvelope("env_invalid", "c_work", "Client", "Gate", "Work",
                new Dictionary<string, object?> { ["id"] = "k1", ["n"] = 3_000_000_000L });
            var stashedState = new ActorInstanceState(
                new Dictionary<string, object?> { ["unlocked"] = false, ["replayed"] = false },
                new HashSet<string>(StringComparer.Ordinal),
                [invalid]);
            await store.CommitAsync("Gate", "k1", stashedState);

            var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(),
                BaseDirectory: dir, ActorBinding: new ActorStoreBindingEntry("json_dir", "actors"));
            await using var engine = new OrgFabricEngine(OrgBundle.Build(spec, src), ProofPolicy.UnsafeUnverified, cfg, [], new AutoRespondRoleTaskHandler());

            var error = await Assert.ThrowsAsync<OrgValueTypeException>(() =>
                engine.SubmitExternalAsync("c2", "Client", "Gate", "Unlock", new Dictionary<string, object?> { ["id"] = "k1" }));
            Assert.Equal("n", error.Field);

            var state = engine.GetActorState("Gate", "k1")!;
            Assert.Equal(true, state["unlocked"]);
            Assert.Equal(false, state["replayed"]);

            var persisted = await store.LoadOneAsync("Gate", "k1", spec.Actors.Single());
            Assert.NotNull(persisted);
            var batch = Assert.Single(persisted!.PendingBatches);
            Assert.Equal(invalid.EnvelopeId, Assert.Single(batch.ReplayEnvelopes).EnvelopeId);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task StashedEnvelope_RecoveredOnNonOwnerPod_ReplaysOnOwnerBeforeAcknowledgement()
    {
        const string src = """
            org StashCluster version "0.1.0"
              msg Unlock(id: Id)
              msg Work(id: Id, n: Int)
              actor Gate[id: Id] {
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
            """;
        var spec = AorgParser.Parse(src);
        var bundle = OrgBundle.Build(spec, src);
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        var sharedStore = new InMemoryActorStateStore();

        var work = new OrgEnvelope("env_work", "c_work", "Client", "Gate", "Work",
            new Dictionary<string, object?> { ["id"] = "k1", ["n"] = 42 });
        var unlockedState = new ActorInstanceState(
            new Dictionary<string, object?> { ["unlocked"] = true, ["replayed"] = false },
            new HashSet<string>(["env_unlock"], StringComparer.Ordinal),
            []);
        var unlockEnv = new OrgEnvelope("env_unlock", "c_unlock", "Client", "Gate", "Unlock",
            new Dictionary<string, object?> { ["id"] = "k1" });
        var batch = ActorStateCodec.Materialize(spec.Name, spec.Actors.Single(), "k1", unlockEnv,
            bundle.LawSha256, [], unlockedState, [], [work]);
        await sharedStore.CommitAsync("Gate", "k1", unlockedState, batch);

        await using var owner = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, cfg, [], new AutoRespondRoleTaskHandler(), actorStateStore: sharedStore);
        await using var nonOwner = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, cfg, [], new AutoRespondRoleTaskHandler(), actorStateStore: sharedStore);

        var forwarded = new List<string>();
        nonOwner.ClusterActorForwarder = async (hop, ct) =>
        {
            forwarded.Add(hop.Envelope.EnvelopeId);
            await owner.SubmitExternalWithHandoffAsync(hop.Envelope, ct);
            return new ActorForwardResult();
        };

        var recovered = await nonOwner.RecoverPendingOutboxesAsync();
        Assert.Equal(1, recovered);
        Assert.Equal(work.EnvelopeId, Assert.Single(forwarded));
        Assert.Equal(true, owner.GetActorState("Gate", "k1")!["replayed"]);
        var persisted = await sharedStore.LoadOneAsync("Gate", "k1", spec.Actors.Single());
        Assert.Empty(persisted!.PendingBatches);
    }
}
