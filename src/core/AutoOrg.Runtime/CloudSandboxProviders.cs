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

    // Exit codes used by the path-jailed file commands below.
    public const int ExitNotFound = 44;
    public const int ExitPathJail = 45;
    public const int ExitReadOnly = 46;
    public const int ExitTooLarge = 47;

    public static string ErrorDetail(SandboxExecResult result)
        => !string.IsNullOrWhiteSpace(result.Stderr) ? result.Stderr : result.Stdout;

    /// <summary>Statuses that mean a remote sandbox no longer exists behind its ID.</summary>
    public static bool IsStaleStatus(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.NotFound or HttpStatusCode.BadGateway;

    public static bool ReportsTimeout(JsonElement response)
        => (response.TryGetProperty("timedOut", out var camel) && camel.ValueKind == JsonValueKind.True)
           || (response.TryGetProperty("timed_out", out var snake) && snake.ValueKind == JsonValueKind.True);

    /// <summary>Command that writes <paramref name="bytes"/> to stdout.</summary>
    public static string BuildDecodeCmd(ReadOnlySpan<byte> bytes)
        => $"printf '%s' {ShellQuote(Convert.ToBase64String(bytes))} | base64 -d";

    /// <summary>
    /// Archives through a temporary file so a failing <c>tar</c> fails the command; piping it into <c>base64</c>
    /// would report the last command's status and return a truncated archive.
    /// </summary>
    public static string BuildExportTarGzCmd(string workdir)
        => $"_tmp=$(mktemp /tmp/.aorg-export-XXXXXX.tar.gz 2>/dev/null || printf '/tmp/.aorg-export-%s.tar.gz' \"$$\") && " +
           "trap 'rm -f \"$_tmp\"' EXIT && " +
           $"tar -czf \"$_tmp\" -C {ShellQuote(workdir)} . && " +
           "base64 \"$_tmp\" | tr -d '\\n'";

    public static byte[] ParseExportResult(SandboxExecResult result)
    {
        if (result.TimedOut || result.ExitCode != 0)
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"{(result.TimedOut ? "Export timed out" : "Export failed")}: {ErrorDetail(result)}");
        return Convert.FromBase64String(result.Stdout.Trim());
    }

    /// <summary>Builds <c>export NAME='value'; </c> statements, skipping names a POSIX shell cannot export.</summary>
    public static string BuildEnvExports(IReadOnlyDictionary<string, string> env)
        => string.Concat(env.Where(kv => IsPosixIdentifier(kv.Key)).Select(kv => $"export {kv.Key}={ShellQuote(kv.Value)}; "));

    private static bool IsPosixIdentifier(string name)
        => name.Length > 0
           && !char.IsAsciiDigit(name[0])
           && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    public static string BuildJailedListCmd(string workdir, string target)
        => $"w=$(cd {ShellQuote(workdir)} && pwd -P); d={ShellQuote(target)}; " +
           "[ -d \"$d\" ] || exit 44; rp=$(cd \"$d\" 2>/dev/null && pwd -P) || exit 45; " +
           "case \"$rp\" in \"$w\"|\"$w\"/*) ;; *) exit 45 ;; esac; " +
           "for p in \"$d\"/* \"$d\"/.[!.]* \"$d\"/..?*; do " +
           "[ -e \"$p\" ] || continue; rel=\"${p#\"$w\"/}\"; [ \"$rel\" = \".aorg-archive-gen\" ] && continue; " +
           "if [ -d \"$p\" ]; then t=d; sz=0; else t=f; sz=$(wc -c < \"$p\" 2>/dev/null || echo 0); fi; " +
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

    /// <summary>Writes the stdout of <paramref name="contentCommand"/> to <paramref name="target"/>.</summary>
    public static string BuildJailedWriteCmd(string workdir, string target, string contentCommand)
        => $"w=$(cd {ShellQuote(workdir)} && pwd -P); f={ShellQuote(target)}; [ ! -L \"$f\" ] || exit 45; anc=$(dirname \"$f\"); while [ ! -e \"$anc\" ] && [ \"$anc\" != \"/\" ]; do anc=$(dirname \"$anc\"); done; [ ! -L \"$anc\" ] || exit 45; rp=$(cd \"$anc\" 2>/dev/null && pwd -P) || exit 45; case \"$rp\" in \"$w\"|\"$w\"/*) ;; *) exit 45 ;; esac; if [ -e \"$f\" ] && [ ! -w \"$f\" ]; then exit 46; fi; mkdir -p \"$(dirname \"$f\")\" && {contentCommand} > \"$f\"";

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

    /// <summary>
    /// Reads the read-only paths recorded on a lease. Unreadable metadata is an error: treating it as empty would
    /// silently drop write protection.
    /// </summary>
    public static HashSet<string> LoadReadOnlyPaths(SandboxLeaseRef? lease)
    {
        var raw = lease?.Metadata?.GetValueOrDefault("readonlyPaths");
        if (string.IsNullOrWhiteSpace(raw)) return new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (JsonSerializer.Deserialize<List<string>>(raw) is { } items && items.All(item => item is not null))
                return new HashSet<string>(items, StringComparer.Ordinal);
        }
        catch (JsonException) { }
        throw new SandboxException(SandboxErrorCode.ProviderError,
            $"Lease for sandbox '{lease!.SandboxId}' contains invalid readonlyPaths metadata. Destroy the sandbox lease and acquire it again.");
    }

    public static void StoreReadOnlyPaths(IDictionary<string, string> metadata, IReadOnlyCollection<string> readOnlyPaths)
    {
        if (readOnlyPaths.Count > 0)
            metadata["readonlyPaths"] = JsonSerializer.Serialize(readOnlyPaths.OrderBy(path => path, StringComparer.Ordinal));
    }

    public static SandboxException SeedSourceNotFound(SandboxSeedFileEntry seed)
        => new(SandboxErrorCode.NotFound, $"Seed source path '{seed.SourcePath}' not found.");

    /// <summary>Loads a seed held in the file store, or returns null when the seed does not name one.</summary>
    public static async Task<(string FileName, byte[] Bytes)?> LoadStoredSeedAsync(
        SandboxProviderContext ctx, SandboxSeedFileEntry seed, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(seed.FileStoreScope) || string.IsNullOrWhiteSpace(seed.FileId)) return null;
        if (ctx.FileStore is null)
            throw new SandboxException(SandboxErrorCode.ProviderError, "Seed file references file_store_scope but no FileStore is configured.");
        var loaded = await ctx.FileStore.ReadBytesAsync(seed.FileStoreScope, seed.FileId, ct: ct).ConfigureAwait(false)
            ?? throw new SandboxException(SandboxErrorCode.NotFound, $"Seed file '{seed.FileId}' not found in scope '{seed.FileStoreScope}'.");
        return (loaded.Descriptor.Filename ?? loaded.Descriptor.Id, loaded.Bytes);
    }

    /// <summary>Maps a host seed to the files it writes, as host path and workspace-relative path.</summary>
    private static IEnumerable<(string HostPath, string RelativePath)> EnumerateHostSeedFiles(
        SandboxProviderContext ctx, SandboxSeedFileEntry seed, string destRel)
    {
        var source = SandboxConventions.ResolvePath(seed.SourcePath!, ctx.BaseDirectory);
        if (Directory.Exists(source))
        {
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var sub = SandboxWorkspaceFiles.RelativePosixPath(source, file);
                yield return (file, destRel == "." ? sub : $"{destRel}/{sub}");
            }
        }
        else if (File.Exists(source))
        {
            yield return (source, destRel == "." ? Path.GetFileName(source) : destRel);
        }
        else
        {
            throw SeedSourceNotFound(seed);
        }
    }

    /// <summary>
    /// The seeds to write into a new sandbox. A workspace restored from an archive keeps its own files, so only
    /// read-only seeds are written again.
    /// </summary>
    public static SandboxProfileEntry SelectSeeds(SandboxProfileEntry profile, bool hydrated)
        => hydrated && profile.SeedFiles is { Count: > 0 }
            ? profile with { SeedFiles = profile.SeedFiles.Where(sf => sf.ReadOnly).ToList() }
            : profile;

    public static async Task ApplySeedFilesAsync(
        IAgentSandbox sandbox,
        SandboxProviderContext ctx,
        SandboxProfileEntry profile,
        HashSet<string> readOnlySet,
        CancellationToken ct)
    {
        foreach (var seed in profile.SeedFiles ?? [])
        {
            async Task WriteAsync(string relOut, byte[] bytes)
            {
                await sandbox.WriteFileBytesAsync(relOut, bytes, ct).ConfigureAwait(false);
                if (seed.ReadOnly) readOnlySet.Add(relOut);
            }

            var (_, destRel) = SandboxConventions.ResolveJailedPosixPath(profile.Workdir, seed.DestinationPath);
            if (!string.IsNullOrWhiteSpace(seed.SourcePath))
            {
                foreach (var (hostPath, relOut) in EnumerateHostSeedFiles(ctx, seed, destRel))
                    await WriteAsync(relOut, await File.ReadAllBytesAsync(hostPath, ct).ConfigureAwait(false)).ConfigureAwait(false);
            }
            else if (await LoadStoredSeedAsync(ctx, seed, ct).ConfigureAwait(false) is { } stored)
            {
                await WriteAsync(destRel == "." ? stored.FileName : destRel, stored.Bytes).ConfigureAwait(false);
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
        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var seed in profile.SeedFiles ?? [])
        {
            var (destAbs, destRel) = SandboxConventions.ResolveJailedPosixPath(profile.Workdir, seed.DestinationPath);
            if (!string.IsNullOrWhiteSpace(seed.SourcePath))
            {
                foreach (var (_, relOut) in EnumerateHostSeedFiles(ctx, seed, destRel))
                    targets.Add(SandboxConventions.ResolveJailedPosixPath(profile.Workdir, relOut).AbsolutePath);
            }
            else if (!string.IsNullOrWhiteSpace(seed.FileStoreScope) && !string.IsNullOrWhiteSpace(seed.FileId) && destRel != ".")
            {
                targets.Add(destAbs);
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
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Failed to apply read-only permissions on seed files: {ErrorDetail(res)}");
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
public sealed class AzureAcaSandboxProvider : SandboxProviderBase
{
    public const string DefaultAuthScope = "https://dynamicsessions.io/.default";
    public const string DefaultShellApiVersion = "2025-02-02-preview";
    public const string DefaultCodeApiVersion = "2024-02-02-preview";
    public const string DefaultSessionWorkdir = "/mnt/data";

    private static readonly TimeSpan TokenRefreshBuffer = TimeSpan.FromMinutes(5);
    private static volatile AcaTokenAcquirer? s_defaultTokenAcquirer;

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

    public override string BackendName => "aca_sandbox";
    public override string BackendDescription => $"aca_sandbox ({_endpoint})";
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
        : base(ctx)
    {
        _getEnv = getEnv ?? Environment.GetEnvironmentVariable;
        _tokenAcquirer = tokenAcquirer;
        _useDefaultTokenAcquirer = useDefaultTokenAcquirer;
        _http = httpHandler is not null
            ? new HttpClient(httpHandler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(120) }
            : NoRedirectHttp.CreateClient(TimeSpan.FromSeconds(120));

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

    private protected override async Task<SandboxAcquireResult> AcquireUnderGateAsync(
        string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_endpoint))
            throw new SandboxException(SandboxErrorCode.ProviderError, "[sandboxes] backend='aca_sandbox' requires 'pool_management_endpoint' (or AZURE_ACA_SANDBOX_ENDPOINT).");
        CloudSandboxHelpers.ValidateCloudEgressPolicy(BackendName, Context.Binding, profile);

        var existing = await Context.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        var sandboxId = existing?.SandboxId ?? SandboxConventions.ComputeSandboxId(BackendName, agentName, threadKey, Context.OrgScope);
        bool created = existing is null;
        var effectiveProfile = ResolveEffectiveProfile(profile);
        var readOnlySet = CloudSandboxHelpers.LoadReadOnlyPaths(existing);
        var hooks = MintHooks(effectiveProfile, agentName, threadKey);
        try
        {
            var meta = new Dictionary<string, string>
            {
                ["endpoint"] = _endpoint,
                ["identifier"] = sandboxId,
                ["poolType"] = _poolType,
                ["apiVersion"] = _apiVersion
            };
            var lease = BuildLease(agentName, threadKey, effectiveProfile,
                SandboxConventions.ComputeProfileHash(effectiveProfile, Context.BaseDirectory),
                sandboxId, existing, CountMigrations(existing), meta);

            var sbx = new AcaSandbox(this, effectiveProfile, readOnlySet, lease, hooks);
            if (created)
                await CloudSandboxHelpers.ApplySeedFilesAsync(sbx, Context, effectiveProfile, readOnlySet, ct).ConfigureAwait(false);
            CloudSandboxHelpers.StoreReadOnlyPaths(meta, readOnlySet);

            await Context.LeaseStore.SaveAsync(lease, ct).ConfigureAwait(false);
            Activate(sbx);
            RecordAudit("lifecycle", agentName, threadKey, $"Acquired ACA Sandbox '{sandboxId}' on {_endpoint} (pool={_poolType}, api={_apiVersion}).");
            return new SandboxAcquireResult(sbx, lease, created, false);
        }
        catch
        {
            RevokeQuietly(hooks);
            throw;
        }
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
        if (resp.StatusCode == HttpStatusCode.Unauthorized && string.IsNullOrWhiteSpace(_apiKey))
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
            if (!delResp.IsSuccessStatusCode && delResp.StatusCode != HttpStatusCode.NotFound)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"Failed to purge ACA session file '{entry.Path}' (HTTP {(int)delResp.StatusCode}).");
        }
    }

    internal override Task DestroyBackendAsync(SandboxLeaseRef lease, bool purgeWorkspace, CancellationToken ct)
        => purgeWorkspace ? PurgeRemoteAcaSessionFilesAsync(lease.SandboxId, ct) : Task.CompletedTask;

    /// <summary>Dynamic Sessions expire on their own cooldown, so there is nothing to reap.</summary>
    public override Task<int> ReapIdleAsync(TimeSpan idleTtl, bool snapshotOnIdle, CancellationToken ct = default) => Task.FromResult(0);

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);
        _http.Dispose();
        _tokenLock.Dispose();
    }

    private sealed class AcaSandbox(
        AzureAcaSandboxProvider owner,
        SandboxProfileEntry profile,
        HashSet<string> readOnlySet,
        SandboxLeaseRef lease,
        SandboxRuntimeHooks? hooks) : SandboxBase(owner, profile, readOnlySet, lease, hooks)
    {
        private readonly AzureAcaSandboxProvider _provider = owner;

        public override async Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            var mergedEnv = CloudSandboxHelpers.BuildMergedRemoteEnv(Profile, Context.Binding, ActiveHooks, request.ExtraEnv);
            string url;
            string payloadJson;

            if (!_provider._isCodePool)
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

                sb.Append(CloudSandboxHelpers.BuildEnvExports(mergedEnv)).Append(request.Command);

                url = _provider.BuildUrl($"/executions?identifier={Uri.EscapeDataString(SandboxId)}");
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

                if (_provider._isV2025OrNewerApi)
                {
                    url = _provider.BuildUrl($"/executions?identifier={Uri.EscapeDataString(SandboxId)}");
                    payloadJson = JsonSerializer.Serialize(new
                    {
                        codeInputType = "inline",
                        executionType = "synchronous",
                        code = fullCode
                    });
                }
                else
                {
                    url = _provider.BuildUrl($"/code/execute?identifier={Uri.EscapeDataString(SandboxId)}");
                    payloadJson = JsonSerializer.Serialize(new
                    {
                        properties = new { codeInputType = "inline", executionType = "synchronous", code = fullCode }
                    });
                }
            }

            using var resp = await _provider.SendAuthenticatedAsync(() => new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
            }, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            sw.Stop();
            return ParseExecResponse(doc.RootElement, sw.ElapsedMilliseconds);
        }

        public override async Task<IReadOnlyList<SandboxFileEntry>> ListFilesAsync(string relativePath = ".", CancellationToken ct = default)
        {
            var (_, rel) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            var url = _provider.BuildUrl(_provider.BuildListPathAndQuery(SandboxId, rel));
            using var resp = await _provider.SendAuthenticatedAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return ParseFileListResponse(doc.RootElement, rel, _provider._isV2025OrNewerApi, ReadOnlyPaths);
        }

        public override async Task<byte[]> ReadFileBytesAsync(string relativePath, long maxBytes = 10 * 1024 * 1024, CancellationToken ct = default)
        {
            var (_, rel) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            if (rel == ".") throw new SandboxException(SandboxErrorCode.PathJailViolation, "Cannot read workspace root as file.");
            var url = _provider.BuildUrl(_provider.BuildDownloadPathAndQuery(SandboxId, rel));
            using var resp = await _provider.SendAuthenticatedAsync(
                () => new HttpRequestMessage(HttpMethod.Get, url),
                ct,
                HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound) throw new SandboxException(SandboxErrorCode.NotFound, $"File '{relativePath}' not found.");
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

        public override async Task WriteFileBytesAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            EnsureWritable(relativePath);
            var (_, rel) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            if (rel == ".") throw new SandboxException(SandboxErrorCode.PathJailViolation, "Cannot write workspace root as file.");
            var url = _provider.BuildUrl(_provider.BuildUploadPathAndQuery(SandboxId, rel));
            var uploadFileName = _provider._isV2025OrNewerApi ? SplitAcaPath(rel).Name : rel;
            var payload = bytes.ToArray();
            using var resp = await _provider.SendAuthenticatedAsync(() =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, url);
                var form = new MultipartFormDataContent();
                form.Add(new ByteArrayContent(payload), "file", uploadFileName);
                req.Content = form;
                return req;
            }, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
        }

        public override async Task<bool> DeleteFileAsync(string relativePath, CancellationToken ct = default)
        {
            EnsureWritable(relativePath, checkDescendants: true);
            var (_, rel) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            if (rel == ".") throw new SandboxException(SandboxErrorCode.PathJailViolation, "Cannot delete workspace root.");
            var url = _provider.BuildUrl(_provider.BuildDeletePathAndQuery(SandboxId, rel));
            using var resp = await _provider.SendAuthenticatedAsync(() => new HttpRequestMessage(HttpMethod.Delete, url), ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound) return false;
            if (!resp.IsSuccessStatusCode)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"Failed to delete '{relativePath}' (HTTP {(int)resp.StatusCode}).");
            return true;
        }

        public override async Task<byte[]> ExportWorkspaceTarGzAsync(CancellationToken ct = default)
        {
            var entries = await _provider.ListAllRegularFilesRecursiveAsync(SandboxId, ReadOnlyPaths, ct).ConfigureAwait(false);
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

        public override async Task ImportWorkspaceTarGzAsync(ReadOnlyMemory<byte> tarGzBytes, CancellationToken ct = default)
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

        public override async Task<SandboxLeaseRef> SnapshotAsync(CancellationToken ct = default)
        {
            if (Context.FileStore is null)
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    "ACA sandbox snapshotting requires a configured [files] FileStore to archive session files; refusing to fabricate an unbacked snapshot ID.");
            var tarGz = await ExportWorkspaceTarGzAsync(ct).ConfigureAwait(false);
            UpdateLease(await _provider.SaveArchiveSnapshotAsync(CurrentLease, tarGz, ct).ConfigureAwait(false));
            return CurrentLease;
        }
    }
}
