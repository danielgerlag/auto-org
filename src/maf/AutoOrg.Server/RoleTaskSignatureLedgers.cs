using AutoOrg.Runtime;

namespace AutoOrg.Server;

public static class RoleTaskSignatureLedgers
{
    public static IRoleTaskSignatureLedger? Create(OrgRuntimeConfig config, string scope)
    {
        var binding = config.ActorBinding;
        var storage = StorageSelection.ForActors(binding, config.Plugins);
        var features = storage.Features();
        if (features.SignatureLedger)
            return storage!.Ledger(binding!.Options, scope)
                ?? throw new InvalidOperationException($"Storage '{binding.Backend}' returned no signature ledger.");
        if (features.DistributedTurns || features.SharedRegistry)
            throw new InvalidOperationException($"Distributed storage '{binding!.Backend}' requires a shared signature ledger.");
        return null;
    }
}
