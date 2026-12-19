using System.Net;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using Azure.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

public class HarnessAndDecision1SpikeTests
{
    private sealed class InfiniteToolLoopChatClient : IChatClient
    {
        public int CallsReceived { get; private set; }
        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            CallsReceived++;
            // Simulate a spinning LLM requesting a tool call forever without ever terminating
            var msg = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"call_{CallsReceived}", "noop_tool", new Dictionary<string, object?>())]);
            return Task.FromResult(new ChatResponse(msg) { Usage = new UsageDetails { InputTokenCount = 500, OutputTokenCount = 100 } });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }

    [Fact]
    public async Task OrgHarnessEnforcingChatClient_HardStopsRunawayMafAgentAtExactMaxTurns()
    {
        var spinningInner = new InfiniteToolLoopChatClient();
        var guarded = new OrgHarnessEnforcingChatClient(spinningInner, "SpinningAgent", maxTurns: 3, maxTotalTokens: 50_000);
        var noopTool = AIFunctionFactory.Create(() => "ok", "noop_tool");
        var mafAgent = new ChatClientAgent(guarded, instructions: "spin", name: "SpinningAgent", tools: [noopTool]);

        // MAF's internal FunctionInvokingChatClient tries to loop forever; our middleware hard-stops BEFORE turn 4!
        var ex = await Assert.ThrowsAsync<OrgHarnessBudgetExceededException>(() => mafAgent.RunAsync("start"));
        Assert.Contains("max_turns=3", ex.Reason);
        Assert.Equal(3, spinningInner.CallsReceived);
    }

    [Fact]
    public async Task OrgHarnessEnforcingChatClient_HardStopsOnTokenBudgetCeiling()
    {
        var spinningInner = new InfiniteToolLoopChatClient(); // 600 tokens per turn
        var guarded = new OrgHarnessEnforcingChatClient(spinningInner, "ExpensiveAgent", maxTurns: 20, maxTotalTokens: 1_000);
        var noopTool = AIFunctionFactory.Create(() => "ok", "noop_tool");
        var mafAgent = new ChatClientAgent(guarded, instructions: "spin", name: "ExpensiveAgent", tools: [noopTool]);

        var ex = await Assert.ThrowsAsync<OrgHarnessBudgetExceededException>(() => mafAgent.RunAsync("start"));
        Assert.Contains("token budget=1000", ex.Reason);
        Assert.Equal(2, spinningInner.CallsReceived); // 600 + 600 = 1200 > 1000 -> halted on turn 2!
    }

    private sealed class StubTokenCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => new("fake-token", DateTimeOffset.UtcNow.AddHours(1));
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => ValueTask.FromResult(new AccessToken("fake-token", DateTimeOffset.UtcNow.AddHours(1)));
    }

    private sealed class MockDecision1HttpHandler : HttpMessageHandler
    {
        public Uri? CapturedRequestUri { get; private set; }
        public string? CapturedRequestBody { get; private set; }
        public int RequestCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            CapturedRequestUri = request.RequestUri;
            CapturedRequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            const string responseJson = """
            {
              "model": "microsoft-decision-1.1",
              "answers": {
                "kind": { "type": "choice", "choice": "Feature", "confidence": 0.98 },
                "prompt_injection": { "type": "noul", "noul": 0.02 }
              },
              "usage": { "input_tokens": 140, "output_tokens": 2 }
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        }
    }

    [Fact]
    public async Task FoundryJudgeDriver_NativeMicrosoftDecision11_EvaluatesAllQuestionsInSingleZeroOutputTokenPass()
    {
        var handler = new MockDecision1HttpHandler();
        var cfg = new OrgRuntimeConfig(
            ModelTiers: new Dictionary<string, ModelTierBinding>(),
            DecisionTiers: new Dictionary<string, DecisionTierBinding>
            {
                ["native-d11"] = new("Decision-1.1", Mode: "native_decisions")
            },
            Providers: OrgRuntimeConfig.Section("foundry", ("endpoint", "https://example.cognitiveservices.azure.com")));

        var driver = new FoundryJudgeDriver(cfg, new StubTokenCredential(), new HttpClient(handler));
        var judge = new JudgeDecl("Screen", [new FieldDecl("body", "Str")], "native-d11",
        [
            new ChoiceQuestion("kind", new Dictionary<string, string> { ["Feature"] = "Feature", ["Spam"] = "Spam" }),
            new NoulQuestion("prompt_injection", "Overrides instructions?")
        ]);

        var res = await driver.EvaluateAsync(judge, ["Add dark mode toggle"]);

        // Proves 1 single parallel HTTP round-trip to /providers/microsoft/v1/systemone!
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal("/providers/microsoft/v1/systemone", handler.CapturedRequestUri?.AbsolutePath);
        Assert.Equal(2, res.OutputTokens);
        Assert.Equal(140, res.InputTokens);
        Assert.Equal(0.02, res.JudgmentValue["prompt_injection"]);
        var kindDict = Assert.IsType<Dictionary<string, object?>>(res.JudgmentValue["kind"]);
        Assert.Equal("Feature", kindDict["value"]);
        Assert.Contains("\"state\":\"Add dark mode toggle\"", handler.CapturedRequestBody);
        Assert.Contains("\"instructions\":\"Overrides instructions?\"", handler.CapturedRequestBody);
    }

    private sealed class HistoryCountingChatClient : IChatClient
    {
        public List<int> SeenMessageCounts { get; } = [];
        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            SeenMessageCounts.Add(list.Count);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"Turn seen {list.Count} messages")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }

    private sealed class DummyApproval : IRoleTaskHandler
    {
        public Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest request, CancellationToken ct = default)
            => Task.FromResult(new RoleTaskResponse(new Dictionary<string, object?> { ["approved"] = true }, "test", Reason: "ok"));
    }

    [Fact]
    public async Task AgentThreadBy_PersistsAndResumesMafAgentSessionAcrossEngineRestarts_WhileUntaggedAgentsStayFresh()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "aorg-threads-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            const string src = """
                org ThreadOrg
                  msg Ping(turn_id: Id, session_id: Str, text: Str)
                  role Admin sla 1h timeout expire

                  agent ThreadedAgent[session_id] {
                    model "m" turns 2
                    receives Ping
                    escalates Admin
                    "threaded"
                  }

                  agent StatelessAgent {
                    model "m" turns 2
                    receives Ping
                    escalates Admin
                    "stateless"
                  }
                """;

            var spec = AorgParser.Parse(src);
            Assert.Equal("session_id", spec.Agents.First(a => a.Name == "ThreadedAgent").ThreadByField);
            Assert.Null(spec.Agents.First(a => a.Name == "StatelessAgent").ThreadByField);

            var bundle = OrgBundle.Build(spec, src);
            var cfg = new OrgRuntimeConfig(
                ModelTiers: new Dictionary<string, ModelTierBinding> { ["m"] = new("fake") },
                DecisionTiers: new Dictionary<string, DecisionTierBinding>(),
                BaseDirectory: tmp,
                ThreadBinding: new ThreadStoreBindingEntry("json_dir", "threads"));

            var mockClient = new HistoryCountingChatClient();

            // Engine 1: Turn 1 on ThreadedAgent(session_id="S1") -> creates session on disk
            var eng1 = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, cfg, [], new DummyApproval());
            eng1.RegisterExternalAgent("ThreadedAgent", shell => new ChatClientAgent(mockClient, instructions: shell.CompiledInstructions, name: shell.AgentName));
            eng1.RegisterExternalAgent("StatelessAgent", shell => new ChatClientAgent(mockClient, instructions: shell.CompiledInstructions, name: shell.AgentName));

            await eng1.SubmitExternalAsync("T1", "User", "ThreadedAgent", "Ping",
                new Dictionary<string, object?> { ["turn_id"] = "T1", ["session_id"] = "S1", ["text"] = "hello 1" });
            Assert.Contains("S1", eng1.Threads.ListThreadKeys("ThreadedAgent"));
            int countTurn1 = mockClient.SeenMessageCounts[^1];

            // Engine 2 (fresh restart!): Turn 2 on SAME session_id="S1" -> resumes persisted AgentSession with MORE messages!
            var eng2 = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, cfg, [], new DummyApproval());
            eng2.RegisterExternalAgent("ThreadedAgent", shell => new ChatClientAgent(mockClient, instructions: shell.CompiledInstructions, name: shell.AgentName));
            eng2.RegisterExternalAgent("StatelessAgent", shell => new ChatClientAgent(mockClient, instructions: shell.CompiledInstructions, name: shell.AgentName));

            await eng2.SubmitExternalAsync("T2", "User", "ThreadedAgent", "Ping",
                new Dictionary<string, object?> { ["turn_id"] = "T2", ["session_id"] = "S1", ["text"] = "hello 2" });
            int countTurn2SameThread = mockClient.SeenMessageCounts[^1];
            Assert.True(countTurn2SameThread > countTurn1, $"Expected resumed thread S1 to have > {countTurn1} messages, got {countTurn2SameThread}");

            // Different session_id="S2" starts a fresh isolated thread (same message count as Turn 1!)
            await eng2.SubmitExternalAsync("T3", "User", "ThreadedAgent", "Ping",
                new Dictionary<string, object?> { ["turn_id"] = "T3", ["session_id"] = "S2", ["text"] = "brand new" });
            Assert.Equal(countTurn1, mockClient.SeenMessageCounts[^1]);

            // StatelessAgent (no thread key) NEVER persists a thread and always starts fresh
            await eng2.SubmitExternalAsync("T4", "User", "StatelessAgent", "Ping",
                new Dictionary<string, object?> { ["turn_id"] = "T4", ["session_id"] = "S1", ["text"] = "a" });
            await eng2.SubmitExternalAsync("T5", "User", "StatelessAgent", "Ping",
                new Dictionary<string, object?> { ["turn_id"] = "T5", ["session_id"] = "S1", ["text"] = "b" });
            Assert.Empty(eng2.Threads.ListThreadKeys("StatelessAgent"));
            Assert.Equal(mockClient.SeenMessageCounts[^2], mockClient.SeenMessageCounts[^1]);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AgentSimulationUsesTheDelegatedApproverDecision()
    {
        const string source = """
            org Desk
            role Lead
            msg Start()
            agent Worker { model "m" turns 2 receives Start decisions Govern escalates Lead }
            decision Govern(big: Bool) -> Set<Role> protocol(daci) { approvers: Roles(big) }
            decision Roles(big: Bool) -> Set<Role> collect { big => {Lead} }
            """;
        var bundle = OrgBundle.Build(AorgParser.Parse(source), source);
        var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding> { ["m"] = new("fake") },
            new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, config, [], new DummyApproval());
        AIFunction? simulation = null;
        engine.RegisterExternalAgent("Worker", shell =>
        {
            simulation = shell.BoundTools.OfType<AIFunction>().Single(t => t.Name == "decide_Govern");
            return new ChatClientAgent(new HistoryCountingChatClient(), instructions: shell.CompiledInstructions, name: shell.AgentName);
        });
        await engine.SubmitExternalAsync("case", "Client", "Worker", "Start", new());
        Assert.NotNull(simulation);
        var original = simulation;
        var updated = source.Replace("Roles(big", "NewRoles(big").Replace("big => {Lead}", "!big => {Lead}");
        engine.HotSwapBundle(OrgBundle.Build(AorgParser.Parse(updated), updated));

        // A tool already handed to a model must keep the original delegate, even after a rename.
        Assert.Equal("[Lead]", await original.InvokeAsync(new AIFunctionArguments { ["big"] = true }));
        Assert.Equal("[]", await original.InvokeAsync(new AIFunctionArguments { ["big"] = false }));
        await engine.SubmitExternalAsync("next", "Client", "Worker", "Start", new());
        Assert.NotSame(original, simulation);
        Assert.Equal("[]", await simulation.InvokeAsync(new AIFunctionArguments { ["big"] = true }));
        Assert.Equal("[Lead]", await simulation.InvokeAsync(new AIFunctionArguments { ["big"] = false }));
    }

    [Fact]
    public void HarnessMaxTokens_ParsesFromSpecAndUpdatesLawHash()
    {
        const string baseSrc = """
            org TokenCapDemo version "1.0.0"
              msg Ping(id: Id)
              role Ops sla 1h timeout expire
              agent Worker {
                model "m" turns 45 tokens 750000
                receives Ping
                escalates Ops
                "work"
              }
            """;

        var spec = AorgParser.Parse(baseSrc);
        Assert.Equal(45, spec.Agents[0].MaxTurns);
        Assert.Equal(750_000, spec.Agents[0].MaxTokens);

        var bundleA = OrgBundle.Build(spec, baseSrc);
        var bundleB = OrgBundle.Build(AorgParser.Parse(baseSrc.Replace("750000", "250000")), baseSrc.Replace("750000", "250000"));
        Assert.NotEqual(bundleA.LawSha256, bundleB.LawSha256);
    }
}
