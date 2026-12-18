using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public sealed record CloudIdentityLease(
    string Token,
    string AgentName,
    string ThreadKey,
    SandboxCloudIdentityEntry Identity,
    DateTimeOffset ExpiresAtUtc);

public sealed record MintedAwsCredentials(string AccessKeyId, string SecretAccessKey, string SessionToken, DateTimeOffset ExpirationUtc);
public sealed record MintedBearerToken(string AccessToken, DateTimeOffset ExpirationUtc, string Resource);

public interface ICloudIdentityMinter
{
    Task<MintedAwsCredentials> MintAwsAsync(CloudIdentityLease lease, CancellationToken ct = default);
    Task<MintedBearerToken> MintAzureAsync(CloudIdentityLease lease, string resource, CancellationToken ct = default);
    Task<MintedBearerToken> MintGcpAsync(CloudIdentityLease lease, string scope, CancellationToken ct = default);
}

public sealed class IdentityMinterNotConfiguredException(string message) : InvalidOperationException(message);

/// <summary>
/// Default minter that calls configured cloud STS / IMDS / IAM token endpoints (AWS STS, Azure IMDS/Entra, GCP IAM).
/// Fails closed with <see cref="IdentityMinterNotConfiguredException"/> (HTTP 503) when no real token endpoint is configured
/// so synthetic bytes are never presented as valid cloud credentials in production.
/// </summary>
public sealed class HttpCloudIdentityMinter(HttpClient? http = null) : ICloudIdentityMinter
{
    private readonly HttpClient _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

    private static string AppendQuery(string endpoint, string queryParams)
    {
        var baseUri = endpoint.TrimEnd('/');
        var sep = baseUri.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{baseUri}{sep}{queryParams}";
    }

    public async Task<MintedAwsCredentials> MintAwsAsync(CloudIdentityLease lease, CancellationToken ct = default)
    {
        var exp = DateTimeOffset.UtcNow.AddSeconds(lease.Identity.TokenTtlSeconds);
        if (string.IsNullOrWhiteSpace(lease.Identity.AwsStsEndpoint))
            throw new IdentityMinterNotConfiguredException(
                "AWS cloud identity minter requires 'aws_sts_endpoint' (or a custom ICloudIdentityMinter); refusing to fabricate synthetic AWS credentials.");

        var url = AppendQuery(lease.Identity.AwsStsEndpoint,
            $"Action=AssumeRole&Version=2011-06-15" +
            $"&RoleArn={Uri.EscapeDataString(lease.Identity.AwsRoleArn ?? "")}" +
            $"&RoleSessionName={Uri.EscapeDataString($"aorg-{lease.AgentName}-{lease.ThreadKey}")}" +
            $"&DurationSeconds={lease.Identity.TokenTtlSeconds}");
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        var r = doc.RootElement;
        string sessionTok = r.TryGetProperty("Token", out var tEl) && tEl.GetString() is { } ts
            ? ts
            : r.TryGetProperty("SessionToken", out var stEl) ? stEl.GetString() ?? "" : "";
        return new MintedAwsCredentials(
            r.GetProperty("AccessKeyId").GetString() ?? "",
            r.GetProperty("SecretAccessKey").GetString() ?? "",
            sessionTok,
            r.TryGetProperty("Expiration", out var ex) && DateTimeOffset.TryParse(ex.GetString(), out var parsed) ? parsed : exp);
    }

    public async Task<MintedBearerToken> MintAzureAsync(CloudIdentityLease lease, string resource, CancellationToken ct = default)
    {
        var exp = DateTimeOffset.UtcNow.AddSeconds(lease.Identity.TokenTtlSeconds);
        if (string.IsNullOrWhiteSpace(lease.Identity.AzureTokenEndpoint))
            throw new IdentityMinterNotConfiguredException(
                "Azure cloud identity minter requires 'azure_token_endpoint' (or a custom ICloudIdentityMinter); refusing to fabricate synthetic Azure tokens.");

        var url = AppendQuery(lease.Identity.AzureTokenEndpoint,
            $"resource={Uri.EscapeDataString(resource)}&client_id={Uri.EscapeDataString(lease.Identity.AzureManagedIdentityClientId ?? "")}");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Metadata", "true");
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var r = doc.RootElement;
        return new MintedBearerToken(
            r.GetProperty("access_token").GetString() ?? "",
            r.TryGetProperty("expires_on", out var eo) && long.TryParse(eo.ToString(), out var unix)
                ? DateTimeOffset.FromUnixTimeSeconds(unix)
                : exp,
            resource);
    }

