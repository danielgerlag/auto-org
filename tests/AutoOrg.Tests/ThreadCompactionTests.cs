using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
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
            org CompactDemo version "1.0.0" {
              msg Go(id: Id)
              role Ops { sla: 1h on_timeout -> default_reject }
              agent Coder {
                harness { model: tier("c"), max_turns: 4 }
                tools: []
                decisions: []
                receives: [Go]
                emits: []
                escalates_to: Ops
                directive: "work"
              }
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
}
