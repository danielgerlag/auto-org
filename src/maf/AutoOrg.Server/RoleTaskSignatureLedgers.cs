using AutoOrg.Runtime;

namespace AutoOrg.Server;

public static class RoleTaskSignatureLedgers
{
    public static IRoleTaskSignatureLedger? Create(OrgRuntimeConfig config, string scope)
    {
        var binding = config.ActorBinding;
        return string.Equals(binding?.Backend, "postgres", StringComparison.OrdinalIgnoreCase)
            ? ServerPlugins.Storage(binding!.Backend, config.Plugins).Ledger(binding.Options, scope)
            : null;
    }
}
