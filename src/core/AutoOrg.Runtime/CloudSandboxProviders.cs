using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

internal static class CloudSandboxHelpers
{
    public static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    public static string BuildJailedListCmd(string workdir, string target)
        => $"w=$(cd {ShellQuote(workdir)} && pwd -P); d={ShellQuote(target)}; " +
           "[ -d \"$d\" ] || exit 44; rp=$(cd \"$d\" 2>/dev/null && pwd -P) || exit 45; " +
           "case \"$rp\" in \"$w\"|\"$w\"/*) ;; *) exit 45 ;; esac; " +
           "for p in \"$d\"/* \"$d\"/.[!.]* \"$d\"/..?*; do " +
           "[ -e \"$p\" ] || continue; rel=\"${p#$w/}\"; [ \"$rel\" = \".aorg-archive-gen\" ] && continue; " +
           "[ -d \"$p\" ] && t=d || t=f; sz=$(wc -c < \"$p\" 2>/dev/null || echo 0); " +
           "printf '%s\\t%s\\t%s\\n' \"$t\" \"$sz\" \"$rel\"; done";

    public static IReadOnlyList<SandboxFileEntry> ParseListOutput(string stdout, HashSet<string> readOnlySet)
    {
        var list = new List<SandboxFileEntry>();
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length < 3) continue;
            var isDir = parts[0] == "d";
            long.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sz);
            var rel = parts[2].Trim();
            if (string.IsNullOrEmpty(rel) || rel == ".aorg-archive-gen") continue;
            list.Add(new SandboxFileEntry(rel, isDir, isDir ? 0 : sz, DateTimeOffset.UtcNow, readOnlySet.Contains(rel)));
        }
        return list.OrderBy(e => e.Path, StringComparer.Ordinal).ToList();
    }

    public static string BuildJailedReadCmd(string workdir, string target, long maxBytes)
        => $"w=$(cd {ShellQuote(workdir)} && pwd -P); f={ShellQuote(target)}; [ ! -L \"$f\" ] || exit 45; [ -f \"$f\" ] || exit 44; rp=$(readlink -f \"$f\" 2>/dev/null) || exit 45; case \"$rp\" in \"$w\"/*) ;; *) exit 45 ;; esac; sz=$(wc -c < \"$f\"); [ \"$sz\" -le {maxBytes} ] || exit 47; base64 \"$f\" | tr -d '\\n'";

    public static string BuildJailedWriteCmd(string workdir, string target, string base64Payload)
        => $"w=$(cd {ShellQuote(workdir)} && pwd -P); f={ShellQuote(target)}; [ ! -L \"$f\" ] || exit 45; anc=$(dirname \"$f\"); while [ ! -e \"$anc\" ] && [ \"$anc\" != \"/\" ]; do anc=$(dirname \"$anc\"); done; [ ! -L \"$anc\" ] || exit 45; rp=$(cd \"$anc\" 2>/dev/null && pwd -P) || exit 45; case \"$rp\" in \"$w\"|\"$w\"/*) ;; *) exit 45 ;; esac; mkdir -p \"$(dirname \"$f\")\" && printf '%s' {ShellQuote(base64Payload)} | base64 -d > \"$f\"";

    public static string BuildJailedDeleteCmd(string workdir, string target)
        => $"w=$(cd {ShellQuote(workdir)} && pwd -P); f={ShellQuote(target)}; [ -e \"$f\" ] || [ -L \"$f\" ] || exit 44; anc=$(dirname \"$f\"); rp=$(cd \"$anc\" 2>/dev/null && pwd -P) || exit 45; case \"$rp\" in \"$w\"|\"$w\"/*) ;; *) exit 45 ;; esac; rm -rf \"$f\"";

    private const int DaytonaMaxNetworkAllowListEntries = 10;
    public const string ContainerProxyCaPath = "/tmp/.aorg-proxy-ca.pem";
    public const string ContainerProxyCaBundlePath = "/tmp/.aorg-proxy-ca-bundle.pem";
    public const string ContainerProxyCurlHomePath = "/tmp/.aorg-proxy-curl";

    public static void PopulateProxyCaEnv(IDictionary<string, string> env, string caCertPath, string caBundlePath, string curlHomePath)
    {
        env["AORG_PROXY_CA_CERT"] = caCertPath;
        env["AORG_PROXY_CA_BUNDLE"] = caBundlePath;
        env["SSL_CERT_FILE"] = caBundlePath;
        env["REQUESTS_CA_BUNDLE"] = caBundlePath;
        env["CURL_CA_BUNDLE"] = caBundlePath;
        env["CURL_HOME"] = curlHomePath;
        env["GIT_SSL_CAINFO"] = caBundlePath;
        env["GIT_CONFIG_COUNT"] = "2";
        env["GIT_CONFIG_KEY_0"] = "http.proxySSLCAInfo";
        env["GIT_CONFIG_VALUE_0"] = caBundlePath;
        env["GIT_CONFIG_KEY_1"] = "http.proxyAuthMethod";
        env["GIT_CONFIG_VALUE_1"] = "basic";
        env["NODE_EXTRA_CA_CERTS"] = caCertPath;
    }

    public static string BuildProvisionProxyCaCmd(string caPem)
    {
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(caPem.TrimEnd() + "\n"));
        return $"printf '%s' {ShellQuote(b64)} | base64 -d > {ContainerProxyCaPath}.tmp && mv {ContainerProxyCaPath}.tmp {ContainerProxyCaPath} && " +
               "sys=''; for p in /etc/ssl/certs/ca-certificates.crt /etc/pki/tls/certs/ca-bundle.crt /etc/ssl/cert.pem /etc/ssl/certs/ca-bundle.crt; do " +
               "[ -r \"$p\" ] && sys=\"$p\" && break; done; " +
               $"if [ -n \"$sys\" ]; then {{ cat \"$sys\"; printf '\\n'; cat {ContainerProxyCaPath}; }} > {ContainerProxyCaBundlePath}.tmp; " +
               $"else cp {ContainerProxyCaPath} {ContainerProxyCaBundlePath}.tmp; fi && " +
               $"mv {ContainerProxyCaBundlePath}.tmp {ContainerProxyCaBundlePath} && " +
               $"mkdir -p {ContainerProxyCurlHomePath} && printf 'proxy-cacert = %s\\n' {ShellQuote(ContainerProxyCaBundlePath)} > {ContainerProxyCurlHomePath}/.curlrc && " +
               $"chmod 644 {ContainerProxyCaPath} {ContainerProxyCaBundlePath} {ContainerProxyCurlHomePath}/.curlrc";
    }

    public static Uri ParseHttpProxyUri(string rawUrl, string optionName)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)
            || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme is not ("http" or "https"))
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Invalid [sandboxes].{optionName} '{rawUrl}': expected an absolute http:// or https:// URL with a host.");
        }
        return uri;
    }

    public static bool HasUrlUserInfo(string? rawUrl)
        => !string.IsNullOrWhiteSpace(rawUrl)
           && Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)
           && !string.IsNullOrEmpty(uri.UserInfo);

    public static bool IsLoopbackOrUnspecifiedHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        var clean = host.Trim().Trim('[', ']').TrimEnd('.');
        if (string.IsNullOrEmpty(clean) || string.Equals(clean, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        if (IPAddress.TryParse(clean, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            return IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any);
        }
        return false;
    }

    public static bool TryGetConfiguredCloudProxyHost(SandboxBindingEntry binding, out string host)
    {
        host = "";
        var opts = binding.Options;
        if (opts is null) return false;
        var proxyPublicUrl = opts.GetValueOrDefault("proxy_public_url")?.Trim();
        if (!string.IsNullOrWhiteSpace(proxyPublicUrl))
        {
            host = ParseHttpProxyUri(proxyPublicUrl, "proxy_public_url").Host.Trim('[', ']');
            return !string.IsNullOrWhiteSpace(host);
        }
        var externalProxyUrl = opts.GetValueOrDefault("external_proxy_url")?.Trim();
        if (!string.IsNullOrWhiteSpace(externalProxyUrl))
        {
            host = ParseHttpProxyUri(externalProxyUrl, "external_proxy_url").Host.Trim('[', ']');
            return !string.IsNullOrWhiteSpace(host);
        }
        var proxyHost = opts.GetValueOrDefault("proxy_host")?.Trim();
        if (!string.IsNullOrWhiteSpace(proxyHost))
        {
            host = proxyHost.Trim('[', ']');
            return !string.IsNullOrWhiteSpace(host);
        }
        return false;
    }

    private static string FormatAuthority(Uri uri)
    {
        var host = uri.HostNameType == UriHostNameType.IPv6 && !uri.Host.StartsWith('[')
            ? $"[{uri.Host}]"
            : uri.Host;
        return uri.IsDefaultPort ? host : $"{host}:{uri.Port}";
    }

    public static string BuildAuthenticatedProxyUrl(string baseUrl, string token, string optionName = "proxy_public_url")
    {
        var uri = ParseHttpProxyUri(baseUrl, optionName);
        var authority = FormatAuthority(uri);
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return $"{uri.Scheme}://{uri.UserInfo}@{authority}";
        return $"{uri.Scheme}://aorg:{Uri.EscapeDataString(token)}@{authority}";
    }

    public static string BuildGatewayUrlFromBase(string baseUrl, string ruleName, string optionName = "proxy_public_url")
    {
        var uri = ParseHttpProxyUri(baseUrl, optionName);
        var authority = FormatAuthority(uri);
        var basePath = uri.AbsolutePath.TrimEnd('/');
        return $"{uri.Scheme}://{authority}{basePath}/_aorg_gateway/{Uri.EscapeDataString(ruleName)}";
    }

    public static string? TryExtractBuiltInProxyLeaseToken(SandboxRuntimeHooks? hooks)
    {
        if (hooks is null) return null;
        foreach (var key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy" })
        {
            if (hooks.ContainerEnv.TryGetValue(key, out var raw)
                && Uri.TryCreate(raw, UriKind.Absolute, out var uri)
                && !string.IsNullOrEmpty(uri.UserInfo))
            {
                var idx = uri.UserInfo.IndexOf(':');
                if (idx > 0
                    && string.Equals(uri.UserInfo[..idx], "aorg", StringComparison.Ordinal)
                    && idx + 1 < uri.UserInfo.Length)
                {
                    return Uri.UnescapeDataString(uri.UserInfo[(idx + 1)..]);
                }
            }
        }
        return null;
    }

    public static string? ResolveEffectiveExternalProxyUrl(
        SandboxBindingEntry binding,
        SandboxProfileEntry profile,
        SandboxRuntimeHooks? hooks)
    {
        if (string.Equals(profile.Egress, "deny_all", StringComparison.OrdinalIgnoreCase))
            return null;

        var proxyPublicUrl = binding.Options?.GetValueOrDefault("proxy_public_url")?.Trim();
        if (!string.IsNullOrWhiteSpace(proxyPublicUrl))
        {
            var token = TryExtractBuiltInProxyLeaseToken(hooks);
            return token is not null
                ? BuildAuthenticatedProxyUrl(proxyPublicUrl, token, "proxy_public_url")
                : null;
        }

        var extProxy = binding.Options?.GetValueOrDefault("external_proxy_url")?.Trim();
        if (string.IsNullOrWhiteSpace(extProxy))
            return null;

        if (!HasUrlUserInfo(extProxy))
        {
            var token = TryExtractBuiltInProxyLeaseToken(hooks);
            if (token is not null)
                return BuildAuthenticatedProxyUrl(extProxy, token, "external_proxy_url");
        }
        return extProxy;
    }

    public static async Task<IReadOnlyList<string>> ResolveProxyIpv4CidrsAsync(
        string host,
        string backend,
        int? maxEntries,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver,
        CancellationToken ct)
    {
        var clean = host.Trim().Trim('[', ']');
        if (IsLoopbackOrUnspecifiedHost(clean))
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Cloud sandbox backend '{backend}' cannot add loopback/unspecified proxy host '{host}' to provider egress firewall rules.");

        var ipv4Set = new HashSet<string>(StringComparer.Ordinal);
        if (IPAddress.TryParse(clean, out var literal))
        {
            if (literal.IsIPv4MappedToIPv6) literal = literal.MapToIPv4();
            if (literal.AddressFamily != AddressFamily.InterNetwork)
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Cloud sandbox backend '{backend}' egress firewall rules require an IPv4 address for proxy host '{host}' (IPv6-only literals are not supported by provider CIDR allow-lists).");
            ipv4Set.Add($"{literal}/32");
        }
        else
        {
            IPAddress[] resolved;
            try
            {
                resolved = resolver is not null
                    ? await resolver(clean, ct).ConfigureAwait(false)
                    : await Dns.GetHostAddressesAsync(clean, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Cloud sandbox backend '{backend}' failed to resolve proxy host '{host}' for egress firewall rules: {ex.Message}", ex);
            }

            foreach (var addr in resolved)
            {
                var ip = addr.IsIPv4MappedToIPv6 ? addr.MapToIPv4() : addr;
                if (ip.AddressFamily != AddressFamily.InterNetwork) continue;
                if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any)) continue;
                ipv4Set.Add($"{ip}/32");
            }
        }

        if (ipv4Set.Count == 0)
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Cloud sandbox backend '{backend}' could not resolve any routable IPv4 address for proxy host '{host}' required by egress firewall rules.");

        var ordered = ipv4Set.OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (maxEntries is int max && ordered.Count > max)
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Cloud sandbox backend '{backend}' resolved {ordered.Count} IPv4 addresses for proxy host '{host}', exceeding the provider allow-list limit of {max} CIDR entries. Configure a static proxy IP or dedicated hostname.");
        return ordered;
    }

    public static void ValidateCloudEgressPolicy(string backend, SandboxBindingEntry binding, SandboxProfileEntry profile)
    {
        var egress = profile.Egress.Trim().ToLowerInvariant();
        if (egress == "allow_all") return;

        var kind = backend.Trim().ToLowerInvariant();
        bool enforcedByCluster = binding.Options is not null
            && binding.Options.TryGetValue("egress_enforced", out var enf)
            && string.Equals(enf.Trim(), "true", StringComparison.OrdinalIgnoreCase);

        var proxyPublicUrl = binding.Options?.GetValueOrDefault("proxy_public_url")?.Trim();
        var externalProxyUrl = binding.Options?.GetValueOrDefault("external_proxy_url")?.Trim();
        if (!string.IsNullOrWhiteSpace(proxyPublicUrl))
            ParseHttpProxyUri(proxyPublicUrl, "proxy_public_url");
        if (!string.IsNullOrWhiteSpace(externalProxyUrl))
            ParseHttpProxyUri(externalProxyUrl, "external_proxy_url");

        if (kind is "e2b" or "daytona")
        {
            if (egress == "deny_all")
                return;

            if (egress == "proxy_only")
            {
                bool hasConfiguredHost = TryGetConfiguredCloudProxyHost(binding, out var configuredHost);
                if (hasConfiguredHost && !IsLoopbackOrUnspecifiedHost(configuredHost))
                    return;
                if (enforcedByCluster && !hasConfiguredHost)
                    return;
                if (hasConfiguredHost)
                    throw new SandboxException(SandboxErrorCode.ProviderError,
                        $"Cloud sandbox backend '{backend}' with profile egress='proxy_only' cannot route to loopback/unspecified proxy host '{configuredHost}'. " +
                        "Configure a routable [sandboxes].proxy_host, [sandboxes].proxy_public_url, or [sandboxes].external_proxy_url.");
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Cloud sandbox backend '{backend}' with profile egress='proxy_only' requires a routable proxy endpoint so provider firewall rules can restrict egress to the proxy. " +
                    "Configure [sandboxes].proxy_host (with optional proxy_port), [sandboxes].proxy_public_url, or [sandboxes].external_proxy_url (or set [sandboxes].egress_enforced = true / use egress='allow_all').");
            }
        }

        bool hasExternalProxy = !string.IsNullOrWhiteSpace(externalProxyUrl);
        if (!enforcedByCluster && !(egress == "proxy_only" && hasExternalProxy))
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Cloud sandbox backend '{backend}' cannot enforce profile egress='{egress}' without provider-side network policy. " +
                "Configure provider NetworkPolicy/egress rules and set [sandboxes].egress_enforced = true (or supply external_proxy_url for proxy_only), or use egress='allow_all'.");
    }

    public static Dictionary<string, string> BuildMergedRemoteEnv(
        SandboxProfileEntry profile,
        SandboxBindingEntry binding,
        SandboxRuntimeHooks? hooks,
        IReadOnlyDictionary<string, string>? extraEnv)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (profile.PersistUserToolchains)
        {
            foreach (var (k, v) in SandboxConventions.BuildWorkspaceToolchainEnv(profile.Workdir, isWindowsHost: false))
                env[k] = v;
        }
        if (profile.Env is { Count: > 0 })
            foreach (var (k, v) in profile.Env)
                env[k] = v;
        if (hooks is not null)
            foreach (var (k, v) in hooks.ContainerEnv)
                env[k] = v;
        if (ResolveEffectiveExternalProxyUrl(binding, profile, hooks) is { Length: > 0 } effectiveProxy)
        {
            env["HTTP_PROXY"] = effectiveProxy;
            env["HTTPS_PROXY"] = effectiveProxy;
            env["http_proxy"] = effectiveProxy;
            env["https_proxy"] = effectiveProxy;
        }
        if (extraEnv is { Count: > 0 })
            foreach (var (k, v) in extraEnv)
                env[k] = v;

        // Scrub credential secrets AFTER all merges.
        if (profile.Credentials is { Count: > 0 })
            foreach (var c in profile.Credentials)
                if (!string.IsNullOrWhiteSpace(c.SecretEnv))
                    env.Remove(c.SecretEnv);
        return env;
    }

    public static string ExtractProviderErrorMessage(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody)) return "";
        var trimmed = responseBody.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                foreach (var key in new[] { "message", "error", "detail" })
                {
                    if (doc.RootElement.TryGetProperty(key, out var el))
                    {
                        if (el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString()))
                            return el.GetString()!.Trim();
                        if (el.ValueKind == JsonValueKind.Object
                            && el.TryGetProperty("message", out var nested)
                            && nested.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(nested.GetString()))
                            return nested.GetString()!.Trim();
                    }
                }
            }
            catch { }
        }
        return trimmed.Length > 400 ? trimmed[..400] + "..." : trimmed;
    }

    public static int DaytonaMaxAllowListCidrs => DaytonaMaxNetworkAllowListEntries;

    public static void CheckNotReadOnly(string workdir, string relativePath, HashSet<string> readOnlySet, bool checkDescendants = false)
    {
        var (_, rel) = SandboxConventions.ResolveJailedPosixPath(workdir, relativePath);
        if (readOnlySet.Contains(rel))
            throw new SandboxException(SandboxErrorCode.ReadOnlyViolation, $"Path '{relativePath}' is read-only.");
        if (checkDescendants)
        {
            var prefix = rel == "." ? "" : rel + "/";
            if (readOnlySet.Any(ro => prefix.Length == 0 || ro.StartsWith(prefix, StringComparison.Ordinal)))
                throw new SandboxException(SandboxErrorCode.ReadOnlyViolation, $"Directory '{relativePath}' contains read-only files.");
        }
    }

    public static HashSet<string> LoadReadOnlyPaths(SandboxLeaseRef? lease)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (lease?.Metadata is null || !lease.Metadata.TryGetValue("readonlyPaths", out var raw) || string.IsNullOrWhiteSpace(raw))
            return set;
        try
        {
            var items = JsonSerializer.Deserialize<List<string>>(raw);
            if (items is not null) foreach (var s in items) set.Add(s);
        }
        catch { }
        return set;
    }

    public static async Task ApplySeedFilesAsync(
        IAgentSandbox sandbox,
        SandboxProviderContext ctx,
        SandboxProfileEntry profile,
        HashSet<string> readOnlySet,
        CancellationToken ct)
    {
        if (profile.SeedFiles is null || profile.SeedFiles.Count == 0) return;
        foreach (var sf in profile.SeedFiles)
        {
            var (_, destRel) = SandboxConventions.ResolveJailedPosixPath(profile.Workdir, sf.DestinationPath);
            if (!string.IsNullOrWhiteSpace(sf.SourcePath))
            {
                var srcFull = SandboxConventions.ResolvePath(sf.SourcePath, ctx.BaseDirectory);
                if (Directory.Exists(srcFull))
                {
                    foreach (var file in Directory.EnumerateFiles(srcFull, "*", SearchOption.AllDirectories))
                    {
                        var sub = Path.GetRelativePath(srcFull, file).Replace('\\', '/');
                        var relOut = destRel == "." ? sub : $"{destRel}/{sub}";
                        var bytes = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
                        await sandbox.WriteFileBytesAsync(relOut, bytes, ct).ConfigureAwait(false);
                        if (sf.ReadOnly) readOnlySet.Add(relOut);
                    }
                }
                else if (File.Exists(srcFull))
                {
                    var relOut = destRel == "." ? Path.GetFileName(srcFull) : destRel;
                    var bytes = await File.ReadAllBytesAsync(srcFull, ct).ConfigureAwait(false);
                    await sandbox.WriteFileBytesAsync(relOut, bytes, ct).ConfigureAwait(false);
                    if (sf.ReadOnly) readOnlySet.Add(relOut);
                }
                else
                {
                    throw new SandboxException(SandboxErrorCode.NotFound, $"Seed source path '{sf.SourcePath}' not found.");
                }
            }
            else if (!string.IsNullOrWhiteSpace(sf.FileStoreScope) && !string.IsNullOrWhiteSpace(sf.FileId))
            {
                if (ctx.FileStore is null)
                    throw new SandboxException(SandboxErrorCode.ProviderError, "Seed file references file_store_scope but no FileStore is configured.");
                var loaded = await ctx.FileStore.ReadBytesAsync(sf.FileStoreScope, sf.FileId, ct: ct).ConfigureAwait(false)
                    ?? throw new SandboxException(SandboxErrorCode.NotFound, $"Seed file '{sf.FileId}' not found in scope '{sf.FileStoreScope}'.");
                var relOut = destRel == "." ? (loaded.Descriptor.Filename ?? loaded.Descriptor.Id) : destRel;
                await sandbox.WriteFileBytesAsync(relOut, loaded.Bytes, ct).ConfigureAwait(false);
                if (sf.ReadOnly) readOnlySet.Add(relOut);
            }
        }
    }
}

