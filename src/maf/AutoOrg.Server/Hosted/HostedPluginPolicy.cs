using AutoOrg.Core;
using AutoOrg.Plugin.Abstractions;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Server;

/// <summary>Only the operator selects installed code. Tenants may name individual approved exports.</summary>
internal sealed class HostedPluginPolicy
{
    private const string Defaults = "model:openrouter,model:github_copilot";
    private readonly HashSet<string> _models = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _memory = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? _memoryRoot;

    private HostedPluginPolicy(string? memoryRoot) => _memoryRoot = memoryRoot;
    public IReadOnlySet<string> Models => _models;

    public static HostedPluginPolicy Create(ServerProviders plugins, string? exports, string? memoryRoot = null)
    {
        if (memoryRoot is not null && !Path.IsPathFullyQualified(memoryRoot))
            throw new InvalidOperationException("AORG_HOSTED_MEMORY_ROOT must be an absolute directory.");
        var policy = new HostedPluginPolicy(memoryRoot);
        if (exports == "none") return policy;
        foreach (var export in (exports ?? Defaults).Split(',', StringSplitOptions.TrimEntries))
        {
            if (!plugins.Exports.Contains(export, StringComparer.Ordinal))
                throw new InvalidOperationException($"Unknown AORG_HOSTED_PLUGIN_EXPORTS entry '{export}'.");
            var name = export[(export.IndexOf(':') + 1)..];
            if (export.StartsWith("model:", StringComparison.Ordinal))
            {
                // Every driver must accept the host's outbound HTTP policy.
                _ = ServerPlugins.Model<IModelConnectionProvider>(name, plugins);
                policy._models.Add(name);
            }
            else if (export.StartsWith("memory:", StringComparison.Ordinal))
                policy._memory.Add(name);
            else throw new InvalidOperationException($"Hosted organizations cannot select '{export}'.");
        }
        return policy;
    }

    public void RequireProvider(string where, string provider)
    {
        if (!_models.Contains(provider))
            throw new OrgBindingsValidationException($"{where} uses the model provider '{provider}'. This server offers {string.Join(" and ", Models)}. Leave model settings out to use the connected model.");
    }

    public void CheckMemory(MemoryBindingEntry binding)
    {
        if (!_memory.Contains(binding.Backend) || binding.Path is not null || binding.Deployment is not null
            || binding.Options?.Keys.Any(key => key != "backend") == true)
            throw new OrgBindingsValidationException("[memories] may only select a backend approved by the server administrator.");
    }

    public MemoryBindingEntry Scope(MemoryBindingEntry binding, string scope, string name, IReadOnlyDictionary<string, string> postgres)
    {
        CheckMemory(binding);
        // Never use a tenant string as a path or share store identifiers across owners or incarnations.
        var id = ActorStateCodec.Digest(scope, name);
        var path = _memoryRoot is null ? null : Path.Combine(_memoryRoot, id);
        var options = binding.Backend.ToLowerInvariant() is "postgres_kv" or "postgres_log"
            ? new Dictionary<string, string>(postgres) : new Dictionary<string, string>();
        options["scope"] = scope;
        return new MemoryBindingEntry(binding.Backend, path, Options: options)
            { StoreName = id };
    }
}
