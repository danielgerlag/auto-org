namespace AutoOrg.Server;

/// <summary>Opt in to the control-plane operations supported by an IControlPlaneStorage registration.
/// Return a stable declaration. The server checks declarations before invoking provider methods.</summary>
public interface IStorageCapabilities
{
    StorageCapabilities Capabilities { get; }
}

/// <summary>
/// SharedRegistry requires a registry implementing ISharedOrgRegistryStore. DistributedTurns promises
/// durable cross-process turn locking and stable ActorStoreId identity. OrderedInbox promises a durable,
/// multi-writer output feed with fenced retirement. Hosted requires all of these plus deferred tasks
/// and a signature ledger in the same account database. AdoNet selects an Orleans ADO.NET driver.
/// </summary>
public sealed record StorageCapabilities(
    bool SharedRegistry = false,
    bool DeferredTasks = false,
    bool SignatureLedger = false,
    bool OrderedInbox = false,
    bool DistributedTurns = false,
    bool AdoNet = false,
    HostedStorageDefaults? Hosted = null)
{
    /// <summary>Verify that the selected package owns every export receiving hosted storage settings.</summary>
    public HostedStorageDefaults RequireHosted(string name, IEnumerable<string> exports)
    {
        if (Hosted is null || !SharedRegistry || !DeferredTasks || !SignatureLedger || !OrderedInbox || !DistributedTurns)
            throw new InvalidOperationException($"Storage '{name}' lacks the capabilities required for hosted accounts.");
        var offered = exports.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var export in new[] { $"storage:{name}", $"actor:{name}", $"inbox:{name}", $"reminder:{name}",
                     $"thread:{name}", $"memory:{Hosted.KvMemory}", $"memory:{Hosted.LogMemory}" })
            if (!offered.Contains(export))
                throw new InvalidOperationException($"Hosted storage '{name}' requires export '{export}' in its package.");
        return Hosted;
    }
}

/// <summary>Storage-owned memory exports that receive the hosted database options.</summary>
public sealed record HostedStorageDefaults(string KvMemory, string LogMemory);