/// <summary>
/// Azure Container Apps Sandboxes (`Microsoft.App/SandboxGroups`) &amp; Dynamic Sessions provider (`backend = "aca_sandbox"`).
/// </summary>
public sealed class AzureAcaSandboxProvider : IAgentSandboxProvider
{
    private readonly SandboxProviderContext _ctx;
    private readonly string _endpoint;
    private readonly string? _apiKey;
    private readonly string _apiVersion;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };
    private readonly ConcurrentDictionary<string, AcaSandbox> _active = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<SandboxAuditEvent> _audit = new();

    public string BackendName => "aca_sandbox";
    public string BackendDescription => $"aca_sandbox ({_endpoint})";

    public AzureAcaSandboxProvider(SandboxProviderContext ctx)
    {
        _ctx = ctx;
        var opts = ctx.Binding.Options;
        _endpoint = (opts?.GetValueOrDefault("pool_management_endpoint")
                     ?? opts?.GetValueOrDefault("endpoint")
                     ?? Environment.GetEnvironmentVariable("AZURE_ACA_SANDBOX_ENDPOINT")
                     ?? "").TrimEnd('/');
        _apiKey = opts?.GetValueOrDefault("api_key") ?? Environment.GetEnvironmentVariable("AZURE_ACA_SANDBOX_KEY");
        _apiVersion = opts?.GetValueOrDefault("api_version") ?? "2024-02-02-preview";
    }

    public async Task<SandboxAcquireResult> AcquireAsync(string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_endpoint))
            throw new SandboxException(SandboxErrorCode.ProviderError, "[sandboxes] backend='aca_sandbox' requires 'pool_management_endpoint' (or AZURE_ACA_SANDBOX_ENDPOINT).");
        CloudSandboxHelpers.ValidateCloudEgressPolicy(BackendName, _ctx.Binding, profile);

        var existing = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var sandboxId = existing?.SandboxId ?? SandboxConventions.ComputeSandboxId(BackendName, agentName, threadKey, _ctx.OrgScope);
        bool created = existing is null;
        int migrations = existing is not null && !string.Equals(existing.HostNode, _ctx.HostNodeId, StringComparison.Ordinal)
            ? existing.MigrationCount + 1
            : existing?.MigrationCount ?? 0;

        var readOnlySet = CloudSandboxHelpers.LoadReadOnlyPaths(existing);
        var hooks = _ctx.AttachRuntimeHooks?.Invoke(profile, agentName, threadKey);
        try
        {
            var meta = new Dictionary<string, string> { ["endpoint"] = _endpoint, ["identifier"] = sandboxId };
            var lease = new SandboxLeaseRef(
                SchemaVersion: 1,
                AgentName: agentName,
                ThreadKey: threadKey,
                ProfileName: profile.Name,
                ProfileHash: SandboxConventions.ComputeProfileHash(profile, _ctx.BaseDirectory),
                Backend: BackendName,
                SandboxId: sandboxId,
                HostNode: _ctx.HostNodeId,
                State: "running",
                SnapshotId: existing?.SnapshotId,
                WorkspaceArchiveFileId: existing?.WorkspaceArchiveFileId,
                WorkspaceArchiveScope: existing?.WorkspaceArchiveScope,
                MigrationCount: migrations,
                CreatedAtUtc: existing?.CreatedAtUtc ?? now,
                LastActiveUtc: now,
                Metadata: meta);

            var sbx = new AcaSandbox(this, _ctx, profile, readOnlySet, lease, hooks);
            if (created && profile.SeedFiles is { Count: > 0 })
            {
                await CloudSandboxHelpers.ApplySeedFilesAsync(sbx, _ctx, profile, readOnlySet, ct).ConfigureAwait(false);
                if (readOnlySet.Count > 0)
                {
                    meta["readonlyPaths"] = JsonSerializer.Serialize(readOnlySet.OrderBy(x => x, StringComparer.Ordinal));
                    lease = lease with { Metadata = meta };
                }
            }

            await _ctx.LeaseStore.SaveAsync(lease, ct).ConfigureAwait(false);
            _active.AddOrUpdate($"{agentName}::{threadKey}", sbx, (_, prev) => { prev.RevokeHooks(); return sbx; });
            RecordAudit("lifecycle", agentName, threadKey, $"Acquired ACA Sandbox '{sandboxId}' on {_endpoint}.");
            return new SandboxAcquireResult(sbx, lease, created, false);
        }
        catch
        {
            try { hooks?.Revoke(); } catch { }
            throw;
        }
    }

    internal void RecordAudit(string kind, string agent, string thread, string summary)
    {
        var ev = new SandboxAuditEvent(DateTimeOffset.UtcNow, kind, agent, thread, summary);
        _audit.Enqueue(ev);
        while (_audit.Count > 1000 && _audit.TryDequeue(out _)) { }
        _ctx.OnAuditEvent?.Invoke(ev);
    }

    internal HttpRequestMessage CreateRequest(HttpMethod method, string pathAndQuery)
    {
        var sep = pathAndQuery.Contains('?') ? "&" : "?";
        var req = new HttpRequestMessage(method, $"{_endpoint}{pathAndQuery}{sep}api-version={Uri.EscapeDataString(_apiVersion)}");
        if (!string.IsNullOrWhiteSpace(_apiKey))
        {
            req.Headers.TryAddWithoutValidation("x-ms-apikey", _apiKey);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        }
        return req;
    }

    internal async Task PurgeRemoteAcaSessionFilesAsync(string sandboxId, CancellationToken ct)
    {
        using var listReq = CreateRequest(HttpMethod.Get, $"/files?identifier={Uri.EscapeDataString(sandboxId)}");
        using var listResp = await _http.SendAsync(listReq, ct).ConfigureAwait(false);
        listResp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (doc.RootElement.TryGetProperty("value", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var p = item.TryGetProperty("properties", out var pr) ? pr : item;
                var name = p.TryGetProperty("filename", out var fn) ? fn.GetString() : null;
                if (string.IsNullOrWhiteSpace(name)) continue;
                using var delReq = CreateRequest(HttpMethod.Delete, $"/files/{Uri.EscapeDataString(name)}?identifier={Uri.EscapeDataString(sandboxId)}");
                using var delResp = await _http.SendAsync(delReq, ct).ConfigureAwait(false);
                if (!delResp.IsSuccessStatusCode && delResp.StatusCode != System.Net.HttpStatusCode.NotFound)
                    throw new SandboxException(SandboxErrorCode.ProviderError, $"Failed to purge ACA session file '{name}' (HTTP {(int)delResp.StatusCode}).");
            }
        }
    }

    public async Task<SandboxLeaseRef?> SnapshotAsync(string agentName, string threadKey, CancellationToken ct = default)
        => _active.TryGetValue($"{agentName}::{threadKey}", out var sbx)
            ? await sbx.SnapshotAsync(ct).ConfigureAwait(false)
            : await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);

    public async Task<bool> DestroyAsync(string agentName, string threadKey, bool purgeWorkspace = false, CancellationToken ct = default)
    {
        if (_active.TryRemove($"{agentName}::{threadKey}", out var sbx))
        {
            await sbx.DestroyAsync(purgeWorkspace, ct).ConfigureAwait(false);
            return true;
        }
        var existing = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (existing is null) return false;
        if (purgeWorkspace)
        {
            await PurgeRemoteAcaSessionFilesAsync(existing.SandboxId, ct).ConfigureAwait(false);
            await _ctx.LeaseStore.DeleteAsync(agentName, threadKey, ct).ConfigureAwait(false);
        }
        else
        {
            await _ctx.LeaseStore.SaveAsync(existing with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow }, ct).ConfigureAwait(false);
        }
        return true;
    }

    public Task<int> ReapIdleAsync(TimeSpan idleTtl, bool snapshotOnIdle, CancellationToken ct = default) => Task.FromResult(0);
    public Task<IReadOnlyList<SandboxLeaseRef>> ListLeasesAsync(string? agentName = null, CancellationToken ct = default) => _ctx.LeaseStore.ListAsync(agentName, ct);
    public async Task<IReadOnlyList<SandboxFileEntry>?> ListWorkspaceFilesAsync(string agentName, string threadKey, string relativePath = ".", CancellationToken ct = default)
        => _active.TryGetValue($"{agentName}::{threadKey}", out var sbx) ? await sbx.ListFilesAsync(relativePath, ct).ConfigureAwait(false) : null;
    public async Task<(byte[] Bytes, string FileName)?> ReadWorkspaceFileAsync(string agentName, string threadKey, string relativePath, long maxBytes = 256 * 1024, CancellationToken ct = default)
        => _active.TryGetValue($"{agentName}::{threadKey}", out var sbx) ? (await sbx.ReadFileBytesAsync(relativePath, maxBytes, ct).ConfigureAwait(false), Path.GetFileName(relativePath)) : null;
    public IReadOnlyList<SandboxAuditEvent> GetAuditEvents(string? agentName = null, string? threadKey = null, int limit = 200)
        => _audit.Where(e => (string.IsNullOrWhiteSpace(agentName) || e.AgentName == agentName) && (string.IsNullOrWhiteSpace(threadKey) || e.ThreadKey == threadKey)).TakeLast(limit).ToList();
    public bool RevokeActiveIdentity(string agentName, string threadKey) { if (!_active.TryGetValue($"{agentName}::{threadKey}", out var sbx)) return false; sbx.RevokeHooks(); return true; }
    public ValueTask DisposeAsync() { foreach (var s in _active.Values) s.RevokeHooks(); _http.Dispose(); return ValueTask.CompletedTask; }

    private sealed class AcaSandbox(AzureAcaSandboxProvider provider, SandboxProviderContext ctx, SandboxProfileEntry profile, HashSet<string> readOnlySet, SandboxLeaseRef lease, SandboxRuntimeHooks? hooks) : IAgentSandbox
    {
        private SandboxLeaseRef _lease = lease;
        private SandboxRuntimeHooks? _hooks = hooks;
        public string AgentName => _lease.AgentName;
        public string ThreadKey => _lease.ThreadKey;
        public string ProfileName => _lease.ProfileName;
        public string Backend => _lease.Backend;
        public string SandboxId => _lease.SandboxId;
        public string Workdir => profile.Workdir;
        public SandboxLeaseRef CurrentLease => _lease;
        internal void RevokeHooks() { var h = Interlocked.Exchange(ref _hooks, null); try { h?.Revoke(); } catch { } }

        public async Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            var mergedEnv = CloudSandboxHelpers.BuildMergedRemoteEnv(profile, ctx.Binding, _hooks, request.ExtraEnv);
            using var req = provider.CreateRequest(HttpMethod.Post, $"/code/execute?identifier={Uri.EscapeDataString(SandboxId)}");
            req.Content = new StringContent(JsonSerializer.Serialize(new
            {
                properties = new { codeInputType = "inline", executionType = "synchronous", code = request.Command, environment = mergedEnv }
            }), Encoding.UTF8, "application/json");
            using var resp = await provider._http.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            sw.Stop();
            var root = doc.RootElement.TryGetProperty("properties", out var props) ? props : doc.RootElement;
            return new SandboxExecResult(
                root.TryGetProperty("exitCode", out var ec) ? ec.GetInt32() : 0,
                root.TryGetProperty("stdout", out var so) ? so.GetString() ?? "" : "",
                root.TryGetProperty("stderr", out var se) ? se.GetString() ?? "" : "",
                sw.ElapsedMilliseconds);
        }

        public async Task<IReadOnlyList<SandboxFileEntry>> ListFilesAsync(string relativePath = ".", CancellationToken ct = default)
        {
            SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            using var req = provider.CreateRequest(HttpMethod.Get, $"/files?identifier={Uri.EscapeDataString(SandboxId)}");
            using var resp = await provider._http.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var list = new List<SandboxFileEntry>();
            if (doc.RootElement.TryGetProperty("value", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var p = item.TryGetProperty("properties", out var pr) ? pr : item;
                    var fn = p.TryGetProperty("filename", out var fnEl) ? fnEl.GetString() ?? "" : "";
                    list.Add(new SandboxFileEntry(fn, false, p.TryGetProperty("size", out var sz) ? sz.GetInt64() : 0, DateTimeOffset.UtcNow, readOnlySet.Contains(fn)));
                }
            }
            return list;
        }

        public async Task<byte[]> ReadFileBytesAsync(string relativePath, long maxBytes = 10 * 1024 * 1024, CancellationToken ct = default)
        {
            var (_, rel) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            if (rel == ".") throw new SandboxException(SandboxErrorCode.PathJailViolation, "Cannot read workspace root as file.");
            using var req = provider.CreateRequest(HttpMethod.Get, $"/files/content/{Uri.EscapeDataString(rel)}?identifier={Uri.EscapeDataString(SandboxId)}");
            using var resp = await provider._http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) throw new SandboxException(SandboxErrorCode.NotFound, $"File '{relativePath}' not found.");
            resp.EnsureSuccessStatusCode();
            if (resp.Content.Headers.ContentLength is { } cl && cl > maxBytes)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"File '{relativePath}' exceeds max {maxBytes} bytes.");
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[16 * 1024];
            long total = 0;
            while (true)
            {
                int n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                if (n == 0) break;
                total += n;
                if (total > maxBytes)
                    throw new SandboxException(SandboxErrorCode.ProviderError, $"File '{relativePath}' exceeds max {maxBytes} bytes.");
                ms.Write(buf, 0, n);
            }
            return ms.ToArray();
        }

        public async Task<string> ReadFileTextAsync(string relativePath, long maxBytes = 2 * 1024 * 1024, CancellationToken ct = default)
            => Encoding.UTF8.GetString(await ReadFileBytesAsync(relativePath, maxBytes, ct).ConfigureAwait(false));

        public async Task WriteFileBytesAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            CloudSandboxHelpers.CheckNotReadOnly(Workdir, relativePath, readOnlySet);
            var (_, rel) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            if (rel == ".") throw new SandboxException(SandboxErrorCode.PathJailViolation, "Cannot write workspace root as file.");
            using var req = provider.CreateRequest(HttpMethod.Post, $"/files?identifier={Uri.EscapeDataString(SandboxId)}");
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(bytes.ToArray()), "file", rel);
            req.Content = form;
            using var resp = await provider._http.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
        }

        public Task WriteFileTextAsync(string relativePath, string content, CancellationToken ct = default) => WriteFileBytesAsync(relativePath, Encoding.UTF8.GetBytes(content), ct);
        public async Task<bool> EditFileAsync(string relativePath, string oldText, string newText, CancellationToken ct = default)
        {
            CloudSandboxHelpers.CheckNotReadOnly(Workdir, relativePath, readOnlySet);
            var cur = await ReadFileTextAsync(relativePath, ct: ct).ConfigureAwait(false);
            int idx = cur.IndexOf(oldText, StringComparison.Ordinal);
            if (idx < 0) return false;
            await WriteFileTextAsync(relativePath, cur[..idx] + newText + cur[(idx + oldText.Length)..], ct).ConfigureAwait(false);
            return true;
        }
        public async Task<bool> DeleteFileAsync(string relativePath, CancellationToken ct = default)
        {
            CloudSandboxHelpers.CheckNotReadOnly(Workdir, relativePath, readOnlySet, checkDescendants: true);
            var (_, rel) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            if (rel == ".") throw new SandboxException(SandboxErrorCode.PathJailViolation, "Cannot delete workspace root.");
            using var req = provider.CreateRequest(HttpMethod.Delete, $"/files/{Uri.EscapeDataString(rel)}?identifier={Uri.EscapeDataString(SandboxId)}");
            using var resp = await provider._http.SendAsync(req, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }

        public async Task<byte[]> ExportWorkspaceTarGzAsync(CancellationToken ct = default)
        {
            var entries = await ListFilesAsync(".", ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            await using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            await using (var writer = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
            {
                foreach (var e in entries)
                {
                    if (e.IsDirectory || string.IsNullOrWhiteSpace(e.Path)) continue;
                    var bytes = await ReadFileBytesAsync(e.Path, ct: ct).ConfigureAwait(false);
                    var tarEntry = new PaxTarEntry(TarEntryType.RegularFile, e.Path) { DataStream = new MemoryStream(bytes) };
                    await writer.WriteEntryAsync(tarEntry, ct).ConfigureAwait(false);
                }
            }
            return ms.ToArray();
        }

        public async Task ImportWorkspaceTarGzAsync(ReadOnlyMemory<byte> tarGzBytes, CancellationToken ct = default)
        {
            using var ms = new MemoryStream(tarGzBytes.ToArray());
            await using var gz = new GZipStream(ms, CompressionMode.Decompress);
            await using var reader = new TarReader(gz);
            while (await reader.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false) is { } entry)
            {
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) continue;
                var name = entry.Name.TrimStart('/');
                if (string.IsNullOrWhiteSpace(name) || entry.DataStream is null) continue;
                using var buf = new MemoryStream();
                await entry.DataStream.CopyToAsync(buf, ct).ConfigureAwait(false);
                await WriteFileBytesAsync(name, buf.ToArray(), ct).ConfigureAwait(false);
            }
        }

        public async Task<SandboxLeaseRef> SnapshotAsync(CancellationToken ct = default)
        {
            if (ctx.FileStore is null)
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    "ACA sandbox snapshotting requires a configured [files] FileStore to archive session files; refusing to fabricate an unbacked snapshot ID.");
            var tarGz = await ExportWorkspaceTarGzAsync(ct).ConfigureAwait(false);
            var archiveScope = SandboxConventions.ArchiveScope(AgentName, ctx.OrgScope);
            var stored = await ctx.FileStore.PutBytesAsync(archiveScope, tarGz, "application/gzip",
                $"{SandboxConventions.SafeToken(ThreadKey)}.tar.gz", ct).ConfigureAwait(false);
            _lease = _lease with
            {
                State = "snapshotted",
                SnapshotId = stored.Id,
                WorkspaceArchiveFileId = stored.Id,
                WorkspaceArchiveScope = archiveScope,
                LastActiveUtc = DateTimeOffset.UtcNow
            };
            await ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
            return _lease;
        }

        public async Task DestroyAsync(bool purgeWorkspace = false, CancellationToken ct = default)
        {
            RevokeHooks();
            if (purgeWorkspace)
            {
                await provider.PurgeRemoteAcaSessionFilesAsync(SandboxId, ct).ConfigureAwait(false);
                await ctx.LeaseStore.DeleteAsync(AgentName, ThreadKey, ct).ConfigureAwait(false);
            }
            else
            {
                _lease = _lease with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow };
                await ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
            }
        }
        public ValueTask DisposeAsync() { RevokeHooks(); return ValueTask.CompletedTask; }
    }
}

