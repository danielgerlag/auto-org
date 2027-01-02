using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using AutoOrg.Core;
using AutoOrg.Plugin.Abstractions;
using AutoOrg.Plugin.Sdk;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Server;

internal static class ServerPlugins
{
    private static readonly Assembly[] Shared = [
        typeof(IPlugin<>).Assembly, typeof(IAutoOrgPlugin).Assembly, typeof(IMessagingProviderFactory).Assembly,
        typeof(RuntimeProviders).Assembly, typeof(IOrgModelDriverFactory).Assembly,
        // HostRetriedClientPolicy crosses the driver boundary as a System.ClientModel pipeline policy.
        typeof(System.ClientModel.Primitives.PipelinePolicy).Assembly, typeof(BinaryData).Assembly,
        typeof(Microsoft.Agents.AI.AIAgent).Assembly, typeof(Microsoft.Extensions.AI.IChatClient).Assembly
    ];

    private static HashSet<string> Requested(OrgRuntimeConfig config)
    {
        // The local package provides the implicit in-memory defaults.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "memory:in_memory" };
        if (config.Messaging is { } bindings)
            foreach (var connection in bindings.Connections.Values) names.Add($"messaging:{connection.Provider}");
        if (config.MemoryBindings is { } stores)
            foreach (var store in stores.Values)
                names.Add($"memory:{store.Backend}");
        foreach (var tier in config.ModelTiers.Values)
        {
            names.Add($"model:{tier.Provider}");
            if (tier.BackendProvider != null) names.Add($"model:{tier.BackendProvider}");
        }
        foreach (var tier in config.DecisionTiers.Values) names.Add($"model:{tier.Provider}");
        foreach (var name in config.ProviderSettings.Keys) names.Add($"model:{name}");
        if (config.SandboxBinding is { } sandbox)
            names.Add($"sandbox:{sandbox.Backend}");
        if (config.FileBinding is { } file) names.Add($"file:{file.Backend}");
        if (config.ThreadBinding is { } thread) names.Add($"thread:{thread.Backend}");
        if (config.ActorBinding is { } actor)
            foreach (var kind in new[] { "actor", "reminder", "inbox", "storage" }) names.Add($"{kind}:{actor.Backend}");
        return names;
    }

    private sealed record Bundle(PluginManifest Manifest, Lazy<Assembly> Assembly);

    // Embedded ZIPs keep the standalone distribution self contained. Extract only selected
    // packages, once per process. Provider instances remain scoped to their owning host.
    private static readonly Lazy<Bundle[]> Bundles = new(() =>
    {
        var host = typeof(ServerPlugins).Assembly;
        return host.GetManifestResourceNames()
            .Where(name => name.StartsWith("plugins/", StringComparison.Ordinal) && name.EndsWith(".zip", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).Select(name =>
            {
                using var zip = new ZipArchive(host.GetManifestResourceStream(name)!, ZipArchiveMode.Read);
                using var json = zip.GetEntry("plugin.json")!.Open();
                var manifest = PluginPackages.Parse(json, name["plugins/".Length..^4]);
                return new Bundle(manifest, new Lazy<Assembly>(() =>
                {
                    var directory = Directory.CreateTempSubdirectory("aorg-plugin-");
                    AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                    {
                        try { directory.Delete(recursive: true); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    };
                    using var stream = host.GetManifestResourceStream(name)!;
                    PluginPackages.UnpackBundle(stream, directory.FullName, manifest);
                    return Open(directory.FullName, manifest);
                }));
            }).ToArray();
    });

    public static IEnumerable<PluginManifest> Bundled => Bundles.Value.Select(b => b.Manifest);

    // Installed files are immutable until process restart, just like the embedded packages.
    // Each host still registers its own providers. Avoid loading another copy on every startup retry.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Path, string Version), Lazy<Assembly>> Installed = new();

    private static Assembly OpenInstalled(string directory, PluginManifest package)
    {
        var key = (Path.Combine(directory, package.EntryAssembly), package.Version);
        var entry = Installed.GetOrAdd(key, _ => new Lazy<Assembly>(() => Open(directory, package)));
        try { return entry.Value; }
        catch
        {
            Installed.TryRemove(new(key, entry));
            throw;
        }
    }

    private static Assembly Open(string directory, PluginManifest package)
    {
        var path = Path.Combine(directory, package.EntryAssembly);
        return new PluginContext(path).LoadFromAssemblyPath(path);
    }

    // A package owns its process-wide services. Appliance registrations remain scoped.
    private static readonly Lazy<ServerProviders> Defaults = new(() => Load(null));
    public static ServerProviders ControlPlane => Defaults.Value;

    private static readonly Lazy<ServerProviders> Stores = new(() =>
    {
        var storage = Bundled.SelectMany(b => b.Exports).Where(e => e.StartsWith("storage:", StringComparison.Ordinal));
        return LoadSelected(null, storage.ToHashSet(StringComparer.Ordinal), null);
    });
    public static IEnumerable<IControlPlaneStorage> StorageProviders => Stores.Value.Storage.Values;

    public static IControlPlaneStorage Storage(string name, RuntimeProviders? scoped = null)
        => ((scoped as ServerProviders) ?? Stores.Value).Storage.GetValueOrDefault(name)
           ?? throw new InvalidOperationException($"Missing storage plugin '{name}'.");

    public static T Model<T>(string name, ServerProviders? plugins = null) where T : class
        => (plugins ?? ControlPlane).Models.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)) as T
            ?? throw new InvalidOperationException($"Missing {typeof(T).Name} capability for model plugin '{name}'.");

