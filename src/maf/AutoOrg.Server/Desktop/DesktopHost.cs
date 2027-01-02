using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using AutoOrg.Runtime;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Hosting;

namespace AutoOrg.Server;

/// <summary>Runs, finds and starts the one desktop host a user has.</summary>
internal static class DesktopHost
{
    public const string DetachedFlag = "--detached";
    public const string LaunchFlag = "--launch-detached";
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(8);

    /// <summary>The version clients compare to decide who runs the host.</summary>
    public static string Version => DesktopFiles.TestVariable("AORG_DESKTOP_VERSION") ?? AutoOrgServerOptions.ServerVersion;

    /// <summary>False when either version can't be read: an unknown version is never a reason to replace something.</summary>
    public static bool IsOlder(string? version, string? than) => SemVer.TryParse(version, out var a) && SemVer.TryParse(than, out var b) && a < b;

    public static string LogPath(string home) => Path.Combine(home, "host.log");

    public static async Task<int> RunAsync(string home, bool detached, string? pluginDirectory = null)
    {
        DesktopFiles.CreatePrivateDirectory(home);
        if (detached) Detach(LogPath(home));
        using var ownership = TryOwn(home);
        if (ownership is null)
        {
            // Two clients can start a host at the same moment. The first one serves both.
            Console.Error.WriteLine("[aorg-server] a desktop host is already running.");
            return 0;
        }
        var (profile, server) = await StartServerAsync(home, pluginDirectory).ConfigureAwait(false);
        await using var running = server;
        DesktopFiles.WritePrivateJson(DesktopEndpoint.PathIn(home),
            new DesktopEndpoint(profile.Port, Environment.ProcessId, profile.AgentToken, Version));
        Console.Error.WriteLine($"[aorg-server] desktop host ready at {profile.Origin} (data: {home})");
        // A tool that never answers must not hold up an upgrade or a logout. Everything unfinished is stored and retried, as after a crash.
        server.App.Lifetime.ApplicationStopping.Register(() => _ = Task.Delay(StopTimeout).ContinueWith(_ =>
        {
            File.Delete(DesktopEndpoint.PathIn(home));
            Environment.Exit(0);
        }, TaskScheduler.Default));
        await server.App.WaitForShutdownAsync().ConfigureAwait(false);
        File.Delete(DesktopEndpoint.PathIn(home));
        return 0;
    }

