using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace AutoOrg.Runtime;

public enum AutoOrgInstallMethod
{
    StandaloneBinary,
    DotNetGlobalTool,
    Container,
    DotNetHostOrSource,
    ReadOnlyStandalone
}

public sealed record SelfUpdateOptions(
    string ToolName,
    string NuGetPackageId,
    string CurrentVersion,
    string? TargetVersion = null,
    bool? IncludePrerelease = null,
    bool CheckOnly = false,
    string GitHubRepo = AutoOrgSelfUpdater.DefaultRepo,
    string? ProcessPathOverride = null)
{
    public bool EffectiveIncludePrerelease =>
        IncludePrerelease ?? (!string.IsNullOrWhiteSpace(TargetVersion)
            ? TargetVersion.Contains('-')
            : CurrentVersion.Contains('-'));
}

public sealed record GitHubReleaseInfo(
    string TagName,
    string Version,
    bool IsPrerelease,
    string HtmlUrl,
    IReadOnlyDictionary<string, string> AssetUrls);

public sealed record SelfUpdateResult(
    int ExitCode,
    bool UpdateAvailable,
    bool Updated,
    string CurrentVersion,
    string? TargetVersion,
    AutoOrgInstallMethod InstallMethod,
    string Message);

public readonly record struct SemVer(int Major, int Minor, int Patch, string? Prerelease) : IComparable<SemVer>
{
    public static bool TryParse(string? raw, out SemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var plusIdx = s.IndexOf('+');
        if (plusIdx >= 0) s = s[..plusIdx];

        string? pre = null;
        var dashIdx = s.IndexOf('-');
        if (dashIdx >= 0)
        {
            pre = s[(dashIdx + 1)..];
            s = s[..dashIdx];
        }

        var parts = s.Split('.');
        if (parts.Length < 2 || parts.Length > 3) return false;
        if (!int.TryParse(parts[0], out var maj) || !int.TryParse(parts[1], out var min)) return false;
        int pat = 0;
        if (parts.Length == 3 && !int.TryParse(parts[2], out pat)) return false;

        version = new SemVer(maj, min, pat, string.IsNullOrEmpty(pre) ? null : pre);
        return true;
    }

    public int CompareTo(SemVer other)
    {
        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;

        if (Prerelease is null && other.Prerelease is null) return 0;
        if (Prerelease is null) return 1;       // release > prerelease
        if (other.Prerelease is null) return -1;

        var aParts = Prerelease.Split('.');
        var bParts = other.Prerelease.Split('.');
        int len = Math.Min(aParts.Length, bParts.Length);
        for (int i = 0; i < len; i++)
        {
            bool aNum = int.TryParse(aParts[i], out var ai);
            bool bNum = int.TryParse(bParts[i], out var bi);
            if (aNum && bNum) c = ai.CompareTo(bi);
            else if (aNum != bNum) c = aNum ? -1 : 1;
            else c = string.Compare(aParts[i], bParts[i], StringComparison.Ordinal);
            if (c != 0) return c;
        }
        return aParts.Length.CompareTo(bParts.Length);
    }

    public static bool operator >(SemVer a, SemVer b) => a.CompareTo(b) > 0;
    public static bool operator <(SemVer a, SemVer b) => a.CompareTo(b) < 0;
    public static bool operator >=(SemVer a, SemVer b) => a.CompareTo(b) >= 0;
    public static bool operator <=(SemVer a, SemVer b) => a.CompareTo(b) <= 0;
}

public static class AutoOrgSelfUpdater
{
    public const string DefaultRepo = "danielgerlag/auto-org";

