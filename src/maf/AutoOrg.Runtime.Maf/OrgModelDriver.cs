using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Runtime.Maf;

public readonly record struct HarnessBudgetSnapshot(long InputTokens, long OutputTokens, string? ExceededReason);

public sealed class PreparedModelAgent
{
    public required AIAgent Agent { get; init; }
    public CancellationToken RunToken { get; init; }
    public Func<HarnessBudgetSnapshot> ReadBudget { get; init; } = static () => default;
    public Func<ValueTask>? Release { get; init; }
}

public sealed class ModelAgentRequest
{
    public required AgentDecl Agent { get; init; }
    public required ModelTierBinding Tier { get; init; }
    public required string Instructions { get; init; }
    public required IList<AITool> Tools { get; init; }
    public required int MaxTurns { get; init; }
    public required int MaxTotalTokens { get; init; }
    public CompactionBindingEntry? Compaction { get; init; }
    public required Func<IChatClient, IChatClient> Wrap { get; init; }
    public required OrgRuntimeConfig Config { get; init; }
    public CancellationToken CancellationToken { get; init; }
}

/// <summary>
/// One model vendor. The MAF host asks a registered driver to build agents, judges, and embedders.
/// Foundry and Bedrock implement this in their own assemblies; the host does not.
/// </summary>
public interface IOrgModelDriver : IAsyncDisposable
{
    string Name { get; }
    void Validate(OrgRuntimeConfig config);
    IChatClient? TryCreateChatClient(ModelTierBinding tier);
    bool HandlesJudge(DecisionTierBinding tier);
    Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken cancellationToken);
    Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest request);
    Func<string, string, float[]?>? TryCreateEmbedder();
}

public interface IOrgModelDriverFactory
{
    string Name { get; }
    IOrgModelDriver Create(OrgRuntimeConfig config);
}

public static class OrgModelDriverRegistry
{
    private static readonly List<IOrgModelDriverFactory> Factories = [];
    private static readonly object Gate = new();

    public static void Register(IOrgModelDriverFactory factory)
    {
        lock (Gate)
        {
            Factories.RemoveAll(f => string.Equals(f.Name, factory.Name, StringComparison.OrdinalIgnoreCase));
            Factories.Add(factory);
        }
    }

    public static IReadOnlyList<IOrgModelDriver> CreateAll(OrgRuntimeConfig config)
    {
        lock (Gate)
            return Factories.Select(f => f.Create(config)).ToArray();
    }
}
