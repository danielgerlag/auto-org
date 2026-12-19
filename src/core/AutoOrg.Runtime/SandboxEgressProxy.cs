using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public sealed record EgressProxyLease(
    string Token,
    string AgentName,
    string ThreadKey,
    SandboxProfileEntry Profile);

/// <summary>
/// Redacts configured credential secret values (and their Basic-auth base64 encodings)
/// from sandbox command stdout/stderr as defense-in-depth when an upstream echoes back
/// injected credential headers.
/// </summary>
public static class SandboxSecretScrubber
{
    public const string RedactedPlaceholder = "[REDACTED]";

    public static string Scrub(string text, SandboxProfileEntry? profile)
    {
        if (string.IsNullOrEmpty(text) || profile?.Credentials is not { Count: > 0 })
            return text;

        var secrets = CollectSecrets(profile.Credentials);
        if (secrets.Count == 0)
            return text;

        var scrubbed = text;
        foreach (var secret in secrets)
            scrubbed = scrubbed.Replace(secret, RedactedPlaceholder, StringComparison.Ordinal);
        return scrubbed;
    }

    /// <summary>
    /// Scrubs secrets from a streaming line that may contain serialized JSON (such as JSON-RPC 2.0 MCP frames).
    /// Decodes JSON string values before redacting so secrets containing escaped quotes, backslashes, or
    /// <c>\uXXXX</c> sequences cannot bypass literal substring matching.
    /// </summary>
    public static string ScrubJsonLine(string line, SandboxProfileEntry? profile)
    {
        if (string.IsNullOrEmpty(line) || profile?.Credentials is not { Count: > 0 })
            return line;

        var secrets = CollectSecrets(profile.Credentials);
        if (secrets.Count == 0)
            return line;

        var trimmed = line.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(line);
                if (node is not null)
                {
                    bool changed = ScrubJsonNode(node, secrets);
                    if (changed)
                        return node.ToJsonString();
                    return line;
                }
            }
            catch (JsonException)
            {
                // Fall back to plain-text scrubbing for non-JSON lines.
            }
        }

        return ScrubWithSecrets(line, secrets);
    }

    private static string ScrubWithSecrets(string text, List<string> secrets)
    {
        var scrubbed = text;
        foreach (var secret in secrets)
            scrubbed = scrubbed.Replace(secret, RedactedPlaceholder, StringComparison.Ordinal);
        return scrubbed;
    }

    private static bool ScrubJsonNode(System.Text.Json.Nodes.JsonNode node, List<string> secrets)
    {
        bool changed = false;
        if (node is System.Text.Json.Nodes.JsonObject obj)
        {
            var keys = obj.Select(kv => kv.Key).ToList();
            foreach (var key in keys)
            {
                var child = obj[key];
                var scrubbedKey = ScrubWithSecrets(key, secrets);
                if (!string.Equals(scrubbedKey, key, StringComparison.Ordinal))
                {
                    obj.Remove(key);
                    obj[scrubbedKey] = child;
                    changed = true;
                }
                if (child is System.Text.Json.Nodes.JsonValue val && val.TryGetValue<string>(out var s))
                {
                    var scrubbedVal = ScrubWithSecrets(s, secrets);
                    if (!string.Equals(scrubbedVal, s, StringComparison.Ordinal))
                    {
                        obj[scrubbedKey] = scrubbedVal;
                        changed = true;
                    }
                }
                else if (child is not null && ScrubJsonNode(child, secrets))
                {
                    changed = true;
                }
            }
        }
        else if (node is System.Text.Json.Nodes.JsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                var child = arr[i];
                if (child is System.Text.Json.Nodes.JsonValue val && val.TryGetValue<string>(out var s))
                {
                    var scrubbedVal = ScrubWithSecrets(s, secrets);
                    if (!string.Equals(scrubbedVal, s, StringComparison.Ordinal))
                    {
                        arr[i] = scrubbedVal;
                        changed = true;
                    }
                }
                else if (child is not null && ScrubJsonNode(child, secrets))
                {
                    changed = true;
                }
            }
        }
        return changed;
    }

    public static SandboxExecResult ScrubExecResult(SandboxExecResult result, SandboxProfileEntry? profile)
    {
        if (profile?.Credentials is not { Count: > 0 })
            return result;

        var stdout = Scrub(result.Stdout, profile);
        var stderr = Scrub(result.Stderr, profile);
        if (ReferenceEquals(stdout, result.Stdout) && ReferenceEquals(stderr, result.Stderr))
            return result;

        return result with { Stdout = stdout, Stderr = stderr };
    }

    internal static List<string> CollectSecrets(IReadOnlyList<SandboxCredentialRuleEntry> rules)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            string? secret = null;
            if (!string.IsNullOrWhiteSpace(rule.SecretEnv))
            {
                var fromEnv = Environment.GetEnvironmentVariable(rule.SecretEnv);
                if (!string.IsNullOrEmpty(fromEnv)) secret = fromEnv;
            }
            secret ??= rule.SecretValue;
            if (string.IsNullOrEmpty(secret) || secret.Length < 4)
                continue;

            set.Add(secret);
            if (!string.IsNullOrWhiteSpace(rule.Scheme)
                && rule.Scheme.StartsWith("Basic:", StringComparison.OrdinalIgnoreCase))
            {
                var user = rule.Scheme["Basic:".Length..];
                var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{secret}"));
                if (encoded.Length >= 4)
                    set.Add(encoded);
            }
        }
        return set.OrderByDescending(s => s.Length).ToList();
    }
}

/// <summary>
/// Host-side Zero-Secret Egress Credential Proxy for agent sandboxes.
/// - Authenticates every request via per-sandbox lease token (`Proxy-Authorization: Basic base64("aorg:<token>")`).
/// - Supports stateless HMAC-SHA256 signed lease tokens when configured with a shared signing secret
///   (e.g. `AORG_CLUSTER_SECRET`) so multi-replica ClusterIP Services validate leases across replicas.
/// - Enforces profile `egress` policy (`deny_all` | `proxy_only` | `allow_all`) and `allowed_hosts`.
/// - Injects configured `credentials` headers on the wire using host-only secrets (secrets NEVER enter sandbox env).
/// - Supports optional proxy-hop TLS (`proxy_tls = true`) so lease tokens and gateway traffic stay encrypted in transit.
/// - Supports optional CA-backed TLS-terminating `CONNECT` (`proxy_tls_intercept = "credentials" | "all"`) for transparent
///   HTTPS credential injection, SNI/Host validation, and L7 auditing, plus `/_aorg_gateway/<rule>/...`.
/// </summary>
public sealed class SandboxEgressProxy : IAsyncDisposable
{
    public const string SignedTokenPrefix = "aorg_pxs1.";
    private static readonly TimeSpan DefaultLeaseTtl = TimeSpan.FromHours(1);
    private static readonly JsonSerializerOptions SignedJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, EgressProxyLease> _leases = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _revokedTokens = new(StringComparer.Ordinal);
    private readonly HttpClient _upstreamClient;
    private readonly Action<SandboxAuditEvent>? _onAudit;
    private readonly byte[]? _signingKey;
    private readonly TimeSpan _leaseTtl;
    private readonly Func<string, SandboxProfileEntry?>? _resolveProfile;
    private readonly Task _acceptLoop;
    private readonly ProxyCertificateAuthority? _ca;
    private readonly bool _ownsCa;
    private readonly IReadOnlyList<string>? _proxyTlsSans;

