using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Sandbox.E2B;

public static class E2BSandboxProviders
{
    public static void Register()
        => AgentSandboxFactory.Register("e2b", ctx => new E2BSandboxProvider(ctx));
}

/// <summary>
/// E2B platform API and envd adapter. Platform credentials and per-sandbox envd tokens are kept
/// separate: only the latter are retained by an active sandbox instance.
/// </summary>
public sealed class E2BSandboxProvider : IAgentSandboxProvider
{
    private const string DefaultApiUrl = "https://api.e2b.app";
    private const string ProcessUrl = "https://sandbox.e2b.app";
    private const string DenyAllIpv4 = "0.0.0.0/0";
    private const int DefaultSandboxTimeoutSeconds = 300;

    private sealed class E2BStaleSandboxException(HttpStatusCode statusCode, string message)
        : Exception(message)
    {
        public HttpStatusCode StatusCode { get; } = statusCode;
    }

    private sealed record E2BNetworkPolicy(
        bool AllowInternetAccess,
        string[] AllowOut,
        string[] DenyOut);

    private readonly SandboxProviderContext _ctx;
    private readonly string _apiUrl;
    private readonly string? _apiKey;
    private readonly int _sandboxTimeoutSeconds;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly ConcurrentDictionary<string, E2BSandbox> _active = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sandboxLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<SandboxAuditEvent> _audit = new();

    public string BackendName => "e2b";
    public string BackendDescription => $"e2b ({_apiUrl})";
    internal Func<string, CancellationToken, Task<IPAddress[]>>? ProxyHostResolver { get; set; }

    public E2BSandboxProvider(SandboxProviderContext ctx)
        : this(ctx, new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, ownsHttp: true)
    {
    }

    internal E2BSandboxProvider(SandboxProviderContext ctx, HttpClient http)
        : this(ctx, http, ownsHttp: false)
    {
    }

    private E2BSandboxProvider(SandboxProviderContext ctx, HttpClient http, bool ownsHttp)
    {
        _ctx = ctx;
        _http = http;
        _ownsHttp = ownsHttp;
        var options = ctx.Binding.Options;
        _apiUrl = (options?.GetValueOrDefault("api_url")
                   ?? Environment.GetEnvironmentVariable("E2B_API_URL")
                   ?? DefaultApiUrl).TrimEnd('/');
        _apiKey = options?.GetValueOrDefault("api_key")
                  ?? Environment.GetEnvironmentVariable("E2B_API_KEY");

        var timeoutOption = options?.GetValueOrDefault("timeout_seconds");
        if (timeoutOption is null)
            _sandboxTimeoutSeconds = DefaultSandboxTimeoutSeconds;
        else if (!int.TryParse(timeoutOption, out _sandboxTimeoutSeconds) || _sandboxTimeoutSeconds <= 0)
            throw new SandboxException(SandboxErrorCode.ProviderError,
                "[sandboxes].timeout_seconds must be a positive integer for E2B.");
    }

    private SemaphoreSlim GetSandboxLock(string agentName, string threadKey)
        => _sandboxLocks.GetOrAdd(Key(agentName, threadKey), _ => new SemaphoreSlim(1, 1));

    private static bool IsLiveLeaseState(string? state)
        => string.Equals(state, "running", StringComparison.OrdinalIgnoreCase)
           || string.Equals(state, "snapshotted", StringComparison.OrdinalIgnoreCase);

    internal static bool IsStaleStatus(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.NotFound or HttpStatusCode.BadGateway;

    public async Task<SandboxAcquireResult> AcquireAsync(
        string agentName,
        string threadKey,
        SandboxProfileEntry profile,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
            throw new SandboxException(SandboxErrorCode.ProviderError,
                "E2B requires an API key in [sandboxes].api_key or E2B_API_KEY.");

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

    private async Task<SandboxAcquireResult> AcquireUnderLockAsync(
        string agentName,
        string threadKey,
        SandboxProfileEntry profile,
        CancellationToken ct)
    {
        var network = await BuildNetworkPolicyAsync(profile, _ctx.Binding, ct).ConfigureAwait(false);
        var existing = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        var profileHash = SandboxConventions.ComputeProfileHash(profile, _ctx.BaseDirectory);
        var requestedEgress = profile.Egress.Trim().ToLowerInvariant();
        string? networkPolicyHash = requestedEgress is "deny_all" or "proxy_only"
            ? CloudSandboxHelpers.ComputeNetworkPolicyHash(BackendName, requestedEgress, network.AllowOut, network.DenyOut)
            : null;
        var existingIsLive = existing is not null && IsLiveLeaseState(existing.State);
        if (existingIsLive && requestedEgress is "deny_all" or "proxy_only")
        {
            var storedNetHash = existing!.Metadata?.GetValueOrDefault("networkPolicyHash");
            if (!string.Equals(existing.ProfileHash, profileHash, StringComparison.Ordinal)
                || !string.Equals(storedNetHash, networkPolicyHash, StringComparison.Ordinal))
            {
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Existing E2B sandbox '{existing.SandboxId}' does not match the requested profile/network policy under egress='{requestedEgress}'. " +
                    "Destroy the existing sandbox lease before re-acquiring with the updated egress policy.");
            }
        }

        var (provisional, lease, created) = await ProvisionSandboxAsync(
            agentName, threadKey, profile, network, profileHash, networkPolicyHash,
            existingIsLive ? existing : null, needsCreate: !existingIsLive, ct).ConfigureAwait(false);

        var activeKey = Key(agentName, threadKey);
        E2BSandbox sandbox;
        if (!created
            && _active.TryGetValue(activeKey, out var previous)
            && string.Equals(previous.SandboxId, lease.SandboxId, StringComparison.Ordinal))
        {
            previous.ApplyRecoveredState(provisional);
            sandbox = previous;
        }
        else
        {
            sandbox = provisional;
            _active.AddOrUpdate(activeKey, sandbox, (_, old) =>
            {
                if (!ReferenceEquals(old, sandbox))
                    old.RevokeHooks();
                return sandbox;
            });
        }
        RecordAudit("lifecycle", agentName, threadKey,
            $"Acquired E2B sandbox '{lease.SandboxId}' (created={created}).");
        return new SandboxAcquireResult(sandbox, lease, created, false);
    }

    internal async Task RecoverStaleSandboxAsync(
        E2BSandbox sandbox,
        SandboxProfileEntry profile,
        string failedSandboxId,
        long expectedRecoveryGeneration,
        CancellationToken ct)
    {
        var gate = GetSandboxLock(sandbox.AgentName, sandbox.ThreadKey);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (sandbox.IsDestroyed)
            {
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"E2B sandbox '{failedSandboxId}' has been destroyed and cannot be recovered.");
            }
            if (sandbox.RecoveryGeneration != expectedRecoveryGeneration
                || !string.Equals(sandbox.SandboxId, failedSandboxId, StringComparison.Ordinal))
                return;

            var activeKey = Key(sandbox.AgentName, sandbox.ThreadKey);
            if (_active.TryGetValue(activeKey, out var currentActive)
                && (!ReferenceEquals(currentActive, sandbox)
                    || !string.Equals(currentActive.SandboxId, failedSandboxId, StringComparison.Ordinal)))
            {
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"E2B sandbox handle for '{failedSandboxId}' is obsolete; active sandbox is '{currentActive.SandboxId}'.");
            }