    public async Task<MintedBearerToken> MintGcpAsync(CloudIdentityLease lease, string scope, CancellationToken ct = default)
    {
        var exp = DateTimeOffset.UtcNow.AddSeconds(lease.Identity.TokenTtlSeconds);
        if (string.IsNullOrWhiteSpace(lease.Identity.GcpTokenEndpoint))
            throw new IdentityMinterNotConfiguredException(
                "GCP cloud identity minter requires 'gcp_token_endpoint' (or a custom ICloudIdentityMinter); refusing to fabricate synthetic GCP tokens.");

        var url = AppendQuery(lease.Identity.GcpTokenEndpoint,
            $"service_account={Uri.EscapeDataString(lease.Identity.GcpServiceAccount ?? "")}&scope={Uri.EscapeDataString(scope)}");
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return new MintedBearerToken(doc.RootElement.GetProperty("access_token").GetString() ?? "", exp, scope);
    }
}

/// <summary>Explicit test-only minter returning synthetic credentials for unit tests without a live STS/IMDS endpoint.</summary>
public sealed class SyntheticTestCloudIdentityMinter : ICloudIdentityMinter
{
    public Task<MintedAwsCredentials> MintAwsAsync(CloudIdentityLease lease, CancellationToken ct = default)
        => Task.FromResult(new MintedAwsCredentials(
            $"ASIA{Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToUpperInvariant()}",
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)),
            $"aorg-test-sts-{lease.AgentName}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant()}",
            DateTimeOffset.UtcNow.AddSeconds(lease.Identity.TokenTtlSeconds)));

    public Task<MintedBearerToken> MintAzureAsync(CloudIdentityLease lease, string resource, CancellationToken ct = default)
        => Task.FromResult(new MintedBearerToken(
            $"aorg-test-az-{lease.AgentName}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant()}",
            DateTimeOffset.UtcNow.AddSeconds(lease.Identity.TokenTtlSeconds),
            resource));

    public Task<MintedBearerToken> MintGcpAsync(CloudIdentityLease lease, string scope, CancellationToken ct = default)
        => Task.FromResult(new MintedBearerToken(
            $"aorg-test-gcp-{lease.AgentName}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant()}",
            DateTimeOffset.UtcNow.AddSeconds(lease.Identity.TokenTtlSeconds),
            scope));
}

