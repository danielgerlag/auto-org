using System.Reflection;
using System.Runtime.Loader;
using AutoOrg.Core;

namespace AutoOrg.Server;

internal static class MessagingPlugins
{
    public static IReadOnlyDictionary<string, IMessagingProviderFactory> Load(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            throw new OrgBindingsValidationException($"Expected an existing messaging plugin directory: '{root}'.");

        root = Path.GetFullPath(root);
        try
        {
            var factories = new Dictionary<string, IMessagingProviderFactory>(StringComparer.Ordinal);
            foreach (var package in PluginPackages.List(root))
            {
                var entry = Path.Combine(root, package.Id, package.EntryAssembly);
                var assembly = new PluginContext(entry).LoadFromAssemblyPath(entry);
                var providers = MessagingProviders.Discover([assembly]);
                if (providers.Count == 0)
                    throw new InvalidDataException($"Plugin '{package.Id}' exports no messaging provider.");
                foreach (var (name, factory) in providers)
                    if (!factories.TryAdd(name, factory))
                        throw new InvalidDataException($"Duplicate messaging provider '{name}'.");
            }
            return factories;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or BadImageFormatException or ReflectionTypeLoadException or TypeLoadException or MissingMethodException
            or TargetInvocationException or InvalidOperationException)
        {
            throw new OrgBindingsValidationException($"Cannot load messaging plugins from '{root}': {ex.Message}");
        }
    }

    private sealed class PluginContext(string entry) : AssemblyLoadContext(Path.GetFileNameWithoutExtension(entry))
    {
        private readonly AssemblyDependencyResolver _resolver = new(entry);

        protected override Assembly? Load(AssemblyName name)
        {
            var contract = typeof(IMessagingProviderFactory).Assembly;
            if (AssemblyName.ReferenceMatchesDefinition(name, contract.GetName())) return contract;
            return _resolver.ResolveAssemblyToPath(name) is { } path ? LoadFromAssemblyPath(path) : null;
        }

        protected override nint LoadUnmanagedDll(string name) =>
            _resolver.ResolveUnmanagedDllToPath(name) is { } path ? LoadUnmanagedDllFromPath(path) : 0;
    }
}
