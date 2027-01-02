using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

/// <summary>
/// High-level runtime coordinator that owns the configured <see cref="IAgentSandboxProvider"/>,
/// optional <see cref="SandboxEgressProxy"/>, optional <see cref="SandboxIdentityBroker"/>,
/// a unified audit log across all three sources, and a cancellable idle-reaping loop.
/// </summary>
public sealed class AgentSandboxManager : IAsyncDisposable
{
    public SandboxBindingEntry Binding { get; }
    public IAgentSandboxProvider Provider { get; }
    public ISandboxLeaseStore LeaseStore { get; }
    public SandboxEgressProxy? EgressProxy { get; private set; }
    public SandboxIdentityBroker? IdentityBroker { get; private set; }
    public string HostNodeId { get; }
    public string? OrgScope { get; }

    private static readonly ConcurrentDictionary<int, int> _activeFixedProxyPorts = new();
    private readonly object _servicesLock = new();
    private (IPAddress BindAddress, int Port)? _deferredEagerProxy;
    private int _ownedFixedProxyPort;
    private int _disposed;
    private readonly string? _baseDirectory;
    private readonly Action<SandboxAuditEvent>? _externalOnAudit;
    private readonly ConcurrentQueue<SandboxAuditEvent> _auditEvents = new();
    private readonly ConcurrentDictionary<string, int> _activeTurns = new(StringComparer.Ordinal);
    private readonly AsyncLocal<ImmutableHashSet<(string Name, string Key)>?> _heldLocks = new();
    private readonly Func<string, string>? _resolveTurnLockAgent;
    private readonly CancellationTokenSource _reaperCts = new();
    private readonly Task _reaperTask;
    private string? _hostCaTempDir;
    private string? _hostCaCertPath;
    private string? _hostCaBundlePath;
    private ProxyCertificateAuthority? _loadedProxyCa;
    private const int MaxAuditEvents = 1000;

    private AgentSandboxManager(
        SandboxBindingEntry binding,
        string? baseDirectory,
        ISandboxLeaseStore leaseStore,
        IFileStore? fileStore,
        string hostNodeId,
        string? orgScope,
        Action<SandboxAuditEvent>? onAudit,
        Func<string, string>? resolveTurnLockAgent, RuntimeProviders? plugins = null)
    {
        Binding = binding;
        _baseDirectory = baseDirectory;
        LeaseStore = leaseStore;
        HostNodeId = hostNodeId;
        OrgScope = string.IsNullOrWhiteSpace(orgScope) ? null : orgScope.Trim();
        _externalOnAudit = onAudit;
        _resolveTurnLockAgent = resolveTurnLockAgent;

        var ctx = new SandboxProviderContext(
            Binding: binding,
            BaseDirectory: baseDirectory,
            LeaseStore: leaseStore,
            FileStore: fileStore,
            HostNodeId: hostNodeId,
            OnAuditEvent: RecordUnifiedAudit,
            AttachRuntimeHooks: AttachRuntimeHooks,
            OrgScope: OrgScope)
        {
            IsTurnActive = IsTurnActive,
            IsOwnershipLockHeld = IsOwnershipLockHeld,
            ResolveTurnLockAgent = resolveTurnLockAgent
        };
        Provider = AgentSandboxFactory.Create(ctx, plugins);
        TryStartEgressProxyEagerly();
        _reaperTask = Task.Run(RunIdleReaperLoopAsync);
    }

    public static AgentSandboxManager? TryCreate(
        SandboxBindingEntry? binding,
        string? baseDirectory,
        IAgentThreadStore threads,
        IFileStore? fileStore,
        string? hostNodeId = null,
        Action<SandboxAuditEvent>? onAudit = null,
        string? orgScope = null)
        => TryCreate(binding, baseDirectory, threads, fileStore, hostNodeId, onAudit, orgScope, null);

    public static AgentSandboxManager? TryCreate(
        SandboxBindingEntry? binding,
        string? baseDirectory,
        IAgentThreadStore threads,
        IFileStore? fileStore,
        string? hostNodeId,
        Action<SandboxAuditEvent>? onAudit,
        string? orgScope,
        Func<string, string>? resolveTurnLockAgent)
        => TryCreate(binding, baseDirectory, threads, fileStore, hostNodeId, onAudit, orgScope, resolveTurnLockAgent, null);

