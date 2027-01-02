using AutoOrg.Core;
using AutoOrg.Plugin.Abstractions;
using AutoOrg.Runtime;

namespace Example;

// Illustrates a site-specific storage layout using the host's single-writer JSON backend.
public sealed class BoardPlugin : IAutoOrgPlugin
{
    public void Register(ServerProviders providers)
    {
        providers.RegisterMemory("board_kv", (name, kind, binding, root, _) =>
        {
            if (kind != MemoryKind.Kv || string.IsNullOrWhiteSpace(binding.Path))
                throw new OrgBindingsValidationException("board_kv requires a KV memory and a path.");
            var directory = Path.GetFullPath(binding.Path, root);
            return new JsonFileKvMemoryBackend(name, Path.Combine(directory, Uri.EscapeDataString(name) + ".json"));
        });
    }
}
