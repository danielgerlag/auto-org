using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace AutoOrg.Tests;

public sealed class AgentEmitCorrelationPinningTests
{
    private const string Source = """
        org EmitPinning version "1.0" {
          msg Job(id: Id, note: Str)
          msg Result(id: Id, ref: Id, note: Str)
          role Ops { sla: 1h on_timeout -> default_reject }
          agent Worker {
            harness { model: tier("m"), max_turns: 4 }
            memory_groups: []
            tools: []
            decisions: []
            receives: [Job]
            emits: [Result -> Sink]
            escalates_to: Ops
            directive: "emit the result"
          }
          actor Sink keyed_by(id: Id) {
            state { results: Int = 0 }
            on r: Result from Worker { results = results + 1 }
          }
        }
        """;

    /// <summary>Plays one scripted emit call per turn and records the tool results it is shown.</summary>
    private sealed class ScriptedEmitClient(params Dictionary<string, object?>[] calls) : IChatClient
    {
        public List<string> ToolResults { get; } = [];

        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var results = messages.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).ToList();
            if (results.Count > ToolResults.Count)
                ToolResults.AddRange(results.Skip(ToolResults.Count).Select(r => r.Result?.ToString() ?? ""));
            var reply = results.Count < calls.Length
                ? new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"call_{results.Count}", "emit_Result_to_Sink", calls[results.Count])])
                : new ChatMessage(ChatRole.Assistant, "done");
            return Task.FromResult(new ChatResponse(reply));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
                yield return update;
        }
    }

    private static Dictionary<string, object?> Emit(string? id, string reference)
    {
        var args = new Dictionary<string, object?> { ["ref"] = reference, ["note"] = "x" };
        if (id is not null) args["id"] = id;
        return args;
    }

    private static async Task<(OrgFabricEngine Engine, ScriptedEmitClient Client)> RunAsync(bool pin, params Dictionary<string, object?>[] calls)
    {
        var bundle = OrgBundle.Build(AorgParser.Parse(Source), Source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        var cfg = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding> { ["m"] = new("fake") },
            new Dictionary<string, DecisionTierBinding>()) { PinAgentCorrelationKeys = pin };
        var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [], new AutoApproveHumanHandler());
        var client = new ScriptedEmitClient(calls);
        engine.RegisterExternalAgent("Worker", shell =>
            new ChatClientAgent(client, instructions: shell.CompiledInstructions, name: shell.AgentName, tools: shell.BoundTools));
        await engine.SubmitExternalAsync("corr", "Client", "Worker", "Job", new() { ["id"] = "k", ["note"] = "in" }, envelopeId: "task-1");
        return (engine, client);
    }

    [Fact]
    public async Task MismatchedCorrelationKey_IsRejected_NotEnqueued_AndEscalates()
    {
        var (engine, client) = await RunAsync(true, Emit("other", "r"));
        await using var _ = engine;

        Assert.Null(engine.GetActorState("Sink", "other"));
        Assert.Null(engine.GetActorState("Sink", "k"));
        Assert.Equal(
            ["Rejected: field 'id' is pinned to the inbound correlation key 'k' (got 'other'). Re-emit with id='k'."],
            client.ToolResults);
        Assert.Contains(engine.FlightLog, f => f.EventKind == "AGENT_EMIT_REJECTED");
        Assert.DoesNotContain(engine.FlightLog, f => f.EventKind == "AGENT_EMIT");
        Assert.Contains("Ops:corr:AgentDidNotEmit", engine.Escalations);
    }

    [Fact]
    public async Task OmittedCorrelationKey_IsFilledIn_AndOtherFieldsStayFree()
    {
        var (engine, client) = await RunAsync(true,
            Emit("other", "r"),
            Emit(null, "free"));
        await using var _ = engine;

        Assert.StartsWith("Rejected:", client.ToolResults[0]);
        Assert.StartsWith("Queued", client.ToolResults[1]);
        Assert.Equal(1, engine.GetActorState("Sink", "k")!["results"]);
        Assert.Null(engine.GetActorState("Sink", "other"));
        Assert.Empty(engine.Escalations);
    }

    [Fact]
    public async Task OptOut_RestoresUnpinnedEmits()
    {
        var (engine, client) = await RunAsync(false, Emit("other", "r"));
        await using var _ = engine;

        Assert.StartsWith("Queued", Assert.Single(client.ToolResults));
        Assert.Equal(1, engine.GetActorState("Sink", "other")!["results"]);
        Assert.DoesNotContain(engine.FlightLog, f => f.EventKind == "AGENT_EMIT_REJECTED");
    }
}