    // Null config means explicit verification of the entire catalog.
    public static ServerProviders Load(string? root, OrgRuntimeConfig? config = null, Action<string, string>? verified = null, string? orleansStorage = null)
    {
        var requested = config is null ? null : Requested(config);
        if (orleansStorage is not null) requested?.Add($"storage:{orleansStorage}");
        return LoadSelected(root, requested, verified);
    }

    private static ServerProviders LoadSelected(string? root, ISet<string>? requested, Action<string, string>? verified)
    {
        var providers = new ServerProviders();
        string? id = null;
        try
        {
            var bundles = Bundles.Value.ToDictionary(b => b.Manifest.Id);
            var packages = Bundled.ToList();
            if (root != null)
            {
                root = Path.GetFullPath(root);
                packages.AddRange(PluginPackages.List(root, manifestOnly: true));
            }
            var selected = PluginCatalog.Resolve(packages, requested);
            foreach (var package in selected)
            {
                id = package.Id;
                if (!bundles.ContainsKey(id)) PluginPackages.ValidateFiles(Path.Combine(root!, id), package);
            }
            foreach (var package in selected)
            {
                id = package.Id;
                var assembly = bundles.TryGetValue(id, out var bundle)
                    ? bundle.Assembly.Value : OpenInstalled(Path.Combine(root!, id), package);
                Register(providers, package, assembly, verified);
            }
            return providers;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new OrgBindingsValidationException($"Cannot load plugin '{id}' ({root ?? "bundled"}): {ex.GetBaseException().Message}");
        }
    }

    private static void Register(ServerProviders providers, PluginManifest package, Assembly assembly,
        Action<string, string>? verified)
    {
        var before = providers.Exports.ToHashSet(StringComparer.Ordinal);
        if (package.EntryType is { } typeName)
        {
            var type = assembly.GetType(typeName, throwOnError: true)!;
            if (!type.IsVisible) throw new InvalidDataException($"Expected a public plugin type: {typeName}");
            switch (Activator.CreateInstance(type))
            {
                // Contravariance also admits plugins targeting just IRuntimeRegistrar.
                case IPlugin<IServerRegistrar> sdk: sdk.Register(providers); break;
                case IAutoOrgPlugin plugin: plugin.Register(providers); break;
                case IRuntimePlugin runtime: runtime.Register(providers); break;
                case IOrgModelDriverFactory model: providers.RegisterModel(model); break;
                default: throw new InvalidDataException($"Unsupported plugin type: {typeName}");
            }
        }
        else
        {
            foreach (var factory in MessagingProviders.Discover([assembly]).Values)
                providers.RegisterMessaging(factory);
        }
        var added = providers.Exports.Except(before).ToHashSet(StringComparer.Ordinal);
        if (!added.SetEquals(package.Exports))
            throw new InvalidDataException($"Unexpected plugin exports [{string.Join(", ", added)}].");
        foreach (var export in added.Order(StringComparer.Ordinal)) verified?.Invoke(package.Id, export);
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
