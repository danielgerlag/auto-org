using AutoOrg.Core;
using AutoOrg.Plugin.Sdk;
using AutoOrg.Runtime;

namespace SamplePlugin;

public sealed class Plugin : IPlugin<IRuntimeRegistrar>
{
    public void Register(IRuntimeRegistrar registrar)
    {
        registrar.RegisterMemory("sample_kv", (name, kind, binding, _, _) =>
        {
            if (kind != MemoryKind.Kv || binding.Path is not null)
                throw new OrgBindingsValidationException("sample_kv requires volatile KV memory without a path.");
            return new InMemoryStoreBackend(name, kind);
        });
    }
}
