using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.Extensions.AI;

namespace AutoOrg.Runtime.Maf;

/// <summary>The model drivers registered with one engine, looked up by tier provider.</summary>
internal sealed class ModelDriverSet(IReadOnlyList<IOrgModelDriver> drivers)
{
    public IReadOnlyList<IOrgModelDriver> All => drivers;

    public IOrgModelDriver Find(string provider)
        => TryFind(provider) ?? throw MissingDriver($"provider '{provider}'");

    public IOrgModelDriver? TryFind(string provider)
        => drivers.FirstOrDefault(d => string.Equals(d.Name, provider, StringComparison.OrdinalIgnoreCase));

    public IOrgModelDriver FindJudge(DecisionTierBinding tier)
        => drivers.FirstOrDefault(d => d.HandlesJudge(tier))
           ?? throw MissingDriver($"judge provider '{EffectiveProvider(tier.Provider)}'");

    public static string EffectiveProvider(string? provider)
        => string.IsNullOrWhiteSpace(provider) ? "foundry" : provider;

    private static string MissingDriverMessage(string what) =>
        $"MAF: No model driver is registered for {what}. " +
        "Reference the provider package and call its Register() before starting the host " +
        "(FoundryModelDriver.Register(), BedrockModelDriver.Register(), OpenRouterModelDriver.Register(), VertexModelDriver.Register(), or GitHubCopilotModelDriver.Register()).";

    private static OrgConfigurationException MissingDriver(string what) => new(MissingDriverMessage(what));

    /// <summary>
    /// Fails at construction, not at the first turn, when a tier the bundle uses has no registered driver.
    /// </summary>
    public void RequireForSpec(OrgSpec spec, OrgRuntimeConfig config)
    {
        foreach (var agent in spec.Agents)
        {
            if (string.IsNullOrWhiteSpace(agent.ModelTier) || !config.TryResolveModelTier(agent.ModelTier, out var tier)) continue;
            if (TryFind(EffectiveProvider(tier.Provider)) is null)
                throw new InvalidOperationException(MissingDriverMessage($"provider '{EffectiveProvider(tier.Provider)}' (model tier '{agent.ModelTier}', agent '{agent.Name}')"));
        }
        foreach (var judge in spec.Judges)
        {
            if (!config.TryResolveDecisionTier(judge.DecisionTier, out var tier)) continue;
            if (!drivers.Any(d => d.HandlesJudge(tier)))
                throw new InvalidOperationException(MissingDriverMessage($"judge provider '{EffectiveProvider(tier.Provider)}' (decision tier '{judge.DecisionTier}', judge '{judge.Name}')"));
        }
    }

    public IChatClient? TryCreateChatClient(ModelTierBinding tier)
        => TryFind(EffectiveProvider(tier.Provider))?.TryCreateChatClient(tier);
}
