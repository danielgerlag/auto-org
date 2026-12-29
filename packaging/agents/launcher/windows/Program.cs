using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;

namespace AutoOrg.Launcher;

/// <summary>
/// Windows twin of the POSIX <c>aorg-mcp</c> script: starts the pinned aorg-server as a stdio MCP server,
/// downloading it on first use. Nothing here may write to stdout, which belongs to the MCP client.
/// </summary>
internal static class Program
{
    private const string ServerFile = "aorg-server.exe";
    private const string Asset = "aorg-server-win-x64.zip";
    private const int DownloadAttempts = 3;
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private static int Main()
    {
        try
        {
            var pin = ReadPin(Path.Combine(AppContext.BaseDirectory, "server.pin"));
            var server = FindInstalled(pin["version"]) ?? UseCached(pin);
            return Run(server, pin["command"]);
        }
        catch (LauncherException ex)
        {
            Log(ex.Message);
        }
        catch (Exception ex)
        {
            Log($"could not start aorg-server: {ex.Message}");
        }
        return 1;
    }

    private static void Log(string message) => Console.Error.WriteLine($"aorg: {message}");

    private static Dictionary<string, string> ReadPin(string path)
    {
        try
        {
            var pin = File.ReadAllLines(path)
                .Select(line => line.Split(['='], 2))
                .Where(parts => parts.Length == 2)
                .ToDictionary(parts => parts[0], parts => parts[1]);
            if (pin.ContainsKey("version") && pin.ContainsKey("command")) return pin;
        }
        catch (IOException)
        {
        }
        throw new LauncherException($"{path} is missing or damaged; reinstall the package");
    }

    private static string? FindInstalled(string version)
    {
        var profile = Environment.GetEnvironmentVariable("USERPROFILE") ?? "";
        var programData = Environment.GetEnvironmentVariable("ProgramData") ?? "";
        // Desktop apps can hold a PATH from before the install, so also look where installers put the server.
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Concat([
                Path.Combine(LocalAppData(), "Microsoft", "WinGet", "Links"),
                Path.Combine(profile, "scoop", "shims"),
                Path.Combine(programData, "chocolatey", "bin"),
                Path.Combine(profile, ".dotnet", "tools"),
            ]);

        foreach (var folder in folders)
        {
            var directory = folder.Trim().Trim('"');
            if (directory.Length == 0 || directory.IndexOfAny(Path.GetInvalidPathChars()) >= 0) continue;
            var candidate = Path.Combine(directory, ServerFile);
            if (Path.IsPathRooted(candidate) && File.Exists(candidate)
                && SemVer.IsCompatible(InstalledVersion(candidate), version)) return candidate;
        }
        return null;
    }

