using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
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
    public static void Register() => Register(RuntimeProviders.Global);

    public static void Register(RuntimeProviders providers)
    {
        providers.RegisterSandbox("k8s_agent_sandbox", ctx => new KubernetesAgentSandboxProvider(ctx));
    }
}

/// <summary>
/// Kubernetes SIG Apps <c>agent-sandbox</c> provider (<c>backend = "k8s_agent_sandbox"</c>)
/// powered by the official <c>KubernetesClient</c> SDK (in-cluster ServiceAccount, kubeconfig
/// with full exec-plugin/mTLS support, explicit <c>kube_api_server</c>, or HTTP router
/// <c>api_endpoint</c> — no <c>kubectl</c> CLI required).
/// </summary>
public sealed class KubernetesAgentSandboxProvider : SandboxProviderBase
{
    private readonly string? _configuredNamespace;
    private readonly string _templateName;
    private readonly string _apiVersion;
    private readonly string? _containerName;
    private readonly int _waitTimeoutSec;
    private readonly HttpClient _http = NoRedirectHttp.CreateClient(TimeSpan.FromSeconds(120));
    private readonly object _k8sLock = new();
    private k8s.Kubernetes? _k8sClient;
    private string? _configDefaultNamespace;

    public override string BackendName => "k8s_agent_sandbox";
    public override string BackendDescription => $"k8s_agent_sandbox (ns={ResolveNamespace()}, template={_templateName})";

    /// <summary>Base URL of the HTTP sandbox router, or null when talking to the Kubernetes API directly.</summary>
    private string? RouterUrl
        => Context.Binding.Options?.GetValueOrDefault("api_endpoint")?.Trim().TrimEnd('/') is { Length: > 0 } url ? url : null;

    public KubernetesAgentSandboxProvider(SandboxProviderContext ctx) : base(ctx)
    {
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
                var cfg = BuildClientConfiguration(Context.Binding.Options);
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

    private HttpRequestMessage CreateRouterRequest(HttpMethod method, string path, object? body = null)
    {
        var req = new HttpRequestMessage(method, $"{RouterUrl}{path}");
        var token = Context.Binding.Options?.GetValueOrDefault("api_token") ?? Environment.GetEnvironmentVariable("AORG_SANDBOX_TOKEN");
        if (!string.IsNullOrWhiteSpace(token))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        if (body is not null)
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return req;
    }

    private async Task<HttpResponseMessage> SendRouterExecAsync(
        string podName, string command, string workdir, int timeoutSec, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        using var req = CreateRouterRequest(HttpMethod.Post, $"/sandboxes/{Uri.EscapeDataString(podName)}/exec",
            new { command, workdir, timeoutSec, env });
        return await _http.SendAsync(req, ct).ConfigureAwait(false);
    }

    private static async Task<SandboxExecResult> ParseRouterExecAsync(HttpResponseMessage response, long durationMs, CancellationToken ct)
    {
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = doc.RootElement;
        return new SandboxExecResult(
            root.TryGetProperty("exitCode", out var ec) ? ec.GetInt32() : 0,
            root.TryGetProperty("stdout", out var so) ? so.GetString() ?? "" : "",
            root.TryGetProperty("stderr", out var se) ? se.GetString() ?? "" : "",
            durationMs,
            CloudSandboxHelpers.ReportsTimeout(root));
    }

    private static string ClaimNameOf(SandboxLeaseRef lease)
        => lease.Metadata?.GetValueOrDefault("claimName") ?? lease.SandboxId.ToLowerInvariant();

    private async Task DeleteClaimAsync(string ns, string claimName, bool purge, CancellationToken ct)
    {
        if (RouterUrl is null)
        {
            await DeleteSandboxClaimAsync(ns, claimName, ct).ConfigureAwait(false);
            return;
        }
        using var req = CreateRouterRequest(HttpMethod.Delete,
            $"/sandboxes/claims/{Uri.EscapeDataString(claimName)}?purge={(purge ? "true" : "false")}");
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.NotFound)
            resp.EnsureSuccessStatusCode();
    }