            var stored = await _ctx.LeaseStore.LoadAsync(sandbox.AgentName, sandbox.ThreadKey, ct).ConfigureAwait(false);
            if (stored is null)
            {
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"E2B sandbox lease for '{failedSandboxId}' was removed and cannot be recovered.");
            }
            if (string.Equals(stored.Metadata?.GetValueOrDefault("explicitlyDestroyed"), "true", StringComparison.OrdinalIgnoreCase))
            {
                sandbox.MarkDestroyed();
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"E2B sandbox '{failedSandboxId}' has been destroyed and cannot be recovered.");
            }
            if (!string.Equals(stored.SandboxId, failedSandboxId, StringComparison.Ordinal))
            {
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"E2B sandbox handle for '{failedSandboxId}' is obsolete; persisted lease references '{stored.SandboxId}'.");
            }

            var reconnectSnapshotted = string.Equals(stored.State, "snapshotted", StringComparison.OrdinalIgnoreCase)
                || sandbox.IsPaused;

            sandbox.BeginRecovery();
            try
            {
                _active.TryRemove(new KeyValuePair<string, E2BSandbox>(activeKey, sandbox));
                sandbox.RevokeHooks();

                var network = await BuildNetworkPolicyAsync(profile, _ctx.Binding, ct).ConfigureAwait(false);
                var profileHash = SandboxConventions.ComputeProfileHash(profile, _ctx.BaseDirectory);
                var requestedEgress = profile.Egress.Trim().ToLowerInvariant();
                string? networkPolicyHash = requestedEgress is "deny_all" or "proxy_only"
                    ? CloudSandboxHelpers.ComputeNetworkPolicyHash(BackendName, requestedEgress, network.AllowOut, network.DenyOut)
                    : null;

                var (provisional, newLease, created) = await ProvisionSandboxAsync(
                    sandbox.AgentName, sandbox.ThreadKey, profile, network, profileHash, networkPolicyHash,
                    existing: reconnectSnapshotted ? stored : null,
                    needsCreate: !reconnectSnapshotted,
                    ct).ConfigureAwait(false);

                sandbox.ApplyRecoveredState(provisional);
                _active[activeKey] = sandbox;
                RecordAudit("lifecycle", sandbox.AgentName, sandbox.ThreadKey,
                    !created && reconnectSnapshotted
                        ? $"Reconnected paused E2B sandbox '{newLease.SandboxId}'."
                        : $"Recovered stale E2B sandbox '{failedSandboxId}' -> '{newLease.SandboxId}'.");
            }
            catch
            {
                sandbox.AbortRecovery();
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(E2BSandbox Sandbox, SandboxLeaseRef Lease, bool Created)> ProvisionSandboxAsync(
        string agentName,
        string threadKey,
        SandboxProfileEntry profile,
        E2BNetworkPolicy network,
        string profileHash,
        string? networkPolicyHash,
        SandboxLeaseRef? existing,
        bool needsCreate,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var created = needsCreate || existing is null;
        var activeKey = Key(agentName, threadKey);
        var hooks = _ctx.AttachRuntimeHooks?.Invoke(profile, agentName, threadKey);
        string? remoteCreatedId = null;
        E2BSandbox? gatedStale = null;

        try
        {
            var env = CloudSandboxHelpers.BuildMergedRemoteEnv(profile, _ctx.Binding, hooks, null);
            var sandboxId = created
                ? SandboxConventions.ComputeSandboxId(BackendName, agentName, threadKey, _ctx.OrgScope)
                : existing!.SandboxId;
            JsonElement response = default;

            if (!created)
            {
                try
                {
                    response = await SendApiJsonAsync(HttpMethod.Post,
                        $"/v2/sandboxes/{Uri.EscapeDataString(sandboxId)}/connect", null, ct, detectStale: true).ConfigureAwait(false);
                }
                catch (E2BStaleSandboxException staleEx)
                {
                    if (_active.TryRemove(activeKey, out var staleSbx))
                    {
                        staleSbx.BeginRecovery();
                        gatedStale = staleSbx;
                        staleSbx.RevokeHooks();
                    }
                    RecordAudit("lifecycle", agentName, threadKey,
                        $"Detected stale E2B sandbox '{sandboxId}' during connect (HTTP {(int)staleEx.StatusCode}); provisioning replacement.");
                    created = true;
                    existing = null;
                    sandboxId = SandboxConventions.ComputeSandboxId(BackendName, agentName, threadKey, _ctx.OrgScope);
                }
            }

            if (created)
            {
                if (string.IsNullOrWhiteSpace(profile.Image))
                    throw new SandboxException(SandboxErrorCode.ProviderError,
                        $"E2B profile '{profile.Name}' requires image to name its E2B templateID.");
                response = await SendApiJsonAsync(HttpMethod.Post, "/v2/sandboxes", new
                {
                    templateID = profile.Image,
                    timeout = _sandboxTimeoutSeconds,
                    envVars = env,
                    allow_internet_access = network.AllowInternetAccess,
                    network = new { allowOut = network.AllowOut, denyOut = network.DenyOut }
                }, ct).ConfigureAwait(false);
            }

            var responseSandboxId = GetString(response, "sandboxID");
            if (created && string.IsNullOrWhiteSpace(responseSandboxId))
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    "E2B create response did not contain sandboxID.");
            if (!string.IsNullOrWhiteSpace(responseSandboxId))
            {
                if (!created && !string.Equals(responseSandboxId, sandboxId, StringComparison.Ordinal))
                    throw new SandboxException(SandboxErrorCode.ProviderError,
                        "E2B connect returned a different sandboxID than the stored lease.");
                sandboxId = responseSandboxId;
                if (created)
                    remoteCreatedId = sandboxId;
            }

            var accessToken = GetString(response, "envdAccessToken");
            if (string.IsNullOrWhiteSpace(accessToken))
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"E2B {(created ? "create" : "connect")} response did not contain envdAccessToken.");

            var readOnlySet = created
                ? new HashSet<string>(StringComparer.Ordinal)
                : CloudSandboxHelpers.LoadReadOnlyPaths(existing);
            var metadata = created || existing?.Metadata is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(existing.Metadata, StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(networkPolicyHash))
                metadata["networkPolicyHash"] = networkPolicyHash;
            var lease = new SandboxLeaseRef(
                SchemaVersion: 1,
                AgentName: agentName,
                ThreadKey: threadKey,
                ProfileName: profile.Name,
                ProfileHash: profileHash,
                Backend: BackendName,
                SandboxId: sandboxId,
                HostNode: _ctx.HostNodeId,
                State: "running",
                SnapshotId: created ? null : existing?.SnapshotId,
                WorkspaceArchiveFileId: created ? null : existing?.WorkspaceArchiveFileId,
                WorkspaceArchiveScope: created ? null : existing?.WorkspaceArchiveScope,
                MigrationCount: !created && existing is not null && existing.HostNode != _ctx.HostNodeId
                    ? existing.MigrationCount + 1
                    : (!created ? existing?.MigrationCount ?? 0 : 0),
                CreatedAtUtc: created ? now : existing?.CreatedAtUtc ?? now,
                LastActiveUtc: now,
                Metadata: metadata);

            var sandbox = new E2BSandbox(this, _ctx, profile, readOnlySet, lease, hooks, accessToken);

            using (sandbox.SuppressRecovery())
            {
                try
                {
                    await sandbox.EnsureWorkdirAsync(detectStale: !created, ct).ConfigureAwait(false);
                }
                catch (E2BStaleSandboxException staleEx) when (!created)
                {
                    try { hooks?.Revoke(); } catch { }
                    hooks = null;
                    if (_active.TryRemove(activeKey, out var staleSbx))
                    {
                        staleSbx.BeginRecovery();
                        gatedStale = staleSbx;
                        staleSbx.RevokeHooks();
                    }
                    RecordAudit("lifecycle", agentName, threadKey,
                        $"Detected stale E2B sandbox '{sandboxId}' during setup (HTTP {(int)staleEx.StatusCode}); provisioning replacement.");
                    return await ProvisionSandboxAsync(
                        agentName, threadKey, profile, network, profileHash, networkPolicyHash,
                        existing: null, needsCreate: true, ct).ConfigureAwait(false);
                }

                if (!string.IsNullOrWhiteSpace(hooks?.ProxyCaCertificatePem))
                {
                    var caRes = await sandbox.ExecInternalAsync(
                        new SandboxExecRequest(CloudSandboxHelpers.BuildProvisionProxyCaCmd(hooks.ProxyCaCertificatePem)),
                        allowRecovery: false, ct).ConfigureAwait(false);
                    if (caRes.ExitCode != 0)
                        throw new SandboxException(SandboxErrorCode.ProviderError,
                            $"Failed to provision proxy CA bundle in E2B sandbox '{sandboxId}': {caRes.Stderr}");
                }
                if (created && profile.SeedFiles is { Count: > 0 })
                {
                    await CloudSandboxHelpers.ApplySeedFilesAsync(sandbox, _ctx, profile, readOnlySet, ct)
                        .ConfigureAwait(false);
                    if (readOnlySet.Count > 0)
                    {
                        metadata["readonlyPaths"] = JsonSerializer.Serialize(
                            readOnlySet.OrderBy(path => path, StringComparer.Ordinal));
                        lease = lease with { Metadata = metadata };
                        sandbox.UpdateLease(lease);
                    }
                }
            }

            await _ctx.LeaseStore.SaveAsync(lease, ct).ConfigureAwait(false);
            return (sandbox, lease, created);
        }
        catch (Exception acquisitionError)
        {
            var cleanupErrors = new List<Exception>();
            try { hooks?.Revoke(); }
            catch (Exception cleanupError) { cleanupErrors.Add(cleanupError); }

            if (!string.IsNullOrWhiteSpace(remoteCreatedId))
            {
                try { await DeleteRemoteAsync(remoteCreatedId, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception cleanupError) { cleanupErrors.Add(cleanupError); }
            }

            if (cleanupErrors.Count > 0)
            {
                cleanupErrors.Insert(0, acquisitionError);
                throw new AggregateException("E2B acquisition failed and cleanup was incomplete.", cleanupErrors);
            }

            throw;
        }
        finally
        {
            gatedStale?.AbortRecovery();
        }
    }

    private static string Key(string agentName, string threadKey) => $"{agentName}::{threadKey}";

    private async Task<E2BNetworkPolicy> BuildNetworkPolicyAsync(
        SandboxProfileEntry profile,
        SandboxBindingEntry binding,
        CancellationToken ct)
    {
        var egress = profile.Egress.Trim().ToLowerInvariant();
        if (egress == "allow_all")
            return new E2BNetworkPolicy(true, Array.Empty<string>(), Array.Empty<string>());
        if (egress == "deny_all")
            return new E2BNetworkPolicy(false, Array.Empty<string>(), [DenyAllIpv4]);
        if (egress != "proxy_only")
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"E2B cannot map profile egress policy '{profile.Egress}'.");

        var firewallHosts = CloudSandboxHelpers.GetConfiguredCloudFirewallHosts(binding, profile);
        if (firewallHosts.Count > 0)
        {
            var cidrs = await CloudSandboxHelpers.ResolveProxyIpv4CidrsForHostsAsync(
                firewallHosts, BackendName, maxEntries: null, ProxyHostResolver, ct).ConfigureAwait(false);
            return new E2BNetworkPolicy(
                false,
                cidrs.ToArray(),
                [DenyAllIpv4]);
        }

        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (profile.AllowedHosts is { Count: > 0 })
            foreach (var host in profile.AllowedHosts)
                allowed.Add(ToE2BHostRule(host));
        if (profile.Credentials is { Count: > 0 })
            foreach (var credential in profile.Credentials)
                foreach (var host in credential.Hosts)
                    allowed.Add(ToE2BHostRule(host));

        if (allowed.Count == 0)
            throw new SandboxException(SandboxErrorCode.ProviderError,
                "E2B egress='proxy_only' requires a routable proxy_host/proxy_public_url/external_proxy_url, or allowed_hosts/credential hosts.");

        return new E2BNetworkPolicy(
            false,
            allowed.OrderBy(host => host, StringComparer.OrdinalIgnoreCase).ToArray(),
            [DenyAllIpv4]);
    }

    private static string ToE2BHostRule(string raw)
    {
        var host = raw.Trim();
        if (host.Length == 0 || host.Contains("://", StringComparison.Ordinal)
            || host.Contains('/', StringComparison.Ordinal) || host.Contains('@', StringComparison.Ordinal))
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"E2B network allowOut cannot represent host rule '{raw}'.");

        if (host.StartsWith("*.", StringComparison.Ordinal))
        {
            var suffix = host[2..];
            if (suffix.Contains('*', StringComparison.Ordinal) || Uri.CheckHostName(suffix) == UriHostNameType.Unknown)
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"E2B network allowOut cannot represent host rule '{raw}'.");
            return host.ToLowerInvariant();
        }

        if (host.Contains(':', StringComparison.Ordinal) && !System.Net.IPAddress.TryParse(host, out _))
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"E2B network allowOut cannot preserve the port restriction in host rule '{raw}'.");
        if (host.Contains('*', StringComparison.Ordinal) || Uri.CheckHostName(host) == UriHostNameType.Unknown)
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"E2B network allowOut cannot represent host rule '{raw}'.");
        return host.ToLowerInvariant();
    }

    private async Task<JsonElement> SendApiJsonAsync(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken ct,
        bool detectStale = false)
    {
        using var request = new HttpRequestMessage(method, $"{_apiUrl}{path}");
        request.Headers.TryAddWithoutValidation("X-API-Key", _apiKey);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var message = $"E2B API {method} {path} failed (HTTP {(int)response.StatusCode}): {LimitErrorText(text)}";
            if (detectStale && IsStaleStatus(response.StatusCode))
                throw new E2BStaleSandboxException(response.StatusCode, message);
            throw new SandboxException(SandboxErrorCode.ProviderError, message);
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            using var empty = JsonDocument.Parse("{}");
            return empty.RootElement.Clone();
        }
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"E2B API {method} {path} returned invalid JSON.", ex);
        }
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (!TryGetProperty(element, propertyName, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        return value.GetString();
    }

    private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static string LimitErrorText(string text)
    {
        var safeText = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return safeText.Length <= 512 ? safeText : safeText[..512];
    }

    private async Task DeleteRemoteAsync(string sandboxId, CancellationToken ct)
    {
        using var req = CreateApiRequest(HttpMethod.Delete, $"/sandboxes/{Uri.EscapeDataString(sandboxId)}");
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.NotFound)
            throw await PlatformErrorAsync(resp, $"Failed to delete E2B sandbox '{sandboxId}'", ct).ConfigureAwait(false);
    }

    private HttpRequestMessage CreateApiRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, $"{_apiUrl}{path}");
        request.Headers.TryAddWithoutValidation("X-API-Key", _apiKey);
        return request;
    }

    private static async Task<SandboxException> PlatformErrorAsync(
        HttpResponseMessage response,
        string summary,
        CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return new SandboxException(SandboxErrorCode.ProviderError,
            $"{summary} (HTTP {(int)response.StatusCode}): {LimitErrorText(body)}");
    }

    private void RecordAudit(string kind, string agentName, string threadKey, string summary,
        IReadOnlyDictionary<string, string>? attributes = null)
    {
        var entry = new SandboxAuditEvent(DateTimeOffset.UtcNow, kind, agentName, threadKey, summary, attributes);
        _audit.Enqueue(entry);
        while (_audit.Count > 1000 && _audit.TryDequeue(out _)) { }
        _ctx.OnAuditEvent?.Invoke(entry);
    }

    public async Task<SandboxLeaseRef?> SnapshotAsync(string agentName, string threadKey, CancellationToken ct = default)
        => _active.TryGetValue(Key(agentName, threadKey), out var sandbox)
            ? await sandbox.SnapshotAsync(ct).ConfigureAwait(false)
            : await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);

    private async Task<bool> PauseRemoteAsync(string sandboxId, CancellationToken ct)
    {
        using var request = CreateApiRequest(HttpMethod.Post, $"/sandboxes/{Uri.EscapeDataString(sandboxId)}/pause");
        request.Content = new StringContent("""{"memory":true}""", Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        if (!response.IsSuccessStatusCode)
            throw await PlatformErrorAsync(response, $"Failed to pause E2B sandbox '{sandboxId}'", ct).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> DestroyAsync(string agentName, string threadKey, bool purgeWorkspace = false,
        CancellationToken ct = default)
    {
        var gate = GetSandboxLock(agentName, threadKey);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_active.TryRemove(Key(agentName, threadKey), out var sandbox))
            {
                await sandbox.DestroyUnderLockAsync(purgeWorkspace, ct).ConfigureAwait(false);
                return true;
            }

            var lease = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
            if (lease is null) return false;
            await DeleteRemoteAsync(lease.SandboxId, ct).ConfigureAwait(false);
            if (purgeWorkspace)
                await _ctx.LeaseStore.DeleteAsync(agentName, threadKey, ct).ConfigureAwait(false);
            else
            {
                var meta = lease.Metadata is null
                    ? new Dictionary<string, string>(StringComparer.Ordinal)
                    : new Dictionary<string, string>(lease.Metadata, StringComparer.Ordinal);
                meta["explicitlyDestroyed"] = "true";
                await _ctx.LeaseStore.SaveAsync(
                    lease with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow, Metadata = meta }, ct)
                    .ConfigureAwait(false);
            }
            RecordAudit("lifecycle", agentName, threadKey,
                $"Destroyed E2B sandbox '{lease.SandboxId}' (purge={purgeWorkspace}).");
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
            if (!string.Equals(candidate.Backend, BackendName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.IsNullOrWhiteSpace(candidate.HostNode)
                && !string.Equals(candidate.HostNode, _ctx.HostNodeId, StringComparison.Ordinal))
                continue;
            if (snapshotOnIdle
                ? !string.Equals(candidate.State, "running", StringComparison.OrdinalIgnoreCase)
                : !IsLiveLeaseState(candidate.State))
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
                if (lease is null
                    || !string.Equals(lease.Backend, BackendName, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(lease.HostNode)
                        && !string.Equals(lease.HostNode, _ctx.HostNodeId, StringComparison.Ordinal))
                    || (snapshotOnIdle
                        ? !string.Equals(lease.State, "running", StringComparison.OrdinalIgnoreCase)
                        : !IsLiveLeaseState(lease.State)))
                    continue;

                var activeKey = Key(lease.AgentName, lease.ThreadKey);
                _active.TryGetValue(activeKey, out var activeSbx);
                var storedLast = lease.LastActiveUtc != default ? lease.LastActiveUtc : lease.CreatedAtUtc;
                var execLast = activeSbx?.LastExecUtc;
                var lastActive = execLast is { } execTs && execTs > storedLast ? execTs : storedLast;
                if (lastActive >= cutoff)
                    continue;

                if (activeSbx is not null && !activeSbx.TryBeginReap(cutoff))
                    continue;

                if (snapshotOnIdle)
                {
                    var remotePaused = false;
                    try
                    {
                        var paused = await PauseRemoteAsync(lease.SandboxId, ct).ConfigureAwait(false);
                        remotePaused = true;
                        if (paused)
                            activeSbx?.MarkPaused();
                        if (_active.TryRemove(activeKey, out var removed))
                            removed.RevokeHooks();
                        var updated = lease with
                        {
                            State = paused ? "snapshotted" : "terminated",
                            LastActiveUtc = DateTimeOffset.UtcNow
                        };
                        await _ctx.LeaseStore.SaveAsync(updated, ct).ConfigureAwait(false);
                        reaped++;
                        RecordAudit("lifecycle", lease.AgentName, lease.ThreadKey,
                            paused
                                ? $"Paused idle E2B sandbox '{lease.SandboxId}' (idleTtl={idleTtl.TotalMinutes:F1}m)."
                                : $"Reaped already-missing idle E2B sandbox '{lease.SandboxId}' (idleTtl={idleTtl.TotalMinutes:F1}m).");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (!remotePaused)
                            activeSbx?.CancelReap();
                        RecordAudit("lifecycle", lease.AgentName, lease.ThreadKey,
                            $"Pause before idle reap failed for E2B sandbox '{lease.SandboxId}'; retaining sandbox: {ex.Message}");
                    }
                    catch (OperationCanceledException)
                    {
                        if (!remotePaused)
                            activeSbx?.CancelReap();
                        throw;
                    }
                }
                else
                {
                    var remoteDeleted = false;
                    try
                    {
                        await DeleteRemoteAsync(lease.SandboxId, ct).ConfigureAwait(false);
                        remoteDeleted = true;
                        if (_active.TryRemove(activeKey, out var removed))
                            removed.RevokeHooks();
                        var updated = lease with
                        {
                            State = "terminated",
                            LastActiveUtc = DateTimeOffset.UtcNow
                        };
                        await _ctx.LeaseStore.SaveAsync(updated, ct).ConfigureAwait(false);
                        reaped++;
                        RecordAudit("lifecycle", lease.AgentName, lease.ThreadKey,
                            $"Reaped idle E2B sandbox '{lease.SandboxId}' (idleTtl={idleTtl.TotalMinutes:F1}m).");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (!remoteDeleted)
                            activeSbx?.CancelReap();
                        RecordAudit("lifecycle", lease.AgentName, lease.ThreadKey,
                            $"Delete during idle reap failed for E2B sandbox '{lease.SandboxId}'; retaining sandbox: {ex.Message}");
                    }
                    catch (OperationCanceledException)
                    {
                        if (!remoteDeleted)
                            activeSbx?.CancelReap();
                        throw;
                    }
                }
            }
            finally
            {
                gate.Release();
            }
        }

        return reaped;
    }

    public Task<IReadOnlyList<SandboxLeaseRef>> ListLeasesAsync(string? agentName = null, CancellationToken ct = default)
        => _ctx.LeaseStore.ListAsync(agentName, ct);

    public async Task<IReadOnlyList<SandboxFileEntry>?> ListWorkspaceFilesAsync(
        string agentName, string threadKey, string relativePath = ".", CancellationToken ct = default)
        => _active.TryGetValue(Key(agentName, threadKey), out var sandbox)
            ? await sandbox.ListFilesAsync(relativePath, ct).ConfigureAwait(false)
            : null;

    public async Task<(byte[] Bytes, string FileName)?> ReadWorkspaceFileAsync(
        string agentName, string threadKey, string relativePath, long maxBytes = 256 * 1024,
        CancellationToken ct = default)
        => _active.TryGetValue(Key(agentName, threadKey), out var sandbox)
            ? (await sandbox.ReadFileBytesAsync(relativePath, maxBytes, ct).ConfigureAwait(false),
                Path.GetFileName(relativePath))
            : null;

    public IReadOnlyList<SandboxAuditEvent> GetAuditEvents(
        string? agentName = null, string? threadKey = null, int limit = 200)
        => _audit.Where(entry =>
                (string.IsNullOrWhiteSpace(agentName) || entry.AgentName == agentName)
                && (string.IsNullOrWhiteSpace(threadKey) || entry.ThreadKey == threadKey))
            .TakeLast(Math.Clamp(limit, 1, 1000))
            .ToList();

    public bool RevokeActiveIdentity(string agentName, string threadKey)
    {
        if (!_active.TryGetValue(Key(agentName, threadKey), out var sandbox)) return false;
        sandbox.RevokeHooks();
        RecordAudit("identity_revoke", agentName, threadKey, "Revoked active sandbox identity hooks.");
        return true;
    }

    public ValueTask DisposeAsync()
    {
        foreach (var sandbox in _active.Values) sandbox.RevokeHooks();
        _active.Clear();
        if (_ownsHttp) _http.Dispose();
        return ValueTask.CompletedTask;
    }

    internal sealed class E2BSandbox(
        E2BSandboxProvider provider,
        SandboxProviderContext ctx,
        SandboxProfileEntry profile,
        HashSet<string> readOnlySet,
        SandboxLeaseRef lease,
        SandboxRuntimeHooks? hooks,
        string accessToken) : IAgentSandbox
    {
        private SandboxProfileEntry _profile = profile;
        private HashSet<string> _readOnlySet = readOnlySet;
        private SandboxLeaseRef _lease = lease;
        private SandboxRuntimeHooks? _hooks = hooks;
        private string? _accessToken = accessToken;
        private long _lastExecUtcTicks;
        private int _suppressRecoveryDepth;
        private readonly object _activityLock = new();
        private int _inFlightExecs;
        private bool _reaped;
        private bool _paused;
        private bool _recovering;
        private bool _destroyed;
        private long _recoveryGeneration;

        internal bool IsPaused
        {
            get
            {
                lock (_activityLock)
                {
                    return _paused;
                }
            }
        }

        internal void MarkPaused()
        {
            lock (_activityLock)
            {
                _paused = true;
            }
        }

        internal bool IsDestroyed
        {
            get
            {
                lock (_activityLock)
                {
                    return _destroyed;
                }
            }
        }

        internal void MarkDestroyed()
        {
            lock (_activityLock)
            {
                _destroyed = true;
                _reaped = true;
            }
        }

        internal long RecoveryGeneration
        {
            get
            {
                lock (_activityLock)
                {
                    return _recoveryGeneration;
                }
            }
        }

        internal void BeginRecovery()
        {
            lock (_activityLock)
            {
                _recovering = true;
            }
        }

        internal void AbortRecovery()
        {
            lock (_activityLock)
            {
                _recovering = false;
                _reaped = true;
            }
        }

        internal bool TryBeginReap(DateTimeOffset cutoff)
        {
            lock (_activityLock)
            {
                if (_inFlightExecs > 0 || _reaped || _recovering)
                    return false;
                if (LastExecUtc is { } execTs && execTs >= cutoff)
                    return false;
                _reaped = true;
                return true;
            }
        }

        internal void CancelReap()
        {
            lock (_activityLock)
            {
                _reaped = false;
                _recoveryGeneration++;
            }
        }

        internal IDisposable SuppressRecovery()
        {
            Interlocked.Increment(ref _suppressRecoveryDepth);
            return new RecoveryScope(this);
        }

        private sealed class RecoveryScope(E2BSandbox owner) : IDisposable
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
        public string Workdir => _profile.Workdir;
        public SandboxLeaseRef CurrentLease => _lease;

        internal DateTimeOffset? LastExecUtc
        {
            get
            {
                var ticks = Interlocked.Read(ref _lastExecUtcTicks);
                return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
            }
        }

        private void TouchLastExecUtc()
            => Interlocked.Exchange(ref _lastExecUtcTicks, DateTimeOffset.UtcNow.UtcTicks);

        internal void UpdateLease(SandboxLeaseRef value) => _lease = value;

        internal void ApplyRecoveredState(E2BSandbox provisional)
        {
            var transferredHooks = Interlocked.Exchange(ref provisional._hooks, null);
            SandboxRuntimeHooks? previousHooks;
            lock (_activityLock)
            {
                previousHooks = _hooks;
                _profile = provisional._profile;
                _lease = provisional._lease;
                _hooks = transferredHooks;
                _accessToken = provisional._accessToken;
                _readOnlySet = provisional._readOnlySet;
                _reaped = false;
                _paused = false;
                _recovering = false;
                _recoveryGeneration++;
            }
            if (previousHooks is not null && !ReferenceEquals(previousHooks, transferredHooks))
            {
                try { previousHooks.Revoke(); } catch { }
            }
        }

        internal void RevokeHooks()
        {
            var activeHooks = Interlocked.Exchange(ref _hooks, null);
            try { activeHooks?.Revoke(); } catch { }
        }

        private string GetAccessToken()
            => _accessToken ?? throw new SandboxException(SandboxErrorCode.ProviderError,
                "E2B sandbox access token is no longer available.");

        internal async Task EnsureWorkdirAsync(bool detectStale, CancellationToken ct)
        {
            var sandboxId = SandboxId;
            var accessToken = GetAccessToken();
            var workdir = Workdir;
            var env = CloudSandboxHelpers.BuildMergedRemoteEnv(_profile, ctx.Binding, _hooks, null);
            var result = await StartProcessAsync(sandboxId, accessToken, "/bin/mkdir", ["-p", workdir],
                env, "/", 30, ct, _ => { }, detectStale).ConfigureAwait(false);
            if (result.ExitCode == 0)
                return;

            var sudoResult = await StartProcessAsync(
                sandboxId, accessToken,
                "/bin/sh",
                ["-c", "sudo -n mkdir -p -- \"$1\" && sudo -n chown \"$(id -u):$(id -g)\" -- \"$1\"", "--", workdir],
                env, "/", 30, ct, _ => { }, detectStale).ConfigureAwait(false);
            if (sudoResult.ExitCode != 0)
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Could not create E2B workdir '{workdir}': {result.Stderr}" +
                    (string.IsNullOrWhiteSpace(sudoResult.Stderr) ? "" : $" (sudo fallback: {sudoResult.Stderr})"));
        }

        public Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
            => ExecInternalAsync(request, allowRecovery: Volatile.Read(ref _suppressRecoveryDepth) == 0, ct);

        internal async Task<SandboxExecResult> ExecInternalAsync(
            SandboxExecRequest request,
            bool allowRecovery,
            CancellationToken ct)
        {
            var stopwatch = Stopwatch.StartNew();
            string currentSandboxId;
            string? capturedToken;
            SandboxRuntimeHooks? capturedHooks;
            SandboxProfileEntry capturedProfile;
            long recoveryGeneration;
            bool isDestroyed;
            bool entered = false;
            lock (_activityLock)
            {
                currentSandboxId = SandboxId;
                capturedToken = _accessToken;
                capturedHooks = _hooks;
                capturedProfile = _profile;
                recoveryGeneration = _recoveryGeneration;
                isDestroyed = _destroyed;
                if (!_destroyed && !_reaped && !_recovering)
                {
                    _inFlightExecs++;
                    entered = true;
                }
            }
            if (isDestroyed)
            {
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"E2B sandbox '{currentSandboxId}' has been destroyed.");
            }
            if (!entered)
            {
                if (allowRecovery)
                {
                    await provider.RecoverStaleSandboxAsync(this, capturedProfile, currentSandboxId, recoveryGeneration, ct).ConfigureAwait(false);
                    return await ExecInternalAsync(request, allowRecovery: false, ct).ConfigureAwait(false);
                }
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"E2B sandbox '{currentSandboxId}' is no longer active.");
            }

            void ExitExec()
            {
                if (!entered) return;
                entered = false;
                lock (_activityLock)
                {
                    TouchLastExecUtc();
                    _inFlightExecs--;
                }
            }

            TouchLastExecUtc();
            uint? processId = null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, request.TimeoutSeconds)));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            string accessToken = "";

            try
            {
                accessToken = capturedToken ?? throw new SandboxException(SandboxErrorCode.ProviderError,
                    "E2B sandbox access token is no longer available.");
                var execDir = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                    ? capturedProfile.Workdir
                    : SandboxConventions.ResolveJailedPosixPath(capturedProfile.Workdir, request.WorkingDirectory).AbsolutePath;
                var env = CloudSandboxHelpers.BuildMergedRemoteEnv(capturedProfile, ctx.Binding, capturedHooks, request.ExtraEnv);
                var result = await StartProcessAsync(currentSandboxId, accessToken, "/bin/sh", ["-c", request.Command], env, execDir,
                    request.TimeoutSeconds, linked.Token, pid => processId = pid, detectStale: allowRecovery).ConfigureAwait(false);
                stopwatch.Stop();
                provider.RecordAudit("exec", AgentName, ThreadKey, "Executed command in E2B sandbox.",
                    new Dictionary<string, string>
                    {
                        ["exitCode"] = result.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["timedOut"] = "false"
                    });
                return result with { DurationMs = stopwatch.ElapsedMilliseconds };
            }
            catch (E2BStaleSandboxException) when (allowRecovery)
            {
                ExitExec();
                await provider.RecoverStaleSandboxAsync(this, capturedProfile, currentSandboxId, recoveryGeneration, ct).ConfigureAwait(false);
                return await ExecInternalAsync(request, allowRecovery: false, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                stopwatch.Stop();
                if (processId is { } pid)
                    await StopProcessAsync(currentSandboxId, accessToken, pid).ConfigureAwait(false);
                var timeoutMessage = $"Command timed out after {Math.Max(1, request.TimeoutSeconds)}s.";
                provider.RecordAudit("exec", AgentName, ThreadKey, "Command timed out in E2B sandbox.",
                    new Dictionary<string, string> { ["timedOut"] = "true" });
                return new SandboxExecResult(-1, "", timeoutMessage, stopwatch.ElapsedMilliseconds, TimedOut: true);
            }
            catch (OperationCanceledException)
            {
                stopwatch.Stop();
                if (processId is { } pid)
                    await StopProcessAsync(currentSandboxId, accessToken, pid).ConfigureAwait(false);
                provider.RecordAudit("exec", AgentName, ThreadKey, "Command cancelled in E2B sandbox.",
                    new Dictionary<string, string> { ["cancelled"] = "true" });
                throw;
            }
            finally
            {
                ExitExec();
            }
        }

        private async Task<SandboxExecResult> StartProcessAsync(
            string sandboxId,
            string accessToken,
            string command,
            string[] args,
            IReadOnlyDictionary<string, string> env,
            string cwd,
            int timeoutSeconds,
            CancellationToken ct,
            Action<uint> onStarted,
            bool detectStale = false)
        {
            var frame = EncodeFrame(JsonSerializer.SerializeToUtf8Bytes(new
            {
                process = new { cmd = command, args, envs = env, cwd },
                stdin = false
            }));
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{ProcessUrl}/process.Process/Start");
            request.Headers.TryAddWithoutValidation("Connect-Protocol-Version", "1");
            request.Headers.TryAddWithoutValidation("E2b-Sandbox-Id", sandboxId);
            request.Headers.TryAddWithoutValidation("E2b-Sandbox-Port", "49983");
            request.Headers.TryAddWithoutValidation("X-Access-Token", accessToken);
            request.Headers.TryAddWithoutValidation("Connect-Timeout-Ms",
                (Math.Max(1, timeoutSeconds) * 1000L).ToString(System.Globalization.CultureInfo.InvariantCulture));
            request.Content = new ByteArrayContent(frame);
            request.Content.Headers.ContentType =
                new System.Net.Http.Headers.MediaTypeHeaderValue("application/connect+json");

            using var response = await provider._http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var message = $"E2B Process.Start failed (HTTP {(int)response.StatusCode}): {LimitErrorText(body)}";
                if (detectStale && IsStaleStatus(response.StatusCode))
                    throw new E2BStaleSandboxException(response.StatusCode, message);
                throw new SandboxException(SandboxErrorCode.ProviderError, message);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var stdout = new MemoryStream();
            using var stderr = new MemoryStream();
            uint? processId = null;
            int? exitCode = null;

            while (true)
            {
                var connectFrame = await ReadFrameAsync(stream, ct).ConfigureAwait(false);
                if (connectFrame is null) break;
                var (flags, payload) = connectFrame.Value;
                if ((flags & 1) != 0)
                    throw new SandboxException(SandboxErrorCode.ProviderError,
                        "E2B Process.Start returned a compressed Connect frame, which is unsupported.");
                if (payload.Length > 0)
                {
                    using var document = JsonDocument.Parse(payload);
                    var root = document.RootElement;
                    if ((flags & 2) != 0)
                    {
                        if (TryGetProperty(root, "error", out var error) && error.ValueKind != JsonValueKind.Null)
                            throw CreateConnectError(error);
                        break;
                    }

                    var evt = TryGetProperty(root, "event", out var eventElement) ? eventElement : root;
                    if (TryGetProperty(evt, "event", out var nestedEvent)) evt = nestedEvent;
                    if (TryGetProperty(evt, "case", out var eventCase)
                        && eventCase.ValueKind == JsonValueKind.String
                        && TryGetProperty(evt, "value", out var eventValue))
                    {
                        ProcessEvent(eventCase.GetString()!, eventValue, stdout, stderr, ref processId, ref exitCode, onStarted);
                    }
                    else
                    {
                        foreach (var eventName in new[] { "start", "data", "end" })
                        {
                            if (TryGetProperty(evt, eventName, out var directEventValue))
                                ProcessEvent(eventName, directEventValue, stdout, stderr, ref processId, ref exitCode, onStarted);
                        }
                    }
                }
                else if ((flags & 2) != 0)
                {
                    break;
                }
            }

            if (exitCode is null)
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    "E2B Process.Start stream ended without a process end event and exit_code.");
            return new SandboxExecResult(exitCode.Value, Encoding.UTF8.GetString(stdout.ToArray()),
                Encoding.UTF8.GetString(stderr.ToArray()), 0);
        }

        private static bool TryParseExitStatusFromError(string errorText, out int exitCode)
        {
            const string prefix = "exit status ";
            var trimmed = errorText.Trim();
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(trimmed[prefix.Length..].Trim(),
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out exitCode))
            {
                return true;
            }
            exitCode = 0;
            return false;
        }

        private static void ProcessEvent(
            string eventName,
            JsonElement value,
            MemoryStream stdout,
            MemoryStream stderr,
            ref uint? processId,
            ref int? exitCode,
            Action<uint> onStarted)
        {
            switch (eventName.ToLowerInvariant())
            {
                case "start":
                    if (TryGetProperty(value, "pid", out var pidElement) && pidElement.TryGetUInt32(out var pid))
                    {
                        processId = pid;
                        onStarted(pid);
                    }
                    break;
                case "data":
                    if (TryGetProperty(value, "stdout", out var outValue))
                        AppendBase64(stdout, outValue);
                    if (TryGetProperty(value, "stderr", out var errValue))
                        AppendBase64(stderr, errValue);
                    if (TryGetProperty(value, "output", out var output)
                        && TryGetProperty(output, "case", out var outputCase)
                        && TryGetProperty(output, "value", out var outputValue)
                        && outputCase.ValueKind == JsonValueKind.String)
                    {
                        if (outputCase.GetString() == "stdout") AppendBase64(stdout, outputValue);
                        else if (outputCase.GetString() == "stderr") AppendBase64(stderr, outputValue);
                    }
                    break;
                case "end":
                    int parsed = 0;
                    var hasExitCode = (TryGetProperty(value, "exit_code", out var code) && code.TryGetInt32(out parsed))
                        || (TryGetProperty(value, "exitCode", out code) && code.TryGetInt32(out parsed));
                    var exited = TryGetProperty(value, "exited", out var exitedElement)
                        && exitedElement.ValueKind == JsonValueKind.True;
                    var hasError = TryGetProperty(value, "error", out var error)
                        && error.ValueKind != JsonValueKind.Null
                        && !(error.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(error.GetString()));

                    if (hasExitCode)
                    {
                        exitCode = parsed;
                        if (hasError && stderr.Length == 0 && error.ValueKind == JsonValueKind.String)
                            stderr.Write(Encoding.UTF8.GetBytes(error.GetString()!));
                    }
                    else if (exited)
                    {
                        if (!hasError)
                        {
                            exitCode = 0;
                        }
                        else if (error.ValueKind == JsonValueKind.String)
                        {
                            var errText = error.GetString()!;
                            exitCode = TryParseExitStatusFromError(errText, out var parsedErrCode) ? parsedErrCode : -1;
                            if (stderr.Length == 0)
                                stderr.Write(Encoding.UTF8.GetBytes(errText));
                        }
                        else
                        {
                            throw CreateConnectError(error);
                        }
                    }
                    else if (hasError)
                    {
                        throw CreateConnectError(error);
                    }
                    break;
            }
        }

        private static void AppendBase64(MemoryStream output, JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(value.GetString())) return;
            try
            {
                var bytes = Convert.FromBase64String(value.GetString()!);
                output.Write(bytes);
            }
            catch (FormatException ex)
            {
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    "E2B Process.Start returned invalid base64 process output.", ex);
            }
        }

        private static SandboxException CreateConnectError(JsonElement error)
        {
            var code = GetString(error, "code") ?? "unknown";
            var message = GetString(error, "message") ?? error.GetRawText();
            return new SandboxException(SandboxErrorCode.ProviderError,
                $"E2B Connect RPC failed ({code}): {LimitErrorText(message)}");
        }

        private static byte[] EncodeFrame(byte[] payload)
        {
            var framed = new byte[5 + payload.Length];
            framed[0] = 0;
            BinaryPrimitives.WriteUInt32BigEndian(framed.AsSpan(1, 4), (uint)payload.Length);
            payload.CopyTo(framed.AsSpan(5));
            return framed;
        }

        private static async Task<(byte Flags, byte[] Payload)?> ReadFrameAsync(Stream stream, CancellationToken ct)
        {
            var header = new byte[5];
            var firstByte = await stream.ReadAsync(header.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (firstByte == 0) return null;
            await stream.ReadExactlyAsync(header.AsMemory(1, 4), ct).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1, 4));
            if (length > 64 * 1024 * 1024)
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"E2B Process.Start frame size {length} exceeds the 64 MiB limit.");
            var payload = new byte[length];
            await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
            return (header[0], payload);
        }

        private async Task StopProcessAsync(string sandboxId, string accessToken, uint pid)
        {
            await SendSignalAsync(sandboxId, accessToken, pid, "SIGNAL_SIGTERM").ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            await SendSignalAsync(sandboxId, accessToken, pid, "SIGNAL_SIGKILL").ConfigureAwait(false);
        }

        private async Task SendSignalAsync(string sandboxId, string accessToken, uint pid, string signal)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{ProcessUrl}/process.Process/SendSignal");
            request.Headers.TryAddWithoutValidation("Connect-Protocol-Version", "1");
            request.Headers.TryAddWithoutValidation("E2b-Sandbox-Id", sandboxId);
            request.Headers.TryAddWithoutValidation("E2b-Sandbox-Port", "49983");
            request.Headers.TryAddWithoutValidation("X-Access-Token", accessToken);
            request.Content = new StringContent(JsonSerializer.Serialize(new
            {
                process = new { pid },
                signal
            }), Encoding.UTF8, "application/json");
            using var response = await provider._http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound) return;
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"E2B Process.SendSignal ({signal}) failed (HTTP {(int)response.StatusCode}): {LimitErrorText(body)}");
        }

        public async Task<IReadOnlyList<SandboxFileEntry>> ListFilesAsync(
            string relativePath = ".", CancellationToken ct = default)
        {
            var (target, _) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            var result = await ExecAsync(new SandboxExecRequest(
                CloudSandboxHelpers.BuildJailedListCmd(Workdir, target)), ct).ConfigureAwait(false);
            if (result.ExitCode == 44) throw new SandboxException(SandboxErrorCode.NotFound, $"Directory '{relativePath}' not found.");
            if (result.ExitCode == 45) throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Directory '{relativePath}' escapes workspace.");
            if (result.ExitCode != 0) throw new SandboxException(SandboxErrorCode.ProviderError, result.Stderr);
            return CloudSandboxHelpers.ParseListOutput(result.Stdout, _readOnlySet);
        }

        public async Task<byte[]> ReadFileBytesAsync(
            string relativePath, long maxBytes = 10 * 1024 * 1024, CancellationToken ct = default)
        {
            var (target, _) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            var result = await ExecAsync(new SandboxExecRequest(
                CloudSandboxHelpers.BuildJailedReadCmd(Workdir, target, maxBytes)), ct).ConfigureAwait(false);
            if (result.ExitCode == 44) throw new SandboxException(SandboxErrorCode.NotFound, $"File '{relativePath}' not found.");
            if (result.ExitCode == 45) throw new SandboxException(SandboxErrorCode.PathJailViolation, $"File '{relativePath}' escapes workspace.");
            if (result.ExitCode == 47) throw new SandboxException(SandboxErrorCode.ProviderError, $"File '{relativePath}' exceeds max {maxBytes} bytes.");
            if (result.ExitCode != 0) throw new SandboxException(SandboxErrorCode.ProviderError, result.Stderr);
            return Convert.FromBase64String(result.Stdout.Trim());
        }

        public async Task<string> ReadFileTextAsync(
            string relativePath, long maxBytes = 2 * 1024 * 1024, CancellationToken ct = default)
            => Encoding.UTF8.GetString(await ReadFileBytesAsync(relativePath, maxBytes, ct).ConfigureAwait(false));

        public async Task WriteFileBytesAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            CloudSandboxHelpers.CheckNotReadOnly(Workdir, relativePath, _readOnlySet);
            var (target, _) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            var result = await ExecAsync(new SandboxExecRequest(
                CloudSandboxHelpers.BuildJailedWriteCmd(Workdir, target, Convert.ToBase64String(bytes.Span))), ct)
                .ConfigureAwait(false);
            if (result.ExitCode == 45) throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Write '{relativePath}' escapes workspace.");
            if (result.ExitCode != 0) throw new SandboxException(SandboxErrorCode.ProviderError, result.Stderr);
        }

        public Task WriteFileTextAsync(string relativePath, string content, CancellationToken ct = default)
            => WriteFileBytesAsync(relativePath, Encoding.UTF8.GetBytes(content), ct);

        public async Task<bool> EditFileAsync(
            string relativePath, string oldText, string newText, CancellationToken ct = default)
        {
            CloudSandboxHelpers.CheckNotReadOnly(Workdir, relativePath, _readOnlySet);
            var current = await ReadFileTextAsync(relativePath, ct: ct).ConfigureAwait(false);
            var index = current.IndexOf(oldText, StringComparison.Ordinal);
            if (index < 0) return false;
            await WriteFileTextAsync(relativePath,
                current[..index] + newText + current[(index + oldText.Length)..], ct).ConfigureAwait(false);
            return true;
        }

        public async Task<bool> DeleteFileAsync(string relativePath, CancellationToken ct = default)
        {
            CloudSandboxHelpers.CheckNotReadOnly(Workdir, relativePath, _readOnlySet, checkDescendants: true);
            var (target, rel) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            if (rel == ".") throw new SandboxException(SandboxErrorCode.PathJailViolation, "Cannot delete workspace root.");
            var result = await ExecAsync(new SandboxExecRequest(
                CloudSandboxHelpers.BuildJailedDeleteCmd(Workdir, target)), ct).ConfigureAwait(false);
            if (result.ExitCode == 44) return false;
            if (result.ExitCode == 45) throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Delete '{relativePath}' escapes workspace.");
            return result.ExitCode == 0;
        }

        public async Task<byte[]> ExportWorkspaceTarGzAsync(CancellationToken ct = default)
            => Convert.FromBase64String((await ExecAsync(new SandboxExecRequest(
                $"tar -czf - -C {CloudSandboxHelpers.ShellQuote(Workdir)} . | base64 | tr -d '\\n'"), ct)
                .ConfigureAwait(false)).Stdout.Trim());

        public Task ImportWorkspaceTarGzAsync(ReadOnlyMemory<byte> tarGzBytes, CancellationToken ct = default)
            => ExecAsync(new SandboxExecRequest(
                $"printf '%s' {CloudSandboxHelpers.ShellQuote(Convert.ToBase64String(tarGzBytes.Span))} | base64 -d | tar -xzf - -C {CloudSandboxHelpers.ShellQuote(Workdir)}"), ct);

        public async Task<SandboxLeaseRef> SnapshotAsync(CancellationToken ct = default)
        {
            var gate = provider.GetSandboxLock(AgentName, ThreadKey);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                string targetSandboxId;
                SandboxLeaseRef targetLease;
                bool isDestroyed;
                lock (_activityLock)
                {
                    targetSandboxId = SandboxId;
                    targetLease = _lease;
                    isDestroyed = _destroyed;
                }
                if (isDestroyed)
                {
                    throw new SandboxException(SandboxErrorCode.ProviderError,
                        $"E2B sandbox '{targetSandboxId}' has been destroyed and cannot be snapshotted.");
                }

                var activeKey = Key(AgentName, ThreadKey);
                if (provider._active.TryGetValue(activeKey, out var currentActive)
                    && !ReferenceEquals(currentActive, this))
                {
                    throw new SandboxException(SandboxErrorCode.ProviderError,
                        $"E2B sandbox handle for '{targetSandboxId}' is obsolete; active sandbox is '{currentActive.SandboxId}'.");
                }

                var stored = await ctx.LeaseStore.LoadAsync(AgentName, ThreadKey, ct).ConfigureAwait(false);
                if (stored is not null && !string.Equals(stored.SandboxId, targetSandboxId, StringComparison.Ordinal))
                {
                    throw new SandboxException(SandboxErrorCode.ProviderError,
                        $"E2B sandbox handle for '{targetSandboxId}' is obsolete; persisted lease references '{stored.SandboxId}'.");
                }

                using var request = provider.CreateApiRequest(HttpMethod.Post,
                    $"/sandboxes/{Uri.EscapeDataString(targetSandboxId)}/pause");
                request.Content = new StringContent("""{"memory":true}""", Encoding.UTF8, "application/json");
                using var response = await provider._http.SendAsync(request, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw await PlatformErrorAsync(response, $"Failed to pause E2B sandbox '{targetSandboxId}'", ct).ConfigureAwait(false);

                var updated = targetLease with { State = "snapshotted", LastActiveUtc = DateTimeOffset.UtcNow };
                lock (_activityLock)
                {
                    _lease = updated;
                    _paused = true;
                }
                await ctx.LeaseStore.SaveAsync(updated, ct).ConfigureAwait(false);
                provider.RecordAudit("snapshot", AgentName, ThreadKey, $"Paused E2B sandbox '{targetSandboxId}'.");
                return updated;
            }
            finally
            {
                gate.Release();
            }
        }

        public async Task DestroyAsync(bool purgeWorkspace = false, CancellationToken ct = default)
        {
            var gate = provider.GetSandboxLock(AgentName, ThreadKey);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await DestroyUnderLockAsync(purgeWorkspace, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }

        internal async Task DestroyUnderLockAsync(bool purgeWorkspace, CancellationToken ct)
        {
            string targetSandboxId;
            lock (_activityLock)
            {
                targetSandboxId = SandboxId;
                _destroyed = true;
                _reaped = true;
            }

            var activeKey = Key(AgentName, ThreadKey);
            if (provider._active.TryGetValue(activeKey, out var currentActive)
                && !ReferenceEquals(currentActive, this))
            {
                RevokeHooks();
                _accessToken = null;
                return;
            }

            var stored = await ctx.LeaseStore.LoadAsync(AgentName, ThreadKey, ct).ConfigureAwait(false);
            if (stored is not null && !string.Equals(stored.SandboxId, targetSandboxId, StringComparison.Ordinal))
            {
                RevokeHooks();
                _accessToken = null;
                return;
            }

            provider._active.TryRemove(new KeyValuePair<string, E2BSandbox>(activeKey, this));
            RevokeHooks();
            await provider.DeleteRemoteAsync(targetSandboxId, ct).ConfigureAwait(false);
            _accessToken = null;
            if (purgeWorkspace)
                await ctx.LeaseStore.DeleteAsync(AgentName, ThreadKey, ct).ConfigureAwait(false);
            else
            {
                var meta = _lease.Metadata is null
                    ? new Dictionary<string, string>(StringComparer.Ordinal)
                    : new Dictionary<string, string>(_lease.Metadata, StringComparer.Ordinal);
                meta["explicitlyDestroyed"] = "true";
                _lease = _lease with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow, Metadata = meta };
                await ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
            }
            provider.RecordAudit("lifecycle", AgentName, ThreadKey,
                $"Destroyed E2B sandbox '{targetSandboxId}' (purge={purgeWorkspace}).");
        }

        public ValueTask DisposeAsync()
        {
            RevokeHooks();
            _accessToken = null;
            return ValueTask.CompletedTask;
        }
    }
}
