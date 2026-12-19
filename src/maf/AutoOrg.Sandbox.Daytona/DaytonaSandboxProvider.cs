using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Sandbox.Daytona;

public static class DaytonaSandboxProviders
{
    public static void Register()
        => AgentSandboxFactory.Register("daytona", ctx => new DaytonaSandboxProvider(ctx));
}

/// <summary>
/// Native Daytona cloud sandbox provider (`backend = "daytona"`).
/// Uses Daytona's `/sandbox` control-plane API (`POST /sandbox`, `GET /sandbox/{id}`,
/// `POST /sandbox/{id}/start`, `GET /sandbox/{id}/toolbox-proxy-url`, `POST /sandbox/{id}/snapshot`,
/// `DELETE /sandbox/{id}`) and executes commands through `{toolboxProxyUrl}/{sandboxId}/process/execute`
/// under `/bin/sh -c`.
/// </summary>
public sealed class DaytonaSandboxProvider : IAgentSandboxProvider
{
    private const string DefaultApiUrl = "https://app.daytona.io/api";
    private const int DefaultWaitTimeoutSeconds = 120;
    private const int ControlPlaneTimeoutSeconds = 120;
    private const int MaxAuditEvents = 1000;

    private readonly SandboxProviderContext _ctx;
    private readonly string _baseUrl;
    private readonly string? _apiKey;
    private readonly int _waitTimeoutSeconds;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly ConcurrentDictionary<string, DaytonaSandbox> _active = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sandboxLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<SandboxAuditEvent> _audit = new();

    public string BackendName => "daytona";
    public string BackendDescription => $"daytona ({_baseUrl})";
    internal Func<string, CancellationToken, Task<IPAddress[]>>? ProxyHostResolver { get; set; }

    public DaytonaSandboxProvider(SandboxProviderContext ctx)
        : this(ctx, new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, ownsHttp: true)
    {
    }

    internal DaytonaSandboxProvider(SandboxProviderContext ctx, HttpClient http)
        : this(ctx, http, ownsHttp: false)
    {
    }

