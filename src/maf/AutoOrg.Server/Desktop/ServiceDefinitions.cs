using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace AutoOrg.Server;

internal sealed record CommandResult(int ExitCode, string Output);

internal delegate Task<CommandResult> CommandRunner(string command, IReadOnlyList<string> arguments);

/// <summary>What the background service runs. Kept next to the data, so any version of aorg can tell whether to replace it.</summary>
internal sealed record ServiceSpec(string Name, string Version, string Command, IReadOnlyList<string> Prefix, string DataDirectory, IReadOnlyDictionary<string, string> Environment)
{
    /// <summary>`--detached` only means its own session and log file. The process stays in the foreground for its supervisor.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> HostArguments => [.. Prefix, "--profile", "desktop", DesktopHost.DetachedFlag];

    public static string PathIn(string home) => Path.Combine(home, "service.json");
    public static ServiceSpec? Read(string home) => DesktopFiles.ReadJson<ServiceSpec>(PathIn(home));

    /// <summary>Another data directory is another service.</summary>
    public static string NameFor(string home, bool isDefaultHome)
        => isDefaultHome ? "aorg" : $"aorg-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(home)))[..8]}";
}

/// <summary>The part of the operating system that starts the host at login and again after a crash.</summary>
internal abstract class ServiceSupervisor(CommandRunner run)
{
    /// <summary>What a person can look up: a file, or a registry value.</summary>
    public abstract string DefinitionOf(string name);
    /// <summary>Writes the definition and starts the service. Replaces an earlier one.</summary>
    public abstract Task InstallAsync(ServiceSpec spec);
    /// <summary>Starts a service that is already defined.</summary>
    public abstract Task StartAsync(ServiceSpec spec);
    public abstract Task RemoveAsync(string name);
    public abstract Task<bool> IsLoadedAsync(string name);

    protected Task<CommandResult> TryAsync(string command, params string[] arguments) => run(command, arguments);

    protected async Task RunAsync(string command, params string[] arguments)
    {
        var result = await run(command, arguments);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"`{command} {arguments[0]}` failed (exit code {result.ExitCode}). {result.Output.Trim()}".TrimEnd());
    }

    protected static void DeleteDefinition(string path)
    {
        if (File.Exists(path)) File.Delete(path);
        DesktopFiles.DeletePartialsOf(path);
    }

    /// <summary>The caller has the turn (<see cref="DesktopHost.TakeTurnAsync"/>), so nobody else is writing it.</summary>
    protected static void WriteDefinition(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        DesktopFiles.DeletePartialsOf(path);
        DesktopFiles.WritePrivate(path, content);
    }

    protected static string OneLine(string value)
        => value.AsSpan().ContainsAny('\r', '\n', '\0') ? throw new InvalidOperationException("A path with a line break can't be used for the service.") : value;

    public static ServiceSupervisor Create(UserFolders folders, CommandRunner run, Action<ServiceSpec> startSupervised) => folders.Os switch
    {
        DesktopOs.MacOS => new LaunchdSupervisor(folders, run, OperatingSystem.IsWindows() ? 0 : GetUid()),
        DesktopOs.Linux => new SystemdSupervisor(folders, run),
        _ => new WindowsRunKeySupervisor(run, startSupervised)
    };

    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint GetUid();
}

internal sealed class LaunchdSupervisor(UserFolders folders, CommandRunner run, uint uid) : ServiceSupervisor(run)
{
    private static string Label(string name) => $"io.github.danielgerlag.{name}";
    private string Domain => $"gui/{uid}";
    private string Target(string name) => $"{Domain}/{Label(name)}";

    public override string DefinitionOf(string name) => Path.Combine(folders.Home, "Library", "LaunchAgents", $"{Label(name)}.plist");

