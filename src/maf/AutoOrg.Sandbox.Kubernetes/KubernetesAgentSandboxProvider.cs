using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AutoOrg.Core;
using AutoOrg.Runtime;
using k8s;
using k8s.Authentication;
using k8s.Autorest;
using k8s.Models;

namespace AutoOrg.Sandbox.Kubernetes;

/// <summary>
/// Registers the official <c>KubernetesClient</c>-backed <c>k8s_agent_sandbox</c> provider
/// with <see cref="AgentSandboxFactory"/>.
/// </summary>
public static class KubernetesSandboxProviders
{
    public static void Register()
    {
        AgentSandboxFactory.Register("k8s_agent_sandbox", ctx => new KubernetesAgentSandboxProvider(ctx));
    }
}

/// <summary>
/// Kubernetes SIG Apps <c>agent-sandbox</c> provider (<c>backend = "k8s_agent_sandbox"</c>)
/// powered by the official <c>KubernetesClient</c> SDK (in-cluster ServiceAccount, kubeconfig
/// with full exec-plugin/mTLS support, explicit <c>kube_api_server</c>, or HTTP router
/// <c>api_endpoint</c> — no <c>kubectl</c> CLI required).
/// </summary>
public sealed class KubernetesAgentSandboxProvider : IAgentSandboxProvider
{
    private readonly SandboxProviderContext _ctx;
    private readonly string? _configuredNamespace;
    private readonly string _templateName;
    private readonly string _apiVersion;
    private readonly string? _containerName;
    private readonly int _waitTimeoutSec;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };
    private readonly object _k8sLock = new();
    private k8s.Kubernetes? _k8sClient;
    private string? _configDefaultNamespace;
    private readonly ConcurrentDictionary<string, K8sSandbox> _active = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sandboxLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<SandboxAuditEvent> _audit = new();

    public string BackendName => "k8s_agent_sandbox";
    public string BackendDescription => $"k8s_agent_sandbox (ns={ResolveNamespace()}, template={_templateName})";

    public KubernetesAgentSandboxProvider(SandboxProviderContext ctx)
    {
        _ctx = ctx;
        var opts = ctx.Binding.Options;
        var explicitNs = opts?.GetValueOrDefault("namespace")?.Trim();
        var envNs = Environment.GetEnvironmentVariable("AORG_K8S_NAMESPACE")?.Trim();
        _configuredNamespace = !string.IsNullOrEmpty(explicitNs)
            ? explicitNs
            : (!string.IsNullOrEmpty(envNs) ? envNs : null);
        var rawTemplate = opts?.GetValueOrDefault("template")?.Trim();
        _templateName = string.IsNullOrEmpty(rawTemplate) ? "aorg-agent-sandbox" : rawTemplate;
        _apiVersion = opts?.GetValueOrDefault("api_version") ?? "extensions.agents.x-k8s.io/v1beta1";
        var container = opts?.GetValueOrDefault("container")?.Trim();
        _containerName = string.IsNullOrEmpty(container) ? null : container;
        _waitTimeoutSec = opts?.TryGetValue("wait_timeout_sec", out var rawWait) == true
                          && int.TryParse(rawWait, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedWait)
                          && parsedWait > 0
            ? Math.Clamp(parsedWait, 1, 600)
            : 60;
    }

    internal static KubernetesClientConfiguration BuildClientConfiguration(IReadOnlyDictionary<string, string>? options)
    {
        // 1. Explicit [sandboxes].kube_api_server
        var explicitServer = options?.GetValueOrDefault("kube_api_server")?.Trim();
        if (!string.IsNullOrEmpty(explicitServer) && options is not null)
        {
            var cfg = new KubernetesClientConfiguration
            {
                Host = explicitServer,
                SkipTlsVerify = string.Equals(options.GetValueOrDefault("kube_insecure_skip_tls_verify")?.Trim(), "true", StringComparison.OrdinalIgnoreCase),
                Namespace = options.GetValueOrDefault("namespace")?.Trim()
            };
            var tokenFile = options.GetValueOrDefault("kube_token_file")?.Trim();
            var tokenValue = options.GetValueOrDefault("kube_token")?.Trim();
            if (!string.IsNullOrEmpty(tokenFile))
                cfg.TokenProvider = new TokenFileAuth(tokenFile);
            else if (!string.IsNullOrEmpty(tokenValue))
                cfg.AccessToken = tokenValue;

            var caPath = options.GetValueOrDefault("kube_ca_cert_file")?.Trim();
            if (!string.IsNullOrEmpty(caPath))
            {
                var roots = new X509Certificate2Collection();
                roots.ImportFromPemFile(caPath);
                cfg.SslCaCerts = roots;
            }
            var certPath = options.GetValueOrDefault("kube_client_cert_file")?.Trim();
            var keyPath = options.GetValueOrDefault("kube_client_key_file")?.Trim();
            if (!string.IsNullOrEmpty(certPath) && !string.IsNullOrEmpty(keyPath))
            {
                cfg.ClientCertificateData = Convert.ToBase64String(File.ReadAllBytes(certPath));
                cfg.ClientCertificateKeyData = Convert.ToBase64String(File.ReadAllBytes(keyPath));
            }
            return cfg;
        }

        // 2. Explicit [sandboxes].kubeconfig
        var kubeconfigPath = options?.GetValueOrDefault("kubeconfig")?.Trim();
        var contextName = options?.GetValueOrDefault("kube_context")?.Trim();
        if (!string.IsNullOrEmpty(kubeconfigPath))
        {
            return KubernetesClientConfiguration.BuildConfigFromConfigFile(
                kubeconfigPath: kubeconfigPath,
                currentContext: string.IsNullOrEmpty(contextName) ? null : contextName);
        }

        // 3. In-cluster ServiceAccount or KUBECONFIG / ~/.kube/config via official KubernetesClient SDK
        if (KubernetesClientConfiguration.IsInCluster())
            return KubernetesClientConfiguration.InClusterConfig();

        if (!string.IsNullOrEmpty(contextName))
            return KubernetesClientConfiguration.BuildConfigFromConfigFile(currentContext: contextName);

        return KubernetesClientConfiguration.BuildDefaultConfig();
    }

    private k8s.Kubernetes GetOrCreateK8sClient()
    {
        if (_k8sClient is not null) return _k8sClient;
        lock (_k8sLock)
        {
            if (_k8sClient is not null) return _k8sClient;
            try
            {
                var cfg = BuildClientConfiguration(_ctx.Binding.Options);
                _configDefaultNamespace = string.IsNullOrWhiteSpace(cfg.Namespace) ? null : cfg.Namespace;
                _k8sClient = new k8s.Kubernetes(cfg);
                return _k8sClient;
            }
            catch (Exception ex) when (ex is not SandboxException)
            {
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Failed to initialize Kubernetes API client: {ex.Message}", ex);
            }
        }
    }

    private string ResolveNamespace()
    {
        if (!string.IsNullOrEmpty(_configuredNamespace)) return _configuredNamespace;
        if (!string.IsNullOrEmpty(_configDefaultNamespace)) return _configDefaultNamespace;
        const string saNsPath = "/var/run/secrets/kubernetes.io/serviceaccount/namespace";
        if (File.Exists(saNsPath))
        {
            try
            {
                var ns = File.ReadAllText(saNsPath).Trim();
                if (!string.IsNullOrEmpty(ns)) return ns;
            }
            catch { }
        }
        return "default";
    }

    internal void RecordAudit(string kind, string agent, string thread, string summary, IReadOnlyDictionary<string, string>? attrs = null)
    {
        var ev = new SandboxAuditEvent(DateTimeOffset.UtcNow, kind, agent, thread, summary, attrs);
        _audit.Enqueue(ev);
        while (_audit.Count > 1000 && _audit.TryDequeue(out _)) { }
        _ctx.OnAuditEvent?.Invoke(ev);
    }

    private Task<IAsyncDisposable> LockSandboxAsync(string agentName, string threadKey, CancellationToken ct)
        => _ctx.LeaseStore is ThreadBackedSandboxLeaseStore threads
            ? threads.LockSandboxAsync(_ctx.ResolveTurnLockAgent?.Invoke(agentName) ?? agentName, threadKey, ct)
            : Task.FromResult<IAsyncDisposable>(NoopAsyncDisposable.Instance);

    public async Task<SandboxAcquireResult> AcquireAsync(string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct = default)
    {
        // Only skip LockSandboxAsync when the current async flow actually holds this workspace's distributed lock.
        await using var ownership = _ctx.IsOwnershipLockHeld?.Invoke(agentName, threadKey) == true
            ? NoopAsyncDisposable.Instance
            : await LockSandboxAsync(agentName, threadKey, ct).ConfigureAwait(false);
        var gate = _sandboxLocks.GetOrAdd($"{agentName}::{threadKey}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await AcquireLockedAsync(agentName, threadKey, profile, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<SandboxAcquireResult> AcquireLockedAsync(string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct)
    {
        CloudSandboxHelpers.ValidateCloudEgressPolicy(BackendName, _ctx.Binding, profile);
        var existing = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var sandboxId = existing?.SandboxId ?? SandboxConventions.ComputeSandboxId(BackendName, agentName, threadKey, _ctx.OrgScope);
        var claimName = sandboxId.ToLowerInvariant();
        var profileTemplate = profile.Options?.GetValueOrDefault("k8s_template")?.Trim();
        var template = string.IsNullOrEmpty(profileTemplate) ? _templateName : profileTemplate;
        var profileWarmPool = profile.Options?.GetValueOrDefault("k8s_warm_pool")?.Trim();
        var configuredWarmPool = _ctx.Binding.Options?.GetValueOrDefault("warm_pool")?.Trim();
        var warmPool = !string.IsNullOrEmpty(profileWarmPool)
            ? profileWarmPool
            : (!string.IsNullOrEmpty(configuredWarmPool) ? configuredWarmPool : template);
        var endpointBase = _ctx.Binding.Options?.GetValueOrDefault("api_endpoint");
        bool created = existing is null;
        bool claimCreated = created;
        bool claimCreatedByCall = false;
        bool leaseSaved = false;
        int migrations = existing?.MigrationCount ?? 0;
        string resolvedSandboxName = existing?.Metadata?.GetValueOrDefault("sandboxName") ?? claimName;
        string resolvedPodName = existing?.Metadata?.GetValueOrDefault("podName") ?? resolvedSandboxName;
        string resolvedNamespace = ResolveNamespace();
        var profileHash = SandboxConventions.ComputeProfileHash(profile, _ctx.BaseDirectory);
        var activeKey = $"{agentName}::{threadKey}";
        SandboxRuntimeHooks? hooks = null;
        bool hooksMinted = false;

        try
        {
            if (!string.IsNullOrWhiteSpace(endpointBase))
            {
                var createBody = JsonSerializer.Serialize(new
                {
                    claimName,
                    @namespace = resolvedNamespace,
                    template,
                    warmPool,
                    agentName,
                    threadKey,
                    image = profile.Image,
                    workdir = profile.Workdir,
                    egress = profile.Egress,
                    allowedHosts = profile.AllowedHosts ?? []
                });
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{endpointBase.TrimEnd('/')}/sandboxes/claims")
                {
                    Content = new StringContent(createBody, Encoding.UTF8, "application/json")
                };
                ApplyBearerAuth(req, _ctx.Binding.Options?.GetValueOrDefault("api_token") ?? Environment.GetEnvironmentVariable("AORG_SANDBOX_TOKEN"));
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                if (existing is not null && existing.State is "archived" or "terminated")
                    claimCreated = true;
                bool? routerExplicitCreated = null;
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (body.TrimStart().StartsWith('{'))
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("sandboxName", out var sn) && sn.GetString() is { Length: > 0 } s) resolvedSandboxName = s;
                    if (doc.RootElement.TryGetProperty("podName", out var pn) && pn.GetString() is { Length: > 0 } p) resolvedPodName = p;
                    if (doc.RootElement.TryGetProperty("created", out var cr) && cr.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        routerExplicitCreated = cr.GetBoolean();
                    else if (doc.RootElement.TryGetProperty("adopted", out var ad) && ad.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        routerExplicitCreated = !ad.GetBoolean();
                }
                claimCreatedByCall = routerExplicitCreated ?? (resp.StatusCode == HttpStatusCode.Created);
                if (claimCreatedByCall)
                    claimCreated = true;
            }
            else
            {
                var client = GetOrCreateK8sClient();
                resolvedNamespace = ResolveNamespace();
                var (group, version) = ParseGroupVersion(_apiVersion);
                object claimSpec = _apiVersion.EndsWith("/v1alpha1", StringComparison.OrdinalIgnoreCase)
                    ? new { sandboxTemplateRef = new { name = template } }
                    : new { warmPoolRef = new { name = warmPool } };
                var manifest = new
                {
                    apiVersion = _apiVersion,
                    kind = "SandboxClaim",
                    metadata = new
                    {
                        name = claimName,
                        @namespace = resolvedNamespace,
                        labels = new Dictionary<string, string>
                        {
                            ["autoorg.dev/agent"] = SandboxConventions.SafeToken(agentName),
                            ["autoorg.dev/profile"] = SandboxConventions.SafeToken(profile.Name)
                        }
                    },
                    spec = claimSpec
                };

                claimCreated = await ApplySandboxClaimAsync(client, group, version, resolvedNamespace, claimName, manifest, ct).ConfigureAwait(false);
                if (claimCreated)
                {
                    created = true;
                    claimCreatedByCall = true;
                }
                var readyClaim = await WaitForSandboxClaimReadyAsync(client, group, version, resolvedNamespace, claimName, _waitTimeoutSec, ct).ConfigureAwait(false);
                (resolvedSandboxName, resolvedPodName) = await ResolveClaimToPodAsync(client, resolvedNamespace, claimName, readyClaim, ct).ConfigureAwait(false);
            }

            if (existing is not null && !string.Equals(existing.HostNode, _ctx.HostNodeId, StringComparison.Ordinal))
                migrations++;

            var readOnlySet = CloudSandboxHelpers.LoadReadOnlyPaths(existing);
            if (!created && !claimCreated
                && _active.TryGetValue(activeKey, out var existingActive)
                && existingActive.ActiveHooks is { } reusableHooks
                && string.Equals(existingActive.CurrentLease.ProfileHash, profileHash, StringComparison.Ordinal)
                && string.Equals(existingActive.SandboxId, sandboxId, StringComparison.Ordinal))
            {
                hooks = reusableHooks;
            }
            else
            {
                hooks = _ctx.AttachRuntimeHooks?.Invoke(profile, agentName, threadKey);
                hooksMinted = hooks is not null;
            }

            var meta = new Dictionary<string, string>
            {
                ["claimName"] = claimName,
                ["sandboxName"] = resolvedSandboxName,
                ["podName"] = resolvedPodName,
                ["namespace"] = resolvedNamespace,
                ["template"] = template,
                ["workdir"] = profile.Workdir,
                ["hostname"] = $"{resolvedSandboxName}.{resolvedNamespace}.svc.cluster.local"
            };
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
                MigrationCount: migrations,
                CreatedAtUtc: existing?.CreatedAtUtc ?? now,
                LastActiveUtc: now,
                Metadata: meta);

            var sbx = new K8sSandbox(this, _ctx, profile, resolvedNamespace, claimName, resolvedPodName, endpointBase, readOnlySet, lease, hooks);
            bool ranInternalSetup = false;
            if (!string.IsNullOrWhiteSpace(hooks?.ProxyCaCertificatePem))
            {
                var caRes = await sbx.ExecAsync(new SandboxExecRequest(CloudSandboxHelpers.BuildProvisionProxyCaCmd(hooks.ProxyCaCertificatePem)), ct).ConfigureAwait(false);
                if (caRes.ExitCode != 0)
                    throw new SandboxException(SandboxErrorCode.ProviderError,
                        $"Failed to provision proxy CA bundle in K8s sandbox pod '{resolvedPodName}': {caRes.Stderr}");
                ranInternalSetup = true;
            }
            bool hydrated = false;
            if (claimCreated && existing is not null && !string.IsNullOrWhiteSpace(existing.WorkspaceArchiveFileId) && _ctx.FileStore is not null)
            {
                var scope = existing.WorkspaceArchiveScope ?? SandboxConventions.ArchiveScope(agentName, _ctx.OrgScope);
                var archive = await _ctx.FileStore.ReadBytesAsync(scope, existing.WorkspaceArchiveFileId, ct: ct).ConfigureAwait(false);
                if (archive is not null)
                {
                    await sbx.ImportWorkspaceTarGzAsync(archive.Value.Bytes, ct).ConfigureAwait(false);
                    hydrated = true;
                }
            }

            if ((created || claimCreated) && profile.SeedFiles is { Count: > 0 })
            {
                if (hydrated)
                {
                    var roSeeds = profile.SeedFiles.Where(sf => sf.ReadOnly).ToList();
                    if (roSeeds.Count > 0)
                    {
                        readOnlySet.Clear();
                        await CloudSandboxHelpers.ApplySeedFilesAsync(sbx, _ctx, profile with { SeedFiles = roSeeds }, readOnlySet, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    readOnlySet.Clear();
                    await CloudSandboxHelpers.ApplySeedFilesAsync(sbx, _ctx, profile, readOnlySet, ct).ConfigureAwait(false);
                }
            }
            if (ranInternalSetup || hydrated || created || claimCreated)
                sbx.ResetLastExecUtc();

            if (readOnlySet.Count > 0)
            {
                meta["readonlyPaths"] = JsonSerializer.Serialize(readOnlySet.OrderBy(x => x, StringComparer.Ordinal));
                lease = lease with { Metadata = meta };
                sbx.UpdateLease(lease);
            }

            await _ctx.LeaseStore.SaveAsync(lease, ct).ConfigureAwait(false);
            leaseSaved = true;
            _active.AddOrUpdate(activeKey, sbx, (_, prev) =>
            {
                if (!ReferenceEquals(prev.ActiveHooks, hooks))
                    prev.RevokeHooks();
                return sbx;
            });
            RecordAudit("lifecycle", agentName, threadKey, $"Acquired K8s Agent Sandbox claim '{claimName}' -> pod '{resolvedPodName}' in ns '{resolvedNamespace}' (hydrated={hydrated}).");
            return new SandboxAcquireResult(sbx, lease, created, hydrated);
        }
        catch
        {
            if (hooksMinted)
            {
                try { hooks?.Revoke(); } catch { }
            }
            if (claimCreatedByCall && !leaseSaved)
                await CleanupFailedClaimAsync(endpointBase, resolvedNamespace, claimName, agentName, threadKey).ConfigureAwait(false);
            throw;
        }
    }

    private async Task CleanupFailedClaimAsync(string? endpointBase, string ns, string claimName, string agentName, string threadKey)
    {
        using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            if (!string.IsNullOrWhiteSpace(endpointBase))
            {
                using var req = new HttpRequestMessage(HttpMethod.Delete, $"{endpointBase.TrimEnd('/')}/sandboxes/claims/{Uri.EscapeDataString(claimName)}?purge=false");
                ApplyBearerAuth(req, _ctx.Binding.Options?.GetValueOrDefault("api_token") ?? Environment.GetEnvironmentVariable("AORG_SANDBOX_TOKEN"));
                using var resp = await _http.SendAsync(req, cleanupCts.Token).ConfigureAwait(false);
                if (resp.StatusCode != HttpStatusCode.NotFound)
                    resp.EnsureSuccessStatusCode();
            }
            else
            {
                await DeleteSandboxClaimAsync(ns, claimName, cleanupCts.Token).ConfigureAwait(false);
            }
            RecordAudit("lifecycle", agentName, threadKey,
                $"Cleaned up newly created K8s SandboxClaim '{claimName}' in ns '{ns}' after failed/cancelled acquisition.");
        }
        catch (Exception cleanupEx)
        {
            RecordAudit("lifecycle", agentName, threadKey,
                $"Failed to clean up newly created K8s SandboxClaim '{claimName}' in ns '{ns}' after failed/cancelled acquisition: {cleanupEx.Message}");
        }
    }

    private static async Task<bool> ApplySandboxClaimAsync(
        k8s.Kubernetes client,
        string group,
        string version,
        string ns,
        string claimName,
        object manifest,
        CancellationToken ct)
    {
        bool exists = false;
        try
        {
            await client.CustomObjects.GetNamespacedCustomObjectAsync(group, version, ns, "sandboxclaims", claimName, cancellationToken: ct).ConfigureAwait(false);
            exists = true;
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            exists = false;
        }
        catch (Exception ex) when (ex is not SandboxException)
        {
            throw new SandboxException(SandboxErrorCode.ProviderError, $"Kubernetes API get SandboxClaim '{claimName}' failed: {ex.Message}", ex);
        }

        if (!exists)
        {
            try
            {
                await client.CustomObjects.CreateNamespacedCustomObjectAsync(manifest, group, version, ns, "sandboxclaims", cancellationToken: ct).ConfigureAwait(false);
                return true;
            }
            catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
            {
                // Concurrent creation race: fall through to idempotent merge-patch.
            }
            catch (Exception ex) when (ex is not SandboxException)
            {
                throw new SandboxException(SandboxErrorCode.ProviderError, $"Kubernetes API create SandboxClaim '{claimName}' failed: {ex.Message}", ex);
            }
        }

        try
        {
            var patch = new V1Patch(manifest, V1Patch.PatchType.MergePatch);
            await client.CustomObjects.PatchNamespacedCustomObjectAsync(patch, group, version, ns, "sandboxclaims", claimName, cancellationToken: ct).ConfigureAwait(false);
            return false;
        }
        catch (Exception ex) when (ex is not SandboxException)
        {
            throw new SandboxException(SandboxErrorCode.ProviderError, $"Kubernetes API patch SandboxClaim '{claimName}' failed: {ex.Message}", ex);
        }
    }

    private static async Task<JsonElement> WaitForSandboxClaimReadyAsync(
        k8s.Kubernetes client,
        string group,
        string version,
        string ns,
        string claimName,
        int timeoutSec,
        CancellationToken ct)
    {
        var clamped = Math.Clamp(timeoutSec, 1, 600);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(clamped);
        using var readyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readyCts.CancelAfter(TimeSpan.FromSeconds(clamped));
        var token = readyCts.Token;
        string? lastDetail = null;
        int attempt = 0;

        SandboxException BuildTimeoutException()
        {
            // The linked token also fires if the caller cancels as a poll completes.
            ct.ThrowIfCancellationRequested();
            var detail = string.IsNullOrWhiteSpace(lastDetail) ? "Ready condition not reached" : lastDetail;
            return new SandboxException(SandboxErrorCode.ProviderError,
                $"Timed out waiting for SandboxClaim '{claimName}' in namespace '{ns}' to become Ready after {clamped}s ({detail}).");
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (token.IsCancellationRequested)
                throw BuildTimeoutException();

            try
            {
                var raw = await client.CustomObjects.GetNamespacedCustomObjectAsync(
                    group, version, ns, "sandboxclaims", claimName, cancellationToken: token).ConfigureAwait(false);
                var elem = ToJsonElement(raw);
                if (IsClaimReady(elem, out lastDetail))
                    return elem;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw BuildTimeoutException();
            }
            catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound) { }
            catch (Exception ex) when (ex is not SandboxException and not OperationCanceledException)
            {
                throw new SandboxException(SandboxErrorCode.ProviderError, $"Kubernetes API poll SandboxClaim '{claimName}' failed: {ex.Message}", ex);
            }

            if (DateTimeOffset.UtcNow >= deadline || token.IsCancellationRequested)
                throw BuildTimeoutException();

            var delayMs = attempt < 5 ? 200 : attempt < 15 ? 500 : 1000;
            attempt++;
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(delayMs, remaining.TotalMilliseconds)), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw BuildTimeoutException();
                }
            }
        }
    }

    private static async Task<(string SandboxName, string PodName)> ResolveClaimToPodAsync(
        k8s.Kubernetes client,
        string ns,
        string claimName,
        JsonElement readyClaim,
        CancellationToken ct)
    {
        var sandboxName = ExtractSandboxName(readyClaim);
        if (string.IsNullOrWhiteSpace(sandboxName))
            sandboxName = claimName;

        try
        {
            var pods = await client.CoreV1.ListNamespacedPodAsync(
                ns, labelSelector: $"agents.x-k8s.io/sandbox-name={sandboxName}", cancellationToken: ct).ConfigureAwait(false);
            if (pods.Items is { Count: > 0 })
            {
                var running = pods.Items.FirstOrDefault(p =>
                    p.Metadata?.DeletionTimestamp is null
                    && string.Equals(p.Status?.Phase, "Running", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(p.Metadata?.Name));
                var chosen = running?.Metadata?.Name ?? pods.Items.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Metadata?.Name))?.Metadata?.Name;
                if (!string.IsNullOrWhiteSpace(chosen))
                    return (sandboxName, chosen);
            }
        }
        catch (HttpOperationException) { }

        try
        {
            var direct = await client.CoreV1.ReadNamespacedPodAsync(sandboxName, ns, cancellationToken: ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(direct.Metadata?.Name))
                return (sandboxName, direct.Metadata.Name);
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound) { }

        throw new SandboxException(SandboxErrorCode.ProviderError,
            $"Could not resolve backing Pod for SandboxClaim '{claimName}' (sandbox='{sandboxName}') in namespace '{ns}'.");
    }

    private async Task DeleteSandboxClaimAsync(string ns, string claimName, CancellationToken ct)
    {
        var client = GetOrCreateK8sClient();
        var (group, version) = ParseGroupVersion(_apiVersion);
        try
        {
            await client.CustomObjects.DeleteNamespacedCustomObjectAsync(group, version, ns, "sandboxclaims", claimName, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound) { }
        catch (Exception ex) when (ex is not SandboxException)
        {
            throw new SandboxException(SandboxErrorCode.ProviderError, $"Kubernetes API delete SandboxClaim '{claimName}' failed: {ex.Message}", ex);
        }
    }

    internal async Task<SandboxExecResult> ExecInPodAsync(
        string ns,
        string podName,
        IReadOnlyList<string> command,
        int timeoutSec,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var clamped = Math.Clamp(timeoutSec, 1, 600);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(clamped));
        var token = timeoutCts.Token;

        var client = GetOrCreateK8sClient();
        try
        {
            using var webSocket = await client.WebSocketNamespacedPodExecAsync(
                name: podName,
                @namespace: ns,
                command: command,
                container: _containerName,
                stderr: true,
                stdin: false,
                stdout: true,
                tty: false,
                cancellationToken: token).ConfigureAwait(false);
            using var abortReg = token.Register(() => { try { webSocket.Abort(); } catch { } });

            using var demux = new StreamDemuxer(webSocket);
            using var stdoutMs = new MemoryStream();
            using var stderrMs = new MemoryStream();
            using var errChanMs = new MemoryStream();

            // Register all channel streams BEFORE starting StreamDemuxer so fast exec responses never drop frames.
            await using var outStream = demux.GetStream(ChannelIndex.StdOut, null);
            await using var errStream = demux.GetStream(ChannelIndex.StdErr, null);
            await using var statusStream = demux.GetStream(ChannelIndex.Error, null);
            demux.Start();

            await Task.WhenAll(
                outStream.CopyToAsync(stdoutMs, token),
                errStream.CopyToAsync(stderrMs, token),
                statusStream.CopyToAsync(errChanMs, token)).ConfigureAwait(false);

            if (ct.IsCancellationRequested)
                ct.ThrowIfCancellationRequested();
            if (timeoutCts.IsCancellationRequested)
            {
                sw.Stop();
                return new SandboxExecResult(-1, Encoding.UTF8.GetString(stdoutMs.ToArray()), $"Kubernetes pod exec timed out after {clamped}s.", sw.ElapsedMilliseconds, TimedOut: true);
            }

            var statusJson = Encoding.UTF8.GetString(errChanMs.ToArray());
            int exitCode = ParseExecStatusChannel(statusJson, out var statusError);
            var stderrText = Encoding.UTF8.GetString(stderrMs.ToArray());
            if (string.IsNullOrEmpty(stderrText) && !string.IsNullOrWhiteSpace(statusError))
                stderrText = statusError;

            sw.Stop();
            return new SandboxExecResult(exitCode, Encoding.UTF8.GetString(stdoutMs.ToArray()), stderrText, sw.ElapsedMilliseconds, TimedOut: false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return new SandboxExecResult(-1, "", $"Kubernetes pod exec timed out after {clamped}s.", sw.ElapsedMilliseconds, TimedOut: true);
        }
        catch (Exception) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            sw.Stop();
            return new SandboxExecResult(-1, "", $"Kubernetes pod exec timed out after {clamped}s.", sw.ElapsedMilliseconds, TimedOut: true);
        }
        catch (Exception ex) when (ex is not SandboxException)
        {
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Kubernetes pod exec failed for pod '{podName}' in namespace '{ns}': {ex.Message}", ex);
        }
    }

    internal static string BuildTimedShellCommand(string fullCmd, int timeoutSec, string timeoutSentinel)
    {
        var clamped = Math.Clamp(timeoutSec, 1, 600);
        var quotedCmd = CloudSandboxHelpers.ShellQuote(fullCmd);
        var quotedSentinel = CloudSandboxHelpers.ShellQuote(timeoutSentinel);
        return
            $"if command -v setsid >/dev/null 2>&1; then setsid sh -c {quotedCmd} & else sh -c {quotedCmd} & fi; " +
            "_pid=$!; " +
            "(" +
                "_sp=''; " +
                "trap 'test -n \"$_sp\" && kill $_sp 2>/dev/null; exit 0' TERM INT; " +
                $"sleep {clamped} & _sp=$!; " +
                "wait $_sp 2>/dev/null; " +
                "trap '' TERM INT; " +
                "kill -TERM -$_pid $_pid 2>/dev/null; " +
                "if kill -0 -$_pid 2>/dev/null || kill -0 $_pid 2>/dev/null; then " +
                    "sleep 1; " +
                    "kill -KILL -$_pid $_pid 2>/dev/null; " +
                "fi; " +
                "exit 124" +
            ") >/dev/null 2>&1 & " +
            "_wd=$!; " +
            "wait $_pid; _rc=$?; " +
            "kill -TERM $_wd 2>/dev/null; " +
            "wait $_wd 2>/dev/null; " +
            $"if [ $? -eq 124 ]; then printf '%s\\n' {quotedSentinel} >&2; exit 124; fi; " +
            "exit $_rc";
    }

    internal static int ParseExecStatusChannel(string statusJson, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(statusJson)) return 0;
        try
        {
            using var doc = JsonDocument.Parse(statusJson);
            var root = doc.RootElement;
            var status = root.TryGetProperty("status", out var st) ? st.GetString() : null;
            if (string.Equals(status, "Success", StringComparison.OrdinalIgnoreCase))
                return 0;

            var reason = root.TryGetProperty("reason", out var r) ? r.GetString() : null;
            if (string.Equals(reason, "NonZeroExitCode", StringComparison.OrdinalIgnoreCase)
                && root.TryGetProperty("details", out var details)
                && details.TryGetProperty("causes", out var causes)
                && causes.ValueKind == JsonValueKind.Array)
            {
                foreach (var cause in causes.EnumerateArray())
                {
                    if (cause.TryGetProperty("reason", out var cr)
                        && string.Equals(cr.GetString(), "ExitCode", StringComparison.OrdinalIgnoreCase)
                        && cause.TryGetProperty("message", out var cm)
                        && int.TryParse(cm.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCode))
                    {
                        return parsedCode;
                    }
                }
            }

            errorMessage = root.TryGetProperty("message", out var msg) ? msg.GetString() : statusJson;
            return -1;
        }
        catch (JsonException)
        {
            errorMessage = statusJson;
            return -1;
        }
    }

    private static JsonElement ToJsonElement(object obj)
    {
        if (obj is JsonElement el) return el;
        return JsonSerializer.SerializeToElement(obj);
    }

    private static bool IsClaimReady(JsonElement root, out string? detail)
    {
        detail = null;
        if (!root.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Object)
            return false;
        if (!status.TryGetProperty("conditions", out var conds) || conds.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var cond in conds.EnumerateArray())
        {
            if (cond.TryGetProperty("type", out var t) && string.Equals(t.GetString(), "Ready", StringComparison.OrdinalIgnoreCase))
            {
                var st = cond.TryGetProperty("status", out var s) ? s.GetString() : null;
                var reason = cond.TryGetProperty("reason", out var r) ? r.GetString() : null;
                var msg = cond.TryGetProperty("message", out var m) ? m.GetString() : null;
                detail = string.IsNullOrWhiteSpace(msg) ? $"status={st}, reason={reason}" : $"status={st}, reason={reason}, message={msg}";
                if (string.Equals(st, "True", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private static string ExtractSandboxName(JsonElement root)
    {
        if (root.TryGetProperty("status", out var status)
            && status.TryGetProperty("sandbox", out var sb)
            && sb.ValueKind == JsonValueKind.Object)
        {
            if (sb.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } lower)
                return lower.Trim();
            if (sb.TryGetProperty("Name", out var upperN) && upperN.GetString() is { Length: > 0 } upper)
                return upper.Trim();
        }
        return "";
    }

    private static (string Group, string Version) ParseGroupVersion(string apiVersion)
    {
        var idx = apiVersion.IndexOf('/');
        if (idx <= 0 || idx == apiVersion.Length - 1)
            throw new SandboxException(SandboxErrorCode.ProviderError, $"Invalid Kubernetes CRD apiVersion '{apiVersion}' (expected 'group/version').");
        return (apiVersion[..idx], apiVersion[(idx + 1)..]);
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
        var endpointBase = _ctx.Binding.Options?.GetValueOrDefault("api_endpoint");
        if (!string.IsNullOrWhiteSpace(endpointBase))
        {
            using var req = new HttpRequestMessage(HttpMethod.Delete, $"{endpointBase.TrimEnd('/')}/sandboxes/claims/{Uri.EscapeDataString(existing.SandboxId)}?purge={purgeWorkspace}");
            ApplyBearerAuth(req, _ctx.Binding.Options?.GetValueOrDefault("api_token") ?? Environment.GetEnvironmentVariable("AORG_SANDBOX_TOKEN"));
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
        }
        else
        {
            var ns = existing.Metadata?.GetValueOrDefault("namespace") ?? ResolveNamespace();
            await DeleteSandboxClaimAsync(ns, existing.SandboxId.ToLowerInvariant(), ct).ConfigureAwait(false);
        }
        if (purgeWorkspace) await _ctx.LeaseStore.DeleteAsync(agentName, threadKey, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<int> ReapIdleAsync(TimeSpan idleTtl, bool snapshotOnIdle, CancellationToken ct = default)
    {
        int reaped = 0;
        var cutoff = DateTimeOffset.UtcNow - idleTtl;
        var leases = await _ctx.LeaseStore.ListAsync(null, ct).ConfigureAwait(false);
        var endpointBase = _ctx.Binding.Options?.GetValueOrDefault("api_endpoint");

        foreach (var candidate in leases)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.Equals(candidate.Backend, BackendName, StringComparison.Ordinal))
                continue;
            if (!IsLiveClaimState(candidate.State))
                continue;
            if (_ctx.IsTurnActive?.Invoke(candidate.AgentName, candidate.ThreadKey) == true)
                continue;

            var key = $"{candidate.AgentName}::{candidate.ThreadKey}";
            await using var ownership = await LockSandboxAsync(candidate.AgentName, candidate.ThreadKey, ct).ConfigureAwait(false);
            var gate = _sandboxLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(0, ct).ConfigureAwait(false))
                continue;

            try
            {
                if (_ctx.IsTurnActive?.Invoke(candidate.AgentName, candidate.ThreadKey) == true)
                    continue;

                var lease = await _ctx.LeaseStore.LoadAsync(candidate.AgentName, candidate.ThreadKey, ct).ConfigureAwait(false);
                if (lease is null || !string.Equals(lease.Backend, BackendName, StringComparison.Ordinal) || !IsLiveClaimState(lease.State))
                    continue;

                _active.TryGetValue(key, out var activeSbx);
                var leasePodName = lease.Metadata?.GetValueOrDefault("podName");
                bool localHandleMatchesLease = activeSbx is not null
                    && string.Equals(activeSbx.SandboxId, lease.SandboxId, StringComparison.Ordinal)
                    && (string.IsNullOrWhiteSpace(leasePodName)
                        || string.Equals(activeSbx.PodName, leasePodName, StringComparison.Ordinal));
                if (activeSbx is not null && !localHandleMatchesLease)
                {
                    if (_active.TryRemove(key, out var stale))
                        stale.RevokeHooks();
                    activeSbx = null;
                }

                var storedLast = lease.LastActiveUtc ?? lease.CreatedAtUtc;
                var activeExec = activeSbx?.LastExecUtc;
                var lastActive = (activeExec is not null && (storedLast is null || activeExec > storedLast))
                    ? activeExec
                    : storedLast;
                if (lastActive is null || lastActive >= cutoff)
                    continue;

                bool snapshotted = string.Equals(lease.State, "snapshotted", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(lease.WorkspaceArchiveFileId);
                var latestLease = lease;
                if (snapshotOnIdle && _ctx.FileStore is not null && !snapshotted)
                {
                    try
                    {
                        var (reapedLease, claimMissing) = await SnapshotFromLeaseAsync(lease, ct).ConfigureAwait(false);
                        if (claimMissing)
                        {
                            snapshotted = false;
                        }
                        else
                        {
                            latestLease = reapedLease!;
                            snapshotted = !string.IsNullOrWhiteSpace(latestLease.WorkspaceArchiveFileId);
                            if (!snapshotted)
                                continue;
                            activeSbx?.UpdateLease(latestLease);
                            activeSbx?.ResetLastExecUtc();
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        RecordAudit("lifecycle", lease.AgentName, lease.ThreadKey,
                            $"Snapshot before idle reap failed for K8s sandbox '{lease.SandboxId}'; retaining claim: {ex.Message}");
                        continue;
                    }
                }

                var claimName = latestLease.Metadata?.GetValueOrDefault("claimName") ?? latestLease.SandboxId.ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(endpointBase))
                {
                    using var req = new HttpRequestMessage(HttpMethod.Delete, $"{endpointBase.TrimEnd('/')}/sandboxes/claims/{Uri.EscapeDataString(claimName)}?purge=false");
                    ApplyBearerAuth(req, _ctx.Binding.Options?.GetValueOrDefault("api_token") ?? Environment.GetEnvironmentVariable("AORG_SANDBOX_TOKEN"));
                    using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                    if (resp.StatusCode != HttpStatusCode.NotFound)
                        resp.EnsureSuccessStatusCode();
                }
                else
                {
                    var ns = latestLease.Metadata?.GetValueOrDefault("namespace") ?? ResolveNamespace();
                    await DeleteSandboxClaimAsync(ns, claimName, ct).ConfigureAwait(false);
                }

                if (_active.TryRemove(key, out var removed))
                    removed.RevokeHooks();

                var updated = latestLease with
                {
                    State = snapshotted ? "archived" : "terminated",
                    LastActiveUtc = DateTimeOffset.UtcNow
                };
                await _ctx.LeaseStore.SaveAsync(updated, ct).ConfigureAwait(false);
                RecordAudit("lifecycle", latestLease.AgentName, latestLease.ThreadKey,
                    $"Reaped idle K8s Agent Sandbox claim '{claimName}' (idleTtl={idleTtl}, snapshotted={snapshotted}).");
                reaped++;
            }
            finally
            {
                gate.Release();
            }
        }

        return reaped;
    }

    private async Task<(SandboxLeaseRef? Lease, bool ClaimMissing)> SnapshotFromLeaseAsync(SandboxLeaseRef lease, CancellationToken ct)
    {
        if (_ctx.FileStore is null)
            throw new SandboxException(SandboxErrorCode.ProviderError, "K8s sandbox snapshot requires a configured [files] FileStore to archive workspace bytes.");

        var persistedWorkdir = lease.Metadata?.GetValueOrDefault("workdir")?.Trim();
        string workdir;
        if (!string.IsNullOrEmpty(persistedWorkdir))
        {
            workdir = persistedWorkdir;
        }
        else if (_ctx.Binding.ProfileMap.TryGetValue(lease.ProfileName, out var profile)
                 && !string.IsNullOrWhiteSpace(profile.Workdir)
                 && string.Equals(SandboxConventions.ComputeProfileHash(profile, _ctx.BaseDirectory), lease.ProfileHash, StringComparison.Ordinal))
        {
            workdir = profile.Workdir;
        }
        else
        {
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Cannot safely snapshot K8s sandbox '{lease.SandboxId}': lease has no persisted workdir and profile '{lease.ProfileName}' is missing or does not match ProfileHash.");
        }
        var claimName = lease.Metadata?.GetValueOrDefault("claimName") ?? lease.SandboxId.ToLowerInvariant();
        var ns = lease.Metadata?.GetValueOrDefault("namespace") ?? ResolveNamespace();
        var podName = lease.Metadata?.GetValueOrDefault("podName");
        var endpointBase = _ctx.Binding.Options?.GetValueOrDefault("api_endpoint");
        var exportCmd = BuildExportTarGzCommand(workdir);

        byte[] tar;
        if (!string.IsNullOrWhiteSpace(endpointBase))
        {
            var token = _ctx.Binding.Options?.GetValueOrDefault("api_token") ?? Environment.GetEnvironmentVariable("AORG_SANDBOX_TOKEN");
            var targetPod = !string.IsNullOrWhiteSpace(podName)
                ? podName
                : (lease.Metadata?.GetValueOrDefault("sandboxName") ?? claimName);

            async Task<HttpResponseMessage> PostRouterExecAsync(string execPod)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{endpointBase.TrimEnd('/')}/sandboxes/{Uri.EscapeDataString(execPod)}/exec")
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { command = exportCmd, workdir, timeoutSec = 60, env = new Dictionary<string, string>() }), Encoding.UTF8, "application/json")
                };
                ApplyBearerAuth(req, token);
                return await _http.SendAsync(req, ct).ConfigureAwait(false);
            }

            using var firstResp = await PostRouterExecAsync(targetPod).ConfigureAwait(false);
            HttpResponseMessage execResp = firstResp;
            HttpResponseMessage? retryResp = null;
            try
            {
                if (firstResp.StatusCode == HttpStatusCode.NotFound)
                {
                    // A 404 on cached pod exec does not prove the SandboxClaim is missing; confirm claim status separately.
                    using var claimReq = new HttpRequestMessage(HttpMethod.Get, $"{endpointBase.TrimEnd('/')}/sandboxes/claims/{Uri.EscapeDataString(claimName)}");
                    ApplyBearerAuth(claimReq, token);
                    using var claimResp = await _http.SendAsync(claimReq, ct).ConfigureAwait(false);
                    if (claimResp.StatusCode == HttpStatusCode.NotFound)
                        return (null, true);
                    if (claimResp.IsSuccessStatusCode)
                    {
                        var claimBody = await claimResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        string? resolvedPod = null;
                        if (claimBody.TrimStart().StartsWith('{'))
                        {
                            using var claimDoc = JsonDocument.Parse(claimBody);
                            if (claimDoc.RootElement.TryGetProperty("podName", out var pn) && pn.GetString() is { Length: > 0 } p)
                                resolvedPod = p;
                        }
                        if (!string.IsNullOrWhiteSpace(resolvedPod) && !string.Equals(resolvedPod, targetPod, StringComparison.Ordinal))
                        {
                            retryResp = await PostRouterExecAsync(resolvedPod).ConfigureAwait(false);
                            execResp = retryResp;
                        }
                    }
                }

                execResp.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await execResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                var root = doc.RootElement;
                var exitCode = root.TryGetProperty("exitCode", out var ec) ? ec.GetInt32() : 0;
                var timedOut = (root.TryGetProperty("timedOut", out var to) && to.ValueKind == JsonValueKind.True)
                    || (root.TryGetProperty("timed_out", out var toSnake) && toSnake.ValueKind == JsonValueKind.True);
                var stdout = root.TryGetProperty("stdout", out var so) ? so.GetString() ?? "" : "";
                var stderr = root.TryGetProperty("stderr", out var se) ? se.GetString() ?? "" : "";
                if (timedOut || exitCode != 0)
                    throw new SandboxException(SandboxErrorCode.ProviderError, timedOut ? $"Export timed out: {stderr}" : $"Export failed: {stderr}");
                tar = Convert.FromBase64String(stdout.Trim());
            }
            finally
            {
                retryResp?.Dispose();
            }
        }
        else
        {
            var client = GetOrCreateK8sClient();
            var (group, version) = ParseGroupVersion(_apiVersion);

            async Task<(bool Exists, string? ResolvedPod)> TryResolveClaimPodAsync()
            {
                JsonElement elem;
                try
                {
                    var raw = await client.CustomObjects.GetNamespacedCustomObjectAsync(group, version, ns, "sandboxclaims", claimName, cancellationToken: ct).ConfigureAwait(false);
                    elem = ToJsonElement(raw);
                }
                catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
                {
                    return (false, null);
                }
                var (_, resolvedPod) = await ResolveClaimToPodAsync(client, ns, claimName, elem, ct).ConfigureAwait(false);
                return (true, resolvedPod);
            }

            if (string.IsNullOrWhiteSpace(podName))
            {
                var (exists, resolvedPod) = await TryResolveClaimPodAsync().ConfigureAwait(false);
                if (!exists) return (null, true);
                podName = resolvedPod!;
            }

            var wrappedExportCmd = $"cd {CloudSandboxHelpers.ShellQuote(workdir)} && {exportCmd}";
            SandboxExecResult res;
            try
            {
                res = await ExecInPodAsync(ns, podName, ["sh", "-c", wrappedExportCmd], 60, ct).ConfigureAwait(false);
            }
            catch (SandboxException)
            {
                var (exists, resolvedPod) = await TryResolveClaimPodAsync().ConfigureAwait(false);
                if (!exists) return (null, true);
                if (!string.IsNullOrWhiteSpace(resolvedPod) && !string.Equals(resolvedPod, podName, StringComparison.Ordinal))
                    res = await ExecInPodAsync(ns, resolvedPod, ["sh", "-c", wrappedExportCmd], 60, ct).ConfigureAwait(false);
                else
                    throw;
            }
            if (res.TimedOut || res.ExitCode != 0)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"Export failed: {res.Stderr}");
            tar = Convert.FromBase64String(res.Stdout.Trim());
        }

        var archiveScope = SandboxConventions.ArchiveScope(lease.AgentName, _ctx.OrgScope);
        var stored = await _ctx.FileStore.PutBytesAsync(archiveScope, tar, "application/gzip", $"{SandboxConventions.SafeToken(lease.ThreadKey)}.tar.gz", ct).ConfigureAwait(false);
        var updated = lease with
        {
            State = "snapshotted",
            SnapshotId = stored.Id,
            WorkspaceArchiveFileId = stored.Id,
            WorkspaceArchiveScope = archiveScope,
            LastActiveUtc = DateTimeOffset.UtcNow
        };
        await _ctx.LeaseStore.SaveAsync(updated, ct).ConfigureAwait(false);
        return (updated, false);
    }

    internal static string BuildExportTarGzCommand(string workdir)
        => $"_tmp=$(mktemp /tmp/.aorg-export-XXXXXX.tar.gz 2>/dev/null || printf '/tmp/.aorg-export-%s.tar.gz' \"$$\") && " +
           "trap 'rm -f \"$_tmp\"' EXIT && " +
           $"tar -czf \"$_tmp\" -C {CloudSandboxHelpers.ShellQuote(workdir)} . && " +
           "base64 \"$_tmp\" | tr -d '\\n'";

    private static bool IsLiveClaimState(string? state)
        => string.Equals(state, "running", StringComparison.OrdinalIgnoreCase)
           || string.Equals(state, "snapshotted", StringComparison.OrdinalIgnoreCase);
    public Task<IReadOnlyList<SandboxLeaseRef>> ListLeasesAsync(string? agentName = null, CancellationToken ct = default) => _ctx.LeaseStore.ListAsync(agentName, ct);
    public async Task<IReadOnlyList<SandboxFileEntry>?> ListWorkspaceFilesAsync(string agentName, string threadKey, string relativePath = ".", CancellationToken ct = default)
        => _active.TryGetValue($"{agentName}::{threadKey}", out var sbx) ? await sbx.ListFilesAsync(relativePath, ct).ConfigureAwait(false) : null;
    public async Task<(byte[] Bytes, string FileName)?> ReadWorkspaceFileAsync(string agentName, string threadKey, string relativePath, long maxBytes = 256 * 1024, CancellationToken ct = default)
        => _active.TryGetValue($"{agentName}::{threadKey}", out var sbx)
            ? (await sbx.ReadFileBytesAsync(relativePath, maxBytes, ct).ConfigureAwait(false), Path.GetFileName(relativePath))
            : null;
    public IReadOnlyList<SandboxAuditEvent> GetAuditEvents(string? agentName = null, string? threadKey = null, int limit = 200)
        => _audit.Where(e => (string.IsNullOrWhiteSpace(agentName) || e.AgentName == agentName) && (string.IsNullOrWhiteSpace(threadKey) || e.ThreadKey == threadKey)).TakeLast(limit).ToList();
    public bool RevokeActiveIdentity(string agentName, string threadKey)
    {
        if (!_active.TryGetValue($"{agentName}::{threadKey}", out var sbx)) return false;
        sbx.RevokeHooks();
        RecordAudit("identity_revoke", agentName, threadKey, "Revoked K8s sandbox identity lease.");
        return true;
    }
    public ValueTask DisposeAsync()
    {
        foreach (var sbx in _active.Values) sbx.RevokeHooks();
        _http.Dispose();
        lock (_k8sLock)
        {
            _k8sClient?.Dispose();
            _k8sClient = null;
        }
        return ValueTask.CompletedTask;
    }

    internal static void ApplyBearerAuth(HttpRequestMessage req, string? token)
    {
        if (!string.IsNullOrWhiteSpace(token))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
    }

    private sealed class K8sSandbox(
        KubernetesAgentSandboxProvider provider,
        SandboxProviderContext ctx,
        SandboxProfileEntry profile,
        string podNamespace,
        string claimName,
        string podName,
        string? endpointBase,
        HashSet<string> readOnlySet,
        SandboxLeaseRef lease,
        SandboxRuntimeHooks? hooks) : IInteractiveExecSandbox
    {
        private SandboxLeaseRef _lease = lease;
        private SandboxRuntimeHooks? _hooks = hooks;
        private DateTimeOffset? _lastExecUtc;
        public string AgentName => _lease.AgentName;
        public string ThreadKey => _lease.ThreadKey;
        public string ProfileName => _lease.ProfileName;
        public string Backend => _lease.Backend;
        public string SandboxId => _lease.SandboxId;
        public string Workdir => profile.Workdir;
        public SandboxLeaseRef CurrentLease => _lease;
        internal string PodName => podName;
        internal DateTimeOffset? LastExecUtc => _lastExecUtc;
        internal void ResetLastExecUtc() => _lastExecUtc = null;
        internal void UpdateLease(SandboxLeaseRef updated) => _lease = updated;

        internal SandboxRuntimeHooks? ActiveHooks => Volatile.Read(ref _hooks);

        internal void RevokeHooks() { var h = Interlocked.Exchange(ref _hooks, null); try { h?.Revoke(); } catch { } }

        public async Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
        {
            var execDir = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? Workdir
                : SandboxConventions.ResolveJailedPosixPath(Workdir, request.WorkingDirectory).AbsolutePath;
            var mergedEnv = CloudSandboxHelpers.BuildMergedRemoteEnv(profile, ctx.Binding, _hooks, request.ExtraEnv);

            if (!string.IsNullOrWhiteSpace(endpointBase))
            {
                var sw = Stopwatch.StartNew();
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{endpointBase.TrimEnd('/')}/sandboxes/{Uri.EscapeDataString(podName)}/exec")
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { command = request.Command, workdir = execDir, timeoutSec = request.TimeoutSeconds, env = mergedEnv }), Encoding.UTF8, "application/json")
                };
                ApplyBearerAuth(req, ctx.Binding.Options?.GetValueOrDefault("api_token") ?? Environment.GetEnvironmentVariable("AORG_SANDBOX_TOKEN"));
                using var resp = await provider._http.SendAsync(req, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                sw.Stop();
                await RecordExecActivityAsync(ct).ConfigureAwait(false);
                var r = doc.RootElement;
                return new SandboxExecResult(
                    r.TryGetProperty("exitCode", out var ec) ? ec.GetInt32() : 0,
                    r.TryGetProperty("stdout", out var so) ? so.GetString() ?? "" : "",
                    r.TryGetProperty("stderr", out var se) ? se.GetString() ?? "" : "",
                    sw.ElapsedMilliseconds,
                    r.TryGetProperty("timedOut", out var to) && to.ValueKind == JsonValueKind.True);
            }

            var envPrefix = new StringBuilder();
            foreach (var (ek, ev) in mergedEnv)
                if (ek.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') && ek.Length > 0 && !char.IsDigit(ek[0]))
                    envPrefix.Append($"export {ek}={CloudSandboxHelpers.ShellQuote(ev)}; ");
            var fullCmd = $"cd {CloudSandboxHelpers.ShellQuote(execDir)} && {envPrefix}{request.Command}";
            var clampedTimeout = Math.Clamp(request.TimeoutSeconds, 1, 600);
            var timeoutSentinel = $"__aorg_k8s_timeout_{Guid.NewGuid():N}__";
            var wrappedCmd = BuildTimedShellCommand(fullCmd, clampedTimeout, timeoutSentinel);
            var res = await provider.ExecInPodAsync(podNamespace, podName, ["sh", "-c", wrappedCmd], clampedTimeout, ct).ConfigureAwait(false);
            if (!res.TimedOut && res.ExitCode == 124 && res.Stderr.Contains(timeoutSentinel, StringComparison.Ordinal))
            {
                var cleanedStderr = res.Stderr.Replace(timeoutSentinel, "", StringComparison.Ordinal).Trim();
                var timeoutMsg = $"Kubernetes pod exec timed out after {clampedTimeout}s.";
                var finalStderr = string.IsNullOrEmpty(cleanedStderr) ? timeoutMsg : $"{cleanedStderr}\n{timeoutMsg}";
                res = res with { ExitCode = -1, Stderr = finalStderr, TimedOut = true };
            }
            await RecordExecActivityAsync(ct).ConfigureAwait(false);
            provider.RecordAudit("exec", AgentName, ThreadKey, $"k8s exec pod={podName} exit={res.ExitCode} timedOut={res.TimedOut} ({res.DurationMs}ms)");
            return res;
        }

        private async Task RecordExecActivityAsync(CancellationToken ct)
        {
            var now = DateTimeOffset.UtcNow;
            _lastExecUtc = now;
            if (!provider._active.TryGetValue($"{AgentName}::{ThreadKey}", out var cur) || !ReferenceEquals(cur, this))
                return;
            try
            {
                await using var ownership = ctx.IsOwnershipLockHeld?.Invoke(AgentName, ThreadKey) == true
                    ? NoopAsyncDisposable.Instance
                    : await provider.LockSandboxAsync(AgentName, ThreadKey, ct).ConfigureAwait(false);
                var persisted = await ctx.LeaseStore.LoadAsync(AgentName, ThreadKey, ct).ConfigureAwait(false);
                if (persisted is null
                    || !IsLiveClaimState(persisted.State)
                    || !string.Equals(persisted.SandboxId, SandboxId, StringComparison.Ordinal))
                {
                    return;
                }
                var persistedPod = persisted.Metadata?.GetValueOrDefault("podName");
                if (!string.IsNullOrWhiteSpace(persistedPod) && !string.Equals(persistedPod, podName, StringComparison.Ordinal))
                    return;
                var updated = persisted with { State = "running", LastActiveUtc = now };
                await ctx.LeaseStore.SaveAsync(updated, ct).ConfigureAwait(false);
                _lease = updated;
            }
            catch { }
        }

        public async Task<ISandboxProcess> StartProcessAsync(SandboxProcessRequest request, CancellationToken ct = default)
        {
            if (!string.IsNullOrWhiteSpace(endpointBase))
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    "k8s_agent_sandbox HTTP api_endpoint does not support persistent stdio streams; use direct Kubernetes API (in-cluster/kubeconfig) or transport='http'.");

            var execDir = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? Workdir
                : SandboxConventions.ResolveJailedPosixPath(Workdir, request.WorkingDirectory).AbsolutePath;
            var mergedEnv = CloudSandboxHelpers.BuildMergedRemoteEnv(profile, ctx.Binding, _hooks, request.ExtraEnv);

            var envPrefix = new StringBuilder();
            foreach (var (ek, ev) in mergedEnv)
                if (ek.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') && ek.Length > 0 && !char.IsDigit(ek[0]))
                    envPrefix.Append($"export {ek}={CloudSandboxHelpers.ShellQuote(ev)}; ");

            var cmd = new List<string>
            {
                "sh",
                "-c",
                $"cd {CloudSandboxHelpers.ShellQuote(execDir)} && {envPrefix}exec \"$@\"",
                "_",
                request.Command
            };
            if (request.Args is not null)
                cmd.AddRange(request.Args);

            var client = provider.GetOrCreateK8sClient();
            System.Net.WebSockets.WebSocket webSocket;
            try
            {
                webSocket = await client.WebSocketNamespacedPodExecAsync(
                    name: podName,
                    @namespace: podNamespace,
                    command: cmd,
                    container: provider._containerName,
                    stderr: true,
                    stdin: true,
                    stdout: true,
                    tty: false,
                    cancellationToken: ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not SandboxException)
            {
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Kubernetes pod interactive exec failed for pod '{podName}' in namespace '{podNamespace}': {ex.Message}", ex);
            }

            await RecordExecActivityAsync(ct).ConfigureAwait(false);
            provider.RecordAudit("exec", AgentName, ThreadKey, $"k8s stdio process started in pod={podName}: {request.Command}");
            return new K8sSandboxProcess(webSocket);
        }

        private sealed class K8sSandboxProcess : ISandboxProcess
        {
            private readonly System.Net.WebSockets.WebSocket _webSocket;
            private readonly StreamDemuxer _demux;
            private readonly Stream _inStream;
            private readonly Stream _outStream;
            private readonly Stream _errStream;
            private readonly Stream _statusStream;
            private readonly Channel<string> _lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = false, SingleWriter = true });
            private readonly SemaphoreSlim _writeGate = new(1, 1);
            private readonly CancellationTokenSource _cts = new();
            private volatile bool _exited;
            private int _disposed;

            public K8sSandboxProcess(System.Net.WebSockets.WebSocket webSocket)
            {
                _webSocket = webSocket;
                _demux = new StreamDemuxer(webSocket);
                _inStream = _demux.GetStream(null, ChannelIndex.StdIn);
                _outStream = _demux.GetStream(ChannelIndex.StdOut, null);
                _errStream = _demux.GetStream(ChannelIndex.StdErr, null);
                _statusStream = _demux.GetStream(ChannelIndex.Error, null);
                _demux.Start();

                _ = Task.Run(PumpStdoutAsync);
                _ = Task.Run(async () => { try { await _errStream.CopyToAsync(Stream.Null, _cts.Token).ConfigureAwait(false); } catch { } });
                _ = Task.Run(async () => { try { await _statusStream.CopyToAsync(Stream.Null, _cts.Token).ConfigureAwait(false); } catch { } });
            }

            public bool HasExited => _exited || Volatile.Read(ref _disposed) != 0;

            private async Task PumpStdoutAsync()
            {
                try
                {
                    using var reader = new StreamReader(_outStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                    while (!_cts.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                        if (line is null) break;
                        _lines.Writer.TryWrite(line);
                    }
                }
                catch
                {
                    // Stream closed or cancelled.
                }
                finally
                {
                    _exited = true;
                    _lines.Writer.TryComplete();
                }
            }

            public async Task WriteLineAsync(string line, CancellationToken ct = default)
            {
                if (HasExited)
                    throw new IOException("Kubernetes sandbox process has already exited.");
                var bytes = Encoding.UTF8.GetBytes(line + "\n");
                await _writeGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    using var cancelReg = ct.Register(() => { _ = KillAsync(); });
                    await _inStream.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
                    await _inStream.FlushAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _writeGate.Release();
                }
            }

            public async Task<string?> ReadLineAsync(CancellationToken ct = default)
            {
                while (await _lines.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                {
                    if (_lines.Reader.TryRead(out var line))
                        return line;
                }
                return null;
            }

            public Task KillAsync(CancellationToken ct = default)
            {
                _exited = true;
                try { _cts.Cancel(); } catch { }
                try { _webSocket.Abort(); } catch { }
                return Task.CompletedTask;
            }

            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                await KillAsync().ConfigureAwait(false);
                try { await _inStream.DisposeAsync().ConfigureAwait(false); } catch { }
                try { await _outStream.DisposeAsync().ConfigureAwait(false); } catch { }
                try { await _errStream.DisposeAsync().ConfigureAwait(false); } catch { }
                try { await _statusStream.DisposeAsync().ConfigureAwait(false); } catch { }
                try { _demux.Dispose(); } catch { }
                try { _webSocket.Dispose(); } catch { }
                try { _cts.Dispose(); } catch { }
            }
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
            if (r.ExitCode == 45) throw new SandboxException(SandboxErrorCode.PathJailViolation, $"File '{relativePath}' escapes workspace via symlink.");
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
            var b64 = Convert.ToBase64String(bytes.Span);
            var r = await ExecAsync(new SandboxExecRequest(CloudSandboxHelpers.BuildJailedWriteCmd(Workdir, target, b64)), ct).ConfigureAwait(false);
            if (r.ExitCode == 45) throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Write to '{relativePath}' escapes workspace via symlink.");
            if (r.ExitCode != 0) throw new SandboxException(SandboxErrorCode.ProviderError, r.Stderr);
        }

        public Task WriteFileTextAsync(string relativePath, string content, CancellationToken ct = default)
            => WriteFileBytesAsync(relativePath, Encoding.UTF8.GetBytes(content), ct);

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
        {
            var r = await ExecAsync(new SandboxExecRequest(BuildExportTarGzCommand(Workdir)), ct).ConfigureAwait(false);
            if (r.TimedOut || r.ExitCode != 0) throw new SandboxException(SandboxErrorCode.ProviderError, r.TimedOut ? $"Export timed out: {r.Stderr}" : $"Export failed: {r.Stderr}");
            return Convert.FromBase64String(r.Stdout.Trim());
        }

        public async Task ImportWorkspaceTarGzAsync(ReadOnlyMemory<byte> tarGzBytes, CancellationToken ct = default)
        {
            var b64 = Convert.ToBase64String(tarGzBytes.Span);
            var r = await ExecAsync(new SandboxExecRequest($"printf '%s' {CloudSandboxHelpers.ShellQuote(b64)} | base64 -d | tar -xzf - -C {CloudSandboxHelpers.ShellQuote(Workdir)}"), ct).ConfigureAwait(false);
            if (r.ExitCode != 0) throw new SandboxException(SandboxErrorCode.ProviderError, $"Import failed: {r.Stderr}");
        }

        public async Task<SandboxLeaseRef> SnapshotAsync(CancellationToken ct = default)
        {
            if (ctx.FileStore is null)
                throw new SandboxException(SandboxErrorCode.ProviderError, "K8s sandbox snapshot requires a configured [files] FileStore to archive workspace bytes.");
            var tar = await ExportWorkspaceTarGzAsync(ct).ConfigureAwait(false);
            var archiveScope = SandboxConventions.ArchiveScope(AgentName, ctx.OrgScope);
            var stored = await ctx.FileStore.PutBytesAsync(archiveScope, tar, "application/gzip", $"{SandboxConventions.SafeToken(ThreadKey)}.tar.gz", ct).ConfigureAwait(false);
            _lease = _lease with
            {
                State = "snapshotted",
                SnapshotId = stored.Id,
                WorkspaceArchiveFileId = stored.Id,
                WorkspaceArchiveScope = archiveScope,
                LastActiveUtc = DateTimeOffset.UtcNow
            };
            await ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
            _lastExecUtc = null;
            return _lease;
        }

        public async Task DestroyAsync(bool purgeWorkspace = false, CancellationToken ct = default)
        {
            RevokeHooks();
            if (!string.IsNullOrWhiteSpace(endpointBase))
            {
                using var req = new HttpRequestMessage(HttpMethod.Delete, $"{endpointBase.TrimEnd('/')}/sandboxes/claims/{Uri.EscapeDataString(claimName)}?purge={purgeWorkspace}");
                ApplyBearerAuth(req, ctx.Binding.Options?.GetValueOrDefault("api_token") ?? Environment.GetEnvironmentVariable("AORG_SANDBOX_TOKEN"));
                using var resp = await provider._http.SendAsync(req, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
            }
            else
            {
                await provider.DeleteSandboxClaimAsync(podNamespace, claimName, ct).ConfigureAwait(false);
            }
            if (purgeWorkspace) await ctx.LeaseStore.DeleteAsync(AgentName, ThreadKey, ct).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() { RevokeHooks(); return ValueTask.CompletedTask; }
    }
}
