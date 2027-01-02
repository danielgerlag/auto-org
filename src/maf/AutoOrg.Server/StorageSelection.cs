using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Server;

/// <summary>Translate legacy operator defaults once. Dispatch by capabilities everywhere else.</summary>
internal static class StorageSelection
{
    internal const string Default = "postgres";
    private static readonly StorageCapabilities None = new();
    private static readonly StorageCapabilities Legacy = new(SharedRegistry: true, DeferredTasks: true,
        SignatureLedger: true, OrderedInbox: true, DistributedTurns: true, AdoNet: true,
        Hosted: new("postgres_kv", "postgres_log"));

    internal static StorageCapabilities Features(this IControlPlaneStorage? storage) => storage switch
    {
        IStorageCapabilities declared => declared.Capabilities
            ?? throw new InvalidOperationException($"Missing capabilities for storage '{storage.Name}'."),
        // Older releases of the built-in provider predate IStorageCapabilities.
        { Name: Default } when storage.GetType().FullName == "AutoOrg.Plugin.Postgres.Plugin" => Legacy,
        _ => None
    };

    internal static IControlPlaneStorage? ForActors(ActorStoreBindingEntry? binding, RuntimeProviders? plugins)
    {
        if (binding is null) return null;
        var storage = ServerPlugins.FindStorage(binding.Backend, plugins);
        if (binding.Backend.Equals(Default, StringComparison.OrdinalIgnoreCase) && !storage.Features().DistributedTurns)
            throw new InvalidOperationException($"Missing distributed storage plugin '{binding.Backend}'.");
        return storage;
    }

    internal static ISharedOrgRegistryStore RequireShared(IOrgRegistryStore registry)
    {
        if (registry is ISharedOrgRegistryStore shared) return shared;
        registry.Dispose();
        throw new InvalidOperationException("A shared registry provider must return ISharedOrgRegistryStore.");
    }

    internal static void RequireDistributed(IActorStateStore actors)
    {
        if (!actors.IsDistributed || !actors.Capabilities.StartsWith("durable", StringComparison.Ordinal))
            throw new InvalidOperationException("Storage must supply durable actors with distributed turn locking.");
    }

    internal static bool SupportsSharedRetirement(IInboxStore inbox)
    {
        var features = inbox.Capabilities.Split(';');
        return inbox is IFencedInboxStore && features.Contains("durable") && features.Contains("multi-writer");
    }

    internal static IInboxStore OpenOrderedInbox(ActorStoreBindingEntry binding, RuntimeProviders? plugins)
    {
        var storage = ServerPlugins.Storage(binding.Backend, plugins);
        if (!storage.Features().OrderedInbox)
            throw new InvalidOperationException($"Storage '{binding.Backend}' lacks an ordered inbox.");
        var inbox = storage.OrderedInbox(binding.Options);
        if (!SupportsSharedRetirement(inbox) || !inbox.Capabilities.Split(';').Contains(IInboxStore.OrderedOutputs))
        {
            (inbox as IDisposable)?.Dispose();
            throw new InvalidOperationException($"Hosted storage '{binding.Backend}' requires a durable, multi-writer ordered inbox with fenced retirement.");
        }
        return inbox;
    }
}
