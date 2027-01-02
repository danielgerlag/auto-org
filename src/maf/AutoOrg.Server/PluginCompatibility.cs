using AutoOrg.Core;

namespace AutoOrg.Server;

internal static class PluginCompatibility
{
    // Share the strict SemVer 2.0 parser used for verifier version precedence.
    private static ProofVerifierVersion Parse(string value, string id)
    {
        if (value != value.Trim() || value.StartsWith('v') || value.StartsWith('V')
            || !ProofVerifierVersion.TryParse(value, out var version))
            throw new InvalidDataException($"Plugin '{id}' has an invalid host version '{value}'. Expected SemVer.");
        return version;
    }

    public static void Validate(PluginManifest plugin, string host)
    {
        if (plugin.MinHostVersion is null && plugin.MaxHostVersion is null) return;
        var current = Parse(host, plugin.Id);
        ProofVerifierVersion? min = plugin.MinHostVersion is { } l ? Parse(l, plugin.Id) : null;
        ProofVerifierVersion? max = plugin.MaxHostVersion is { } h ? Parse(h, plugin.Id) : null;
        if (min.HasValue && max.HasValue && min.Value.CompareTo(max.Value) >= 0)
            throw new InvalidDataException($"Plugin '{plugin.Id}' has an empty host version range.");
        if ((min.HasValue && current.CompareTo(min.Value) < 0) || (max.HasValue && current.CompareTo(max.Value) >= 0))
            throw new InvalidDataException($"Plugin '{plugin.Id}' requires host [{plugin.MinHostVersion}, {plugin.MaxHostVersion}). This server is {host}.");
    }
}
