using AutoOrg.Runtime;

namespace AutoOrg.Plugin.Pgvector;

public sealed class Plugin : IRuntimePlugin
{
    public void Register(RuntimeProviders providers)
        => Persistence.Postgres.PostgresPersistence.RegisterPgvector(providers);
}