    public static void CleanupStaleBackup(string? processPath = null)
    {
        try
        {
            var path = processPath ?? Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(path)) return;
            var oldPath = path + ".old";
            if (File.Exists(oldPath)) File.Delete(oldPath);
        }
        catch { /* best-effort Windows cleanup */ }
    }

    public static string? ResolveCurrentRid()
    {
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null
        };
        if (arch is null) return null;

        if (OperatingSystem.IsLinux()) return $"linux-{arch}";
        if (OperatingSystem.IsMacOS()) return $"osx-{arch}";
        if (OperatingSystem.IsWindows() && arch == "x64") return "win-x64";
        return null;
    }

    public static AutoOrgInstallMethod DetectInstallMethod(string? processPathOverride = null, Func<string, bool>? isDirWritable = null)
    {
        var inContainer = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER");
        if (string.Equals(inContainer, "true", StringComparison.OrdinalIgnoreCase) || inContainer == "1")
            return AutoOrgInstallMethod.Container;

        var procPath = processPathOverride ?? Environment.ProcessPath ?? "";
        if (string.IsNullOrWhiteSpace(procPath))
            return AutoOrgInstallMethod.DotNetHostOrSource;

        var fileName = Path.GetFileName(procPath);
        if (fileName.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return AutoOrgInstallMethod.DotNetHostOrSource;

        var normalized = procPath.Replace('\\', '/');
        if (normalized.Contains("/.dotnet/tools/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/.store/autoorg.", StringComparison.OrdinalIgnoreCase))
            return AutoOrgInstallMethod.DotNetGlobalTool;

        var dir = Path.GetDirectoryName(procPath);
        if (string.IsNullOrWhiteSpace(dir))
            return AutoOrgInstallMethod.ReadOnlyStandalone;

        bool writable = isDirWritable is not null ? isDirWritable(dir) : ProbeDirectoryWritable(dir);
        return writable ? AutoOrgInstallMethod.StandaloneBinary : AutoOrgInstallMethod.ReadOnlyStandalone;
    }

    private static bool ProbeDirectoryWritable(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, $".aorg-write-probe-{Guid.NewGuid():N}");
            using (File.Create(probe)) { }
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool ParseUpgradeArgs(
        string[] args,
        out bool checkOnly,
        out string? targetVersion,
        out bool? includePrerelease,
        out bool showHelp,
        out string? error)
    {
        checkOnly = false;
        targetVersion = null;
        includePrerelease = null;
        showHelp = false;
        error = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-h":
                case "--help":
                    showHelp = true;
                    return true;
                case "--check":
                    checkOnly = true;
                    break;
                case "--prerelease":
                    includePrerelease = true;
                    break;
                case "--stable":
                    includePrerelease = false;
                    break;
                case "--version":
                    if (i + 1 >= args.Length)
                    {
                        error = "Missing value for '--version'.";
                        return false;
                    }
                    targetVersion = args[++i];
                    break;
                default:
                    error = $"Unknown option '{args[i]}'. Run with `--help` for usage.";
                    return false;
            }
        }
        return true;
    }

    public static async Task<SelfUpdateResult> RunAsync(
        SelfUpdateOptions opts,
        TextWriter stdout,
        TextWriter stderr,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        CleanupStaleBackup(opts.ProcessPathOverride);

        var method = DetectInstallMethod(opts.ProcessPathOverride);
        using var ownedHttp = httpClient is null ? CreateHttpClient(opts.ToolName, opts.CurrentVersion) : null;
        var http = httpClient ?? ownedHttp!;

        GitHubReleaseInfo? release;
        try
        {
            release = await FetchTargetReleaseAsync(http, opts, ct);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"error: Failed to check GitHub Releases for {opts.GitHubRepo}: {ex.Message}");
            return new SelfUpdateResult(1, false, false, opts.CurrentVersion, null, method, ex.Message);
        }

        if (release is null)
        {
            var msg = opts.TargetVersion is not null
                ? $"Release '{opts.TargetVersion}' was not found on GitHub ({opts.GitHubRepo})."
                : $"No matching {(opts.EffectiveIncludePrerelease ? "release" : "stable release")} found on GitHub ({opts.GitHubRepo}). Try `--prerelease`.";
            stderr.WriteLine($"error: {msg}");
            return new SelfUpdateResult(1, false, false, opts.CurrentVersion, null, method, msg);
        }

        bool isNewer = IsNewerVersion(opts.CurrentVersion, release.Version);
        bool isSame = string.Equals(NormalizeVersion(opts.CurrentVersion), NormalizeVersion(release.Version), StringComparison.OrdinalIgnoreCase);

        if (opts.CheckOnly)
        {
            if (isNewer)
            {
                stdout.WriteLine($"Update available for {opts.ToolName}: {opts.CurrentVersion} -> {release.Version} ({release.HtmlUrl})");
                stdout.WriteLine($"Run `{opts.ToolName} upgrade` to install.");
                return new SelfUpdateResult(0, true, false, opts.CurrentVersion, release.Version, method, "Update available");
            }
            stdout.WriteLine($"{opts.ToolName} {opts.CurrentVersion} is up to date (latest: {release.Version}).");
            return new SelfUpdateResult(0, false, false, opts.CurrentVersion, release.Version, method, "Up to date");
        }

        if (isSame && opts.TargetVersion is null)
        {
            stdout.WriteLine($"{opts.ToolName} {opts.CurrentVersion} is already up to date.");
            return new SelfUpdateResult(0, false, false, opts.CurrentVersion, release.Version, method, "Already up to date");
        }

        if (!isNewer && opts.TargetVersion is null)
        {
            stdout.WriteLine($"{opts.ToolName} {opts.CurrentVersion} is ahead of latest release ({release.Version}). Pass `--version {release.TagName}` to install it explicitly.");
            return new SelfUpdateResult(0, false, false, opts.CurrentVersion, release.Version, method, "Current version is newer");
        }

        switch (method)
        {
            case AutoOrgInstallMethod.Container:
                stdout.WriteLine($"Latest version is {release.Version} (current: {opts.CurrentVersion}).");
                stdout.WriteLine("Running inside a container — rebuild or pull the updated container image instead of upgrading in place.");
                return new SelfUpdateResult(0, isNewer, false, opts.CurrentVersion, release.Version, method, "Container install");

            case AutoOrgInstallMethod.DotNetHostOrSource:
                stdout.WriteLine($"Latest version is {release.Version} (current: {opts.CurrentVersion}).");
                stdout.WriteLine($"Running via `dotnet` host/source checkout — run `git pull` or install the global tool (`dotnet tool update -g {opts.NuGetPackageId}{(opts.EffectiveIncludePrerelease ? " --prerelease" : "")}`).");
                return new SelfUpdateResult(0, isNewer, false, opts.CurrentVersion, release.Version, method, "Source/dotnet host");

            case AutoOrgInstallMethod.ReadOnlyStandalone:
                var exeDir = Path.GetDirectoryName(opts.ProcessPathOverride ?? Environment.ProcessPath ?? "") ?? "";
                stderr.WriteLine($"error: Cannot overwrite binary in read-only directory '{exeDir}'.");
                stderr.WriteLine($"Download {release.TagName} from {release.HtmlUrl} or re-run with write permissions.");
                return new SelfUpdateResult(1, isNewer, false, opts.CurrentVersion, release.Version, method, "Read-only directory");

            case AutoOrgInstallMethod.DotNetGlobalTool:
                return await UpgradeDotNetGlobalToolAsync(opts, release, stdout, stderr, ct);

            case AutoOrgInstallMethod.StandaloneBinary:
                return await UpgradeStandaloneBinaryAsync(http, opts, release, stdout, stderr, ct);

            default:
                return new SelfUpdateResult(1, false, false, opts.CurrentVersion, release.Version, method, "Unsupported install method");
        }
    }

    public static async Task<GitHubReleaseInfo?> FetchTargetReleaseAsync(
        HttpClient http,
        SelfUpdateOptions opts,
        CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(opts.TargetVersion))
        {
            var tag = opts.TargetVersion.StartsWith('v') || opts.TargetVersion.StartsWith('V')
                ? opts.TargetVersion
                : $"v{opts.TargetVersion}";
            var url = $"https://api.github.com/repos/{opts.GitHubRepo}/releases/tags/{Uri.EscapeDataString(tag)}";
            using var resp = await http.GetAsync(url, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return ParseReleaseElement(doc.RootElement);
        }

        if (!opts.EffectiveIncludePrerelease)
        {
            var url = $"https://api.github.com/repos/{opts.GitHubRepo}/releases/latest";
            using var resp = await http.GetAsync(url, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return ParseReleaseElement(doc.RootElement);
        }

        var listUrl = $"https://api.github.com/repos/{opts.GitHubRepo}/releases?per_page=20";
        using var listResp = await http.GetAsync(listUrl, ct);
        listResp.EnsureSuccessStatusCode();
        using var listDoc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync(ct));

        GitHubReleaseInfo? best = null;
        SemVer bestVer = default;
        foreach (var el in listDoc.RootElement.EnumerateArray())
        {
            if (el.TryGetProperty("draft", out var d) && d.GetBoolean()) continue;
            var rel = ParseReleaseElement(el);
            if (!SemVer.TryParse(rel.Version, out var v)) continue;
            if (best is null || v > bestVer)
            {
                best = rel;
                bestVer = v;
            }
        }
        return best;
    }

    private static GitHubReleaseInfo ParseReleaseElement(JsonElement el)
    {
        var tag = el.GetProperty("tag_name").GetString() ?? "";
        var ver = NormalizeVersion(tag);
        var pre = el.TryGetProperty("prerelease", out var p) && p.GetBoolean();
        var html = el.TryGetProperty("html_url", out var h) ? (h.GetString() ?? "") : "";
        var assets = new Dictionary<string, string>(StringComparer.Ordinal);
        if (el.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in arr.EnumerateArray())
            {
                var name = a.TryGetProperty("name", out var n) ? n.GetString() : null;
                var dl = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(dl))
                    assets[name] = dl;
            }
        }
        return new GitHubReleaseInfo(tag, ver, pre, html, assets);
    }

    public static bool VerifySha256FromSumsFile(string sumsContent, string assetName, byte[] archiveBytes, out string? error)
    {
        error = null;
        string? expected = null;
        foreach (var rawLine in sumsContent.Split('\n'))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            // Format: "<hex>  <filename>" or "<hex> *<filename>"
            var parts = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2) continue;
            var file = parts[1].TrimStart('*').Trim();
            if (string.Equals(file, assetName, StringComparison.Ordinal))
            {
                expected = parts[0].Trim().ToLowerInvariant();
                break;
            }
        }

        if (expected is null)
        {
            error = $"SHA256SUMS.txt does not contain a checksum entry for '{assetName}'.";
            return false;
        }

        var actual = Convert.ToHexString(SHA256.HashData(archiveBytes)).ToLowerInvariant();
        if (!CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(actual),
                System.Text.Encoding.ASCII.GetBytes(expected)))
        {
            error = $"SHA-256 checksum mismatch for '{assetName}' (expected {expected}, got {actual}).";
            return false;
        }
        return true;
    }

    private static async Task<SelfUpdateResult> UpgradeStandaloneBinaryAsync(
        HttpClient http,
        SelfUpdateOptions opts,
        GitHubReleaseInfo release,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        var rid = ResolveCurrentRid();
        if (rid is null)
        {
            var msg = $"Unsupported platform/architecture ({RuntimeInformation.OSDescription} / {RuntimeInformation.ProcessArchitecture}).";
            stderr.WriteLine($"error: {msg}");
            return new SelfUpdateResult(1, true, false, opts.CurrentVersion, release.Version, AutoOrgInstallMethod.StandaloneBinary, msg);
        }

        bool isWin = rid.StartsWith("win-", StringComparison.Ordinal);
        string ext = isWin ? ".zip" : ".tar.gz";
        string binName = isWin ? $"{opts.ToolName}.exe" : opts.ToolName;
        string assetName = $"{opts.ToolName}-{rid}{ext}";

        if (!release.AssetUrls.TryGetValue(assetName, out var assetUrl))
        {
            var msg = $"Release {release.TagName} does not contain asset '{assetName}'.";
            stderr.WriteLine($"error: {msg}");
            return new SelfUpdateResult(1, true, false, opts.CurrentVersion, release.Version, AutoOrgInstallMethod.StandaloneBinary, msg);
        }

        if (!release.AssetUrls.TryGetValue("SHA256SUMS.txt", out var sumsUrl))
        {
            var msg = $"Release {release.TagName} is missing SHA256SUMS.txt; refusing unverified binary upgrade.";
            stderr.WriteLine($"error: {msg}");
            return new SelfUpdateResult(1, true, false, opts.CurrentVersion, release.Version, AutoOrgInstallMethod.StandaloneBinary, msg);
        }

        var currentExe = opts.ProcessPathOverride ?? Environment.ProcessPath
            ?? throw new InvalidOperationException("Cannot determine current executable path.");
        var targetDir = Path.GetDirectoryName(currentExe)
            ?? throw new InvalidOperationException("Cannot determine executable directory.");

        var stageDir = Path.Combine(targetDir, $".{opts.ToolName}-upgrade-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);

        try
        {
            stdout.WriteLine($"Downloading {assetName} ({release.TagName})...");
            var archiveBytes = await http.GetByteArrayAsync(assetUrl, ct);
            var sumsContent = await http.GetStringAsync(sumsUrl, ct);

            if (!VerifySha256FromSumsFile(sumsContent, assetName, archiveBytes, out var checksumErr))
            {
                stderr.WriteLine($"error: {checksumErr}");
                return new SelfUpdateResult(1, true, false, opts.CurrentVersion, release.Version, AutoOrgInstallMethod.StandaloneBinary, checksumErr!);
            }
            stdout.WriteLine("SHA-256 verified against SHA256SUMS.txt.");

            var stagedBin = Path.Combine(stageDir, binName);
            ExtractSingleBinary(archiveBytes, isWin, binName, stagedBin);

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(stagedBin,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            if (!await SmokeTestStagedBinaryAsync(stagedBin, ct))
            {
                var msg = $"Downloaded binary failed `--version` smoke test; keeping {opts.CurrentVersion}.";
                stderr.WriteLine($"error: {msg}");
                return new SelfUpdateResult(1, true, false, opts.CurrentVersion, release.Version, AutoOrgInstallMethod.StandaloneBinary, msg);
            }

            SwapBinaryAtomically(stagedBin, currentExe, isWin);
            stdout.WriteLine($"Upgraded {opts.ToolName}: {opts.CurrentVersion} -> {release.Version}");
            return new SelfUpdateResult(0, true, true, opts.CurrentVersion, release.Version, AutoOrgInstallMethod.StandaloneBinary, "Upgraded");
        }
        finally
        {
            try { Directory.Delete(stageDir, recursive: true); } catch { }
        }
    }

    public static void ExtractSingleBinary(byte[] archiveBytes, bool isZip, string expectedFileName, string destinationPath)
    {
        using var ms = new MemoryStream(archiveBytes, writable: false);
        if (isZip)
        {
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            var entry = zip.Entries.FirstOrDefault(e =>
                string.Equals(Path.GetFileName(e.FullName), expectedFileName, StringComparison.OrdinalIgnoreCase)
                && !e.FullName.Contains("..", StringComparison.Ordinal));
            if (entry is null)
                throw new InvalidDataException($"Archive does not contain '{expectedFileName}'.");
            using var src = entry.Open();
            using var dst = File.Create(destinationPath);
            src.CopyTo(dst);
            return;
        }

        using var gz = new GZipStream(ms, CompressionMode.Decompress);
        using var tar = new TarReader(gz);
        while (tar.GetNextEntry() is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                continue;
            var name = Path.GetFileName(entry.Name.TrimStart('.', '/'));
            if (!string.Equals(name, expectedFileName, StringComparison.Ordinal))
                continue;
            if (entry.Name.Contains("..", StringComparison.Ordinal))
                throw new InvalidDataException($"Refusing unsafe tar entry path '{entry.Name}'.");
            if (entry.DataStream is null)
                throw new InvalidDataException($"Tar entry '{entry.Name}' has no content.");
            using var dst = File.Create(destinationPath);
            entry.DataStream.CopyTo(dst);
            return;
        }
        throw new InvalidDataException($"Archive does not contain '{expectedFileName}'.");
    }

    private static async Task<bool> SmokeTestStagedBinaryAsync(string binaryPath, CancellationToken ct)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo(binaryPath, "--version")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            if (!proc.Start()) return false;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            var outText = await proc.StandardOutput.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);
            return proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(outText);
        }
        catch
        {
            return false;
        }
    }

    public static void SwapBinaryAtomically(string stagedPath, string targetPath, bool isWindows)
    {
        if (!isWindows)
        {
            File.Move(stagedPath, targetPath, overwrite: true);
            return;
        }

        var backupPath = targetPath + ".old";
        if (File.Exists(backupPath)) File.Delete(backupPath);
        File.Move(targetPath, backupPath);
        try
        {
            File.Move(stagedPath, targetPath);
        }
        catch
        {
            try { File.Move(backupPath, targetPath); } catch { }
            throw;
        }
    }

    private static async Task<SelfUpdateResult> UpgradeDotNetGlobalToolAsync(
        SelfUpdateOptions opts,
        GitHubReleaseInfo release,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        var args = new List<string> { "tool", "update", "-g", opts.NuGetPackageId };
        if (!string.IsNullOrWhiteSpace(opts.TargetVersion))
        {
            args.Add("--version");
            args.Add(NormalizeVersion(opts.TargetVersion));
        }
        else if (opts.EffectiveIncludePrerelease)
        {
            args.Add("--prerelease");
        }

        stdout.WriteLine($"Detected .NET global tool installation; running `dotnet {string.Join(' ', args)}`...");
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        foreach (var a in args) proc.StartInfo.ArgumentList.Add(a);

        proc.Start();
        var stdOutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stdErrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);

        var outStr = (await stdOutTask).Trim();
        var errStr = (await stdErrTask).Trim();
        if (!string.IsNullOrEmpty(outStr)) stdout.WriteLine(outStr);
        if (!string.IsNullOrEmpty(errStr)) stderr.WriteLine(errStr);

        return new SelfUpdateResult(
            proc.ExitCode,
            true,
            proc.ExitCode == 0,
            opts.CurrentVersion,
            release.Version,
            AutoOrgInstallMethod.DotNetGlobalTool,
            proc.ExitCode == 0 ? "Upgraded via dotnet tool update" : "dotnet tool update failed");
    }

    /// <summary>
    /// Fast, cached (24h TTL) passive update notice for interactive CLI sessions only.
    /// Never blocks normal command execution or throws.
    /// </summary>
    public static string? CheckCachedUpdateNotice(
        string toolName,
        string currentVersion,
        string gitHubRepo = DefaultRepo,
        string? cachePathOverride = null)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"))
            || Environment.GetEnvironmentVariable("AORG_NO_UPDATE_CHECK") is "1" or "true")
            return null;

        var cachePath = cachePathOverride
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aorg", "update-check.json");

        try
        {
            if (File.Exists(cachePath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(cachePath));
                var root = doc.RootElement;
                var checkedAt = root.TryGetProperty("checked_at", out var ts) ? ts.GetDateTimeOffset() : DateTimeOffset.MinValue;
                var latest = root.TryGetProperty("latest_version", out var lv) ? lv.GetString() : null;
                if (DateTimeOffset.UtcNow - checkedAt < TimeSpan.FromHours(24))
                {
                    if (!string.IsNullOrWhiteSpace(latest) && IsNewerVersion(currentVersion, latest))
                        return $"Update available: {currentVersion} -> {latest} (run `{toolName} upgrade`)";
                    return null;
                }
            }
        }
        catch { /* ignore corrupt cache */ }

        // Refresh cache with a short bounded timeout (best-effort, silent on failure)
        try
        {
            using var http = CreateHttpClient(toolName, currentVersion, TimeSpan.FromSeconds(1.5));
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
            var rel = FetchTargetReleaseAsync(http, new SelfUpdateOptions(toolName, "", currentVersion, GitHubRepo: gitHubRepo), cts.Token)
                .GetAwaiter().GetResult();
            if (rel is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
                File.WriteAllText(cachePath, JsonSerializer.Serialize(new
                {
                    checked_at = DateTimeOffset.UtcNow,
                    latest_version = rel.Version,
                    tag = rel.TagName
                }));
                if (IsNewerVersion(currentVersion, rel.Version))
                    return $"Update available: {currentVersion} -> {rel.Version} (run `{toolName} upgrade`)";
            }
        }
        catch { /* never fail CLI on offline/rate-limited check */ }

        return null;
    }

    public static bool IsNewerVersion(string current, string candidate)
        => SemVer.TryParse(current, out var cur) && SemVer.TryParse(candidate, out var cand) && cand > cur;

    public static string NormalizeVersion(string raw)
    {
        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var plus = s.IndexOf('+');
        return plus > 0 ? s[..plus] : s;
    }

    private static HttpClient CreateHttpClient(string toolName, string currentVersion, TimeSpan? timeout = null)
    {
        var http = new HttpClient { Timeout = timeout ?? TimeSpan.FromMinutes(2) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(toolName, NormalizeVersion(currentVersion)));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        var ghToken = Environment.GetEnvironmentVariable("GITHUB_TOKEN") ?? Environment.GetEnvironmentVariable("GH_TOKEN");
        if (!string.IsNullOrWhiteSpace(ghToken))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ghToken);
        return http;
    }
}
