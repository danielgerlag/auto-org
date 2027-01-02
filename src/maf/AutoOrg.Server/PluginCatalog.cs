namespace AutoOrg.Server;

/// <summary>Resolve the catalog from metadata before executing any registration code.</summary>
internal static class PluginCatalog
{
    internal static Dictionary<string, PluginManifest> Index(IEnumerable<PluginManifest> packages)
    {
        var owners = new Dictionary<string, PluginManifest>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var package in packages)
        {
            if (!ids.Add(package.Id))
                throw new InvalidDataException($"Duplicate plugin id '{package.Id}'.");
            foreach (var export in package.Exports)
                if (!owners.TryAdd(export, package))
                    throw new InvalidDataException($"Export '{export}' conflicts between '{owners[export].Id}' and '{package.Id}'.");
        }
        return owners;
    }

    internal static IReadOnlyList<PluginManifest> Resolve(IReadOnlyList<PluginManifest> packages, ISet<string>? requested,
        Action<string, string>? dependency = null)
    {
        var owners = Index(packages);
        // Registration is per package, but only selected exports activate dependencies.
        // A second export of an already selected package can add more edges.
        var pending = new Queue<string>(owners.Keys.Where(e => requested is null || requested.Contains(e)));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dependencies = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        while (pending.TryDequeue(out var export))
        {
            if (!seen.Add(export)) continue;
            var package = owners[export];
            if (!dependencies.TryGetValue(package.Id, out var edges))
                dependencies.Add(package.Id, edges = new(StringComparer.Ordinal));
            if (package.Requires?.GetValueOrDefault(export) is not { } requires) continue;
            foreach (var required in requires)
            {
                if (!owners.TryGetValue(required, out var target) || !target.Exports.Contains(required))
                    throw new InvalidDataException($"Plugin '{package.Id}' export '{export}' requires missing export '{required}'.");
                dependency?.Invoke(export, required);
                edges.Add(target.Id);
                pending.Enqueue(required);
            }
        }

        var ordered = new List<PluginManifest>();
        while (dependencies.Count > 0)
        {
            var before = ordered.Count;
            foreach (var package in packages)
            {
                if (!dependencies.TryGetValue(package.Id, out var edges) || edges.Any(dependencies.ContainsKey)) continue;
                ordered.Add(package);
                dependencies.Remove(package.Id);
            }
            if (ordered.Count == before)
                throw new InvalidDataException($"Plugin dependency cycle blocks: {string.Join(", ", dependencies.Keys)}.");
        }
        return ordered;
    }
}