/// <summary>
/// Managed SaaS sandbox adapter supporting Daytona (`backend = "daytona"`) and E2B (`backend = "e2b"`).
/// </summary>
public sealed class RemoteApiSandboxProvider : IAgentSandboxProvider
{
    private readonly string _providerKind;
    private readonly SandboxProviderContext _ctx;
    private readonly string _baseUrl;
    private readonly string? _apiKey;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };
    private readonly ConcurrentDictionary<string, RemoteSandbox> _active = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<SandboxAuditEvent> _audit = new();

    public string BackendName => _providerKind;
    public string BackendDescription => $"{_providerKind} ({_baseUrl})";
    internal Func<string, CancellationToken, Task<IPAddress[]>>? ProxyHostResolver { get; set; }

    public RemoteApiSandboxProvider(string providerKind, SandboxProviderContext ctx)
    {
        _providerKind = providerKind;
        _ctx = ctx;
        var opts = ctx.Binding.Options;
        var envPrefix = providerKind.ToUpperInvariant();
        _baseUrl = (opts?.GetValueOrDefault("api_url")
                    ?? Environment.GetEnvironmentVariable($"{envPrefix}_API_URL")
                    ?? (providerKind == "daytona" ? "https://app.daytona.io/api" : "https://api.e2b.dev")).TrimEnd('/');
        _apiKey = opts?.GetValueOrDefault("api_key") ?? Environment.GetEnvironmentVariable($"{envPrefix}_API_KEY");
    }

    public async Task<SandboxAcquireResult> AcquireAsync(string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct = default)
    {
        CloudSandboxHelpers.ValidateCloudEgressPolicy(_providerKind, _ctx.Binding, profile);
        var existing = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var sandboxId = existing?.SandboxId ?? SandboxConventions.ComputeSandboxId(_providerKind, agentName, threadKey, _ctx.OrgScope);
        bool created = existing is null;
        var hooks = _ctx.AttachRuntimeHooks?.Invoke(profile, agentName, threadKey);
        try
        {
            var mergedEnv = CloudSandboxHelpers.BuildMergedRemoteEnv(profile, _ctx.Binding, hooks, null);
            if (created)
            {
                var payload = await BuildCreatePayloadAsync(sandboxId, existing?.SnapshotId, profile, mergedEnv, ct).ConfigureAwait(false);
                using var req = CreateReq(HttpMethod.Post, "/sandboxes", payload);
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    throw BuildCreateFailureException(resp.StatusCode, body, profile.Egress);
                if (body.TrimStart().StartsWith('{'))
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.GetString() is { } remoteId && !string.IsNullOrWhiteSpace(remoteId))
                        sandboxId = remoteId;
                }
            }
            var readOnlySet = CloudSandboxHelpers.LoadReadOnlyPaths(existing);
            var meta = new Dictionary<string, string>();
            var lease = new SandboxLeaseRef(1, agentName, threadKey, profile.Name,
                SandboxConventions.ComputeProfileHash(profile, _ctx.BaseDirectory),
                _providerKind, sandboxId, _ctx.HostNodeId, "running",
                existing?.SnapshotId, existing?.WorkspaceArchiveFileId, existing?.WorkspaceArchiveScope,
                existing is not null && existing.HostNode != _ctx.HostNodeId ? existing.MigrationCount + 1 : existing?.MigrationCount ?? 0,
                existing?.CreatedAtUtc ?? now, now, meta);
            var sbx = new RemoteSandbox(this, _ctx, profile, readOnlySet, lease, hooks);
            if (!string.IsNullOrWhiteSpace(hooks?.ProxyCaCertificatePem))
            {
                var caRes = await sbx.ExecAsync(new SandboxExecRequest(CloudSandboxHelpers.BuildProvisionProxyCaCmd(hooks.ProxyCaCertificatePem)), ct).ConfigureAwait(false);
                if (caRes.ExitCode != 0)
                    throw new SandboxException(SandboxErrorCode.ProviderError, $"Failed to provision proxy CA bundle in {_providerKind} sandbox: {caRes.Stderr}");
            }
            if (created && profile.SeedFiles is { Count: > 0 })
            {
                await CloudSandboxHelpers.ApplySeedFilesAsync(sbx, _ctx, profile, readOnlySet, ct).ConfigureAwait(false);
                if (readOnlySet.Count > 0)
                {
                    meta["readonlyPaths"] = JsonSerializer.Serialize(readOnlySet.OrderBy(x => x, StringComparer.Ordinal));
                    lease = lease with { Metadata = meta };
                }
            }
            await _ctx.LeaseStore.SaveAsync(lease, ct).ConfigureAwait(false);
            _active.AddOrUpdate($"{agentName}::{threadKey}", sbx, (_, prev) => { prev.RevokeHooks(); return sbx; });
            return new SandboxAcquireResult(sbx, lease, created, false);
        }
        catch
        {
            try { hooks?.Revoke(); } catch { }
            throw;
        }
    }

    private async Task<Dictionary<string, object?>> BuildCreatePayloadAsync(
        string sandboxId,
        string? snapshotId,
        SandboxProfileEntry profile,
        Dictionary<string, string> mergedEnv,
        CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = sandboxId,
            ["image"] = profile.Image ?? "python:3.12-slim",
            ["snapshotId"] = snapshotId,
            ["egress"] = profile.Egress,
            ["allowedHosts"] = profile.AllowedHosts ?? [],
            ["env"] = mergedEnv
        };

        var egress = profile.Egress.Trim().ToLowerInvariant();
        if (string.Equals(_providerKind, "e2b", StringComparison.OrdinalIgnoreCase))
        {
            if (egress == "deny_all")
            {
                payload["network"] = new Dictionary<string, object>
                {
                    ["denyOut"] = new[] { "0.0.0.0/0" }
                };
            }
            else if (egress == "proxy_only"
                && CloudSandboxHelpers.TryGetConfiguredCloudProxyHost(_ctx.Binding, out var proxyHost))
            {
                var allowOut = await CloudSandboxHelpers.ResolveProxyIpv4CidrsAsync(
                    proxyHost, _providerKind, maxEntries: null, ProxyHostResolver, ct).ConfigureAwait(false);
                payload["network"] = new Dictionary<string, object>
                {
                    ["allowOut"] = allowOut,
                    ["denyOut"] = new[] { "0.0.0.0/0" }
                };
            }
        }
        else if (string.Equals(_providerKind, "daytona", StringComparison.OrdinalIgnoreCase))
        {
            if (egress == "deny_all")
            {
                payload["networkBlockAll"] = true;
            }
            else if (egress == "proxy_only"
                && CloudSandboxHelpers.TryGetConfiguredCloudProxyHost(_ctx.Binding, out var proxyHost))
            {
                var cidrs = await CloudSandboxHelpers.ResolveProxyIpv4CidrsAsync(
                    proxyHost, _providerKind, maxEntries: CloudSandboxHelpers.DaytonaMaxAllowListCidrs, ProxyHostResolver, ct).ConfigureAwait(false);
                payload["networkAllowList"] = string.Join(",", cidrs);
                if (mergedEnv.TryGetValue("HTTP_PROXY", out var outboundProxy) && !string.IsNullOrWhiteSpace(outboundProxy))
                {
                    // Daytona's control-plane proxy chains to outboundProxyUrl and does not trust a self-signed
                    // host proxy_tls CA; only pass https:// outboundProxyUrl when backed by proxy_public_url/external_proxy_url.
                    var hasExternalOrPublicUrl = !string.IsNullOrWhiteSpace(_ctx.Binding.Options?.GetValueOrDefault("proxy_public_url"))
                        || !string.IsNullOrWhiteSpace(_ctx.Binding.Options?.GetValueOrDefault("external_proxy_url"));
                    if (!outboundProxy.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || hasExternalOrPublicUrl)
                        payload["outboundProxyUrl"] = outboundProxy;
                }
            }
        }

        return payload;
    }

    private SandboxException BuildCreateFailureException(HttpStatusCode statusCode, string? responseBody, string egress)
    {
        var detail = CloudSandboxHelpers.ExtractProviderErrorMessage(responseBody);
        var suffix = string.IsNullOrWhiteSpace(detail) ? "" : $": {detail}";
        if (string.Equals(_providerKind, "daytona", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(egress, "allow_all", StringComparison.OrdinalIgnoreCase)
            && ((int)statusCode is 400 or 403
                || detail.Contains("network access is restricted", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("cannot be overridden", StringComparison.OrdinalIgnoreCase)))
        {
            return new SandboxException(SandboxErrorCode.ProviderError,
                $"Daytona rejected sandbox creation with egress='{egress}' (HTTP {(int)statusCode}){suffix}. " +
                "Your Daytona organization tier may restrict sandbox-level network allow-lists or overrides (Daytona Tier 3/4 is required for custom networkAllowList/domainAllowList). " +
                "Use a Daytona tier that permits sandbox network overrides, or configure egress='allow_all'.");
        }
        return new SandboxException(SandboxErrorCode.ProviderError,
            $"Failed to create {_providerKind} sandbox (HTTP {(int)statusCode}){suffix}");
    }

    internal HttpRequestMessage CreateReq(HttpMethod method, string path, object? body = null)
    {
        var req = new HttpRequestMessage(method, $"{_baseUrl}{path}");
        if (!string.IsNullOrWhiteSpace(_apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        if (body is not null)
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return req;
    }

    public async Task<SandboxLeaseRef?> SnapshotAsync(string agentName, string threadKey, CancellationToken ct = default)
        => _active.TryGetValue($"{agentName}::{threadKey}", out var sbx)
            ? await sbx.SnapshotAsync(ct).ConfigureAwait(false)
            : await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);

    public async Task<bool> DestroyAsync(string agentName, string threadKey, bool purgeWorkspace = false, CancellationToken ct = default)
    {
        if (_active.TryRemove($"{agentName}::{threadKey}", out var sbx)) { await sbx.DestroyAsync(purgeWorkspace, ct).ConfigureAwait(false); return true; }
        var existing = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (existing is null) return false;
        using var req = CreateReq(HttpMethod.Delete, $"/sandboxes/{Uri.EscapeDataString(existing.SandboxId)}");
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode && resp.StatusCode != System.Net.HttpStatusCode.NotFound)
            throw new SandboxException(SandboxErrorCode.ProviderError, $"Failed to destroy {_providerKind} sandbox '{existing.SandboxId}' (HTTP {(int)resp.StatusCode}).");
        if (purgeWorkspace) await _ctx.LeaseStore.DeleteAsync(agentName, threadKey, ct).ConfigureAwait(false);
        else await _ctx.LeaseStore.SaveAsync(existing with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow }, ct).ConfigureAwait(false);
        return true;
    }

    public Task<int> ReapIdleAsync(TimeSpan idleTtl, bool snapshotOnIdle, CancellationToken ct = default) => Task.FromResult(0);
    public Task<IReadOnlyList<SandboxLeaseRef>> ListLeasesAsync(string? agentName = null, CancellationToken ct = default) => _ctx.LeaseStore.ListAsync(agentName, ct);
    public async Task<IReadOnlyList<SandboxFileEntry>?> ListWorkspaceFilesAsync(string agentName, string threadKey, string relativePath = ".", CancellationToken ct = default)
        => _active.TryGetValue($"{agentName}::{threadKey}", out var sbx) ? await sbx.ListFilesAsync(relativePath, ct).ConfigureAwait(false) : null;
    public async Task<(byte[] Bytes, string FileName)?> ReadWorkspaceFileAsync(string agentName, string threadKey, string relativePath, long maxBytes = 256 * 1024, CancellationToken ct = default)
        => _active.TryGetValue($"{agentName}::{threadKey}", out var sbx) ? (await sbx.ReadFileBytesAsync(relativePath, maxBytes, ct).ConfigureAwait(false), Path.GetFileName(relativePath)) : null;
    public IReadOnlyList<SandboxAuditEvent> GetAuditEvents(string? agentName = null, string? threadKey = null, int limit = 200) => _audit.TakeLast(limit).ToList();
    public bool RevokeActiveIdentity(string agentName, string threadKey) { if (!_active.TryGetValue($"{agentName}::{threadKey}", out var sbx)) return false; sbx.RevokeHooks(); return true; }
    public ValueTask DisposeAsync() { foreach (var s in _active.Values) s.RevokeHooks(); _http.Dispose(); return ValueTask.CompletedTask; }

    private sealed class RemoteSandbox(RemoteApiSandboxProvider provider, SandboxProviderContext ctx, SandboxProfileEntry profile, HashSet<string> readOnlySet, SandboxLeaseRef lease, SandboxRuntimeHooks? hooks) : IAgentSandbox
    {
        private SandboxLeaseRef _lease = lease;
        private SandboxRuntimeHooks? _hooks = hooks;
        public string AgentName => _lease.AgentName;
        public string ThreadKey => _lease.ThreadKey;
        public string ProfileName => _lease.ProfileName;
        public string Backend => _lease.Backend;
        public string SandboxId => _lease.SandboxId;
        public string Workdir => profile.Workdir;
        public SandboxLeaseRef CurrentLease => _lease;
        internal void RevokeHooks() { var h = Interlocked.Exchange(ref _hooks, null); try { h?.Revoke(); } catch { } }

        public async Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            var execDir = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? Workdir
                : SandboxConventions.ResolveJailedPosixPath(Workdir, request.WorkingDirectory).AbsolutePath;
            var mergedEnv = CloudSandboxHelpers.BuildMergedRemoteEnv(profile, ctx.Binding, _hooks, request.ExtraEnv);
            using var req = provider.CreateReq(HttpMethod.Post, $"/sandboxes/{Uri.EscapeDataString(SandboxId)}/exec",
                new { command = request.Command, workdir = execDir, timeoutSec = request.TimeoutSeconds, env = mergedEnv });
            using var resp = await provider._http.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            sw.Stop();
            var r = doc.RootElement;
            return new SandboxExecResult(
                r.TryGetProperty("exitCode", out var ec) ? ec.GetInt32() : 0,
                r.TryGetProperty("stdout", out var so) ? so.GetString() ?? "" : "",
                r.TryGetProperty("stderr", out var se) ? se.GetString() ?? "" : "",
                sw.ElapsedMilliseconds);
        }

        public async Task<IReadOnlyList<SandboxFileEntry>> ListFilesAsync(string relativePath = ".", CancellationToken ct = default)
        {
            var (target, _) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            var r = await ExecAsync(new SandboxExecRequest(CloudSandboxHelpers.BuildJailedListCmd(Workdir, target)), ct).ConfigureAwait(false);
            if (r.ExitCode == 44) throw new SandboxException(SandboxErrorCode.NotFound, $"Directory '{relativePath}' not found.");
            if (r.ExitCode == 45) throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Directory '{relativePath}' escapes workspace.");
            if (r.ExitCode != 0) throw new SandboxException(SandboxErrorCode.ProviderError, r.Stderr);
            return CloudSandboxHelpers.ParseListOutput(r.Stdout, readOnlySet);
        }
        public async Task<byte[]> ReadFileBytesAsync(string relativePath, long maxBytes = 10 * 1024 * 1024, CancellationToken ct = default)
        {
            var (target, _) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            var r = await ExecAsync(new SandboxExecRequest(CloudSandboxHelpers.BuildJailedReadCmd(Workdir, target, maxBytes)), ct).ConfigureAwait(false);
            if (r.ExitCode == 44) throw new SandboxException(SandboxErrorCode.NotFound, $"File '{relativePath}' not found.");
            if (r.ExitCode == 45) throw new SandboxException(SandboxErrorCode.PathJailViolation, $"File '{relativePath}' escapes workspace.");
            if (r.ExitCode == 47) throw new SandboxException(SandboxErrorCode.ProviderError, $"File '{relativePath}' exceeds max {maxBytes} bytes.");
            if (r.ExitCode != 0) throw new SandboxException(SandboxErrorCode.ProviderError, r.Stderr);
            return Convert.FromBase64String(r.Stdout.Trim());
        }
        public async Task<string> ReadFileTextAsync(string relativePath, long maxBytes = 2 * 1024 * 1024, CancellationToken ct = default)
            => Encoding.UTF8.GetString(await ReadFileBytesAsync(relativePath, maxBytes, ct).ConfigureAwait(false));
        public async Task WriteFileBytesAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            CloudSandboxHelpers.CheckNotReadOnly(Workdir, relativePath, readOnlySet);
            var (target, _) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            var r = await ExecAsync(new SandboxExecRequest(CloudSandboxHelpers.BuildJailedWriteCmd(Workdir, target, Convert.ToBase64String(bytes.Span))), ct).ConfigureAwait(false);
            if (r.ExitCode == 45) throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Write '{relativePath}' escapes workspace.");
            if (r.ExitCode != 0) throw new SandboxException(SandboxErrorCode.ProviderError, r.Stderr);
        }
        public Task WriteFileTextAsync(string relativePath, string content, CancellationToken ct = default) => WriteFileBytesAsync(relativePath, Encoding.UTF8.GetBytes(content), ct);
        public async Task<bool> EditFileAsync(string relativePath, string oldText, string newText, CancellationToken ct = default)
        {
            CloudSandboxHelpers.CheckNotReadOnly(Workdir, relativePath, readOnlySet);
            var cur = await ReadFileTextAsync(relativePath, ct: ct).ConfigureAwait(false);
            int idx = cur.IndexOf(oldText, StringComparison.Ordinal);
            if (idx < 0) return false;
            await WriteFileTextAsync(relativePath, cur[..idx] + newText + cur[(idx + oldText.Length)..], ct).ConfigureAwait(false);
            return true;
        }
        public async Task<bool> DeleteFileAsync(string relativePath, CancellationToken ct = default)
        {
            CloudSandboxHelpers.CheckNotReadOnly(Workdir, relativePath, readOnlySet, checkDescendants: true);
            var (target, rel) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            if (rel == ".") throw new SandboxException(SandboxErrorCode.PathJailViolation, "Cannot delete workspace root.");
            var r = await ExecAsync(new SandboxExecRequest(CloudSandboxHelpers.BuildJailedDeleteCmd(Workdir, target)), ct).ConfigureAwait(false);
            if (r.ExitCode == 44) return false;
            if (r.ExitCode == 45) throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Delete '{relativePath}' escapes workspace.");
            return r.ExitCode == 0;
        }
        public async Task<byte[]> ExportWorkspaceTarGzAsync(CancellationToken ct = default)
            => Convert.FromBase64String((await ExecAsync(new SandboxExecRequest($"tar -czf - -C {CloudSandboxHelpers.ShellQuote(Workdir)} . | base64 | tr -d '\\n'"), ct).ConfigureAwait(false)).Stdout.Trim());
        public Task ImportWorkspaceTarGzAsync(ReadOnlyMemory<byte> tarGzBytes, CancellationToken ct = default)
            => ExecAsync(new SandboxExecRequest($"printf '%s' {CloudSandboxHelpers.ShellQuote(Convert.ToBase64String(tarGzBytes.Span))} | base64 -d | tar -xzf - -C {CloudSandboxHelpers.ShellQuote(Workdir)}"), ct);

        public async Task<SandboxLeaseRef> SnapshotAsync(CancellationToken ct = default)
        {
            using var req = provider.CreateReq(HttpMethod.Post, $"/sandboxes/{Uri.EscapeDataString(SandboxId)}/snapshot");
            using var resp = await provider._http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"{provider._providerKind} snapshot failed (HTTP {(int)resp.StatusCode}); refusing to fabricate a snapshot ID.");
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            string? snapId = null;
            if (body.TrimStart().StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("snapshotId", out var s)) snapId = s.GetString();
                else if (doc.RootElement.TryGetProperty("id", out var idEl)) snapId = idEl.GetString();
            }
            if (string.IsNullOrWhiteSpace(snapId))
                throw new SandboxException(SandboxErrorCode.ProviderError, $"{provider._providerKind} snapshot response did not return a snapshotId.");
            _lease = _lease with { State = "snapshotted", SnapshotId = snapId, LastActiveUtc = DateTimeOffset.UtcNow };
            await ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
            return _lease;
        }

        public async Task DestroyAsync(bool purgeWorkspace = false, CancellationToken ct = default)
        {
            RevokeHooks();
            using var req = provider.CreateReq(HttpMethod.Delete, $"/sandboxes/{Uri.EscapeDataString(SandboxId)}");
            using var resp = await provider._http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode && resp.StatusCode != System.Net.HttpStatusCode.NotFound)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"Failed to destroy {provider._providerKind} sandbox '{SandboxId}' (HTTP {(int)resp.StatusCode}).");
            if (purgeWorkspace) await ctx.LeaseStore.DeleteAsync(AgentName, ThreadKey, ct).ConfigureAwait(false);
        }
        public ValueTask DisposeAsync() { RevokeHooks(); return ValueTask.CompletedTask; }
    }
}
