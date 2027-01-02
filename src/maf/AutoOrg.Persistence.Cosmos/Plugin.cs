using AutoOrg.Runtime;

namespace AutoOrg.Persistence.Cosmos;

public sealed class Plugin : IRuntimePlugin
{
    public void Register(RuntimeProviders providers)
        => CosmosPersistence.Register(providers);
}
