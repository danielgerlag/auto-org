using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutoOrg.Runtime;

namespace AutoOrg.Server;

internal sealed record AiClient(string Id, string Name, string ConfigPath, bool Installed, ServerEntries Entries, string Next);

/// <summary>`aorg-server connect`: adds aorg to the settings of the AI apps on this computer, or takes it out again.</summary>
internal static class ClientConnect
{
    private const string BackupSuffix = ".aorg-backup";
    /// <summary>Marks our unfinished saves: the folder is another app's, which can save its settings under a similar temporary name.</summary>
    private const string PartialSuffix = ".aorg";
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Where each app keeps its MCP servers (checked against the vendors' documentation on 2026-12-24).
    /// VS Code: its agent reads `~/.copilot/mcp-config.json`. The older profile `mcp.json`, which `code --add-mcp` writes,
    /// belongs to a harness that is removed in February 2027.
    /// </summary>
    public static IReadOnlyList<AiClient> Clients(UserFolders folders)
    {
        static JsonObject Basic(ServerCommand s) => new() { ["command"] = s.Command, ["args"] = new JsonArray([.. s.Arguments.Select(a => (JsonNode)a)]) };
        static JsonObject Copilot(ServerCommand s)
        {
            var entry = Basic(s);
            entry.Insert(0, "type", "stdio");
            entry["tools"] = new JsonArray("*");
            return entry;
        }

        // The Windows Store build of Claude sees its own copy of the settings folder.
        var claude = Path.Combine(folders.LocalAppData, "Packages", "Claude_pzs8sxrjxfjjc", "LocalCache", "Roaming", "Claude");
        if (folders.Os != DesktopOs.Windows || !Directory.Exists(claude)) claude = folders.AppSettings("Claude");
        var gemini = Path.Combine(folders.Home, ".gemini");
        var codex = folders.CodexHome ?? Path.Combine(folders.Home, ".codex");
        return
        [
            new("claude", "Claude", Path.Combine(claude, "claude_desktop_config.json"), Directory.Exists(claude),
                new JsonServerEntries("mcpServers", Basic), "Quit Claude completely and open it again."),
            new("vscode", "VS Code", Path.Combine(folders.CopilotHome ?? Path.Combine(folders.Home, ".copilot"), "mcp-config.json"),
                Directory.Exists(folders.AppSettings("Code", "User")) || Directory.Exists(folders.AppSettings("Code - Insiders", "User")),
                new JsonServerEntries("mcpServers", Copilot), "No restart needed: start a new chat with the Copilot harness. Copilot CLI shares this setting."),
            new("antigravity", "Antigravity", Path.Combine(gemini, "config", "mcp_config.json"),
                Directory.Exists(Path.Combine(gemini, "config")) || Directory.Exists(Path.Combine(gemini, "antigravity")),
                new JsonServerEntries("mcpServers", Basic), "Restart Antigravity."),
            new("chatgpt", "ChatGPT", Path.Combine(codex, "config.toml"), Directory.Exists(codex),
                new TomlServerEntries(), "Restart the ChatGPT app. Codex shares this setting.")
        ];
    }

    public static int Run(string[] args)
    {
        var clients = Clients(UserFolders.Current());
        var names = args.Where(a => !a.StartsWith('-')).ToList();
        var unknown = args.FirstOrDefault(a => a.StartsWith('-') ? a is not ("--dry-run" or "--undo") : a != "all" && clients.All(c => c.Id != a));
        if (unknown is not null || names.Count > 1)
        {
            Console.Error.WriteLine($"Usage: aorg-server connect [{string.Join(" | ", clients.Select(c => c.Id))} | all] [--dry-run] [--undo]");
            return 1;
        }
        var (dryRun, undo) = (args.Contains("--dry-run"), args.Contains("--undo"));
        // Undo also covers an app that has been removed since.
        var chosen = names is [var id] && id != "all" ? clients.Where(c => c.Id == id).ToList() : clients.Where(c => c.Installed || undo && File.Exists(c.ConfigPath)).ToList();
        if (chosen.Count == 0)
        {
            Console.Error.WriteLine(undo ? "No connected AI apps were found." : $"None of these AI apps were found for this user: {string.Join(", ", clients.Select(c => c.Name))}. Name one to connect it anyway.");
            return undo ? 0 : 1;
        }
        var (command, prefix) = DesktopHost.StableSelfCommand();
        var server = new ServerCommand(command, [.. prefix, "mcp"]);
        var failed = false;
        using var turn = dryRun ? null : TakeTurn($"{Environment.UserDomainName}/{Environment.UserName}", TimeSpan.FromSeconds(30));
        foreach (var client in chosen)
        {
            try { Console.WriteLine($"{client.Name}: {(undo ? Disconnect(client, dryRun) : Connect(client, server, dryRun))}"); }
            catch (Exception ex) when (ex is ConfigFileException or IOException or UnauthorizedAccessException)
            {
                failed = true;
                Console.Error.WriteLine($"{client.Name}: nothing was changed. {(ex is ConfigFileException ? $"{client.ConfigPath} was left alone because {ex.Message}." : ex.Message)}");
            }
        }
        return failed ? 1 : 0;
    }

    /// <summary>
    /// One run at a time changes these files, so that what another run is saving isn't taken for what a killed one left.
    /// Not a lock in the data directory: undoing works after that is deleted, and mustn't bring it back.
    /// </summary>
    internal static IDisposable TakeTurn(string account, TimeSpan limit)
    {
        // Windows shares the name between accounts, and refuses one account what another has.
        var name = $"aorg-connect-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(account)))[..16]}";
        var mutex = new Mutex(false, name, new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
        try
        {
            if (mutex.WaitOne(limit)) return new Turn(mutex);
        }
        // The run that had it was killed.
        catch (AbandonedMutexException) { return new Turn(mutex); }
        mutex.Dispose();
        throw new InvalidOperationException("Another `aorg-server connect` hasn't finished. Try again.");
    }

    private sealed class Turn(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    /// <summary>Deletes what killed runs left next to this app's settings, which holds a copy of them. The caller has the turn.</summary>
    private static void DeletePartials(AiClient client)
    {
        foreach (var path in new[] { Target(client.ConfigPath), client.ConfigPath + BackupSuffix })
            DesktopFiles.TryDeletePartials(Path.GetDirectoryName(path)!, name => name == Path.GetFileName(path) + PartialSuffix);
    }

    internal static string Connect(AiClient client, ServerCommand server, bool dryRun)
    {
        if (!dryRun) DeletePartials(client);
        var original = Read(client.ConfigPath);
        var updated = client.Entries.Set(original?.Text ?? "", server);
        if (updated == original?.Text) return "already connected.";
        if (dryRun) return $"would change {client.ConfigPath}\n{Changes(original?.Text ?? "", updated)}";
        var backup = "";
        // An entry that is already ours is being updated: the copy from before it was added is still the one to keep.
        if (original is not null && client.Entries.Find(original.Text) is null)
        {
            Write(client.ConfigPath + BackupSuffix, original.Bytes, like: Target(client.ConfigPath));
            backup = $" The original is saved as {Path.GetFileName(client.ConfigPath)}{BackupSuffix}.";
        }
        Replace(client.ConfigPath, original, updated);
        return $"connected. {client.Next}\n  Changed {client.ConfigPath}.{backup}";
    }

    internal static string Disconnect(AiClient client, bool dryRun)
    {
        if (!dryRun) DeletePartials(client);
        if (Read(client.ConfigPath) is not { } current || client.Entries.Find(current.Text) is not { } server) return "not connected.";
        if (!server.IsAorg) return $"has a different server named \"{ServerEntries.Name}\", which was left alone.";
        var backupPath = client.ConfigPath + BackupSuffix;
        var backup = Read(backupPath);
        // Adding our entry to the original gives exactly this file, so nothing else has changed since.
        var untouched = Reproduces(client, backup?.Text ?? "", server, current.Text);
        var restored = untouched ? backup?.Text : client.Entries.Remove(current.Text);
        if (dryRun)
            return restored is null ? $"would delete {client.ConfigPath}, which holds nothing else." : $"would change {client.ConfigPath}\n{Changes(current.Text, restored)}";
        if (restored is null) File.Delete(Target(client.ConfigPath));
        else Replace(client.ConfigPath, current, restored);
        if (untouched) File.Delete(backupPath);
        return $"disconnected. {client.Next}\n  {(restored is null ? "Deleted" : untouched ? "Restored" : "Changed")} {client.ConfigPath}.";
    }

    private static bool Reproduces(AiClient client, string before, ServerCommand server, string now)
    {
        try { return client.Entries.Find(before) is null && client.Entries.Set(before, server) == now; }
        catch (ConfigFileException) { return false; }
    }

    // ---------------------------------------------------------------- files

    private sealed record ConfigFile(byte[] Bytes, string Text);

    /// <summary>The text, without a byte order mark. Null when there is no file.</summary>
    private static ConfigFile? Read(string path)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        try { return new ConfigFile(bytes, StrictUtf8.GetString(HasMark(bytes) ? bytes.AsSpan(3) : bytes)); }
        catch (DecoderFallbackException) { throw new ConfigFileException("it isn't UTF-8 text"); }
    }

    private static bool HasMark(byte[] bytes) => bytes.AsSpan().StartsWith("\uFEFF"u8);

    /// <summary>The file itself when the path is a link, as in a managed set of settings files.</summary>
    private static string Target(string path)
        => new FileInfo(path).LinkTarget is null ? path : File.ResolveLinkTarget(path, returnFinalTarget: true)!.FullName;

    private static void Replace(string path, ConfigFile? expected, string text)
    {
        if (Read(path) is var now && (now is null != expected is null || now is not null && !now.Bytes.AsSpan().SequenceEqual(expected!.Bytes)))
            throw new IOException($"{path} was changed by another program just now. Try again.");
        var bytes = StrictUtf8.GetBytes(text);
        Write(Target(path), expected is not null && HasMark(expected.Bytes) ? [.. "\uFEFF"u8, .. bytes] : bytes, like: Target(path));
    }

    /// <summary>Writes the whole file or nothing, with the permissions of <paramref name="like"/>. These files can hold other servers' keys.</summary>
    private static void Write(string path, byte[] bytes, string like)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var partial = $"{path}{PartialSuffix}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        else if (File.Exists(like) && File.GetAttributes(like).HasFlag(FileAttributes.Encrypted)) options.Options = FileOptions.Encrypted;
        try
        {
            using (var stream = new FileStream(partial, options))
            {
                if (OperatingSystem.IsWindows() && File.Exists(like)) CopyAccess(like, partial);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (!OperatingSystem.IsWindows() && File.Exists(like)) File.SetUnixFileMode(partial, File.GetUnixFileMode(like));
            // Not File.Replace: killed halfway, Windows leaves the old settings under a name of its own, and possibly none at all.
            AtomicFileIO.Replace(partial, path);
        }
        finally { File.Delete(partial); }
    }

    [SupportedOSPlatform("windows")]
    private static void CopyAccess(string from, string to)
    {
        // What was read from a file counts as unchanged, and setting it on another one would do nothing.
        var access = new FileSecurity();
        access.SetSecurityDescriptorBinaryForm(new FileInfo(from).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
        new FileInfo(to).SetAccessControl(access);
    }

    /// <summary>The lines that differ. An edit is one block, or two when a comma is added above it.</summary>
    internal static string Changes(string before, string after)
    {
        var (old, now) = (before.Split('\n'), after.Split('\n'));
        var (top, bottom) = (0, 0);
        while (top < old.Length && top < now.Length && old[top] == now[top]) top++;
        while (bottom < old.Length - top && bottom < now.Length - top && old[^(bottom + 1)] == now[^(bottom + 1)]) bottom++;
        return string.Join('\n', old[top..^bottom].Select(l => "  - " + l.TrimEnd('\r')).Concat(now[top..^bottom].Select(l => "  + " + l.TrimEnd('\r'))));
    }
}
