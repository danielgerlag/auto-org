using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutoOrg.Server;

/// <summary>Explicit operator provisioning only. The running host never fetches packages.</summary>
internal static class PluginLockfile
{
    private sealed record Pin(string Id, string Version, string Sha256, string? Registry = null, string? Archive = null);
    private sealed record Document(int SchemaVersion, Pin[] Plugins);
    private const int MaxBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(PluginPackages.Json)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static void Validate(Document document)
    {
        if (document.SchemaVersion != 1 || document.Plugins.Length == 0)
            throw new InvalidDataException("Expected a schema 1 lockfile with at least one plugin.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pin in document.Plugins)
        {
            if (pin is null || !ids.Add(pin.Id))
                throw new InvalidDataException("Expected unique, non-null plugin entries.");
            if ((pin.Registry is null) == (pin.Archive is null))
                throw new InvalidDataException($"Specify exactly one registry or archive for '{pin.Id}'.");
            PluginRegistry.ValidatePin(pin.Id, pin.Version, pin.Sha256, pin.Registry);
            if (pin.Archive is { } file && (!PluginPackages.SafeName(file) || !file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Offline archives must be ZIP filenames beside the lockfile.");
        }
    }

    internal static void Create(string lockfile, string[] archives, string? registry = null)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(lockfile))!;
        var stage = Directory.CreateTempSubdirectory("aorg-lock-");
        try
        {
            var pins = new List<Pin>();
            var packages = new List<PluginManifest>();
            foreach (var archive in archives)
            {
                using var input = File.OpenRead(archive);
                var hash = Convert.ToHexStringLower(SHA256.HashData(input));
                var package = PluginPackages.Install(stage.FullName, archive, hash);
                packages.Add(package);
                pins.Add(new Pin(package.Id, package.Version, hash, registry,
                    registry is null ? Path.GetRelativePath(directory, archive) : null));
            }
            var document = new Document(1, pins.OrderBy(p => p.Id, StringComparer.Ordinal).ToArray());
            Validate(document);
            PluginCatalog.Resolve(ServerPlugins.Bundled.Concat(packages).ToArray(), null);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(document, Json);
            if (bytes.Length > MaxBytes) throw new InvalidDataException("Lockfile exceeds 1 MiB.");
            var temp = Path.Combine(directory, $".lock-{Guid.NewGuid():N}");
            try
            {
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, lockfile);
            }
            finally { File.Delete(temp); }
        }
        finally { stage.Delete(recursive: true); }
    }

    internal static IReadOnlyList<PluginManifest> Restore(string root, string lockfile, Action<string[]>? run = null)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (Path.Exists(root))
            throw new InvalidDataException("Restore requires a new plugin directory. Choose an unused path.");
        using var stream = File.OpenRead(lockfile);
        if (stream.Length > MaxBytes) throw new InvalidDataException("Lockfile exceeds 1 MiB.");
        var document = JsonSerializer.Deserialize<Document>(stream, Json)
            ?? throw new InvalidDataException("Missing plugin lockfile.");
        Validate(document);
        var directory = Path.GetDirectoryName(Path.GetFullPath(lockfile))!;
        // Keep the staging directory on the destination volume for a single rename.
        var stage = Path.Combine(Path.GetDirectoryName(root)!, $".restore-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            var packages = new List<PluginManifest>();
            foreach (var pin in document.Plugins)
            {
                packages.Add(pin.Registry is { } registry
                    ? PluginRegistry.Pull(stage, registry, pin.Id, pin.Version, pin.Sha256, run)
                    : PluginPackages.Install(stage, Path.Combine(directory, pin.Archive!), pin.Sha256, pin.Id, pin.Version));
            }
            PluginCatalog.Resolve(ServerPlugins.Bundled.Concat(packages).ToArray(), null);
            Directory.Move(stage, root);
            return packages;
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }
}
