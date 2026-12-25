using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Hosting;

namespace AutoOrg.Server;

/// <summary>Runs, finds and starts the one desktop host a user has.</summary>
internal static class DesktopHost
{
    public const string DetachedFlag = "--detached";
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    public static string LogPath(string home) => Path.Combine(home, "host.log");

    public static async Task<int> RunAsync(string home, bool detached)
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
        var profile = new DesktopProfile(home, DesktopProfile.ChoosePort());
        await using var server = await ApplianceHostBuilder.BuildAsync(profile.ToOptions()).ConfigureAwait(false);
        await server.App.StartAsync().ConfigureAwait(false);
        DesktopFiles.WritePrivateJson(DesktopEndpoint.PathIn(home),
            new DesktopEndpoint(profile.Port, Environment.ProcessId, profile.AgentToken, AutoOrgServerOptions.ServerVersion));
        Console.Error.WriteLine($"[aorg-server] desktop host ready at {profile.Origin} (data: {home})");
        await server.App.WaitForShutdownAsync().ConfigureAwait(false);
        File.Delete(DesktopEndpoint.PathIn(home));
        return 0;
    }

    /// <summary>Exclusive for the life of the returned stream; the operating system releases it if the process dies.</summary>
    internal static FileStream? TryOwn(string home)
    {
        DesktopFiles.CreatePrivateDirectory(home);
        try { return new FileStream(Path.Combine(home, "host.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    public static async Task<DesktopEndpoint?> FindAsync(string home, CancellationToken ct)
    {
        if (DesktopEndpoint.Read(home) is not { } endpoint) return null;
        using var http = CreateClient(endpoint);
        http.Timeout = TimeSpan.FromSeconds(5);
        try
        {
            using var reply = await http.GetAsync("/mission/discovery", ct).ConfigureAwait(false);
            return reply.IsSuccessStatusCode ? endpoint : null;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested)) { return null; }
    }

    public static HttpClient CreateClient(DesktopEndpoint endpoint)
    {
        var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(endpoint.ApiBase)
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);
        return http;
    }

    /// <summary>Returns the running host, starting one in its own session when there is none so it outlives this process.</summary>
    public static async Task<DesktopEndpoint> EnsureAsync(string home, CancellationToken ct)
    {
        if (await FindAsync(home, ct).ConfigureAwait(false) is { } running) return running;
        using var child = Start(home);
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < StartTimeout)
        {
            if (await FindAsync(home, ct).ConfigureAwait(false) is { } started) return started;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        throw new InvalidOperationException($"The aorg host did not start. See {LogPath(home)}.");
    }

    private static Process Start(string home)
    {
        var (command, prefix) = SelfCommand();
        // Own pipes, closed at once: inheriting ours would hold the MCP client's stdio open after we exit.
        var start = new ProcessStartInfo(command)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true, WorkingDirectory = home
        };
        foreach (var arg in prefix.Concat(["--profile", "desktop", DetachedFlag])) start.ArgumentList.Add(arg);
        start.Environment[DesktopFiles.HomeVariable] = home;
        DesktopFiles.CreatePrivateDirectory(home);
        var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the aorg host.");
        process.StandardInput.Close();
        return process;
    }

    /// <summary>How to run this program again: the single-file executable, or `dotnet aorg-server.dll`.</summary>
    internal static (string Command, IReadOnlyList<string> Prefix) SelfCommand()
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown executable path.");
        return Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? (path, [typeof(DesktopHost).Assembly.Location])
            : (path, []);
    }

    private static void Detach(string logPath)
    {
        if (File.Exists(logPath) && new FileInfo(logPath).Length > 10 * 1024 * 1024) File.Move(logPath, logPath + ".1", overwrite: true);
        var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.ReadWrite | FileShare.Delete };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            _ = SetSid();
        }
        var writer = TextWriter.Synchronized(new StreamWriter(new FileStream(logPath, options), new UTF8Encoding(false)) { AutoFlush = true });
        Console.SetOut(writer);
        Console.SetError(writer);
    }

    [DllImport("libc", EntryPoint = "setsid")]
    private static extern int SetSid();
}
