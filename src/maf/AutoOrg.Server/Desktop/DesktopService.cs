using System.Diagnostics;

namespace AutoOrg.Server;

/// <summary>`aorg-server service`: keeps the desktop host running from login, without any AI app open.</summary>
internal static class DesktopService
{
    /// <summary>Tests replace launchctl, systemctl and reg with this program. It receives their name and arguments.</summary>
    private const string CommandVariable = "AORG_SERVICE_COMMAND";
    private const string DeleteWord = "DELETE";

    /// <summary>Everything the host keeps directly in its data directory. Uninstalling deletes these and nothing else.</summary>
    private static readonly string[] OwnedEntries =
    [
        "actors", "agent-token", "endpoint.json", "files", "host.log", "host.log.1", "notifications.json", "notified.json", "orgs", "owner",
        "registry", "service.json", "service.log", "start.lock", "supervisor.lock", "host.lock"
    ];

    public static async Task<int> RunAsync(string home, string[] args)
    {
        switch (args)
        {
            case ["install"]: return await InstallAsync(home);
            case ["status"]: return await StatusAsync(home);
            case ["uninstall"]: return await UninstallAsync(home, deleteData: null);
            case ["uninstall", "--keep-data"]: return await UninstallAsync(home, deleteData: false);
            case ["uninstall", "--delete-data"]: return await UninstallAsync(home, deleteData: true);
            case ["run", var directory]: return await SuperviseAsync(Path.GetFullPath(directory));
            default:
                Console.Error.WriteLine("Usage: aorg-server service install | status | uninstall [--keep-data | --delete-data]");
                return 1;
        }
    }

    private static ServiceSupervisor Supervisor()
        => ServiceSupervisor.Create(UserFolders.Current(), (command, arguments) =>
        {
            var replacement = DesktopFiles.TestVariable(CommandVariable);
            return Commands.RunAsync(replacement is null ? new ProcessStartInfo(command, arguments) : new ProcessStartInfo(replacement, [command, .. arguments]),
                TimeSpan.FromSeconds(30));
        }, spec => DesktopHost.StartDetached(spec.Command, WindowsRunKeySupervisor.RunArguments(spec), spec.DataDirectory));

    private static string NameFor(string home) => ServiceSpec.NameFor(home, !DesktopFiles.IsCustomHome);

