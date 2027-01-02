using AutoOrg.Core;
using AutoOrg.Runtime.Maf;
using Microsoft.Extensions.AI;

[assembly: OrgModelDriverFactory(typeof(AutoOrg.Runtime.CopilotSdk.CopilotSdkDriverFactory))]

namespace AutoOrg.Runtime.CopilotSdk;

public static class CopilotSdkModelDriver
{
    public static void Register() => OrgModelDriverRegistry.Register(new CopilotSdkDriverFactory());
}

public sealed class CopilotSdkDriverFactory : IOrgModelDriverFactory
{
    public string Name => "copilot_sdk";
    public IOrgModelDriver Create(OrgRuntimeConfig config) => new CopilotSdkDriver(config);
}

public sealed class CopilotSdkDriver : IOrgModelDriver
{
    private readonly OrgRuntimeConfig _config;
    private readonly CopilotSdkAgentHost _host;

    public CopilotSdkDriver(OrgRuntimeConfig config)
    {
        _config = config;
        _host = new CopilotSdkAgentHost(config.CopilotBinding, config.BaseDirectory, config);
    }

    public string Name => "copilot_sdk";

    public void Validate(OrgRuntimeConfig config)
    {
        foreach (var (tierName, tier) in config.ModelTiers)
        {
            if (!string.Equals(tier.Provider, "copilot_sdk", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrWhiteSpace(tier.BackendProvider)) continue;
            var bp = tier.BackendProvider.Trim().ToLowerInvariant();
            if (bp is not ("foundry" or "openrouter" or "vertex"))
                throw new OrgBindingsValidationException(
                    $"Model tier '{tierName}' uses provider 'copilot_sdk' with unsupported backend_provider '{tier.BackendProvider}'. " +
                    "Supported BYOK backend_provider values are 'foundry', 'openrouter', and 'vertex' (or omit backend_provider for native GitHub Copilot models).");
        }

        foreach (var (tierName, tier) in config.DecisionTiers)
        {
            if (!string.Equals(tier.Provider, "copilot_sdk", StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrWhiteSpace(tier.Mode) &&
                !string.Equals(tier.Mode, "constrained_token", StringComparison.OrdinalIgnoreCase))
            {
                throw new OrgBindingsValidationException(
                    $"Decision tier '{tierName}' uses provider 'copilot_sdk', which only supports mode 'constrained_token' (got '{tier.Mode}').");
            }
        }
    }
    public IChatClient? TryCreateChatClient(ModelTierBinding tier) => null;
    public bool HandlesJudge(DecisionTierBinding tier) => string.Equals(tier.Provider, "copilot_sdk", StringComparison.OrdinalIgnoreCase);
    public Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken cancellationToken)
    {
        if (!_config.TryResolveDecisionTier(judge.DecisionTier, out var binding))
            throw new InvalidOperationException($"Missing DecisionTier binding for '{judge.DecisionTier}'.");
        return _host.EvaluateJudgeAsync(judge, binding, evidence, cancellationToken);
    }
    public Func<string, string, float[]?>? TryCreateEmbedder() => null;

    public async Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest request)
    {
        var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(request.CancellationToken);
        var (agent, budget) = await _host.CreateAgentAsync(
            request.Agent,
            request.Tier,
            request.Instructions,
            request.Tools,
            request.MaxTotalTokens,
            budgetCts,
            request.Compaction,
            request.CancellationToken,
            request.SandboxWorkingDirectory,
            request.IsRemoteSandbox).ConfigureAwait(false);
        return new PreparedModelAgent
        {
            Agent = agent,
            RunToken = budgetCts.Token,
            ReadBudget = () => new HarnessBudgetSnapshot(
                budget.InputTokens, budget.OutputTokens, budget.ExceededReason, budget.BuiltInToolCalls),
            Release = () =>
            {
                budgetCts.Dispose();
                return ValueTask.CompletedTask;
            }
        };
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();
}
