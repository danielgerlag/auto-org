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

        var cacheFullPath = GetLockedCacheFilePath(rootDirectory, entry);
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
                    var libCache = GetLockedCacheFilePath(rootDir, lockfile.Entries[imp.Path]);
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
            var existingCache = GetLockedCacheFilePath(rootDir, existing);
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
        else if (uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            resolvedUrl = uri;
            content = await DownloadStringAsync(client, resolvedUrl, ct).ConfigureAwait(false);
        }
        else if (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException($"Insecure remote URI '{uri}': plain http:// sources are not allowed. Use 'https://...' or 'github:owner/repo/path@ref'.");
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
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException($"Refusing to fetch '{url}': only https:// remote sources are allowed.");
        using var resp = await client.GetAsync(url, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Failed to fetch '{url}' ({(int)resp.StatusCode}): {body[..Math.Min(body.Length, 240)]}");
        return body;
    }

    /// <summary>
    /// Creates the resolver's HTTP client. A GitHub token (explicit, or `$GITHUB_TOKEN` / `$GH_TOKEN`) is never set as a
    /// default header: <see cref="GitHubTokenScopingHandler"/> attaches it per request only to GitHub hosts over HTTPS,
    /// and follows redirects itself so the token is never forwarded to another host.
    /// </summary>
    public static HttpClient CreateDefaultHttpClient(string? githubToken = null)
    {
        var tok = githubToken ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN") ?? Environment.GetEnvironmentVariable("GH_TOKEN");
        var handler = new GitHubTokenScopingHandler(tok) { InnerHandler = new HttpClientHandler { AllowAutoRedirect = false } };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("auto-org-cli", "1.0.0"));
        return http;
    }

    private static string Sha256Hex(string input)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();

    private static string GetLockedCacheFilePath(string rootDirectory, AorgLockEntry entry)
    {
        if (entry.ContentSha256 is not { Length: 64 } digest || digest.Any(c => !Uri.IsHexDigit(c) || char.IsUpper(c)))
            throw new InvalidDataException("Invalid SHA-256 digest in aorg.lock cache entry.");

        var expectedCacheFile = $".aorg/cache/{digest}.txt";
        var normalizedCacheFile = entry.CacheFile?.Replace('\\', '/');
        if (normalizedCacheFile is null || !string.Equals(normalizedCacheFile, expectedCacheFile, StringComparison.Ordinal))
            throw new InvalidDataException("Invalid cache path in aorg.lock; expected a SHA-256-named file under .aorg/cache.");

        var physicalRoot = ResolveExistingLinks(Path.GetFullPath(rootDirectory));
        var cacheRoot = Path.GetFullPath(Path.Combine(physicalRoot, ".aorg", "cache"));
        var physicalCacheRoot = ResolveExistingLinks(cacheRoot);
        if (!PathEquals(cacheRoot, physicalCacheRoot))
            throw new InvalidDataException("The .aorg/cache directory must not resolve through a symbolic link.");

        var cacheFullPath = Path.GetFullPath(Path.Combine(physicalRoot, normalizedCacheFile.Replace('/', Path.DirectorySeparatorChar)));
        var physicalCachePath = ResolveExistingLinks(cacheFullPath);
        if (!IsPathWithinDirectory(physicalCachePath, physicalCacheRoot))
            throw new InvalidDataException("The aorg.lock cache path resolves outside .aorg/cache.");

        return cacheFullPath;
    }

    private static string ResolveExistingLinks(string path)
    {
        var fullPath = Path.GetFullPath(path);
        for (var linkCount = 0; linkCount < 40; linkCount++)
        {
            var pathRoot = Path.GetPathRoot(fullPath)
                ?? throw new InvalidDataException("Invalid absolute cache path.");
            var current = pathRoot;
            var segments = fullPath[pathRoot.Length..].Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            var resolvedLink = false;

            for (var i = 0; i < segments.Length; i++)
            {
                var next = Path.Combine(current, segments[i]);
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(next);
                }
                catch (FileNotFoundException)
                {
                    current = Path.Combine(current, Path.Combine(segments[i..]));
                    break;
                }
                catch (DirectoryNotFoundException)
                {
                    current = Path.Combine(current, Path.Combine(segments[i..]));
                    break;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    FileSystemInfo link = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
                    var target = link.ResolveLinkTarget(returnFinalTarget: true)
                        ?? throw new InvalidDataException("Unable to resolve symbolic link in aorg.lock cache path.");
                    fullPath = Path.Combine(target.FullName, Path.Combine(segments[(i + 1)..]));
                    fullPath = Path.GetFullPath(fullPath);
                    resolvedLink = true;
                    break;
                }

                current = next;
            }

            if (!resolvedLink)
                return Path.GetFullPath(current);
        }

        throw new InvalidDataException("Too many symbolic links in aorg.lock cache path.");
    }

    private static bool IsPathWithinDirectory(string path, string directory)
    {
        var prefix = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, GetPathComparison());
    }

    private static bool PathEquals(string left, string right)
        => string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right), GetPathComparison());

    private static StringComparison GetPathComparison()
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}

/// <summary>
/// Attaches a GitHub bearer token only to HTTPS requests for GitHub hosts and follows redirects manually
/// (the inner handler must not auto-redirect), re-deciding per hop whether the token may be sent.
/// Redirects that downgrade to plain HTTP are rejected.
/// </summary>
public sealed class GitHubTokenScopingHandler(string? githubToken) : DelegatingHandler
{
    private const int MaxRedirects = 5;

    private static readonly HashSet<string> GitHubHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "api.github.com",
        "raw.githubusercontent.com"
    };

    private readonly string? _token = string.IsNullOrWhiteSpace(githubToken) ? null : githubToken.Trim();

    public static bool IsGitHubHost(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttps && GitHubHosts.Contains(uri.Host);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var current = request;
        for (var hop = 0; ; hop++)
        {
            ApplyAuthorization(current);
            var response = await base.SendAsync(current, cancellationToken).ConfigureAwait(false);
            if (!IsRedirect(response) || response.Headers.Location is not { } location)
                return response;
            if (hop >= MaxRedirects)
            {
                response.Dispose();
                throw new HttpRequestException($"Too many redirects fetching '{request.RequestUri}'.");
            }

            var next = location.IsAbsoluteUri ? location : new Uri(current.RequestUri!, location);
            response.Dispose();
            if (next.Scheme != Uri.UriSchemeHttps)
                throw new HttpRequestException($"Refusing redirect from '{current.RequestUri}' to non-HTTPS '{next}'.");

            var redirected = new HttpRequestMessage(HttpMethod.Get, next);
            foreach (var header in request.Headers)
            {
                if (!string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
                    redirected.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            if (!ReferenceEquals(current, request)) current.Dispose();
            current = redirected;
        }
    }

    private void ApplyAuthorization(HttpRequestMessage request)
    {
        if (request.RequestUri is { } uri && _token is not null && IsGitHubHost(uri))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        else
            request.Headers.Authorization = null;
    }

    private static bool IsRedirect(HttpResponseMessage response)
        => (int)response.StatusCode is 301 or 302 or 303 or 307 or 308;
}