    private DaytonaSandboxProvider(SandboxProviderContext ctx, HttpClient http, bool ownsHttp)
    {
        _ctx = ctx;
        _http = http;
        _ownsHttp = ownsHttp;
        var opts = ctx.Binding.Options;
        _baseUrl = (opts?.GetValueOrDefault("api_url")
                    ?? Environment.GetEnvironmentVariable("DAYTONA_API_URL")
                    ?? DefaultApiUrl).TrimEnd('/');
        _apiKey = opts?.GetValueOrDefault("api_key")
                  ?? Environment.GetEnvironmentVariable("DAYTONA_API_KEY");
        _waitTimeoutSeconds = int.TryParse(opts?.GetValueOrDefault("wait_timeout_sec"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var w)
            ? Math.Clamp(w, 1, 600)
            : DefaultWaitTimeoutSeconds;
    }

    private static string Key(string agentName, string threadKey) => $"{agentName}::{threadKey}";

    private SemaphoreSlim GetSandboxLock(string agentName, string threadKey)
        => _sandboxLocks.GetOrAdd(Key(agentName, threadKey), _ => new SemaphoreSlim(1, 1));

    private static bool IsLiveLeaseState(string? state)
        => string.Equals(state, "running", StringComparison.OrdinalIgnoreCase)
           || string.Equals(state, "snapshotted", StringComparison.OrdinalIgnoreCase);

    internal static bool IsStaleStatus(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.NotFound or HttpStatusCode.BadGateway;

    internal static bool IsStoppedSandboxExecError(HttpStatusCode statusCode, string? detail)
    {
        if (statusCode is not (HttpStatusCode.BadRequest
                or HttpStatusCode.Conflict
                or HttpStatusCode.PreconditionFailed
                or HttpStatusCode.ServiceUnavailable))
            return false;
        if (string.IsNullOrWhiteSpace(detail))
            return false;
        return detail.Contains("is the sandbox started", StringComparison.OrdinalIgnoreCase)
               || detail.Contains("no ip address found", StringComparison.OrdinalIgnoreCase)
               || detail.Contains("failed to resolve container ip", StringComparison.OrdinalIgnoreCase)
               || detail.Contains("sandbox is stopped", StringComparison.OrdinalIgnoreCase)
               || detail.Contains("sandbox is not started", StringComparison.OrdinalIgnoreCase)
               || detail.Contains("sandbox not started", StringComparison.OrdinalIgnoreCase)
               || detail.Contains("sandbox is not running", StringComparison.OrdinalIgnoreCase);
    }

    internal void RecordAudit(string kind, string agentName, string threadKey, string summary, IReadOnlyDictionary<string, string>? attrs = null)
    {
        var ev = new SandboxAuditEvent(DateTimeOffset.UtcNow, kind, agentName, threadKey, summary, attrs);
        _audit.Enqueue(ev);
        while (_audit.Count > MaxAuditEvents && _audit.TryDequeue(out _)) { }
        _ctx.OnAuditEvent?.Invoke(ev);
    }

    public async Task<SandboxAcquireResult> AcquireAsync(string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct = default)
    {
        CloudSandboxHelpers.ValidateCloudEgressPolicy(BackendName, _ctx.Binding, profile);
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
        var existing = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        var profileHash = SandboxConventions.ComputeProfileHash(profile, _ctx.BaseDirectory);
        var runtimePolicyHash = CloudSandboxHelpers.ComputeRuntimePolicyHash(profile);
        var requestedEgress = profile.Egress.Trim().ToLowerInvariant();
        var (networkPolicyHash, resolvedFirewallCidrs) = await ComputeDesiredNetworkPolicyAsync(profile, ct).ConfigureAwait(false);

        var activeKey = Key(agentName, threadKey);
        bool existingIsLive = existing is not null && IsLiveLeaseState(existing.State);

        // Probe live leases even when cached in _active so externally deleted or stopped sandboxes are handled before setup.
        string? probedState = null;
        string? probedToolboxUrl = null;
        bool restartedOnAcquire = false;
        string? failedStartSandboxId = null;
        if (existingIsLive)
        {
            var probe = await ProbeRemoteSandboxAsync(existing!.SandboxId, ct).ConfigureAwait(false);
            if (!probe.Exists)
            {
                if (_active.TryRemove(activeKey, out var staleSbx))
                    staleSbx.RevokeHooks();
                RecordAudit("lifecycle", agentName, threadKey,
                    $"Detected stale Daytona sandbox '{existing.SandboxId}' during acquire; provisioning replacement.");
                existingIsLive = false;
                existing = existing with { State = "terminated" };
            }
            else
            {
                probedState = probe.State;
                probedToolboxUrl = probe.ToolboxProxyUrl;
            }
        }

        if (existingIsLive && requestedEgress is "deny_all" or "proxy_only")
        {
            var storedNetHash = existing!.Metadata?.GetValueOrDefault("networkPolicyHash");
            if (!string.Equals(existing.ProfileHash, profileHash, StringComparison.Ordinal)
                || !string.Equals(storedNetHash, networkPolicyHash, StringComparison.Ordinal))
            {
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Existing Daytona sandbox '{existing.SandboxId}' does not match the requested profile/network policy under egress='{requestedEgress}'. " +
                    "Destroy the existing sandbox lease before re-acquiring with the updated egress policy.");
            }
        }

        bool isDaytonaTokenBound = existingIsLive
            && string.Equals(existing!.Metadata?.GetValueOrDefault("daytonaProxyTokenBound"), "true", StringComparison.OrdinalIgnoreCase);
        DaytonaSandbox? reusableTokenBoundSbx = null;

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
                    reusableTokenBoundSbx = activeSbx;
            }

            if (reusableTokenBoundSbx is null)
            {
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Existing Daytona sandbox '{existing!.SandboxId}' was created with an immutable outboundProxyUrl lease token whose runtime policy, live hook state, or identity TTL can no longer be reused safely. " +
                    "Destroy and recreate the sandbox lease so Daytona receives a fresh outboundProxyUrl.");
            }
        }

        if (existingIsLive
            && !string.IsNullOrWhiteSpace(probedState)
            && !probedState.Equals("started", StringComparison.OrdinalIgnoreCase))
        {
            var (started, startedUrl, restarted, startError) = await TryEnsureRemoteSandboxStartedAsync(
                existing!.SandboxId, probedState, probedToolboxUrl, ct).ConfigureAwait(false);
            if (started)
            {
                probedToolboxUrl = startedUrl ?? probedToolboxUrl;
                restartedOnAcquire = restarted;
                if (restarted)
                {
                    RecordAudit("lifecycle", agentName, threadKey,
                        $"Restarted stopped Daytona sandbox '{existing.SandboxId}' during acquire.");
                }
            }
            else
            {
                failedStartSandboxId = existing.SandboxId;
                if (_active.TryRemove(activeKey, out var staleSbx))
                    staleSbx.RevokeHooks();
                RecordAudit("lifecycle", agentName, threadKey,
                    $"Failed to start stopped Daytona sandbox '{existing.SandboxId}' during acquire ({startError ?? "unknown error"}); provisioning replacement.");
                existingIsLive = false;
                isDaytonaTokenBound = false;
                reusableTokenBoundSbx = null;
                existing = existing with { State = "terminated" };
            }
        }

        if (isDaytonaTokenBound && reusableTokenBoundSbx is not null)
        {
            var refreshedMeta = reusableTokenBoundSbx.CurrentLease.Metadata is not null
                ? new Dictionary<string, string>(reusableTokenBoundSbx.CurrentLease.Metadata, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(probedToolboxUrl))
            {
                reusableTokenBoundSbx.UpdateToolboxProxyUrl(probedToolboxUrl);
                refreshedMeta["toolboxProxyUrl"] = probedToolboxUrl;
            }
            if (restartedOnAcquire && !string.IsNullOrWhiteSpace(reusableTokenBoundSbx.CurrentHooks?.ProxyCaCertificatePem))
            {
                using (reusableTokenBoundSbx.SuppressRecovery())
                {
                    var caRes = await reusableTokenBoundSbx.ExecInternalAsync(
                        new SandboxExecRequest(CloudSandboxHelpers.BuildProvisionProxyCaCmd(reusableTokenBoundSbx.CurrentHooks.ProxyCaCertificatePem), TimeoutSeconds: 30),
                        cwdOverride: null,
                        allowRecovery: false,
                        ct).ConfigureAwait(false);
                    if (caRes.ExitCode != 0)
                    {
                        var detail = !string.IsNullOrWhiteSpace(caRes.Stderr) ? caRes.Stderr : caRes.Stdout;
                        throw new SandboxException(SandboxErrorCode.ProviderError,
                            $"Failed to provision proxy CA bundle in Daytona sandbox '{reusableTokenBoundSbx.SandboxId}': {detail}");
                    }
                }
            }
            var refreshedLease = reusableTokenBoundSbx.CurrentLease with
            {
                State = "running",
                LastActiveUtc = DateTimeOffset.UtcNow,
                Metadata = refreshedMeta
            };
            reusableTokenBoundSbx.UpdateLease(refreshedLease);
            await _ctx.LeaseStore.SaveAsync(refreshedLease, ct).ConfigureAwait(false);
            return new SandboxAcquireResult(reusableTokenBoundSbx, refreshedLease, Created: false, Hydrated: false);
        }

        bool needsCreate = !existingIsLive;
        var (sbx, lease, hydrated) = await ProvisionSandboxAsync(
            agentName, threadKey, profile, existing, needsCreate,
            profileHash, runtimePolicyHash, networkPolicyHash, resolvedFirewallCidrs,
            probedToolboxUrl, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(failedStartSandboxId)
            && !string.Equals(failedStartSandboxId, lease.SandboxId, StringComparison.Ordinal))
        {
            await TryDeleteReplacedSandboxAsync(failedStartSandboxId, agentName, threadKey, ct).ConfigureAwait(false);
        }
        return new SandboxAcquireResult(sbx, lease, needsCreate, hydrated);
    }

    internal async Task RecoverStaleSandboxAsync(DaytonaSandbox sandbox, SandboxProfileEntry profile, string failedSandboxId, CancellationToken ct)
    {
        var gate = GetSandboxLock(sandbox.AgentName, sandbox.ThreadKey);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!string.Equals(sandbox.SandboxId, failedSandboxId, StringComparison.Ordinal))
                return;

            await ReplaceStaleSandboxUnderLockAsync(sandbox, profile, failedSandboxId, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task RecoverStoppedSandboxAsync(DaytonaSandbox sandbox, SandboxProfileEntry profile, string failedSandboxId, CancellationToken ct)
    {
        var gate = GetSandboxLock(sandbox.AgentName, sandbox.ThreadKey);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!string.Equals(sandbox.SandboxId, failedSandboxId, StringComparison.Ordinal))
                return;

            var shouldDeleteOldSandbox = false;
            var probe = await ProbeRemoteSandboxAsync(failedSandboxId, ct).ConfigureAwait(false);
            if (probe.Exists)
            {
                if (!string.IsNullOrWhiteSpace(probe.State)
                    && probe.State.Equals("started", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(probe.ToolboxProxyUrl))
                        sandbox.UpdateToolboxProxyUrl(probe.ToolboxProxyUrl);
                    return;
                }

                var startState = string.IsNullOrWhiteSpace(probe.State) ? "stopped" : probe.State;
                var (started, startedUrl, restarted, startError) = await TryEnsureRemoteSandboxStartedAsync(
                    failedSandboxId, startState, probe.ToolboxProxyUrl, ct).ConfigureAwait(false);
                if (started)
                {
                    var updatedMeta = sandbox.CurrentLease.Metadata is not null
                        ? new Dictionary<string, string>(sandbox.CurrentLease.Metadata, StringComparer.Ordinal)
                        : new Dictionary<string, string>(StringComparer.Ordinal);
                    if (!string.IsNullOrWhiteSpace(startedUrl))
                    {
                        sandbox.UpdateToolboxProxyUrl(startedUrl);
                        updatedMeta["toolboxProxyUrl"] = startedUrl;
                    }
                    var updatedLease = sandbox.CurrentLease with
                    {
                        State = "running",
                        LastActiveUtc = DateTimeOffset.UtcNow,
                        Metadata = updatedMeta
                    };
                    sandbox.UpdateLease(updatedLease);
                    await _ctx.LeaseStore.SaveAsync(updatedLease, ct).ConfigureAwait(false);

                    if (restarted && !string.IsNullOrWhiteSpace(sandbox.CurrentHooks?.ProxyCaCertificatePem))
                    {
                        using (sandbox.SuppressRecovery())
                        {
                            var caRes = await sandbox.ExecInternalAsync(
                                new SandboxExecRequest(CloudSandboxHelpers.BuildProvisionProxyCaCmd(sandbox.CurrentHooks.ProxyCaCertificatePem), TimeoutSeconds: 30),
                                cwdOverride: null,
                                allowRecovery: false,
                                ct).ConfigureAwait(false);
                            if (caRes.ExitCode != 0)
                            {
                                var detail = !string.IsNullOrWhiteSpace(caRes.Stderr) ? caRes.Stderr : caRes.Stdout;
                                throw new SandboxException(SandboxErrorCode.ProviderError,
                                    $"Failed to provision proxy CA bundle in Daytona sandbox '{failedSandboxId}': {detail}");
                            }
                        }
                    }

                    RecordAudit("lifecycle", sandbox.AgentName, sandbox.ThreadKey,
                        $"Restarted stopped Daytona sandbox '{failedSandboxId}' during exec.");
                    return;
                }

                shouldDeleteOldSandbox = true;
                RecordAudit("lifecycle", sandbox.AgentName, sandbox.ThreadKey,
                    $"Failed to start stopped Daytona sandbox '{failedSandboxId}' during exec ({startError ?? "unknown error"}); provisioning replacement.");
            }

            await ReplaceStaleSandboxUnderLockAsync(sandbox, profile, failedSandboxId, ct).ConfigureAwait(false);
            if (shouldDeleteOldSandbox
                && !string.Equals(failedSandboxId, sandbox.SandboxId, StringComparison.Ordinal))
            {
                await TryDeleteReplacedSandboxAsync(failedSandboxId, sandbox.AgentName, sandbox.ThreadKey, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task TryDeleteReplacedSandboxAsync(string oldSandboxId, string agentName, string threadKey, CancellationToken ct)
    {
        try
        {
            await DeleteRemoteSandboxAsync(oldSandboxId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            RecordAudit("lifecycle", agentName, threadKey,
                $"Best-effort cleanup of replaced Daytona sandbox '{oldSandboxId}' failed: {ex.Message}");
        }
    }

    private async Task ReplaceStaleSandboxUnderLockAsync(DaytonaSandbox sandbox, SandboxProfileEntry profile, string failedSandboxId, CancellationToken ct)
    {
        var activeKey = Key(sandbox.AgentName, sandbox.ThreadKey);
        _active.TryRemove(activeKey, out _);
        sandbox.RevokeHooks();

        var stored = await _ctx.LeaseStore.LoadAsync(sandbox.AgentName, sandbox.ThreadKey, ct).ConfigureAwait(false)
                     ?? sandbox.CurrentLease;
        var staleCleared = stored with { State = "terminated" };
        var profileHash = SandboxConventions.ComputeProfileHash(profile, _ctx.BaseDirectory);
        var runtimePolicyHash = CloudSandboxHelpers.ComputeRuntimePolicyHash(profile);
        var (networkPolicyHash, resolvedFirewallCidrs) = await ComputeDesiredNetworkPolicyAsync(profile, ct).ConfigureAwait(false);

        var (_, newLease, hydrated, newHooks, newToolboxUrl, newReadOnlySet) = await ProvisionSandboxCoreAsync(
            sandbox.AgentName, sandbox.ThreadKey, profile, staleCleared, needsCreate: true,
            profileHash, runtimePolicyHash, networkPolicyHash, resolvedFirewallCidrs,
            overrideToolboxProxyUrl: null, targetSandbox: sandbox, ct).ConfigureAwait(false);

        sandbox.ApplyRecoveredState(newLease, newHooks, newToolboxUrl, newReadOnlySet);
        await _ctx.LeaseStore.SaveAsync(newLease, ct).ConfigureAwait(false);
        _active[activeKey] = sandbox;
        RecordAudit("lifecycle", sandbox.AgentName, sandbox.ThreadKey,
            $"Recovered stale Daytona sandbox '{failedSandboxId}' -> '{newLease.SandboxId}' (hydrated={hydrated}).");
    }

    private async Task<(DaytonaSandbox Sandbox, SandboxLeaseRef Lease, bool Hydrated)> ProvisionSandboxAsync(
        string agentName,
        string threadKey,
        SandboxProfileEntry profile,
        SandboxLeaseRef? existing,
        bool needsCreate,
        string profileHash,
        string runtimePolicyHash,
        string? networkPolicyHash,
        IReadOnlyList<string> resolvedFirewallCidrs,
        string? overrideToolboxProxyUrl,
        CancellationToken ct)
    {
        var (sbx, lease, hydrated, _, _, _) = await ProvisionSandboxCoreAsync(
            agentName, threadKey, profile, existing, needsCreate,
            profileHash, runtimePolicyHash, networkPolicyHash, resolvedFirewallCidrs,
            overrideToolboxProxyUrl, targetSandbox: null, ct).ConfigureAwait(false);
        var activeKey = Key(agentName, threadKey);
        await _ctx.LeaseStore.SaveAsync(lease, ct).ConfigureAwait(false);
        _active.AddOrUpdate(activeKey, sbx, (_, prev) =>
        {
            if (!ReferenceEquals(prev, sbx)) prev.RevokeHooks();
            return sbx;
        });
        return (sbx, lease, hydrated);
    }

    private async Task<(DaytonaSandbox Sandbox, SandboxLeaseRef Lease, bool Hydrated, SandboxRuntimeHooks? Hooks, string? ToolboxProxyUrl, HashSet<string> ReadOnlySet)> ProvisionSandboxCoreAsync(
        string agentName,
        string threadKey,
        SandboxProfileEntry profile,
        SandboxLeaseRef? existing,
        bool needsCreate,
        string profileHash,
        string runtimePolicyHash,
        string? networkPolicyHash,
        IReadOnlyList<string> resolvedFirewallCidrs,
        string? overrideToolboxProxyUrl,
        DaytonaSandbox? targetSandbox,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var sandboxId = (!needsCreate && existing is not null)
            ? existing.SandboxId
            : SandboxConventions.ComputeSandboxId(BackendName, agentName, threadKey, _ctx.OrgScope);
        var hooks = _ctx.AttachRuntimeHooks?.Invoke(profile, agentName, threadKey);
        string? createdRemoteId = null;
        try
        {
            var mergedEnv = CloudSandboxHelpers.BuildMergedRemoteEnv(profile, _ctx.Binding, hooks, null);
            bool boundDaytonaLeaseToken = false;
            string? toolboxProxyUrl = !needsCreate
                ? (overrideToolboxProxyUrl ?? existing?.Metadata?.GetValueOrDefault("toolboxProxyUrl"))
                : null;

            if (needsCreate)
            {
                var explicitSnapshot = existing?.SnapshotId
                                       ?? _ctx.Binding.Options?.GetValueOrDefault("snapshot")?.Trim();
                if (string.IsNullOrWhiteSpace(explicitSnapshot)) explicitSnapshot = null;

                var payload = BuildCreatePayload(
                    agentName, threadKey, explicitSnapshot, profile, mergedEnv, resolvedFirewallCidrs,
                    out boundDaytonaLeaseToken);
                using var req = CreateReq(HttpMethod.Post, "/sandbox", payload);
                using var resp = await SendControlPlaneAsync(req, ct).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    throw BuildCreateFailureException(resp.StatusCode, body, profile.Egress);

                string? state = null;
                if (body.TrimStart().StartsWith('{'))
                {
                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("id", out var idEl) && idEl.GetString() is { } remoteId && !string.IsNullOrWhiteSpace(remoteId))
                        sandboxId = remoteId;
                    if (root.TryGetProperty("state", out var stEl) && stEl.ValueKind == JsonValueKind.String)
                        state = stEl.GetString();
                    toolboxProxyUrl = TryExtractToolboxUrl(root) ?? toolboxProxyUrl;
                }
                createdRemoteId = sandboxId;

                if (!string.IsNullOrWhiteSpace(state) && !string.Equals(state, "started", StringComparison.OrdinalIgnoreCase))
                {
                    var readyUrl = await WaitForSandboxStartedAsync(sandboxId, state, ct).ConfigureAwait(false);
                    toolboxProxyUrl = readyUrl ?? toolboxProxyUrl;
                }
            }

            if (string.IsNullOrWhiteSpace(toolboxProxyUrl))
                toolboxProxyUrl = await FetchToolboxProxyUrlAsync(sandboxId, ct).ConfigureAwait(false);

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
            if (!string.IsNullOrWhiteSpace(toolboxProxyUrl))
                meta["toolboxProxyUrl"] = toolboxProxyUrl;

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
                SnapshotId: existing?.SnapshotId,
                WorkspaceArchiveFileId: existing?.WorkspaceArchiveFileId,
                WorkspaceArchiveScope: existing?.WorkspaceArchiveScope,
                MigrationCount: existing is not null && existing.HostNode != _ctx.HostNodeId
                    ? existing.MigrationCount + 1
                    : existing?.MigrationCount ?? 0,
                CreatedAtUtc: existing?.CreatedAtUtc ?? now,
                LastActiveUtc: now,
                Metadata: meta);

            DaytonaSandbox sbx;
            if (targetSandbox is not null)
            {
                targetSandbox.ApplyRecoveredState(lease, hooks, toolboxProxyUrl, readOnlySet);
                sbx = targetSandbox;
            }
            else
            {
                sbx = new DaytonaSandbox(this, _ctx, profile, readOnlySet, lease, hooks, toolboxProxyUrl);
            }

            bool hydrated = false;
            using (sbx.SuppressRecovery())
            {
                if (needsCreate)
                    await sbx.EnsureWorkdirAsync(ct).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(hooks?.ProxyCaCertificatePem))
                {
                    var caRes = await sbx.ExecInternalAsync(
                        new SandboxExecRequest(CloudSandboxHelpers.BuildProvisionProxyCaCmd(hooks.ProxyCaCertificatePem), TimeoutSeconds: 30),
                        cwdOverride: null,
                        allowRecovery: false,
                        ct).ConfigureAwait(false);
                    if (caRes.ExitCode != 0)
                    {
                        var detail = !string.IsNullOrWhiteSpace(caRes.Stderr) ? caRes.Stderr : caRes.Stdout;
                        throw new SandboxException(SandboxErrorCode.ProviderError,
                            $"Failed to provision proxy CA bundle in Daytona sandbox '{sandboxId}': {detail}");
                    }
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
            return (sbx, lease, hydrated, hooks, toolboxProxyUrl, readOnlySet);
        }
        catch
        {
            try { hooks?.Revoke(); } catch { }
            if (!string.IsNullOrWhiteSpace(createdRemoteId))
            {
                try { await DeleteRemoteSandboxAsync(createdRemoteId, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
            throw;
        }
    }

    private async Task<(bool Exists, string? State, string? ToolboxProxyUrl)> ProbeRemoteSandboxAsync(string sandboxId, CancellationToken ct)
    {
        try
        {
            using var req = CreateReq(HttpMethod.Get, $"/sandbox/{Uri.EscapeDataString(sandboxId)}");
            using var resp = await SendControlPlaneAsync(req, ct).ConfigureAwait(false);
            if (IsStaleStatus(resp.StatusCode))
                return (false, null, null);
            if (!resp.IsSuccessStatusCode)
                return (true, null, null);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!body.TrimStart().StartsWith('{'))
                return (true, null, null);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var state = root.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
            if (state is not null && IsTerminalDeadState(state))
                return (false, state, null);
            return (true, state, TryExtractToolboxUrl(root));
        }
        catch (HttpRequestException)
        {
            return (true, null, null);
        }
    }

    private static bool IsTerminalDeadState(string state)
        => state.Equals("destroyed", StringComparison.OrdinalIgnoreCase)
           || state.Equals("destroying", StringComparison.OrdinalIgnoreCase)
           || state.Equals("archived", StringComparison.OrdinalIgnoreCase)
           || state.Equals("archiving", StringComparison.OrdinalIgnoreCase)
           || state.Equals("error", StringComparison.OrdinalIgnoreCase)
           || state.Equals("build_failed", StringComparison.OrdinalIgnoreCase);

    private async Task<(bool Started, string? ToolboxProxyUrl, bool Restarted, string? Error)> TryEnsureRemoteSandboxStartedAsync(
        string sandboxId,
        string initialState,
        string? initialToolboxUrl,
        CancellationToken ct)
    {
        try
        {
            var state = initialState;

            if (state.Equals("started", StringComparison.OrdinalIgnoreCase))
                return (true, initialToolboxUrl, false, null);
            if (IsTerminalDeadState(state))
                return (false, null, false, $"sandbox is in terminal state '{state}'");

            if (state.Equals("stopping", StringComparison.OrdinalIgnoreCase))
            {
                var (settledState, settledUrl) = await WaitWhileStoppingAsync(sandboxId, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(settledState) || IsTerminalDeadState(settledState))
                    return (false, null, false, $"sandbox entered terminal state '{settledState ?? "unknown"}'");
                if (settledState.Equals("started", StringComparison.OrdinalIgnoreCase))
                {
                    var resolvedUrl = !string.IsNullOrWhiteSpace(settledUrl)
                        ? settledUrl
                        : await FetchToolboxProxyUrlAsync(sandboxId, ct).ConfigureAwait(false);
                    return (true, resolvedUrl, false, null);
                }
                state = settledState;
            }

            if (state.Equals("stopped", StringComparison.OrdinalIgnoreCase))
            {
                var startedUrl = await StartRemoteSandboxAsync(sandboxId, ct).ConfigureAwait(false);
                return (true, startedUrl, true, null);
            }

            var readyUrl = await WaitForSandboxStartedAsync(sandboxId, state, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(readyUrl))
                readyUrl = await FetchToolboxProxyUrlAsync(sandboxId, ct).ConfigureAwait(false);
            return (true, readyUrl, false, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (false, null, false, ex.Message);
        }
    }

    private async Task<(string? State, string? ToolboxProxyUrl)> WaitWhileStoppingAsync(string sandboxId, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(_waitTimeoutSeconds);
        int attempt = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow >= deadline)
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Timed out waiting for Daytona sandbox '{sandboxId}' to finish stopping after {_waitTimeoutSeconds}s.");

            var delayMs = attempt < 5 ? 200 : attempt < 15 ? 500 : 1000;
            attempt++;
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(delayMs, remaining.TotalMilliseconds)), ct).ConfigureAwait(false);

            using var req = CreateReq(HttpMethod.Get, $"/sandbox/{Uri.EscapeDataString(sandboxId)}");
            using var resp = await SendControlPlaneAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var detail = CloudSandboxHelpers.ExtractProviderErrorMessage(body);
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Failed to poll stopping Daytona sandbox '{sandboxId}' (HTTP {(int)resp.StatusCode}){(string.IsNullOrWhiteSpace(detail) ? "" : $": {detail}")}.");
            }
            if (body.TrimStart().StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var state = root.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
                if (!string.IsNullOrWhiteSpace(state) && !state.Equals("stopping", StringComparison.OrdinalIgnoreCase))
                    return (state, TryExtractToolboxUrl(root));
            }
        }
    }

    private async Task<string?> StartRemoteSandboxAsync(string sandboxId, CancellationToken ct)
    {
        using var req = CreateReq(HttpMethod.Post, $"/sandbox/{Uri.EscapeDataString(sandboxId)}/start");
        using var resp = await SendControlPlaneAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var detail = CloudSandboxHelpers.ExtractProviderErrorMessage(body);
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Failed to start Daytona sandbox '{sandboxId}' (HTTP {(int)resp.StatusCode}){(string.IsNullOrWhiteSpace(detail) ? "" : $": {detail}")}.");
        }

        string? state = null;
        string? toolboxProxyUrl = null;
        if (body.TrimStart().StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("state", out var stEl) && stEl.ValueKind == JsonValueKind.String)
                state = stEl.GetString();
            toolboxProxyUrl = TryExtractToolboxUrl(root);
        }

        if (string.Equals(state, "started", StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(toolboxProxyUrl)
                ? toolboxProxyUrl
                : await FetchToolboxProxyUrlAsync(sandboxId, ct).ConfigureAwait(false);
        }

        var readyUrl = await WaitForSandboxStartedAsync(sandboxId, string.IsNullOrWhiteSpace(state) ? "starting" : state, ct).ConfigureAwait(false);
        var resolvedUrl = readyUrl ?? toolboxProxyUrl;
        return !string.IsNullOrWhiteSpace(resolvedUrl)
            ? resolvedUrl
            : await FetchToolboxProxyUrlAsync(sandboxId, ct).ConfigureAwait(false);
    }

    private async Task<string?> WaitForSandboxStartedAsync(string sandboxId, string initialState, CancellationToken ct)
    {
        if (IsTerminalDeadState(initialState))
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Daytona sandbox '{sandboxId}' entered terminal state '{initialState}'.");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(_waitTimeoutSeconds);
        int attempt = 0;
        string lastState = initialState;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow >= deadline)
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Timed out waiting for Daytona sandbox '{sandboxId}' to reach 'started' state after {_waitTimeoutSeconds}s (last state: '{lastState}').");

            var delayMs = attempt < 5 ? 200 : attempt < 15 ? 500 : 1000;
            attempt++;
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(delayMs, remaining.TotalMilliseconds)), ct).ConfigureAwait(false);

            using var req = CreateReq(HttpMethod.Get, $"/sandbox/{Uri.EscapeDataString(sandboxId)}");
            using var resp = await SendControlPlaneAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var detail = CloudSandboxHelpers.ExtractProviderErrorMessage(body);
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Failed to poll Daytona sandbox '{sandboxId}' (HTTP {(int)resp.StatusCode}){(string.IsNullOrWhiteSpace(detail) ? "" : $": {detail}")}.");
            }
            if (body.TrimStart().StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var state = root.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
                if (!string.IsNullOrWhiteSpace(state))
                {
                    lastState = state;
                    if (string.Equals(state, "started", StringComparison.OrdinalIgnoreCase))
                        return TryExtractToolboxUrl(root);
                    if (IsTerminalDeadState(state))
                    {
                        var reason = root.TryGetProperty("errorReason", out var er) && er.ValueKind == JsonValueKind.String ? er.GetString() : null;
                        throw new SandboxException(SandboxErrorCode.ProviderError,
                            $"Daytona sandbox '{sandboxId}' failed to start (state='{state}'{(string.IsNullOrWhiteSpace(reason) ? "" : $": {reason}")}).");
                    }
                }
            }
        }
    }

    internal async Task<string> FetchToolboxProxyUrlAsync(string sandboxId, CancellationToken ct)
    {
        using var req = CreateReq(HttpMethod.Get, $"/sandbox/{Uri.EscapeDataString(sandboxId)}/toolbox-proxy-url");
        using var resp = await SendControlPlaneAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var detail = CloudSandboxHelpers.ExtractProviderErrorMessage(body);
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Failed to retrieve Daytona toolbox proxy URL for sandbox '{sandboxId}' (HTTP {(int)resp.StatusCode}){(string.IsNullOrWhiteSpace(detail) ? "" : $": {detail}")}.");
        }
        if (body.TrimStart().StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(body);
            var url = TryExtractToolboxUrl(doc.RootElement);
            if (!string.IsNullOrWhiteSpace(url))
                return url.TrimEnd('/');
        }
        throw new SandboxException(SandboxErrorCode.ProviderError,
            $"Daytona toolbox-proxy-url response for sandbox '{sandboxId}' did not include a 'url' field.");
    }

    private static string? TryExtractToolboxUrl(JsonElement root)
    {
        if (root.TryGetProperty("toolboxProxyUrl", out var tp) && tp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tp.GetString()))
            return tp.GetString()!.TrimEnd('/');
        if (root.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(u.GetString()))
            return u.GetString()!.TrimEnd('/');
        return null;
    }

    internal static string BuildToolboxExecUrl(string toolboxProxyUrl, string sandboxId)
    {
        var baseProxy = toolboxProxyUrl.TrimEnd('/');
        var escapedId = Uri.EscapeDataString(sandboxId);
        if (baseProxy.EndsWith($"/{sandboxId}", StringComparison.Ordinal) || baseProxy.EndsWith($"/{escapedId}", StringComparison.Ordinal))
            return $"{baseProxy}/process/execute";
        return $"{baseProxy}/{escapedId}/process/execute";
    }

    private async Task<(string? NetworkPolicyHash, IReadOnlyList<string> FirewallCidrs)> ComputeDesiredNetworkPolicyAsync(
        SandboxProfileEntry profile,
        CancellationToken ct)
    {
        var egress = profile.Egress.Trim().ToLowerInvariant();
        if (egress == "allow_all")
            return (null, []);
        if (egress == "deny_all")
            return (CloudSandboxHelpers.ComputeNetworkPolicyHash(BackendName, egress, [], ["0.0.0.0/0"]), []);
        if (egress == "proxy_only")
        {
            var firewallHosts = CloudSandboxHelpers.GetConfiguredCloudFirewallHosts(_ctx.Binding, profile);
            if (firewallHosts.Count > 0)
            {
                var cidrs = await CloudSandboxHelpers.ResolveProxyIpv4CidrsForHostsAsync(
                    firewallHosts, BackendName, CloudSandboxHelpers.DaytonaMaxAllowListCidrs, ProxyHostResolver, ct).ConfigureAwait(false);
                return (CloudSandboxHelpers.ComputeNetworkPolicyHash(BackendName, egress, cidrs, ["0.0.0.0/0"]), cidrs);
            }
            return (CloudSandboxHelpers.ComputeNetworkPolicyHash(BackendName, egress, [], ["0.0.0.0/0"]), []);
        }
        return (null, []);
    }

    private Dictionary<string, object?> BuildCreatePayload(
        string agentName,
        string threadKey,
        string? explicitSnapshot,
        SandboxProfileEntry profile,
        Dictionary<string, string> mergedEnv,
        IReadOnlyList<string> firewallCidrs,
        out bool boundDaytonaLeaseToken)
    {
        boundDaytonaLeaseToken = false;
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["env"] = mergedEnv,
            ["labels"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["autoorg.dev/agent"] = SandboxConventions.SafeToken(agentName),
                ["autoorg.dev/thread"] = SandboxConventions.SafeToken(threadKey),
                ["autoorg.dev/profile"] = SandboxConventions.SafeToken(profile.Name)
            }
        };

        if (!string.IsNullOrWhiteSpace(explicitSnapshot))
        {
            payload["snapshot"] = explicitSnapshot;
        }
        else if (!string.IsNullOrWhiteSpace(profile.Image))
        {
            payload["buildInfo"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["dockerfileContent"] = CloudSandboxHelpers.BuildDaytonaDockerfile(profile.Image, profile.Workdir)
            };
        }

        var target = _ctx.Binding.Options?.GetValueOrDefault("target")?.Trim();
        if (!string.IsNullOrWhiteSpace(target))
            payload["target"] = target;

        var egress = profile.Egress.Trim().ToLowerInvariant();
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

        return payload;
    }

    private SandboxException BuildCreateFailureException(HttpStatusCode statusCode, string? responseBody, string egress)
    {
        var detail = CloudSandboxHelpers.ExtractProviderErrorMessage(responseBody);
        var suffix = string.IsNullOrWhiteSpace(detail) ? "" : $": {detail}";
        if (!string.Equals(egress, "allow_all", StringComparison.OrdinalIgnoreCase)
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
            $"Failed to create Daytona sandbox (HTTP {(int)statusCode}){suffix}");
    }

    internal HttpRequestMessage CreateReq(HttpMethod method, string path, object? body = null)
        => CreateAbsoluteReq(method, $"{_baseUrl}{path}", body);

    internal HttpRequestMessage CreateAbsoluteReq(HttpMethod method, string absoluteUrl, object? body = null)
    {
        var req = new HttpRequestMessage(method, absoluteUrl);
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
        using var req = CreateReq(HttpMethod.Delete, $"/sandbox/{Uri.EscapeDataString(sandboxId)}");
        using var resp = await SendControlPlaneAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.NotFound)
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var detail = CloudSandboxHelpers.ExtractProviderErrorMessage(body);
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Failed to destroy Daytona sandbox '{sandboxId}' (HTTP {(int)resp.StatusCode}){(string.IsNullOrWhiteSpace(detail) ? "" : $": {detail}")}.");
        }
    }

    internal async Task<string> SnapshotRemoteSandboxAsync(string sandboxId, CancellationToken ct)
    {
        using var req = CreateReq(HttpMethod.Post, $"/sandbox/{Uri.EscapeDataString(sandboxId)}/snapshot");
        using var resp = await SendControlPlaneAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var detail = CloudSandboxHelpers.ExtractProviderErrorMessage(body);
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Daytona snapshot failed for sandbox '{sandboxId}' (HTTP {(int)resp.StatusCode}){(string.IsNullOrWhiteSpace(detail) ? "" : $": {detail}")}; refusing to fabricate a snapshot ID.");
        }
        string? snapId = null;
        if (body.TrimStart().StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("snapshotId", out var s)) snapId = s.GetString();
            else if (root.TryGetProperty("id", out var idEl)) snapId = idEl.GetString();
            else if (root.TryGetProperty("name", out var nEl)) snapId = nEl.GetString();
            else if (root.TryGetProperty("snapshot", out var snEl) && snEl.ValueKind == JsonValueKind.String) snapId = snEl.GetString();
        }
        if (string.IsNullOrWhiteSpace(snapId))
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Daytona snapshot response for sandbox '{sandboxId}' did not return a snapshotId.");
        return snapId;
    }

    public async Task<SandboxLeaseRef?> SnapshotAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        if (_active.TryGetValue(Key(agentName, threadKey), out var sbx))
            return await sbx.SnapshotAsync(ct).ConfigureAwait(false);
        var existing = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (existing is null) return null;
        var snapId = await SnapshotRemoteSandboxAsync(existing.SandboxId, ct).ConfigureAwait(false);
        var updated = existing with { State = "snapshotted", SnapshotId = snapId, LastActiveUtc = DateTimeOffset.UtcNow };
        await _ctx.LeaseStore.SaveAsync(updated, ct).ConfigureAwait(false);
        return updated;
    }

    public async Task<bool> DestroyAsync(string agentName, string threadKey, bool purgeWorkspace = false, CancellationToken ct = default)
    {
        var gate = GetSandboxLock(agentName, threadKey);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_active.TryRemove(Key(agentName, threadKey), out var sbx))
            {
                await sbx.DestroyAsync(purgeWorkspace, ct).ConfigureAwait(false);
                return true;
            }
            var existing = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
            if (existing is null) return false;
            await DeleteRemoteSandboxAsync(existing.SandboxId, ct).ConfigureAwait(false);
            if (purgeWorkspace)
                await _ctx.LeaseStore.DeleteAsync(agentName, threadKey, ct).ConfigureAwait(false);
            else
                await _ctx.LeaseStore.SaveAsync(existing with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow }, ct).ConfigureAwait(false);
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
                if (lease is null || !string.Equals(lease.Backend, BackendName, StringComparison.OrdinalIgnoreCase) || !IsLiveLeaseState(lease.State))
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
                            $"Snapshot before idle reap failed for Daytona sandbox '{lease.SandboxId}'; retaining sandbox: {ex.Message}");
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
                    $"Reaped idle Daytona sandbox '{finalLease.SandboxId}' (idleTtl={idleTtl.TotalMinutes:F1}m, snapshotted={snapshotted}).");
                reaped++;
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

    public async Task<IReadOnlyList<SandboxFileEntry>?> ListWorkspaceFilesAsync(string agentName, string threadKey, string relativePath = ".", CancellationToken ct = default)
        => _active.TryGetValue(Key(agentName, threadKey), out var sbx) ? await sbx.ListFilesAsync(relativePath, ct).ConfigureAwait(false) : null;

    public async Task<(byte[] Bytes, string FileName)?> ReadWorkspaceFileAsync(string agentName, string threadKey, string relativePath, long maxBytes = 256 * 1024, CancellationToken ct = default)
        => _active.TryGetValue(Key(agentName, threadKey), out var sbx) ? (await sbx.ReadFileBytesAsync(relativePath, maxBytes, ct).ConfigureAwait(false), Path.GetFileName(relativePath)) : null;

    public IReadOnlyList<SandboxAuditEvent> GetAuditEvents(string? agentName = null, string? threadKey = null, int limit = 200)
        => _audit.Where(e =>
                (string.IsNullOrWhiteSpace(agentName) || string.Equals(e.AgentName, agentName, StringComparison.Ordinal))
                && (string.IsNullOrWhiteSpace(threadKey) || string.Equals(e.ThreadKey, threadKey, StringComparison.Ordinal)))
            .TakeLast(Math.Clamp(limit, 1, MaxAuditEvents))
            .ToList();

    public bool RevokeActiveIdentity(string agentName, string threadKey)
    {
        if (!_active.TryGetValue(Key(agentName, threadKey), out var sbx)) return false;
        sbx.RevokeHooks();
        RecordAudit("identity_revoke", agentName, threadKey, "Revoked active Daytona sandbox identity hooks.");
        return true;
    }

    public ValueTask DisposeAsync()
    {
        foreach (var s in _active.Values) s.RevokeHooks();
        _active.Clear();
        if (_ownsHttp) _http.Dispose();
        return ValueTask.CompletedTask;
    }

    internal sealed class DaytonaSandbox(
        DaytonaSandboxProvider provider,
        SandboxProviderContext ctx,
        SandboxProfileEntry profile,
        HashSet<string> readOnlySet,
        SandboxLeaseRef lease,
        SandboxRuntimeHooks? hooks,
        string? toolboxProxyUrl) : IAgentSandbox
    {
        private SandboxLeaseRef _lease = lease;
        private SandboxRuntimeHooks? _hooks = hooks;
        private string? _toolboxProxyUrl = toolboxProxyUrl;
        private HashSet<string> _readOnlySet = readOnlySet;
        private long _lastExecTicks;
        private int _suppressRecoveryDepth;

        internal IDisposable SuppressRecovery()
        {
            Interlocked.Increment(ref _suppressRecoveryDepth);
            return new RecoveryScope(this);
        }

        private sealed class RecoveryScope(DaytonaSandbox owner) : IDisposable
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
        internal SandboxRuntimeHooks? CurrentHooks => Volatile.Read(ref _hooks);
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
        internal void UpdateToolboxProxyUrl(string? url) { if (!string.IsNullOrWhiteSpace(url)) _toolboxProxyUrl = url; }
        internal void RevokeHooks() { var h = Interlocked.Exchange(ref _hooks, null); try { h?.Revoke(); } catch { } }

        internal void ApplyRecoveredState(
            SandboxLeaseRef newLease,
            SandboxRuntimeHooks? newHooks,
            string? newToolboxProxyUrl,
            HashSet<string> newReadOnlySet)
        {
            _lease = newLease;
            Interlocked.Exchange(ref _hooks, newHooks);
            HooksAttachedAtUtc = DateTimeOffset.UtcNow;
            _toolboxProxyUrl = newToolboxProxyUrl;
            _readOnlySet = newReadOnlySet;
        }

        internal async Task EnsureWorkdirAsync(CancellationToken ct)
        {
            var qDir = CloudSandboxHelpers.ShellQuote(Workdir);
            var cmd = $"mkdir -p {qDir} 2>/dev/null || (command -v sudo >/dev/null 2>&1 && sudo -n mkdir -p {qDir} && sudo -n chmod 777 {qDir}); [ -d {qDir} ] && [ -w {qDir} ]";
            var res = await ExecInternalAsync(new SandboxExecRequest(cmd, TimeoutSeconds: 30), cwdOverride: "/", allowRecovery: false, ct).ConfigureAwait(false);
            if (res.ExitCode != 0)
            {
                var detail = !string.IsNullOrWhiteSpace(res.Stderr) ? res.Stderr : res.Stdout;
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Could not create or write to Daytona workdir '{Workdir}' in sandbox '{SandboxId}': {detail}. " +
                    "Configure profile 'image' (so Daytona builds with WORKDIR) or choose a writable 'workdir' (e.g. '/home/daytona/workspace').");
            }
        }

        public Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
            => ExecInternalAsync(request, cwdOverride: null, allowRecovery: Volatile.Read(ref _suppressRecoveryDepth) == 0, ct);

        internal async Task<SandboxExecResult> ExecInternalAsync(
            SandboxExecRequest request,
            string? cwdOverride,
            bool allowRecovery,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var clampedTimeout = Math.Clamp(request.TimeoutSeconds, 1, 600);
            var execDir = cwdOverride is not null
                ? cwdOverride
                : string.IsNullOrWhiteSpace(request.WorkingDirectory)
                    ? Workdir
                    : SandboxConventions.ResolveJailedPosixPath(Workdir, request.WorkingDirectory).AbsolutePath;
            var mergedEnv = CloudSandboxHelpers.BuildMergedRemoteEnv(profile, ctx.Binding, Volatile.Read(ref _hooks), request.ExtraEnv);

            var currentSandboxId = SandboxId;
            var proxyUrl = _toolboxProxyUrl;
            if (string.IsNullOrWhiteSpace(proxyUrl))
            {
                proxyUrl = await provider.FetchToolboxProxyUrlAsync(currentSandboxId, ct).ConfigureAwait(false);
                _toolboxProxyUrl = proxyUrl;
            }

            // Always run under /bin/sh -c so POSIX globs and scripts work regardless of Daytona's zsh login shell.
            var shWrappedCommand = $"/bin/sh -c {CloudSandboxHelpers.ShellQuote(request.Command)}";
            var execUrl = BuildToolboxExecUrl(proxyUrl, currentSandboxId);
            var execBody = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["command"] = shWrappedCommand,
                ["cwd"] = execDir,
                ["envs"] = mergedEnv,
                ["timeout"] = clampedTimeout
            };

            using var req = provider.CreateAbsoluteReq(HttpMethod.Post, execUrl, execBody);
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
                if (IsStaleStatus(resp.StatusCode) && allowRecovery)
                {
                    await provider.RecoverStaleSandboxAsync(this, profile, currentSandboxId, ct).ConfigureAwait(false);
                    return await ExecInternalAsync(request, cwdOverride, allowRecovery: false, ct).ConfigureAwait(false);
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
                    if (allowRecovery && IsStoppedSandboxExecError(resp.StatusCode, detail))
                    {
                        await provider.RecoverStoppedSandboxAsync(this, profile, currentSandboxId, ct).ConfigureAwait(false);
                        return await ExecInternalAsync(request, cwdOverride, allowRecovery: false, ct).ConfigureAwait(false);
                    }
                    if (IsTimeoutMessage(detail))
                    {
                        return new SandboxExecResult(-1, "", detail, sw.ElapsedMilliseconds, TimedOut: true);
                    }
                    throw new SandboxException(SandboxErrorCode.ProviderError,
                        $"Daytona exec failed for sandbox '{currentSandboxId}' (HTTP {(int)resp.StatusCode}){(string.IsNullOrWhiteSpace(detail) ? "" : $": {detail}")}.");
                }

                if (!rawBody.TrimStart().StartsWith('{'))
                    return new SandboxExecResult(0, rawBody, "", sw.ElapsedMilliseconds, TimedOut: false);

                using var doc = JsonDocument.Parse(rawBody);
                var r = doc.RootElement;
                int exitCode = r.TryGetProperty("exitCode", out var ec) && ec.ValueKind == JsonValueKind.Number ? ec.GetInt32() : 0;
                string stdout = r.TryGetProperty("stdout", out var so) && so.ValueKind == JsonValueKind.String
                    ? so.GetString() ?? ""
                    : (r.TryGetProperty("result", out var resEl) && resEl.ValueKind == JsonValueKind.String ? resEl.GetString() ?? "" : "");
                string stderr = r.TryGetProperty("stderr", out var se) && se.ValueKind == JsonValueKind.String
                    ? se.GetString() ?? ""
                    : "";
                bool timedOut = (r.TryGetProperty("timedOut", out var to1) && to1.ValueKind == JsonValueKind.True)
                                || (r.TryGetProperty("timed_out", out var to2) && to2.ValueKind == JsonValueKind.True);
                if (!timedOut && exitCode == 124 && (IsTimeoutMessage(stderr) || IsTimeoutMessage(stdout)))
                    timedOut = true;
                if (timedOut && exitCode == 0)
                    exitCode = -1;

                return new SandboxExecResult(exitCode, stdout, stderr, sw.ElapsedMilliseconds, TimedOut: timedOut);
            }
        }

        private static bool IsTimeoutMessage(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            return text.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                   || text.Contains("deadline exceeded", StringComparison.OrdinalIgnoreCase)
                   || text.Contains("execution timeout", StringComparison.OrdinalIgnoreCase)
                   || text.Contains("command timeout", StringComparison.OrdinalIgnoreCase);
        }

        private static string ErrorDetail(SandboxExecResult r)
            => !string.IsNullOrWhiteSpace(r.Stderr) ? r.Stderr : r.Stdout;

        public async Task<IReadOnlyList<SandboxFileEntry>> ListFilesAsync(string relativePath = ".", CancellationToken ct = default)
        {
            var (target, _) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            var r = await ExecAsync(new SandboxExecRequest(CloudSandboxHelpers.BuildJailedListCmd(Workdir, target)), ct).ConfigureAwait(false);
            if (r.ExitCode == 44) throw new SandboxException(SandboxErrorCode.NotFound, $"Directory '{relativePath}' not found.");
            if (r.ExitCode == 45) throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Directory '{relativePath}' escapes workspace.");
            if (r.ExitCode != 0) throw new SandboxException(SandboxErrorCode.ProviderError, ErrorDetail(r));
            return CloudSandboxHelpers.ParseListOutput(r.Stdout, _readOnlySet);
        }

        public async Task<byte[]> ReadFileBytesAsync(string relativePath, long maxBytes = 10 * 1024 * 1024, CancellationToken ct = default)
        {
            var (target, _) = SandboxConventions.ResolveJailedPosixPath(Workdir, relativePath);
            var r = await ExecAsync(new SandboxExecRequest(CloudSandboxHelpers.BuildJailedReadCmd(Workdir, target, maxBytes)), ct).ConfigureAwait(false);
            if (r.ExitCode == 44) throw new SandboxException(SandboxErrorCode.NotFound, $"File '{relativePath}' not found.");
            if (r.ExitCode == 45) throw new SandboxException(SandboxErrorCode.PathJailViolation, $"File '{relativePath}' escapes workspace.");
            if (r.ExitCode == 47) throw new SandboxException(SandboxErrorCode.ProviderError, $"File '{relativePath}' exceeds max {maxBytes} bytes.");
            if (r.ExitCode != 0) throw new SandboxException(SandboxErrorCode.ProviderError, ErrorDetail(r));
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
            if (r.ExitCode != 0) throw new SandboxException(SandboxErrorCode.ProviderError, ErrorDetail(r));
        }

        public Task WriteFileTextAsync(string relativePath, string content, CancellationToken ct = default)
            => WriteFileBytesAsync(relativePath, Encoding.UTF8.GetBytes(content), ct);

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
        {
            var r = await ExecAsync(new SandboxExecRequest($"tar -czf - -C {CloudSandboxHelpers.ShellQuote(Workdir)} . | base64 | tr -d '\\n'"), ct).ConfigureAwait(false);
            if (r.ExitCode != 0) throw new SandboxException(SandboxErrorCode.ProviderError, $"Export failed: {ErrorDetail(r)}");
            return Convert.FromBase64String(r.Stdout.Trim());
        }

        public async Task ImportWorkspaceTarGzAsync(ReadOnlyMemory<byte> tarGzBytes, CancellationToken ct = default)
        {
            var r = await ExecAsync(new SandboxExecRequest($"printf '%s' {CloudSandboxHelpers.ShellQuote(Convert.ToBase64String(tarGzBytes.Span))} | base64 -d | tar -xzf - -C {CloudSandboxHelpers.ShellQuote(Workdir)}"), ct).ConfigureAwait(false);
            if (r.ExitCode != 0) throw new SandboxException(SandboxErrorCode.ProviderError, $"Import failed: {ErrorDetail(r)}");
        }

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
            if (purgeWorkspace)
                await ctx.LeaseStore.DeleteAsync(AgentName, ThreadKey, ct).ConfigureAwait(false);
            else
            {
                _lease = _lease with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow };
                await ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
            }
        }

        public ValueTask DisposeAsync() { RevokeHooks(); return ValueTask.CompletedTask; }
    }
}
