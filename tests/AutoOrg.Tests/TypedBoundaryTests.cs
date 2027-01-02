using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify.Induction;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>Agent emits and the results actor turns bind hold values of their declared types, as the verifiers assume.</summary>
public sealed class TypedBoundaryTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    private static readonly JsonElement Cases = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(Root, "tests", "fixtures", "values", "typed-boundaries.json"))).RootElement;

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> Enums = Cases.GetProperty("enums")
        .EnumerateObject().ToDictionary(e => e.Name, e => (IReadOnlyList<string>)[.. e.Value.EnumerateArray().Select(v => v.GetString()!)]);

    private const string Gate = """
        org Gate version "1.0"
          enum Tier { Basic, Gold }
          msg Check(id: Id)
          msg Lookup(id: Id)
          msg Discard(id: Id)
          msg Grade(id: Id)
          readonly tool Risk {
            blocked(id: Id) -> Bool
            tier(id: Id) -> Tier
          }
          extern flagged(id: Id) -> Bool
          actor A[id: Id] {
            state { done = false  paid = false  blocked = false  tier: Tier = Basic }
            on m: Check from C {
              done = true
              let b = call Risk.blocked(id)
              if b == false { paid = true }
              if b { blocked = true }
            }
            on m: Lookup from C {
              let b = extern flagged(id)
              blocked = b
            }
            on m: Discard from C {
              call Risk.blocked(id)
              done = true
            }
            on m: Grade from C {
              let t = call Risk.tier(id)
              tier = t
            }
          }
        """;

    private static void AssertSameJson(JsonElement expected, object? actual, JsonElement @case)
    {
        var text = JsonSerializer.Serialize(OrgValueTypes.JsonProjection(actual));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected.GetRawText()), JsonNode.Parse(text)), $"{@case}: got {text}");
    }

    [Fact]
    public void Results_AreCheckedAgainstTheirDeclaredType()
    {
        foreach (var c in Cases.GetProperty("results").EnumerateArray())
        {
            var type = c.GetProperty("type").GetString()!;
            // Host code returns CLR values; JSON transports may hand over the element itself.
            foreach (var value in new[] { OrgValueTypes.FromJson(c.GetProperty("value")), c.GetProperty("value") })
            {
                if (c.TryGetProperty("reject", out _))
                    Assert.Throws<OrgValueTypeException>(() => OrgValueTypes.ValidateReturnValue("tool", type, value, Enums));
                else
                    AssertSameJson(c.GetProperty("expect"), OrgValueTypes.ValidateReturnValue("tool", type, value, Enums), c);
            }
        }
    }

    private enum HostTier { Basic, Gold }

    [Fact]
    public void Results_AcceptHostRepresentations()
    {
        Assert.Equal("Gold", OrgValueTypes.ValidateReturnValue("tool", "Tier", HostTier.Gold, Enums));
        Assert.Equal(7, OrgValueTypes.ValidateReturnValue("tool", "Int64", (short)7, Enums));
        Assert.Equal(2.5, OrgValueTypes.ValidateReturnValue("tool", "Float", 2.5m, Enums));
        Assert.Equal(new object?[] { 1, 2 }, OrgValueTypes.ValidateReturnValue("tool", "List<Int>", new[] { 1, 2 }, Enums));
        Assert.Throws<OrgValueTypeException>(() => OrgValueTypes.ValidateReturnValue("tool", "Float", double.NaN, Enums));
        Assert.Throws<OrgValueTypeException>(() => OrgValueTypes.ValidateReturnValue("tool", "Float", double.PositiveInfinity, Enums));
    }

    [Fact]
    public void TextResults_DecodeToTheDeclaredType()
    {
        foreach (var c in Cases.GetProperty("text").EnumerateArray())
            AssertSameJson(c.GetProperty("expect"),
                OrgValueTypes.DecodeTextResult(c.GetProperty("type").GetString(), c.GetProperty("value").GetString()), c);
    }

    private static StepOutcome Run(string message, Func<OrgStepKernel.TurnSession, object?> result)
    {
        var spec = AorgParser.Parse(Gate);
        var actor = spec.Actors[0];
        var turn = new OrgStepKernel(spec).BeginTurn(actor, "k", ActorInstanceState.CreateInitial(actor),
            new OrgEnvelope("e", "c", "C", "A", message, new Dictionary<string, object?> { ["id"] = "k" }));
        var need = Assert.IsType<NeedPreCommitEffect>(turn.Advance());
        return turn.Resume(need.ContinuationId, result(turn));
    }

    [Theory]
    [InlineData("Check", "false")]
    [InlineData("Check", null)]
    [InlineData("Lookup", 1)]
    [InlineData("Grade", "Platinum")]
    public void Kernel_RollsBackATurnWhoseBoundResultHasTheWrongType(string message, object? result)
        => Assert.Equal("RETURN_TYPE_VIOLATION", Assert.IsType<ContractViolation>(Run(message, _ => result)).Code);

    [Fact]
    public void Kernel_BindsValidResults_AndIgnoresDiscardedOnes()
    {
        Assert.Equal(true, Assert.IsType<Committed>(Run("Check", _ => false)).NewState.Fields["paid"]);
        Assert.Equal("Gold", Assert.IsType<Committed>(Run("Grade", _ => "Gold")).NewState.Fields["tier"]);
        Assert.Equal(true, Assert.IsType<Committed>(Run("Discard", _ => "anything")).NewState.Fields["done"]);
        foreach (var message in new[] { "Check", "Lookup", "Grade" })
            Assert.IsType<Committed>(Run(message, turn => turn.SamplePendingResult("Passed")));
    }

    private static OrgRuntimeConfig Config() => new(
        new Dictionary<string, ModelTierBinding> { ["m"] = new("fake") }, new Dictionary<string, DecisionTierBinding>());

    private static OrgFabricEngine Engine(string source, params IOrgToolAdapter[] tools)
        => new(OrgBundle.Build(AorgParser.Parse(source), source), ProofPolicy.UnsafeUnverified, Config(), tools, new AutoRespondRoleTaskHandler());

    private static CliToolAdapter Echo(string output)
        => new("Risk", new ToolBindingEntry("cli", Command: "echo", Subcommands: new Dictionary<string, string> { ["blocked"] = output }));

    [Fact]
    public async Task CommandOutput_IsReadAsTheDeclaredType()
    {
        await using (var engine = Engine(Gate, Echo("false")))
        {
            await engine.SubmitExternalAsync("c", "C", "A", "Check", new() { ["id"] = "k" });
            Assert.Equal(true, engine.GetActorState("A", "k")!["paid"]);
        }
        await using (var engine = Engine(Gate, Echo("maybe")))
        {
            var ex = await Assert.ThrowsAsync<OrgSecurityViolationException>(() =>
                engine.SubmitExternalAsync("c", "C", "A", "Check", new() { ["id"] = "k" }));
            Assert.Contains("RETURN_TYPE_VIOLATION", ex.Message);
            Assert.Equal(false, engine.GetActorState("A", "k")!["done"]);
        }
    }

    [Fact]
    public async Task MockTools_ReturnDeclaredEnumValues()
    {
        var spec = AorgParser.Parse(Gate);
        await using var engine = Engine(Gate, new RecordingMockToolAdapter(spec.Tools[0]) { Enums = spec.Enums });
        await engine.SubmitExternalAsync("c", "C", "A", "Grade", new() { ["id"] = "k" });
        Assert.Equal("Basic", engine.GetActorState("A", "k")!["tier"]);
    }

    private sealed class ScriptClient(Func<Task> script) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await script();
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"));
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static async Task RunAgentAsync(OrgFabricEngine engine, Func<IReadOnlyDictionary<string, AIFunction>, Task> script)
    {
        Exception? failure = null;
        engine.RegisterExternalAgent("W", shell =>
        {
            var tools = shell.BoundTools.OfType<AIFunction>().ToDictionary(t => t.Name);
            var client = new ScriptClient(async () =>
            {
                try { await script(tools); }
                catch (Exception ex) { failure = ex; }
            });
            return new ChatClientAgent(client, instructions: shell.CompiledInstructions, name: shell.AgentName, tools: shell.BoundTools);
        });
        await engine.SubmitExternalAsync("c", "C", "W", "Work", new() { ["id"] = "k" });
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static async Task<string> EmitAsync(AIFunction tool, Dictionary<string, object?> args)
        => (await tool.InvokeAsync(new AIFunctionArguments(args)))?.ToString() ?? "";

    [Fact]
    public async Task Emits_AreCheckedAgainstTheDeclaredFields()
    {
        var cases = Cases.GetProperty("emits").EnumerateArray().ToList();
        var source = "org Emits version \"1.0\"\nenum Tier { Basic, Gold }\nmsg Work(id: Id)\n"
            + string.Concat(cases.Select((c, i) => $"msg M{i}(v: {c.GetProperty("type").GetString()})\n"))
            + "role Boss\nagent W {\n  model \"m\" turns 100\n  receives Work\n"
            + string.Concat(cases.Select((_, i) => $"  emits M{i} -> External\n"))
            + "  escalates Boss\n  \"work\"\n}\n";
        await using var engine = Engine(source);
        await RunAgentAsync(engine, async tools =>
        {
            for (int i = 0; i < cases.Count; i++)
            {
                var c = cases[i];
                var args = new Dictionary<string, object?>();
                if (c.TryGetProperty("value", out var value)) args["v"] = value;
                var reply = await EmitAsync(tools[$"emit_M{i}_to_External"], args);
                var expected = c.TryGetProperty("reject", out var why)
                    ? $"Rejected: M{i}.v is declared {c.GetProperty("type").GetString()}: {why.GetString()}"
                    : $"Queued M{i} -> External";
                Assert.True(expected == reply, $"{c}: got {reply}");
            }
        });

        var outputs = engine.GetExternalOutputs("c").ToDictionary(o => o.MsgType, o => o.Payload);
        for (int i = 0; i < cases.Count; i++)
        {
            if (cases[i].TryGetProperty("expect", out var expected))
                AssertSameJson(expected, outputs[$"M{i}"].GetValueOrDefault("v"), cases[i]);
            else
                Assert.False(outputs.ContainsKey($"M{i}"));
        }
    }

    [Fact]
    public async Task Emits_DescribeTheirTypes_AndLogRejections()
    {
        const string source = """
            org Emits version "1.0"
              enum Tier { Basic, Gold }
              msg Work(id: Id)
              msg Done(id: Id, approved: Bool, tier: Tier, tags: Set<Tier>, note: Str?)
              role Boss
              agent W {
                model "m" turns 4
                receives Work
                emits Done -> A
                escalates Boss
                "work"
              }
              actor A[id: Id] {
                state { tier: Tier = Basic }
                on m: Done from W { tier = m.tier }
              }
            """;
        await using var engine = Engine(source);
        await RunAgentAsync(engine, async tools =>
        {
            var tool = tools["emit_Done_to_A"];
            var props = tool.JsonSchema.GetProperty("properties");
            Assert.Equal("""["Basic","Gold"]""", props.GetProperty("tier").GetProperty("enum").GetRawText());
            Assert.Equal("array", props.GetProperty("tags").GetProperty("type").GetString());
            Assert.Equal("""["Basic","Gold"]""", props.GetProperty("tags").GetProperty("items").GetProperty("enum").GetRawText());
            Assert.Equal("""["id","approved","tier","tags"]""", tool.JsonSchema.GetProperty("required").GetRawText());

            Assert.Equal("Rejected: Done.approved is declared Bool: Missing required field.",
                await EmitAsync(tool, new() { ["tier"] = "Gold", ["tags"] = new[] { "Gold" } }));
            Assert.Equal("Queued Done -> A",
                await EmitAsync(tool, new() { ["approved"] = true, ["tier"] = "Gold", ["tags"] = new[] { "Gold" } }));
        });
        Assert.Single(engine.FlightLog, f => f.EventKind == "AGENT_EMIT_REJECTED");
        Assert.Equal("Gold", engine.GetActorState("A", "k")!["tier"]);
    }

    [SmtSolverFact]
    public void Proofs_RelyOnCheckedResults()
    {
        const string source = """
            org Proofs version "1.0"
              enum Tier { Basic, Gold }
              msg M(id: Id)
              readonly tool Risk { tier(id: Id) -> Tier }
              actor A[id: Id] {
                state { tier: Tier = Basic }
                on m: M from C {
                  let t = call Risk.tier(id)
                  tier = t
                }
              }
              verify V {
                input C: M -> A
                invariant ValidTier: forall a in A: a.tier == Basic || a.tier == Gold
              }
            """;
        var report = InductiveInvariantProver.Prove(AorgParser.Parse(source), new() { Solver = SmtSolverFactAttribute.Info, BmcDepth = 3 });
        var proof = Assert.Single(report.Obligations);
        Assert.True(proof.Status == InductionStatus.Proved, proof.Detail);
        Assert.True(proof.FuzzValidated, proof.Detail);
    }

    [SmtSolverFact]
    public void Proofs_DeclineResultsTheKernelDoesNotCheck()
    {
        const string source = """
            org Proofs version "1.0"
              msg M(id: Id)
              readonly tool Risk { tier(id: Id) -> Widget }
              actor A[id: Id] {
                state { t = "" }
                on m: M from C {
                  let r = call Risk.tier(id)
                  t = r
                }
              }
              verify V {
                input C: M -> A
                invariant I: forall a in A: is_empty(a.t)
              }
            """;
        var report = InductiveInvariantProver.Prove(AorgParser.Parse(source), new() { Solver = SmtSolverFactAttribute.Info, BmcDepth = 3 });
        var proof = Assert.Single(report.Obligations);
        Assert.True(proof.Status == InductionStatus.Unsupported, proof.Detail);
        Assert.Contains("Widget", proof.Detail);
    }
}
