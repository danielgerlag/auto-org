using System.Buffers;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

public sealed class ThreadCompactionTests
{
    private sealed class RecordingChatClient(string replyText = "ok") : IChatClient
    {
        public List<List<ChatMessage>> CapturedCalls { get; } = [];
        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            CapturedCalls.Add(messages.ToList());
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, replyText)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }

    private sealed class CustomTestCompactor : IThreadCompactor
    {
        public Task<IReadOnlyList<ChatMessage>> CompactAsync(string agentName, IReadOnlyList<ChatMessage> conversationMessages, CompactionBindingEntry policy, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ChatMessage>>([new ChatMessage(ChatRole.User, $"CUSTOM({agentName}:{conversationMessages.Count})")]);
    }

    [Fact]
    public void BindingsLoader_ParsesThreadAndPerAgentCompactionAndValidatesBounds()
    {
        const string toml = """
            [foundry]
            endpoint = "https://example.invalid"

            [threads]
            backend = "json_dir"
            path = "./threads"

            [threads.compaction]
            strategy = "summarize"
            trigger_tokens = 32000
            trigger_ratio = 0.75
            keep_last_turns = 4
            summarizer_tier = "fast-llm"

            [agents.ComplianceAgent.compaction]
            strategy = "none"
            """;

        var cfg = OrgBindingsLoader.Parse(toml);
        Assert.NotNull(cfg.ThreadCompaction);
        Assert.Equal("summarize", cfg.ThreadCompaction!.Strategy);
        Assert.Equal(32_000, cfg.ThreadCompaction.TriggerTokens);
        Assert.Equal(0.75, cfg.ThreadCompaction.TriggerRatio);
        Assert.Equal(4, cfg.ThreadCompaction.KeepLastTurns);
        Assert.Equal("fast-llm", cfg.ThreadCompaction.SummarizerTier);
        Assert.Equal("none", cfg.AgentCompactionBindings["ComplianceAgent"].Strategy);

        var rtCfg = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding>(),
            new Dictionary<string, DecisionTierBinding>(),
            ThreadCompaction: cfg.ThreadCompaction,
            AgentCompactions: cfg.AgentCompactionBindings);
        Assert.Equal("summarize", rtCfg.ResolveCompaction("ChatAgent")!.Strategy);
        Assert.Equal("none", rtCfg.ResolveCompaction("ComplianceAgent")!.Strategy);

        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("""
            [threads.compaction]
            strategy = "bogus"
            """));
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("""
            [threads.compaction]
            strategy = "sliding_window"
            trigger_ratio = 1.5
            """));
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("""
            [threads.compaction]
            strategy = "prune_tools"
            keep_last_turns = 0
            """));
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("""
            [threads.compaction]
            strategy = "prune_tools"
            max_tool_result_chars = 0
            """));
    }

    [Fact]
    public async Task CompactingChatClient_SupportsSlidingWindowSummarizeCachingCustomAndCopilotInfiniteSessions()
    {
        static List<ChatMessage> MakeLongHistory() =>
        [
            new(ChatRole.System, "SYSTEM DIRECTIVE"),
            new(ChatRole.User, new string('A', 200)),
            new(ChatRole.Assistant, new string('B', 200)),
            new(ChatRole.User, new string('C', 200)),
            new(ChatRole.Assistant, new string('D', 200)),
            new(ChatRole.User, "RECENT_USER_TURN"),
            new(ChatRole.Assistant, "RECENT_ASSISTANT_TURN")
        ];

        // 1. sliding_window trims head while preserving system prompt + last 1 turn
        var innerWin = new RecordingChatClient();
        string? winLog = null;
        var winClient = new CompactingChatClient(
            innerWin, "ChatAgent",
            new CompactionBindingEntry("sliding_window", TriggerTokens: 50, KeepLastTurns: 1),
            onCompacted: d => winLog = d);
        await winClient.GetResponseAsync(MakeLongHistory());
        var sentWin = Assert.Single(innerWin.CapturedCalls);
        Assert.Equal(ChatRole.System, sentWin[0].Role);
        Assert.Contains("Sliding-Window Compaction", sentWin[1].Text);
        Assert.Equal("RECENT_USER_TURN", sentWin[2].Text);
        Assert.Equal("RECENT_ASSISTANT_TURN", sentWin[3].Text);
        Assert.Contains("sliding_window", winLog);

        // 2. summarize calls summarizerClient ONCE and caches identical prefix on repeated turns
        var innerSum = new RecordingChatClient();
        var summarizer = new RecordingChatClient("KEY SUMMARY: A, B, C, D");
        var sumClient = new CompactingChatClient(
            innerSum, "ChatAgent",
            new CompactionBindingEntry("summarize", TriggerTokens: 50, KeepLastTurns: 1),
            summarizerClient: summarizer);
        await sumClient.GetResponseAsync(MakeLongHistory());
        await sumClient.GetResponseAsync(MakeLongHistory());
        Assert.Single(summarizer.CapturedCalls); // Cached!
        Assert.Contains("KEY SUMMARY: A, B, C, D", innerSum.CapturedCalls[0][1].Text);

        // 3. Custom IThreadCompactor escape hatch
        var innerCustom = new RecordingChatClient();
        var customClient = new CompactingChatClient(
            innerCustom, "CustomAgent",
            new CompactionBindingEntry("summarize", TriggerTokens: 50, KeepLastTurns: 1),
            customCompactor: new CustomTestCompactor());
        await customClient.GetResponseAsync(MakeLongHistory());
        Assert.Equal("CUSTOM(CustomAgent:6)", innerCustom.CapturedCalls[0][1].Text);

        // 4. Copilot SDK maps CompactionBindingEntry onto SessionConfig.InfiniteSessions
        var spec = AorgParser.Parse("""
            org CompactDemo version "1.0.0"
              msg Go(id: Id)
              role Ops sla 1h timeout expire
              agent Coder {
                model "c" turns 4
                receives Go
                escalates Ops
                "work"
              }
            """);
        var tier = new ModelTierBinding("gpt-5.3-codex", Provider: "copilot_sdk");
        var cfgDisabled = CopilotSdkAgentHost.BuildSessionConfig(spec.Agents[0], tier, null, Path.GetTempPath(), "dir", [], compaction: new CompactionBindingEntry("none"));
        Assert.NotNull(cfgDisabled.InfiniteSessions);
        Assert.False(cfgDisabled.InfiniteSessions!.Enabled);

        var cfgEnabled = CopilotSdkAgentHost.BuildSessionConfig(spec.Agents[0], tier, null, Path.GetTempPath(), "dir", [], compaction: new CompactionBindingEntry("summarize", TriggerRatio: 0.72));
        Assert.NotNull(cfgEnabled.InfiniteSessions);
        Assert.True(cfgEnabled.InfiniteSessions!.Enabled);
        Assert.Equal(0.72, cfgEnabled.InfiniteSessions.BackgroundCompactionThreshold);
    }

    [Fact]
    public async Task AgentThreadJson_NormalizesJsonbReorderedMetadataAndResumesMultiTurnChatClientAgent()
    {
        static string SortKeysLikePostgresJsonb(JsonElement root)
        {
            static void Write(Utf8JsonWriter w, JsonElement el)
            {
                switch (el.ValueKind)
                {
                    case JsonValueKind.Object:
                        w.WriteStartObject();
                        foreach (var prop in el.EnumerateObject()
                            .OrderBy(p => p.Name.Length)
                            .ThenBy(p => p.Name, StringComparer.Ordinal))
                        {
                            w.WritePropertyName(prop.Name);
                            Write(w, prop.Value);
                        }
                        w.WriteEndObject();
                        break;
                    case JsonValueKind.Array:
                        w.WriteStartArray();
                        foreach (var item in el.EnumerateArray()) Write(w, item);
                        w.WriteEndArray();
                        break;
                    default:
                        el.WriteTo(w);
                        break;
                }
            }

            var buf = new ArrayBufferWriter<byte>();
            using (var w = new Utf8JsonWriter(buf)) Write(w, root);
            return System.Text.Encoding.UTF8.GetString(buf.WrittenSpan);
        }

        // Turn 1: serialize a real ChatClientAgent session containing polymorphic AIContent ($type).
        var client = new RecordingChatClient("turn-reply");
        AIAgent agent = new ChatClientAgent(client, instructions: "You are helpful.", name: "ThreadAgent");
        var session1 = await agent.CreateSessionAsync();
        await agent.RunAsync("first turn message", session1);
        var serialized1 = await agent.SerializeSessionAsync(session1);

        // Simulate PostgreSQL JSONB reordering keys by (length, lexicographical), which moves "$type" after "text".
        var jsonbText = SortKeysLikePostgresJsonb(serialized1);
        Assert.Contains("\"$type\"", jsonbText);

        // Unnormalized JSONB output fails polymorphic deserialization on Turn 2.
        using (var rawDoc = JsonDocument.Parse(jsonbText))
        {
            var brokenSession = await agent.DeserializeSessionAsync(rawDoc.RootElement.Clone());
            await Assert.ThrowsAsync<JsonException>(() => agent.RunAsync("second turn message", brokenSession));
        }

        // Normalized JSONB output resumes Turn 2 and Turn 3 cleanly with full conversation history.
        var normalized1 = AgentThreadJson.ParseNormalized(jsonbText);
        var session2 = await agent.DeserializeSessionAsync(normalized1);
        await agent.RunAsync("second turn message", session2);
        var serialized2 = await agent.SerializeSessionAsync(session2);

        var normalized2 = AgentThreadJson.ParseNormalized(SortKeysLikePostgresJsonb(serialized2));
        var session3 = await agent.DeserializeSessionAsync(normalized2);
        await agent.RunAsync("third turn message", session3);

        var lastTurnMessages = client.CapturedCalls[^1].Select(m => m.Text).ToList();
        Assert.Contains("first turn message", lastTurnMessages);
        Assert.Contains("second turn message", lastTurnMessages);
        Assert.Contains("third turn message", lastTurnMessages);
    }

    [Fact]
    public void AgentThreadJson_NormalizesNestedMetadataOrderAndLeavesNonMetadataKeysAlone()
    {
        const string input = """
            {
              "text": "hello",
              "$custom": "keep-regular",
              "$values": [
                { "name": "fn", "$type": "functionCall", "$id": "1" }
              ],
              "$type": "wrapper",
              "$id": "root"
            }
            """;

        var normalized = AgentThreadJson.ParseNormalized(input);
        var rootKeys = normalized.EnumerateObject().Select(p => p.Name).ToList();
        Assert.Equal(["$id", "$type", "$values", "text", "$custom"], rootKeys);

        var nestedKeys = normalized.GetProperty("$values")[0].EnumerateObject().Select(p => p.Name).ToList();
        Assert.Equal(["$id", "$type", "name"], nestedKeys);

        // Already-ordered element is a no-op.
        Assert.Equal(normalized.GetRawText(), AgentThreadJson.NormalizeMetadataPropertyOrder(normalized).GetRawText());
    }

    [Fact]
    public async Task CompactingChatClient_CompactsSingleTurnToolLoopAndPrunesOldToolResults()
    {
        static List<ChatMessage> MakeSingleTurnToolLoop() =>
        [
            new(ChatRole.System, "SYS"),
            new(ChatRole.User, "Audit this repository"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "RepoWorkspace_read_file")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", new string('X', 400))]),
            new(ChatRole.Assistant, [new FunctionCallContent("c2", "RepoWorkspace_read_file")]),
            new(ChatRole.Tool, [new FunctionResultContent("c2", new string('Y', 400))]),
            new(ChatRole.Assistant, [new FunctionCallContent("c3", "RepoWorkspace_read_file")]),
            new(ChatRole.Tool, [new FunctionResultContent("c3", "RECENT_TOOL_OUTPUT")])
        ];

        // 1. prune_tools replaces old tool outputs while keeping initial User prompt + recent tool step intact
        var innerPrune = new RecordingChatClient();
        string? pruneLog = null;
        var pruneClient = new CompactingChatClient(
            innerPrune, "ScannerAgent",
            new CompactionBindingEntry("prune_tools", TriggerTokens: 50, KeepLastTurns: 1),
            onCompacted: d => pruneLog = d);
        await pruneClient.GetResponseAsync(MakeSingleTurnToolLoop());
        var sentPrune = Assert.Single(innerPrune.CapturedCalls);
        Assert.Equal("Audit this repository", sentPrune[1].Text);
        Assert.Contains("Pruned earlier tool result", sentPrune[3].Contents.OfType<FunctionResultContent>().Single().Result?.ToString());
        Assert.Equal("RECENT_TOOL_OUTPUT", sentPrune[^1].Contents.OfType<FunctionResultContent>().Single().Result?.ToString());
        Assert.Contains("prune_tools", pruneLog);

        // 2. sliding_window falls back to intra-turn tool step boundaries when only 1 User turn exists
        var innerWin = new RecordingChatClient();
        var winClient = new CompactingChatClient(
            innerWin, "ScannerAgent",
            new CompactionBindingEntry("sliding_window", TriggerTokens: 50, KeepLastTurns: 1));
        await winClient.GetResponseAsync(MakeSingleTurnToolLoop());
        var sentWin = Assert.Single(innerWin.CapturedCalls);
        Assert.Equal("Audit this repository", sentWin[1].Text);
        Assert.Contains("Sliding-Window Compaction", sentWin[2].Text);
        Assert.Equal("RECENT_TOOL_OUTPUT", sentWin[^1].Contents.OfType<FunctionResultContent>().Single().Result?.ToString());

        // 3. TruncateToolResult preserves head & tail with omission marker, and bindings parse max_tool_result_chars
        var truncated = CompactingChatClient.TruncateToolResult("HEAD_" + new string('M', 200) + "_TAIL", 40);
        Assert.StartsWith("HEAD_", truncated);
        Assert.EndsWith("_TAIL", truncated);
        Assert.Contains("truncated", truncated);

        var parsed = OrgBindingsLoader.Parse("""
            [threads.compaction]
            strategy = "prune_tools"
            keep_last_turns = 1
            max_tool_result_chars = 8000
            """);
        Assert.Equal("prune_tools", parsed.ThreadCompaction!.Strategy);
        Assert.Equal(1, parsed.ThreadCompaction.KeepLastTurns);
        Assert.Equal(8000, parsed.ThreadCompaction.MaxToolResultChars);
    }

    private sealed class OptionsRecordingChatClient : IChatClient
    {
        public List<(List<ChatMessage> Messages, ChatOptions? Options)> Calls { get; } = [];
        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls.Add((messages.ToList(), options));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }

    [Fact]
    public async Task OrgHarnessEnforcingChatClient_WarnsOnPenultimateTurnAndRestrictsToolsOnFinalTurn()
    {
        var inner = new OptionsRecordingChatClient();
        var harness = new OrgHarnessEnforcingChatClient(inner, "ScannerAgent", maxTurns: 3, maxTotalTokens: 100_000);
        var opts = new ChatOptions
        {
            Tools =
            [
                AIFunctionFactory.Create(() => "files", "RepoWorkspace_list_files"),
                AIFunctionFactory.Create(() => "sent", "emit_KimiReport_to_ScanCoordinator")
            ]
        };
        ChatMessage[] baseMsgs = [new(ChatRole.User, "scan")];

        // Turn 1: normal, all tools available, no warning
        await harness.GetResponseAsync(baseMsgs, opts);
        Assert.Equal(2, inner.Calls[0].Options!.Tools!.Count);
        Assert.Single(inner.Calls[0].Messages);

        // Turn 2 (penultimate): budget notice injected as system message, all tools still available
        await harness.GetResponseAsync(baseMsgs, opts);
        Assert.Equal(2, inner.Calls[1].Options!.Tools!.Count);
        Assert.Equal(ChatRole.System, inner.Calls[1].Messages[0].Role);
        Assert.Contains("Budget notice", inner.Calls[1].Messages[0].Text);

        // Turn 3 (final): wrap-up notice injected as system message AND tools restricted to emit_*/escalate_*
        await harness.GetResponseAsync(baseMsgs, opts);
        var finalTools = Assert.Single(inner.Calls[2].Options!.Tools!);
        Assert.Equal("emit_KimiReport_to_ScanCoordinator", finalTools.Name);
        Assert.Equal(ChatRole.System, inner.Calls[2].Messages[0].Role);
        Assert.Contains("Final turn reached", inner.Calls[2].Messages[0].Text);

        // Turn 4: hard ceiling still throws
        await Assert.ThrowsAsync<OrgHarnessBudgetExceededException>(() => harness.GetResponseAsync(baseMsgs, opts));
    }

    private sealed class FlakyRateLimitChatClient(int failCount) : IChatClient
    {
        public int Attempts { get; private set; }
        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Attempts++;
            if (Attempts <= failCount)
                throw new HttpRequestException("Rate limit exceeded", null, System.Net.HttpStatusCode.TooManyRequests);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "recovered")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }

    [Fact]
    public async Task OrgHarnessEnforcingChatClient_RetriesHttp429WithoutDoubleCountingTurns()
    {
        var flaky = new FlakyRateLimitChatClient(failCount: 2);
        var retries = new List<(int Status, int Attempt)>();
        var harness = new OrgHarnessEnforcingChatClient(
            flaky,
            "ScannerAgent",
            maxTurns: 2,
            maxTotalTokens: 100_000,
            onRateLimitRetry: (status, _, attempt) => retries.Add((status, attempt)),
            maxRateLimitRetries: 3,
            delayAsync: (_, _) => Task.CompletedTask);

        var resp = await harness.GetResponseAsync([new ChatMessage(ChatRole.User, "scan")]);
        Assert.Equal("recovered", resp.Text);
        Assert.Equal(3, flaky.Attempts);
        Assert.Equal(1, harness.TurnsUsed); // Retries must not consume additional turns!
        Assert.Equal([(429, 1), (429, 2)], retries);
    }
}
