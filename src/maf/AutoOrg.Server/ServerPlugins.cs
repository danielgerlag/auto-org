using System.Reflection;
using System.Runtime.Loader;
using AutoOrg.Core;
using AutoOrg.Plugin.Abstractions;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Server;

internal static class ServerPlugins
{
    private static readonly Assembly[] Shared = [
        typeof(IAutoOrgPlugin).Assembly, typeof(IMessagingProviderFactory).Assembly,
        typeof(RuntimeProviders).Assembly, typeof(IOrgModelDriverFactory).Assembly,
        typeof(Microsoft.Agents.AI.AIAgent).Assembly, typeof(Microsoft.Extensions.AI.IChatClient).Assembly
    ];

    private static HashSet<string> Requested(OrgRuntimeConfig config)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (config.Messaging is { } bindings)
            foreach (var connection in bindings.Connections.Values) names.Add($"messaging:{connection.Provider}");
        if (config.MemoryBindings is { } stores)
            foreach (var store in stores.Values) names.Add($"memory:{store.Backend}");
        foreach (var tier in config.ModelTiers.Values)
        {
            names.Add($"model:{tier.Provider}");
            if (tier.BackendProvider != null) names.Add($"model:{tier.BackendProvider}");
        }
        foreach (var tier in config.DecisionTiers.Values) names.Add($"model:{tier.Provider}");
        foreach (var name in config.ProviderSettings.Keys) names.Add($"model:{name}");
        if (config.SandboxBinding is { } sandbox) names.Add($"sandbox:{sandbox.Backend}");
        if (config.FileBinding is { } file) names.Add($"file:{file.Backend}");
        if (config.ThreadBinding is { } thread) names.Add($"thread:{thread.Backend}");
        if (config.ActorBinding is { } actor)
            foreach (var kind in new[] { "actor", "reminder", "inbox" }) names.Add($"{kind}:{actor.Backend}");
        return names;
    }

    // Null config means explicit verification of the entire directory.
    public static ServerProviders Load(string? root, OrgRuntimeConfig? config = null, Action<string, string>? verified = null)
    {
        var providers = ApplianceHostBuilder.Defaults();
        if (root != null)
        {
            if (!Directory.Exists(root))
                throw new OrgBindingsValidationException($"Expected an existing plugin directory: '{root}'.");
            root = Path.GetFullPath(root);
            string? id = null;
            try
            {
                foreach (var package in PluginPackages.List(root, config is null ? null : Requested(config)))
                {
                    id = package.Id;
                    var before = providers.Exports.ToHashSet(StringComparer.Ordinal);
                    var entry = Path.Combine(root, id, package.EntryAssembly);
                    var assembly = new PluginContext(entry).LoadFromAssemblyPath(entry);
                    if (package.EntryType is { } typeName)
                    {
                        var type = assembly.GetType(typeName, throwOnError: true)!;
                        if (!type.IsVisible || !typeof(IAutoOrgPlugin).IsAssignableFrom(type))
                            throw new InvalidDataException($"Expected a public IAutoOrgPlugin: {typeName}");
                        ((IAutoOrgPlugin)Activator.CreateInstance(type)!).Register(providers);
                    }
                    else
                    {
                        foreach (var factory in MessagingProviders.Discover([assembly]).Values)
                            providers.RegisterMessaging(factory);
                    }
                    var added = providers.Exports.Except(before).ToHashSet(StringComparer.Ordinal);
                    if (added.Count == 0 || (package.Exports != null && !added.SetEquals(package.Exports)))
                        throw new InvalidDataException($"Unexpected plugin exports [{string.Join(", ", added)}].");
                    foreach (var export in added.Order(StringComparer.Ordinal)) verified?.Invoke(id, export);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw new OrgBindingsValidationException($"Cannot load plugin '{id}' from '{root}': {ex.GetBaseException().Message}");
            }
        }
        // Explicit installations may replace a bundled transport. Two installations cannot claim the same name.
        IMessagingProviderFactory[] bundled = [
            new Messaging.Amqp.AmqpProviderFactory(), new Messaging.Aws.AwsMessagingProviderFactory(),
            new Messaging.AzureStorage.AzureStorageFactory(), new Messaging.Kafka.KafkaProviderFactory()
        ];
        foreach (var factory in bundled)
            if (!providers.Messaging.ContainsKey(factory.Provider)) providers.RegisterMessaging(factory);
        return providers;
    }

    private sealed class PluginContext(string entry) : AssemblyLoadContext(Path.GetFileNameWithoutExtension(entry))
    {
        private readonly AssemblyDependencyResolver _resolver = new(entry);

        protected override Assembly? Load(AssemblyName name)
        {
            foreach (var contract in Shared)
                if (AssemblyName.ReferenceMatchesDefinition(name, contract.GetName())) return contract;
            return _resolver.ResolveAssemblyToPath(name) is { } path ? LoadFromAssemblyPath(path) : null;
        }

        protected override nint LoadUnmanagedDll(string name) =>
            _resolver.ResolveUnmanagedDllToPath(name) is { } path ? LoadUnmanagedDllFromPath(path) : 0;
    }
}