    internal static ServiceSpec CurrentSpec(string home)
    {
        var (command, prefix) = DesktopHost.StableSelfCommand();
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        // A supervisor starts programs with almost no environment. Tools that organizations run on this computer need PATH.
        foreach (var name in OperatingSystem.IsWindows() ? [] : new[] { "PATH", "DOTNET_ROOT" })
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value) environment[name] = value;
        if (Environment.GetEnvironmentVariable("AORG_PLUGIN_DIR") is { Length: > 0 } plugins)
            environment["AORG_PLUGIN_DIR"] = Path.GetFullPath(plugins);
        if (DesktopFiles.IsCustomHome) environment[DesktopFiles.HomeVariable] = home;
        return new ServiceSpec(NameFor(home), DesktopHost.Version, command, prefix, home, environment);
    }

    private static async Task<int> InstallAsync(string home)
    {
        var supervisor = Supervisor();
        using var turn = await DesktopHost.TakeTurnAsync(home, CancellationToken.None);
        var existing = ServiceSpec.Read(home);
        var running = await DesktopHost.FindAsync(home, CancellationToken.None);
        foreach (var version in new[] { running?.Version, existing is not null && File.Exists(existing.Command) ? existing.Version : null })
            if (DesktopHost.IsOlder(DesktopHost.Version, version))
                throw new InvalidOperationException($"A newer aorg ({version}) is already in use here. Run `service install` with that version.");

        var spec = CurrentSpec(home);
        if (existing is not null && running is not null && existing.Version == spec.Version && existing.Command == spec.Command
            && existing.Prefix.SequenceEqual(spec.Prefix) && await supervisor.IsLoadedAsync(spec.Name))
        {
            Console.WriteLine("The background service is already installed and running.");
            return 0;
        }
        // A host started by an app would make the service's own copy exit at once.
        (await DesktopHost.StopAndOwnAsync(home, CancellationToken.None)).Dispose();
        await supervisor.InstallAsync(spec);
        DesktopFiles.WritePrivateJson(ServiceSpec.PathIn(home), spec);
        var started = await DesktopHost.WaitForHostAsync(home, TimeSpan.FromSeconds(30), CancellationToken.None)
            ?? throw new InvalidOperationException($"The service was installed, but the host did not start. See {DesktopHost.LogPath(home)} and {Path.Combine(home, "service.log")}.");
        Console.WriteLine($"""
            The background service is installed. Your organizations now run from login, even when no AI app is open.
              Address:    {started.Origin}
              Data:       {home}
              Definition: {supervisor.DefinitionOf(spec.Name)}
            """);
        return 0;
    }

    /// <summary>
    /// Starts the installed service, moving it to this version first when it is older or its program is gone. Returns false
    /// when there is no service, or it can't be started, so the caller starts the host itself.
    /// </summary>
    internal static async Task<bool> TryStartAsync(string home)
    {
        if (ServiceSpec.Read(home) is not { } installed) return false;
        try
        {
            var supervisor = Supervisor();
            if (!DesktopHost.IsOlder(installed.Version, DesktopHost.Version) && File.Exists(installed.Command))
            {
                await supervisor.StartAsync(installed);
                return true;
            }
            var current = CurrentSpec(home);
            // An AI app has a shorter PATH than the terminal the service was installed from.
            foreach (var (name, value) in installed.Environment)
                if (name is "PATH" or "AORG_PLUGIN_DIR") ((Dictionary<string, string>)current.Environment)[name] = value;
            await supervisor.InstallAsync(current);
            DesktopFiles.WritePrivateJson(ServiceSpec.PathIn(home), current);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[aorg-server] could not start the background service: {ex.Message}");
            return false;
        }
    }

    private static async Task<int> StatusAsync(string home)
    {
        var supervisor = Supervisor();
        var installed = ServiceSpec.Read(home);
        var loaded = await supervisor.IsLoadedAsync(NameFor(home));
        var running = await DesktopHost.FindAsync(home, CancellationToken.None);
        Console.WriteLine($"""
            Service: {(installed is null ? "not installed" : loaded ? $"installed, starts at login (version {installed.Version})" : "installed, but the operating system doesn't have it. Run `aorg-server service install` again.")}
            Host:    {(running is null ? "not running" : $"running, version {running.Version}, {running.Origin}")}
            Data:    {home}
            """);
        return installed is not null && loaded ? 0 : 1;
    }

    private static async Task<int> UninstallAsync(string home, bool? deleteData)
    {
        var hasData = LooksLikeData(home);
        if (deleteData == true && !hasData && Directory.Exists(home))
            throw new InvalidOperationException($"{home} doesn't look like an aorg data directory, so nothing was changed.");
        if (deleteData is null && hasData)
        {
            Console.Error.WriteLine($"Your organizations, their history and your approval passkey are in {home}.");
            Console.Error.Write($"Type {DeleteWord} to delete them too, or press Enter to keep them: ");
            deleteData = Console.ReadLine() == DeleteWord;
        }

        var supervisor = Supervisor();
        if (Directory.Exists(home))
        {
            using var turn = await DesktopHost.TakeTurnAsync(home, CancellationToken.None);
            var wasInstalled = ServiceSpec.Read(home) is not null;
            InvalidOperationException? stuck = null;
            // Stopped before it is removed: a clean exit is the one thing the supervisor doesn't undo.
            try { (await DesktopHost.StopAndOwnAsync(home, CancellationToken.None)).Dispose(); }
            catch (InvalidOperationException ex) { stuck = ex; }
            await supervisor.RemoveAsync(NameFor(home));
            File.Delete(ServiceSpec.PathIn(home));
            if (stuck is not null) (await DesktopHost.StopAndOwnAsync(home, CancellationToken.None)).Dispose();
            Console.WriteLine(wasInstalled ? "The background service is removed and the host is stopped." : "The background service was not installed. The host is stopped.");
        }
        else
        {
            await supervisor.RemoveAsync(NameFor(home));
            Console.WriteLine("The background service was not installed.");
        }

        // The process that restarts the host ends just after it, and until then has files open.
        for (var waited = Stopwatch.StartNew(); hasData && waited.Elapsed < TimeSpan.FromSeconds(10); await Task.Delay(50))
            if (DesktopHost.TryLock(Path.Combine(home, "supervisor.lock")) is { } ended)
            {
                ended.Dispose();
                break;
            }
        if (deleteData == true && hasData) await DeleteDataAsync(home);
        else if (hasData) Console.WriteLine($"Your data is still in {home}.");
        Console.WriteLine("AI apps you connected still start aorg when they need it. To disconnect them, run `aorg-server connect --undo`.");
        return 0;
    }

    internal static bool LooksLikeData(string home)
        => File.Exists(Path.Combine(home, "agent-token")) && File.Exists(Path.Combine(home, "host.lock")) && Directory.Exists(Path.Combine(home, "registry"));

    /// <summary>Deletes what the host created. Anything else someone keeps in the same directory stays.</summary>
    private static async Task DeleteDataAsync(string home)
    {
        // First, while their names are still known: the values are in the operating system's own store.
        var owner = Path.Combine(home, "owner");
        using (await DesktopHost.StopAndOwnAsync(home, CancellationToken.None))
            new SecretVault(SecretStores.ForThisComputer(owner), new FileHostStore(owner), new SecretRedactor()).RemoveAll();
        foreach (var name in OwnedEntries)
        {
            var path = Path.Combine(home, name);
            // A link is removed itself; what it points to isn't ours.
            if (Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is null) Directory.Delete(path, recursive: true);
            else File.Delete(path);
        }
        DesktopFiles.DeletePartials(home, OwnedEntries.Contains);
        var left = Directory.EnumerateFileSystemEntries(home).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        if (left.Count == 0) Directory.Delete(home);
        Console.WriteLine(left.Count == 0 ? $"Deleted {home}." : $"Deleted your aorg data. {home} also holds files aorg didn't create, which are still there: {string.Join(", ", left)}.");
    }

    /// <summary>Restarts the host after a crash, for systems whose login entry can't. Ends when the host ends cleanly.</summary>
    private static async Task<int> SuperviseAsync(string home)
    {
        DesktopFiles.CreatePrivateDirectory(home);
        using var only = DesktopHost.TryLock(Path.Combine(home, "supervisor.lock"));
        if (only is null) return 0;
        if (ServiceSpec.Read(home)?.Environment.GetValueOrDefault("AORG_PLUGIN_DIR") is { } plugins)
            Environment.SetEnvironmentVariable("AORG_PLUGIN_DIR", plugins);
        DesktopHost.Detach(DesktopHost.LogPath(home));
        var delay = TimeSpan.FromSeconds(1);
        while (true)
        {
            var started = Stopwatch.StartNew();
            using var host = DesktopHost.StartSupervised(home);
            await host.WaitForExitAsync();
            if (host.ExitCode == 0) return 0;
            if (started.Elapsed > TimeSpan.FromMinutes(1)) delay = TimeSpan.FromSeconds(1);
            Console.Error.WriteLine($"[aorg-server] the host stopped unexpectedly (exit code {host.ExitCode}). Starting it again in {delay.TotalSeconds:0} s.");
            await Task.Delay(delay);
            delay = TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 2));
        }
    }
}
