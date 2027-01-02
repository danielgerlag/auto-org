using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AutoOrg.Server;

internal sealed record PluginManifest(int SchemaVersion, int ContractVersion, string Id, string Version, string EntryAssembly,
    string[] Exports, string? EntryType = null, Dictionary<string, JsonElement>? Schemas = null,
    Dictionary<string, string[]>? Requires = null, string? MinHostVersion = null, string? MaxHostVersion = null);

internal static class PluginPackages
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    public static IReadOnlyList<PluginManifest> List(string root, bool manifestOnly = false)
    {
        RejectLink(root);
        return Directory.EnumerateDirectories(root)
            .Where(path => !Path.GetFileName(path).StartsWith('.'))
            .Order(StringComparer.Ordinal)
            .Select(path => Read(path, Path.GetFileName(path), manifestOnly)).ToArray();
    }

    public static PluginManifest Install(string root, string archive, string sha256, string? expectedId = null, string? expectedVersion = null)
    {
        if (!Regex.IsMatch(sha256, @"\A[0-9a-fA-F]{64}\z"))
            throw new InvalidDataException("Expected a 64-digit SHA-256 checksum.");
        // Extract the verified snapshot even if another process rewrites the source ZIP.
        using var input = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        using (var source = File.OpenRead(archive))
        {
            if (source.Length > 512 * 1024 * 1024)
                throw new InvalidDataException("Plugin archive exceeds size limit.");
            source.CopyTo(input);
        }
        input.Position = 0;
        if (!Convert.ToHexString(SHA256.HashData(input)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Plugin archive SHA-256 mismatch.");
        input.Position = 0;
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        Directory.CreateDirectory(root);
        RejectLink(root);
        var stage = Path.Combine(root, $".install-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            Extract(zip, stage);
            var manifest = Read(stage, expectedId);
            if (expectedVersion != null && manifest.Version != expectedVersion)
                throw new InvalidDataException("Plugin version differs from the requested version.");
            // Serialize catalog checks and publication across concurrent installers.
            using var gate = new FileStream(Path.Combine(root, ".install.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            var destination = Path.Combine(root, manifest.Id);
            if (Directory.Exists(destination))
                throw new InvalidDataException($"Plugin '{manifest.Id}' already installed. Remove it first.");
            PluginCatalog.Index(ServerPlugins.Bundled.Concat(List(root, manifestOnly: true)).Append(manifest));
            Directory.Move(stage, destination);
            return manifest;
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    public static void Remove(string root, string id)
    {
        ValidateId(id);
        var path = Path.Combine(root, id);
        if (!Directory.Exists(path)) throw new InvalidDataException($"Plugin '{id}' is not installed.");
        RejectLink(root);
        RejectLink(path);
        // Keep the package marker guard, but allow recovery from broken binaries or metadata.
        RejectLink(Path.Combine(path, "plugin.json"));
        var removed = Path.Combine(root, $".remove-{Guid.NewGuid():N}");
        Directory.Move(path, removed);
        Directory.Delete(removed, recursive: true);
    }

    private static void Extract(ZipArchive zip, string stage)
    {
        if (zip.Entries.Count > 4096) throw new InvalidDataException("Too many plugin files.");
        long remaining = 512 * 1024 * 1024;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName;
            if (!names.Add(name) || name.Length > 512 || name.Split('/').Any(part => !SafeName(part))
                || ((entry.ExternalAttributes >> 16) & 0xf000) is not (0 or 0x8000)
                || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Invalid or duplicate plugin path: {name}");
            remaining -= entry.Length;
            if (remaining < 0 || (name == "plugin.json" && entry.Length > 16384))
                throw new InvalidDataException("Plugin exceeds size limit.");
            var path = Path.Combine(stage, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            entry.ExtractToFile(path);
        }
    }

    internal static bool SafeName(string part) =>
        Regex.IsMatch(part, @"\A[A-Za-z0-9_+.-]{1,255}\z") && !part.EndsWith('.')
        && !Regex.IsMatch(part, @"\A(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static void ValidateId(string id)
    {
        if (!SafeName(id) || !Regex.IsMatch(id, @"\A[a-z0-9][a-z0-9-]{0,63}\z"))
            throw new InvalidDataException($"Invalid plugin id: {id}");
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Plugin paths cannot be links: {path}");
    }

    private static PluginManifest Read(string path, string? expectedId = null, bool manifestOnly = false)
    {
        try
        {
            return ReadMetadata(path, expectedId, manifestOnly);
        }
        catch (Exception ex) when (ex is JsonException or BadImageFormatException or IOException)
        {
            throw new InvalidDataException($"Invalid plugin at '{path}': {ex.Message}", ex);
        }
    }

    private static PluginManifest ReadMetadata(string path, string? expectedId, bool manifestOnly)
    {
        RejectLink(path);
        var file = Path.Combine(path, "plugin.json");
        RejectLink(file);
        using var stream = File.OpenRead(file);
        var manifest = Parse(stream, expectedId);
        if (!manifestOnly) ValidateFiles(path, manifest);
        return manifest;
    }

    internal static void ValidateFiles(string path, PluginManifest manifest)
    {
        RejectLink(path);
        var assembly = Path.Combine(path, manifest.EntryAssembly);
        RejectLink(assembly);
        var deps = Path.ChangeExtension(assembly, ".deps.json");
        RejectLink(deps);
        var name = AssemblyName.GetAssemblyName(assembly).Name;
        using var document = JsonDocument.Parse(File.ReadAllBytes(deps));
        if (name != Path.GetFileNameWithoutExtension(assembly)
            || document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("targets", out var targets)
            || targets.ValueKind != JsonValueKind.Object
            || !targets.TryGetProperty(".NETCoreApp,Version=v10.0", out var target)
            || target.ValueKind != JsonValueKind.Object
            || !target.EnumerateObject().Any(item => item.Name.StartsWith(name + "/", StringComparison.Ordinal)
                && item.Value.ValueKind == JsonValueKind.Object
                && item.Value.TryGetProperty("runtime", out var runtime)
                && runtime.ValueKind == JsonValueKind.Object
                && runtime.TryGetProperty(manifest.EntryAssembly, out var dll)
                && dll.ValueKind == JsonValueKind.Object))
            throw new InvalidDataException("Expected a portable .NET 10 plugin with matching dependencies.");
    }

    private static bool ValidNames(string[] names) =>
        names.Length > 0 && names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == names.Length
        && names.All(e => e != null && Regex.IsMatch(e,
            @"\A(storage|messaging|memory|model|sandbox|actor|thread|file|inbox|reminder):[a-zA-Z0-9_.-]+\z"));

    internal static PluginManifest Parse(Stream stream, string? expectedId)
    {
        var manifest = JsonSerializer.Deserialize<PluginManifest>(stream, Json)
            ?? throw new InvalidDataException("Missing plugin manifest.");
        ValidateId(manifest.Id);
        var exports = manifest.Exports;
        if (manifest.ContractVersion != 1 || manifest.SchemaVersion != 2
            || manifest.Schemas?.Any(pair => !exports.Contains(pair.Key) || pair.Value.ValueKind != JsonValueKind.Object) == true
            || !ValidNames(exports)
            || manifest.Requires?.Any(pair => !exports.Contains(pair.Key) || pair.Value is null
                || !ValidNames(pair.Value) || pair.Value.Intersect(exports, StringComparer.OrdinalIgnoreCase).Any()) == true
            || (manifest.EntryType is null && exports.Any(e => !e.StartsWith("messaging:", StringComparison.Ordinal)))
            || (expectedId != null && manifest.Id != expectedId)
            || !Regex.IsMatch(manifest.Version, @"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?\z")
            || !SafeName(manifest.EntryAssembly) || !manifest.EntryAssembly.EndsWith(".dll", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid or incompatible plugin manifest.");
        PluginCompatibility.Validate(manifest, AutoOrgServerOptions.ServerVersion);
        // Legacy schema 2 archives omitted dependencies that the server used to infer.
        if (manifest.Requires is null && typeof(PluginPackages).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == $"PluginRequires.{manifest.Id}")?.Value is { } defaults)
        {
            var requires = JsonSerializer.Deserialize<Dictionary<string, string[]>>(defaults, Json)!;
            if (requires.Keys.All(exports.Contains)) return manifest with { Requires = requires };
        }
        return manifest;
    }

    internal static void UnpackBundle(Stream stream, string directory, PluginManifest expected)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        Extract(archive, directory);
        Read(directory, expected.Id);
    }
}
