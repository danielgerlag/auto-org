using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Server;

/// <summary>The appliance selects packages for every hint, but only explicit requirements must have an owner.</summary>
internal sealed class PluginRequirements
{
    private readonly Dictionary<string, string> _requests = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<string> Names => _requests.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static PluginRequirements For(OrgRuntimeConfig config)
    {
        var plan = new PluginRequirements();
        void Add(string export, string kind = "required")
        {
            if (kind == "required") plan._requests[export] = kind;
            else plan._requests.TryAdd(export, kind);
        }

        Add("memory:in_memory", "default");
        if (config.Messaging is { } bindings)
            foreach (var connection in bindings.Connections.Values) Add($"messaging:{connection.Provider}");
        if (config.MemoryBindings is { } stores)
            foreach (var store in stores.Values) Add($"memory:{store.Backend}");
        foreach (var tier in config.ModelTiers.Values)
        {
            Add($"model:{tier.Provider}");
            if (tier.BackendProvider != null) Add($"model:{tier.BackendProvider}");
        }
        foreach (var tier in config.DecisionTiers.Values) Add($"model:{tier.Provider}");
        foreach (var name in config.ProviderSettings.Keys) Add($"model:{name}", "optional");
        if (config.SandboxBinding is { } sandbox) Add($"sandbox:{sandbox.Backend}");
        if (config.FileBinding is { } file) Add($"file:{file.Backend}");
        if (config.ThreadBinding is { } thread) Add($"thread:{thread.Backend}");
        if (config.ActorBinding is { } actor)
        {
            Add($"actor:{actor.Backend}");
            Add($"reminder:{actor.Backend}", "optional");
            Add($"inbox:{actor.Backend}", config.IngressBinding?.Inbox == "on" ? "required" : "optional");
            Add($"storage:{actor.Backend}", "optional");
        }
        return plan;
    }

    private static bool BuiltIn(string export) => export.ToLowerInvariant() is
        "actor:in_memory" or "actor:json_dir" or "thread:in_memory" or "thread:json_dir" or
        "inbox:in_memory" or "inbox:json_dir" or "reminder:in_memory" or "reminder:json_dir" or
        "file:memory" or "file:in_memory" or "file:local" or "file:file" or "file:filesystem" or "sandbox:local_dir";

    internal void Verify(string? root, TextWriter output)
    {
        var catalog = ServerPlugins.Catalog(root);
        var owners = PluginCatalog.Index(catalog);
        var missing = new List<string>();
        foreach (var (export, kind) in _requests.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            if (owners.TryGetValue(export, out var owner)
                && (!export.StartsWith("messaging:", StringComparison.Ordinal) || owner.Exports.Contains(export)))
                output.WriteLine($"{kind}\t{export}\t{owner.Id} {owner.Version}");
            else if (BuiltIn(export)) output.WriteLine($"{kind}\t{export}\tbuilt-in");
            else if (kind == "required") missing.Add(export);
            else output.WriteLine($"{kind}\t{export}\tno package");
        }
        if (missing.Count > 0)
            throw new InvalidDataException($"Missing required exports: {string.Join(", ", missing)}.");
        var names = Names;
        var plan = PluginCatalog.Resolve(catalog, names, (source, export) =>
        {
            var owner = owners[export];
            output.WriteLine($"dependency\t{export}\t{owner.Id} {owner.Version} (from {source})");
        });
        ServerPlugins.LoadSelected(root, names, null, catalog, plan);
        output.WriteLine($"Verified {plan.Count} selected package(s).");
    }
}