    private static async Task<(DesktopProfile, BuiltApplianceServer)> StartServerAsync(string home, string? pluginDirectory)
    {
        var (output, error) = (Console.Out, Console.Error);
        for (var attempt = 1; ; attempt++)
        {
            var profile = new DesktopProfile(home, DesktopProfile.ChoosePort(), null, null, pluginDirectory);
            Console.SetOut(SecretRedactor.Wrap(output, profile.Owner.Connections.Redactor.Redact));
            Console.SetError(SecretRedactor.Wrap(error, profile.Owner.Connections.Redactor.Redact));
            var server = await ApplianceHostBuilder.BuildAsync(profile.ToOptions()).ConfigureAwait(false);
            try
            {
                await server.App.StartAsync().ConfigureAwait(false);
                return (profile, server);
            }
            // Another program, or another user's host, can take the port after it was found free.
            catch (Exception ex) when (attempt < 5 && IsPortTaken(ex))
            {
                Console.Error.WriteLine($"[aorg-server] port {profile.Port} was just taken; choosing another.");
                await server.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                await server.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    /// <summary>On Linux two programs can both bind a port; the second one then fails when it starts to listen, with a plain socket error.</summary>
    internal static bool IsPortTaken(Exception? ex)
        => ex is AddressInUseException or SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } || ex is not null && IsPortTaken(ex.InnerException);

    /// <summary>Exclusive for the life of the returned stream; the operating system releases it if the process dies.</summary>
    internal static FileStream? TryOwn(string home)
    {
        DesktopFiles.CreatePrivateDirectory(home);
        var ownership = TryLock(Path.Combine(home, "host.lock"));
        if (ownership is not null)
        {
            // Only what the owner alone writes: other files can be in the middle of a save. See TakeTurnAsync.
            DesktopFiles.TryDeletePartials(home, name => name is "agent-token" or "endpoint.json" or "notified.json");
            DesktopFiles.TryDeletePartials(Path.Combine(home, "owner"), name => name.EndsWith(".json", StringComparison.Ordinal), below: true);
        }
        return ownership;
    }

    internal static FileStream? TryLock(string path)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    /// <summary>
    /// One process at a time starts, replaces or removes the host. Without this, an older client could start its own version
    /// in the moment a newer client has stopped it, and the two would keep replacing each other. The settings that commands
    /// write while a host may be running are also saved only in turn.
    /// </summary>
    internal static async Task<FileStream> TakeTurnAsync(string home, CancellationToken ct)
    {
        DesktopFiles.CreatePrivateDirectory(home);
        var waited = Stopwatch.StartNew();
        while (true)
        {
            if (TryLock(Path.Combine(home, "start.lock")) is { } turn)
            {
                DesktopFiles.TryDeletePartials(home, name => name is "service.json" or "notifications.json");
                return turn;
            }
            if (waited.Elapsed > 3 * StartTimeout) throw new InvalidOperationException("Another aorg process is starting or stopping the host and hasn't finished. Try again.");
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Asks the running host to finish, then takes its place. What it was working on is stored and continues with the next host.</summary>
    internal static async Task<FileStream> StopAndOwnAsync(string home, CancellationToken ct)
    {
        if (await FindAsync(home, ct).ConfigureAwait(false) is { } running)
        {
            using var http = CreateClient(running);
            try { using var _ = await http.PostAsync("/desktop/shutdown", null, ct).ConfigureAwait(false); }
            catch (HttpRequestException) { }
        }
        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < StartTimeout)
        {
            if (TryOwn(home) is { } ownership) return ownership;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        throw new InvalidOperationException("The desktop host is still running. Stop it, then try again.");
    }

    public static async Task<DesktopEndpoint?> FindAsync(string home, CancellationToken ct)
    {
        // Quick to rule out. Whose the port is now is checked when connecting to it.
        if (DesktopEndpoint.Read(home) is not { } endpoint || !IsRunning(endpoint.ProcessId)) return null;
        using var http = CreateClient(endpoint);
        http.Timeout = TimeSpan.FromSeconds(5);
        try
        {
            using var reply = await http.GetAsync("/mission/discovery", ct).ConfigureAwait(false);
            return reply.IsSuccessStatusCode ? endpoint : null;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested)) { return null; }
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }

    public static HttpClient CreateClient(DesktopEndpoint endpoint, Func<HttpMessageHandler, HttpMessageHandler>? through = null)
    {
        var handler = new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false, ConnectCallback = HostIdentity.ConnectAsync };
        var http = new HttpClient(through?.Invoke(handler) ?? handler)
        {
            BaseAddress = new Uri(endpoint.ApiBase)
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);
        return http;
    }

    /// <summary>
    /// Returns the running host. Starts one when there is none, so it outlives this process, and replaces one that is older
    /// than this program. A newer one is used as it is.
    /// </summary>
    public static async Task<DesktopEndpoint> EnsureAsync(string home, CancellationToken ct)
    {
        if (await FindAsync(home, ct).ConfigureAwait(false) is { } running && !IsOlder(running.Version, Version)) return running;
        using var turn = await TakeTurnAsync(home, ct).ConfigureAwait(false);
        if (await FindAsync(home, ct).ConfigureAwait(false) is { } current)
        {
            if (!IsOlder(current.Version, Version)) return current;
            (await StopAndOwnAsync(home, ct).ConfigureAwait(false)).Dispose();
        }
        if (await DesktopService.TryStartAsync(home).ConfigureAwait(false)
            && await WaitForHostAsync(home, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false) is { } supervised) return supervised;

        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < StartTimeout)
        {
            var (command, arguments) = HostCommand();
            var said = File.Exists(LogPath(home)) ? new FileInfo(LogPath(home)).Length : 0;
            StartDetached(command, arguments, home);
            for (var waited = Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromSeconds(10);)
            {
                if (await WaitForHostAsync(home, TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false) is { } started) return started;
                if (ErrorSince(LogPath(home), said) is { } reason) throw new InvalidOperationException($"The aorg host can't start: {reason}");
            }
        }
        throw new InvalidOperationException($"The aorg host did not start. See {LogPath(home)}.");
    }

    /// <summary>What a host that gave up wrote last.</summary>
    private static string? ErrorSince(string log, long position)
    {
        try
        {
            using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // A log that got too long was started over.
            stream.Position = stream.Length < position ? 0 : position;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Split('\n').LastOrDefault(line => line.StartsWith("error: ", StringComparison.Ordinal))?["error: ".Length..].Trim();
        }
        catch (IOException) { return null; }
    }

    internal static async Task<DesktopEndpoint?> WaitForHostAsync(string home, TimeSpan limit, CancellationToken ct)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            if (await FindAsync(home, ct).ConfigureAwait(false) is { } found) return found;
            if (waited.Elapsed > limit) return null;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }

