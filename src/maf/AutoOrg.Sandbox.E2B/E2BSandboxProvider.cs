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
    private const string DenyAllIpv6 = "::/0";
    private const int DefaultSandboxTimeoutSeconds = 300;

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

    public async Task<SandboxAcquireResult> AcquireAsync(
        string agentName,
        string threadKey,
        SandboxProfileEntry profile,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
            throw new SandboxException(SandboxErrorCode.ProviderError,
                "E2B requires an API key in [sandboxes].api_key or E2B_API_KEY.");

        var network = await BuildNetworkPolicyAsync(profile, _ctx.Binding, ct).ConfigureAwait(false);
        var existing = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        var profileHash = SandboxConventions.ComputeProfileHash(profile, _ctx.BaseDirectory);
        var requestedEgress = profile.Egress.Trim().ToLowerInvariant();
        string? networkPolicyHash = requestedEgress is "deny_all" or "proxy_only"
            ? CloudSandboxHelpers.ComputeNetworkPolicyHash(BackendName, requestedEgress, network.AllowOut, network.DenyOut)
            : null;
        if (existing is not null && requestedEgress is "deny_all" or "proxy_only")
        {
            var storedNetHash = existing.Metadata?.GetValueOrDefault("networkPolicyHash");
            if (!string.Equals(existing.ProfileHash, profileHash, StringComparison.Ordinal)
                || !string.Equals(storedNetHash, networkPolicyHash, StringComparison.Ordinal))
            {
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Existing E2B sandbox '{existing.SandboxId}' does not match the requested profile/network policy under egress='{requestedEgress}'. " +
                    "Destroy the existing sandbox lease before re-acquiring with the updated egress policy.");
            }
        }
        if (existing is null && string.IsNullOrWhiteSpace(profile.Image))
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"E2B profile '{profile.Name}' requires image to name its E2B templateID.");
        var now = DateTimeOffset.UtcNow;
        var created = existing is null;
        var sandboxId = existing?.SandboxId
                        ?? SandboxConventions.ComputeSandboxId(BackendName, agentName, threadKey, _ctx.OrgScope);
        var hooks = _ctx.AttachRuntimeHooks?.Invoke(profile, agentName, threadKey);
        string? accessToken = null;
        string? remoteCreatedId = null;

        try
        {
            var env = CloudSandboxHelpers.BuildMergedRemoteEnv(profile, _ctx.Binding, hooks, null);
            JsonElement response;
            if (created)
            {
                response = await SendApiJsonAsync(HttpMethod.Post, "/v2/sandboxes", new
                {
                    templateID = profile.Image,
                    timeout = _sandboxTimeoutSeconds,
                    envVars = env,
                    allow_internet_access = network.AllowInternetAccess,
                    network = new { allowOut = network.AllowOut, denyOut = network.DenyOut }
                }, ct).ConfigureAwait(false);
            }
            else
            {
                response = await SendApiJsonAsync(HttpMethod.Post,
                    $"/v2/sandboxes/{Uri.EscapeDataString(sandboxId)}/connect", null, ct).ConfigureAwait(false);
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

            accessToken = GetString(response, "envdAccessToken");
            if (string.IsNullOrWhiteSpace(accessToken))
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"E2B {(created ? "create" : "connect")} response did not contain envdAccessToken.");

            var readOnlySet = CloudSandboxHelpers.LoadReadOnlyPaths(existing);
            var metadata = existing?.Metadata is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(existing.Metadata, StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(networkPolicyHash))
                metadata["networkPolicyHash"] = networkPolicyHash;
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
                MigrationCount: existing is not null && existing.HostNode != _ctx.HostNodeId
                    ? existing.MigrationCount + 1
                    : existing?.MigrationCount ?? 0,
                CreatedAtUtc: existing?.CreatedAtUtc ?? now,
                LastActiveUtc: now,
                Metadata: metadata);
            var sandbox = new E2BSandbox(this, _ctx, profile, readOnlySet, lease, hooks, accessToken);

            await sandbox.EnsureWorkdirAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(hooks?.ProxyCaCertificatePem))
            {
                var caRes = await sandbox.ExecAsync(
                    new SandboxExecRequest(CloudSandboxHelpers.BuildProvisionProxyCaCmd(hooks.ProxyCaCertificatePem)),
                    ct).ConfigureAwait(false);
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

            await _ctx.LeaseStore.SaveAsync(lease, ct).ConfigureAwait(false);
            _active.AddOrUpdate(Key(agentName, threadKey), sandbox, (_, previous) =>
            {
                previous.RevokeHooks();
                return sandbox;
            });
            RecordAudit("lifecycle", agentName, threadKey,
                $"Acquired E2B sandbox '{sandboxId}' (created={created}).");
            return new SandboxAcquireResult(sandbox, lease, created, false);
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
            return new E2BNetworkPolicy(false, Array.Empty<string>(), [DenyAllIpv4, DenyAllIpv6]);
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
                [DenyAllIpv4, DenyAllIpv6]);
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
            [DenyAllIpv4, DenyAllIpv6]);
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

    private async Task<JsonElement> SendApiJsonAsync(HttpMethod method, string path, object? body, CancellationToken ct)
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
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"E2B API {method} {path} failed (HTTP {(int)response.StatusCode}): {LimitErrorText(text)}");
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

    public async Task<bool> DestroyAsync(string agentName, string threadKey, bool purgeWorkspace = false,
        CancellationToken ct = default)
    {
        if (_active.TryRemove(Key(agentName, threadKey), out var sandbox))
        {
            await sandbox.DestroyAsync(purgeWorkspace, ct).ConfigureAwait(false);
            return true;
        }

        var lease = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (lease is null) return false;
        await DeleteRemoteAsync(lease.SandboxId, ct).ConfigureAwait(false);
        if (purgeWorkspace)
            await _ctx.LeaseStore.DeleteAsync(agentName, threadKey, ct).ConfigureAwait(false);
        else
            await _ctx.LeaseStore.SaveAsync(lease with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow }, ct)
                .ConfigureAwait(false);
        RecordAudit("lifecycle", agentName, threadKey,
            $"Destroyed E2B sandbox '{lease.SandboxId}' (purge={purgeWorkspace}).");
        return true;
    }

    public Task<int> ReapIdleAsync(TimeSpan idleTtl, bool snapshotOnIdle, CancellationToken ct = default)
        => Task.FromResult(0);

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

    private sealed class E2BSandbox(
        E2BSandboxProvider provider,
        SandboxProviderContext ctx,
        SandboxProfileEntry profile,
        HashSet<string> readOnlySet,
        SandboxLeaseRef lease,
        SandboxRuntimeHooks? hooks,
        string accessToken) : IAgentSandbox
    {
        private SandboxLeaseRef _lease = lease;
        private SandboxRuntimeHooks? _hooks = hooks;
        private string? _accessToken = accessToken;

        public string AgentName => _lease.AgentName;
        public string ThreadKey => _lease.ThreadKey;
        public string ProfileName => _lease.ProfileName;
        public string Backend => _lease.Backend;
        public string SandboxId => _lease.SandboxId;
        public string Workdir => profile.Workdir;
        public SandboxLeaseRef CurrentLease => _lease;

        internal void UpdateLease(SandboxLeaseRef value) => _lease = value;

        internal void RevokeHooks()
        {
            var activeHooks = Interlocked.Exchange(ref _hooks, null);
            try { activeHooks?.Revoke(); } catch { }
        }

        private string GetAccessToken()
            => _accessToken ?? throw new SandboxException(SandboxErrorCode.ProviderError,
                "E2B sandbox access token is no longer available.");

        internal async Task EnsureWorkdirAsync(CancellationToken ct)
        {
            var result = await StartProcessAsync("/bin/mkdir", ["-p", Workdir],
                CloudSandboxHelpers.BuildMergedRemoteEnv(profile, ctx.Binding, _hooks, null), "/", 30,
                ct, _ => { }).ConfigureAwait(false);
            if (result.ExitCode != 0)
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Could not create E2B workdir '{Workdir}': {result.Stderr}");
        }

        public async Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
        {
            var stopwatch = Stopwatch.StartNew();
            var execDir = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? Workdir
                : SandboxConventions.ResolveJailedPosixPath(Workdir, request.WorkingDirectory).AbsolutePath;
            var env = CloudSandboxHelpers.BuildMergedRemoteEnv(profile, ctx.Binding, _hooks, request.ExtraEnv);
            uint? processId = null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, request.TimeoutSeconds)));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

            try
            {
                var result = await StartProcessAsync("/bin/sh", ["-c", request.Command], env, execDir,
                    request.TimeoutSeconds, linked.Token, pid => processId = pid).ConfigureAwait(false);
                stopwatch.Stop();
                provider.RecordAudit("exec", AgentName, ThreadKey, "Executed command in E2B sandbox.",
                    new Dictionary<string, string>
                    {
                        ["exitCode"] = result.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["timedOut"] = "false"
                    });
                return result with { DurationMs = stopwatch.ElapsedMilliseconds };
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                stopwatch.Stop();
                if (processId is { } pid)
                    await StopProcessAsync(pid).ConfigureAwait(false);
                var timeoutMessage = $"Command timed out after {Math.Max(1, request.TimeoutSeconds)}s.";
                provider.RecordAudit("exec", AgentName, ThreadKey, "Command timed out in E2B sandbox.",
                    new Dictionary<string, string> { ["timedOut"] = "true" });
                return new SandboxExecResult(-1, "", timeoutMessage, stopwatch.ElapsedMilliseconds, TimedOut: true);
            }
            catch (OperationCanceledException)
            {
                stopwatch.Stop();
                if (processId is { } pid)
                    await StopProcessAsync(pid).ConfigureAwait(false);
                provider.RecordAudit("exec", AgentName, ThreadKey, "Command cancelled in E2B sandbox.",
                    new Dictionary<string, string> { ["cancelled"] = "true" });
                throw;
            }
        }

        private async Task<SandboxExecResult> StartProcessAsync(
            string command,
            string[] args,
            IReadOnlyDictionary<string, string> env,
            string cwd,
            int timeoutSeconds,
            CancellationToken ct,
            Action<uint> onStarted)
        {
            var frame = EncodeFrame(JsonSerializer.SerializeToUtf8Bytes(new
            {
                process = new { cmd = command, args, envs = env, cwd },
                stdin = false
            }));
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{ProcessUrl}/process.Process/Start");
            request.Headers.TryAddWithoutValidation("Connect-Protocol-Version", "1");
            request.Headers.TryAddWithoutValidation("E2b-Sandbox-Id", SandboxId);
            request.Headers.TryAddWithoutValidation("E2b-Sandbox-Port", "49983");
            request.Headers.TryAddWithoutValidation("X-Access-Token", GetAccessToken());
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
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"E2B Process.Start failed (HTTP {(int)response.StatusCode}): {LimitErrorText(body)}");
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
                    if (TryGetProperty(value, "error", out var error) && error.ValueKind != JsonValueKind.Null
                        && !(error.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(error.GetString())))
                        throw CreateConnectError(error);
                    if (TryGetProperty(value, "exit_code", out var code) && code.TryGetInt32(out var parsed))
                        exitCode = parsed;
                    else if (TryGetProperty(value, "exitCode", out code) && code.TryGetInt32(out parsed))
                        exitCode = parsed;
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

        private async Task StopProcessAsync(uint pid)
        {
            await SendSignalAsync(pid, "SIGNAL_SIGTERM").ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            await SendSignalAsync(pid, "SIGNAL_SIGKILL").ConfigureAwait(false);
        }

        private async Task SendSignalAsync(uint pid, string signal)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{ProcessUrl}/process.Process/SendSignal");
            request.Headers.TryAddWithoutValidation("Connect-Protocol-Version", "1");
            request.Headers.TryAddWithoutValidation("E2b-Sandbox-Id", SandboxId);
            request.Headers.TryAddWithoutValidation("E2b-Sandbox-Port", "49983");
            request.Headers.TryAddWithoutValidation("X-Access-Token", GetAccessToken());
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
            return CloudSandboxHelpers.ParseListOutput(result.Stdout, readOnlySet);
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
            CloudSandboxHelpers.CheckNotReadOnly(Workdir, relativePath, readOnlySet);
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
            CloudSandboxHelpers.CheckNotReadOnly(Workdir, relativePath, readOnlySet);
            var current = await ReadFileTextAsync(relativePath, ct: ct).ConfigureAwait(false);
            var index = current.IndexOf(oldText, StringComparison.Ordinal);
            if (index < 0) return false;
            await WriteFileTextAsync(relativePath,
                current[..index] + newText + current[(index + oldText.Length)..], ct).ConfigureAwait(false);
            return true;
        }

        public async Task<bool> DeleteFileAsync(string relativePath, CancellationToken ct = default)
        {
            CloudSandboxHelpers.CheckNotReadOnly(Workdir, relativePath, readOnlySet, checkDescendants: true);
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
            using var request = provider.CreateApiRequest(HttpMethod.Post,
                $"/sandboxes/{Uri.EscapeDataString(SandboxId)}/pause");
            request.Content = new StringContent("""{"memory":true}""", Encoding.UTF8, "application/json");
            using var response = await provider._http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await PlatformErrorAsync(response, $"Failed to pause E2B sandbox '{SandboxId}'", ct).ConfigureAwait(false);
            _lease = _lease with { State = "snapshotted", LastActiveUtc = DateTimeOffset.UtcNow };
            await ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
            provider.RecordAudit("snapshot", AgentName, ThreadKey, $"Paused E2B sandbox '{SandboxId}'.");
            return _lease;
        }

        public async Task DestroyAsync(bool purgeWorkspace = false, CancellationToken ct = default)
        {
            RevokeHooks();
            await provider.DeleteRemoteAsync(SandboxId, ct).ConfigureAwait(false);
            _accessToken = null;
            if (purgeWorkspace)
                await ctx.LeaseStore.DeleteAsync(AgentName, ThreadKey, ct).ConfigureAwait(false);
            else
            {
                _lease = _lease with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow };
                await ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
            }
            provider.RecordAudit("lifecycle", AgentName, ThreadKey,
                $"Destroyed E2B sandbox '{SandboxId}' (purge={purgeWorkspace}).");
        }

        public ValueTask DisposeAsync()
        {
            RevokeHooks();
            _accessToken = null;
            return ValueTask.CompletedTask;
        }
    }
}
