using AutoOrg.Runtime;

namespace AutoOrg.Sandbox.Kubernetes;

public sealed class Plugin : IRuntimePlugin
{
    public void Register(RuntimeProviders providers)
        => KubernetesSandboxProviders.Register(providers);
}
