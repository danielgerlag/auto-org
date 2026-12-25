using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoOrg.Server;

/// <summary>Per-user data directory and private (owner-only) files of the desktop host.</summary>
internal static class DesktopFiles
{
    public const string HomeVariable = "AORG_DESKTOP_HOME";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static bool IsCustomHome => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(HomeVariable));

    /// <summary>A test's override. Ignored for the real data directory.</summary>
    public static string? TestVariable(string name)
        => IsCustomHome && Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    public static string ResolveHome()
    {
        var configured = Environment.GetEnvironmentVariable(HomeVariable);
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Library", "Application Support", "aorg");
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "aorg");
        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        return Path.Combine(string.IsNullOrWhiteSpace(xdg) ? Path.Combine(home, ".local", "share") : xdg, "aorg");
    }

    public static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Replaces <paramref name="path"/> atomically; only the current user can read it.</summary>
    public static void WritePrivate(string path, string content)
    {
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var stream = new FileStream(tmp, options))
            {
                stream.Write(Encoding.UTF8.GetBytes(content));
                // Otherwise a power cut can keep the new name and lose what is in it.
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally { File.Delete(tmp); }
    }

    public static void WritePrivateJson<T>(string path, T value) => WritePrivate(path, JsonSerializer.Serialize(value, Json));

    public static T? ReadJson<T>(string path) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (JsonException ex) { throw new InvalidOperationException($"{path} is damaged and can't be read. Restore it from a backup, or move it away to start without it.", ex); }
    }
}

/// <summary>How a client on this machine reaches the running host.</summary>
public sealed record DesktopEndpoint(int Port, int ProcessId, string Token, string Version)
{
    public string Origin => $"http://localhost:{Port}";
    /// <summary>The listener is IPv4 loopback only; the browser-facing name is localhost because passkeys need a domain.</summary>
    public string ApiBase => $"http://127.0.0.1:{Port}";

    internal static string PathIn(string home) => Path.Combine(home, "endpoint.json");
    internal static DesktopEndpoint? Read(string home) {
        try { return DesktopFiles.ReadJson<DesktopEndpoint>(PathIn(home)); }
        catch (InvalidOperationException) { return null; } // the next host writes a new one
    }
}

internal static class JsonText
{
    /// <summary>The named string, or null when it is missing or something else: request bodies aren't trusted to have the right types.</summary>
    public static string? Text(this JsonObject obj, string name) => obj[name] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
}
