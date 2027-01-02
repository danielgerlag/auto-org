using AutoOrg.Runtime;

namespace AutoOrg.Persistence.Gcs;

public sealed class Plugin : IRuntimePlugin
{
    public void Register(RuntimeProviders providers)
        => GcsPersistence.Register(providers);
}