/// <summary>
/// Local per-sandbox short-lived Cloud Workload Identity Broker implementing standard SDK hooks:
/// - AWS: `AWS_CONTAINER_CREDENTIALS_FULL_URI` + `AWS_CONTAINER_AUTHORIZATION_TOKEN`
/// - Azure: `IDENTITY_ENDPOINT` + `IDENTITY_HEADER`
/// - GCP: `AORG_GCP_IDENTITY_ENDPOINT` + `AORG_GCP_IDENTITY_TOKEN`
/// Immediately revokes tokens when a turn finishes or the sandbox is destroyed.
/// </summary>
public sealed class SandboxIdentityBroker : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, CloudIdentityLease> _leases = new(StringComparer.Ordinal);
    private readonly ICloudIdentityMinter _minter;
    private readonly Action<SandboxAuditEvent>? _onAudit;
    private readonly Task _acceptLoop;

    public int Port { get; }
    public string BindHost { get; }

    public SandboxIdentityBroker(
        IPAddress? bindAddress = null,
        int port = 0,
        ICloudIdentityMinter? minter = null,
        Action<SandboxAuditEvent>? onAudit = null)
    {
        var addr = bindAddress ?? IPAddress.Loopback;
        BindHost = addr.Equals(IPAddress.Any) ? "127.0.0.1" : addr.ToString();
        _minter = minter ?? new HttpCloudIdentityMinter();
        _onAudit = onAudit;
        _listener = new TcpListener(addr, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public string RegisterLease(string agentName, string threadKey, SandboxCloudIdentityEntry identity)
    {
        var token = "aorg_id_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(20)).ToLowerInvariant();
        _leases[token] = new CloudIdentityLease(
            token, agentName, threadKey, identity, DateTimeOffset.UtcNow.AddSeconds(identity.TokenTtlSeconds));
        return token;
    }

    public bool RevokeLease(string token) => _leases.TryRemove(token, out _);

    public Dictionary<string, string> BuildSandboxEnv(string leaseToken, SandboxCloudIdentityEntry identity, string? hostOverride = null)
    {
        var h = hostOverride ?? BindHost;
        var baseUrl = $"http://{h}:{Port}";
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(identity.AwsRoleArn))
        {
            env["AWS_CONTAINER_CREDENTIALS_FULL_URI"] = $"{baseUrl}/aws/credentials";
            env["AWS_CONTAINER_AUTHORIZATION_TOKEN"] = leaseToken;
            if (!string.IsNullOrWhiteSpace(identity.AwsRegion))
                env["AWS_REGION"] = identity.AwsRegion;
        }
        if (!string.IsNullOrWhiteSpace(identity.AzureManagedIdentityClientId))
        {
            env["IDENTITY_ENDPOINT"] = $"{baseUrl}/azure/token";
            env["IDENTITY_HEADER"] = leaseToken;
            env["AZURE_CLIENT_ID"] = identity.AzureManagedIdentityClientId;
        }
        if (!string.IsNullOrWhiteSpace(identity.GcpServiceAccount))
        {
            env["AORG_GCP_IDENTITY_ENDPOINT"] = $"{baseUrl}/gcp/token";
            env["AORG_GCP_IDENTITY_TOKEN"] = leaseToken;
        }
        return env;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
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
            client.ReceiveTimeout = 15_000;
            client.SendTimeout = 15_000;
            await using var stream = client.GetStream();
            var rawHead = new List<byte>(1024);
            var tmp = new byte[1024];
            int headerEnd = -1;
            while (headerEnd < 0 && rawHead.Count < 65536)
            {
                int n = await stream.ReadAsync(tmp, _cts.Token).ConfigureAwait(false);
                if (n <= 0) return;
                for (int i = 0; i < n; i++) rawHead.Add(tmp[i]);
                for (int i = Math.Max(0, rawHead.Count - n - 3); i <= rawHead.Count - 4; i++)
                {
                    if (rawHead[i] == '\r' && rawHead[i + 1] == '\n' && rawHead[i + 2] == '\r' && rawHead[i + 3] == '\n')
                    {
                        headerEnd = i;
                        break;
                    }
                }
            }
            if (headerEnd < 0) return;

            var text = Encoding.ASCII.GetString(rawHead.GetRange(0, headerEnd).ToArray());
            var lines = text.Split("\r\n");
            if (lines.Length == 0) return;
            var reqParts = lines[0].Split(' ');
            if (reqParts.Length < 2) return;
            var rawPath = reqParts[1];
            var qIdx = rawPath.IndexOf('?');
            var path = qIdx >= 0 ? rawPath[..qIdx] : rawPath;
            var query = qIdx >= 0 ? rawPath[(qIdx + 1)..] : "";

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].Length == 0) break;
                var sep = lines[i].IndexOf(':');
                if (sep > 0) headers[lines[i][..sep].Trim()] = lines[i][(sep + 1)..].Trim();
            }

            var token = ExtractToken(headers);
            if (token is null || !_leases.TryGetValue(token, out var lease) || lease.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            {
                await WriteJsonAsync(stream, 401, new { error = "Invalid, expired, or revoked sandbox identity lease." }, _cts.Token).ConfigureAwait(false);
                return;
            }

            try
            {
                if (path == "/aws/credentials")
                {
                    if (string.IsNullOrWhiteSpace(lease.Identity.AwsRoleArn))
                    {
                        await WriteJsonAsync(stream, 403, new { error = "AWS role not configured on profile." }, _cts.Token).ConfigureAwait(false);
                        return;
                    }
                    var creds = await _minter.MintAwsAsync(lease, _cts.Token).ConfigureAwait(false);
                    _onAudit?.Invoke(new SandboxAuditEvent(DateTimeOffset.UtcNow, "identity_mint", lease.AgentName, lease.ThreadKey,
                        $"Minted short-lived AWS credentials for {lease.Identity.AwsRoleArn} (ttl={lease.Identity.TokenTtlSeconds}s)",
                        new Dictionary<string, string> { ["provider"] = "aws", ["role"] = lease.Identity.AwsRoleArn }));
                    await WriteJsonAsync(stream, 200, new
                    {
                        AccessKeyId = creds.AccessKeyId,
                        SecretAccessKey = creds.SecretAccessKey,
                        Token = creds.SessionToken,
                        Expiration = creds.ExpirationUtc.ToString("O")
                    }, _cts.Token).ConfigureAwait(false);
                    return;
                }
                if (path == "/azure/token")
                {
                    if (string.IsNullOrWhiteSpace(lease.Identity.AzureManagedIdentityClientId))
                    {
                        await WriteJsonAsync(stream, 403, new { error = "Azure Managed Identity not configured on profile." }, _cts.Token).ConfigureAwait(false);
                        return;
                    }
                    var resource = ParseQueryParam(query, "resource") ?? "https://management.azure.com/";
                    var tok = await _minter.MintAzureAsync(lease, resource, _cts.Token).ConfigureAwait(false);
                    _onAudit?.Invoke(new SandboxAuditEvent(DateTimeOffset.UtcNow, "identity_mint", lease.AgentName, lease.ThreadKey,
                        $"Minted short-lived Azure MI token for client_id={lease.Identity.AzureManagedIdentityClientId}",
                        new Dictionary<string, string> { ["provider"] = "azure", ["resource"] = resource }));
                    await WriteJsonAsync(stream, 200, new
                    {
                        access_token = tok.AccessToken,
                        expires_on = tok.ExpirationUtc.ToUnixTimeSeconds().ToString(),
                        resource = tok.Resource,
                        token_type = "Bearer"
                    }, _cts.Token).ConfigureAwait(false);
                    return;
                }
                if (path == "/gcp/token")
                {
                    if (string.IsNullOrWhiteSpace(lease.Identity.GcpServiceAccount))
                    {
                        await WriteJsonAsync(stream, 403, new { error = "GCP service account not configured on profile." }, _cts.Token).ConfigureAwait(false);
                        return;
                    }
                    var scope = ParseQueryParam(query, "scope") ?? "https://www.googleapis.com/auth/cloud-platform";
                    var tok = await _minter.MintGcpAsync(lease, scope, _cts.Token).ConfigureAwait(false);
                    _onAudit?.Invoke(new SandboxAuditEvent(DateTimeOffset.UtcNow, "identity_mint", lease.AgentName, lease.ThreadKey,
                        $"Minted short-lived GCP token for {lease.Identity.GcpServiceAccount}",
                        new Dictionary<string, string> { ["provider"] = "gcp", ["serviceAccount"] = lease.Identity.GcpServiceAccount }));
                    await WriteJsonAsync(stream, 200, new
                    {
                        access_token = tok.AccessToken,
                        expires_in = Math.Max(1, (int)(tok.ExpirationUtc - DateTimeOffset.UtcNow).TotalSeconds),
                        token_type = "Bearer"
                    }, _cts.Token).ConfigureAwait(false);
                    return;
                }
                await WriteJsonAsync(stream, 404, new { error = "Unknown identity endpoint." }, _cts.Token).ConfigureAwait(false);
            }
            catch (IdentityMinterNotConfiguredException ex)
            {
                await WriteJsonAsync(stream, 503, new { error = ex.Message }, _cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(stream, 502, new { error = ex.Message }, _cts.Token).ConfigureAwait(false);
            }
        }
    }

    private static string? ExtractToken(Dictionary<string, string> headers)
    {
        if (headers.TryGetValue("X-IDENTITY-HEADER", out var az) && !string.IsNullOrWhiteSpace(az))
            return az.Trim();
        if (headers.TryGetValue("Authorization", out var auth) && !string.IsNullOrWhiteSpace(auth))
        {
            var trimmed = auth.Trim();
            return trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? trimmed[7..].Trim() : trimmed;
        }
        return null;
    }

    private static string? ParseQueryParam(string query, string key)
    {
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0 && string.Equals(part[..eq], key, StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return null;
    }

    private static async Task WriteJsonAsync(NetworkStream stream, int code, object payload, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {code} OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { await _acceptLoop.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}