    public int Port { get; }
    public string BindHost { get; }
    public bool UsesSignedTokens => _signingKey is not null;
    public bool ProxyTlsEnabled { get; }
    public ProxyTlsInterceptMode TlsInterceptMode { get; }
    public string? CaCertificatePem => _ca?.CaCertificatePem;

    public SandboxEgressProxy(
        IPAddress? bindAddress = null,
        int port = 0,
        Action<SandboxAuditEvent>? onAudit = null,
        HttpMessageHandler? upstreamHandler = null,
        bool proxyTls = false,
        ProxyTlsInterceptMode tlsIntercept = ProxyTlsInterceptMode.Off,
        ProxyCertificateAuthority? certificateAuthority = null,
        IEnumerable<string>? proxyTlsSans = null,
        string? signingSecret = null,
        TimeSpan? leaseTtl = null,
        Func<string, SandboxProfileEntry?>? resolveProfile = null)
    {
        var addr = bindAddress ?? IPAddress.Loopback;
        BindHost = addr.Equals(IPAddress.Any) ? "127.0.0.1" : addr.ToString();
        _onAudit = onAudit;
        _signingKey = !string.IsNullOrWhiteSpace(signingSecret)
            ? DeriveSigningKey(signingSecret.Trim())
            : null;
        _leaseTtl = leaseTtl is { Ticks: > 0 } ttl ? ttl : DefaultLeaseTtl;
        _resolveProfile = resolveProfile;
        ProxyTlsEnabled = proxyTls;
        TlsInterceptMode = tlsIntercept;

        if (proxyTls || tlsIntercept != ProxyTlsInterceptMode.Off)
        {
            if (certificateAuthority is not null)
            {
                _ca = certificateAuthority;
                _ownsCa = false;
            }
            else
            {
                _ca = ProxyCertificateAuthority.CreateEphemeral();
                _ownsCa = true;
            }

            if (proxyTls)
            {
                var sans = new List<string>
                {
                    "127.0.0.1",
                    "::1",
                    "localhost",
                    "host.docker.internal",
                    "host.containers.internal",
                    BindHost
                };
                if (proxyTlsSans is not null)
                    sans.AddRange(proxyTlsSans);
                _proxyTlsSans = sans;
                // Warm and validate the initial proxy server certificate eagerly.
                _ = _ca.GetOrCreateServerCertificate("localhost", _proxyTlsSans);
            }
        }
        _upstreamClient = upstreamHandler is not null
            ? new HttpClient(upstreamHandler, disposeHandler: false)
            : new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2) });
        _upstreamClient.Timeout = TimeSpan.FromSeconds(60);

        _listener = new TcpListener(addr, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public string RegisterLease(string agentName, string threadKey, SandboxProfileEntry profile)
    {
        var token = _signingKey is not null
            ? CreateSignedToken(agentName, threadKey, profile, _signingKey, _leaseTtl)
            : "aorg_px_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(20)).ToLowerInvariant();
        _leases[token] = new EgressProxyLease(token, agentName, threadKey, profile);
        return token;
    }

    public bool RevokeLease(string token)
    {
        var removed = _leases.TryRemove(token, out _);
        if (token.StartsWith(SignedTokenPrefix, StringComparison.Ordinal))
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            // Prune expired revocation entries to bound memory.
            foreach (var kv in _revokedTokens)
                if (kv.Value <= now)
                    _revokedTokens.TryRemove(kv.Key, out _);
            var exp = TryReadSignedTokenExpiry(token) ?? (now + (long)_leaseTtl.TotalSeconds);
            if (_revokedTokens.TryAdd(token, exp))
                return true;
        }
        return removed;
    }

    private static byte[] DeriveSigningKey(string signingSecret)
        => SHA256.HashData(Encoding.UTF8.GetBytes($"aorg-sandbox-proxy-lease-v1:{signingSecret}"));

    private static string Base64UrlEncode(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryBase64UrlDecode(string input, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(input)) return false;
        foreach (var ch in input)
        {
            if (ch is '=' or '+' or '/' || char.IsWhiteSpace(ch))
                return false;
        }
        var s = input.Replace('-', '+').Replace('_', '/');
        var mod = s.Length % 4;
        if (mod == 1) return false;
        if (mod == 2) s += "==";
        else if (mod == 3) s += "=";
        try
        {
            var decoded = Convert.FromBase64String(s);
            if (!string.Equals(Base64UrlEncode(decoded), input, StringComparison.Ordinal))
                return false;
            bytes = decoded;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private sealed record SignedCredentialClaim(
        [property: JsonPropertyName("n")] string Name,
        [property: JsonPropertyName("h")] IReadOnlyList<string> Hosts,
        [property: JsonPropertyName("hd")] string Header,
        [property: JsonPropertyName("s")] string Scheme,
        [property: JsonPropertyName("se")] string? SecretEnv);

    private sealed record SignedLeasePayload(
        [property: JsonPropertyName("a")] string AgentName,
        [property: JsonPropertyName("t")] string ThreadKey,
        [property: JsonPropertyName("p")] string ProfileName,
        [property: JsonPropertyName("e")] string Egress,
        [property: JsonPropertyName("h")] IReadOnlyList<string>? AllowedHosts,
        [property: JsonPropertyName("c")] IReadOnlyList<SignedCredentialClaim>? Credentials,
        [property: JsonPropertyName("exp")] long ExpiresAtUnix,
        [property: JsonPropertyName("jti")] string Nonce);

    private static string CreateSignedToken(
        string agentName,
        string threadKey,
        SandboxProfileEntry profile,
        byte[] key,
        TimeSpan ttl)
    {
        var creds = profile.Credentials is { Count: > 0 }
            ? profile.Credentials.Select(c => new SignedCredentialClaim(
                c.Name,
                c.Hosts,
                c.Header,
                c.Scheme,
                c.SecretEnv)).ToList()
            : null;
        var payload = new SignedLeasePayload(
            AgentName: agentName,
            ThreadKey: threadKey,
            ProfileName: profile.Name,
            Egress: profile.Egress,
            AllowedHosts: profile.AllowedHosts is { Count: > 0 } ? profile.AllowedHosts : null,
            Credentials: creds,
            ExpiresAtUnix: DateTimeOffset.UtcNow.Add(ttl).ToUnixTimeSeconds(),
            Nonce: Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant());
        var payloadJson = JsonSerializer.SerializeToUtf8Bytes(payload, SignedJsonOptions);
        var payloadB64 = Base64UrlEncode(payloadJson);
        var signingInput = SignedTokenPrefix + payloadB64;
        var sig = HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(signingInput));
        return $"{signingInput}.{Base64UrlEncode(sig)}";
    }

    private static long? TryReadSignedTokenExpiry(string token)
    {
        if (!token.StartsWith(SignedTokenPrefix, StringComparison.Ordinal)) return null;
        var rest = token[SignedTokenPrefix.Length..];
        var dot = rest.IndexOf('.');
        if (dot <= 0) return null;
        if (!TryBase64UrlDecode(rest[..dot], out var payloadBytes)) return null;
        try
        {
            var payload = JsonSerializer.Deserialize<SignedLeasePayload>(payloadBytes, SignedJsonOptions);
            return payload?.ExpiresAtUnix;
        }
        catch { return null; }
    }

    private EgressProxyLease? TryValidateSignedToken(string token)
    {
        if (_signingKey is null || !token.StartsWith(SignedTokenPrefix, StringComparison.Ordinal))
            return null;

        var rest = token[SignedTokenPrefix.Length..];
        var dot = rest.IndexOf('.');
        if (dot <= 0 || dot == rest.Length - 1 || rest.IndexOf('.', dot + 1) >= 0)
            return null;

        var payloadB64 = rest[..dot];
        var sigB64 = rest[(dot + 1)..];
        if (!TryBase64UrlDecode(sigB64, out var providedSig))
            return null;

        var signingInput = SignedTokenPrefix + payloadB64;
        var expectedSig = HMACSHA256.HashData(_signingKey, Encoding.ASCII.GetBytes(signingInput));
        if (providedSig.Length != expectedSig.Length
            || !CryptographicOperations.FixedTimeEquals(providedSig, expectedSig))
            return null;

        if (!TryBase64UrlDecode(payloadB64, out var payloadBytes))
            return null;

        SignedLeasePayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<SignedLeasePayload>(payloadBytes, SignedJsonOptions);
        }
        catch { return null; }

        if (payload is null || payload.ExpiresAtUnix <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            return null;

        var localProfile = !string.IsNullOrWhiteSpace(payload.ProfileName)
            ? _resolveProfile?.Invoke(payload.ProfileName)
            : null;
        IReadOnlyList<SandboxCredentialRuleEntry>? credentials = null;
        if (payload.Credentials is { Count: > 0 })
        {
            credentials = payload.Credentials.Select(c =>
            {
                var localRule = localProfile?.Credentials?.FirstOrDefault(
                    r => string.Equals(r.Name, c.Name, StringComparison.OrdinalIgnoreCase));
                return new SandboxCredentialRuleEntry(
                    Name: c.Name,
                    Hosts: c.Hosts,
                    Header: string.IsNullOrWhiteSpace(c.Header) ? "Authorization" : c.Header,
                    Scheme: c.Scheme ?? "",
                    SecretEnv: c.SecretEnv,
                    SecretValue: localRule?.SecretValue);
            }).ToList();
        }

        var reconstructedProfile = new SandboxProfileEntry(
            Name: payload.ProfileName ?? "",
            Egress: string.IsNullOrWhiteSpace(payload.Egress) ? "deny_all" : payload.Egress,
            AllowedHosts: payload.AllowedHosts,
            Credentials: credentials);
        return new EgressProxyLease(token, payload.AgentName ?? "", payload.ThreadKey ?? "", reconstructedProfile);
    }

    private static string FormatUrlHost(string host)
    {
        var trimmed = host.Trim();
        return trimmed.Contains(':', StringComparison.Ordinal) && !trimmed.StartsWith('[')
            ? $"[{trimmed}]"
            : trimmed;
    }

    public string BuildProxyUrl(string token, string? hostOverride = null)
        => $"{(ProxyTlsEnabled ? "https" : "http")}://aorg:{token}@{FormatUrlHost(hostOverride ?? BindHost)}:{Port}";

    public string BuildGatewayUrl(string ruleName, string? hostOverride = null)
        => $"{(ProxyTlsEnabled ? "https" : "http")}://{FormatUrlHost(hostOverride ?? BindHost)}:{Port}/_aorg_gateway/{Uri.EscapeDataString(ruleName)}";

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { continue; }

            _ = Task.Run(() => HandleClientAsync(client), _cts.Token);
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            client.ReceiveTimeout = 30_000;
            client.SendTimeout = 30_000;
            await using var rawStream = client.GetStream();
            Stream clientStream = rawStream;
            SslStream? outerTls = null;
            try
            {
                if (ProxyTlsEnabled && _ca is not null)
                {
                    outerTls = new SslStream(rawStream, leaveInnerStreamOpen: true);
                    using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    hsCts.CancelAfter(TimeSpan.FromSeconds(30));
                    await outerTls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificateSelectionCallback = (_, _) => _ca.GetOrCreateServerCertificate("localhost", _proxyTlsSans),
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                    }, hsCts.Token).ConfigureAwait(false);
                    clientStream = outerTls;
                }

                using var headCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                headCts.CancelAfter(TimeSpan.FromSeconds(30));
                var (head, headErrCode, headErrMsg) = await ReadHttpHeadersAsync(clientStream, headCts.Token).ConfigureAwait(false);
                if (headErrCode is int hErr)
                {
                    await WriteSimpleResponseAsync(clientStream, hErr, headErrMsg ?? "Bad Request",
                        headErrMsg ?? "Invalid proxy request.", "", _cts.Token).ConfigureAwait(false);
                    return;
                }
                if (head is null) return;

                // Authenticate BEFORE sending 100 Continue or buffering any request body.
                var lease = Authenticate(head.Headers);
                if (lease is null)
                {
                    await WriteSimpleResponseAsync(clientStream, 407, "Proxy Authentication Required",
                        "Missing or revoked AutoOrg sandbox proxy lease token.",
                        "Proxy-Authenticate: Basic realm=\"AutoOrgSandbox\"\r\n", _cts.Token).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(head.Method, "CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleConnectAsync(clientStream, client, lease, head.Target, _cts.Token).ConfigureAwait(false);
                    return;
                }

                using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                bodyCts.CancelAfter(TimeSpan.FromSeconds(60));
                var (body, bodyErrCode, bodyErrMsg) = await ReadHttpBodyAsync(clientStream, head, allowChunked: false, bodyCts.Token).ConfigureAwait(false);
                if (bodyErrCode is int bErr)
                {
                    await WriteSimpleResponseAsync(clientStream, bErr, bodyErrMsg ?? "Bad Request",
                        bodyErrMsg ?? "Invalid proxy request body.", "", _cts.Token).ConfigureAwait(false);
                    return;
                }

                var req = new ParsedProxyRequest(head.Method, head.Target, head.Headers, body!);
                if (req.Target.StartsWith("/_aorg_gateway/", StringComparison.Ordinal))
                {
                    await HandleCredentialGatewayAsync(clientStream, lease, req, _cts.Token).ConfigureAwait(false);
                    return;
                }

                await HandleHttpForwardAsync(clientStream, lease, req, tlsIntercepted: false, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (AuthenticationException) { }
            catch (IOException) { }
            finally
            {
                if (outerTls is not null)
                {
                    try { await outerTls.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            }
        }
    }

    public static bool TryParseConnectAuthority(string authority, out string host, out int port)
        => TryParseConnectAuthority(authority, out host, out port, out _);

    private static bool TryParseConnectAuthority(string authority, out string host, out int port, out bool hasExplicitPort)
    {
        host = "";
        port = 443;
        hasExplicitPort = false;
        if (string.IsNullOrWhiteSpace(authority)) return false;
        var s = authority.Trim();
        if (s.StartsWith('['))
        {
            var close = s.IndexOf(']');
            if (close <= 1) return false;
            host = s[1..close];
            if (close + 1 < s.Length)
            {
                if (s[close + 1] != ':' || !int.TryParse(s[(close + 2)..], out port) || port is < 1 or > 65535)
                    return false;
                hasExplicitPort = true;
            }
            return ProxyCertificateAuthority.IsValidTlsHost(host);
        }
        var colon = s.LastIndexOf(':');
        if (colon > 0 && s.IndexOf(':') == colon)
        {
            host = s[..colon];
            if (!int.TryParse(s[(colon + 1)..], out port) || port is < 1 or > 65535)
                return false;
            hasExplicitPort = true;
            return ProxyCertificateAuthority.IsValidTlsHost(host);
        }
        host = s;
        return ProxyCertificateAuthority.IsValidTlsHost(host);
    }

    private bool ShouldInterceptConnect(SandboxProfileEntry profile, string host, int port)
    {
        if (_ca is null || TlsInterceptMode == ProxyTlsInterceptMode.Off)
            return false;
        if (TlsInterceptMode == ProxyTlsInterceptMode.All)
            return true;
        return FindMatchingCredentialRule(profile, host, port) is not null;
    }

    private async Task HandleConnectAsync(Stream clientStream, TcpClient client, EgressProxyLease lease, string authority, CancellationToken ct)
    {
        if (!TryParseConnectAuthority(authority, out var host, out var port))
        {
            await WriteSimpleResponseAsync(clientStream, 400, "Bad Request", $"Malformed CONNECT authority '{authority}'.", "", ct).ConfigureAwait(false);
            return;
        }

        if (!IsHostAllowed(lease.Profile, host, port))
        {
            EmitAudit("egress_deny", lease, $"CONNECT denied to {host}:{port} (egress={lease.Profile.Egress})",
                new Dictionary<string, string> { ["host"] = host, ["port"] = port.ToString(), ["method"] = "CONNECT" });
            await WriteSimpleResponseAsync(clientStream, 403, "Forbidden",
                $"AutoOrg sandbox egress policy denied host '{host}'.", "", ct).ConfigureAwait(false);
            return;
        }

        if (ShouldInterceptConnect(lease.Profile, host, port))
        {
            await HandleInterceptedConnectAsync(clientStream, lease, host, port, ct).ConfigureAwait(false);
            return;
        }

        EmitAudit("egress_allow", lease, $"CONNECT allowed to {host}:{port}",
            new Dictionary<string, string> { ["host"] = host, ["port"] = port.ToString(), ["method"] = "CONNECT" });

        using var upstream = new TcpClient();
        try
        {
            await upstream.ConnectAsync(host, port, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await WriteSimpleResponseAsync(clientStream, 502, "Bad Gateway", $"Upstream connect failed: {ex.Message}", "", ct).ConfigureAwait(false);
            return;
        }

        var established = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
        await clientStream.WriteAsync(established, ct).ConfigureAwait(false);
        await clientStream.FlushAsync(ct).ConfigureAwait(false);
        await using var upStream = upstream.GetStream();

        using var tunnelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task PipeHalfCloseAsync(Stream src, Stream dst, TcpClient? dstTcp, bool shutdownSslOnEof)
        {
            try
            {
                await src.CopyToAsync(dst, tunnelCts.Token).ConfigureAwait(false);
                await dst.FlushAsync(tunnelCts.Token).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                if (dstTcp is not null)
                {
                    try { dstTcp.Client.Shutdown(SocketShutdown.Send); } catch { }
                }
                else if (shutdownSslOnEof && dst is SslStream sslDst)
                {
                    try { await sslDst.ShutdownAsync().ConfigureAwait(false); } catch { }
                    tunnelCts.CancelAfter(TimeSpan.FromSeconds(5));
                }
            }
        }

        var c2u = PipeHalfCloseAsync(clientStream, upStream, upstream, shutdownSslOnEof: false);
        var u2c = PipeHalfCloseAsync(upStream, clientStream, ProxyTlsEnabled ? null : client, shutdownSslOnEof: ProxyTlsEnabled);
        await Task.WhenAll(c2u, u2c).ConfigureAwait(false);
    }

    private async Task HandleInterceptedConnectAsync(Stream clientStream, EgressProxyLease lease, string host, int port, CancellationToken ct)
    {
        var established = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
        await clientStream.WriteAsync(established, ct).ConfigureAwait(false);
        await clientStream.FlushAsync(ct).ConfigureAwait(false);

        var expectedHost = ProxyCertificateAuthority.NormalizeHost(host);
        await using var innerTls = new SslStream(clientStream, leaveInnerStreamOpen: true);
        try
        {
            using var innerHsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            innerHsCts.CancelAfter(TimeSpan.FromSeconds(30));
            await innerTls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificateSelectionCallback = (_, sniHost) =>
                {
                    if (!string.IsNullOrWhiteSpace(sniHost))
                    {
                        var normalizedSni = ProxyCertificateAuthority.NormalizeHost(sniHost);
                        if (!string.Equals(normalizedSni, expectedHost, StringComparison.OrdinalIgnoreCase))
                        {
                            EmitAudit("egress_deny", lease,
                                $"CONNECT TLS SNI mismatch: CONNECT host='{host}', SNI='{sniHost}'",
                                new Dictionary<string, string> { ["host"] = host, ["sni"] = sniHost, ["port"] = port.ToString(), ["method"] = "CONNECT", ["tls_intercept"] = "true" });
                            throw new AuthenticationException($"TLS SNI '{sniHost}' does not match CONNECT host '{host}'.");
                        }
                    }
                    return _ca!.GetOrCreateServerCertificate(host);
                },
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, innerHsCts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return;
        }

        using var innerHeadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        innerHeadCts.CancelAfter(TimeSpan.FromSeconds(30));
        var (innerHead, headErrCode, headErrMsg) = await ReadHttpHeadersAsync(innerTls, innerHeadCts.Token).ConfigureAwait(false);
        if (headErrCode is int hErr)
        {
            await WriteSimpleResponseAsync(innerTls, hErr, headErrMsg ?? "Bad Request",
                headErrMsg ?? "Invalid HTTPS request inside CONNECT tunnel.", "", ct).ConfigureAwait(false);
            return;
        }
        if (innerHead is null) return;

        if (innerHead.Headers.TryGetValue("Host", out var hostHeader) && !string.IsNullOrWhiteSpace(hostHeader))
        {
            if (!TryParseConnectAuthority(hostHeader, out var hdrHost, out var hdrPort, out var hdrHasPort)
                || !string.Equals(ProxyCertificateAuthority.NormalizeHost(hdrHost), expectedHost, StringComparison.OrdinalIgnoreCase)
                || (hdrHasPort && hdrPort != port))
            {
                EmitAudit("egress_deny", lease,
                    $"CONNECT Host header mismatch: CONNECT='{host}:{port}', Host='{hostHeader}'",
                    new Dictionary<string, string> { ["host"] = host, ["host_header"] = hostHeader, ["port"] = port.ToString(), ["method"] = innerHead.Method, ["tls_intercept"] = "true" });
                await WriteSimpleResponseAsync(innerTls, 403, "Forbidden",
                    $"Host header '{hostHeader}' does not match CONNECT authority '{host}:{port}'.", "", ct).ConfigureAwait(false);
                return;
            }
        }

        string targetUrl;
        if (innerHead.Target.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            EmitAudit("egress_deny", lease,
                $"CONNECT rejected plaintext http:// target inside HTTPS tunnel for '{host}:{port}'",
                new Dictionary<string, string> { ["host"] = host, ["port"] = port.ToString(), ["method"] = innerHead.Method, ["tls_intercept"] = "true" });
            await WriteSimpleResponseAsync(innerTls, 403, "Forbidden",
                "Plaintext http:// request URI is forbidden inside an intercepted HTTPS CONNECT tunnel.", "", ct).ConfigureAwait(false);
            return;
        }
        if (innerHead.Target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(innerHead.Target, UriKind.Absolute, out var absUri)
                || !string.Equals(ProxyCertificateAuthority.NormalizeHost(absUri.Host), expectedHost, StringComparison.OrdinalIgnoreCase)
                || absUri.Port != port)
            {
                EmitAudit("egress_deny", lease,
                    $"CONNECT target URI authority mismatch: CONNECT='{host}:{port}', target='{innerHead.Target}'",
                    new Dictionary<string, string> { ["host"] = host, ["port"] = port.ToString(), ["method"] = innerHead.Method, ["tls_intercept"] = "true" });
                await WriteSimpleResponseAsync(innerTls, 403, "Forbidden",
                    $"Request URI authority does not match CONNECT authority '{host}:{port}'.", "", ct).ConfigureAwait(false);
                return;
            }
            targetUrl = absUri.ToString();
        }
        else
        {
            var path = innerHead.Target.StartsWith('/') ? innerHead.Target : "/" + innerHead.Target;
            var portSuffix = port == 443 ? "" : $":{port}";
            targetUrl = $"https://{FormatUrlHost(host)}{portSuffix}{path}";
        }

        using var innerBodyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        innerBodyCts.CancelAfter(TimeSpan.FromSeconds(60));
        var (innerBody, bodyErrCode, bodyErrMsg) = await ReadHttpBodyAsync(innerTls, innerHead, allowChunked: true, innerBodyCts.Token).ConfigureAwait(false);
        if (bodyErrCode is int bErr)
        {
            await WriteSimpleResponseAsync(innerTls, bErr, bodyErrMsg ?? "Bad Request",
                bodyErrMsg ?? "Invalid HTTPS request body inside CONNECT tunnel.", "", ct).ConfigureAwait(false);
            return;
        }

        var innerReq = new ParsedProxyRequest(innerHead.Method, targetUrl, innerHead.Headers, innerBody!);
        await HandleHttpForwardAsync(innerTls, lease, innerReq, tlsIntercepted: true, ct).ConfigureAwait(false);
    }

    private async Task HandleCredentialGatewayAsync(Stream clientStream, EgressProxyLease lease, ParsedProxyRequest req, CancellationToken ct)
    {
        // Route: /_aorg_gateway/<ruleName>[/<upstreamPath>[?query]]
        var rest = req.Target["/_aorg_gateway/".Length..];
        var slash = rest.IndexOf('/');
        var ruleName = Uri.UnescapeDataString(slash >= 0 ? rest[..slash] : rest);
        var upstreamPath = slash >= 0 ? rest[slash..] : "/";

        var rule = lease.Profile.Credentials?.FirstOrDefault(c => string.Equals(c.Name, ruleName, StringComparison.OrdinalIgnoreCase));
        if (rule is null)
        {
            EmitAudit("egress_deny", lease, $"Gateway denied unknown credential rule '{ruleName}'",
                new Dictionary<string, string> { ["rule"] = ruleName, ["method"] = req.Method });
            await WriteSimpleResponseAsync(clientStream, 403, "Forbidden",
                $"Credential gateway rule '{ruleName}' is not authorized for this sandbox.", "", ct).ConfigureAwait(false);
            return;
        }

        // Resolve target host (default rule.Hosts[0], or X-Aorg-Target-Host validated strictly against rule.Hosts)
        var requestedHost = req.Headers.TryGetValue("X-Aorg-Target-Host", out var th) && !string.IsNullOrWhiteSpace(th)
            ? th.Trim()
            : rule.Hosts[0].Trim();
        if (requestedHost.StartsWith("*.", StringComparison.Ordinal))
        {
            await WriteSimpleResponseAsync(clientStream, 400, "Bad Request",
                "Wildcard credential rule requires an explicit X-Aorg-Target-Host header.", "", ct).ConfigureAwait(false);
            return;
        }
        var requestedHttp = req.Headers.TryGetValue("X-Aorg-Target-Scheme", out var ts)
            && string.Equals(ts.Trim(), "http", StringComparison.OrdinalIgnoreCase);
        var targetScheme = requestedHttp ? "http" : "https";
        if (!Uri.TryCreate($"{targetScheme}://{requestedHost}{upstreamPath}", UriKind.Absolute, out var targetUri))
        {
            await WriteSimpleResponseAsync(clientStream, 400, "Bad Request", $"Invalid gateway upstream URI for host '{requestedHost}'.", "", ct).ConfigureAwait(false);
            return;
        }
        if (requestedHttp && !IsLoopbackHost(targetUri.Host))
        {
            EmitAudit("egress_deny", lease, $"Gateway denied plaintext HTTP downgrade to non-loopback host '{targetUri.Host}' for rule '{rule.Name}'",
                new Dictionary<string, string> { ["host"] = targetUri.Host, ["rule"] = rule.Name, ["method"] = req.Method });
            await WriteSimpleResponseAsync(clientStream, 400, "Bad Request",
                "X-Aorg-Target-Scheme: http is only permitted for loopback hosts; upstream credentials require HTTPS.", "", ct).ConfigureAwait(false);
            return;
        }

        if (!rule.Hosts.Any(p => HostMatches(p, targetUri.Host, targetUri.Port)) || !IsHostAllowed(lease.Profile, targetUri.Host, targetUri.Port))
        {
            EmitAudit("egress_deny", lease, $"Gateway denied host '{targetUri.Host}:{targetUri.Port}' for rule '{rule.Name}'",
                new Dictionary<string, string> { ["host"] = targetUri.Host, ["rule"] = rule.Name, ["method"] = req.Method });
            await WriteSimpleResponseAsync(clientStream, 403, "Forbidden",
                $"Host '{targetUri.Host}' is not permitted by credential rule '{rule.Name}'.", "", ct).ConfigureAwait(false);
            return;
        }

        var gatewayReq = req with { Target = targetUri.ToString() };
        await HandleHttpForwardAsync(clientStream, lease, gatewayReq, tlsIntercepted: false, ct).ConfigureAwait(false);
    }

    private async Task HandleHttpForwardAsync(Stream clientStream, EgressProxyLease lease, ParsedProxyRequest req, bool tlsIntercepted, CancellationToken ct)
    {
        if (!Uri.TryCreate(req.Target, UriKind.Absolute, out var targetUri)
            || (targetUri.Scheme != "http" && targetUri.Scheme != "https"))
        {
            await WriteSimpleResponseAsync(clientStream, 400, "Bad Request",
                $"Expected absolute HTTP/HTTPS URI (got '{req.Target}').", "", ct).ConfigureAwait(false);
            return;
        }

        if (!IsHostAllowed(lease.Profile, targetUri.Host, targetUri.Port))
        {
            EmitAudit("egress_deny", lease, $"{req.Method} denied to {targetUri.Host}:{targetUri.Port}",
                new Dictionary<string, string> { ["host"] = targetUri.Host, ["port"] = targetUri.Port.ToString(), ["method"] = req.Method });
            await WriteSimpleResponseAsync(clientStream, 403, "Forbidden",
                $"AutoOrg sandbox egress policy denied host '{targetUri.Host}'.", "", ct).ConfigureAwait(false);
            return;
        }

        using var outMsg = new HttpRequestMessage(new HttpMethod(req.Method), targetUri);
        if (req.Body.Length > 0)
            outMsg.Content = new ByteArrayContent(req.Body);

        foreach (var (hk, hv) in req.Headers)
        {
            if (hk.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
                || hk.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)
                || hk.Equals("Connection", StringComparison.OrdinalIgnoreCase)
                || hk.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                || hk.Equals("Expect", StringComparison.OrdinalIgnoreCase)
                || hk.Equals("X-Aorg-Proxy-Token", StringComparison.OrdinalIgnoreCase)
                || hk.Equals("X-Aorg-Target-Host", StringComparison.OrdinalIgnoreCase)
                || hk.Equals("X-Aorg-Target-Scheme", StringComparison.OrdinalIgnoreCase)
                || hk.Equals("Host", StringComparison.OrdinalIgnoreCase)
                || hk.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!outMsg.Headers.TryAddWithoutValidation(hk, hv))
                outMsg.Content?.Headers.TryAddWithoutValidation(hk, hv);
        }

        // Inject zero-secret credentials on the wire when host matches a rule.
        var matchedRule = FindMatchingCredentialRule(lease.Profile, targetUri.Host, targetUri.Port);
        string? injectedRuleName = null;
        if (matchedRule is not null)
        {
            var secret = ResolveRuleSecret(matchedRule);
            if (!string.IsNullOrEmpty(secret))
            {
                string headerVal;
                if (matchedRule.Scheme.StartsWith("Basic:", StringComparison.OrdinalIgnoreCase))
                {
                    var user = matchedRule.Scheme["Basic:".Length..];
                    var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{secret}"));
                    headerVal = $"Basic {encoded}";
                }
                else
                {
                    headerVal = string.IsNullOrWhiteSpace(matchedRule.Scheme)
                        ? secret
                        : $"{matchedRule.Scheme} {secret}";
                }
                outMsg.Headers.Remove(matchedRule.Header);
                outMsg.Headers.TryAddWithoutValidation(matchedRule.Header, headerVal);
                injectedRuleName = matchedRule.Name;
            }
        }

        var auditAttrs = new Dictionary<string, string>
        {
            ["host"] = targetUri.Host,
            ["port"] = targetUri.Port.ToString(),
            ["method"] = req.Method,
            ["credential"] = injectedRuleName ?? ""
        };
        if (tlsIntercepted)
            auditAttrs["tls_intercept"] = "true";

        EmitAudit("egress_allow", lease,
            injectedRuleName is not null
                ? $"{req.Method} {targetUri.Host}:{targetUri.Port} (credential={injectedRuleName}{(tlsIntercepted ? ", tls_intercept" : "")})"
                : $"{req.Method} {targetUri.Host}:{targetUri.Port}{(tlsIntercepted ? " (tls_intercept)" : "")}",
            auditAttrs);

        HttpResponseMessage resp;
        try
        {
            resp = await _upstreamClient.SendAsync(outMsg, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await WriteSimpleResponseAsync(clientStream, 502, "Bad Gateway", $"Upstream error: {ex.Message}", "", ct).ConfigureAwait(false);
            return;
        }

        using (resp)
        {
            bool isHead = string.Equals(req.Method, "HEAD", StringComparison.OrdinalIgnoreCase);
            bool isBodyless = isHead || (int)resp.StatusCode is 204 or 304 or (>= 100 and < 200);
            if (!isBodyless && resp.Content.Headers.ContentLength is long cl && cl > MaxProxyResponseBytes)
            {
                await WriteSimpleResponseAsync(clientStream, 502, "Bad Gateway",
                    $"Upstream response exceeded maximum allowed size ({MaxProxyResponseBytes} bytes).", "", ct).ConfigureAwait(false);
                return;
            }
            byte[] respBody = [];
            if (!isBodyless)
            {
                try
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readCts.CancelAfter(TimeSpan.FromSeconds(60));
                    await using var upStream = await resp.Content.ReadAsStreamAsync(readCts.Token).ConfigureAwait(false);
                    using var ms = new MemoryStream();
                    var copyBuf = new byte[32 * 1024];
                    long total = 0;
                    while (true)
                    {
                        int n = await upStream.ReadAsync(copyBuf, readCts.Token).ConfigureAwait(false);
                        if (n <= 0) break;
                        total += n;
                        if (total > MaxProxyResponseBytes)
                        {
                            await WriteSimpleResponseAsync(clientStream, 502, "Bad Gateway",
                                $"Upstream response exceeded maximum allowed size ({MaxProxyResponseBytes} bytes).", "", ct).ConfigureAwait(false);
                            return;
                        }
                        ms.Write(copyBuf, 0, n);
                    }
                    respBody = ms.ToArray();
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await WriteSimpleResponseAsync(clientStream, 504, "Gateway Timeout", "Timed out reading upstream response body.", "", ct).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex)
                {
                    await WriteSimpleResponseAsync(clientStream, 502, "Bad Gateway", $"Upstream read error: {ex.Message}", "", ct).ConfigureAwait(false);
                    return;
                }
            }
            var sb = new StringBuilder();
            sb.Append($"HTTP/1.1 {(int)resp.StatusCode} {resp.ReasonPhrase ?? resp.StatusCode.ToString()}\r\n");
            foreach (var h in resp.Headers)
            {
                if (h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                    || h.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)) continue;
                sb.Append($"{h.Key}: {string.Join(", ", h.Value)}\r\n");
            }
            long? headContentLength = null;
            foreach (var h in resp.Content.Headers)
            {
                if (h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    if (isHead && resp.Content.Headers.ContentLength is long hcl)
                        headContentLength = hcl;
                    continue;
                }
                sb.Append($"{h.Key}: {string.Join(", ", h.Value)}\r\n");
            }
            if (isHead)
            {
                if (headContentLength is long hcl)
                    sb.Append($"Content-Length: {hcl}\r\n");
            }
            else if (!isBodyless)
            {
                sb.Append($"Content-Length: {respBody.Length}\r\n");
            }
            sb.Append("Connection: close\r\n\r\n");
            var headBytes = Encoding.ASCII.GetBytes(sb.ToString());
            await clientStream.WriteAsync(headBytes, ct).ConfigureAwait(false);
            if (!isBodyless && respBody.Length > 0)
                await clientStream.WriteAsync(respBody, ct).ConfigureAwait(false);
            await clientStream.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private static bool IsLoopbackHost(string host)
    {
        var h = host.Trim().Trim('[', ']');
        if (string.Equals(h, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(h, out var ip) && IPAddress.IsLoopback(ip);
    }

    public static bool IsHostAllowed(SandboxProfileEntry profile, string host, int port)
    {
        var policy = profile.Egress.Trim().ToLowerInvariant();
        if (policy == "allow_all") return true;
        if (policy == "deny_all") return false;

        var candidates = new List<string>();
        if (profile.AllowedHosts is { Count: > 0 }) candidates.AddRange(profile.AllowedHosts);
        if (profile.Credentials is { Count: > 0 })
            foreach (var c in profile.Credentials)
                candidates.AddRange(c.Hosts);

        foreach (var pattern in candidates)
            if (HostMatches(pattern, host, port))
                return true;
        return false;
    }

    public static SandboxCredentialRuleEntry? FindMatchingCredentialRule(SandboxProfileEntry profile, string host, int port)
    {
        if (profile.Credentials is null) return null;
        foreach (var rule in profile.Credentials)
            foreach (var pattern in rule.Hosts)
                if (HostMatches(pattern, host, port))
                    return rule;
        return null;
    }

    public static bool HostMatches(string pattern, string host, int port)
    {
        var pat = pattern.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(pat)) return false;
        var h = host.Trim().ToLowerInvariant();
        var hostPort = $"{h}:{port}";
        if (pat == hostPort || pat == h) return true;
        if (pat.StartsWith("*.", StringComparison.Ordinal))
        {
            var suffix = pat[1..]; // ".example.com"
            return h.EndsWith(suffix, StringComparison.Ordinal) && h.Length > suffix.Length;
        }
        return false;
    }

    private static string? ResolveRuleSecret(SandboxCredentialRuleEntry rule)
    {
        if (!string.IsNullOrWhiteSpace(rule.SecretEnv))
        {
            var fromEnv = Environment.GetEnvironmentVariable(rule.SecretEnv);
            if (!string.IsNullOrEmpty(fromEnv)) return fromEnv;
        }
        return rule.SecretValue;
    }

    private EgressProxyLease? Authenticate(Dictionary<string, string> headers)
    {
        if (headers.TryGetValue("X-Aorg-Proxy-Token", out var directTok) && !string.IsNullOrWhiteSpace(directTok))
            return ResolveLeaseToken(directTok.Trim());

        var raw = headers.TryGetValue("Proxy-Authorization", out var pa) && !string.IsNullOrWhiteSpace(pa)
            ? pa
            : headers.TryGetValue("Authorization", out var auth) ? auth : null;
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var parts = raw.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) return null;
        string? token = null;
        if (parts[0].Equals("Basic", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(parts[1]));
                var sep = decoded.IndexOf(':');
                token = sep >= 0 ? decoded[(sep + 1)..] : decoded;
            }
            catch { return null; }
        }
        else if (parts[0].Equals("Bearer", StringComparison.OrdinalIgnoreCase))
        {
            token = parts[1].Trim();
        }
        return token is not null ? ResolveLeaseToken(token) : null;
    }

    private EgressProxyLease? ResolveLeaseToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || _revokedTokens.ContainsKey(token))
            return null;
        if (_leases.TryGetValue(token, out var lease))
        {
            if (token.StartsWith(SignedTokenPrefix, StringComparison.Ordinal))
            {
                var exp = TryReadSignedTokenExpiry(token);
                if (exp is null || exp.Value <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                {
                    _leases.TryRemove(token, out _);
                    return null;
                }
            }
            return lease;
        }
        return TryValidateSignedToken(token);
    }

    private void EmitAudit(string kind, EgressProxyLease lease, string summary, Dictionary<string, string> attrs)
        => _onAudit?.Invoke(new SandboxAuditEvent(DateTimeOffset.UtcNow, kind, lease.AgentName, lease.ThreadKey, summary, attrs));

    public const int MaxProxyBodyBytes = 10 * 1024 * 1024;
    public const int MaxProxyResponseBytes = 50 * 1024 * 1024;

    private sealed record ParsedProxyHeaders(string Method, string Target, Dictionary<string, string> Headers, List<byte> Buffer, int BodyOffset);
    private sealed record ParsedProxyRequest(string Method, string Target, Dictionary<string, string> Headers, byte[] Body);

    private static async Task<(ParsedProxyHeaders? Head, int? ErrorCode, string? ErrorMessage)> ReadHttpHeadersAsync(
        Stream stream,
        CancellationToken ct)
    {
        var buf = new List<byte>(1024);
        var tmp = new byte[1024];
        int headerEnd = -1;
        while (headerEnd < 0 && buf.Count < 65536)
        {
            int n = await stream.ReadAsync(tmp, ct).ConfigureAwait(false);
            if (n <= 0) return (null, null, null);
            for (int i = 0; i < n; i++) buf.Add(tmp[i]);
            headerEnd = FindHeaderEnd(buf);
        }
        if (headerEnd < 0) return (null, 431, "Request Header Fields Too Large");

        var headText = Encoding.ASCII.GetString(buf.GetRange(0, headerEnd).ToArray());
        var lines = headText.Split("\r\n");
        if (lines.Length == 0) return (null, 400, "Bad Request");
        var reqLine = lines[0].Split(' ', 3);
        if (reqLine.Length < 2) return (null, 400, "Bad Request");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            var sep = lines[i].IndexOf(':');
            if (sep <= 0) continue;
            var key = lines[i][..sep].Trim();
            var val = lines[i][(sep + 1)..].Trim();
            if (headers.TryGetValue(key, out var prev))
            {
                if (key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                    return (null, 400, "Duplicate Host header");
                if (key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && !string.Equals(prev, val, StringComparison.Ordinal))
                    return (null, 400, "Conflicting Content-Length headers");
            }
            headers[key] = val;
        }

        return (new ParsedProxyHeaders(reqLine[0], reqLine[1], headers, buf, headerEnd + 4), null, null);
    }

    private static async Task<(byte[]? Body, int? ErrorCode, string? ErrorMessage)> ReadHttpBodyAsync(
        Stream stream,
        ParsedProxyHeaders head,
        bool allowChunked,
        CancellationToken ct)
    {
        var headers = head.Headers;
        var buf = head.Buffer;
        var bodyStart = head.BodyOffset;
        bool hasChunked = headers.TryGetValue("Transfer-Encoding", out var te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase);
        if (hasChunked && !allowChunked)
            return (null, 411, "Length Required (chunked Transfer-Encoding is not supported; supply Content-Length)");

        long contentLength = 0;
        if (!hasChunked && headers.TryGetValue("Content-Length", out var clStr))
        {
            if (!long.TryParse(clStr.Trim(), out contentLength) || contentLength < 0)
                return (null, 400, "Invalid Content-Length header");
            if (contentLength > MaxProxyBodyBytes)
                return (null, 413, $"Payload Too Large (max {MaxProxyBodyBytes} bytes)");
        }

        // Only emit 100 Continue AFTER auth and body framing/size checks have passed.
        if (headers.TryGetValue("Expect", out var expectVal) && expectVal.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
        {
            await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        if (hasChunked)
            return await ReadChunkedBodyAsync(stream, buf, bodyStart, ct).ConfigureAwait(false);

        using var ms = new MemoryStream();
        int preRead = (int)Math.Min(contentLength, buf.Count - bodyStart);
        if (preRead > 0)
            ms.Write(buf.GetRange(bodyStart, preRead).ToArray(), 0, preRead);

        var chunk = new byte[16 * 1024];
        while (ms.Length < contentLength)
        {
            int toRead = (int)Math.Min(chunk.Length, contentLength - ms.Length);
            int n = await stream.ReadAsync(chunk.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (n <= 0)
                return (null, 400, "Unexpected EOF while reading request body");
            ms.Write(chunk, 0, n);
        }
        return (ms.ToArray(), null, null);
    }

    private static async Task<(byte[]? Body, int? ErrorCode, string? ErrorMessage)> ReadChunkedBodyAsync(
        Stream stream,
        List<byte> buf,
        int offset,
        CancellationToken ct)
    {
        var tmp = new byte[8192];
        async Task<bool> FillMoreAsync()
        {
            int n = await stream.ReadAsync(tmp, ct).ConfigureAwait(false);
            if (n <= 0) return false;
            for (int i = 0; i < n; i++) buf.Add(tmp[i]);
            return true;
        }

        using var decoded = new MemoryStream();
        while (true)
        {
            int crlf;
            while (true)
            {
                crlf = -1;
                for (int i = offset; i <= buf.Count - 2; i++)
                {
                    if (buf[i] == '\r' && buf[i + 1] == '\n') { crlf = i; break; }
                }
                if (crlf >= 0) break;
                if (buf.Count - offset > 8192 || !await FillMoreAsync().ConfigureAwait(false))
                    return (null, 400, "Malformed chunked transfer encoding");
            }
            var sizeLine = Encoding.ASCII.GetString(buf.GetRange(offset, crlf - offset).ToArray());
            var semi = sizeLine.IndexOf(';');
            if (semi >= 0) sizeLine = sizeLine[..semi];
            if (!int.TryParse(sizeLine.Trim(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var chunkSize) || chunkSize < 0)
                return (null, 400, "Invalid chunk size");
            offset = crlf + 2;
            if (chunkSize == 0)
                return (decoded.ToArray(), null, null);
            if (decoded.Length + chunkSize > MaxProxyBodyBytes)
                return (null, 413, $"Payload Too Large (max {MaxProxyBodyBytes} bytes)");

            while (buf.Count - offset < chunkSize + 2)
            {
                if (!await FillMoreAsync().ConfigureAwait(false))
                    return (null, 400, "Unexpected EOF in chunked body");
            }
            decoded.Write(buf.GetRange(offset, chunkSize).ToArray(), 0, chunkSize);
            offset += chunkSize + 2;
            if (offset > 0)
            {
                buf.RemoveRange(0, offset);
                offset = 0;
            }
        }
    }

    private static int FindHeaderEnd(List<byte> buf)
    {
        for (int i = 0; i <= buf.Count - 4; i++)
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                return i;
        return -1;
    }

    private static async Task WriteSimpleResponseAsync(Stream stream, int code, string reason, string body, string extraHeaders, CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {code} {reason}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\n{extraHeaders}Connection: close\r\n\r\n");
        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { await _acceptLoop.ConfigureAwait(false); } catch { }
        _upstreamClient.Dispose();
        if (_ownsCa)
            try { _ca?.Dispose(); } catch { }
        _cts.Dispose();
    }
}
