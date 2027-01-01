using AutoOrg.Core;
using AutoOrg.Runtime.CopilotSdk;
using GitHub.Copilot;
using GitHub.Copilot.Rpc;
using Microsoft.Extensions.AI;
using Xunit;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

public sealed class CopilotSdkBindingTests
{
    [Fact]
    public void BindingsLoader_ParsesCopilotSectionAndCopilotSdkModelTier()
    {
        const string toml = """
            [copilot]
            cwd = "./workspace"
            use_logged_in_user = true

            [models.tiers."coding-agent"]
            provider = "copilot_sdk"
            deployment = "gpt-5.3-codex"
            reasoning_effort = "high"
            allow_builtin_tools = ["read", "shell"]
            system_message_mode = "append"
            """;

        var parsed = OrgBindingsLoader.Parse(toml);
        Assert.Null(parsed.ProviderValue("foundry", "endpoint"));
        Assert.NotNull(parsed.Copilot);
        Assert.Equal("./workspace", parsed.Copilot!.WorkingDirectory);
        Assert.True(parsed.Copilot.UseLoggedInUser);

        var tier = parsed.ModelTiers["coding-agent"];
        Assert.Equal("copilot_sdk", tier.Provider);
        Assert.Equal("gpt-5.3-codex", tier.Deployment);
        Assert.Equal("high", tier.ReasoningEffort);
        Assert.Equal("append", tier.SystemMessageMode);
        Assert.Equal(["read", "shell"], tier.AllowBuiltinTools);
    }

