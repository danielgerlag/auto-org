using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoOrg.Server;

internal static class PluginRegistry
{
    internal const string Default = "ghcr.io/danielgerlag/auto-org/plugins";
    internal const string Artifact = "application/vnd.autoorg.plugin.v1";
    internal const string Layer = "application/vnd.autoorg.plugin.v1+zip";

    internal static void ValidatePin(string id, string version, string hash, string? registry)
    {
        PluginPackages.ValidateId(id);
        if ((registry is not null && !Regex.IsMatch(registry, @"\A[a-zA-Z0-9][a-zA-Z0-9.-]*(?::[0-9]+)?(?:/[a-z0-9][a-z0-9._-]*)*\z"))
            || !Regex.IsMatch(version, @"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?\z")
            || !Regex.IsMatch(hash, @"\A[0-9a-fA-F]{64}\z"))
            throw new InvalidDataException("Expected registry[/namespace], plugin id, version and trusted ZIP SHA-256.");
    }

    // ORAS handles the registry challenge and uses the operator's existing credential store.
    // Fetch only the verified layer, never extract registry-supplied filenames.
    internal static PluginManifest Pull(string root, string registry, string id, string version, string hash,
        Action<string[]>? run = null)
    {
        ValidatePin(id, version, hash, registry);
        run ??= RunOras;
        var repository = $"{registry}/{id}";
        var digest = $"sha256:{hash.ToLowerInvariant()}";
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var manifest = Path.Combine(temp.FullName, "manifest.json");
            var zip = Path.Combine(temp.FullName, "plugin.zip");
            run(["manifest", "fetch", "--output", manifest, $"{repository}:{version}"]);
            if (new FileInfo(manifest).Length > 1024 * 1024)
                throw new InvalidDataException("Plugin manifest exceeds size limit.");
            using var doc = JsonDocument.Parse(File.ReadAllBytes(manifest));
            var item = doc.RootElement;
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("artifactType", out var type)
                || !type.ValueEquals(Artifact) || !item.TryGetProperty("layers", out var layers)
                || layers.ValueKind != JsonValueKind.Array || layers.GetArrayLength() != 1
                || !layers[0].TryGetProperty("mediaType", out var media) || !media.ValueEquals(Layer)
                || !layers[0].TryGetProperty("digest", out var pin) || !pin.ValueEquals(digest)
                || !layers[0].TryGetProperty("size", out var size) || !size.TryGetInt64(out var bytes)
                || bytes is <= 0 or > 512 * 1024 * 1024)
                throw new InvalidDataException("Expected one AutoOrg ZIP layer matching the trusted SHA-256.");
            run(["blob", "fetch", "--output", zip, $"{repository}@{digest}"]);
            return PluginPackages.Install(root, zip, hash, id, version);
        }
        finally { temp.Delete(recursive: true); }
    }

    private static void RunOras(string[] args)
    {
        var info = new ProcessStartInfo("oras") { UseShellExecute = false };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var child = Process.Start(info) ?? throw new IOException("Install ORAS to pull plugins.");
        if (!child.WaitForExit(300_000))
        {
            child.Kill(entireProcessTree: true);
            throw new IOException("ORAS timed out.");
        }
        if (child.ExitCode != 0) throw new IOException($"ORAS {args[0]} fetch failed ({child.ExitCode}).");
    }
}
