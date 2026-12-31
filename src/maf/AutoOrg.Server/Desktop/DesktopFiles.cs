using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AutoOrg.Server;

/// <summary>Per-user data directory and private (owner-only) files of the desktop host.</summary>
internal static partial class DesktopFiles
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
            WhileInUse(() => { File.Move(tmp, path, overwrite: true); return true; });
        }
        finally { File.Delete(tmp); }
    }

    /// <summary>What <see cref="WritePrivate"/> calls a file until it is complete. Being killed or losing power leaves it behind, with everything in it.</summary>
    [GeneratedRegex(@"^(.+)\.[0-9a-f]{32}\.tmp\z", RegexOptions.Singleline)]
    private static partial Regex PartialName();

    // Links aren't followed: what they point to isn't ours.
    private static readonly EnumerationOptions OwnEntries = new() { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };

    private static List<string> Partials(string directory, Func<string, bool> ofFile)
        => !Directory.Exists(directory) ? []
            : Directory.EnumerateFiles(directory, "*.tmp", OwnEntries)
                .Where(path => PartialName().Match(Path.GetFileName(path)) is { Success: true } name && ofFile(name.Groups[1].Value)).ToList();

    private static void DeletePartial(string partial) => WhileInUse(() => { File.Delete(partial); return true; });

    /// <summary>
    /// Deletes what unfinished saves of these files left in one directory. The caller must be the only one that can be saving
    /// them, or it breaks a save under way.
    /// </summary>
    public static void DeletePartials(string directory, Func<string, bool> ofFile) => Partials(directory, ofFile).ForEach(DeletePartial);

    public static void DeletePartialsOf(string path) => DeletePartials(Path.GetDirectoryName(path)!, name => name == Path.GetFileName(path));

    /// <summary>The same when starting, optionally also in the directories below. What can't be deleted is reported and stays, and the rest still goes.</summary>
    public static void TryDeletePartials(string directory, Func<string, bool> ofFile, bool below = false)
    {
        Try(directory, () => Partials(directory, ofFile).ForEach(partial => Try(partial, () => DeletePartial(partial))));
        if (below && Directory.Exists(directory))
            Try(directory, () => Directory.GetDirectories(directory, "*", OwnEntries).ToList().ForEach(inner => TryDeletePartials(inner, ofFile, below)));

        static void Try(string path, Action action)
        {
            try { action(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"[aorg-server] could not remove what an unfinished save may have left in {path}, which can hold a secret: {ex.Message}");
            }
        }
    }

    public static void WritePrivateJson<T>(string path, T value) => WritePrivate(path, JsonSerializer.Serialize(value, Json));

    public static T? ReadJson<T>(string path) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(WhileInUse(() => ReadText(path)), Json); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (JsonException ex) { throw new InvalidOperationException($"{path} is damaged and can't be read. Restore it from a backup, or move it away to start without it.", ex); }
    }

    private static string ReadText(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd();
    }

    /// <summary>Windows refuses to open a file while another process replaces it, and to replace one that is open. Both last milliseconds.</summary>
    private static T WhileInUse<T>(Func<T> action)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return action(); }
            catch (Exception ex) when (OperatingSystem.IsWindows() && attempt < 100
                && ex is UnauthorizedAccessException or IOException { HResult: unchecked((int)0x80070020) }) { Thread.Sleep(10); }
        }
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
