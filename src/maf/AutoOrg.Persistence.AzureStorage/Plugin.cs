using AutoOrg.Runtime;

namespace AutoOrg.Persistence.AzureStorage;

public sealed class Plugin : IRuntimePlugin
{
    public void Register(RuntimeProviders providers)
    {
        AzureStoragePersistence.Register(providers);
        providers.RegisterSandbox("aca_sandbox", context => new AzureAcaSandboxProvider(context));
    }
}