    private static (string Command, IReadOnlyList<string> Arguments) HostCommand()
    {
        var (command, prefix) = SelfCommand();
        return (command, [.. prefix, "--profile", "desktop", DetachedFlag]);
    }

    /// <summary>Starts the host as a child of a process that watches over it.</summary>
    internal static Process StartSupervised(string home) => Run(HostCommand().Command, HostCommand().Arguments, home);

    /// <summary>
    /// Starts a program that outlives this one. AI apps end everything below the MCP process when they close, found by who
    /// started whom, so a process in between starts the program and exits: then it no longer belongs to anyone.
    /// </summary>
    internal static void StartDetached(string command, IReadOnlyList<string> arguments, string home)
    {
        var (self, prefix) = SelfCommand();
        using var between = OperatingSystem.IsWindows()
            ? Run(self, [.. prefix, LaunchFlag, command, .. arguments], home)
            : Run("/bin/sh", ["-c", "\"$@\" </dev/null >/dev/null 2>&1 &", "sh", command, .. arguments], home);
        between.WaitForExit(TimeSpan.FromSeconds(10));
    }

    private static Process Run(string command, IReadOnlyList<string> arguments, string home)
    {
        // Own pipes, closed at once: inheriting ours would hold the MCP client's stdio open after we exit.
        var start = new ProcessStartInfo(command, arguments)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true, WorkingDirectory = home
        };
        // Only when it differs: the variable also switches on the overrides meant for tests.
        if (home != DesktopFiles.ResolveHome()) start.Environment[DesktopFiles.HomeVariable] = home;
        DesktopFiles.CreatePrivateDirectory(home);
        KeepOwnPipes();
        var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {command}.");
        process.StandardInput.Close();
        return process;
    }

    /// <summary>The process in between, on Windows.</summary>
    internal static int Launch(string command, string[] arguments)
    {
        KeepOwnPipes();
        using var program = Process.Start(new ProcessStartInfo(command, arguments)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        });
        return program is null ? 1 : 0;
    }

    /// <summary>How to run this program again: the single-file executable, or `dotnet aorg-server.dll`.</summary>
    internal static (string Command, IReadOnlyList<string> Prefix) SelfCommand()
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown executable path.");
        return Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? (path, [typeof(DesktopHost).Assembly.Location])
            : (path, []);
    }

    /// <summary>
    /// The same, for commands that are stored. A package manager's own link keeps working after an upgrade; the versioned
    /// file it points to doesn't.
    /// </summary>
    internal static (string Command, IReadOnlyList<string> Prefix) StableSelfCommand()
    {
        var (command, prefix) = SelfCommand();
        if (prefix.Count > 0) return (command, prefix);
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, Path.GetFileName(command));
            if (Path.IsPathFullyQualified(directory) && File.Exists(candidate) && File.ResolveLinkTarget(candidate, returnFinalTarget: true)?.FullName == command)
                return (candidate, prefix);
        }
        return (command, prefix);
    }

    internal static void Detach(string logPath)
    {
        if (File.Exists(logPath) && new FileInfo(logPath).Length > 10 * 1024 * 1024) AtomicFileIO.Replace(logPath, logPath + ".1");
        var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.ReadWrite | FileShare.Delete };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            _ = SetSid();
        }
        else _ = FreeConsole();
        var writer = TextWriter.Synchronized(new StreamWriter(new FileStream(logPath, options), new UTF8Encoding(false)) { AutoFlush = true });
        Console.SetOut(writer);
        Console.SetError(writer);
    }

    /// <summary>
    /// Windows hands every inheritable handle to a new process, also when it gets pipes of its own. The host would then keep
    /// open what this program was given, and whoever reads that would wait for as long as the host runs.
    /// </summary>
    private static void KeepOwnPipes()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var standard in new[] { -10, -11, -12 })
            if (GetStdHandle(standard) is var handle && handle != 0 && handle != -1) _ = SetHandleInformation(handle, mask: 1, flags: 0);
    }

    [DllImport("kernel32")]
    private static extern nint GetStdHandle(int standard);

    [DllImport("kernel32")]
    private static extern int SetHandleInformation(nint handle, uint mask, uint flags);

    [DllImport("libc", EntryPoint = "setsid")]
    private static extern int SetSid();

    /// <summary>Closes the console window that Windows opens for a program started at login.</summary>
    [DllImport("kernel32")]
    private static extern int FreeConsole();
}
