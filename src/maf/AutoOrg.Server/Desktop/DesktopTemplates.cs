using System.Reflection;
using System.Text.Json.Nodes;

namespace AutoOrg.Server;

/// <summary>A starter organization. <see cref="About"/> is its `template.json`.</summary>
internal sealed record DesktopTemplate(string Id, string Source, JsonObject About)
{
    public string Title => About["title"]?.GetValue<string>() ?? Id;
    public string Description => About["description"]?.GetValue<string>() ?? "";
    public bool NeedsModel => About["needsModel"]?.GetValue<bool>() ?? false;
}

/// <summary>The starter organizations that were in the repository's `templates` folder when this was built. There may be none.</summary>
internal static class DesktopTemplates
{
    private const string Prefix = "templates/";
    private static readonly Lazy<IReadOnlyList<DesktopTemplate>> Loaded = new(() => Load(typeof(DesktopTemplates).Assembly));

    public static IReadOnlyList<DesktopTemplate> All => Loaded.Value;

    internal static IReadOnlyList<DesktopTemplate> Load(Assembly assembly)
    {
        // Resource names keep the separators of the machine that built them.
        var files = assembly.GetManifestResourceNames().Select(n => (Name: n, Path: n.Replace('\\', '/')))
            .Where(n => n.Path.StartsWith(Prefix, StringComparison.Ordinal)).ToDictionary(n => n.Path[Prefix.Length..], n => n.Name, StringComparer.Ordinal);
        string Read(string path)
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(files[path])!);
            return reader.ReadToEnd();
        }
        return files.Keys.Where(p => p.EndsWith("/template.json", StringComparison.Ordinal)).Select(p => p[..p.IndexOf('/')]).Distinct(StringComparer.Ordinal)
            .Where(id => files.ContainsKey($"{id}/org.aorg")).Order(StringComparer.Ordinal)
            .Select(id => new DesktopTemplate(id, Read($"{id}/org.aorg"), JsonNode.Parse(Read($"{id}/template.json"))!.AsObject())).ToList();
    }
}