    public static AgentSandboxManager? TryCreate(
        SandboxBindingEntry? binding,
        string? baseDirectory,
        IAgentThreadStore threads,
        IFileStore? fileStore,
        string? hostNodeId,
        Action<SandboxAuditEvent>? onAudit,
        string? orgScope,
        Func<string, string>? resolveTurnLockAgent, RuntimeProviders? plugins)
    {
        if (binding is null) return null;
        var node = string.IsNullOrWhiteSpace(hostNodeId)
            ? (Environment.GetEnvironmentVariable("AORG_NODE_ID") ?? Environment.MachineName)
            : hostNodeId;
        var leaseStore = new ThreadBackedSandboxLeaseStore(threads, orgScope);
        return new AgentSandboxManager(binding, baseDirectory, leaseStore, fileStore, node, orgScope, onAudit, resolveTurnLockAgent, plugins);
    }

    private void RecordUnifiedAudit(SandboxAuditEvent ev)
    {
        _auditEvents.Enqueue(ev);
        while (_auditEvents.Count > MaxAuditEvents && _auditEvents.TryDequeue(out _)) { }
        _externalOnAudit?.Invoke(ev);
    }

    public IReadOnlyList<SandboxAuditEvent> GetAuditEvents(string? agentName = null, string? threadKey = null, int limit = 200)
        => _auditEvents
            .Where(e => (string.IsNullOrWhiteSpace(agentName) || string.Equals(e.AgentName, agentName, StringComparison.Ordinal))
                     && (string.IsNullOrWhiteSpace(threadKey) || string.Equals(e.ThreadKey, threadKey, StringComparison.Ordinal)))
            .TakeLast(Math.Clamp(limit, 1, MaxAuditEvents))
            .ToList();

    private static string TurnKey(string agentName, string threadKey) => $"{agentName}::{threadKey}";

    public void BeginTurn(string agentName, string threadKey)
        => _activeTurns.AddOrUpdate(TurnKey(agentName, threadKey), 1, (_, c) => c + 1);

    public void EndTurn(string agentName, string threadKey)
    {
        var k = TurnKey(agentName, threadKey);
        _activeTurns.AddOrUpdate(k, 0, (_, c) => Math.Max(0, c - 1));
    }