    private static string InstalledVersion(string server)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(server, "--version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            process.StandardInput.Close();
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            var line = process.StandardOutput.ReadLineAsync();
            if (!line.Wait(TimeSpan.FromSeconds(15)))
            {
                process.Kill();
                return "";
            }
            return (line.Result ?? "").Split(' ').Last();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return "";
        }
    }

    private static string UseCached(Dictionary<string, string> pin)
    {
        var version = pin["version"];
        if (!pin.TryGetValue(Asset, out var digest) || digest.Length == 0)
            throw new LauncherException($"this package was built without a digest for {Asset}, so it cannot download " +
                $"the server. Install aorg-server {version} or newer: {pin["install_url"]}");

        var root = Path.Combine(LocalAppData(), "aorg", "launcher");
        var folder = Path.Combine(root, $"{version}-{digest.Substring(0, 16)}");
        var server = Path.Combine(folder, ServerFile);
        if (File.Exists(server)) return server;

        var downloads = Path.Combine(root, "downloads");
        Directory.CreateDirectory(downloads);
        Directory.CreateDirectory(folder);

        // Windows releases the handle when a launcher dies, so the partial file needs no other guard.
        using var turn = WaitForTurn(Path.Combine(downloads, digest + ".lock"));
        if (File.Exists(server)) return server;

        var partial = Path.Combine(downloads, digest + ".part");
        var overrideUrl = Environment.GetEnvironmentVariable("AORG_DOWNLOAD_BASE_URL");
        var url = $"{(string.IsNullOrEmpty(overrideUrl) ? pin["base_url"] : overrideUrl)}/{Asset}";
        Download(url, partial, digest, pin);
        Unpack(partial, server);
        File.Delete(partial);
        Log($"aorg-server {version} is ready");
        return server;
    }

    private static string LocalAppData() =>
        Environment.GetEnvironmentVariable("LOCALAPPDATA") is { Length: > 0 } path
            ? path
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    private static FileStream WaitForTurn(string path)
    {
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (File.Exists(path))
            {
                Thread.Sleep(500);
            }
        }
    }

    private static void Download(string url, string partial, string digest, Dictionary<string, string> pin)
    {
        var version = pin["version"];
        Log(File.Exists(partial)
            ? $"resuming the download of aorg-server {version}"
            : $"downloading aorg-server {version} from {url} (first start only)");

        for (var attempt = 1; !File.Exists(partial) || Sha256(partial) != digest; attempt++)
        {
            try
            {
                Transfer(url, partial);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or AggregateException
                                           or TimeoutException or OperationCanceledException)
            {
                if (attempt == DownloadAttempts)
                    throw new LauncherException($"could not download aorg-server from {url}: " +
                        $"{ex.GetBaseException().Message}. Restart the client to try again; a partial download is resumed.");
                Thread.Sleep(TimeSpan.FromSeconds(attempt));
                continue;
            }

            var actual = Sha256(partial);
            if (actual == digest) return;
            File.Delete(partial);
            throw new LauncherException($"refusing to run aorg-server: {url} has SHA-256 {actual}, but this package " +
                $"requires {digest}. The download was deleted. It may have been altered; if this happens again, " +
                $"report it at {pin["support_url"]}");
        }
    }

    private static void Transfer(string url, string partial)
    {
        using var file = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        file.Seek(0, SeekOrigin.End);
        using var http = new HttpClient { Timeout = StallTimeout };
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (file.Position > 0) request.Headers.Range = new RangeHeaderValue(file.Position, null);

        using var response = http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            file.SetLength(0);
            throw new IOException("the server could not resume the download");
        }
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.PartialContent) file.SetLength(0);

        var expected = file.Length + response.Content.Headers.ContentLength;
        using var body = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
        var buffer = new byte[128 * 1024];
        while (true)
        {
            var read = body.ReadAsync(buffer, 0, buffer.Length);
            if (!read.Wait(StallTimeout)) throw new TimeoutException("the download stalled");
            if (read.Result == 0) break;
            file.Write(buffer, 0, read.Result);
        }
        if (expected is { } length && file.Length < length) throw new IOException("the connection closed early");
    }

    private static string Sha256(string path)
    {
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(path);
        return string.Concat(sha.ComputeHash(stream).Select(b => b.ToString("x2")));
    }

    private static void Unpack(string archive, string server)
    {
        var staging = $"{server}.{Process.GetCurrentProcess().Id}.tmp";
        try
        {
            using (var zip = ZipFile.OpenRead(archive))
            {
                // Naming the one expected member means no other path in the archive is ever written.
                var entry = zip.GetEntry(ServerFile)
                    ?? throw new LauncherException($"could not unpack {Asset}: it does not contain {ServerFile}");
                entry.ExtractToFile(staging, overwrite: true);
            }
            File.Move(staging, server);
        }
        catch (IOException) when (File.Exists(server))
        {
            // Another launcher published the same verified file first.
        }
        finally
        {
            File.Delete(staging);
        }
    }

    private static int Run(string server, string command)
    {
        // Ctrl+C reaches the whole console group; stay alive to report the server's own exit code.
        Console.CancelKeyPress += (_, e) => e.Cancel = true;
        // No redirection and no CreateNoWindow: that is what makes Windows hand the client's pipes to the server.
        using var process = Process.Start(new ProcessStartInfo(server, command) { UseShellExecute = false })!;
        process.WaitForExit();
        return process.ExitCode;
    }
}

internal sealed class LauncherException(string message) : Exception(message);
