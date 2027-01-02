using System.Reflection;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AutoOrg.Runtime.Maf;

/// <summary>What a driver that runs its own tool loop observed.</summary>
/// <param name="BuiltInToolCalls">Calls of tools the driver brings itself. The host counts calls of <see cref="ModelAgentRequest.Tools"/>.</param>
public readonly record struct HarnessBudgetSnapshot(
    long InputTokens, long OutputTokens, string? ExceededReason, int BuiltInToolCalls = 0);

public sealed class PreparedModelAgent
{
    public required AIAgent Agent { get; init; }
    public CancellationToken RunToken { get; init; }
    public Func<HarnessBudgetSnapshot> ReadBudget { get; init; } = static () => default;
    public Func<ValueTask>? Release { get; init; }
}

public sealed class ModelAgentRequest
{
    public string? CorrelationId { get; init; }
    public required AgentDecl Agent { get; init; }
    public required ModelTierBinding Tier { get; init; }
    public required string Instructions { get; init; }
    public required IList<AITool> Tools { get; init; }
    public required int MaxTurns { get; init; }
    public required int MaxTotalTokens { get; init; }
    public CompactionBindingEntry? Compaction { get; init; }
    public required Func<IChatClient, IChatClient> Wrap { get; init; }
    public required OrgRuntimeConfig Config { get; init; }
    public string? SandboxWorkingDirectory { get; init; }
    public bool IsRemoteSandbox { get; init; }
    public CancellationToken CancellationToken { get; init; }
}

/// <summary>
/// One model vendor. The MAF host asks a registered driver to build agents, judges, and embedders.
/// Foundry and Bedrock implement this in their own assemblies; the host does not.
/// </summary>
public interface IOrgModelDriver : IAsyncDisposable
{
    string Name { get; }

    /// <summary>
    /// How the host repeats failed calls of the clients this driver returns or passes to <see cref="ModelAgentRequest.Wrap"/>.
    /// </summary>
    ModelRetryPolicy Retry => ModelRetryPolicy.Default;

    void Validate(OrgRuntimeConfig config);

    /// <summary>A client for one tier. Its caller applies <see cref="Retry"/>.</summary>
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

/// <summary>
/// Marks a provider assembly's driver factories so hosts that never call <c>Register()</c> still find them.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class OrgModelDriverFactoryAttribute(Type factoryType) : Attribute
{
    public Type FactoryType { get; } = factoryType;
}

public interface IModelProviderSource
{
    IEnumerable<IOrgModelDriverFactory> Models { get; }
}

public static class OrgModelDriverRegistry
{
    private const string ProviderAssemblyPattern = "AutoOrg.Runtime.*.dll";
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

    /// <summary>
    /// Creates one driver per registered factory. When nothing is registered, factories are discovered from
    /// provider assemblies next to the application that carry <see cref="OrgModelDriverFactoryAttribute"/>.
    /// Explicit registration wins, so a Bedrock-only host that registers Bedrock alone never loads Foundry.
    /// </summary>
    public static IReadOnlyList<IOrgModelDriver> CreateAll(OrgRuntimeConfig config)
    {
        if (config.Plugins is IModelProviderSource plugins)
            return plugins.Models.Select(f => f.Create(config)).ToArray();
        lock (Gate)
        {
            if (Factories.Count == 0)
                Factories.AddRange(Discover());
            return Factories.Select(f => f.Create(config)).ToArray();
        }
    }

    private static IEnumerable<IOrgModelDriverFactory> Discover()
    {
        var assemblies = System.Runtime.Loader.AssemblyLoadContext.Default.Assemblies.ToDictionary(a => a.GetName().Name ?? "", StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, ProviderAssemblyPattern))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (assemblies.ContainsKey(name)) continue;
            try { assemblies[name] = Assembly.Load(new AssemblyName(name)); }
            catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException) { }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var assembly in assemblies.Values)
        {
            foreach (var attribute in assembly.GetCustomAttributes<OrgModelDriverFactoryAttribute>())
            {
                if (Activator.CreateInstance(attribute.FactoryType) is IOrgModelDriverFactory factory && seen.Add(factory.Name))
                    yield return factory;
            }
        }
    }
}
