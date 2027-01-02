using AutoOrg.Runtime;

namespace AutoOrg.Plugin.Postgres;

public sealed class Plugin : IRuntimePlugin
{
    public void Register(RuntimeProviders providers)
        => Persistence.Postgres.PostgresPersistence.RegisterStores(providers);
}
