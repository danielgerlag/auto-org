using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

// The coordinator supplies a private loopback gateway, never the upstream credential.
public sealed class IntegrationProbeFactAttribute : FactAttribute
{
    public IntegrationProbeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AUTOORG_PROBE_DIR") is null)
            Skip = "Run through scripts/verify_integration.py";
    }
}

public class IntegrationProbeTests
{
    [IntegrationProbeFact]
    public async Task RunMafProbe()
    {
        var root = Environment.GetEnvironmentVariable("AUTOORG_PROBE_DIR")!;
        var port = int.Parse(Environment.GetEnvironmentVariable("AUTOORG_PROBE_PORT")!);
        var bundle = OrgBundle.FromManifestJson(await File.ReadAllTextAsync(Path.Combine(root, "probe.json")), ProofPolicy.DevBfs);
        var config = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding> { ["reply"] = new("gpt-4o-mini", "chat_completions",
                InputUsdPer1M: 0.15, OutputUsdPer1M: 0.60) },
            new Dictionary<string, DecisionTierBinding>(),
            OrgRuntimeConfig.Section("foundry", ("endpoint", $"http://127.0.0.1:{port}"), ("api_key", "loopback")));
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, config, [],
            new AutoRespondRoleTaskHandler(), modelDrivers: [new FoundryChatDriverFactory().Create(config)]);
        await engine.SubmitExternalAsync("ok", "Client", "ReplyAgent", "Ask", new() { ["prompt"] = "Send a short greeting" });
        var completed = Assert.Single(engine.GetExternalOutputs("ok"));
        Assert.Equal("Completed", completed.MsgType);
        Assert.False(string.IsNullOrWhiteSpace(completed.Payload["reply"]?.ToString()));
        var run = Assert.Single(engine.FlightLog, e => e.EventKind == "AGENT_RUN");
        var spent = engine.Budgets.GetSnapshot("ok");
        await engine.SubmitExternalAsync("fault", "Client", "ReplyAgent", "Ask", new() { ["prompt"] = "probe-fault" });
        Assert.Contains(engine.FlightLog, e => e.CorrelationId == "fault" && e.EventKind == "AGENT_ERROR");
        Assert.Empty(engine.GetExternalOutputs("fault"));

        var stage = Path.Combine(root, "maf.stage");
        await File.WriteAllTextAsync(stage, "L2");
        engine.Budgets.RecordModelUsage("ok", "reply", 4097, 0);
        Assert.False(engine.TryAuthorizeAgentBudgetContinuation("ok"));
        await File.WriteAllTextAsync(stage, "L3");
        var profile = new SandboxProfileEntry("dev", Workdir: "/workspace");
        var binding = new SandboxBindingEntry("local_dir", Path.Combine(root, "maf"),
            Profiles: new Dictionary<string, SandboxProfileEntry> { ["dev"] = profile },
            Options: new Dictionary<string, string> { ["trust_local_exec"] = "true" });
        string? id = null;
        for (int i = 0; i < 2; i++)
        {
            await using var manager = AgentSandboxManager.TryCreate(binding, root,
                new JsonDirAgentThreadStore(Path.Combine(root, "maf-threads")), null)!;
            var first = await manager.AcquireAsync("ReplyAgent", "one", profile);
            if (i == 0)
            {
                id = first.Lease.SandboxId;
                await first.Sandbox.WriteFileTextAsync("marker", "one");
                continue;
            }
            Assert.Equal(id, first.Lease.SandboxId);
            Assert.Equal("one", await first.Sandbox.ReadFileTextAsync("marker"));
            var second = await manager.AcquireAsync("ReplyAgent", "two", profile);
            Assert.NotEqual(id, second.Lease.SandboxId);
            await Assert.ThrowsAsync<SandboxException>(() => second.Sandbox.ReadFileTextAsync("marker"));
        }
        await File.WriteAllTextAsync(Path.Combine(root, "maf.json"), JsonSerializer.Serialize(new {
            input = run.InputTokens, output = run.OutputTokens, cost = run.CostUsd,
            tokens = spent.TotalTokens, charged = spent.TotalUsd
        }));
    }
}