    private protected override async Task<SandboxAcquireResult> AcquireUnderGateAsync(
        string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct)
    {
        CloudSandboxHelpers.ValidateCloudEgressPolicy(BackendName, Context.Binding, profile);
        var existing = await Context.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        var sandboxId = existing?.SandboxId ?? SandboxConventions.ComputeSandboxId(BackendName, agentName, threadKey, Context.OrgScope);
        var claimName = sandboxId.ToLowerInvariant();
        var profileTemplate = profile.Options?.GetValueOrDefault("k8s_template")?.Trim();
        var template = string.IsNullOrEmpty(profileTemplate) ? _templateName : profileTemplate;
        var profileWarmPool = profile.Options?.GetValueOrDefault("k8s_warm_pool")?.Trim();
        var configuredWarmPool = Context.Binding.Options?.GetValueOrDefault("warm_pool")?.Trim();
        var warmPool = !string.IsNullOrEmpty(profileWarmPool)
            ? profileWarmPool
            : (!string.IsNullOrEmpty(configuredWarmPool) ? configuredWarmPool : template);
        bool created = existing is null;
        bool claimCreated = created;
        bool claimCreatedByCall = false;
        bool leaseSaved = false;
        string resolvedSandboxName = existing?.Metadata?.GetValueOrDefault("sandboxName") ?? claimName;
        string resolvedPodName = existing?.Metadata?.GetValueOrDefault("podName") ?? resolvedSandboxName;
        string resolvedNamespace = ResolveNamespace();
        var profileHash = SandboxConventions.ComputeProfileHash(profile, Context.BaseDirectory);
        SandboxRuntimeHooks? hooks = null;
        bool hooksMinted = false;

        try
        {
            if (RouterUrl is not null)
            {
                using var req = CreateRouterRequest(HttpMethod.Post, "/sandboxes/claims", new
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

            var readOnlySet = CloudSandboxHelpers.LoadReadOnlyPaths(existing);
            (hooks, hooksMinted) = ReuseOrMintHooks(profile, agentName, threadKey, profileHash, sandboxId, stillRunning: !created && !claimCreated);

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
            var lease = BuildLease(agentName, threadKey, profile, profileHash, sandboxId, existing, CountMigrations(existing), meta);

            var sbx = new K8sSandbox(this, profile, resolvedNamespace, resolvedPodName, readOnlySet, lease, hooks);
            await ProvisionProxyCaAsync(hooks, $"K8s sandbox pod '{resolvedPodName}'", req => sbx.ExecAsync(req, ct)).ConfigureAwait(false);
            bool hydrated = false;
            if (claimCreated && await LoadArchiveAsync(existing, ct).ConfigureAwait(false) is { } tarGz)
            {
                await sbx.ImportWorkspaceTarGzAsync(tarGz, ct).ConfigureAwait(false);
                hydrated = true;
            }

            if ((created || claimCreated) && CloudSandboxHelpers.SelectSeeds(profile, hydrated) is { SeedFiles.Count: > 0 } seeds)
            {
                readOnlySet.Clear();
                await CloudSandboxHelpers.ApplySeedFilesAsync(sbx, Context, seeds, readOnlySet, ct).ConfigureAwait(false);
            }
            // Provisioning commands are not user activity.
            sbx.ResetLastExecUtc();
            CloudSandboxHelpers.StoreReadOnlyPaths(meta, readOnlySet);

            await Context.LeaseStore.SaveAsync(lease, ct).ConfigureAwait(false);
            leaseSaved = true;
            Activate(sbx);
            RecordAudit("lifecycle", agentName, threadKey, $"Acquired K8s Agent Sandbox claim '{claimName}' -> pod '{resolvedPodName}' in ns '{resolvedNamespace}' (hydrated={hydrated}).");
            return new SandboxAcquireResult(sbx, lease, created, hydrated);
        }
        catch
        {
            if (hooksMinted) RevokeQuietly(hooks);
            if (claimCreatedByCall && !leaseSaved)
                await CleanupFailedClaimAsync(resolvedNamespace, claimName, agentName, threadKey).ConfigureAwait(false);
            throw;
        }
    }

    private async Task CleanupFailedClaimAsync(string ns, string claimName, string agentName, string threadKey)
    {
        using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await DeleteClaimAsync(ns, claimName, purge: false, cleanupCts.Token).ConfigureAwait(false);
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

    internal override Task DestroyBackendAsync(SandboxLeaseRef lease, bool purgeWorkspace, CancellationToken ct)
        => DeleteClaimAsync(lease.Metadata?.GetValueOrDefault("namespace") ?? ResolveNamespace(), ClaimNameOf(lease), purgeWorkspace, ct);

    /// <summary>Drops a handle whose claim or pod was replaced by another replica since this process acquired it.</summary>
    private protected override SandboxBase? ResolveActiveForReap(SandboxLeaseRef lease)
    {
        if (GetActive(lease.AgentName, lease.ThreadKey) is not K8sSandbox active) return null;
        var leasePodName = lease.Metadata?.GetValueOrDefault("podName");
        if (string.Equals(active.SandboxId, lease.SandboxId, StringComparison.Ordinal)
            && (string.IsNullOrWhiteSpace(leasePodName) || string.Equals(active.PodName, leasePodName, StringComparison.Ordinal)))
            return active;
        Deactivate(active);
        active.RevokeHooks();
        return null;
    }

    public override Task<int> ReapIdleAsync(TimeSpan idleTtl, bool snapshotOnIdle, CancellationToken ct = default)
        => ReapIdleLeasesAsync(idleTtl, lease => IsLiveState(lease.State), async (lease, active, _) =>
        {
            bool snapshotted = string.Equals(lease.State, "snapshotted", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(lease.WorkspaceArchiveFileId);
            var latestLease = lease;
            if (snapshotOnIdle && Context.FileStore is not null && !snapshotted)
            {
                try
                {
                    var (reapedLease, claimMissing) = await SnapshotFromLeaseAsync(lease, ct).ConfigureAwait(false);
                    if (!claimMissing)
                    {
                        latestLease = reapedLease!;
                        snapshotted = true;
                        active?.UpdateLease(latestLease);
                        active?.ResetLastExecUtc();
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    RecordAudit("lifecycle", lease.AgentName, lease.ThreadKey,
                        $"Snapshot before idle reap failed for K8s sandbox '{lease.SandboxId}'; retaining claim: {ex.Message}");
                    return false;
                }
            }

            await DestroyBackendAsync(latestLease, purgeWorkspace: false, ct).ConfigureAwait(false);
            Deactivate(lease.AgentName, lease.ThreadKey)?.RevokeHooks();
            await Context.LeaseStore.SaveAsync(latestLease with
            {
                State = snapshotted ? "archived" : "terminated",
                LastActiveUtc = DateTimeOffset.UtcNow
            }, ct).ConfigureAwait(false);
            RecordAudit("lifecycle", latestLease.AgentName, latestLease.ThreadKey,
                $"Reaped idle K8s Agent Sandbox claim '{ClaimNameOf(latestLease)}' (idleTtl={idleTtl}, snapshotted={snapshotted}).");
            return true;
        }, ct);

    private async Task<(SandboxLeaseRef? Lease, bool ClaimMissing)> SnapshotFromLeaseAsync(SandboxLeaseRef lease, CancellationToken ct)
    {
        if (Context.FileStore is null)
            throw new SandboxException(SandboxErrorCode.ProviderError, "K8s sandbox snapshot requires a configured [files] FileStore to archive workspace bytes.");

        var persistedWorkdir = lease.Metadata?.GetValueOrDefault("workdir")?.Trim();
        string workdir;
        if (!string.IsNullOrEmpty(persistedWorkdir))
        {
            workdir = persistedWorkdir;
        }
        else if (Context.Binding.ProfileMap.TryGetValue(lease.ProfileName, out var profile)
                 && !string.IsNullOrWhiteSpace(profile.Workdir)
                 && string.Equals(SandboxConventions.ComputeProfileHash(profile, Context.BaseDirectory), lease.ProfileHash, StringComparison.Ordinal))
        {
            workdir = profile.Workdir;
        }
        else
        {
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Cannot safely snapshot K8s sandbox '{lease.SandboxId}': lease has no persisted workdir and profile '{lease.ProfileName}' is missing or does not match ProfileHash.");
        }
        var claimName = ClaimNameOf(lease);
        var ns = lease.Metadata?.GetValueOrDefault("namespace") ?? ResolveNamespace();
        var podName = lease.Metadata?.GetValueOrDefault("podName");
        var exportCmd = CloudSandboxHelpers.BuildExportTarGzCmd(workdir);

        byte[] tar;
        if (RouterUrl is not null)
        {
            var targetPod = !string.IsNullOrWhiteSpace(podName)
                ? podName
                : (lease.Metadata?.GetValueOrDefault("sandboxName") ?? claimName);

            Task<HttpResponseMessage> PostRouterExecAsync(string execPod)
                => SendRouterExecAsync(execPod, exportCmd, workdir, 60, new Dictionary<string, string>(), ct);

            using var firstResp = await PostRouterExecAsync(targetPod).ConfigureAwait(false);
            HttpResponseMessage execResp = firstResp;
            HttpResponseMessage? retryResp = null;
            try
            {
                if (firstResp.StatusCode == HttpStatusCode.NotFound)
                {
                    // A 404 on cached pod exec does not prove the SandboxClaim is missing; confirm claim status separately.
                    using var claimReq = CreateRouterRequest(HttpMethod.Get, $"/sandboxes/claims/{Uri.EscapeDataString(claimName)}");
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

                tar = CloudSandboxHelpers.ParseExportResult(await ParseRouterExecAsync(execResp, 0, ct).ConfigureAwait(false));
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
            tar = CloudSandboxHelpers.ParseExportResult(res);
        }

        return (await SaveArchiveSnapshotAsync(lease, tar, ct).ConfigureAwait(false), false);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);
        _http.Dispose();
        lock (_k8sLock)
        {
            _k8sClient?.Dispose();
            _k8sClient = null;
        }
    }

    private sealed class K8sSandbox(
        KubernetesAgentSandboxProvider owner,
        SandboxProfileEntry profile,
        string podNamespace,
        string podName,
        HashSet<string> readOnlySet,
        SandboxLeaseRef lease,
        SandboxRuntimeHooks? hooks) : ShellSandbox(owner, profile, readOnlySet, lease, hooks), IInteractiveExecSandbox
    {
        private readonly KubernetesAgentSandboxProvider _provider = owner;

        internal string PodName => podName;

        public override async Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
        {
            var execDir = ResolveExecDirectory(request.WorkingDirectory);
            var mergedEnv = CloudSandboxHelpers.BuildMergedRemoteEnv(Profile, Context.Binding, ActiveHooks, request.ExtraEnv);

            if (_provider.RouterUrl is not null)
            {
                var sw = Stopwatch.StartNew();
                using var resp = await _provider.SendRouterExecAsync(
                    podName, request.Command, execDir, request.TimeoutSeconds, mergedEnv, ct).ConfigureAwait(false);
                var routed = await ParseRouterExecAsync(resp, sw.ElapsedMilliseconds, ct).ConfigureAwait(false);
                await RecordExecActivityAsync(ct).ConfigureAwait(false);
                return routed;
            }

            var fullCmd = $"cd {CloudSandboxHelpers.ShellQuote(execDir)} && {CloudSandboxHelpers.BuildEnvExports(mergedEnv)}{request.Command}";
            var clampedTimeout = Math.Clamp(request.TimeoutSeconds, 1, 600);
            var timeoutSentinel = $"__aorg_k8s_timeout_{Guid.NewGuid():N}__";
            var wrappedCmd = BuildTimedShellCommand(fullCmd, clampedTimeout, timeoutSentinel);
            var res = await _provider.ExecInPodAsync(podNamespace, podName, ["sh", "-c", wrappedCmd], clampedTimeout, ct).ConfigureAwait(false);
            if (!res.TimedOut && res.ExitCode == 124 && res.Stderr.Contains(timeoutSentinel, StringComparison.Ordinal))
            {
                var cleanedStderr = res.Stderr.Replace(timeoutSentinel, "", StringComparison.Ordinal).Trim();
                var timeoutMsg = $"Kubernetes pod exec timed out after {clampedTimeout}s.";
                var finalStderr = string.IsNullOrEmpty(cleanedStderr) ? timeoutMsg : $"{cleanedStderr}\n{timeoutMsg}";
                res = res with { ExitCode = -1, Stderr = finalStderr, TimedOut = true };
            }
            await RecordExecActivityAsync(ct).ConfigureAwait(false);
            _provider.RecordAudit("exec", AgentName, ThreadKey, $"k8s exec pod={podName} exit={res.ExitCode} timedOut={res.TimedOut} ({res.DurationMs}ms)");
            return res;
        }

        private async Task RecordExecActivityAsync(CancellationToken ct)
        {
            var now = DateTimeOffset.UtcNow;
            TouchLastExecUtc();
            if (!ReferenceEquals(_provider.GetActive(AgentName, ThreadKey), this)) return;
            try
            {
                await using var ownership = await _provider.LockOwnershipAsync(AgentName, ThreadKey, ct).ConfigureAwait(false);
                var persisted = await Context.LeaseStore.LoadAsync(AgentName, ThreadKey, ct).ConfigureAwait(false);
                if (persisted is null
                    || !IsLiveState(persisted.State)
                    || !string.Equals(persisted.SandboxId, SandboxId, StringComparison.Ordinal))
                {
                    return;
                }
                var persistedPod = persisted.Metadata?.GetValueOrDefault("podName");
                if (!string.IsNullOrWhiteSpace(persistedPod) && !string.Equals(persistedPod, podName, StringComparison.Ordinal))
                    return;
                var updated = persisted with { State = "running", LastActiveUtc = now };
                await Context.LeaseStore.SaveAsync(updated, ct).ConfigureAwait(false);
                UpdateLease(updated);
            }
            catch { }
        }

        public async Task<ISandboxProcess> StartProcessAsync(SandboxProcessRequest request, CancellationToken ct = default)
        {
            if (_provider.RouterUrl is not null)
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    "k8s_agent_sandbox HTTP api_endpoint does not support persistent stdio streams; use direct Kubernetes API (in-cluster/kubeconfig) or transport='http'.");

            var execDir = ResolveExecDirectory(request.WorkingDirectory);
            var mergedEnv = CloudSandboxHelpers.BuildMergedRemoteEnv(Profile, Context.Binding, ActiveHooks, request.ExtraEnv);
            var cmd = new List<string>
            {
                "sh",
                "-c",
                $"cd {CloudSandboxHelpers.ShellQuote(execDir)} && {CloudSandboxHelpers.BuildEnvExports(mergedEnv)}exec \"$@\"",
                "_",
                request.Command
            };
            if (request.Args is not null)
                cmd.AddRange(request.Args);

            var client = _provider.GetOrCreateK8sClient();
            System.Net.WebSockets.WebSocket webSocket;
            try
            {
                webSocket = await client.WebSocketNamespacedPodExecAsync(
                    name: podName,
                    @namespace: podNamespace,
                    command: cmd,
                    container: _provider._containerName,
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
            _provider.RecordAudit("exec", AgentName, ThreadKey, $"k8s stdio process started in pod={podName}: {request.Command}");
            return new K8sSandboxProcess(webSocket);
        }

        private sealed class K8sSandboxProcess : StreamSandboxProcess
        {
            private readonly System.Net.WebSockets.WebSocket _webSocket;
            private readonly StreamDemuxer _demux;
            private readonly Stream _inStream;
            private readonly Stream _outStream;
            private readonly Stream _errStream;
            private readonly Stream _statusStream;

            public K8sSandboxProcess(System.Net.WebSockets.WebSocket webSocket) : base("Kubernetes")
            {
                _webSocket = webSocket;
                _demux = new StreamDemuxer(webSocket);
                _inStream = _demux.GetStream(null, ChannelIndex.StdIn);
                _outStream = _demux.GetStream(ChannelIndex.StdOut, null);
                _errStream = _demux.GetStream(ChannelIndex.StdErr, null);
                _statusStream = _demux.GetStream(ChannelIndex.Error, null);
                _demux.Start();
                StartPump();
            }

            protected override async Task PumpOutputAsync(Action<string> onLine, CancellationToken stopping)
            {
                // Drain the other channels so their buffers never stall the demuxer.
                foreach (var unused in new[] { _errStream, _statusStream })
                    _ = Task.Run(async () => { try { await unused.CopyToAsync(Stream.Null, stopping).ConfigureAwait(false); } catch { } });

                using var reader = new StreamReader(_outStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                while (await reader.ReadLineAsync(stopping).ConfigureAwait(false) is { } line)
                    onLine(line);
            }

            protected override async Task SendAsync(byte[] bytes, CancellationToken ct)
            {
                await _inStream.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
                await _inStream.FlushAsync(ct).ConfigureAwait(false);
            }

            protected override void Abort()
            {
                try { _webSocket.Abort(); } catch { }
            }

            protected override async ValueTask DisposeTransportAsync()
            {
                foreach (var stream in new[] { _inStream, _outStream, _errStream, _statusStream })
                    try { await stream.DisposeAsync().ConfigureAwait(false); } catch { }
                try { _demux.Dispose(); } catch { }
                try { _webSocket.Dispose(); } catch { }
            }
        }

        public override async Task<SandboxLeaseRef> SnapshotAsync(CancellationToken ct = default)
        {
            if (Context.FileStore is null)
                throw new SandboxException(SandboxErrorCode.ProviderError, "K8s sandbox snapshot requires a configured [files] FileStore to archive workspace bytes.");
            var tar = await ExportWorkspaceTarGzAsync(ct).ConfigureAwait(false);
            UpdateLease(await _provider.SaveArchiveSnapshotAsync(CurrentLease, tar, ct).ConfigureAwait(false));
            ResetLastExecUtc();
            return CurrentLease;
        }
    }
}
