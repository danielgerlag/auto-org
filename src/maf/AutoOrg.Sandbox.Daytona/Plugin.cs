using AutoOrg.Runtime;

namespace AutoOrg.Sandbox.Daytona;

public sealed class Plugin : IRuntimePlugin
{
    public void Register(RuntimeProviders providers)
        => DaytonaSandboxProviders.Register(providers);
}
