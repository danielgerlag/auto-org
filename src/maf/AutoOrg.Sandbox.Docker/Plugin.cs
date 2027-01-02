using AutoOrg.Runtime;

namespace AutoOrg.Sandbox.Docker;

public sealed class Plugin : IRuntimePlugin
{
    public void Register(RuntimeProviders providers)
        => DockerSandboxProviders.Register(providers);
}
