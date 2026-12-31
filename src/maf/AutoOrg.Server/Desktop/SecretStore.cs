using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace AutoOrg.Server;

/// <summary>Where this computer keeps secret values. Names are validated by <see cref="SecretVault"/> before they get here.</summary>
internal interface ISecretStore
{
    string Description { get; }
    /// <summary>What the owner should know when values are not in the system's own protected store.</summary>
    string? Warning { get; }
    string? Get(string name);
    void Set(string name, string value);
    void Delete(string name);
}

internal delegate (int ExitCode, string Output, string Error) SecretCommand(string command, IReadOnlyList<string> args, string? input);

internal static class SecretStores
{
    /// <summary>`file` keeps values in a private file. Only honoured with a separate data directory, so it can't redirect a real user's secrets.</summary>
    public const string OverrideVariable = "AORG_SECRET_STORE";
    public const string FileName = "secret-values.json";

    public static ISecretStore ForThisComputer(string ownerDirectory)
    {
        var path = Path.Combine(ownerDirectory, FileName);
        if (Environment.GetEnvironmentVariable(OverrideVariable) == "file" && HasSeparateHome)
            return new FileSecretStore(path);
        // A separate data directory gets its own entries, so two hosts never overwrite each other's.
        var service = HasSeparateHome ? $"aorg-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ownerDirectory)))[..12]}" : "aorg";
        if (OperatingSystem.IsMacOS()) return new KeychainSecretStore(service, Run);
        if (OperatingSystem.IsWindows())
            return new FileSecretStore(path, "Windows data protection (your user account)", null,
                value => Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser)),
                value => Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser)));
        return new KeyringSecretStore(service, new FileSecretStore(path), Run);
    }

    private static bool HasSeparateHome => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DesktopFiles.HomeVariable));

    internal static (int, string, string) Run(string command, IReadOnlyList<string> args, string? input)
    {
        var start = new ProcessStartInfo(command)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not run {command}.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (input is not null) process.StandardInput.Write(input);
        process.StandardInput.Close();
        if (!process.WaitForExit(TimeSpan.FromSeconds(60)))
        {
            process.Kill();
            throw new InvalidOperationException($"{command} did not answer.");
        }
        return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }
}

/// <summary>Values in one file only the current user can read, encrypted when the platform offers a per-user key.</summary>
internal sealed class FileSecretStore(
    string path, string description = "a private file in this app's data folder",
    string? warning = "Secrets are kept in a file that only your user account can read, not in a system keychain.",
    Func<string, string>? protect = null, Func<string, string>? unprotect = null) : ISecretStore
{
    private readonly object _gate = new();

    public string Description => description;
    public string? Warning => warning;

    public string? Get(string name)
    {
        lock (_gate) return Read().TryGetValue(name, out var value) ? unprotect is null ? value : unprotect(value) : null;
    }

    public void Set(string name, string value)
    {
        lock (_gate)
        {
            DesktopFiles.DeletePartialsOf(path);
            var all = Read();
            all[name] = protect is null ? value : protect(value);
            DesktopFiles.WritePrivateJson(path, all);
        }
    }

    public void Delete(string name)
    {
        lock (_gate)
        {
            // First, so that a secret isn't reported as removed while an unfinished save still holds it.
            DesktopFiles.DeletePartialsOf(path);
            var all = Read();
            if (all.Remove(name)) DesktopFiles.WritePrivateJson(path, all);
        }
    }

    internal void DeletePartials() { lock (_gate) DesktopFiles.DeletePartialsOf(path); }

    internal bool IsEmpty { get { lock (_gate) return Read().Count == 0; } }

    private Dictionary<string, string> Read() => DesktopFiles.ReadJson<Dictionary<string, string>>(path) ?? new(StringComparer.Ordinal);
}

/// <summary>
/// The macOS login keychain through `/usr/bin/security`. Commands that carry a value go to its interactive mode on stdin:
/// other users can read a process's arguments. That mode reads lines of at most 4 KB, so long values are split.
/// </summary>
internal sealed class KeychainSecretStore(string service, SecretCommand run) : ISecretStore
{
    private const string Tool = "/usr/bin/security";
    private const int PartLength = 3000;
    private const int NotFound = 44;

