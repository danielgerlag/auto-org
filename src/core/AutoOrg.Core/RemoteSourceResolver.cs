using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoOrg.Core;

public sealed record AorgLockEntry(
    string Uri,
    string Kind, // "skill" | "lib"
    string ResolvedUrl,
    string? ResolvedCommit,
    string ContentSha256,
    string CacheFile,
    DateTimeOffset FetchedAt);

public sealed record AorgLockfile(
    string LockVersion,
    Dictionary<string, AorgLockEntry> Entries);

public sealed record RemoteFetchResult(
    string Uri,
    string Kind,
    string? ResolvedCommit,
    string ContentSha256,
    bool FromCache);

/// <summary>
/// Resolves, pins (`aorg.lock`), caches (`.aorg/cache/`), and verifies `github:` and `https:` URIs
/// for both `.aorg` library `import`s and `skill { source: ... }` declarations.
/// Parsing & runtime execution are strictly offline and fail-closed against `aorg.lock` SHA-256 digests.
/// </summary>
public static partial class RemoteSourceResolver
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    [GeneratedRegex("^[0-9a-fA-F]{40}$")]
    private static partial Regex CommitSha40Regex();

    public static bool IsRemoteUri(string pathOrUri)
        => pathOrUri.StartsWith("github:", StringComparison.OrdinalIgnoreCase)
        || pathOrUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || pathOrUri.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    public static string GetLockfilePath(string rootDirectory)
        => Path.Combine(rootDirectory, "aorg.lock");

    public static AorgLockfile LoadLockfile(string rootDirectory)
    {
        var lockPath = GetLockfilePath(rootDirectory);
        if (!File.Exists(lockPath))
            return new AorgLockfile("1.0", new Dictionary<string, AorgLockEntry>(StringComparer.Ordinal));

        var parsed = JsonSerializer.Deserialize<AorgLockfile>(File.ReadAllText(lockPath), JsonOpts);
        return new AorgLockfile(
            parsed?.LockVersion ?? "1.0",
            new Dictionary<string, AorgLockEntry>(parsed?.Entries ?? [], StringComparer.Ordinal));
    }

    public static void SaveLockfile(string rootDirectory, AorgLockfile lockfile)
    {
        var ordered = new AorgLockfile(
            lockfile.LockVersion,
            lockfile.Entries.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal));
        var lockPath = GetLockfilePath(rootDirectory);
        var tmp = lockPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(ordered, JsonOpts), new UTF8Encoding(false));
        File.Move(tmp, lockPath, overwrite: true);
    }

    /// <summary>
    /// Offline fail-closed lookup used by `AorgParser`: verifies entry exists in `aorg.lock`,
    /// cache file exists under `.aorg/cache/`, and its SHA-256 matches the pinned digest exactly.
    /// </summary>
    public static (string Content, string ContentSha256) ResolveLockedOffline(string uri, string rootDirectory, string kind)
    {
        var lockfile = LoadLockfile(rootDirectory);
        if (!lockfile.Entries.TryGetValue(uri, out var entry))
            throw new InvalidOperationException(
                $"Remote {kind} '{uri}' is not locked in '{GetLockfilePath(rootDirectory)}'. " +
                "Run `aorg fetch <spec.aorg>` to resolve and pin its immutable SHA-256 before verifying or building.");

        var cacheFullPath = Path.GetFullPath(Path.Combine(rootDirectory, entry.CacheFile));
        if (!File.Exists(cacheFullPath))
            throw new FileNotFoundException(
                $"Cached content for locked remote {kind} '{uri}' is missing at '{entry.CacheFile}'. Run `aorg fetch <spec.aorg>` to restore it.",
                cacheFullPath);

        var content = File.ReadAllText(cacheFullPath, Encoding.UTF8);
        var actualHash = Sha256Hex(content);
        if (!string.Equals(actualHash, entry.ContentSha256, StringComparison.OrdinalIgnoreCase))
            throw new OrgBundleIntegrityException(
                $"Integrity check FAILED for remote {kind} '{uri}': cached file SHA-256 ({actualHash[..12]}) does not match aorg.lock ({entry.ContentSha256[..12]}).");

        return (content, actualHash);
    }

    /// <summary>
    /// Scans an `.aorg` spec (and transitively any local or remote imported `lib` files),
    /// resolves every remote `github:` / `https:` URI to an immutable digest, caches under `.aorg/cache/`,
    /// and writes `aorg.lock`.
    /// </summary>
    public static async Task<IReadOnlyList<RemoteFetchResult>> FetchAllForSpecAsync(
        string specFilePath,
        bool forceUpdate = false,
        HttpClient? httpClient = null,
        string? githubToken = null,
        CancellationToken ct = default)
    {
        var fullSpecPath = Path.GetFullPath(specFilePath);
        var rootDir = Path.GetDirectoryName(fullSpecPath) ?? Directory.GetCurrentDirectory();
        var lockfile = LoadLockfile(rootDir);
        var results = new List<RemoteFetchResult>();
        var visitedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var ownedHttp = httpClient is null ? CreateDefaultHttpClient(githubToken) : null;
        var client = httpClient ?? ownedHttp!;

        async Task ScanSourceAsync(string source, string currentDir, string identity)
        {
            if (!visitedFiles.Add(identity)) return;
            var (imports, skillSources) = AorgParser.ExtractSourceReferences(source);

            foreach (var skSrc in skillSources)
            {
                if (!IsRemoteUri(skSrc)) continue;
                var res = await FetchSingleUriAsync(skSrc, "skill", rootDir, lockfile, forceUpdate, client, ct).ConfigureAwait(false);
                results.Add(res);
            }

            foreach (var imp in imports)
            {
                if (IsRemoteUri(imp.Path))
                {
                    var res = await FetchSingleUriAsync(imp.Path, "lib", rootDir, lockfile, forceUpdate, client, ct).ConfigureAwait(false);
                    results.Add(res);
                    var libCache = Path.GetFullPath(Path.Combine(rootDir, lockfile.Entries[imp.Path].CacheFile));
                    var libContent = await File.ReadAllTextAsync(libCache, Encoding.UTF8, ct).ConfigureAwait(false);
                    await ScanSourceAsync(libContent, rootDir, imp.Path).ConfigureAwait(false);
                }
                else
                {
                    var localPath = Path.GetFullPath(Path.Combine(currentDir, imp.Path));
                    if (File.Exists(localPath))
                    {
                        var localSrc = await File.ReadAllTextAsync(localPath, ct).ConfigureAwait(false);
                        await ScanSourceAsync(localSrc, Path.GetDirectoryName(localPath) ?? currentDir, localPath).ConfigureAwait(false);
                    }
                }
            }
        }

        var rootSource = await File.ReadAllTextAsync(fullSpecPath, ct).ConfigureAwait(false);
        await ScanSourceAsync(rootSource, rootDir, fullSpecPath).ConfigureAwait(false);

        if (results.Count > 0 || File.Exists(GetLockfilePath(rootDir)))
            SaveLockfile(rootDir, lockfile);

        return results;
    }

    public static async Task<RemoteFetchResult> FetchSingleUriAsync(
        string uri,
        string kind,
        string rootDir,
        AorgLockfile lockfile,
        bool forceUpdate,
        HttpClient client,
        CancellationToken ct = default)
    {
        if (!forceUpdate && lockfile.Entries.TryGetValue(uri, out var existing))
        {
            var existingCache = Path.GetFullPath(Path.Combine(rootDir, existing.CacheFile));
            if (File.Exists(existingCache))
            {
                var cachedContent = await File.ReadAllTextAsync(existingCache, ct).ConfigureAwait(false);
                if (string.Equals(Sha256Hex(cachedContent), existing.ContentSha256, StringComparison.OrdinalIgnoreCase))
                    return new RemoteFetchResult(uri, kind, existing.ResolvedCommit, existing.ContentSha256, FromCache: true);
            }
            var restoredContent = await DownloadStringAsync(client, existing.ResolvedUrl, ct).ConfigureAwait(false);
            if (!string.Equals(Sha256Hex(restoredContent), existing.ContentSha256, StringComparison.OrdinalIgnoreCase))
                throw new OrgBundleIntegrityException(
                    $"Integrity check FAILED for remote {kind} '{uri}': downloaded content does not match aorg.lock. " +
                    "Use `aorg fetch --update` only when intentionally updating the pinned dependency.");
            Directory.CreateDirectory(Path.GetDirectoryName(existingCache)!);
            await File.WriteAllTextAsync(existingCache, restoredContent, new UTF8Encoding(false), ct).ConfigureAwait(false);
            return new RemoteFetchResult(uri, kind, existing.ResolvedCommit, existing.ContentSha256, FromCache: false);
        }

        string resolvedUrl;
        string? resolvedCommit = null;
        string content;

        if (uri.StartsWith("github:", StringComparison.OrdinalIgnoreCase))
        {
            var (owner, repo, subPath, gitRef) = ParseGitHubUri(uri, kind);
            resolvedCommit = CommitSha40Regex().IsMatch(gitRef)
                ? gitRef.ToLowerInvariant()
                : await ResolveGitHubCommitShaAsync(client, owner, repo, gitRef, ct).ConfigureAwait(false);

            resolvedUrl = $"https://raw.githubusercontent.com/{owner}/{repo}/{resolvedCommit}/{subPath}";
            content = await DownloadStringAsync(client, resolvedUrl, ct).ConfigureAwait(false);
        }
        else if (uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            resolvedUrl = uri;
            content = await DownloadStringAsync(client, resolvedUrl, ct).ConfigureAwait(false);
        }
        else
        {
            throw new FormatException($"Unsupported remote URI scheme: '{uri}'. Expected 'github:owner/repo/path@ref' or 'https://...'.");
        }

        var sha = Sha256Hex(content);
        var relCache = Path.Combine(".aorg", "cache", $"{sha}.txt").Replace('\\', '/');
        var fullCache = Path.GetFullPath(Path.Combine(rootDir, relCache));
        Directory.CreateDirectory(Path.GetDirectoryName(fullCache)!);
        await File.WriteAllTextAsync(fullCache, content, new UTF8Encoding(false), ct).ConfigureAwait(false);

        lockfile.Entries[uri] = new AorgLockEntry(
            Uri: uri,
            Kind: kind,
            ResolvedUrl: resolvedUrl,
            ResolvedCommit: resolvedCommit,
            ContentSha256: sha,
            CacheFile: relCache,
            FetchedAt: DateTimeOffset.UtcNow);

        return new RemoteFetchResult(uri, kind, resolvedCommit, sha, FromCache: false);
    }

    /// <summary>
    /// Parses `github:owner/repo/path/to/file@ref` (or `github:owner/repo/skills/my-skill@v1.0.0`,
    /// automatically appending `/SKILL.md` for skills when no `.md` filename is given).
    /// </summary>
    public static (string Owner, string Repo, string FilePath, string Ref) ParseGitHubUri(string uri, string kind)
    {
        var body = uri["github:".Length..].Trim();
        var atIdx = body.LastIndexOf('@');
        if (atIdx <= 0 || atIdx == body.Length - 1)
            throw new FormatException($"GitHub URI '{uri}' must include an explicit '@<ref>' (tag, branch, or 40-char commit SHA), e.g. 'github:owner/repo/skills/foo@v1.0.0'.");

        var pathPart = body[..atIdx].Trim('/');
        var gitRef = body[(atIdx + 1)..].Trim();
        var segs = pathPart.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length < 2)
            throw new FormatException($"GitHub URI '{uri}' must specify at least 'owner/repo@ref'.");

        var owner = segs[0];
        var repo = segs[1];
        var subPath = segs.Length > 2 ? string.Join('/', segs[2..]) : "";

        if (kind == "skill")
        {
            if (string.IsNullOrEmpty(subPath)) subPath = "SKILL.md";
            else if (!subPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) subPath = $"{subPath}/SKILL.md";
        }
        else if (string.IsNullOrEmpty(subPath))
        {
            throw new FormatException($"GitHub library import '{uri}' must specify a `.aorg` file path (e.g. 'github:owner/repo/libs/playwright.aorg@v1.0.0').");
        }

        return (owner, repo, subPath, gitRef);
    }

    private static async Task<string> ResolveGitHubCommitShaAsync(HttpClient client, string owner, string repo, string gitRef, CancellationToken ct)
    {
        var apiUrl = $"https://api.github.com/repos/{owner}/{repo}/commits/{Uri.EscapeDataString(gitRef)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"GitHub ref resolution failed for '{owner}/{repo}@{gitRef}' ({(int)resp.StatusCode}): {body[..Math.Min(body.Length, 240)]}");

        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("sha").GetString()
               ?? throw new InvalidOperationException($"GitHub API did not return commit 'sha' for '{owner}/{repo}@{gitRef}'.");
    }

    private static async Task<string> DownloadStringAsync(HttpClient client, string url, CancellationToken ct)
    {
        using var resp = await client.GetAsync(url, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Failed to fetch '{url}' ({(int)resp.StatusCode}): {body[..Math.Min(body.Length, 240)]}");
        return body;
    }

    public static HttpClient CreateDefaultHttpClient(string? githubToken = null)
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("auto-org-cli", "1.0.0"));
        var tok = githubToken ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN") ?? Environment.GetEnvironmentVariable("GH_TOKEN");
        if (!string.IsNullOrWhiteSpace(tok))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tok.Trim());
        return http;
    }

    private static string Sha256Hex(string input)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
}
