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

    public static IReadOnlyList<string> GetConfiguredCloudFirewallHosts(SandboxBindingEntry binding, SandboxProfileEntry profile)
    {
        var hosts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (TryGetConfiguredCloudProxyHost(binding, out var primaryHost) && seen.Add(primaryHost))
            hosts.Add(primaryHost);

        if (profile.Credentials is { Count: > 0 }
            && binding.Options?.GetValueOrDefault("proxy_host")?.Trim() is { Length: > 0 } rawProxyHost)
        {
            var cleanProxyHost = rawProxyHost.Trim('[', ']');
            if (!IsLoopbackOrUnspecifiedHost(cleanProxyHost) && seen.Add(cleanProxyHost))
                hosts.Add(cleanProxyHost);
        }
        return hosts;
    }

    public static async Task<IReadOnlyList<string>> ResolveProxyIpv4CidrsForHostsAsync(
        IEnumerable<string> hosts,
        string backend,
        int? maxEntries,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver,
        CancellationToken ct)
    {
        var combined = new HashSet<string>(StringComparer.Ordinal);
        foreach (var host in hosts)
        {
            var cidrs = await ResolveProxyIpv4CidrsAsync(host, backend, maxEntries: null, resolver, ct).ConfigureAwait(false);
            foreach (var c in cidrs)
                combined.Add(c);
        }
        var ordered = combined.OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (maxEntries is int max && ordered.Count > max)
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Cloud sandbox backend '{backend}' resolved {ordered.Count} IPv4 addresses across configured proxy/gateway hosts, exceeding the provider allow-list limit of {max} CIDR entries.");
        return ordered;
    }

    public static bool HasCloudIdentity(SandboxProfileEntry profile)
        => profile.CloudIdentity is not null
           && (!string.IsNullOrWhiteSpace(profile.CloudIdentity.AwsRoleArn)
               || !string.IsNullOrWhiteSpace(profile.CloudIdentity.AzureManagedIdentityClientId)
               || !string.IsNullOrWhiteSpace(profile.CloudIdentity.GcpServiceAccount));

    public static string ComputeRuntimePolicyHash(SandboxProfileEntry profile)
    {
        var sb = new StringBuilder();
        sb.Append("v1|eg=").Append(profile.Egress.Trim().ToLowerInvariant());
        if (profile.AllowedHosts is { Count: > 0 })
        {
            sb.Append("|ah=").Append(string.Join(",",
                profile.AllowedHosts.Select(h => h.Trim().ToLowerInvariant()).OrderBy(h => h, StringComparer.Ordinal)));
        }
        if (profile.Credentials is { Count: > 0 })
        {
            var creds = profile.Credentials
                .Select(c =>
                {
                    var hosts = string.Join(",", (c.Hosts ?? []).Select(h => h.Trim().ToLowerInvariant()).OrderBy(h => h, StringComparer.Ordinal));
                    return $"{c.Name.Trim().ToLowerInvariant()}|{hosts}|{c.Header.Trim().ToLowerInvariant()}|{c.Scheme.Trim()}|{c.SecretEnv?.Trim() ?? ""}";
                })
                .OrderBy(s => s, StringComparer.Ordinal);
            sb.Append("|creds=").Append(string.Join(";", creds));
        }
        if (profile.CloudIdentity is { } cid)
        {
            sb.Append("|cid=")
              .Append(cid.AwsRoleArn?.Trim() ?? "").Append('|')
              .Append(cid.AwsRegion?.Trim() ?? "").Append('|')
              .Append(cid.AzureManagedIdentityClientId?.Trim() ?? "").Append('|')
              .Append(cid.GcpServiceAccount?.Trim() ?? "").Append('|')
              .Append(cid.TokenTtlSeconds);
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant()[..24];
    }

    public static string ComputeNetworkPolicyHash(
        string backend,
        string egress,
        IEnumerable<string> allowList,
        IEnumerable<string> denyList)
    {
        var normEgress = egress.Trim().ToLowerInvariant();
        var allowStr = string.Join(",", allowList.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        var denyStr = string.Join(",", denyList.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        var raw = $"v1|backend={backend.Trim().ToLowerInvariant()}|egress={normEgress}|allow={allowStr}|deny={denyStr}";
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant()[..24];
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

    public static bool IsTimeoutMessage(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Contains("timed out", StringComparison.OrdinalIgnoreCase)
               || text.Contains("deadline exceeded", StringComparison.OrdinalIgnoreCase)
               || text.Contains("execution timeout", StringComparison.OrdinalIgnoreCase)
               || text.Contains("command timeout", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Temporarily makes existing seed destination targets writable during trusted provisioning
    /// (for example when restoring from a snapshot that already contains <c>chmod a-w</c> seeds).
    /// </summary>
    public static async Task PrepareSeedTargetsWritableAsync(
        IAgentSandbox sandbox,
        SandboxProviderContext ctx,
        SandboxProfileEntry profile,
        CancellationToken ct)
    {
        if (profile.SeedFiles is null || profile.SeedFiles.Count == 0) return;
        var targets = new HashSet<string>(StringComparer.Ordinal);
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
                        targets.Add(SandboxConventions.ResolveJailedPosixPath(profile.Workdir, relOut).AbsolutePath);
                    }
                }
                else if (File.Exists(srcFull))
                {
                    var relOut = destRel == "." ? Path.GetFileName(srcFull) : destRel;
                    targets.Add(SandboxConventions.ResolveJailedPosixPath(profile.Workdir, relOut).AbsolutePath);
                }
            }
            else if (!string.IsNullOrWhiteSpace(sf.FileStoreScope) && !string.IsNullOrWhiteSpace(sf.FileId) && destRel != ".")
            {
                targets.Add(SandboxConventions.ResolveJailedPosixPath(profile.Workdir, destRel).AbsolutePath);
            }
        }
        if (targets.Count == 0) return;
        var quoted = targets.OrderBy(p => p, StringComparer.Ordinal).Select(ShellQuote);
        var cmd = $"for p in {string.Join(" ", quoted)}; do [ -e \"$p\" ] && chmod u+w \"$p\" 2>/dev/null || true; done";
        await sandbox.ExecAsync(new SandboxExecRequest(cmd, TimeoutSeconds: 30), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Best-effort <c>chmod a-w</c> on read-only seed files inside remote sandboxes to deter accidental overwrites.
    /// Strict read-only enforcement for remote backends is guaranteed at the sandbox file-tools layer
    /// (<c>WriteFileBytesAsync</c>, <c>EditFileAsync</c>, <c>DeleteFileAsync</c>); shell commands running as the
    /// file owner can still change permissions or replace files in writable parent directories.
    /// </summary>
    public static async Task EnforceReadOnlySeedFilesAsync(
        IAgentSandbox sandbox,
        string workdir,
        IReadOnlyCollection<string> readOnlyPaths,
        CancellationToken ct)
    {
        if (readOnlyPaths.Count == 0) return;
        var quotedPaths = readOnlyPaths
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(rel => ShellQuote(SandboxConventions.ResolveJailedPosixPath(workdir, rel).AbsolutePath))
            .ToList();
        var cmd = $"chmod a-w {string.Join(" ", quotedPaths)}";
        var res = await sandbox.ExecAsync(new SandboxExecRequest(cmd, TimeoutSeconds: 30), ct).ConfigureAwait(false);
        if (res.ExitCode != 0)
        {
            var detail = !string.IsNullOrWhiteSpace(res.Stderr) ? res.Stderr : res.Stdout;
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Failed to apply read-only permissions on seed files: {detail}");
        }
    }

    public static string BuildDaytonaDockerfile(string image, string workdir)
    {
        var cleanImage = image.Trim();
        var cleanWorkdir = string.IsNullOrWhiteSpace(workdir) ? "/workspace" : workdir.Trim();
        if (cleanImage.IndexOfAny(['\r', '\n']) >= 0)
            throw new SandboxException(SandboxErrorCode.ProviderError, "Sandbox profile 'image' must not contain newline characters.");
        if (cleanWorkdir.IndexOfAny(['\r', '\n']) >= 0)
            throw new SandboxException(SandboxErrorCode.ProviderError, "Sandbox profile 'workdir' must not contain newline characters.");
        var qDir = ShellQuote(cleanWorkdir);
        return $"FROM {cleanImage}\nRUN mkdir -p {qDir} && chmod 777 {qDir}\nWORKDIR {cleanWorkdir}\n";
    }
}

/// <summary>
/// Token acquisition callback for <see cref="AzureAcaSandboxProvider"/> (returns a Bearer token and its UTC expiration).
/// </summary>
public delegate Task<(string AccessToken, DateTimeOffset ExpiresOnUtc)> AcaTokenAcquirer(
    string scope,
    string? managedIdentityClientId,
    CancellationToken ct);

/// <summary>
/// Azure Container Apps Sandboxes (`Microsoft.App/SandboxGroups`) &amp; Dynamic Sessions provider (`backend = "aca_sandbox"`).
/// Supports live ACA Dynamic Sessions `Shell` (`2025-02-02-preview`, `POST /executions`) and `PythonLTS`/code
/// (`2024-02-02-preview`, `POST /code/execute`) pools, Entra ID / Managed Identity Bearer auth for
/// `https://dynamicsessions.io/.default`, and version-aware file operations under `/mnt/data`.
/// </summary>
public sealed class AzureAcaSandboxProvider : IAgentSandboxProvider
{
    public const string DefaultAuthScope = "https://dynamicsessions.io/.default";
    public const string DefaultShellApiVersion = "2025-02-02-preview";
    public const string DefaultCodeApiVersion = "2024-02-02-preview";
    public const string DefaultSessionWorkdir = "/mnt/data";

    private static readonly TimeSpan TokenRefreshBuffer = TimeSpan.FromMinutes(5);
    private static volatile AcaTokenAcquirer? s_defaultTokenAcquirer;

    private readonly SandboxProviderContext _ctx;
    private readonly string _endpoint;
    private readonly string? _apiKey;
    private readonly string _poolType;
    private readonly bool _isCodePool;
    private readonly string _apiVersion;
    private readonly bool _isV2025OrNewerApi;
    private readonly string _authScope;
    private readonly string? _managedIdentityClientId;
    private readonly string _defaultWorkdir;
    private readonly HttpClient _http;
    private readonly AcaTokenAcquirer? _tokenAcquirer;
    private readonly bool _useDefaultTokenAcquirer;
    private readonly Func<string, string?> _getEnv;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _cachedAccessToken;
    private DateTimeOffset _cachedTokenExpiry = DateTimeOffset.MinValue;
    private readonly ConcurrentDictionary<string, AcaSandbox> _active = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<SandboxAuditEvent> _audit = new();

    public string BackendName => "aca_sandbox";
    public string BackendDescription => $"aca_sandbox ({_endpoint})";
    internal string ApiVersion => _apiVersion;
    internal bool IsCodePool => _isCodePool;
    internal bool IsV2025OrNewerApi => _isV2025OrNewerApi;

    /// <summary>
    /// Registers a process-wide Entra ID token acquirer (e.g. backed by <c>Azure.Identity.DefaultAzureCredential</c>
    /// from <c>AutoOrg.Runtime.Foundry</c>) while keeping <c>AutoOrg.Runtime</c> zero-dependency.
    /// </summary>
    public static void RegisterDefaultTokenAcquirer(AcaTokenAcquirer acquirer)
        => s_defaultTokenAcquirer = acquirer;

    public AzureAcaSandboxProvider(SandboxProviderContext ctx)
        : this(ctx, httpHandler: null, tokenAcquirer: null, getEnv: null)
    {
    }

    internal AzureAcaSandboxProvider(
        SandboxProviderContext ctx,
        HttpMessageHandler? httpHandler,
        AcaTokenAcquirer? tokenAcquirer = null,
        Func<string, string?>? getEnv = null,
        bool useDefaultTokenAcquirer = true)
    {
        _ctx = ctx;
        _getEnv = getEnv ?? Environment.GetEnvironmentVariable;
        _tokenAcquirer = tokenAcquirer;
        _useDefaultTokenAcquirer = useDefaultTokenAcquirer;
        _http = httpHandler is not null
            ? new HttpClient(httpHandler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(120) }
            : new HttpClient { Timeout = TimeSpan.FromSeconds(120) };

        var opts = ctx.Binding.Options;
        _endpoint = (opts?.GetValueOrDefault("pool_management_endpoint")
                     ?? opts?.GetValueOrDefault("endpoint")
                     ?? _getEnv("AZURE_ACA_SANDBOX_ENDPOINT")
                     ?? "").TrimEnd('/');
        _apiKey = FirstNonEmpty(opts?.GetValueOrDefault("api_key"), _getEnv("AZURE_ACA_SANDBOX_KEY"));
        _poolType = (FirstNonEmpty(opts?.GetValueOrDefault("pool_type"), opts?.GetValueOrDefault("container_type")) ?? "shell")
            .Trim()
            .ToLowerInvariant();
        _isCodePool = _poolType is "python" or "pythonlts" or "code" or "codeinterpreter" or "code_interpreter";
        _apiVersion = FirstNonEmpty(opts?.GetValueOrDefault("api_version"))
            ?? (_isCodePool ? DefaultCodeApiVersion : DefaultShellApiVersion);
        _isV2025OrNewerApi = IsApiVersionAtLeast2025(_apiVersion);
        _authScope = FirstNonEmpty(opts?.GetValueOrDefault("auth_scope")) ?? DefaultAuthScope;
        _managedIdentityClientId = FirstNonEmpty(opts?.GetValueOrDefault("managed_identity_client_id"), _getEnv("AZURE_CLIENT_ID"));
        _defaultWorkdir = FirstNonEmpty(opts?.GetValueOrDefault("workdir")) ?? DefaultSessionWorkdir;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
            if (!string.IsNullOrWhiteSpace(v))
                return v.Trim();
        return null;
    }

    internal static bool IsApiVersionAtLeast2025(string apiVersion)
        => apiVersion.Length >= 4
           && int.TryParse(apiVersion.AsSpan(0, 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out var year)
           && year >= 2025;

    private static string ScopeToResource(string scope)
    {
        var s = scope.Trim();
        if (s.EndsWith("/.default", StringComparison.OrdinalIgnoreCase))
            return s[..^"/.default".Length];
        return s.TrimEnd('/');
    }

    internal SandboxProfileEntry ResolveEffectiveProfile(SandboxProfileEntry profile)
    {
        var raw = (profile.Workdir ?? "").Trim();
        var effectiveWorkdir = (string.IsNullOrEmpty(raw) || string.Equals(raw, "/workspace", StringComparison.Ordinal))
            ? _defaultWorkdir
            : raw;
        if (string.Equals(profile.Workdir, effectiveWorkdir, StringComparison.Ordinal))
            return profile;

        IReadOnlyList<SandboxSeedFileEntry>? remappedSeeds = profile.SeedFiles;
        if (profile.SeedFiles is { Count: > 0 } && (string.IsNullOrEmpty(raw) || string.Equals(raw, "/workspace", StringComparison.Ordinal)))
        {
            var list = new List<SandboxSeedFileEntry>(profile.SeedFiles.Count);
            foreach (var sf in profile.SeedFiles)
            {
                var dest = (sf.DestinationPath ?? "").Replace('\\', '/').Trim();
                if (string.Equals(dest, "/workspace", StringComparison.Ordinal))
                    list.Add(sf with { DestinationPath = effectiveWorkdir });
                else if (dest.StartsWith("/workspace/", StringComparison.Ordinal))
                    list.Add(sf with { DestinationPath = $"{effectiveWorkdir}/{dest["/workspace/".Length..]}" });
                else
                    list.Add(sf);
            }
            remappedSeeds = list;
        }

        return profile with { Workdir = effectiveWorkdir, SeedFiles = remappedSeeds };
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

        var effectiveProfile = ResolveEffectiveProfile(profile);

        var readOnlySet = CloudSandboxHelpers.LoadReadOnlyPaths(existing);
        var hooks = _ctx.AttachRuntimeHooks?.Invoke(effectiveProfile, agentName, threadKey);
        try
        {
            var meta = new Dictionary<string, string>
            {
                ["endpoint"] = _endpoint,
                ["identifier"] = sandboxId,
                ["poolType"] = _poolType,
                ["apiVersion"] = _apiVersion
            };
            var lease = new SandboxLeaseRef(
                SchemaVersion: 1,
                AgentName: agentName,
                ThreadKey: threadKey,
                ProfileName: effectiveProfile.Name,
                ProfileHash: SandboxConventions.ComputeProfileHash(effectiveProfile, _ctx.BaseDirectory),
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

            var sbx = new AcaSandbox(this, _ctx, effectiveProfile, readOnlySet, lease, hooks);
            if (created && effectiveProfile.SeedFiles is { Count: > 0 })
            {
                await CloudSandboxHelpers.ApplySeedFilesAsync(sbx, _ctx, effectiveProfile, readOnlySet, ct).ConfigureAwait(false);
                if (readOnlySet.Count > 0)
                {
                    meta["readonlyPaths"] = JsonSerializer.Serialize(readOnlySet.OrderBy(x => x, StringComparer.Ordinal));
                    lease = lease with { Metadata = meta };
                }
            }

            await _ctx.LeaseStore.SaveAsync(lease, ct).ConfigureAwait(false);
            _active.AddOrUpdate($"{agentName}::{threadKey}", sbx, (_, prev) => { prev.RevokeHooks(); return sbx; });
            RecordAudit("lifecycle", agentName, threadKey, $"Acquired ACA Sandbox '{sandboxId}' on {_endpoint} (pool={_poolType}, api={_apiVersion}).");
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

    internal string BuildUrl(string pathAndQuery)
    {
        var sep = pathAndQuery.Contains('?') ? "&" : "?";
        return $"{_endpoint}{pathAndQuery}{sep}api-version={Uri.EscapeDataString(_apiVersion)}";
    }

    internal async Task<string> GetBearerTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_apiKey))
            return _apiKey;

        if (!forceRefresh && _cachedAccessToken is { Length: > 0 } cached && DateTimeOffset.UtcNow < _cachedTokenExpiry - TokenRefreshBuffer)
            return cached;

        await _tokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && _cachedAccessToken is { Length: > 0 } again && DateTimeOffset.UtcNow < _cachedTokenExpiry - TokenRefreshBuffer)
                return again;

            if (forceRefresh)
            {
                _cachedAccessToken = null;
                _cachedTokenExpiry = DateTimeOffset.MinValue;
            }

            var acquirer = _tokenAcquirer ?? (_useDefaultTokenAcquirer ? s_defaultTokenAcquirer : null);
            var (token, expiresOn) = acquirer is not null
                ? await acquirer(_authScope, _managedIdentityClientId, ct).ConfigureAwait(false)
                : await AcquireEntraTokenBuiltInAsync(ct).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(token))
                throw new SandboxException(SandboxErrorCode.ProviderError, $"Entra ID token acquirer returned an empty access token for scope '{_authScope}'.");

            _cachedAccessToken = token;
            _cachedTokenExpiry = expiresOn;
            return token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<(string AccessToken, DateTimeOffset ExpiresOnUtc)> AcquireEntraTokenBuiltInAsync(CancellationToken ct)
    {
        var resource = ScopeToResource(_authScope);
        var errors = new List<string>();

        // 1. Azure Container Apps / App Service Managed Identity (IDENTITY_ENDPOINT + IDENTITY_HEADER)
        var identityEndpoint = _getEnv("IDENTITY_ENDPOINT");
        var identityHeader = _getEnv("IDENTITY_HEADER");
        if (!string.IsNullOrWhiteSpace(identityEndpoint) && !string.IsNullOrWhiteSpace(identityHeader))
        {
            try
            {
                var sep = identityEndpoint.Contains('?') ? "&" : "?";
                var url = $"{identityEndpoint}{sep}api-version=2019-08-01&resource={Uri.EscapeDataString(resource)}";
                if (!string.IsNullOrWhiteSpace(_managedIdentityClientId))
                    url += $"&client_id={Uri.EscapeDataString(_managedIdentityClientId)}";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("X-IDENTITY-HEADER", identityHeader);
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                return ParseOAuthTokenResponse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"IDENTITY_ENDPOINT: {ex.Message}");
            }
        }

        // 2. Service Principal (AZURE_TENANT_ID + AZURE_CLIENT_ID + AZURE_CLIENT_SECRET)
        var tenantId = _getEnv("AZURE_TENANT_ID");
        var clientId = _getEnv("AZURE_CLIENT_ID");
        var clientSecret = _getEnv("AZURE_CLIENT_SECRET");
        var authority = (_getEnv("AZURE_AUTHORITY_HOST") ?? "https://login.microsoftonline.com").TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(tenantId) && !string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(clientSecret))
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{authority}/{Uri.EscapeDataString(tenantId)}/oauth2/v2.0/token")
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["grant_type"] = "client_credentials",
                        ["client_id"] = clientId,
                        ["client_secret"] = clientSecret,
                        ["scope"] = _authScope
                    })
                };
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                return ParseOAuthTokenResponse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"ServicePrincipal: {ex.Message}");
            }
        }

        // 3. Azure Workload Identity (AZURE_FEDERATED_TOKEN_FILE + AZURE_TENANT_ID + AZURE_CLIENT_ID)
        var fedFile = _getEnv("AZURE_FEDERATED_TOKEN_FILE");
        if (!string.IsNullOrWhiteSpace(fedFile) && !string.IsNullOrWhiteSpace(tenantId) && !string.IsNullOrWhiteSpace(clientId) && File.Exists(fedFile))
        {
            try
            {
                var assertion = (await File.ReadAllTextAsync(fedFile, ct).ConfigureAwait(false)).Trim();
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{authority}/{Uri.EscapeDataString(tenantId)}/oauth2/v2.0/token")
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["grant_type"] = "client_credentials",
                        ["client_id"] = clientId,
                        ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                        ["client_assertion"] = assertion,
                        ["scope"] = _authScope
                    })
                };
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                return ParseOAuthTokenResponse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"WorkloadIdentity: {ex.Message}");
            }
        }

        // 4. Azure VM IMDS
        try
        {
            var imdsUrl = $"http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource={Uri.EscapeDataString(resource)}";
            if (!string.IsNullOrWhiteSpace(_managedIdentityClientId))
                imdsUrl += $"&client_id={Uri.EscapeDataString(_managedIdentityClientId)}";
            using var imdsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            imdsCts.CancelAfter(TimeSpan.FromSeconds(2));
            using var req = new HttpRequestMessage(HttpMethod.Get, imdsUrl);
            req.Headers.TryAddWithoutValidation("Metadata", "true");
            using var resp = await _http.SendAsync(req, imdsCts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            return ParseOAuthTokenResponse(await resp.Content.ReadAsStringAsync(imdsCts.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            errors.Add($"IMDS: {ex.Message}");
        }

        // 5. Azure CLI local-dev fallback
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "az.cmd" : "az",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("account");
            psi.ArgumentList.Add("get-access-token");
            psi.ArgumentList.Add("--resource");
            psi.ArgumentList.Add(resource);
            psi.ArgumentList.Add("--output");
            psi.ArgumentList.Add("json");
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start 'az' CLI.");
            using var cliCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cliCts.CancelAfter(TimeSpan.FromSeconds(15));
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cliCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(cliCts.Token);
            await proc.WaitForExitAsync(cliCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout))
                return ParseOAuthTokenResponse(stdout);
            errors.Add($"az CLI (exit {proc.ExitCode}): {stderr.Trim()}");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            errors.Add($"az CLI: {ex.Message}");
        }

        throw new SandboxException(
            SandboxErrorCode.ProviderError,
            $"Failed to acquire Entra ID token for ACA Dynamic Sessions scope '{_authScope}'. " +
            "Configure Managed Identity, Service Principal env vars, Azure CLI ('az login'), register DefaultAzureCredential via FoundryModelDriver.Register(), or set [sandboxes].api_key / AZURE_ACA_SANDBOX_KEY. " +
            $"Attempts: {string.Join("; ", errors)}");
    }

    internal static (string AccessToken, DateTimeOffset ExpiresOnUtc) ParseOAuthTokenResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var token = (root.TryGetProperty("access_token", out var at) ? at.GetString() : null)
                    ?? (root.TryGetProperty("accessToken", out var at2) ? at2.GetString() : null)
                    ?? "";
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("Token response did not contain 'access_token' or 'accessToken'.");

        DateTimeOffset expiresOn = DateTimeOffset.UtcNow.AddMinutes(45);
        if (TryReadExpiry(root, "expires_on", out var parsed)
            || TryReadExpiry(root, "expiresOn", out parsed))
        {
            expiresOn = parsed;
        }
        else if (root.TryGetProperty("expires_in", out var ei))
        {
            if (ei.ValueKind == JsonValueKind.Number && ei.TryGetInt64(out var secs))
                expiresOn = DateTimeOffset.UtcNow.AddSeconds(secs);
            else if (ei.ValueKind == JsonValueKind.String && long.TryParse(ei.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var secsStr))
                expiresOn = DateTimeOffset.UtcNow.AddSeconds(secsStr);
        }
        return (token, expiresOn);
    }

    private static bool TryReadExpiry(JsonElement root, string propName, out DateTimeOffset expiresOn)
    {
        expiresOn = default;
        if (!root.TryGetProperty(propName, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var unixNum))
        {
            expiresOn = DateTimeOffset.FromUnixTimeSeconds(unixNum);
            return true;
        }
        if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } str)
        {
            if (long.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixStr))
            {
                expiresOn = DateTimeOffset.FromUnixTimeSeconds(unixStr);
                return true;
            }
            if (DateTimeOffset.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dto))
            {
                expiresOn = dto.ToUniversalTime();
                return true;
            }
        }
        return false;
    }

    internal async Task<HttpResponseMessage> SendAuthenticatedAsync(
        Func<HttpRequestMessage> createRequest,
        CancellationToken ct,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead)
    {
        async Task<HttpResponseMessage> SendOnceAsync(bool forceRefresh)
        {
            using var req = createRequest();
            var token = await GetBearerTokenAsync(forceRefresh, ct).ConfigureAwait(false);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (!string.IsNullOrWhiteSpace(_apiKey))
                req.Headers.TryAddWithoutValidation("x-ms-apikey", _apiKey);
            return await _http.SendAsync(req, completionOption, ct).ConfigureAwait(false);
        }

        var resp = await SendOnceAsync(forceRefresh: false).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized && string.IsNullOrWhiteSpace(_apiKey))
        {
            resp.Dispose();
            resp = await SendOnceAsync(forceRefresh: true).ConfigureAwait(false);
        }
        return resp;
    }

    internal static (string? Dir, string Name) SplitAcaPath(string rel)
    {
        var idx = rel.LastIndexOf('/');
        return idx < 0 ? (null, rel) : (rel[..idx], rel[(idx + 1)..]);
    }

    internal static string EscapePathSegments(string rel)
        => string.Join("/", rel.Split('/').Select(Uri.EscapeDataString));

    internal string BuildUploadPathAndQuery(string sandboxId, string rel)
    {
        var idEsc = Uri.EscapeDataString(sandboxId);
        if (!_isV2025OrNewerApi)
            return $"/files/upload?identifier={idEsc}";
        var (dir, _) = SplitAcaPath(rel);
        return dir is not null
            ? $"/files?identifier={idEsc}&path={Uri.EscapeDataString(dir)}"
            : $"/files?identifier={idEsc}";
    }

    internal string BuildDownloadPathAndQuery(string sandboxId, string rel)
    {
        var idEsc = Uri.EscapeDataString(sandboxId);
        if (!_isV2025OrNewerApi)
            return $"/files/content/{EscapePathSegments(rel)}?identifier={idEsc}";
        var (dir, name) = SplitAcaPath(rel);
        return dir is not null
            ? $"/files/{Uri.EscapeDataString(name)}/content?identifier={idEsc}&path={Uri.EscapeDataString(dir)}"
            : $"/files/{Uri.EscapeDataString(name)}/content?identifier={idEsc}";
    }

    internal string BuildDeletePathAndQuery(string sandboxId, string rel)
    {
        var idEsc = Uri.EscapeDataString(sandboxId);
        if (!_isV2025OrNewerApi)
            return $"/files/{EscapePathSegments(rel)}?identifier={idEsc}";
        var (dir, name) = SplitAcaPath(rel);
        return dir is not null
            ? $"/files/{Uri.EscapeDataString(name)}?identifier={idEsc}&path={Uri.EscapeDataString(dir)}"
            : $"/files/{Uri.EscapeDataString(name)}?identifier={idEsc}";
    }

    internal string BuildListPathAndQuery(string sandboxId, string rel)
    {
        var idEsc = Uri.EscapeDataString(sandboxId);
        if (_isV2025OrNewerApi && rel != ".")
            return $"/files?identifier={idEsc}&path={Uri.EscapeDataString(rel)}";
        return $"/files?identifier={idEsc}";
    }

    internal static IReadOnlyList<SandboxFileEntry> ParseFileListResponse(
        JsonElement root,
        string requestedRel,
        bool isV2025Api,
        HashSet<string> readOnlySet)
    {
        var list = new List<SandboxFileEntry>();
        if (!root.TryGetProperty("value", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var item in arr.EnumerateArray())
        {
            var p = item.TryGetProperty("properties", out var pr) && pr.ValueKind == JsonValueKind.Object ? pr : item;
            var rawName = (p.TryGetProperty("filename", out var fnEl) ? fnEl.GetString() : null)
                          ?? (p.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null)
                          ?? "";
            rawName = rawName.TrimStart('/');
            if (string.IsNullOrWhiteSpace(rawName)) continue;

            var fullPath = (isV2025Api && requestedRel != "." && !rawName.Contains('/'))
                ? $"{requestedRel}/{rawName}"
                : rawName;

            if (!isV2025Api && requestedRel != ".")
            {
                if (!string.Equals(fullPath, requestedRel, StringComparison.Ordinal)
                    && !fullPath.StartsWith(requestedRel + "/", StringComparison.Ordinal))
                    continue;
            }

            bool isDir = p.TryGetProperty("type", out var typeEl)
                && string.Equals(typeEl.GetString(), "directory", StringComparison.OrdinalIgnoreCase);

            long size = 0;
            if (p.TryGetProperty("size", out var szEl) && szEl.ValueKind == JsonValueKind.Number)
                size = szEl.GetInt64();
            else if (p.TryGetProperty("sizeInBytes", out var szbEl) && szbEl.ValueKind == JsonValueKind.Number)
                size = szbEl.GetInt64();

            var modified = DateTimeOffset.UtcNow;
            var modStr = (p.TryGetProperty("lastModifiedAt", out var lm1) ? lm1.GetString() : null)
                         ?? (p.TryGetProperty("lastModifiedTime", out var lm2) ? lm2.GetString() : null);
            if (!string.IsNullOrWhiteSpace(modStr) && DateTimeOffset.TryParse(modStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedMod))
                modified = parsedMod.ToUniversalTime();

            list.Add(new SandboxFileEntry(fullPath, isDir, isDir ? 0 : size, modified, readOnlySet.Contains(fullPath)));
        }
        return list;
    }

    internal static SandboxExecResult ParseExecResponse(JsonElement root, long fallbackDurationMs)
    {
        JsonElement? resultObj = root.TryGetProperty("result", out var rEl) && rEl.ValueKind == JsonValueKind.Object ? rEl : null;
        JsonElement? propsObj = root.TryGetProperty("properties", out var pEl) && pEl.ValueKind == JsonValueKind.Object ? pEl : null;

        string stdout = TryGetString(resultObj, "stdout")
                        ?? TryGetString(propsObj, "stdout")
                        ?? TryGetString(root, "stdout")
                        ?? "";
        string stderr = TryGetString(resultObj, "stderr")
                        ?? TryGetString(propsObj, "stderr")
                        ?? TryGetString(root, "stderr")
                        ?? "";

        long durationMs = TryGetInt64(resultObj, "executionTimeInMilliseconds")
                          ?? TryGetInt64(propsObj, "executionTimeInMilliseconds")
                          ?? TryGetInt64(root, "executionTimeInMilliseconds")
                          ?? fallbackDurationMs;

        bool timedOut = false;
        int exitCode = 0;
        if (TryGetExitCodeValue(resultObj, "exitCode", out var ec, out _)
            || TryGetExitCodeValue(propsObj, "exitCode", out ec, out _)
            || TryGetExitCodeValue(root, "exitCode", out ec, out _)
            || TryGetExitCodeValue(root, "status", out ec, out timedOut)
            || TryGetExitCodeValue(propsObj, "status", out ec, out timedOut)
            || TryGetExitCodeValue(resultObj, "status", out ec, out timedOut))
        {
            exitCode = ec;
        }

        return new SandboxExecResult(exitCode, stdout, stderr, durationMs, timedOut);
    }

    private static string? TryGetString(JsonElement? obj, string name)
        => obj is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static long? TryGetInt64(JsonElement? obj, string name)
    {
        if (obj is not { ValueKind: JsonValueKind.Object } o || !o.TryGetProperty(name, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var n)) return n;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d)) return (long)d;
        return null;
    }

    private static bool TryGetExitCodeValue(JsonElement? obj, string name, out int exitCode, out bool timedOut)
    {
        exitCode = 0;
        timedOut = false;
        if (obj is not { ValueKind: JsonValueKind.Object } o || !o.TryGetProperty(name, out var el))
            return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var num))
        {
            exitCode = num;
            return true;
        }
        if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } s)
        {
            var trimmed = s.Trim();
            if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                exitCode = parsed;
                return true;
            }
            if (string.Equals(trimmed, "Succeeded", StringComparison.OrdinalIgnoreCase))
            {
                exitCode = 0;
                return true;
            }
            if (string.Equals(trimmed, "TimedOut", StringComparison.OrdinalIgnoreCase))
            {
                exitCode = 124;
                timedOut = true;
                return true;
            }
            if (string.Equals(trimmed, "Failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "Error", StringComparison.OrdinalIgnoreCase))
            {
                exitCode = 1;
                return true;
            }
        }
        return false;
    }

    internal static bool IsPosixIdentifier(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (!(char.IsAsciiLetter(name[0]) || name[0] == '_')) return false;
        for (int i = 1; i < name.Length; i++)
            if (!(char.IsAsciiLetterOrDigit(name[i]) || name[i] == '_')) return false;
        return true;
    }

    internal async Task<List<SandboxFileEntry>> ListAllRegularFilesRecursiveAsync(string sandboxId, HashSet<string> readOnlySet, CancellationToken ct)
    {
        var files = new List<SandboxFileEntry>();
        var queue = new Queue<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { "." };
        queue.Enqueue(".");

        while (queue.Count > 0)
        {
            var dir = queue.Dequeue();
            var listUrl = BuildUrl(BuildListPathAndQuery(sandboxId, dir));
            using var listResp = await SendAuthenticatedAsync(() => new HttpRequestMessage(HttpMethod.Get, listUrl), ct).ConfigureAwait(false);
            listResp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var entries = ParseFileListResponse(doc.RootElement, dir, _isV2025OrNewerApi, readOnlySet);
            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Path)) continue;
                if (entry.IsDirectory)
                {
                    if (_isV2025OrNewerApi && visited.Add(entry.Path))
                        queue.Enqueue(entry.Path);
                }
                else
                {
                    files.Add(entry);
                }
            }
        }
        return files;
    }

    internal async Task PurgeRemoteAcaSessionFilesAsync(string sandboxId, CancellationToken ct)
    {
        var files = await ListAllRegularFilesRecursiveAsync(sandboxId, new HashSet<string>(StringComparer.Ordinal), ct).ConfigureAwait(false);
        foreach (var entry in files)
        {
            var delUrl = BuildUrl(BuildDeletePathAndQuery(sandboxId, entry.Path));
            using var delResp = await SendAuthenticatedAsync(() => new HttpRequestMessage(HttpMethod.Delete, delUrl), ct).ConfigureAwait(false);
            if (!delResp.IsSuccessStatusCode && delResp.StatusCode != System.Net.HttpStatusCode.NotFound)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"Failed to purge ACA session file '{entry.Path}' (HTTP {(int)delResp.StatusCode}).");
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
    public ValueTask DisposeAsync() { foreach (var s in _active.Values) s.RevokeHooks(); _http.Dispose(); _tokenLock.Dispose(); return ValueTask.CompletedTask; }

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
            string url;
            string payloadJson;

            if (!provider._isCodePool)
            {
                var sb = new StringBuilder();
                if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
                {
                    var (execDir, _) = SandboxConventions.ResolveJailedPosixPath(Workdir, request.WorkingDirectory);
                    sb.Append("cd ").Append(CloudSandboxHelpers.ShellQuote(execDir)).Append(" || exit $?; ");
                }
                else if (!string.Equals(Workdir, DefaultSessionWorkdir, StringComparison.Ordinal))
                {
                    sb.Append("cd ").Append(CloudSandboxHelpers.ShellQuote(Workdir)).Append(" || exit $?; ");
                }

                foreach (var (ek, ev) in mergedEnv)
                {
                    if (IsPosixIdentifier(ek))
                        sb.Append("export ").Append(ek).Append('=').Append(CloudSandboxHelpers.ShellQuote(ev)).Append("; ");
                }
                sb.Append(request.Command);

                url = provider.BuildUrl($"/executions?identifier={Uri.EscapeDataString(SandboxId)}");
                payloadJson = JsonSerializer.Serialize(new { shellCommand = sb.ToString() });
            }
            else
            {
                var codePrelude = new StringBuilder();
                if (mergedEnv.Count > 0)
                    codePrelude.Append("import os as _aorg_os; _aorg_os.environ.update(").Append(JsonSerializer.Serialize(mergedEnv)).Append(")\n");
                if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
                {
                    var (execDir, _) = SandboxConventions.ResolveJailedPosixPath(Workdir, request.WorkingDirectory);
                    codePrelude.Append("import os as _aorg_os; _aorg_os.chdir(").Append(JsonSerializer.Serialize(execDir)).Append(")\n");
                }
                var fullCode = codePrelude.Length > 0 ? codePrelude.Append(request.Command).ToString() : request.Command;

                if (provider._isV2025OrNewerApi)
                {
                    url = provider.BuildUrl($"/executions?identifier={Uri.EscapeDataString(SandboxId)}");
                    payloadJson = JsonSerializer.Serialize(new
                    {
                        codeInputType = "inline",
                        executionType = "synchronous",
                        code = fullCode
                    });
                }
                else
                {
                    url = provider.BuildUrl($"/code/execute?identifier={Uri.EscapeDataString(SandboxId)}");
                    payloadJson = JsonSerializer.Serialize(new
                    {
                        properties = new { codeInputType = "inline", executionType = "synchronous", code = fullCode }
                    });
                }
            }

            using var resp = await provider.SendAuthenticatedAsync(() => new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
            }, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            sw.Stop();
            return ParseExecResponse(doc.RootElement, sw.ElapsedMilliseconds);
        }

        public async Task<IReadOnlyList<SandboxFileEntry>> ListFilesAsync(string relativePath = ".", CancellationToken ct = default)
        {
            var (_, rel) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            var url = provider.BuildUrl(provider.BuildListPathAndQuery(SandboxId, rel));
            using var resp = await provider.SendAuthenticatedAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return ParseFileListResponse(doc.RootElement, rel, provider._isV2025OrNewerApi, readOnlySet);
        }

        public async Task<byte[]> ReadFileBytesAsync(string relativePath, long maxBytes = 10 * 1024 * 1024, CancellationToken ct = default)
        {
            var (_, rel) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            if (rel == ".") throw new SandboxException(SandboxErrorCode.PathJailViolation, "Cannot read workspace root as file.");
            var url = provider.BuildUrl(provider.BuildDownloadPathAndQuery(SandboxId, rel));
            using var resp = await provider.SendAuthenticatedAsync(
                () => new HttpRequestMessage(HttpMethod.Get, url),
                ct,
                HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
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
            var url = provider.BuildUrl(provider.BuildUploadPathAndQuery(SandboxId, rel));
            var uploadFileName = provider._isV2025OrNewerApi ? SplitAcaPath(rel).Name : rel;
            var payload = bytes.ToArray();
            using var resp = await provider.SendAuthenticatedAsync(() =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, url);
                var form = new MultipartFormDataContent();
                form.Add(new ByteArrayContent(payload), "file", uploadFileName);
                req.Content = form;
                return req;
            }, ct).ConfigureAwait(false);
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
            var url = provider.BuildUrl(provider.BuildDeletePathAndQuery(SandboxId, rel));
            using var resp = await provider.SendAuthenticatedAsync(() => new HttpRequestMessage(HttpMethod.Delete, url), ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }

        public async Task<byte[]> ExportWorkspaceTarGzAsync(CancellationToken ct = default)
        {
            var entries = await provider.ListAllRegularFilesRecursiveAsync(SandboxId, readOnlySet, ct).ConfigureAwait(false);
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
/// Generic remote HTTP sandbox adapter (`POST /sandboxes`, `POST /sandboxes/{id}/exec`,
/// `POST /sandboxes/{id}/snapshot`, `DELETE /sandboxes/{id}`).
/// </summary>
public sealed class RemoteApiSandboxProvider : IAgentSandboxProvider
{
    private const int ControlPlaneTimeoutSeconds = 120;
    private const int MaxAuditEvents = 1000;

    private readonly string _providerKind;
    private readonly SandboxProviderContext _ctx;
    private readonly string _baseUrl;
    private readonly string? _apiKey;
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly ConcurrentDictionary<string, RemoteSandbox> _active = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sandboxLocks = new(StringComparer.Ordinal);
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

    private static string Key(string agentName, string threadKey) => $"{agentName}::{threadKey}";

    private SemaphoreSlim GetSandboxLock(string agentName, string threadKey)
        => _sandboxLocks.GetOrAdd(Key(agentName, threadKey), _ => new SemaphoreSlim(1, 1));

    private static bool IsLiveLeaseState(string? state)
        => string.Equals(state, "running", StringComparison.OrdinalIgnoreCase)
           || string.Equals(state, "snapshotted", StringComparison.OrdinalIgnoreCase);

    internal static bool IsStaleStatus(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.NotFound or HttpStatusCode.BadGateway;

    internal void RecordAudit(string kind, string agentName, string threadKey, string summary, IReadOnlyDictionary<string, string>? attrs = null)
    {
        var ev = new SandboxAuditEvent(DateTimeOffset.UtcNow, kind, agentName, threadKey, summary, attrs);
        _audit.Enqueue(ev);
        while (_audit.Count > MaxAuditEvents && _audit.TryDequeue(out _)) { }
        _ctx.OnAuditEvent?.Invoke(ev);
    }

    public async Task<SandboxAcquireResult> AcquireAsync(string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct = default)
    {
        CloudSandboxHelpers.ValidateCloudEgressPolicy(_providerKind, _ctx.Binding, profile);
        var gate = GetSandboxLock(agentName, threadKey);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await AcquireUnderLockAsync(agentName, threadKey, profile, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<SandboxAcquireResult> AcquireUnderLockAsync(string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct)
    {
        var existing = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        var profileHash = SandboxConventions.ComputeProfileHash(profile, _ctx.BaseDirectory);
        var runtimePolicyHash = CloudSandboxHelpers.ComputeRuntimePolicyHash(profile);
        var requestedEgress = profile.Egress.Trim().ToLowerInvariant();
        var (networkPolicyHash, resolvedFirewallCidrs) = await ComputeDesiredNetworkPolicyAsync(profile, ct).ConfigureAwait(false);

        bool existingIsLive = existing is not null && IsLiveLeaseState(existing.State);

        if (existingIsLive && requestedEgress is "deny_all" or "proxy_only")
        {
            var storedNetHash = existing!.Metadata?.GetValueOrDefault("networkPolicyHash");
            if (!string.Equals(existing.ProfileHash, profileHash, StringComparison.Ordinal)
                || !string.Equals(storedNetHash, networkPolicyHash, StringComparison.Ordinal))
            {
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Existing {_providerKind} sandbox '{existing.SandboxId}' does not match the requested profile/network policy under egress='{requestedEgress}'. " +
                    "Destroy the existing sandbox lease before re-acquiring with the updated egress policy.");
            }
        }

        var activeKey = Key(agentName, threadKey);
        bool isDaytonaTokenBound = existingIsLive
            && string.Equals(_providerKind, "daytona", StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing!.Metadata?.GetValueOrDefault("daytonaProxyTokenBound"), "true", StringComparison.OrdinalIgnoreCase);

        if (isDaytonaTokenBound)
        {
            bool hasCloudIdentity = CloudSandboxHelpers.HasCloudIdentity(profile);
            if (_active.TryGetValue(activeKey, out var activeSbx)
                && activeSbx.HasLiveHooks
                && string.Equals(activeSbx.SandboxId, existing!.SandboxId, StringComparison.Ordinal)
                && string.Equals(activeSbx.CurrentLease.ProfileHash, profileHash, StringComparison.Ordinal)
                && string.Equals(activeSbx.CurrentLease.Metadata?.GetValueOrDefault("networkPolicyHash"), networkPolicyHash, StringComparison.Ordinal)
                && string.Equals(activeSbx.CurrentLease.Metadata?.GetValueOrDefault("runtimePolicyHash"), runtimePolicyHash, StringComparison.Ordinal))
            {
                bool identityStillFresh = !hasCloudIdentity;
                if (hasCloudIdentity)
                {
                    var ttlSec = Math.Max(60, profile.CloudIdentity?.TokenTtlSeconds ?? 600);
                    var maxReuseSec = Math.Max(10, ttlSec - 60);
                    identityStillFresh = (DateTimeOffset.UtcNow - activeSbx.HooksAttachedAtUtc).TotalSeconds < maxReuseSec;
                }
                if (identityStillFresh)
                {
                    var refreshedLease = activeSbx.CurrentLease with { LastActiveUtc = DateTimeOffset.UtcNow };
                    activeSbx.UpdateLease(refreshedLease);
                    await _ctx.LeaseStore.SaveAsync(refreshedLease, ct).ConfigureAwait(false);
                    return new SandboxAcquireResult(activeSbx, refreshedLease, Created: false, Hydrated: false);
                }
            }

            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Existing Daytona sandbox '{existing!.SandboxId}' was created with an immutable outboundProxyUrl lease token whose runtime policy, live hook state, or identity TTL can no longer be reused safely. " +
                "Destroy and recreate the sandbox lease so Daytona receives a fresh outboundProxyUrl.");
        }

        bool needsCreate = !existingIsLive;
        try
        {
            var (sbx, lease, hydrated) = await ProvisionSandboxAsync(
                agentName, threadKey, profile, existing, needsCreate,
                profileHash, runtimePolicyHash, networkPolicyHash, resolvedFirewallCidrs,
                targetSandbox: null, ct).ConfigureAwait(false);
            return new SandboxAcquireResult(sbx, lease, needsCreate, hydrated);
        }
        catch (StaleRemoteSandboxException) when (!needsCreate)
        {
            _active.TryRemove(activeKey, out _);
            var staleLease = existing! with { State = "terminated" };
            RecordAudit("lifecycle", agentName, threadKey,
                $"Detected stale {_providerKind} sandbox '{existing.SandboxId}' during acquire setup; provisioning replacement.");
            var (sbx, lease, hydrated) = await ProvisionSandboxAsync(
                agentName, threadKey, profile, staleLease, needsCreate: true,
                profileHash, runtimePolicyHash, networkPolicyHash, resolvedFirewallCidrs,
                targetSandbox: null, ct).ConfigureAwait(false);
            return new SandboxAcquireResult(sbx, lease, Created: true, hydrated);
        }
        catch (StaleRemoteSandboxException ex)
        {
            throw new SandboxException(SandboxErrorCode.ProviderError, ex.Message, ex);
        }
    }

    private sealed class StaleRemoteSandboxException(HttpStatusCode statusCode, string sandboxId)
        : Exception($"Remote sandbox '{sandboxId}' is no longer available (HTTP {(int)statusCode}).");

    internal async Task RecoverStaleSandboxAsync(RemoteSandbox sandbox, SandboxProfileEntry profile, string failedSandboxId, CancellationToken ct)
    {
        var gate = GetSandboxLock(sandbox.AgentName, sandbox.ThreadKey);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!string.Equals(sandbox.SandboxId, failedSandboxId, StringComparison.Ordinal))
                return;

            var activeKey = Key(sandbox.AgentName, sandbox.ThreadKey);
            _active.TryRemove(activeKey, out _);
            sandbox.RevokeHooks();

            var stored = await _ctx.LeaseStore.LoadAsync(sandbox.AgentName, sandbox.ThreadKey, ct).ConfigureAwait(false)
                         ?? sandbox.CurrentLease;
            var staleCleared = stored with { State = "terminated" };
            var profileHash = SandboxConventions.ComputeProfileHash(profile, _ctx.BaseDirectory);
            var runtimePolicyHash = CloudSandboxHelpers.ComputeRuntimePolicyHash(profile);
            var (networkPolicyHash, resolvedFirewallCidrs) = await ComputeDesiredNetworkPolicyAsync(profile, ct).ConfigureAwait(false);

            var (_, newLease, hydrated) = await ProvisionSandboxAsync(
                sandbox.AgentName, sandbox.ThreadKey, profile, staleCleared, needsCreate: true,
                profileHash, runtimePolicyHash, networkPolicyHash, resolvedFirewallCidrs,
                targetSandbox: sandbox, ct).ConfigureAwait(false);

            RecordAudit("lifecycle", sandbox.AgentName, sandbox.ThreadKey,
                $"Recovered stale {_providerKind} sandbox '{failedSandboxId}' -> '{newLease.SandboxId}' (hydrated={hydrated}).");
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(RemoteSandbox Sandbox, SandboxLeaseRef Lease, bool Hydrated)> ProvisionSandboxAsync(
        string agentName,
        string threadKey,
        SandboxProfileEntry profile,
        SandboxLeaseRef? existing,
        bool needsCreate,
        string profileHash,
        string runtimePolicyHash,
        string? networkPolicyHash,
        IReadOnlyList<string> resolvedFirewallCidrs,
        RemoteSandbox? targetSandbox,
        CancellationToken ct)
    {
        var activeKey = Key(agentName, threadKey);
        var now = DateTimeOffset.UtcNow;
        var sandboxId = (!needsCreate && existing is not null)
            ? existing.SandboxId
            : SandboxConventions.ComputeSandboxId(_providerKind, agentName, threadKey, _ctx.OrgScope);
        var hooks = _ctx.AttachRuntimeHooks?.Invoke(profile, agentName, threadKey);
        try
        {
            var mergedEnv = CloudSandboxHelpers.BuildMergedRemoteEnv(profile, _ctx.Binding, hooks, null);
            bool boundDaytonaLeaseToken = false;
            if (needsCreate)
            {
                var payload = BuildCreatePayload(sandboxId, existing?.SnapshotId, profile, mergedEnv, resolvedFirewallCidrs, out boundDaytonaLeaseToken);
                using var req = CreateReq(HttpMethod.Post, "/sandboxes", payload);
                using var resp = await SendControlPlaneAsync(req, ct).ConfigureAwait(false);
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
            var readOnlySet = needsCreate
                ? new HashSet<string>(StringComparer.Ordinal)
                : CloudSandboxHelpers.LoadReadOnlyPaths(existing);
            var meta = (!needsCreate && existing?.Metadata is not null)
                ? new Dictionary<string, string>(existing.Metadata, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(networkPolicyHash))
                meta["networkPolicyHash"] = networkPolicyHash;
            else
                meta.Remove("networkPolicyHash");
            meta["runtimePolicyHash"] = runtimePolicyHash;
            if (boundDaytonaLeaseToken)
                meta["daytonaProxyTokenBound"] = "true";
            else if (needsCreate)
                meta.Remove("daytonaProxyTokenBound");
            var lease = new SandboxLeaseRef(1, agentName, threadKey, profile.Name,
                profileHash,
                _providerKind, sandboxId, _ctx.HostNodeId, "running",
                existing?.SnapshotId, existing?.WorkspaceArchiveFileId, existing?.WorkspaceArchiveScope,
                existing is not null && existing.HostNode != _ctx.HostNodeId ? existing.MigrationCount + 1 : existing?.MigrationCount ?? 0,
                existing?.CreatedAtUtc ?? now, now, meta);

            RemoteSandbox sbx;
            if (targetSandbox is not null)
            {
                targetSandbox.ApplyRecoveredState(lease, hooks, readOnlySet);
                sbx = targetSandbox;
            }
            else
            {
                sbx = new RemoteSandbox(this, _ctx, profile, readOnlySet, lease, hooks);
            }

            bool hydrated = false;
            using (sbx.SuppressRecovery())
            {
                if (!string.IsNullOrWhiteSpace(hooks?.ProxyCaCertificatePem))
                {
                    var caRes = await sbx.ExecInternalAsync(new SandboxExecRequest(CloudSandboxHelpers.BuildProvisionProxyCaCmd(hooks.ProxyCaCertificatePem), TimeoutSeconds: 30), allowRecovery: false, ct).ConfigureAwait(false);
                    if (caRes.ExitCode != 0)
                        throw new SandboxException(SandboxErrorCode.ProviderError, $"Failed to provision proxy CA bundle in {_providerKind} sandbox: {(!string.IsNullOrWhiteSpace(caRes.Stderr) ? caRes.Stderr : caRes.Stdout)}");
                }

                if (needsCreate
                    && existing is not null
                    && !string.IsNullOrWhiteSpace(existing.WorkspaceArchiveFileId)
                    && _ctx.FileStore is not null)
                {
                    var scope = existing.WorkspaceArchiveScope ?? SandboxConventions.ArchiveScope(agentName, _ctx.OrgScope);
                    var loaded = await _ctx.FileStore.ReadBytesAsync(scope, existing.WorkspaceArchiveFileId, ct: ct).ConfigureAwait(false);
                    if (loaded is { } archive)
                    {
                        await sbx.ImportWorkspaceTarGzAsync(archive.Bytes, ct).ConfigureAwait(false);
                        hydrated = true;
                    }
                }

                if (needsCreate && profile.SeedFiles is { Count: > 0 })
                {
                    var seedProfile = hydrated
                        ? profile with { SeedFiles = profile.SeedFiles.Where(sf => sf.ReadOnly).ToList() }
                        : profile;
                    if (seedProfile.SeedFiles is { Count: > 0 })
                    {
                        await CloudSandboxHelpers.PrepareSeedTargetsWritableAsync(sbx, _ctx, seedProfile, ct).ConfigureAwait(false);
                        readOnlySet.Clear();
                        await CloudSandboxHelpers.ApplySeedFilesAsync(sbx, _ctx, seedProfile, readOnlySet, ct).ConfigureAwait(false);
                    }

                    if (readOnlySet.Count > 0)
                    {
                        await CloudSandboxHelpers.EnforceReadOnlySeedFilesAsync(sbx, profile.Workdir, readOnlySet, ct).ConfigureAwait(false);
                        meta["readonlyPaths"] = JsonSerializer.Serialize(readOnlySet.OrderBy(x => x, StringComparer.Ordinal));
                        lease = lease with { Metadata = meta };
                        sbx.UpdateLease(lease);
                    }
                }
            }

            sbx.ResetLastExecUtc();
            await _ctx.LeaseStore.SaveAsync(lease, ct).ConfigureAwait(false);
            _active.AddOrUpdate(activeKey, sbx, (_, prev) =>
            {
                if (!ReferenceEquals(prev, sbx)) prev.RevokeHooks();
                return sbx;
            });
            return (sbx, lease, hydrated);
        }
        catch
        {
            try { hooks?.Revoke(); } catch { }
            throw;
        }
    }

    private async Task<(string? NetworkPolicyHash, IReadOnlyList<string> FirewallCidrs)> ComputeDesiredNetworkPolicyAsync(
        SandboxProfileEntry profile,
        CancellationToken ct)
    {
        var egress = profile.Egress.Trim().ToLowerInvariant();
        if (egress == "allow_all")
            return (null, []);
        if (egress == "deny_all")
            return (CloudSandboxHelpers.ComputeNetworkPolicyHash(_providerKind, egress, [], ["0.0.0.0/0"]), []);
        if (egress == "proxy_only")
        {
            var firewallHosts = CloudSandboxHelpers.GetConfiguredCloudFirewallHosts(_ctx.Binding, profile);
            if (firewallHosts.Count > 0)
            {
                int? maxCidrs = string.Equals(_providerKind, "daytona", StringComparison.OrdinalIgnoreCase)
                    ? CloudSandboxHelpers.DaytonaMaxAllowListCidrs
                    : null;
                var cidrs = await CloudSandboxHelpers.ResolveProxyIpv4CidrsForHostsAsync(
                    firewallHosts, _providerKind, maxCidrs, ProxyHostResolver, ct).ConfigureAwait(false);
                return (CloudSandboxHelpers.ComputeNetworkPolicyHash(_providerKind, egress, cidrs, ["0.0.0.0/0"]), cidrs);
            }
            return (CloudSandboxHelpers.ComputeNetworkPolicyHash(_providerKind, egress, [], ["0.0.0.0/0"]), []);
        }
        return (null, []);
    }

    private Dictionary<string, object?> BuildCreatePayload(
        string sandboxId,
        string? snapshotId,
        SandboxProfileEntry profile,
        Dictionary<string, string> mergedEnv,
        IReadOnlyList<string> firewallCidrs,
        out bool boundDaytonaLeaseToken)
    {
        boundDaytonaLeaseToken = false;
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
            else if (egress == "proxy_only" && firewallCidrs.Count > 0)
            {
                payload["network"] = new Dictionary<string, object>
                {
                    ["allowOut"] = firewallCidrs,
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
            else if (egress == "proxy_only" && firewallCidrs.Count > 0)
            {
                payload["networkAllowList"] = string.Join(",", firewallCidrs);
                if (mergedEnv.TryGetValue("HTTP_PROXY", out var outboundProxy) && !string.IsNullOrWhiteSpace(outboundProxy))
                {
                    var hasExternalOrPublicUrl = !string.IsNullOrWhiteSpace(_ctx.Binding.Options?.GetValueOrDefault("proxy_public_url"))
                        || !string.IsNullOrWhiteSpace(_ctx.Binding.Options?.GetValueOrDefault("external_proxy_url"));
                    if (!outboundProxy.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || hasExternalOrPublicUrl)
                    {
                        payload["outboundProxyUrl"] = outboundProxy;
                        if (outboundProxy.Contains("://aorg:aorg_px_", StringComparison.Ordinal))
                            boundDaytonaLeaseToken = true;
                    }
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

    internal async Task<HttpResponseMessage> SendControlPlaneAsync(HttpRequestMessage req, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(ControlPlaneTimeoutSeconds));
        return await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
    }

    internal async Task DeleteRemoteSandboxAsync(string sandboxId, CancellationToken ct)
    {
        using var req = CreateReq(HttpMethod.Delete, $"/sandboxes/{Uri.EscapeDataString(sandboxId)}");
        using var resp = await SendControlPlaneAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.NotFound)
            throw new SandboxException(SandboxErrorCode.ProviderError, $"Failed to destroy {_providerKind} sandbox '{sandboxId}' (HTTP {(int)resp.StatusCode}).");
    }

    internal async Task<string> SnapshotRemoteSandboxAsync(string sandboxId, CancellationToken ct)
    {
        using var req = CreateReq(HttpMethod.Post, $"/sandboxes/{Uri.EscapeDataString(sandboxId)}/snapshot");
        using var resp = await SendControlPlaneAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"{_providerKind} snapshot failed (HTTP {(int)resp.StatusCode}); refusing to fabricate a snapshot ID.");
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        string? snapId = null;
        if (body.TrimStart().StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("snapshotId", out var s)) snapId = s.GetString();
            else if (doc.RootElement.TryGetProperty("id", out var idEl)) snapId = idEl.GetString();
        }
        if (string.IsNullOrWhiteSpace(snapId))
            throw new SandboxException(SandboxErrorCode.ProviderError, $"{_providerKind} snapshot response did not return a snapshotId.");
        return snapId;
    }

    public async Task<SandboxLeaseRef?> SnapshotAsync(string agentName, string threadKey, CancellationToken ct = default)
        => _active.TryGetValue(Key(agentName, threadKey), out var sbx)
            ? await sbx.SnapshotAsync(ct).ConfigureAwait(false)
            : await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);

    public async Task<bool> DestroyAsync(string agentName, string threadKey, bool purgeWorkspace = false, CancellationToken ct = default)
    {
        var gate = GetSandboxLock(agentName, threadKey);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_active.TryRemove(Key(agentName, threadKey), out var sbx)) { await sbx.DestroyAsync(purgeWorkspace, ct).ConfigureAwait(false); return true; }
            var existing = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
            if (existing is null) return false;
            await DeleteRemoteSandboxAsync(existing.SandboxId, ct).ConfigureAwait(false);
            if (purgeWorkspace) await _ctx.LeaseStore.DeleteAsync(agentName, threadKey, ct).ConfigureAwait(false);
            else await _ctx.LeaseStore.SaveAsync(existing with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow }, ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<int> ReapIdleAsync(TimeSpan idleTtl, bool snapshotOnIdle, CancellationToken ct = default)
    {
        var cutoff = DateTimeOffset.UtcNow - idleTtl;
        var candidates = await _ctx.LeaseStore.ListAsync(null, ct).ConfigureAwait(false);
        int reaped = 0;

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.Equals(candidate.Backend, _providerKind, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!IsLiveLeaseState(candidate.State))
                continue;
            if (_ctx.IsTurnActive?.Invoke(candidate.AgentName, candidate.ThreadKey) == true)
                continue;

            var gate = GetSandboxLock(candidate.AgentName, candidate.ThreadKey);
            if (!gate.Wait(0, ct))
                continue;
            try
            {
                if (_ctx.IsTurnActive?.Invoke(candidate.AgentName, candidate.ThreadKey) == true)
                    continue;

                var lease = await _ctx.LeaseStore.LoadAsync(candidate.AgentName, candidate.ThreadKey, ct).ConfigureAwait(false);
                if (lease is null || !string.Equals(lease.Backend, _providerKind, StringComparison.OrdinalIgnoreCase) || !IsLiveLeaseState(lease.State))
                    continue;

                var activeKey = Key(lease.AgentName, lease.ThreadKey);
                _active.TryGetValue(activeKey, out var activeSbx);
                var storedLast = lease.LastActiveUtc != default ? lease.LastActiveUtc : lease.CreatedAtUtc;
                var execLast = activeSbx?.LastExecUtc;
                var lastActive = execLast is { } execTs && execTs > storedLast ? execTs : storedLast;
                if (lastActive >= cutoff)
                    continue;

                bool snapshotted = false;
                var latestLease = lease;
                if (snapshotOnIdle)
                {
                    try
                    {
                        if (activeSbx is not null)
                        {
                            latestLease = await activeSbx.SnapshotAsync(ct).ConfigureAwait(false);
                        }
                        else
                        {
                            var snapId = await SnapshotRemoteSandboxAsync(lease.SandboxId, ct).ConfigureAwait(false);
                            latestLease = lease with { State = "snapshotted", SnapshotId = snapId, LastActiveUtc = DateTimeOffset.UtcNow };
                            await _ctx.LeaseStore.SaveAsync(latestLease, ct).ConfigureAwait(false);
                        }
                        snapshotted = !string.IsNullOrWhiteSpace(latestLease.SnapshotId);
                        if (!snapshotted) continue;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        RecordAudit("lifecycle", lease.AgentName, lease.ThreadKey,
                            $"Snapshot before idle reap failed for {_providerKind} sandbox '{lease.SandboxId}'; retaining sandbox: {ex.Message}");
                        continue;
                    }
                }

                await DeleteRemoteSandboxAsync(latestLease.SandboxId, ct).ConfigureAwait(false);
                if (_active.TryRemove(activeKey, out var removed))
                    removed.RevokeHooks();

                var finalLease = latestLease with
                {
                    State = snapshotted ? "archived" : "terminated",
                    LastActiveUtc = DateTimeOffset.UtcNow
                };
                await _ctx.LeaseStore.SaveAsync(finalLease, ct).ConfigureAwait(false);
                RecordAudit("lifecycle", finalLease.AgentName, finalLease.ThreadKey,
                    $"Reaped idle {_providerKind} sandbox '{finalLease.SandboxId}' (idleTtl={idleTtl.TotalMinutes:F1}m, snapshotted={snapshotted}).");
                reaped++;
            }
            finally
            {
                gate.Release();
            }
        }

        return reaped;
    }

    public Task<IReadOnlyList<SandboxLeaseRef>> ListLeasesAsync(string? agentName = null, CancellationToken ct = default) => _ctx.LeaseStore.ListAsync(agentName, ct);
    public async Task<IReadOnlyList<SandboxFileEntry>?> ListWorkspaceFilesAsync(string agentName, string threadKey, string relativePath = ".", CancellationToken ct = default)
        => _active.TryGetValue(Key(agentName, threadKey), out var sbx) ? await sbx.ListFilesAsync(relativePath, ct).ConfigureAwait(false) : null;
    public async Task<(byte[] Bytes, string FileName)?> ReadWorkspaceFileAsync(string agentName, string threadKey, string relativePath, long maxBytes = 256 * 1024, CancellationToken ct = default)
        => _active.TryGetValue(Key(agentName, threadKey), out var sbx) ? (await sbx.ReadFileBytesAsync(relativePath, maxBytes, ct).ConfigureAwait(false), Path.GetFileName(relativePath)) : null;
    public IReadOnlyList<SandboxAuditEvent> GetAuditEvents(string? agentName = null, string? threadKey = null, int limit = 200) => _audit.TakeLast(limit).ToList();
    public bool RevokeActiveIdentity(string agentName, string threadKey) { if (!_active.TryGetValue(Key(agentName, threadKey), out var sbx)) return false; sbx.RevokeHooks(); return true; }
    public ValueTask DisposeAsync() { foreach (var s in _active.Values) s.RevokeHooks(); _http.Dispose(); return ValueTask.CompletedTask; }

    internal sealed class RemoteSandbox(RemoteApiSandboxProvider provider, SandboxProviderContext ctx, SandboxProfileEntry profile, HashSet<string> readOnlySet, SandboxLeaseRef lease, SandboxRuntimeHooks? hooks) : IAgentSandbox
    {
        private SandboxLeaseRef _lease = lease;
        private SandboxRuntimeHooks? _hooks = hooks;
        private HashSet<string> _readOnlySet = readOnlySet;
        private long _lastExecTicks;
        private int _suppressRecoveryDepth;

        internal IDisposable SuppressRecovery()
        {
            Interlocked.Increment(ref _suppressRecoveryDepth);
            return new RecoveryScope(this);
        }

        private sealed class RecoveryScope(RemoteSandbox owner) : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    Interlocked.Decrement(ref owner._suppressRecoveryDepth);
            }
        }
        public string AgentName => _lease.AgentName;
        public string ThreadKey => _lease.ThreadKey;
        public string ProfileName => _lease.ProfileName;
        public string Backend => _lease.Backend;
        public string SandboxId => _lease.SandboxId;
        public string Workdir => profile.Workdir;
        public SandboxLeaseRef CurrentLease => _lease;
        internal DateTimeOffset HooksAttachedAtUtc { get; private set; } = DateTimeOffset.UtcNow;
        internal bool HasLiveHooks => Volatile.Read(ref _hooks) is not null;
        internal DateTimeOffset? LastExecUtc
        {
            get
            {
                var ticks = Interlocked.Read(ref _lastExecTicks);
                return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
            }
        }
        internal void ResetLastExecUtc() => Interlocked.Exchange(ref _lastExecTicks, 0);
        internal void TouchLastExecUtc() => Interlocked.Exchange(ref _lastExecTicks, DateTimeOffset.UtcNow.UtcTicks);
        internal void UpdateLease(SandboxLeaseRef updated) => _lease = updated;
        internal void RevokeHooks() { var h = Interlocked.Exchange(ref _hooks, null); try { h?.Revoke(); } catch { } }

        internal void ApplyRecoveredState(SandboxLeaseRef newLease, SandboxRuntimeHooks? newHooks, HashSet<string> newReadOnlySet)
        {
            _lease = newLease;
            Interlocked.Exchange(ref _hooks, newHooks);
            HooksAttachedAtUtc = DateTimeOffset.UtcNow;
            _readOnlySet = newReadOnlySet;
        }

        public Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
            => ExecInternalAsync(request, allowRecovery: Volatile.Read(ref _suppressRecoveryDepth) == 0, ct);

        internal async Task<SandboxExecResult> ExecInternalAsync(SandboxExecRequest request, bool allowRecovery, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var clampedTimeout = Math.Clamp(request.TimeoutSeconds, 1, 600);
            var execDir = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? Workdir
                : SandboxConventions.ResolveJailedPosixPath(Workdir, request.WorkingDirectory).AbsolutePath;
            var mergedEnv = CloudSandboxHelpers.BuildMergedRemoteEnv(profile, ctx.Binding, Volatile.Read(ref _hooks), request.ExtraEnv);
            var currentSandboxId = SandboxId;
            using var req = provider.CreateReq(HttpMethod.Post, $"/sandboxes/{Uri.EscapeDataString(currentSandboxId)}/exec",
                new { command = request.Command, workdir = execDir, timeoutSec = clampedTimeout, env = mergedEnv });
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(clampedTimeout + 2));

            HttpResponseMessage resp;
            try
            {
                resp = await provider._http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                sw.Stop();
                TouchLastExecUtc();
                return new SandboxExecResult(-1, "", $"Command timed out after {clampedTimeout}s.", sw.ElapsedMilliseconds, TimedOut: true);
            }

            using (resp)
            {
                if (IsStaleStatus(resp.StatusCode))
                {
                    if (allowRecovery)
                    {
                        await provider.RecoverStaleSandboxAsync(this, profile, currentSandboxId, ct).ConfigureAwait(false);
                        return await ExecInternalAsync(request, allowRecovery: false, ct).ConfigureAwait(false);
                    }
                    throw new StaleRemoteSandboxException(resp.StatusCode, currentSandboxId);
                }

                var rawBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                sw.Stop();
                TouchLastExecUtc();

                if (resp.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout)
                {
                    var detail = CloudSandboxHelpers.ExtractProviderErrorMessage(rawBody);
                    return new SandboxExecResult(-1, "",
                        string.IsNullOrWhiteSpace(detail) ? $"Command timed out after {clampedTimeout}s." : detail,
                        sw.ElapsedMilliseconds, TimedOut: true);
                }

                if (!resp.IsSuccessStatusCode)
                {
                    var detail = CloudSandboxHelpers.ExtractProviderErrorMessage(rawBody);
                    if (CloudSandboxHelpers.IsTimeoutMessage(detail))
                        return new SandboxExecResult(-1, "", detail, sw.ElapsedMilliseconds, TimedOut: true);
                    throw new SandboxException(SandboxErrorCode.ProviderError,
                        $"{provider._providerKind} exec failed for sandbox '{currentSandboxId}' (HTTP {(int)resp.StatusCode}){(string.IsNullOrWhiteSpace(detail) ? "" : $": {detail}")}.");
                }

                using var doc = JsonDocument.Parse(rawBody);
                var r = doc.RootElement;
                int exitCode = r.TryGetProperty("exitCode", out var ec) && ec.ValueKind == JsonValueKind.Number ? ec.GetInt32() : 0;
                string stdout = r.TryGetProperty("stdout", out var so) && so.ValueKind == JsonValueKind.String ? so.GetString() ?? "" : "";
                string stderr = r.TryGetProperty("stderr", out var se) && se.ValueKind == JsonValueKind.String ? se.GetString() ?? "" : "";
                bool timedOut = (r.TryGetProperty("timedOut", out var to1) && to1.ValueKind == JsonValueKind.True)
                                || (r.TryGetProperty("timed_out", out var to2) && to2.ValueKind == JsonValueKind.True);
                if (!timedOut && exitCode == 124 && (CloudSandboxHelpers.IsTimeoutMessage(stderr) || CloudSandboxHelpers.IsTimeoutMessage(stdout)))
                    timedOut = true;
                if (timedOut && exitCode == 0)
                    exitCode = -1;
                return new SandboxExecResult(exitCode, stdout, stderr, sw.ElapsedMilliseconds, TimedOut: timedOut);
            }
        }

        public async Task<IReadOnlyList<SandboxFileEntry>> ListFilesAsync(string relativePath = ".", CancellationToken ct = default)
        {
            var (target, _) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            var r = await ExecAsync(new SandboxExecRequest(CloudSandboxHelpers.BuildJailedListCmd(Workdir, target)), ct).ConfigureAwait(false);
            if (r.ExitCode == 44) throw new SandboxException(SandboxErrorCode.NotFound, $"Directory '{relativePath}' not found.");
            if (r.ExitCode == 45) throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Directory '{relativePath}' escapes workspace.");
            if (r.ExitCode != 0) throw new SandboxException(SandboxErrorCode.ProviderError, !string.IsNullOrWhiteSpace(r.Stderr) ? r.Stderr : r.Stdout);
            return CloudSandboxHelpers.ParseListOutput(r.Stdout, _readOnlySet);
        }
        public async Task<byte[]> ReadFileBytesAsync(string relativePath, long maxBytes = 10 * 1024 * 1024, CancellationToken ct = default)
        {
            var (target, _) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            var r = await ExecAsync(new SandboxExecRequest(CloudSandboxHelpers.BuildJailedReadCmd(Workdir, target, maxBytes)), ct).ConfigureAwait(false);
            if (r.ExitCode == 44) throw new SandboxException(SandboxErrorCode.NotFound, $"File '{relativePath}' not found.");
            if (r.ExitCode == 45) throw new SandboxException(SandboxErrorCode.PathJailViolation, $"File '{relativePath}' escapes workspace.");
            if (r.ExitCode == 47) throw new SandboxException(SandboxErrorCode.ProviderError, $"File '{relativePath}' exceeds max {maxBytes} bytes.");
            if (r.ExitCode != 0) throw new SandboxException(SandboxErrorCode.ProviderError, !string.IsNullOrWhiteSpace(r.Stderr) ? r.Stderr : r.Stdout);
            return Convert.FromBase64String(r.Stdout.Trim());
        }
        public async Task<string> ReadFileTextAsync(string relativePath, long maxBytes = 2 * 1024 * 1024, CancellationToken ct = default)
            => Encoding.UTF8.GetString(await ReadFileBytesAsync(relativePath, maxBytes, ct).ConfigureAwait(false));
        public async Task WriteFileBytesAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            CloudSandboxHelpers.CheckNotReadOnly(Workdir, relativePath, _readOnlySet);
            var (target, _) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            var r = await ExecAsync(new SandboxExecRequest(CloudSandboxHelpers.BuildJailedWriteCmd(Workdir, target, Convert.ToBase64String(bytes.Span))), ct).ConfigureAwait(false);
            if (r.ExitCode == 45) throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Write '{relativePath}' escapes workspace.");
            if (r.ExitCode != 0) throw new SandboxException(SandboxErrorCode.ProviderError, !string.IsNullOrWhiteSpace(r.Stderr) ? r.Stderr : r.Stdout);
        }
        public Task WriteFileTextAsync(string relativePath, string content, CancellationToken ct = default) => WriteFileBytesAsync(relativePath, Encoding.UTF8.GetBytes(content), ct);
        public async Task<bool> EditFileAsync(string relativePath, string oldText, string newText, CancellationToken ct = default)
        {
            CloudSandboxHelpers.CheckNotReadOnly(Workdir, relativePath, _readOnlySet);
            var cur = await ReadFileTextAsync(relativePath, ct: ct).ConfigureAwait(false);
            int idx = cur.IndexOf(oldText, StringComparison.Ordinal);
            if (idx < 0) return false;
            await WriteFileTextAsync(relativePath, cur[..idx] + newText + cur[(idx + oldText.Length)..], ct).ConfigureAwait(false);
            return true;
        }
        public async Task<bool> DeleteFileAsync(string relativePath, CancellationToken ct = default)
        {
            CloudSandboxHelpers.CheckNotReadOnly(Workdir, relativePath, _readOnlySet, checkDescendants: true);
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
            var snapId = await provider.SnapshotRemoteSandboxAsync(SandboxId, ct).ConfigureAwait(false);
            _lease = _lease with { State = "snapshotted", SnapshotId = snapId, LastActiveUtc = DateTimeOffset.UtcNow };
            await ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
            return _lease;
        }

        public async Task DestroyAsync(bool purgeWorkspace = false, CancellationToken ct = default)
        {
            RevokeHooks();
            await provider.DeleteRemoteSandboxAsync(SandboxId, ct).ConfigureAwait(false);
            if (purgeWorkspace) await ctx.LeaseStore.DeleteAsync(AgentName, ThreadKey, ct).ConfigureAwait(false);
            else
            {
                _lease = _lease with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow };
                await ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
            }
        }
        public ValueTask DisposeAsync() { RevokeHooks(); return ValueTask.CompletedTask; }
    }
}