    public static string Plist(ServiceSpec spec)
    {
        // Output from before the host opens its own log, such as a missing .NET runtime.
        var log = Path.Combine(spec.DataDirectory, "service.log");
        static XElement Text(string value) => new("string", OneLine(value));
        var dict = new XElement("dict",
            new XElement("key", "Label"), Text(Label(spec.Name)),
            new XElement("key", "ProgramArguments"), new XElement("array", new[] { spec.Command }.Concat(spec.HostArguments).Select(Text)),
            new XElement("key", "EnvironmentVariables"), new XElement("dict", spec.Environment.SelectMany(e => new[] { new XElement("key", e.Key), Text(e.Value) })),
            new XElement("key", "WorkingDirectory"), Text(spec.DataDirectory),
            new XElement("key", "RunAtLoad"), new XElement("true"),
            new XElement("key", "KeepAlive"), new XElement("dict", new XElement("key", "SuccessfulExit"), new XElement("false")),
            // Unset, launchd limits CPU and disk use as if nobody were waiting for the answer.
            new XElement("key", "ProcessType"), Text("Interactive"),
            new XElement("key", "StandardOutPath"), Text(log),
            new XElement("key", "StandardErrorPath"), Text(log));
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            {new XElement("plist", new XAttribute("version", "1.0"), dict)}

            """;
    }

    public override async Task InstallAsync(ServiceSpec spec)
    {
        var path = DefinitionOf(spec.Name);
        WriteDefinition(path, Plist(spec));
        await TryAsync("launchctl", "bootout", Target(spec.Name));
        await TryAsync("launchctl", "enable", Target(spec.Name));
        // bootout returns before launchd has finished removing the old job.
        for (var attempt = 1; ; attempt++)
        {
            if (attempt == 10) { await RunAsync("launchctl", "bootstrap", Domain, path); return; }
            if ((await TryAsync("launchctl", "bootstrap", Domain, path)).ExitCode == 0) return;
            await Task.Delay(300);
        }
    }

    public override async Task StartAsync(ServiceSpec spec)
    {
        if ((await TryAsync("launchctl", "kickstart", Target(spec.Name))).ExitCode != 0)
            await RunAsync("launchctl", "bootstrap", Domain, DefinitionOf(spec.Name));
    }

    public override async Task RemoveAsync(string name)
    {
        await TryAsync("launchctl", "bootout", Target(name));
        DeleteDefinition(DefinitionOf(name));
    }

    public override async Task<bool> IsLoadedAsync(string name) => (await TryAsync("launchctl", "print", Target(name))).ExitCode == 0;
}

internal sealed class SystemdSupervisor(UserFolders folders, CommandRunner run) : ServiceSupervisor(run)
{
    private static string Unit(string name) => $"{name}.service";

    public override string DefinitionOf(string name) => Path.Combine(folders.XdgConfig, "systemd", "user", Unit(name));

    public static string UnitFile(ServiceSpec spec)
    {
        static string Quote(string value) => $"\"{OneLine(value).Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("%", "%%")}\"";
        // `$` starts a variable in arguments, but not in the program's path or in Environment=.
        var arguments = string.Concat(spec.HostArguments.Select(a => " " + Quote(a).Replace("$", "$$")));
        return $"""
            [Unit]
            Description=aorg organizations

            [Service]
            ExecStart={Quote(spec.Command)}{arguments}
            {string.Concat(spec.Environment.Select(e => $"Environment={Quote($"{e.Key}={e.Value}")}\n")).TrimEnd('\n')}
            Restart=on-failure
            RestartSec=5

            [Install]
            WantedBy=default.target

            """.ReplaceLineEndings("\n");
    }

    public override async Task InstallAsync(ServiceSpec spec)
    {
        var path = DefinitionOf(spec.Name);
        WriteDefinition(path, UnitFile(spec));
        await RunAsync("systemctl", "--user", "daemon-reload");
        await RunAsync("systemctl", "--user", "enable", Unit(spec.Name));
        await RunAsync("systemctl", "--user", "restart", Unit(spec.Name));
    }

    public override Task StartAsync(ServiceSpec spec) => RunAsync("systemctl", "--user", "start", Unit(spec.Name));

    public override async Task RemoveAsync(string name)
    {
        await TryAsync("systemctl", "--user", "disable", "--now", Unit(name));
        DeleteDefinition(DefinitionOf(name));
        await TryAsync("systemctl", "--user", "daemon-reload");
    }

    public override async Task<bool> IsLoadedAsync(string name) => (await TryAsync("systemctl", "--user", "is-enabled", "--quiet", Unit(name))).ExitCode == 0;
}

/// <summary>
/// Windows starts the entry at login but doesn't watch it, so the entry runs `service run`, which restarts the host itself.
/// A scheduled task was the alternative. It also starts at login, but it is unclear that Task Scheduler treats a program's
/// failing exit code as a failure to restart, and creating a logon task can need an administrator.
/// </summary>
internal sealed class WindowsRunKeySupervisor(CommandRunner run, Action<ServiceSpec> startSupervised) : ServiceSupervisor(run)
{
    private const string Key = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
    private const int MaxCommandLine = 260;

    public override string DefinitionOf(string name) => $@"{Key}\{name}";

    public static IReadOnlyList<string> RunArguments(ServiceSpec spec) => [.. spec.Prefix, "service", "run", spec.DataDirectory];

    public static string CommandLine(ServiceSpec spec)
    {
        var line = string.Join(' ', new[] { spec.Command }.Concat(RunArguments(spec)).Select(Quote));
        return line.Length <= MaxCommandLine ? line
            : throw new InvalidOperationException($"Windows allows {MaxCommandLine} characters for a login entry and this one needs {line.Length}. Move aorg-server to a shorter path.");
    }

    // A Windows path can't contain a quote. A backslash before the closing one would escape it.
    private static string Quote(string value)
        => OneLine(value).Contains('"') ? throw new InvalidOperationException("A path with a quotation mark can't be used for the service.")
            : value.Contains(' ') || value.Contains('\t') ? $"\"{value}{new string('\\', value.Length - value.TrimEnd('\\').Length)}\"" : value;

    public override async Task InstallAsync(ServiceSpec spec)
    {
        await RunAsync("reg", "add", Key, "/v", spec.Name, "/t", "REG_SZ", "/d", CommandLine(spec), "/f");
        startSupervised(spec);
    }

    public override Task StartAsync(ServiceSpec spec)
    {
        startSupervised(spec);
        return Task.CompletedTask;
    }

    public override async Task RemoveAsync(string name) => await TryAsync("reg", "delete", Key, "/v", name, "/f");

    public override async Task<bool> IsLoadedAsync(string name) => (await TryAsync("reg", "query", Key, "/v", name)).ExitCode == 0;
}

internal static class Commands
{
    /// <summary>Runs a command and collects what it printed. Arguments are passed as they are, never through a shell.</summary>
    public static async Task<CommandResult> RunAsync(ProcessStartInfo start, TimeSpan timeout)
    {
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        try
        {
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            using var limit = new CancellationTokenSource(timeout);
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var error = process.StandardError.ReadToEndAsync(limit.Token);
            try
            {
                await process.WaitForExitAsync(limit.Token);
                return new CommandResult(process.ExitCode, await output + await error);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return new CommandResult(-1, "It did not finish in time.");
            }
        }
        catch (System.ComponentModel.Win32Exception ex) { return new CommandResult(-1, ex.Message); }
    }
}