    [Fact]
    public async Task CopilotSdkAgentHost_EnforcesStrictCapabilityJailAndMaxTurns()
    {
        const string src = """
            org CopilotOrg version "1.0.0"
              msg Task(id: Id)
              msg Done(id: Id)
              role Lead sla 1h timeout expire
              agent Coder {
                model "coder" turns 2
                receives Task
                emits Done -> External
                escalates Lead
                "Solve the task."
              }
            """;

        var spec = AorgParser.Parse(src);
        var agent = spec.Agents[0];
        var emitTool = AIFunctionFactory.Create(() => "ok", "emit_Done_to_External");
        var tier = new ModelTierBinding("claude-sonnet-5", Provider: "copilot_sdk", ReasoningEffort: "medium");

        // 1. Default strict jail (allow_builtin_tools omitted)
        var cfg = CopilotSdkAgentHost.BuildSessionConfig(agent, tier, null, Path.GetTempPath(), "STRICT DIRECTIVE", [emitTool]);
        Assert.Equal("claude-sonnet-5", cfg.Model);
        Assert.Equal("medium", cfg.ReasoningEffort);
        Assert.Equal(["emit_Done_to_External"], cfg.AvailableTools);
        Assert.Equal(SystemMessageMode.Replace, cfg.SystemMessage!.Mode);
        Assert.False(cfg.EnableSkills);
        Assert.False(cfg.EnableConfigDiscovery);
        Assert.False(cfg.EnableHostGitOperations);

        // Permission handler approves declared custom tool...
#pragma warning disable GHCP001
        var inv = new PermissionInvocation { SessionId = "s1" };
        var okCustom = await cfg.OnPermissionRequest!(new PermissionRequestCustomTool { ToolName = "emit_Done_to_External", ToolDescription = "emit" }, inv);
        Assert.IsType<PermissionDecisionApproveOnce>(okCustom);

        // ...and REJECTS undeclared custom tools and built-in shell/write/read!
        var badCustom = await cfg.OnPermissionRequest!(new PermissionRequestCustomTool { ToolName = "secret_tool", ToolDescription = "secret" }, inv);
        Assert.IsType<PermissionDecisionReject>(badCustom);
        var badShell = await cfg.OnPermissionRequest!(new PermissionRequestShell
        {
            FullCommandText = "rm -rf /",
            CanOfferSessionApproval = false,
            Commands = [],
            HasWriteFileRedirection = false,
            Intention = "delete",
            PossiblePaths = [],
            PossibleUrls = []
        }, inv);
        Assert.IsType<PermissionDecisionReject>(badShell);
        var badWrite = await cfg.OnPermissionRequest!(new PermissionRequestWrite
        {
            FileName = "/etc/passwd",
            CanOfferSessionApproval = false,
            Diff = "",
            Intention = "overwrite"
        }, inv);
        Assert.IsType<PermissionDecisionReject>(badWrite);
#pragma warning restore GHCP001

        // PreToolUse hook enforces hard .aorg max_turns=2 (per LLM turn, allowing parallel calls within a turn) and rejects undeclared tools
        var denyUndeclared = await cfg.Hooks!.OnPreToolUse!(new PreToolUseHookInput { ToolName = "bash" }, new HookInvocation { SessionId = "s1" });
        Assert.Equal("deny", denyUndeclared!.PermissionDecision);

        cfg.OnEvent!(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "1" } });
        var turn1a = await cfg.Hooks!.OnPreToolUse!(new PreToolUseHookInput { ToolName = "emit_Done_to_External" }, new HookInvocation { SessionId = "s1" });
        var turn1b = await cfg.Hooks!.OnPreToolUse!(new PreToolUseHookInput { ToolName = "emit_Done_to_External" }, new HookInvocation { SessionId = "s1" });
        cfg.OnEvent!(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "2" } });
        var turn2 = await cfg.Hooks!.OnPreToolUse!(new PreToolUseHookInput { ToolName = "emit_Done_to_External" }, new HookInvocation { SessionId = "s1" });
        cfg.OnEvent!(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "3" } });
        var turn3 = await cfg.Hooks!.OnPreToolUse!(new PreToolUseHookInput { ToolName = "emit_Done_to_External" }, new HookInvocation { SessionId = "s1" });
        Assert.Equal("allow", turn1a!.PermissionDecision);
        Assert.Equal("allow", turn1b!.PermissionDecision);
        Assert.Equal("allow", turn2!.PermissionDecision);
        Assert.Equal("deny", turn3!.PermissionDecision);
        Assert.Contains("max_turns=2", turn3.PermissionDecisionReason);

        // 2. Pure Copilot SDK OrgFabricEngine boots with NO Foundry endpoint!
        var bundle = OrgBundle.Build(spec, src);
        var runtimeCfg = new OrgRuntimeConfig(
            ModelTiers: new Dictionary<string, ModelTierBinding> { ["coder"] = tier },
            DecisionTiers: new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, runtimeCfg, [], new AutoRespondRoleTaskHandler());
        Assert.NotNull(engine.ActiveBundle);

        // 3. Token budget (max_tokens) cancels runaway session immediately via AssistantUsageEvent!
        using var cancelCts = new CancellationTokenSource();
        var tokenTracker = new CopilotSessionBudgetTracker(maxTurns: 10, maxTotalTokens: 1_000, cancelOnExceed: cancelCts);
        var cfgTok = CopilotSdkAgentHost.BuildSessionConfig(agent, tier, null, Path.GetTempPath(), "STRICT", [emitTool], tokenTracker);
        cfgTok.OnEvent!(new AssistantUsageEvent { Data = new AssistantUsageData { Model = "claude-sonnet-5", InputTokens = 700, OutputTokens = 400 } });
        Assert.True(cancelCts.IsCancellationRequested);
        Assert.Contains("token budget=1000", tokenTracker.ExceededReason);
        var denyAfterTok = await cfgTok.Hooks!.OnPreToolUse!(new PreToolUseHookInput { ToolName = "emit_Done_to_External" }, new HookInvocation { SessionId = "s1" });
        Assert.Equal("deny", denyAfterTok!.PermissionDecision);

        // 4. allow_builtin_tools aliases ("read", "shell") expand consistently across AvailableTools, OnPermissionRequest & OnPreToolUse!
        var tierWithRead = new ModelTierBinding("claude-sonnet-5", Provider: "copilot_sdk", AllowBuiltinTools: ["read", "shell"]);
        var readTracker = new CopilotSessionBudgetTracker(maxTurns: 10, maxTotalTokens: 1_000);
        var cfgRead = CopilotSdkAgentHost.BuildSessionConfig(agent, tierWithRead, null, Path.GetTempPath(), "STRICT", [emitTool], readTracker);
        Assert.Contains("view", cfgRead.AvailableTools!);
        Assert.Contains("bash", cfgRead.AvailableTools!);
        Assert.DoesNotContain("edit", cfgRead.AvailableTools!);
        var allowView = await cfgRead.Hooks!.OnPreToolUse!(new PreToolUseHookInput { ToolName = "view" }, new HookInvocation { SessionId = "s1" });
        var denyEdit = await cfgRead.Hooks!.OnPreToolUse!(new PreToolUseHookInput { ToolName = "edit" }, new HookInvocation { SessionId = "s1" });
        Assert.Equal("allow", allowView!.PermissionDecision);
        Assert.Equal("deny", denyEdit!.PermissionDecision);
        // The host counts the tools it bound itself.
        await cfgRead.Hooks!.OnPreToolUse!(new PreToolUseHookInput { ToolName = "emit_Done_to_External" }, new HookInvocation { SessionId = "s1" });
        Assert.Equal(1, readTracker.BuiltInToolCalls);
    }

    [Fact]
    public void CopilotSdkAgentHost_BuildsByokProviderConfigsForFoundryOpenRouterAndVertex()
    {
        const string toml = """
            [foundry]
            endpoint = "https://demo.cognitiveservices.azure.com"
            api_key = "foundry-key"

            [openrouter]
            api_key = "or-key"
            site_url = "https://auto-org.example"
            app_name = "scanner-test"

            [vertex]
            project = "my-gcp-project"
            location = "us-central1"
            api_key = "vertex-key"

            [models.tiers."kimi"]
            provider = "copilot_sdk"
            backend_provider = "foundry"
            deployment = "Kimi-K3.1-Pro"
            protocol = "chat_completions"

            [models.tiers."or-model"]
            provider = "copilot_sdk"
            backend_provider = "openrouter"
            deployment = "moonshotai/kimi-k2"

            [models.tiers."gemini"]
            provider = "copilot_sdk"
            backend_provider = "vertex"
            deployment = "gemini-2.5-flash"
            """;

        var parsed = OrgBindingsLoader.Parse(toml);
        var spec = AorgParser.Parse("org ByokTest version \"1.0.0\"");
        var rt = OrgRuntimeConfig.FromParsed(parsed, spec, null);

        var driver = new CopilotSdkDriver(rt);
        driver.Validate(rt);

        var foundryCfg = CopilotSdkAgentHost.BuildByokProviderConfig(rt.ModelTiers["kimi"], rt);
        Assert.NotNull(foundryCfg);
        Assert.Equal("openai", foundryCfg!.Type);
        Assert.Equal("completions", foundryCfg.WireApi);
        Assert.Equal("https://demo.cognitiveservices.azure.com/openai/v1", foundryCfg.BaseUrl);
        Assert.Equal("foundry-key", foundryCfg.ApiKey);
        Assert.Equal("Kimi-K3.1-Pro", foundryCfg.ModelId);

        var orCfg = CopilotSdkAgentHost.BuildByokProviderConfig(rt.ModelTiers["or-model"], rt);
        Assert.NotNull(orCfg);
        Assert.Equal("https://openrouter.ai/api/v1", orCfg!.BaseUrl);
        Assert.Equal("or-key", orCfg.ApiKey);
        Assert.Equal("moonshotai/kimi-k2", orCfg.ModelId);
        Assert.Equal("https://auto-org.example", orCfg.Headers!["HTTP-Referer"]);
        Assert.Equal("scanner-test", orCfg.Headers["X-Title"]);

        var vertexCfg = CopilotSdkAgentHost.BuildByokProviderConfig(rt.ModelTiers["gemini"], rt);
        Assert.NotNull(vertexCfg);
        Assert.Equal("https://us-central1-aiplatform.googleapis.com/v1/projects/my-gcp-project/locations/us-central1/endpoints/openapi", vertexCfg!.BaseUrl);
        Assert.Equal("vertex-key", vertexCfg.ApiKey);
        Assert.Equal("google/gemini-2.5-flash", vertexCfg.ModelId);

        // Unsupported backend_provider (e.g. bedrock) fails validation with a clear message.
        var badRt = rt with
        {
            ModelTiers = new Dictionary<string, ModelTierBinding>
            {
                ["bad"] = new("anthropic.claude", Provider: "copilot_sdk", BackendProvider: "bedrock")
            }
        };
        Assert.Throws<OrgBindingsValidationException>(() => { driver.Validate(badRt); });

        // DecisionTier with provider='copilot_sdk' supports constrained_token and rejects native_decisions.
        var judgeTier = new DecisionTierBinding("gpt-5.4-mini", Mode: "constrained_token", Provider: "copilot_sdk");
        Assert.True(driver.HandlesJudge(judgeTier));
        var okJudgeRt = rt with { DecisionTiers = new Dictionary<string, DecisionTierBinding> { ["fast"] = judgeTier } };
        driver.Validate(okJudgeRt);

        var badJudgeRt = rt with
        {
            DecisionTiers = new Dictionary<string, DecisionTierBinding>
            {
                ["fast"] = new("gpt-5.4-mini", Mode: "native_decisions", Provider: "copilot_sdk")
            }
        };
        Assert.Throws<OrgBindingsValidationException>(() => { driver.Validate(badJudgeRt); });
    }
}
