using AutoOrg.Runtime;

namespace AutoOrg.Persistence.S3;

public sealed class Plugin : IRuntimePlugin
{
    public void Register(RuntimeProviders providers)
        => S3Persistence.Register(providers);
}
