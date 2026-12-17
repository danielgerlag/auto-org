using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Maf;
using Xunit;

namespace AutoOrg.Tests;

public sealed class LlmMockIntegrationTests
{
    [Fact]
    public async Task FoundryAgentEmitsThroughLlmMock()
    {
        if (Environment.GetEnvironmentVariable("AUTOORG_RUN_EMULATORS") != "1")
            return;

        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AutoOrg.slnx")))
            root = root.Parent;
        var repoPath = root?.FullName ?? throw new DirectoryNotFoundException("Could not locate AutoOrg.slnx");
        var bundle = OrgBundle.FromManifestJson(
            await File.ReadAllTextAsync(Path.Combine(repoPath, "infra", "e2e", "llm-mock.orgir.json")),
            ProofPolicy.DevBfs);
        var config = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding> { ["reply"] = new("gpt-4o", "chat_completions") },
            new Dictionary<string, DecisionTierBinding>(),
            OrgRuntimeConfig.Section("foundry", ("endpoint", "http://127.0.0.1:18130"), ("api_key", "sk-mock-key-01")));

        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, config, [],
            new AutoRespondRoleTaskHandler(), modelDrivers: [new FoundryChatDriverFactory().Create(config)]);
        await engine.SubmitExternalAsync("mock-turn", "Client", "ReplyAgent", "Ask", new() { ["prompt"] = "hello" });

        Assert.Contains(engine.FlightLog, e => e.CorrelationId == "mock-turn" && e.EventKind == "AGENT_RUN");
        var completed = Assert.Single(engine.GetExternalOutputs("mock-turn"));
        Assert.Equal("Completed", completed.MsgType);
        Assert.Equal("mock", completed.Payload["reply"]);
    }
}