    public string Description => "your macOS Keychain";
    public string? Warning => null;

    public string? Get(string name)
    {
        if (ReadPart(name, 0) is not { } first) return null;
        var split = first.IndexOf(':');
        var text = new StringBuilder(first[(split + 1)..]);
        for (var i = 1; i < int.Parse(first[..split]); i++)
            text.Append(ReadPart(name, i) ?? throw new InvalidOperationException($"The keychain entry for '{name}' is incomplete. Store it again."));
        return Encoding.UTF8.GetString(Convert.FromBase64String(text.ToString()));
    }

    public void Set(string name, string value)
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        var parts = encoded.Chunk(PartLength).Select(c => new string(c)).ToList();
        parts[0] = $"{parts.Count}:{parts[0]}";
        // The first part names the count, so it is written last.
        for (var i = parts.Count - 1; i >= 0; i--)
        {
            var (_, _, error) = run(Tool, ["-i"], $"add-generic-password -U -s {service} -a {Account(name, i)} -w {parts[i]}\n");
            if (ReadPart(name, i) != parts[i])
                throw new InvalidOperationException($"The keychain did not store '{name}'. {FirstLine(error.Replace(parts[i], "", StringComparison.Ordinal))}".TrimEnd());
        }
        // A longer value stored earlier must not leave its end behind.
        DeleteFrom(name, parts.Count);
    }

    public void Delete(string name) => DeleteFrom(name, 0);

    private void DeleteFrom(string name, int part)
    {
        for (var i = part; ; i++)
        {
            var (code, _, error) = run(Tool, ["delete-generic-password", "-s", service, "-a", Account(name, i)], null);
            if (code == NotFound) return;
            if (code != 0) throw new InvalidOperationException($"The keychain did not remove '{name}'. {FirstLine(error)}");
        }
    }

    private string? ReadPart(string name, int part)
    {
        var (code, output, error) = run(Tool, ["find-generic-password", "-s", service, "-a", Account(name, part), "-w"], null);
        return code switch
        {
            0 => output.TrimEnd('\n'),
            NotFound => null,
            _ => throw new InvalidOperationException($"The keychain could not be read. {FirstLine(error)}")
        };
    }

    private static string Account(string name, int part) => part == 0 ? name : $"{name}/{part}";
    private static string FirstLine(string text) => text.Trim().Split('\n')[0];
}

/// <summary>The Linux Secret Service through `secret-tool`. Computers without a keyring get a private file instead, and the owner is told.</summary>
internal sealed class KeyringSecretStore(string service, FileSecretStore file, SecretCommand run) : ISecretStore
{
    private const string Tool = "secret-tool";

    public string Description => file.IsEmpty ? "your desktop keyring" : file.Description;
    public string? Warning => file.IsEmpty ? null : $"No desktop keyring was available. {file.Warning}";

    public string? Get(string name)
        => file.Get(name) ?? (TryRun(["lookup", "service", service, "account", name], null) is (0, var output) && output.Length > 0 ? output : null);

    public void Set(string name, string value)
    {
        // Before the keyring changes: failing after that would report a value as not stored that is.
        file.DeletePartials();
        if (TryRun(["store", $"--label=aorg: {name}", "service", service, "account", name], value) is (0, _)
            && TryRun(["lookup", "service", service, "account", name], null) is (0, var stored) && stored == value)
        {
            file.Delete(name);
            return;
        }
        file.Set(name, value);
        Console.Error.WriteLine("[aorg-server] no desktop keyring is available; secrets are kept in a file that only this user can read.");
    }

    public void Delete(string name)
    {
        file.Delete(name);
        TryRun(["clear", "service", service, "account", name], null);
    }

    private (int ExitCode, string Output)? TryRun(IReadOnlyList<string> args, string? input)
    {
        try
        {
            var (code, output, _) = run(Tool, args, input);
            return (code, output);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return null; }
    }
}
