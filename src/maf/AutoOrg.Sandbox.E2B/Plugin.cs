using AutoOrg.Runtime;

namespace AutoOrg.Sandbox.E2B;

public sealed class Plugin : IRuntimePlugin
{
    public void Register(RuntimeProviders providers)
        => E2BSandboxProviders.Register(providers);
}