    public async Task EndTurnAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        try
        {
            var lease = await LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
            if (lease is not null && string.Equals(lease.State, "running", StringComparison.OrdinalIgnoreCase))
                await LeaseStore.SaveAsync(lease with { LastActiveUtc = DateTimeOffset.UtcNow }, ct).ConfigureAwait(false);
        }
        catch { /* best-effort activity persistence before releasing distributed turn lock */ }
        finally
        {
            EndTurn(agentName, threadKey);
        }
    }

    public bool IsTurnActive(string agentName, string threadKey)
        => _activeTurns.TryGetValue(TurnKey(agentName, threadKey), out var c) && c > 0;

    public bool IsOwnershipLockHeld(string agentName, string threadKey)
        => _heldLocks.Value?.Contains((LockNameOf(agentName), threadKey)) == true;

    /// <summary>The thread store's lock for a workspace. One named after an agent has the lock of that agent's turns.</summary>
    private string LockNameOf(string owner) => _resolveTurnLockAgent?.Invoke(owner) ?? owner;

    /// <summary>
    /// Marks that the current async flow already holds the distributed lock for <c>(owner, key)</c>
    /// (for example, an <see cref="AutoOrg.Runtime.Maf.OrgFabricEngine"/> turn holding its per-thread lock).
    /// </summary>
    public IDisposable MarkOwnershipLockHeld(string owner, string key)
        => MarkLocksHeld([(LockNameOf(owner), key)]);

    /// <summary>Marks that the current async flow already holds these locks of the thread store.</summary>
    public IDisposable MarkLocksHeld(IEnumerable<(string Name, string Key)> locks)
    {
        var prev = _heldLocks.Value;
        _heldLocks.Value = (prev ?? []).Union(locks);
        return new LockScope(this, prev);
    }

    /// <summary>The thread store locks that the current async flow holds.</summary>
    public IReadOnlyCollection<(string Name, string Key)> HeldLocks => _heldLocks.Value ?? [];

    /// <summary>
    /// Acquires the raw distributed workspace ownership lock for <c>(owner, key)</c> when backed by a
    /// <see cref="ThreadBackedSandboxLeaseStore"/>. Pair synchronously with <see cref="MarkOwnershipLockHeld"/>
    /// in the caller's execution context, or prefer <see cref="WithWorkspaceLockAsync{T}"/>.
    /// </summary>
    public async Task<IAsyncDisposable> AcquireDistributedLockAsync(string owner, string key, CancellationToken ct = default)
    {
        if (IsOwnershipLockHeld(owner, key))
            return NoopWorkspaceLock.Instance;
        if (LeaseStore is ThreadBackedSandboxLeaseStore threads)
        {
            return await threads.LockSandboxAsync(LockNameOf(owner), key, ct).ConfigureAwait(false);
        }
        return NoopWorkspaceLock.Instance;
    }

    /// <summary>
    /// Executes <paramref name="action"/> while holding the distributed workspace ownership lock for
    /// <c>(owner, key)</c> and flowing <see cref="IsOwnershipLockHeld"/> downward into the callback's async context.
    /// </summary>
    public async Task<T> WithWorkspaceLockAsync<T>(string owner, string key, Func<Task<T>> action, CancellationToken ct = default)
    {
        if (IsOwnershipLockHeld(owner, key))
            return await action().ConfigureAwait(false);

        await using var distLock = await AcquireDistributedLockAsync(owner, key, ct).ConfigureAwait(false);
        using var scope = MarkOwnershipLockHeld(owner, key);
        return await action().ConfigureAwait(false);
    }

    private sealed class LockScope(AgentSandboxManager mgr, ImmutableHashSet<(string Name, string Key)>? prev) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                mgr._heldLocks.Value = prev;
        }
    }

    private sealed class NoopWorkspaceLock : IAsyncDisposable
    {
        public static readonly NoopWorkspaceLock Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public SandboxProfileEntry? TryGetProfile(string profileName)
        => Binding.ProfileMap.TryGetValue(profileName, out var p) ? p : null;

    public async Task<SandboxAcquireResult> AcquireAsync(string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct = default)
    {
        var result = await Provider.AcquireAsync(agentName, threadKey, profile, ct).ConfigureAwait(false);
        if (profile.Credentials is { Count: > 0 })
        {
            IAgentSandbox wrapped = result.Sandbox is IInteractiveExecSandbox interactive
                ? new SecretScrubbingInteractiveSandbox(interactive, profile)
                : new SecretScrubbingSandbox(result.Sandbox, profile);
            return result with { Sandbox = wrapped };
        }
        return result;
    }

    public Task<SandboxLeaseRef?> SnapshotAsync(string agentName, string threadKey, CancellationToken ct = default)
        => Provider.SnapshotAsync(agentName, threadKey, ct);

    public Task<bool> DestroyAsync(string agentName, string threadKey, bool purgeWorkspace = false, CancellationToken ct = default)
        => Provider.DestroyAsync(agentName, threadKey, purgeWorkspace, ct);

    public async Task<int> ReapIdleAsync(CancellationToken ct = default)
    {
        var ttl = TimeSpan.FromMinutes(Binding.IdleTtlMinutes);
        if (Provider.BackendName == "docker")
            return await Provider.ReapIdleAsync(ttl, Binding.SnapshotOnIdle, ct).ConfigureAwait(false);

        var leases = await Provider.ListLeasesAsync(null, ct).ConfigureAwait(false);
        // Skip provider work only when every known sandbox belongs to an active turn.
        if (leases.Count > 0 && leases.All(l => IsTurnActive(l.AgentName, l.ThreadKey)))
            return 0;
        return await Provider.ReapIdleAsync(ttl, Binding.SnapshotOnIdle, ct).ConfigureAwait(false);
    }

    private async Task RunIdleReaperLoopAsync()
    {
        var period = TimeSpan.FromSeconds(Math.Clamp(Binding.IdleTtlMinutes * 15.0, 5.0, 60.0));
        using var timer = new PeriodicTimer(period);
        try
        {
            do
            {
                try { await ReapIdleAsync(_reaperCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (_reaperCts.IsCancellationRequested) { break; }
                catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"Sandbox reaping failed: {ex.Message}"); }
            }
            while (await timer.WaitForNextTickAsync(_reaperCts.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) { }
    }

    private SandboxRuntimeHooks? AttachRuntimeHooks(SandboxProfileEntry profile, string agentName, string threadKey)
    {
        bool needsProxy = string.Equals(profile.Egress, "proxy_only", StringComparison.OrdinalIgnoreCase)
                          || (profile.Credentials is { Count: > 0 });
        bool needsIdentity = profile.CloudIdentity is not null
                             && (!string.IsNullOrWhiteSpace(profile.CloudIdentity.AwsRoleArn)
                                 || !string.IsNullOrWhiteSpace(profile.CloudIdentity.AzureManagedIdentityClientId)
                                 || !string.IsNullOrWhiteSpace(profile.CloudIdentity.GcpServiceAccount));
        if (!needsProxy && !needsIdentity) return null;

        var backend = Binding.Backend.Trim().ToLowerInvariant();
        bool isContainerBackend = backend is "docker" or "oci";
        bool isCloudBackend = backend is "k8s_agent_sandbox" or "aca_sandbox" or "daytona" or "e2b";
        var customProxyHost = Binding.Options?.GetValueOrDefault("proxy_host")?.Trim();
        var proxyPublicUrl = Binding.Options?.GetValueOrDefault("proxy_public_url")?.Trim();
        var externalProxyUrl = Binding.Options?.GetValueOrDefault("external_proxy_url")?.Trim();
        int proxyPort = 0;
        if (Binding.Options?.TryGetValue("proxy_port", out var rawProxyPort) == true
            && int.TryParse(rawProxyPort, out var parsedProxyPort)
            && parsedProxyPort is >= 1 and <= 65535)
            proxyPort = parsedProxyPort;

        bool hasBuiltInRemoteEndpoint = !string.IsNullOrWhiteSpace(proxyPublicUrl)
            || !string.IsNullOrWhiteSpace(customProxyHost)
            || proxyPort > 0;
        bool extProxyHasUserInfo = CloudSandboxHelpers.HasUrlUserInfo(externalProxyUrl);
        bool useStandaloneExternalProxy = !string.IsNullOrWhiteSpace(externalProxyUrl)
            && string.IsNullOrWhiteSpace(proxyPublicUrl)
            && (extProxyHasUserInfo || !hasBuiltInRemoteEndpoint);
        string? effectivePublicProxyBase = !string.IsNullOrWhiteSpace(proxyPublicUrl)
            ? proxyPublicUrl
            : (!useStandaloneExternalProxy && !string.IsNullOrWhiteSpace(externalProxyUrl) ? externalProxyUrl : null);
        string effectivePublicProxyOption = !string.IsNullOrWhiteSpace(proxyPublicUrl)
            ? "proxy_public_url"
            : "external_proxy_url";

        string? effectiveProxyHostForBypass = customProxyHost;
        if (!string.IsNullOrWhiteSpace(effectivePublicProxyBase))
            effectiveProxyHostForBypass = CloudSandboxHelpers.ParseHttpProxyUri(effectivePublicProxyBase, effectivePublicProxyOption).Host.Trim('[', ']');

        var bindAddr = (isContainerBackend || hasBuiltInRemoteEndpoint) ? IPAddress.Any : IPAddress.Loopback;
        var containerHost = !string.IsNullOrWhiteSpace(customProxyHost)
            ? customProxyHost
            : (isContainerBackend ? "host.docker.internal" : "127.0.0.1");

        string? proxyToken = null;
        string? identityToken = null;
        string? proxyCaPem = null;
        var containerEnv = new Dictionary<string, string>(StringComparer.Ordinal);
        var hostEnv = new Dictionary<string, string>(StringComparer.Ordinal);
        bool hasReachableGateway = false;

        if (needsProxy)
        {
            bool startBuiltInProxy = !useStandaloneExternalProxy
                || ((profile.Credentials is { Count: > 0 })
                    && (!isCloudBackend || !string.IsNullOrWhiteSpace(proxyPublicUrl) || !string.IsNullOrWhiteSpace(customProxyHost)));

            if (startBuiltInProxy)
            {
                var proxy = EnsureEgressProxy(bindAddr, proxyPort);
                proxyToken = proxy.RegisterLease(agentName, threadKey, profile);
                var cUrl = !string.IsNullOrWhiteSpace(effectivePublicProxyBase)
                    ? CloudSandboxHelpers.BuildAuthenticatedProxyUrl(effectivePublicProxyBase, proxyToken, effectivePublicProxyOption)
                    : proxy.BuildProxyUrl(proxyToken, containerHost);
                var hUrl = proxy.BuildProxyUrl(proxyToken, "127.0.0.1");

                if (!useStandaloneExternalProxy)
                {
                    containerEnv["HTTP_PROXY"] = cUrl;
                    containerEnv["HTTPS_PROXY"] = cUrl;
                    containerEnv["http_proxy"] = cUrl;
                    containerEnv["https_proxy"] = cUrl;
                    hostEnv["HTTP_PROXY"] = hUrl;
                    hostEnv["HTTPS_PROXY"] = hUrl;
                    hostEnv["http_proxy"] = hUrl;
                    hostEnv["https_proxy"] = hUrl;
                }

                // Export zero-secret HTTPS credential gateway endpoints for every configured credential rule.
                if (profile.Credentials is { Count: > 0 })
                {
                    hasReachableGateway = true;
                    containerEnv["AORG_CRED_GATEWAY_TOKEN"] = proxyToken;
                    hostEnv["AORG_CRED_GATEWAY_TOKEN"] = proxyToken;
                    foreach (var rule in profile.Credentials)
                    {
                        var keySuffix = new string(rule.Name.Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToUpperInvariant(c) : '_').ToArray());
                        containerEnv[$"AORG_CRED_GATEWAY_{keySuffix}"] = !string.IsNullOrWhiteSpace(effectivePublicProxyBase)
                            ? CloudSandboxHelpers.BuildGatewayUrlFromBase(effectivePublicProxyBase, rule.Name, effectivePublicProxyOption)
                            : proxy.BuildGatewayUrl(rule.Name, containerHost);
                        hostEnv[$"AORG_CRED_GATEWAY_{keySuffix}"] = proxy.BuildGatewayUrl(rule.Name, "127.0.0.1");
                    }
                }

                if ((!useStandaloneExternalProxy || (hasReachableGateway && proxy.ProxyTlsEnabled))
                    && !string.IsNullOrWhiteSpace(proxy.CaCertificatePem))
                {
                    if (backend == "aca_sandbox")
                        throw new SandboxException(SandboxErrorCode.ProviderError,
                            "Cloud sandbox backend 'aca_sandbox' cannot provision host proxy CA bundles into ACA sessions. " +
                            "Disable proxy_tls / proxy_tls_intercept for aca_sandbox, or terminate TLS externally via proxy_public_url with a publicly trusted certificate.");
                    proxyCaPem = proxy.CaCertificatePem;
                    CloudSandboxHelpers.PopulateProxyCaEnv(
                        containerEnv,
                        CloudSandboxHelpers.ContainerProxyCaPath,
                        CloudSandboxHelpers.ContainerProxyCaBundlePath,
                        CloudSandboxHelpers.ContainerProxyCurlHomePath);
                    var (hostCaPath, hostBundlePath, hostCurlHome) = EnsureHostCaBundleFiles(proxyCaPem);
                    CloudSandboxHelpers.PopulateProxyCaEnv(hostEnv, hostCaPath, hostBundlePath, hostCurlHome);
                }
            }
        }

        if (needsIdentity && profile.CloudIdentity is { } idCfg)
        {
            int identityPort = 0;
            if (Binding.Options?.TryGetValue("identity_port", out var rawIdPort) == true
                && int.TryParse(rawIdPort, out var parsedIdPort)
                && parsedIdPort is >= 1 and <= 65535)
                identityPort = parsedIdPort;
            var broker = EnsureIdentityBroker(bindAddr, identityPort);
            identityToken = broker.RegisterLease(agentName, threadKey, idCfg);
            foreach (var (k, v) in broker.BuildSandboxEnv(identityToken, idCfg, containerHost))
                containerEnv[k] = v;
            foreach (var (k, v) in broker.BuildSandboxEnv(identityToken, idCfg, "127.0.0.1"))
                hostEnv[k] = v;
        }

        if (needsIdentity || hasReachableGateway)
        {
            // Ensure local host identity broker and HTTPS credential gateway bypass HTTP_PROXY / HTTPS_PROXY.
            var existingNoProxy = profile.Env?.GetValueOrDefault("NO_PROXY") ?? profile.Env?.GetValueOrDefault("no_proxy") ?? "";
            var defaultBypass = string.IsNullOrWhiteSpace(effectiveProxyHostForBypass)
                ? "127.0.0.1,localhost,host.docker.internal"
                : $"127.0.0.1,localhost,host.docker.internal,{effectiveProxyHostForBypass}";
            var bypass = string.IsNullOrWhiteSpace(existingNoProxy)
                ? defaultBypass
                : $"{existingNoProxy},{defaultBypass}";
            containerEnv["NO_PROXY"] = bypass;
            containerEnv["no_proxy"] = bypass;
            hostEnv["NO_PROXY"] = bypass;
            hostEnv["no_proxy"] = bypass;
        }

        var leaseTok = proxyToken ?? identityToken ?? "";
        void Revoke()
        {
            if (proxyToken is not null) EgressProxy?.RevokeLease(proxyToken);
            if (identityToken is not null) IdentityBroker?.RevokeLease(identityToken);
        }
        return new SandboxRuntimeHooks(leaseTok, containerEnv, hostEnv, Revoke, proxyCaPem);
    }

    private (string CaCertPath, string CaBundlePath, string CurlHomePath) EnsureHostCaBundleFiles(string caPem)
    {
        lock (_servicesLock)
        {
            if (_hostCaCertPath is not null && _hostCaBundlePath is not null && _hostCaTempDir is not null
                && File.Exists(_hostCaCertPath) && File.Exists(_hostCaBundlePath))
                return (_hostCaCertPath, _hostCaBundlePath, _hostCaTempDir);
            var (dir, caPath, bundlePath, curlHome) = ProxyCertificateAuthority.WriteHostCaBundleFiles(caPem);
            _hostCaTempDir = dir;
            _hostCaCertPath = caPath;
            _hostCaBundlePath = bundlePath;
            return (caPath, bundlePath, curlHome);
        }
    }

    private SandboxEgressProxy EnsureEgressProxy(IPAddress bindAddress, int port = 0)
    {
        if (EgressProxy is not null) return EgressProxy;
        lock (_servicesLock)
        {
            if (EgressProxy is not null) return EgressProxy;

            var opts = Binding.Options;
            bool proxyTls = opts is not null
                && opts.TryGetValue("proxy_tls", out var rawTls)
                && string.Equals(rawTls.Trim(), "true", StringComparison.OrdinalIgnoreCase);
            var interceptMode = ProxyCertificateAuthority.ParseInterceptMode(opts?.GetValueOrDefault("proxy_tls_intercept"));

            var caCertOpt = opts?.GetValueOrDefault("proxy_ca_cert")?.Trim();
            var caKeyOpt = opts?.GetValueOrDefault("proxy_ca_key")?.Trim();
            if (!string.IsNullOrEmpty(caCertOpt) != !string.IsNullOrEmpty(caKeyOpt))
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    "Both [sandboxes].proxy_ca_cert and [sandboxes].proxy_ca_key must be configured together.");

            ProxyCertificateAuthority? ca = null;
            if ((proxyTls || interceptMode != ProxyTlsInterceptMode.Off)
                && !string.IsNullOrEmpty(caCertOpt) && !string.IsNullOrEmpty(caKeyOpt))
            {
                var certFull = SandboxConventions.ResolvePath(caCertOpt, _baseDirectory);
                var keyFull = SandboxConventions.ResolvePath(caKeyOpt, _baseDirectory);
                ca = ProxyCertificateAuthority.LoadFromPemFiles(certFull, keyFull);
            }

            var extraSans = new List<string>();
            if (opts?.GetValueOrDefault("proxy_host")?.Trim() is { Length: > 0 } ph)
                extraSans.Add(ph);
            if (opts?.GetValueOrDefault("proxy_public_url")?.Trim() is { Length: > 0 } ppu)
                extraSans.Add(CloudSandboxHelpers.ParseHttpProxyUri(ppu, "proxy_public_url").Host);
            if (opts?.GetValueOrDefault("external_proxy_url")?.Trim() is { Length: > 0 } epu
                && !CloudSandboxHelpers.HasUrlUserInfo(epu))
            {
                var hasProxyPort = opts.TryGetValue("proxy_port", out var rawPort)
                    && int.TryParse(rawPort, out var parsedPort)
                    && parsedPort is >= 1 and <= 65535;
                if (hasProxyPort || !string.IsNullOrWhiteSpace(opts.GetValueOrDefault("proxy_host")))
                    extraSans.Add(CloudSandboxHelpers.ParseHttpProxyUri(epu, "external_proxy_url").Host);
            }
            if (opts?.GetValueOrDefault("proxy_tls_sans")?.Trim() is { Length: > 0 } rawSans)
            {
                foreach (var s in rawSans.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    extraSans.Add(s);
            }

            try
            {
                EgressProxy = new SandboxEgressProxy(
                    bindAddress,
                    port,
                    RecordUnifiedAudit,
                    proxyTls: proxyTls,
                    tlsIntercept: interceptMode,
                    certificateAuthority: ca,
                    proxyTlsSans: extraSans,
                    signingSecret: ResolveProxySigningSecret(),
                    resolveProfile: TryGetProfile);
                _loadedProxyCa = ca;
                if (port > 0)
                {
                    _ownedFixedProxyPort = port;
                    _activeFixedProxyPorts.AddOrUpdate(port, 1, (_, c) => c + 1);
                }
                _deferredEagerProxy = null;
            }
            catch
            {
                ca?.Dispose();
                throw;
            }
            return EgressProxy;
        }
    }

    /// <summary>
    /// Completes deferred eager startup of a fixed-port <see cref="SandboxEgressProxy"/>
    /// after a prior in-process manager holding the same port has been disposed (for example
    /// during a control-plane org remount).
    /// </summary>
    public void EnsureEgressProxyStarted()
    {
        var pending = _deferredEagerProxy;
        if (EgressProxy is not null || pending is null)
            return;
        EnsureEgressProxy(pending.Value.BindAddress, pending.Value.Port);
    }

    private void TryStartEgressProxyEagerly()
    {
        var externalProxyUrl = Binding.Options?.GetValueOrDefault("external_proxy_url")?.Trim();
        var hasExternalProxy = !string.IsNullOrWhiteSpace(externalProxyUrl);
        int proxyPort = ResolveConfiguredProxyPort();
        var customProxyHost = Binding.Options?.GetValueOrDefault("proxy_host")?.Trim();
        bool anyProfileNeedsProxy = Binding.ProfileMap.Values.Any(ProfileNeedsProxy);
        bool anyProfileHasCredentials = Binding.ProfileMap.Values.Any(p => p.Credentials is { Count: > 0 });

        bool shouldStart = (!hasExternalProxy && proxyPort > 0)
            || (!hasExternalProxy && !string.IsNullOrWhiteSpace(customProxyHost) && anyProfileNeedsProxy)
            || (hasExternalProxy && proxyPort > 0 && anyProfileHasCredentials);
        if (!shouldStart)
            return;

        bool isContainerBackend = Binding.Backend.Trim().ToLowerInvariant() is "docker" or "oci";
        var bindAddr = (isContainerBackend || !string.IsNullOrWhiteSpace(customProxyHost))
            ? IPAddress.Any
            : IPAddress.Loopback;
        try
        {
            EnsureEgressProxy(bindAddr, proxyPort);
        }
        catch (System.Net.Sockets.SocketException ex) when (
            proxyPort > 0
            && ex.SocketErrorCode == System.Net.Sockets.SocketError.AddressAlreadyInUse
            && _activeFixedProxyPorts.TryGetValue(proxyPort, out var count) && count > 0)
        {
            _deferredEagerProxy = (bindAddr, proxyPort);
        }
    }

    private int ResolveConfiguredProxyPort()
    {
        if (Binding.Options?.TryGetValue("proxy_port", out var rawProxyPort) == true
            && int.TryParse(rawProxyPort, out var parsedProxyPort)
            && parsedProxyPort is >= 1 and <= 65535)
            return parsedProxyPort;
        return 0;
    }

    private string? ResolveProxySigningSecret()
    {
        var explicitSecret = Binding.Options?.GetValueOrDefault("proxy_signing_secret")?.Trim();
        if (!string.IsNullOrWhiteSpace(explicitSecret))
            return explicitSecret;
        var clusterSecret = Environment.GetEnvironmentVariable("AORG_CLUSTER_SECRET")?.Trim();
        return string.IsNullOrWhiteSpace(clusterSecret) ? null : clusterSecret;
    }

    private static bool ProfileNeedsProxy(SandboxProfileEntry profile)
        => string.Equals(profile.Egress, "proxy_only", StringComparison.OrdinalIgnoreCase)
           || (profile.Credentials is { Count: > 0 });

    private class SecretScrubbingSandbox(IAgentSandbox inner, SandboxProfileEntry profile) : IAgentSandbox
    {
        protected SandboxProfileEntry Profile => profile;
        public string AgentName => inner.AgentName;
        public string ThreadKey => inner.ThreadKey;
        public string ProfileName => inner.ProfileName;
        public string Backend => inner.Backend;
        public string SandboxId => inner.SandboxId;
        public string Workdir => inner.Workdir;
        public SandboxLeaseRef CurrentLease => inner.CurrentLease;

        public async Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
        {
            var sanitized = request with { ExtraEnv = StripSecretEnvKeys(request.ExtraEnv, Profile) };
            var res = await inner.ExecAsync(sanitized, ct).ConfigureAwait(false);
            return SandboxSecretScrubber.ScrubExecResult(res, Profile);
        }

        public Task<IReadOnlyList<SandboxFileEntry>> ListFilesAsync(string relativePath = ".", CancellationToken ct = default)
            => inner.ListFilesAsync(relativePath, ct);

        public Task<byte[]> ReadFileBytesAsync(string relativePath, long maxBytes = 10 * 1024 * 1024, CancellationToken ct = default)
            => inner.ReadFileBytesAsync(relativePath, maxBytes, ct);

        public Task<string> ReadFileTextAsync(string relativePath, long maxBytes = 2 * 1024 * 1024, CancellationToken ct = default)
            => inner.ReadFileTextAsync(relativePath, maxBytes, ct);

        public Task WriteFileBytesAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
            => inner.WriteFileBytesAsync(relativePath, bytes, ct);

        public Task WriteFileTextAsync(string relativePath, string content, CancellationToken ct = default)
            => inner.WriteFileTextAsync(relativePath, content, ct);

        protected static IReadOnlyDictionary<string, string>? StripSecretEnvKeys(
            IReadOnlyDictionary<string, string>? extraEnv,
            SandboxProfileEntry profile)
        {
            if (extraEnv is not { Count: > 0 } || profile.Credentials is not { Count: > 0 })
                return extraEnv;
            var secretKeys = new HashSet<string>(
                profile.Credentials.Where(c => !string.IsNullOrWhiteSpace(c.SecretEnv)).Select(c => c.SecretEnv!),
                StringComparer.Ordinal);
            if (secretKeys.Count == 0) return extraEnv;
            var filtered = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in extraEnv)
                if (!secretKeys.Contains(k))
                    filtered[k] = v;
            return filtered;
        }

        public Task<bool> EditFileAsync(string relativePath, string oldText, string newText, CancellationToken ct = default)
            => inner.EditFileAsync(relativePath, oldText, newText, ct);

        public Task<bool> DeleteFileAsync(string relativePath, CancellationToken ct = default)
            => inner.DeleteFileAsync(relativePath, ct);

        public Task<byte[]> ExportWorkspaceTarGzAsync(CancellationToken ct = default)
            => inner.ExportWorkspaceTarGzAsync(ct);

        public Task ImportWorkspaceTarGzAsync(ReadOnlyMemory<byte> tarGzBytes, CancellationToken ct = default)
            => inner.ImportWorkspaceTarGzAsync(tarGzBytes, ct);

        public Task<SandboxLeaseRef> SnapshotAsync(CancellationToken ct = default)
            => inner.SnapshotAsync(ct);

        public Task DestroyAsync(bool purgeWorkspace = false, CancellationToken ct = default)
            => inner.DestroyAsync(purgeWorkspace, ct);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class SecretScrubbingInteractiveSandbox(IInteractiveExecSandbox inner, SandboxProfileEntry profile)
        : SecretScrubbingSandbox(inner, profile), IInteractiveExecSandbox
    {
        public async Task<ISandboxProcess> StartProcessAsync(SandboxProcessRequest request, CancellationToken ct = default)
        {
            var sanitized = request with { ExtraEnv = StripSecretEnvKeys(request.ExtraEnv, Profile) };
            var proc = await inner.StartProcessAsync(sanitized, ct).ConfigureAwait(false);
            return new SecretScrubbingProcess(proc, Profile);
        }
    }

    private sealed class SecretScrubbingProcess(ISandboxProcess inner, SandboxProfileEntry profile) : ISandboxProcess
    {
        public bool HasExited => inner.HasExited;

        public Task WriteLineAsync(string line, CancellationToken ct = default)
            => inner.WriteLineAsync(line, ct);

        public async Task<string?> ReadLineAsync(CancellationToken ct = default)
        {
            var line = await inner.ReadLineAsync(ct).ConfigureAwait(false);
            return line is null ? null : SandboxSecretScrubber.ScrubJsonLine(line, profile);
        }

        public Task KillAsync(CancellationToken ct = default) => inner.KillAsync(ct);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private SandboxIdentityBroker EnsureIdentityBroker(IPAddress bindAddress, int port = 0)
    {
        if (IdentityBroker is not null) return IdentityBroker;
        lock (_servicesLock)
        {
            IdentityBroker ??= new SandboxIdentityBroker(bindAddress, port, onAudit: RecordUnifiedAudit);
            return IdentityBroker;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _reaperCts.Cancel();
        try { await _reaperTask.ConfigureAwait(false); } catch { }
        _reaperCts.Dispose();
        await Provider.DisposeAsync().ConfigureAwait(false);
        if (EgressProxy is not null) await EgressProxy.DisposeAsync().ConfigureAwait(false);
        var ownedPort = Interlocked.Exchange(ref _ownedFixedProxyPort, 0);
        if (ownedPort > 0)
        {
            _activeFixedProxyPorts.AddOrUpdate(ownedPort, 0, (_, c) => Math.Max(0, c - 1));
            if (_activeFixedProxyPorts.TryGetValue(ownedPort, out var remaining) && remaining <= 0)
                _activeFixedProxyPorts.TryRemove(new KeyValuePair<int, int>(ownedPort, remaining));
        }
        if (_loadedProxyCa is not null) { try { _loadedProxyCa.Dispose(); } catch { } }
        if (IdentityBroker is not null) await IdentityBroker.DisposeAsync().ConfigureAwait(false);
        if (_hostCaTempDir is not null)
        {
            try { if (Directory.Exists(_hostCaTempDir)) Directory.Delete(_hostCaTempDir, recursive: true); } catch { }
        }
    }
}
