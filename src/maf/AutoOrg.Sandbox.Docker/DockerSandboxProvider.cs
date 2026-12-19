using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Docker.DotNet;
using Docker.DotNet.Models;
using Docker.DotNet.X509;

namespace AutoOrg.Sandbox.Docker;

/// <summary>
/// Registers the official <c>Docker.DotNet</c>-backed sandbox provider (<c>docker</c> / <c>oci</c>)
/// with <see cref="AgentSandboxFactory"/>.
/// </summary>
public static class DockerSandboxProviders
{
    public static void Register()
    {
        AgentSandboxFactory.Register("docker", ctx => new DockerSandboxProvider(ctx));
        AgentSandboxFactory.Register("oci", ctx => new DockerSandboxProvider(ctx));
    }
}

/// <summary>
/// Cross-OS portable OCI container sandbox provider powered by the official <c>Docker.DotNet</c> SDK
/// over <c>/var/run/docker.sock</c> (Linux/macOS), Windows named pipe (<c>npipe://./pipe/docker_engine</c>),
/// or <c>DOCKER_HOST</c> / <c>[sandboxes].docker_host</c> — no <c>docker</c> CLI required.
/// </summary>
public sealed class DockerSandboxProvider : IAgentSandboxProvider
{
    private readonly SandboxProviderContext _ctx;
    private readonly IDockerClient _docker;
    private readonly bool _ownsClient;
    private readonly bool _isRemoteHost;
    private readonly List<IDisposable> _ownedResources = [];
    private readonly string _endpointDescription;
    private readonly ConcurrentDictionary<string, DockerSandbox> _active = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sandboxLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _profileBuildLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<SandboxAuditEvent> _audit = new();
    private const int MaxAuditEvents = 1000;
    private const string InternalNetworkName = "aorg-sbx-internal";

    public string BackendName => "docker";
    public string BackendDescription => $"docker ({_endpointDescription})";

    public DockerSandboxProvider(SandboxProviderContext ctx)
    {
        _ctx = ctx;
        try
        {
            var uri = ResolveEndpointUri(ctx.Binding.Options);
            _isRemoteHost = IsRemoteDockerHost(uri);
            _endpointDescription = uri.ToString().TrimEnd('/');
            var tlsCreds = BuildTlsCredentials(uri, ctx.Binding.Options, _ownedResources, ctx.BaseDirectory);
            // Disable Docker.DotNet's 100s default HttpClient timeout so per-operation CTS deadlines (up to 600s) control timeouts cleanly.
            _docker = new DockerClientConfiguration(uri, credentials: tlsCreds, defaultTimeout: Timeout.InfiniteTimeSpan).CreateClient();
            _ownsClient = true;
        }
        catch
        {
            foreach (var res in _ownedResources)
            {
                try { res.Dispose(); } catch { }
            }
            _ownedResources.Clear();
            throw;
        }
    }

    internal static bool IsRemoteDockerHost(Uri endpoint)
        => !string.Equals(endpoint.Scheme, "unix", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(endpoint.Scheme, "npipe", StringComparison.OrdinalIgnoreCase);

    internal static bool? TryParseBoolOption(
        IReadOnlyDictionary<string, string>? options,
        string optionKey,
        string? envVarName = null)
    {
        var raw = options?.GetValueOrDefault(optionKey)?.Trim();
        if (!string.IsNullOrEmpty(raw))
        {
            if (string.Equals(raw, "1", StringComparison.Ordinal) || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(raw, "0", StringComparison.Ordinal) || string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase))
                return false;
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"[sandboxes].{optionKey} must be true/false or 1/0 (got '{raw}').");
        }

        if (!string.IsNullOrEmpty(envVarName))
        {
            var envVal = Environment.GetEnvironmentVariable(envVarName)?.Trim();
            if (!string.IsNullOrEmpty(envVal))
            {
                if (string.Equals(envVal, "1", StringComparison.Ordinal) || string.Equals(envVal, "true", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (string.Equals(envVal, "0", StringComparison.Ordinal) || string.Equals(envVal, "false", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }
        return null;
    }

    private static string? ResolveOptionalPath(IReadOnlyDictionary<string, string>? options, string key, string? baseDirectory)
    {
        var raw = options?.GetValueOrDefault(key)?.Trim();
        return string.IsNullOrEmpty(raw) ? null : SandboxConventions.ResolvePath(raw, baseDirectory);
    }

    private sealed class TlsValidationCredentials(RemoteCertificateValidationCallback callback) : Credentials
    {
        public override bool IsTlsCredentials() => true;

        public override HttpMessageHandler GetHandler(HttpMessageHandler innerHandler)
        {
            if (innerHandler is Microsoft.Net.Http.Client.ManagedHandler managed)
                managed.ServerCertificateValidationCallback = callback;
            return innerHandler;
        }
    }

    internal static Credentials? BuildTlsCredentials(
        Uri endpoint,
        IReadOnlyDictionary<string, string>? options,
        List<IDisposable>? ownedResources = null,
        string? baseDirectory = null)
    {
        if (!string.Equals(endpoint.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            return null;

        var tlsVerifyOpt = TryParseBoolOption(options, "docker_tls_verify", "DOCKER_TLS_VERIFY");
        var verifyServer = tlsVerifyOpt ?? true;

        var explicitCa = ResolveOptionalPath(options, "docker_ca_cert", baseDirectory);
        if (!string.IsNullOrEmpty(explicitCa) && !File.Exists(explicitCa))
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Configured [sandboxes].docker_ca_cert file does not exist: '{explicitCa}'.");

        var explicitClientCert = ResolveOptionalPath(options, "docker_client_cert", baseDirectory);
        if (!string.IsNullOrEmpty(explicitClientCert) && !File.Exists(explicitClientCert))
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Configured [sandboxes].docker_client_cert file does not exist: '{explicitClientCert}'.");

        var explicitClientKey = ResolveOptionalPath(options, "docker_client_key", baseDirectory);
        if (!string.IsNullOrEmpty(explicitClientKey) && !File.Exists(explicitClientKey))
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Configured [sandboxes].docker_client_key file does not exist: '{explicitClientKey}'.");

        bool hasExplicitCertFiles = !string.IsNullOrEmpty(explicitCa)
            || !string.IsNullOrEmpty(explicitClientCert)
            || !string.IsNullOrEmpty(explicitClientKey);

        var explicitCertDir = ResolveOptionalPath(options, "docker_cert_path", baseDirectory);
        if (!string.IsNullOrEmpty(explicitCertDir) && !Directory.Exists(explicitCertDir))
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Configured [sandboxes].docker_cert_path directory does not exist: '{explicitCertDir}'.");

        bool certDirExplicit = !string.IsNullOrEmpty(explicitCertDir);
        var certDir = explicitCertDir;
        if (string.IsNullOrEmpty(certDir) && !hasExplicitCertFiles)
        {
            var envCertDir = Environment.GetEnvironmentVariable("DOCKER_CERT_PATH")?.Trim();
            if (!string.IsNullOrEmpty(envCertDir))
            {
                if (!Directory.Exists(envCertDir))
                    throw new SandboxException(SandboxErrorCode.ProviderError,
                        $"Configured DOCKER_CERT_PATH directory does not exist: '{envCertDir}'.");
                certDir = envCertDir;
                certDirExplicit = true;
            }
        }
        if (string.IsNullOrEmpty(certDir) && !hasExplicitCertFiles && verifyServer)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                var fallback = Path.Combine(home, ".docker");
                if (Directory.Exists(fallback)) certDir = fallback;
            }
        }

        string? caPath = explicitCa;
        if (string.IsNullOrEmpty(caPath) && !string.IsNullOrEmpty(certDir))
        {
            var candidate = Path.Combine(certDir, "ca.pem");
            if (File.Exists(candidate)) caPath = candidate;
        }

        string? certPath = explicitClientCert;
        if (string.IsNullOrEmpty(certPath) && !string.IsNullOrEmpty(certDir))
        {
            var candidate = Path.Combine(certDir, "cert.pem");
            if (File.Exists(candidate)) certPath = candidate;
        }

        string? keyPath = explicitClientKey;
        if (string.IsNullOrEmpty(keyPath) && !string.IsNullOrEmpty(certDir))
        {
            var candidate = Path.Combine(certDir, "key.pem");
            if (File.Exists(candidate)) keyPath = candidate;
        }

        if (!string.IsNullOrEmpty(certPath) != !string.IsNullOrEmpty(keyPath))
        {
            if (certDirExplicit || !string.IsNullOrEmpty(explicitClientCert) || !string.IsNullOrEmpty(explicitClientKey))
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    "Both docker_client_cert (cert.pem) and docker_client_key (key.pem) must be provided together for Docker mTLS.");
            certPath = null;
            keyPath = null;
        }

        X509Certificate2? clientCert = null;
        if (!string.IsNullOrEmpty(certPath) && !string.IsNullOrEmpty(keyPath))
        {
            var pemCert = X509Certificate2.CreateFromPemFile(certPath, keyPath);
            if (OperatingSystem.IsWindows())
            {
                clientCert = X509CertificateLoader.LoadPkcs12(pemCert.Export(X509ContentType.Pkcs12), null);
                pemCert.Dispose();
            }
            else
            {
                clientCert = pemCert;
            }
            ownedResources?.Add(clientCert);
        }

        X509Certificate2Collection? caRoots = null;
        if (verifyServer && !string.IsNullOrEmpty(caPath))
        {
            caRoots = new X509Certificate2Collection();
            caRoots.ImportFromPemFile(caPath);
            foreach (var root in caRoots) ownedResources?.Add(root);
        }

        RemoteCertificateValidationCallback? serverCallback = null;
        if (!verifyServer)
        {
            serverCallback = (_, _, _, _) => true;
        }
        else if (caRoots is { Count: > 0 })
        {
            var roots = caRoots;
            serverCallback = (_, certificate, _, sslPolicyErrors) =>
            {
                if (sslPolicyErrors == SslPolicyErrors.None) return true;
                if ((sslPolicyErrors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
                if (certificate is null) return false;
                using var serverCert = new X509Certificate2(certificate);
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.AddRange(roots);
                chain.ChainPolicy.DisableCertificateDownloads = true;
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                return chain.Build(serverCert);
            };
        }

        if (clientCert is not null)
        {
            var creds = new CertificateCredentials(clientCert);
            if (serverCallback is not null)
                creds.ServerCertificateValidationCallback = serverCallback;
            ownedResources?.Add(creds);
            return creds;
        }

        if (serverCallback is not null)
        {
            var creds = new TlsValidationCredentials(serverCallback);
            ownedResources?.Add(creds);
            return creds;
        }

        return null;
    }

    internal DockerSandboxProvider(SandboxProviderContext ctx, IDockerClient client, string endpointDescription = "injected", bool isRemoteHost = false)
    {
        _ctx = ctx;
        _docker = client;
        _ownsClient = false;
        _isRemoteHost = isRemoteHost;
        _endpointDescription = endpointDescription;
    }

    internal static Uri ResolveEndpointUri(IReadOnlyDictionary<string, string>? options)
    {
        var configured = options?.GetValueOrDefault("docker_host")?.Trim();
        if (string.IsNullOrEmpty(configured))
            configured = options?.GetValueOrDefault("socket_path")?.Trim();
        if (string.IsNullOrEmpty(configured))
            configured = Environment.GetEnvironmentVariable("DOCKER_HOST")?.Trim();

        if (string.IsNullOrEmpty(configured))
        {
            if (OperatingSystem.IsWindows())
                return new Uri("npipe://./pipe/docker_engine");

            if (File.Exists("/var/run/docker.sock"))
                return new Uri("unix:///var/run/docker.sock");

            if (OperatingSystem.IsMacOS())
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(home))
                {
                    string[] macCandidates =
                    [
                        Path.Combine(home, ".docker", "run", "docker.sock"),
                        Path.Combine(home, ".orbstack", "run", "docker.sock")
                    ];
                    foreach (var c in macCandidates)
                        if (File.Exists(c)) return new Uri($"unix://{c}");
                }
            }
            return new Uri("unix:///var/run/docker.sock");
        }

        if (configured.StartsWith('/'))
            return new Uri($"unix://{configured}");

        if (configured.StartsWith("npipe:////./pipe/", StringComparison.OrdinalIgnoreCase))
            return new Uri("npipe://./pipe/" + configured["npipe:////./pipe/".Length..]);

        if (configured.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase))
            return new Uri("npipe://./pipe/" + configured[@"\\.\pipe\".Length..]);

        if (configured.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Docker.DotNet does not support 'ssh://' endpoints directly ('{configured}'). " +
                "For remote Docker hosts in .NET, expose the daemon over TLS ('https://host:2376' or 'tcp://host:2376' with docker_tls_verify = true and mTLS certs), " +
                "or forward the remote socket locally via 'ssh -N -L 127.0.0.1:2375:/var/run/docker.sock <host>' and set docker_host = 'tcp://127.0.0.1:2375'.");

        if (configured.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
        {
            var explicitTlsVerify = TryParseBoolOption(options, "docker_tls_verify");
            var tlsVerify = explicitTlsVerify ?? TryParseBoolOption(options, "docker_tls_verify", "DOCKER_TLS_VERIFY");
            var tlsOpt = TryParseBoolOption(options, "docker_tls");
            bool hasExplicitCertOpts = !string.IsNullOrWhiteSpace(options?.GetValueOrDefault("docker_cert_path"))
                || !string.IsNullOrWhiteSpace(options?.GetValueOrDefault("docker_ca_cert"))
                || !string.IsNullOrWhiteSpace(options?.GetValueOrDefault("docker_client_cert"))
                || !string.IsNullOrWhiteSpace(options?.GetValueOrDefault("docker_client_key"));
            bool useTls = tlsVerify == true
                || tlsOpt == true
                || (hasExplicitCertOpts && tlsOpt != false && explicitTlsVerify != false);
            return new Uri((useTls ? "https://" : "http://") + configured["tcp://".Length..]);
        }

        return new Uri(configured);
    }

    private static string ActiveKey(string agentName, string threadKey) => $"{agentName}::{threadKey}";

    private Task<IAsyncDisposable> LockSandboxAsync(string agentName, string threadKey, CancellationToken ct)
        => _ctx.LeaseStore is ThreadBackedSandboxLeaseStore threads
            ? threads.LockSandboxAsync(_ctx.ResolveTurnLockAgent?.Invoke(agentName) ?? agentName, threadKey, ct)
            : Task.FromResult<IAsyncDisposable>(NoopAsyncDisposable.Instance);

    internal void RecordAudit(string kind, string agentName, string threadKey, string summary, IReadOnlyDictionary<string, string>? attrs = null)
    {
        var ev = new SandboxAuditEvent(DateTimeOffset.UtcNow, kind, agentName, threadKey, summary, attrs);
        _audit.Enqueue(ev);
        while (_audit.Count > MaxAuditEvents && _audit.TryDequeue(out _)) { }
        _ctx.OnAuditEvent?.Invoke(ev);
    }

    public async Task<SandboxAcquireResult> AcquireAsync(
        string agentName,
        string threadKey,
        SandboxProfileEntry profile,
        CancellationToken ct = default)
    {
        // Only skip LockSandboxAsync when the current async flow actually holds this workspace's distributed lock.
        await using var ownership = _ctx.IsOwnershipLockHeld?.Invoke(agentName, threadKey) == true
            ? NoopAsyncDisposable.Instance
            : await LockSandboxAsync(agentName, threadKey, ct).ConfigureAwait(false);
        var gate = _sandboxLocks.GetOrAdd(ActiveKey(agentName, threadKey), _ => new SemaphoreSlim(1, 1));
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

    private async Task<SandboxAcquireResult> AcquireLockedAsync(
        string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct)
    {
        var key = ActiveKey(agentName, threadKey);
        var now = DateTimeOffset.UtcNow;
        var profileHash = SandboxConventions.ComputeProfileHash(profile, _ctx.BaseDirectory);
        var existingLease = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        var sandboxId = existingLease?.SandboxId ?? SandboxConventions.ComputeSandboxId(BackendName, agentName, threadKey, _ctx.OrgScope);
        var containerName = sandboxId;
        var volumeName = $"aorg-ws-{sandboxId["aorg-sbx-".Length..]}";
        var workdir = string.IsNullOrWhiteSpace(profile.Workdir) ? "/workspace" : profile.Workdir;

        bool created = existingLease is null;
        bool hydrated = false;
        int migrationCount = existingLease?.MigrationCount ?? 0;

        var image = await EnsureProfileImageAsync(profile, profileHash, ct).ConfigureAwait(false);
        var (containerExists, containerRunning) = await InspectContainerRunningAsync(containerName, ct).ConfigureAwait(false);
        SandboxRuntimeHooks? hooks = null;
        bool hooksMinted = false;
        if (!created && containerExists && containerRunning
            && _active.TryGetValue(key, out var existingActive)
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
        try
        {
            if (containerExists && !containerRunning)
            {
                try
                {
                    using var startCts = LinkedTimeout(ct, 30);
                    await _docker.Containers.StartContainerAsync(containerName, new ContainerStartParameters(), startCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    await RemoveContainerIgnoreNotFoundAsync(containerName, ct).ConfigureAwait(false);
                    containerExists = false;
                }
            }

            var readOnlySet = LoadReadOnlyPathsFromLease(existingLease);
            var roMountRels = CollectReadOnlyMountRels(profile, workdir, readOnlySet);
            var roVolumeNames = LoadReadOnlyVolumesFromLease(existingLease);
            bool volumeExisted = false;

            if (!containerExists)
            {
                volumeExisted = await VolumeExistsAsync(volumeName, ct).ConfigureAwait(false);
                if (!volumeExisted)
                {
                    try
                    {
                        using var volCts = LinkedTimeout(ct, 15);
                        await _docker.Volumes.CreateAsync(new VolumesCreateParameters { Name = volumeName }, volCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not SandboxException)
                    {
                        throw WrapDockerError("create sandbox volume", ex);
                    }
                }

                var runImage = !string.IsNullOrWhiteSpace(existingLease?.SnapshotId)
                               && await ImageExistsAsync(existingLease.SnapshotId, ct).ConfigureAwait(false)
                    ? existingLease.SnapshotId
                    : image;

                var binds = new List<string> { $"{volumeName}:{workdir}" };
                // Kernel-enforced :ro mounts for readonly host seed_files on both local (bind mount) and remote (daemon-side named volume) Docker hosts.
                var roMounts = ResolveReadOnlyBindMounts(profile, workdir);
                if (!_isRemoteHost)
                {
                    foreach (var (hostSrc, containerDest, _) in roMounts)
                        binds.Add($"{hostSrc}:{containerDest}:ro");
                }
                else if (roMounts.Count > 0)
                {
                    var shortId = sandboxId["aorg-sbx-".Length..];
                    for (int idx = 0; idx < roMounts.Count; idx++)
                    {
                        var (hostSrc, containerDest, _) = roMounts[idx];
                        if (!Directory.Exists(hostSrc))
                            throw new SandboxException(SandboxErrorCode.ProviderError,
                                $"Remote Docker hosts enforce readonly seed_files via daemon-side ':ro' named volumes, which require directory mount targets (got file '{hostSrc}' -> '{containerDest}'). Place readonly files inside a directory and mount that directory.");
                        var seedVol = $"aorg-ro-{shortId}-{idx}";
                        await EnsureRemoteReadOnlySeedVolumeAsync(seedVol, hostSrc, runImage, ct).ConfigureAwait(false);
                        roVolumeNames.Add(seedVol);
                        binds.Add($"{seedVol}:{containerDest}:ro");
                    }
                }

                var customNetwork = _ctx.Binding.Options?.GetValueOrDefault("docker_network")?.Trim();
                var externalProxyUrl = _ctx.Binding.Options?.GetValueOrDefault("external_proxy_url")?.Trim();
                var proxyPublicUrl = _ctx.Binding.Options?.GetValueOrDefault("proxy_public_url")?.Trim();
                var customProxyHost = _ctx.Binding.Options?.GetValueOrDefault("proxy_host")?.Trim();
                var hasCustomProxyEndpoint = !string.IsNullOrEmpty(customProxyHost) || !string.IsNullOrEmpty(proxyPublicUrl);
                var egressEnforced = TryParseBoolOption(_ctx.Binding.Options, "egress_enforced") == true;

                string? networkMode = null;
                string? internalNetworkGateway = null;
                if (string.Equals(profile.Egress, "deny_all", StringComparison.OrdinalIgnoreCase))
                {
                    networkMode = "none";
                }
                else if (string.Equals(profile.Egress, "proxy_only", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(customNetwork))
                    {
                        var network = await InspectNetworkAsync(customNetwork, ct).ConfigureAwait(false);
                        if (!network.Exists)
                            throw new SandboxException(SandboxErrorCode.ProviderError,
                                $"Configured [sandboxes].docker_network '{customNetwork}' does not exist on Docker host ({_endpointDescription}).");
                        if (!network.IsInternal && !egressEnforced)
                            throw new SandboxException(SandboxErrorCode.ProviderError,
                                $"Configured [sandboxes].docker_network '{customNetwork}' is not an '--internal' Docker network and cannot enforce egress='proxy_only' without external network policy. " +
                                "Use an internal network ('docker network create --internal ...'), or set [sandboxes].egress_enforced = true if external firewall/network policy enforces egress.");
                        networkMode = customNetwork;
                        if (UsesLocalLinuxDockerHostGateway(hooks, customProxyHost) && network.IsInternal)
                            internalNetworkGateway = RequireInternalNetworkGateway(customNetwork, network.Gateway);
                    }
                    else if (_isRemoteHost && (!string.IsNullOrEmpty(externalProxyUrl) || (hasCustomProxyEndpoint && egressEnforced)))
                    {
                        // Remote Docker host routing to external_proxy_url or an operator-enforced proxy_host/proxy_public_url cannot use an --internal bridge.
                        networkMode = null;
                    }
                    else if (_isRemoteHost && hasCustomProxyEndpoint)
                    {
                        throw new SandboxException(SandboxErrorCode.ProviderError,
                            $"Remote Docker host ({_endpointDescription}) with egress='proxy_only' and proxy_host/proxy_public_url='{customProxyHost ?? proxyPublicUrl}' cannot reach the proxy from an '--internal' bridge network. " +
                            "Configure [sandboxes].docker_network with a route to the proxy, set [sandboxes].egress_enforced = true (when host firewall rules enforce egress), supply [sandboxes].external_proxy_url, or use egress='allow_all'.");
                    }
                    else
                    {
                        // Fail closed if the isolated internal network cannot be created or inspected!
                        var network = await EnsureInternalNetworkOrThrowAsync(ct).ConfigureAwait(false);
                        networkMode = network.Name;
                        if (UsesLocalLinuxDockerHostGateway(hooks, customProxyHost))
                            internalNetworkGateway = RequireInternalNetworkGateway(network.Name, network.Gateway);
                    }
                }
                else if (!string.IsNullOrEmpty(customNetwork))
                {
                    var network = await InspectNetworkAsync(customNetwork, ct).ConfigureAwait(false);
                    if (!network.Exists)
                        throw new SandboxException(SandboxErrorCode.ProviderError,
                            $"Configured [sandboxes].docker_network '{customNetwork}' does not exist on Docker host ({_endpointDescription}).");
                    networkMode = customNetwork;
                }

                List<string>? extraHosts = null;
                if (hooks is not null
                    && string.IsNullOrEmpty(customProxyHost)
                    && !string.Equals(profile.Egress, "deny_all", StringComparison.OrdinalIgnoreCase))
                    extraHosts =
                    [
                        internalNetworkGateway is null
                            ? "host.docker.internal:host-gateway"
                            : $"host.docker.internal:{internalNetworkGateway}"
                    ];

                var envMap = new Dictionary<string, string>(StringComparer.Ordinal);
                if (profile.PersistUserToolchains)
                {
                    foreach (var (ek, ev) in SandboxConventions.BuildWorkspaceToolchainEnv(workdir, isWindowsHost: false))
                        envMap[ek] = ev;
                }

                if (profile.Env is { Count: > 0 })
                {
                    var secretNames = new HashSet<string>(
                        (profile.Credentials ?? []).Select(c => c.SecretEnv).Where(s => !string.IsNullOrWhiteSpace(s))!,
                        StringComparer.Ordinal);
                    foreach (var (ek, ev) in profile.Env)
                        if (!secretNames.Contains(ek))
                            envMap[ek] = ev;
                }

                if (hooks is not null)
                    foreach (var (ek, ev) in hooks.ContainerEnv)
                        envMap[ek] = ev;

                if (CloudSandboxHelpers.ResolveEffectiveExternalProxyUrl(_ctx.Binding, profile, hooks) is { Length: > 0 } effectiveProxyUrl)
                {
                    envMap["HTTP_PROXY"] = effectiveProxyUrl;
                    envMap["HTTPS_PROXY"] = effectiveProxyUrl;
                    envMap["http_proxy"] = effectiveProxyUrl;
                    envMap["https_proxy"] = effectiveProxyUrl;
                }

                var envList = envMap.Select(kv => $"{kv.Key}={kv.Value}").ToList();

                var createParams = new CreateContainerParameters
                {
                    Name = containerName,
                    Image = runImage,
                    Cmd = ["sh", "-c", "mkdir -p \"$PWD\" && trap 'exit 0' TERM INT; while :; do sleep 3600 & wait $!; done"],
                    WorkingDir = workdir,
                    Env = envList,
                    Labels = new Dictionary<string, string>
                    {
                        ["autoorg.sandbox"] = "true",
                        ["autoorg.agent"] = agentName,
                        ["autoorg.thread"] = threadKey,
                        ["autoorg.profile"] = profile.Name
                    },
                    HostConfig = new HostConfig
                    {
                        CapDrop = ["ALL"],
                        SecurityOpt = ["no-new-privileges"],
                        PidsLimit = 256,
                        NanoCPUs = (long)Math.Round(profile.Cpu * 1_000_000_000.0),
                        Memory = (long)profile.MemoryMb * 1024L * 1024L,
                        Binds = binds,
                        NetworkMode = networkMode,
                        ExtraHosts = extraHosts
                    }
                };

                await CreateContainerWithAutoPullAsync(createParams, ct).ConfigureAwait(false);
                try
                {
                    using var startCts = LinkedTimeout(ct, 60);
                    await _docker.Containers.StartContainerAsync(containerName, new ContainerStartParameters(), startCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not SandboxException)
                {
                    throw WrapDockerError("start sandbox container", ex);
                }
            }

            // A -> B -> A reconciliation: check workspace archive generation EVEN when reusing an existing container/volume!
            if (existingLease is { WorkspaceArchiveFileId: not null and not "" } && _ctx.FileStore is not null)
            {
                var localGen = await ReadContainerArchiveGenAsync(containerName, workdir, ct).ConfigureAwait(false);
                if (!string.Equals(localGen, existingLease.WorkspaceArchiveFileId, StringComparison.Ordinal))
                {
                    var scope = existingLease.WorkspaceArchiveScope ?? SandboxConventions.ArchiveScope(agentName, _ctx.OrgScope);
                    var archived = await _ctx.FileStore.ReadBytesAsync(scope, existingLease.WorkspaceArchiveFileId, ct: ct).ConfigureAwait(false);
                    if (archived is { Bytes.Length: > 0 })
                    {
                        await ClearContainerWorkspaceForHydrationAsync(containerName, workdir, roMountRels, ct).ConfigureAwait(false);
                        await ImportTarGzIntoContainerAsync(containerName, workdir, archived.Value.Bytes, ct).ConfigureAwait(false);
                        await WriteContainerArchiveGenAsync(containerName, workdir, existingLease.WorkspaceArchiveFileId, ct).ConfigureAwait(false);
                        hydrated = true;
                        if (!string.Equals(existingLease.HostNode, _ctx.HostNodeId, StringComparison.Ordinal))
                            migrationCount++;
                        RecordAudit("hydrate", agentName, threadKey,
                            $"Hydrated Docker sandbox '{containerName}' from archive '{existingLease.WorkspaceArchiveFileId}' (migrations={migrationCount}).",
                            new Dictionary<string, string> { ["archiveFileId"] = existingLease.WorkspaceArchiveFileId, ["fromNode"] = existingLease.HostNode });
                    }
                }
            }

            if (!containerExists && (created || !volumeExisted) && !hydrated && profile.SeedFiles is { Count: > 0 })
                await SeedFilesIntoContainerAsync(containerName, workdir, profile, readOnlySet, ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(hooks?.ProxyCaCertificatePem))
            {
                var caRes = await ExecTextAsync(
                    containerName,
                    ["sh", "-c", CloudSandboxHelpers.BuildProvisionProxyCaCmd(hooks.ProxyCaCertificatePem)],
                    workingDir: workdir,
                    env: null,
                    timeoutSec: 30,
                    ct: ct).ConfigureAwait(false);
                if (caRes.ExitCode != 0)
                    throw new SandboxException(SandboxErrorCode.ProviderError,
                        $"Failed to provision proxy CA bundle in Docker sandbox '{containerName}': {caRes.Stderr}");
            }

            var meta = new Dictionary<string, string>
            {
                ["container"] = containerName,
                ["volume"] = volumeName,
                ["image"] = image
            };
            if (readOnlySet.Count > 0)
                meta["readonlyPaths"] = JsonSerializer.Serialize(readOnlySet.OrderBy(x => x, StringComparer.Ordinal));
            if (roVolumeNames.Count > 0)
                meta["roVolumes"] = JsonSerializer.Serialize(roVolumeNames.OrderBy(x => x, StringComparer.Ordinal));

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
                SnapshotId: existingLease?.SnapshotId,
                WorkspaceArchiveFileId: existingLease?.WorkspaceArchiveFileId,
                WorkspaceArchiveScope: existingLease?.WorkspaceArchiveScope,
                MigrationCount: migrationCount,
                CreatedAtUtc: existingLease?.CreatedAtUtc ?? now,
                LastActiveUtc: now,
                Metadata: meta);

            await _ctx.LeaseStore.SaveAsync(lease, ct).ConfigureAwait(false);
            var sbx = new DockerSandbox(this, _ctx, profile, containerName, volumeName, workdir, readOnlySet, roMountRels, lease, hooks);
            _active.AddOrUpdate(key, sbx, (_, prev) =>
            {
                if (!ReferenceEquals(prev.ActiveHooks, hooks))
                    prev.RevokeHooks();
                return sbx;
            });
            RecordAudit("lifecycle", agentName, threadKey,
                created ? $"Created Docker sandbox '{containerName}' (image={image})."
                        : hydrated ? $"Migrated & hydrated Docker sandbox '{containerName}' on node '{_ctx.HostNodeId}'."
                                   : $"Reattached Docker sandbox '{containerName}'.",
                new Dictionary<string, string> { ["container"] = containerName, ["image"] = image, ["hydrated"] = hydrated.ToString() });
            return new SandboxAcquireResult(sbx, lease, created, hydrated);
        }
        catch
        {
            if (hooksMinted)
            {
                try { hooks?.Revoke(); } catch { }
            }
            throw;
        }
    }

    private static CancellationTokenSource LinkedTimeout(CancellationToken ct, int seconds)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 600)));
        return cts;
    }

    private async Task<(bool Exists, bool Running)> InspectContainerRunningAsync(string containerName, CancellationToken ct)
    {
        using var cts = LinkedTimeout(ct, 15);
        try
        {
            var resp = await _docker.Containers.InspectContainerAsync(containerName, cts.Token).ConfigureAwait(false);
            return (true, resp.State?.Running == true);
        }
        catch (DockerContainerNotFoundException)
        {
            return (false, false);
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return (false, false);
        }
        catch (Exception ex) when (ex is not SandboxException)
        {
            throw WrapDockerError("inspect container", ex);
        }
    }

    private async Task<bool> VolumeExistsAsync(string volumeName, CancellationToken ct)
    {
        using var cts = LinkedTimeout(ct, 15);
        try
        {
            await _docker.Volumes.InspectAsync(volumeName, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
        catch (Exception ex) when (ex is not SandboxException)
        {
            throw WrapDockerError("inspect volume", ex);
        }
    }

    private async Task RemoveContainerIgnoreNotFoundAsync(string containerName, CancellationToken ct)
    {
        using var cts = LinkedTimeout(ct, 20);
        try
        {
            await _docker.Containers.RemoveContainerAsync(containerName, new ContainerRemoveParameters { Force = true }, cts.Token).ConfigureAwait(false);
        }
        catch (DockerContainerNotFoundException) { }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
    }

    private async Task RemoveVolumeIgnoreNotFoundAsync(string volumeName, CancellationToken ct)
    {
        using var cts = LinkedTimeout(ct, 15);
        try
        {
            await _docker.Volumes.RemoveAsync(volumeName, force: true, cts.Token).ConfigureAwait(false);
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
    }

    private async Task<(bool Exists, bool IsInternal, string? Gateway)> InspectNetworkAsync(string networkName, CancellationToken ct)
    {
        using var cts = LinkedTimeout(ct, 10);
        try
        {
            var resp = await _docker.Networks.InspectNetworkAsync(networkName, cts.Token).ConfigureAwait(false);
            var gateway = resp.IPAM?.Config?.Select(config => config.Gateway)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            return (true, resp.Internal, gateway);
        }
        catch (DockerNetworkNotFoundException)
        {
            return (false, false, null);
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return (false, false, null);
        }
        catch (Exception ex) when (ex is not SandboxException)
        {
            throw WrapDockerError("inspect network", ex);
        }
    }

    private bool UsesLocalLinuxDockerHostGateway(SandboxRuntimeHooks? hooks, string? customProxyHost)
        => OperatingSystem.IsLinux() && !_isRemoteHost && hooks is not null && string.IsNullOrWhiteSpace(customProxyHost);

    private static string RequireInternalNetworkGateway(string networkName, string? gateway)
        => !string.IsNullOrWhiteSpace(gateway)
            ? gateway
            : throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Docker internal network '{networkName}' has no gateway address; cannot route sandbox requests to the host proxy or identity broker.");

    private async Task EnsureRemoteReadOnlySeedVolumeAsync(string volumeName, string hostDir, string image, CancellationToken ct)
    {
        if (await VolumeExistsAsync(volumeName, ct).ConfigureAwait(false))
            return;

        try
        {
            using var volCts = LinkedTimeout(ct, 15);
            await _docker.Volumes.CreateAsync(new VolumesCreateParameters { Name = volumeName }, volCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not SandboxException)
        {
            throw WrapDockerError("create readonly seed volume", ex);
        }

        var helperName = $"aorg-sbx-roseed-{Guid.NewGuid().ToString("N")[..10]}";
        try
        {
            await CreateContainerWithAutoPullAsync(new CreateContainerParameters
            {
                Name = helperName,
                Image = image,
                Cmd = ["sh", "-c", "trap 'exit 0' TERM INT; while :; do sleep 3600 & wait $!; done"],
                HostConfig = new HostConfig
                {
                    CapDrop = ["ALL"],
                    SecurityOpt = ["no-new-privileges"],
                    NetworkMode = "none",
                    Binds = [$"{volumeName}:/aorg-seed"]
                }
            }, ct).ConfigureAwait(false);

            using (var startCts = LinkedTimeout(ct, 30))
                await _docker.Containers.StartContainerAsync(helperName, new ContainerStartParameters(), startCts.Token).ConfigureAwait(false);

            var tarGz = await SandboxConventions.CreateTarGzFromDirectoryAsync(hostDir, ct).ConfigureAwait(false);
            await ImportTarGzIntoContainerAsync(helperName, "/aorg-seed", tarGz, ct).ConfigureAwait(false);
        }
        catch
        {
            try { await RemoveVolumeIgnoreNotFoundAsync(volumeName, CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
        finally
        {
            try { await RemoveContainerIgnoreNotFoundAsync(helperName, CancellationToken.None).ConfigureAwait(false); } catch { }
        }
    }

    private async Task<(string Name, string? Gateway)> EnsureInternalNetworkOrThrowAsync(CancellationToken ct)
    {
        var existing = await InspectNetworkAsync(InternalNetworkName, ct).ConfigureAwait(false);
        if (existing.Exists)
        {
            if (!existing.IsInternal)
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Docker network '{InternalNetworkName}' exists but is not internal; refusing to use it for egress='proxy_only'.");
            return (InternalNetworkName, existing.Gateway);
        }

        string? createErr = null;
        try
        {
            using var cts = LinkedTimeout(ct, 15);
            await _docker.Networks.CreateNetworkAsync(
                new NetworksCreateParameters { Name = InternalNetworkName, Internal = true, CheckDuplicate = true }, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            createErr = ex.Message;
        }
        // Handle concurrent create race by re-inspecting before failing closed.
        var created = await InspectNetworkAsync(InternalNetworkName, ct).ConfigureAwait(false);
        if (created.Exists)
        {
            if (!created.IsInternal)
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Docker network '{InternalNetworkName}' exists but is not internal; refusing to use it for egress='proxy_only'.");
            return (InternalNetworkName, created.Gateway);
        }
        throw new SandboxException(SandboxErrorCode.ProviderError,
            $"Failed to create or inspect isolated Docker internal network '{InternalNetworkName}'; refusing to fall back to default bridge for egress='proxy_only'. Detail: {createErr}");
    }

    private async Task<bool> ImageExistsAsync(string tag, CancellationToken ct)
    {
        using var cts = LinkedTimeout(ct, 15);
        try
        {
            await _docker.Images.InspectImageAsync(tag, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (DockerImageNotFoundException)
        {
            return false;
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
        catch (Exception ex) when (ex is not SandboxException)
        {
            throw WrapDockerError("inspect image", ex);
        }
    }

    private async Task PullImageAsync(string imageRef, CancellationToken ct)
    {
        using var cts = LinkedTimeout(ct, 300);
        var (fromImage, tag) = SplitImageForPull(imageRef);
        var authConfig = ResolveRegistryAuthConfig(imageRef);
        string? pullError = null;
        var progress = new Progress<JSONMessage>(msg =>
        {
            if (!string.IsNullOrWhiteSpace(msg.ErrorMessage)) pullError ??= msg.ErrorMessage;
            else if (!string.IsNullOrWhiteSpace(msg.Error?.Message)) pullError ??= msg.Error.Message;
        });
        try
        {
            await _docker.Images.CreateImageAsync(
                new ImagesCreateParameters { FromImage = fromImage, Tag = tag },
                authConfig: authConfig,
                progress,
                cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not SandboxException)
        {
            throw WrapDockerError($"pull image '{imageRef}'", ex);
        }
        if (!string.IsNullOrWhiteSpace(pullError))
            throw new SandboxException(SandboxErrorCode.ProviderError, $"Failed to pull image '{imageRef}': {pullError}");
    }

    internal static AuthConfig? ResolveRegistryAuthConfig(string imageRef, string? dockerConfigDir = null)
    {
        var configDir = !string.IsNullOrWhiteSpace(dockerConfigDir)
            ? dockerConfigDir
            : Environment.GetEnvironmentVariable("DOCKER_CONFIG")?.Trim();
        if (string.IsNullOrEmpty(configDir))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home)) configDir = Path.Combine(home, ".docker");
        }
        if (string.IsNullOrEmpty(configDir)) return null;
        var configPath = Path.Combine(configDir, "config.json");
        if (!File.Exists(configPath)) return null;

        var registry = ExtractRegistryHost(imageRef);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
            var root = doc.RootElement;

            // 1. Check per-registry credHelpers, then global credsStore
            string? helperName = null;
            if (root.TryGetProperty("credHelpers", out var helpers) && helpers.ValueKind == JsonValueKind.Object)
            {
                foreach (var candidate in RegistryLookupKeys(registry))
                {
                    if (helpers.TryGetProperty(candidate, out var h) && h.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(h.GetString()))
                    {
                        helperName = h.GetString()!.Trim();
                        break;
                    }
                }
            }
            if (string.IsNullOrEmpty(helperName)
                && root.TryGetProperty("credsStore", out var store)
                && store.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(store.GetString()))
            {
                helperName = store.GetString()!.Trim();
            }

            if (!string.IsNullOrEmpty(helperName))
            {
                foreach (var candidate in RegistryLookupKeys(registry))
                {
                    var fromHelper = TryInvokeCredentialHelper(helperName, candidate);
                    if (fromHelper is not null) return fromHelper;
                }
            }

            // 2. Fall back to inline auths in config.json
            if (root.TryGetProperty("auths", out var auths) && auths.ValueKind == JsonValueKind.Object)
            {
                foreach (var candidate in RegistryLookupKeys(registry))
                {
                    if (!auths.TryGetProperty(candidate, out var entry) || entry.ValueKind != JsonValueKind.Object)
                        continue;
                    if (entry.TryGetProperty("identitytoken", out var idTok) && idTok.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(idTok.GetString()))
                        return new AuthConfig { IdentityToken = idTok.GetString(), ServerAddress = candidate };
                    if (entry.TryGetProperty("auth", out var b64El) && b64El.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(b64El.GetString()))
                    {
                        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(b64El.GetString()!));
                        var colon = decoded.IndexOf(':');
                        if (colon > 0)
                        {
                            return new AuthConfig
                            {
                                Username = decoded[..colon],
                                Password = decoded[(colon + 1)..],
                                ServerAddress = candidate
                            };
                        }
                    }
                }
            }
        }
        catch { /* best-effort credential resolution; fall back to anonymous pull */ }
        return null;
    }

    internal static string ExtractRegistryHost(string imageRef)
    {
        var trimmed = imageRef.Trim();
        var slash = trimmed.IndexOf('/');
        if (slash > 0)
        {
            var first = trimmed[..slash];
            if (first.Contains('.') || first.Contains(':') || string.Equals(first, "localhost", StringComparison.OrdinalIgnoreCase))
                return first;
        }
        return "https://index.docker.io/v1/";
    }

    private static IEnumerable<string> RegistryLookupKeys(string registry)
    {
        yield return registry;
        if (string.Equals(registry, "docker.io", StringComparison.OrdinalIgnoreCase)
            || string.Equals(registry, "index.docker.io", StringComparison.OrdinalIgnoreCase)
            || string.Equals(registry, "https://index.docker.io/v1/", StringComparison.OrdinalIgnoreCase))
        {
            yield return "https://index.docker.io/v1/";
            yield return "index.docker.io";
            yield return "docker.io";
        }
        else if (!registry.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            yield return $"https://{registry}";
        }
    }

    private static AuthConfig? TryInvokeCredentialHelper(string helperName, string serverUrl)
    {
        if (!helperName.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return null;
        try
        {
            var psi = new ProcessStartInfo($"docker-credential-{helperName}")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("get");
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            proc.StandardInput.Write(serverUrl);
            proc.StandardInput.Close();
            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(5000) || proc.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            using var doc = JsonDocument.Parse(output);
            var root = doc.RootElement;
            var user = root.TryGetProperty("Username", out var u) ? u.GetString() : null;
            var secret = root.TryGetProperty("Secret", out var s) ? s.GetString() : null;
            if (string.IsNullOrEmpty(secret)) return null;
            if (string.Equals(user, "<token>", StringComparison.Ordinal))
                return new AuthConfig { IdentityToken = secret, ServerAddress = serverUrl };
            return new AuthConfig { Username = user, Password = secret, ServerAddress = serverUrl };
        }
        catch
        {
            return null;
        }
    }

    private async Task CreateContainerWithAutoPullAsync(CreateContainerParameters parameters, CancellationToken ct)
    {
        try
        {
            using var cts = LinkedTimeout(ct, 60);
            await _docker.Containers.CreateContainerAsync(parameters, cts.Token).ConfigureAwait(false);
            return;
        }
        catch (DockerImageNotFoundException) { }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound
                                            && ex.ResponseBody.Contains("No such image", StringComparison.OrdinalIgnoreCase)) { }
        catch (Exception ex) when (ex is not SandboxException)
        {
            throw WrapDockerError("create sandbox container", ex);
        }

        await PullImageAsync(parameters.Image, ct).ConfigureAwait(false);
        try
        {
            using var cts = LinkedTimeout(ct, 60);
            await _docker.Containers.CreateContainerAsync(parameters, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not SandboxException)
        {
            throw WrapDockerError("create sandbox container", ex);
        }
    }

    internal static (string FromImage, string? Tag) SplitImageForPull(string imageRef)
    {
        var trimmed = imageRef.Trim();
        if (trimmed.Contains('@', StringComparison.Ordinal))
            return (trimmed, null);
        var (repo, tag) = SplitRepoTag(trimmed);
        return (repo, string.IsNullOrEmpty(tag) ? "latest" : tag);
    }

    internal static (string Repo, string Tag) SplitRepoTag(string imageRef)
    {
        var trimmed = imageRef.Trim();
        var lastSlash = trimmed.LastIndexOf('/');
        var lastColon = trimmed.LastIndexOf(':');
        if (lastColon > lastSlash)
            return (trimmed[..lastColon], trimmed[(lastColon + 1)..]);
        return (trimmed, "");
    }

    private List<(string HostSrc, string ContainerDest, string RelPath)> ResolveReadOnlyBindMounts(SandboxProfileEntry profile, string workdir)
    {
        var mounts = new List<(string, string, string)>();
        if (profile.SeedFiles is null) return mounts;
        foreach (var sf in profile.SeedFiles)
        {
            if (!sf.ReadOnly || string.IsNullOrWhiteSpace(sf.SourcePath)) continue;
            var srcFull = SandboxConventions.ResolvePath(sf.SourcePath, _ctx.BaseDirectory);
            if (!Directory.Exists(srcFull) && !File.Exists(srcFull)) continue;
            var (destAbs, destRel) = SandboxConventions.ResolveJailedPosixPath(workdir, sf.DestinationPath);
            if (destRel == ".") continue;
            mounts.Add((srcFull, destAbs, destRel));
        }
        return mounts;
    }

    private HashSet<string> CollectReadOnlyMountRels(SandboxProfileEntry profile, string workdir, HashSet<string> readOnlySet)
    {
        var rels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (hostSrc, _, destRel) in ResolveReadOnlyBindMounts(profile, workdir))
        {
            rels.Add(destRel);
            readOnlySet.Add(destRel);
            if (Directory.Exists(hostSrc))
            {
                foreach (var file in Directory.EnumerateFiles(hostSrc, "*", SearchOption.AllDirectories))
                {
                    var sub = Path.GetRelativePath(hostSrc, file).Replace('\\', '/');
                    readOnlySet.Add($"{destRel}/{sub}");
                }
            }
        }
        return rels;
    }

    internal async Task<string?> ReadContainerArchiveGenAsync(string containerName, string workdir, CancellationToken ct)
    {
        var r = await ExecTextAsync(containerName, ["sh", "-c", "cat \"$1/.aorg-archive-gen\" 2>/dev/null || true", "_", workdir.TrimEnd('/')], timeoutSec: 10, ct: ct).ConfigureAwait(false);
        var val = r.Stdout.Trim();
        return string.IsNullOrEmpty(val) ? null : val;
    }

    internal Task WriteContainerArchiveGenAsync(string containerName, string workdir, string archiveId, CancellationToken ct)
        => ExecTextAsync(containerName, ["sh", "-c", "printf '%s' \"$2\" > \"$1/.aorg-archive-gen\"", "_", workdir.TrimEnd('/'), archiveId], timeoutSec: 10, ct: ct);

    private async Task ClearContainerWorkspaceForHydrationAsync(string containerName, string workdir, HashSet<string> roMountRels, CancellationToken ct)
    {
        var cmd = new List<string> { "sh", "-c",
            "w=\"$1\"; shift; for p in \"$w\"/* \"$w\"/.[!.]* \"$w\"/..?*; do [ -e \"$p\" ] || [ -L \"$p\" ] || continue; rel=\"${p#$w/}\"; skip=0; for r in \"$@\"; do case \"$rel\" in \"$r\"|\"$r\"/*) skip=1 ;; esac; done; [ \"$skip\" -eq 0 ] && rm -rf \"$p\" 2>/dev/null || true; done",
            "_", workdir.TrimEnd('/') };
        foreach (var r in roMountRels) cmd.Add(r);
        await ExecTextAsync(containerName, cmd, timeoutSec: 30, ct: ct).ConfigureAwait(false);
    }

    private static HashSet<string> LoadReadOnlyPathsFromLease(SandboxLeaseRef? lease)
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

    private static HashSet<string> LoadReadOnlyVolumesFromLease(SandboxLeaseRef? lease)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (lease?.Metadata is null || !lease.Metadata.TryGetValue("roVolumes", out var raw) || string.IsNullOrWhiteSpace(raw))
            return set;
        try
        {
            var items = JsonSerializer.Deserialize<List<string>>(raw);
            if (items is not null) foreach (var s in items) set.Add(s);
        }
        catch { }
        return set;
    }

    private async Task<string> EnsureProfileImageAsync(SandboxProfileEntry profile, string profileHash, CancellationToken ct)
    {
        var (baseImage, postCreateCmd) = ResolveImageAndDevcontainer(profile);
        var hasSetup = !string.IsNullOrWhiteSpace(profile.SetupScript) || !string.IsNullOrWhiteSpace(postCreateCmd);
        if (!hasSetup) return baseImage;

        var cachedTag = $"aorg-sbx-profile:{profileHash[..12]}";
        if (await ImageExistsAsync(cachedTag, ct).ConfigureAwait(false))
            return cachedTag;

        var gate = _profileBuildLocks.GetOrAdd(profileHash, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await ImageExistsAsync(cachedTag, ct).ConfigureAwait(false))
                return cachedTag;

            var builderName = $"aorg-sbx-bake-{profileHash[..12]}-{Guid.NewGuid().ToString("N")[..6]}";
            try
            {
                var setupCommands = new List<string>();
                if (!string.IsNullOrWhiteSpace(postCreateCmd))
                    setupCommands.Add(postCreateCmd);
                if (!string.IsNullOrWhiteSpace(profile.SetupScript))
                {
                    var scriptPath = SandboxConventions.ResolvePath(profile.SetupScript, _ctx.BaseDirectory);
                    var scriptBody = File.Exists(scriptPath)
                        ? await File.ReadAllTextAsync(scriptPath, ct).ConfigureAwait(false)
                        : profile.SetupScript;
                    setupCommands.Add(scriptBody);
                }
                var combinedScript = string.Join("\n", setupCommands);
                var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(combinedScript));

                await CreateContainerWithAutoPullAsync(new CreateContainerParameters
                {
                    Name = builderName,
                    Image = baseImage,
                    Cmd = ["sh", "-ec", $"echo '{b64}' | base64 -d | sh -e"]
                }, ct).ConfigureAwait(false);

                using (var bakeStartCts = LinkedTimeout(ct, 30))
                    await _docker.Containers.StartContainerAsync(builderName, new ContainerStartParameters(), bakeStartCts.Token).ConfigureAwait(false);
                using var waitCts = LinkedTimeout(ct, 300);
                var waitResp = await _docker.Containers.WaitContainerAsync(builderName, waitCts.Token).ConfigureAwait(false);
                if (waitResp.StatusCode != 0)
                {
                    using var logCts = LinkedTimeout(ct, 30);
                    using var logStream = await _docker.Containers.GetContainerLogsAsync(
                        builderName, tty: false, new ContainerLogsParameters { ShowStdout = true, ShowStderr = true }, logCts.Token).ConfigureAwait(false);
                    var (_, stderr) = await logStream.ReadOutputToEndAsync(logCts.Token).ConfigureAwait(false);
                    throw new SandboxException(SandboxErrorCode.ProviderError, $"Failed to bake sandbox profile image (exit={waitResp.StatusCode}): {stderr.Trim()}");
                }

                var (repo, tag) = SplitRepoTag(cachedTag);
                using var commitCts = LinkedTimeout(ct, 60);
                await _docker.Images.CommitContainerChangesAsync(new CommitContainerChangesParameters
                {
                    ContainerID = builderName,
                    RepositoryName = repo,
                    Tag = tag
                }, commitCts.Token).ConfigureAwait(false);
                return cachedTag;
            }
            catch (Exception ex) when (ex is not SandboxException)
            {
                throw WrapDockerError("bake sandbox profile image", ex);
            }
            finally
            {
                try { await RemoveContainerIgnoreNotFoundAsync(builderName, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private (string Image, string? PostCreateCommand) ResolveImageAndDevcontainer(SandboxProfileEntry profile)
    {
        string? image = profile.Image;
        string? postCreate = null;
        if (!string.IsNullOrWhiteSpace(profile.DevcontainerPath))
        {
            var dcPath = SandboxConventions.ResolvePath(profile.DevcontainerPath, _ctx.BaseDirectory);
            if (File.Exists(dcPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(dcPath));
                if (string.IsNullOrWhiteSpace(image) && doc.RootElement.TryGetProperty("image", out var imgEl) && imgEl.ValueKind == JsonValueKind.String)
                    image = imgEl.GetString();
                if (doc.RootElement.TryGetProperty("postCreateCommand", out var pcEl))
                {
                    if (pcEl.ValueKind == JsonValueKind.String)
                        postCreate = pcEl.GetString();
                    else if (pcEl.ValueKind == JsonValueKind.Array)
                        postCreate = string.Join(" ", pcEl.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrEmpty(x)));
                }
            }
        }
        return (string.IsNullOrWhiteSpace(image) ? "python:3.12-slim" : image.Trim(), postCreate);
    }

    private async Task SeedFilesIntoContainerAsync(
        string containerName,
        string workdir,
        SandboxProfileEntry profile,
        HashSet<string> readOnlySet,
        CancellationToken ct)
    {
        var staging = Path.Combine(Path.GetTempPath(), $"aorg-sbx-seed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            bool anyCopied = false;
            foreach (var sf in profile.SeedFiles!)
            {
                // Host readonly seeds are kernel-enforced via `:ro` mounts (bind mount locally, daemon-side named volume on remote hosts).
                if (sf.ReadOnly && !string.IsNullOrWhiteSpace(sf.SourcePath)) continue;
                var dest = SandboxConventions.ResolveJailedPath(staging, sf.DestinationPath, workdir);
                if (!string.IsNullOrWhiteSpace(sf.SourcePath))
                {
                    var srcFull = SandboxConventions.ResolvePath(sf.SourcePath, _ctx.BaseDirectory);
                    if (Directory.Exists(srcFull))
                    {
                        Directory.CreateDirectory(dest);
                        foreach (var file in Directory.EnumerateFiles(srcFull, "*", SearchOption.AllDirectories))
                        {
                            var relSub = Path.GetRelativePath(srcFull, file);
                            var outFile = SandboxConventions.ResolveJailedPath(staging,
                                Path.Combine(Path.GetRelativePath(staging, dest), relSub), workdir);
                            var parent = Path.GetDirectoryName(outFile);
                            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                            File.Copy(file, outFile, overwrite: true);
                            anyCopied = true;
                        }
                    }
                    else if (File.Exists(srcFull))
                    {
                        var outFile = Directory.Exists(dest) ? Path.Combine(dest, Path.GetFileName(srcFull)) : dest;
                        var parent = Path.GetDirectoryName(outFile);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                        File.Copy(srcFull, outFile, overwrite: true);
                        anyCopied = true;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(sf.FileStoreScope) && !string.IsNullOrWhiteSpace(sf.FileId) && _ctx.FileStore is not null)
                {
                    var loaded = await _ctx.FileStore.ReadBytesAsync(sf.FileStoreScope, sf.FileId, ct: ct).ConfigureAwait(false);
                    if (loaded is { } item)
                    {
                        var outFile = Directory.Exists(dest) ? Path.Combine(dest, item.Descriptor.Filename ?? item.Descriptor.Id) : dest;
                        var parent = Path.GetDirectoryName(outFile);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                        await File.WriteAllBytesAsync(outFile, item.Bytes, ct).ConfigureAwait(false);
                        anyCopied = true;
                        if (sf.ReadOnly) readOnlySet.Add(Path.GetRelativePath(staging, outFile).Replace('\\', '/'));
                    }
                }
            }

            if (anyCopied)
            {
                var tarGz = await SandboxConventions.CreateTarGzFromDirectoryAsync(staging, ct).ConfigureAwait(false);
                await ImportTarGzIntoContainerAsync(containerName, workdir, tarGz, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (Directory.Exists(staging)) LocalDirSandboxProvider.DeleteDirectoryForce(staging);
        }
    }

    internal async Task<byte[]> ExportTarGzFromContainerAsync(string containerName, string workdir, HashSet<string>? excludeRels, CancellationToken ct)
    {
        var cmd = new List<string> { "tar", "-czf", "-", "--exclude=./.aorg-archive-gen" };
        if (excludeRels is { Count: > 0 })
            foreach (var rel in excludeRels)
                cmd.Add($"--exclude=./{rel}");
        cmd.Add("-C");
        cmd.Add(workdir);
        cmd.Add(".");

        var (exitCode, stdoutBytes, stderr, _, timedOut) = await ExecRawAsync(containerName, cmd, timeoutSec: 120, ct: ct).ConfigureAwait(false);
        if (timedOut)
            throw new SandboxException(SandboxErrorCode.ExecTimeout, "tar export timed out.");
        if (exitCode != 0)
            throw new SandboxException(SandboxErrorCode.ProviderError, $"tar export failed (exit={exitCode}): {stderr}");
        return stdoutBytes;
    }

    internal async Task ImportTarGzIntoContainerAsync(string containerName, string workdir, ReadOnlyMemory<byte> tarGz, CancellationToken ct)
    {
        var (exitCode, _, stderr, _, timedOut) = await ExecRawAsync(
            containerName,
            ["tar", "-xzf", "-", "-C", workdir],
            stdinBytes: tarGz.ToArray(),
            timeoutSec: 120,
            ct: ct).ConfigureAwait(false);
        if (timedOut)
            throw new SandboxException(SandboxErrorCode.ExecTimeout, "tar import timed out.");
        if (exitCode != 0)
            throw new SandboxException(SandboxErrorCode.ProviderError, $"tar import failed (exit={exitCode}): {stderr}");
    }

    internal async Task<(int ExitCode, byte[] StdoutBytes, string Stderr, long DurationMs, bool TimedOut)> ExecRawAsync(
        string containerName,
        IReadOnlyList<string> cmd,
        string? workingDir = null,
        IReadOnlyList<string>? env = null,
        byte[]? stdinBytes = null,
        int timeoutSec = 60,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var clampedTimeout = Math.Clamp(timeoutSec, 1, 600);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(clampedTimeout));
        var token = timeoutCts.Token;

        string execId;
        try
        {
            var created = await _docker.Exec.ExecCreateContainerAsync(containerName, new ContainerExecCreateParameters
            {
                AttachStdin = stdinBytes is not null,
                AttachStdout = true,
                AttachStderr = true,
                Tty = false,
                WorkingDir = workingDir,
                Env = env is { Count: > 0 } ? new List<string>(env) : null,
                Cmd = new List<string>(cmd)
            }, token).ConfigureAwait(false);
            execId = created.ID;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return (-1, [], $"Docker exec timed out after {clampedTimeout}s.", sw.ElapsedMilliseconds, true);
        }
        catch (Exception ex) when (ex is not SandboxException)
        {
            throw WrapDockerError("create container exec", ex);
        }

        using var stdoutMs = new MemoryStream();
        using var stderrMs = new MemoryStream();
        try
        {
            using var stream = await _docker.Exec.StartAndAttachContainerExecAsync(execId, tty: false, token).ConfigureAwait(false);
            var readTask = stream.CopyOutputToAsync(Stream.Null, stdoutMs, stderrMs, token);
            if (stdinBytes is not null)
            {
                if (stdinBytes.Length > 0)
                    await stream.WriteAsync(stdinBytes, 0, stdinBytes.Length, token).ConfigureAwait(false);
                stream.CloseWrite();
            }
            await readTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return (-1, [], $"Docker exec timed out after {clampedTimeout}s.", sw.ElapsedMilliseconds, true);
        }
        catch (Exception ex) when (ex is not SandboxException)
        {
            throw WrapDockerError("run container exec", ex);
        }

        int exitCode = -1;
        try
        {
            for (int attempt = 0; attempt < 50; attempt++)
            {
                var inspect = await _docker.Exec.InspectContainerExecAsync(execId, token).ConfigureAwait(false);
                if (!inspect.Running)
                {
                    exitCode = (int)inspect.ExitCode;
                    break;
                }
                await Task.Delay(attempt < 10 ? 15 : 100, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return (-1, [], $"Docker exec timed out after {clampedTimeout}s.", sw.ElapsedMilliseconds, true);
        }
        catch (Exception ex) when (ex is not SandboxException)
        {
            throw WrapDockerError("inspect container exec", ex);
        }

        sw.Stop();
        return (exitCode, stdoutMs.ToArray(), Encoding.UTF8.GetString(stderrMs.ToArray()), sw.ElapsedMilliseconds, false);
    }

    internal async Task<SandboxExecResult> ExecTextAsync(
        string containerName,
        IReadOnlyList<string> cmd,
        string? workingDir = null,
        IReadOnlyList<string>? env = null,
        int timeoutSec = 60,
        byte[]? stdinBytes = null,
        CancellationToken ct = default)
    {
        var (exitCode, stdoutBytes, stderr, durationMs, timedOut) =
            await ExecRawAsync(containerName, cmd, workingDir, env, stdinBytes, timeoutSec, ct).ConfigureAwait(false);
        return new SandboxExecResult(exitCode, Encoding.UTF8.GetString(stdoutBytes), stderr, durationMs, timedOut);
    }

    private SandboxException WrapDockerError(string action, Exception ex)
        => new(SandboxErrorCode.ProviderError, $"Failed to {action} via Docker Engine API ({_endpointDescription}): {ex.Message}", ex);

    public async Task<SandboxLeaseRef?> SnapshotAsync(string agentName, string threadKey, CancellationToken ct = default)
    {
        if (_active.TryGetValue(ActiveKey(agentName, threadKey), out var sbx))
            return await sbx.SnapshotAsync(ct).ConfigureAwait(false);
        return await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
    }

    public async Task<bool> DestroyAsync(string agentName, string threadKey, bool purgeWorkspace = false, CancellationToken ct = default)
    {
        var key = ActiveKey(agentName, threadKey);
        if (_active.TryRemove(key, out var sbx))
        {
            await sbx.DestroyAsync(purgeWorkspace, ct).ConfigureAwait(false);
            return true;
        }
        var existing = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (existing is null) return false;
        await RemoveContainerIgnoreNotFoundAsync(existing.SandboxId, ct).ConfigureAwait(false);
        if (purgeWorkspace)
        {
            var vol = existing.Metadata?.GetValueOrDefault("volume") ?? $"aorg-ws-{existing.SandboxId["aorg-sbx-".Length..]}";
            await RemoveVolumeIgnoreNotFoundAsync(vol, ct).ConfigureAwait(false);
            foreach (var roVol in LoadReadOnlyVolumesFromLease(existing))
                await RemoveVolumeIgnoreNotFoundAsync(roVol, ct).ConfigureAwait(false);
            await _ctx.LeaseStore.DeleteAsync(agentName, threadKey, ct).ConfigureAwait(false);
        }
        else
        {
            await _ctx.LeaseStore.SaveAsync(existing with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow }, ct).ConfigureAwait(false);
        }
        RecordAudit("lifecycle", agentName, threadKey, $"Destroyed Docker sandbox '{existing.SandboxId}' (purge={purgeWorkspace}).");
        return true;
    }

    public async Task<int> ReapIdleAsync(TimeSpan idleTtl, bool snapshotOnIdle, CancellationToken ct = default)
    {
        int reaped = 0;
        var cutoff = DateTimeOffset.UtcNow - idleTtl;

        foreach (var container in await ListSandboxContainersAsync(ct).ConfigureAwait(false))
        {
            var labels = container.Labels;
            if (labels is null
                || !labels.TryGetValue("autoorg.agent", out var agentName)
                || !labels.TryGetValue("autoorg.thread", out var threadKey))
                continue;

            var containerName = container.Names?.FirstOrDefault()?.TrimStart('/');
            var sandboxId = SandboxConventions.ComputeSandboxId(BackendName, agentName, threadKey, _ctx.OrgScope);
            if (!string.Equals(containerName, sandboxId, StringComparison.Ordinal))
                continue;

            var key = ActiveKey(agentName, threadKey);
            if (_ctx.IsTurnActive?.Invoke(agentName, threadKey) == true) continue;
            await using var ownership = await LockSandboxAsync(agentName, threadKey, ct).ConfigureAwait(false);
            var gate = _sandboxLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(0, ct).ConfigureAwait(false)) continue;
            try
            {
                if (_ctx.IsTurnActive?.Invoke(agentName, threadKey) == true) continue;
                if (await ReapContainerAsync(container, sandboxId, agentName, threadKey, cutoff, snapshotOnIdle, ct).ConfigureAwait(false))
                {
                    if (_active.TryRemove(key, out var sandbox)) sandbox.RevokeHooks();
                    reaped++;
                }
            }
            finally
            {
                gate.Release();
            }
        }
        return reaped;
    }

    private async Task<bool> ReapContainerAsync(
        ContainerListResponse container, string sandboxId, string agentName, string threadKey,
        DateTimeOffset cutoff, bool snapshotOnIdle, CancellationToken ct)
    {
        var lease = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (lease is not null && (lease.SandboxId != sandboxId || lease.Backend != BackendName))
            return false;

        var volumeName = $"aorg-ws-{sandboxId["aorg-sbx-".Length..]}";
        if (lease is not null && !string.IsNullOrWhiteSpace(lease.HostNode) && lease.HostNode != _ctx.HostNodeId)
        {
            await RemoveContainerIgnoreNotFoundAsync(container.ID, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(lease.WorkspaceArchiveFileId))
                await RemoveVolumeIgnoreNotFoundAsync(volumeName, ct).ConfigureAwait(false);
            RecordAudit("lifecycle", agentName, threadKey,
                $"Removed migrated Docker sandbox '{container.ID}' from node '{_ctx.HostNodeId}'.");
            return true;
        }

        var lastActive = lease is null
            ? new DateTimeOffset(DateTime.SpecifyKind(container.Created, DateTimeKind.Utc))
            : lease.LastActiveUtc;
        if (lastActive is null || lastActive >= cutoff || (lease is not null && lease.HostNode != _ctx.HostNodeId)
            || !(await InspectContainerRunningAsync(container.ID, ct).ConfigureAwait(false)).Running)
            return false;

        if (snapshotOnIdle && lease is not null)
        {
            if (_ctx.Binding.ProfileMap.TryGetValue(lease.ProfileName, out var profile))
            {
                var workdir = string.IsNullOrWhiteSpace(profile.Workdir) ? "/workspace" : profile.Workdir;
                var readOnlySet = LoadReadOnlyPathsFromLease(lease);
                var sandbox = new DockerSandbox(
                    this, _ctx, profile, container.ID, volumeName, workdir,
                    readOnlySet, CollectReadOnlyMountRels(profile, workdir, readOnlySet), lease, null);
                await sandbox.SnapshotAsync(ct).ConfigureAwait(false);
            }
            else
            {
                RecordAudit("lifecycle", agentName, threadKey,
                    $"Skipped idle snapshot of Docker sandbox '{container.ID}': profile '{lease.ProfileName}' is unavailable.");
            }
        }

        try
        {
            using var stopCts = LinkedTimeout(ct, 20);
            await _docker.Containers.StopContainerAsync(
                container.ID, new ContainerStopParameters { WaitBeforeKillSeconds = 5 }, stopCts.Token).ConfigureAwait(false);
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }

        RecordAudit("lifecycle", agentName, threadKey, $"Stopped idle Docker sandbox '{container.ID}'.");
        return true;
    }

    private async Task<IList<ContainerListResponse>> ListSandboxContainersAsync(CancellationToken ct)
    {
        using var cts = LinkedTimeout(ct, 30);
        try
        {
            return await _docker.Containers.ListContainersAsync(
                new ContainersListParameters
                {
                    All = true,
                    Filters = new Dictionary<string, IDictionary<string, bool>>
                    {
                        ["label"] = new Dictionary<string, bool> { ["autoorg.sandbox=true"] = true }
                    }
                },
                cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not SandboxException)
        {
            throw WrapDockerError("list sandbox containers", ex);
        }
    }

    public Task<IReadOnlyList<SandboxLeaseRef>> ListLeasesAsync(string? agentName = null, CancellationToken ct = default)
        => _ctx.LeaseStore.ListAsync(agentName, ct);

    public async Task<IReadOnlyList<SandboxFileEntry>?> ListWorkspaceFilesAsync(string agentName, string threadKey, string relativePath = ".", CancellationToken ct = default)
    {
        if (_active.TryGetValue(ActiveKey(agentName, threadKey), out var sbx))
            return await sbx.ListFilesAsync(relativePath, ct).ConfigureAwait(false);

        var lease = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (lease?.WorkspaceArchiveFileId is not null && _ctx.FileStore is not null)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"aorg-dsbx-list-{Guid.NewGuid():N}");
            try
            {
                var data = await _ctx.FileStore.ReadBytesAsync(lease.WorkspaceArchiveScope ?? $"__sandbox__:{agentName}", lease.WorkspaceArchiveFileId, ct: ct).ConfigureAwait(false);
                if (data is null) return null;
                await SandboxConventions.ExtractTarGzToDirectoryAsync(data.Value.Bytes, tempDir, ct).ConfigureAwait(false);
                return LocalDirSandboxProvider.ListDirectoryEntries(tempDir, relativePath, "/workspace", new HashSet<string>(StringComparer.Ordinal));
            }
            finally { if (Directory.Exists(tempDir)) LocalDirSandboxProvider.DeleteDirectoryForce(tempDir); }
        }
        return null;
    }

    public async Task<(byte[] Bytes, string FileName)?> ReadWorkspaceFileAsync(string agentName, string threadKey, string relativePath, long maxBytes = 256 * 1024, CancellationToken ct = default)
    {
        if (_active.TryGetValue(ActiveKey(agentName, threadKey), out var sbx))
        {
            var bytes = await sbx.ReadFileBytesAsync(relativePath, maxBytes, ct).ConfigureAwait(false);
            return (bytes, Path.GetFileName(relativePath));
        }

        var lease = await _ctx.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (lease?.WorkspaceArchiveFileId is not null && _ctx.FileStore is not null)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"aorg-dsbx-read-{Guid.NewGuid():N}");
            try
            {
                var data = await _ctx.FileStore.ReadBytesAsync(lease.WorkspaceArchiveScope ?? $"__sandbox__:{agentName}", lease.WorkspaceArchiveFileId, ct: ct).ConfigureAwait(false);
                if (data is null) return null;
                await SandboxConventions.ExtractTarGzToDirectoryAsync(data.Value.Bytes, tempDir, ct).ConfigureAwait(false);
                var target = SandboxConventions.ResolveJailedPath(tempDir, relativePath);
                if (!File.Exists(target)) return null;
                var info = new FileInfo(target);
                if (info.Length > maxBytes)
                    throw new SandboxException(SandboxErrorCode.ProviderError, $"File '{relativePath}' exceeds preview limit of {maxBytes} bytes.");
                return (await File.ReadAllBytesAsync(target, ct).ConfigureAwait(false), info.Name);
            }
            finally { if (Directory.Exists(tempDir)) LocalDirSandboxProvider.DeleteDirectoryForce(tempDir); }
        }
        return null;
    }

    public IReadOnlyList<SandboxAuditEvent> GetAuditEvents(string? agentName = null, string? threadKey = null, int limit = 200)
        => _audit
            .Where(e => (string.IsNullOrWhiteSpace(agentName) || string.Equals(e.AgentName, agentName, StringComparison.Ordinal))
                     && (string.IsNullOrWhiteSpace(threadKey) || string.Equals(e.ThreadKey, threadKey, StringComparison.Ordinal)))
            .TakeLast(Math.Clamp(limit, 1, MaxAuditEvents))
            .ToList();

    public bool RevokeActiveIdentity(string agentName, string threadKey)
    {
        if (!_active.TryGetValue(ActiveKey(agentName, threadKey), out var sbx)) return false;
        sbx.RevokeHooks();
        RecordAudit("identity_revoke", agentName, threadKey, "Revoked active proxy & cloud identity lease tokens.");
        return true;
    }

    public ValueTask DisposeAsync()
    {
        foreach (var sbx in _active.Values) sbx.RevokeHooks();
        _active.Clear();
        if (_ownsClient) _docker.Dispose();
        foreach (var res in _ownedResources)
        {
            try { res.Dispose(); } catch { }
        }
        _ownedResources.Clear();
        return ValueTask.CompletedTask;
    }

    private static string ResolveContainerPath(string workdir, string relativePath)
        => SandboxConventions.ResolveJailedPosixPath(workdir, relativePath).AbsolutePath;

    private sealed class DockerSandbox : IInteractiveExecSandbox
    {
        private readonly DockerSandboxProvider _provider;
        private readonly SandboxProviderContext _ctx;
        private readonly SandboxProfileEntry _profile;
        private readonly string _containerName;
        private readonly string _volumeName;
        private readonly string _workdir;
        private readonly HashSet<string> _readOnlySet;
        private readonly HashSet<string> _roMountRels;
        private SandboxLeaseRef _lease;
        private SandboxRuntimeHooks? _hooks;

        public DockerSandbox(
            DockerSandboxProvider provider,
            SandboxProviderContext ctx,
            SandboxProfileEntry profile,
            string containerName,
            string volumeName,
            string workdir,
            HashSet<string> readOnlySet,
            HashSet<string> roMountRels,
            SandboxLeaseRef lease,
            SandboxRuntimeHooks? hooks)
        {
            _provider = provider;
            _ctx = ctx;
            _profile = profile;
            _containerName = containerName;
            _volumeName = volumeName;
            _workdir = workdir;
            _readOnlySet = readOnlySet;
            _roMountRels = roMountRels;
            _lease = lease;
            _hooks = hooks;
        }

        public string AgentName => _lease.AgentName;
        public string ThreadKey => _lease.ThreadKey;
        public string ProfileName => _lease.ProfileName;
        public string Backend => _lease.Backend;
        public string SandboxId => _lease.SandboxId;
        public string Workdir => _workdir;
        public SandboxLeaseRef CurrentLease => _lease;

        internal SandboxRuntimeHooks? ActiveHooks => Volatile.Read(ref _hooks);

        internal void RevokeHooks()
        {
            var h = Interlocked.Exchange(ref _hooks, null);
            try { h?.Revoke(); } catch { }
        }

        private void CheckNotReadOnly(string relativePath, bool checkDescendants = false)
        {
            var (_, rel) = SandboxConventions.ResolveJailedPosixPath(_workdir, relativePath);
            if (_readOnlySet.Contains(rel))
                throw new SandboxException(SandboxErrorCode.ReadOnlyViolation, $"Path '{relativePath}' is read-only.");
            if (checkDescendants)
            {
                var prefix = rel == "." ? "" : rel + "/";
                if (_readOnlySet.Any(ro => prefix.Length == 0 || ro.StartsWith(prefix, StringComparison.Ordinal)))
                    throw new SandboxException(SandboxErrorCode.ReadOnlyViolation, $"Directory '{relativePath}' contains read-only files.");
            }
        }

        private async Task TouchAsync(CancellationToken ct)
        {
            _lease = _lease with { LastActiveUtc = DateTimeOffset.UtcNow, State = "running" };
            await _ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
        }

        public async Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
        {
            var execDir = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? _workdir
                : ResolveContainerPath(_workdir, request.WorkingDirectory);

            var envMap = new Dictionary<string, string>(StringComparer.Ordinal);
            var hookKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_hooks is not null)
            {
                foreach (var (k, v) in _hooks.ContainerEnv)
                {
                    hookKeys.Add(k);
                    envMap[k] = v;
                }
            }
            var effectiveProxy = CloudSandboxHelpers.ResolveEffectiveExternalProxyUrl(_ctx.Binding, _profile, _hooks);
            if (!string.IsNullOrEmpty(effectiveProxy))
            {
                foreach (var pk in new[] { "HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy" })
                {
                    hookKeys.Add(pk);
                    envMap[pk] = effectiveProxy;
                }
            }
            if (request.ExtraEnv is { Count: > 0 })
                foreach (var (k, v) in request.ExtraEnv)
                    if (!hookKeys.Contains(k))
                        envMap[k] = v;
            var envList = envMap.Select(kv => $"{kv.Key}={kv.Value}").ToList();
            var shellCmd = _profile.PersistUserToolchains
                ? $"export PATH=\"${{AORG_TOOLS_PATH_PREFIX}}:$PATH\"; {request.Command}"
                : request.Command;

            var res = await _provider.ExecTextAsync(
                _containerName,
                ["sh", "-c", shellCmd],
                workingDir: execDir,
                env: envList,
                timeoutSec: request.TimeoutSeconds,
                ct: ct).ConfigureAwait(false);
            _provider.RecordAudit("exec", AgentName, ThreadKey,
                $"docker exec exit={res.ExitCode} ({res.DurationMs}ms): {(request.Command.Length <= 120 ? request.Command : request.Command[..120] + "...")}",
                new Dictionary<string, string> { ["exitCode"] = res.ExitCode.ToString(), ["durationMs"] = res.DurationMs.ToString() });
            await TouchAsync(ct).ConfigureAwait(false);
            return res;
        }

        public async Task<ISandboxProcess> StartProcessAsync(SandboxProcessRequest request, CancellationToken ct = default)
        {
            var execDir = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? _workdir
                : ResolveContainerPath(_workdir, request.WorkingDirectory);

            var envMap = new Dictionary<string, string>(StringComparer.Ordinal);
            var hookKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_hooks is not null)
            {
                foreach (var (k, v) in _hooks.ContainerEnv)
                {
                    hookKeys.Add(k);
                    envMap[k] = v;
                }
            }
            var effectiveProxy = CloudSandboxHelpers.ResolveEffectiveExternalProxyUrl(_ctx.Binding, _profile, _hooks);
            if (!string.IsNullOrEmpty(effectiveProxy))
            {
                foreach (var pk in new[] { "HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy" })
                {
                    hookKeys.Add(pk);
                    envMap[pk] = effectiveProxy;
                }
            }
            if (request.ExtraEnv is { Count: > 0 })
                foreach (var (k, v) in request.ExtraEnv)
                    if (!hookKeys.Contains(k))
                        envMap[k] = v;
            if (_profile.Credentials is { Count: > 0 })
                foreach (var cred in _profile.Credentials)
                    if (!string.IsNullOrWhiteSpace(cred.SecretEnv))
                        envMap.Remove(cred.SecretEnv);
            var envList = envMap.Select(kv => $"{kv.Key}={kv.Value}").ToList();

            var cmd = new List<string>();
            if (_profile.PersistUserToolchains)
            {
                cmd.Add("sh");
                cmd.Add("-c");
                cmd.Add("export PATH=\"${AORG_TOOLS_PATH_PREFIX}:$PATH\"; exec \"$@\"");
                cmd.Add("_");
            }
            cmd.Add(request.Command);
            if (request.Args is not null)
                cmd.AddRange(request.Args);

            string execId;
            MultiplexedStream stream;
            try
            {
                var created = await _provider._docker.Exec.ExecCreateContainerAsync(_containerName, new ContainerExecCreateParameters
                {
                    AttachStdin = true,
                    AttachStdout = true,
                    AttachStderr = true,
                    Tty = false,
                    WorkingDir = execDir,
                    Env = envList.Count > 0 ? envList : null,
                    Cmd = cmd
                }, ct).ConfigureAwait(false);
                execId = created.ID;
                stream = await _provider._docker.Exec.StartAndAttachContainerExecAsync(execId, tty: false, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not SandboxException)
            {
                throw _provider.WrapDockerError("start interactive container process", ex);
            }

            _provider.RecordAudit("exec", AgentName, ThreadKey,
                $"docker stdio process started: {(request.Command.Length <= 120 ? request.Command : request.Command[..120] + "...")}");
            await TouchAsync(ct).ConfigureAwait(false);
            return new DockerSandboxProcess(stream);
        }

        private sealed class DockerSandboxProcess : ISandboxProcess
        {
            private readonly MultiplexedStream _stream;
            private readonly Channel<string> _lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = false, SingleWriter = true });
            private readonly SemaphoreSlim _writeGate = new(1, 1);
            private readonly CancellationTokenSource _cts = new();
            private volatile bool _exited;
            private int _disposed;

            public DockerSandboxProcess(MultiplexedStream stream)
            {
                _stream = stream;
                _ = Task.Run(PumpOutputAsync);
            }

            public bool HasExited => _exited || Volatile.Read(ref _disposed) != 0;

            private async Task PumpOutputAsync()
            {
                var buf = new byte[8192];
                var charBuf = new char[8192];
                var decoder = Encoding.UTF8.GetDecoder();
                var pending = new StringBuilder();
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        var result = await _stream.ReadOutputAsync(buf, 0, buf.Length, _cts.Token).ConfigureAwait(false);
                        if (result.EOF) break;
                        if (result.Count <= 0) continue;
                        if (result.Target != MultiplexedStream.TargetStream.StandardOut) continue;

                        int chars = decoder.GetChars(buf, 0, result.Count, charBuf, 0, flush: false);
                        for (int i = 0; i < chars; i++)
                        {
                            char c = charBuf[i];
                            if (c == '\n')
                            {
                                if (pending.Length > 0 && pending[^1] == '\r')
                                    pending.Length--;
                                _lines.Writer.TryWrite(pending.ToString());
                                pending.Clear();
                            }
                            else
                            {
                                pending.Append(c);
                            }
                        }
                    }

                    int tail = decoder.GetChars([], 0, 0, charBuf, 0, flush: true);
                    if (tail > 0) pending.Append(charBuf, 0, tail);
                    if (pending.Length > 0)
                    {
                        if (pending[^1] == '\r') pending.Length--;
                        _lines.Writer.TryWrite(pending.ToString());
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
                    throw new IOException("Docker sandbox process has already exited.");
                var bytes = Encoding.UTF8.GetBytes(line + "\n");
                await _writeGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    using var cancelReg = ct.Register(() => { _ = KillAsync(); });
                    await _stream.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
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
                try { _stream.CloseWrite(); } catch { }
                try { _stream.Dispose(); } catch { }
                return Task.CompletedTask;
            }

            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                await KillAsync().ConfigureAwait(false);
                try { _cts.Dispose(); } catch { }
            }
        }

        public async Task<IReadOnlyList<SandboxFileEntry>> ListFilesAsync(string relativePath = ".", CancellationToken ct = default)
        {
            var cpath = ResolveContainerPath(_workdir, relativePath);
            var script = """
                d="$1"; w=$(cd "$2" && pwd -P)
                [ -d "$d" ] || { echo "NOT_FOUND" >&2; exit 44; }
                rp=$(cd "$d" 2>/dev/null && pwd -P) || exit 45
                case "$rp" in "$w"|"$w"/*) ;; *) exit 45 ;; esac
                for p in "$d"/* "$d"/.[!.]* "$d"/..?*; do
                  [ -e "$p" ] || continue
                  rel="${p#$w/}"
                  [ -d "$p" ] && t=d || t=f
                  sz=$(wc -c < "$p" 2>/dev/null || echo 0)
                  printf '%s\t%s\t%s\n' "$t" "$sz" "$rel"
                done
                """;
            var res = await _provider.ExecTextAsync(_containerName, ["sh", "-c", script, "_", cpath, _workdir.TrimEnd('/')], timeoutSec: 15, ct: ct).ConfigureAwait(false);
            if (res.ExitCode == 44)
                throw new SandboxException(SandboxErrorCode.NotFound, $"Directory '{relativePath}' not found.");
            if (res.ExitCode == 45)
                throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Directory '{relativePath}' escapes workspace via symlink.");
            if (res.ExitCode != 0)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"list_files failed: {res.Stderr}");

            var outList = new List<SandboxFileEntry>();
            foreach (var line in res.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('\t');
                if (parts.Length < 3) continue;
                var isDir = parts[0] == "d";
                long.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sz);
                var rel = parts[2].Trim();
                if (rel == ".aorg-archive-gen") continue;
                outList.Add(new SandboxFileEntry(rel, isDir, isDir ? 0 : sz, DateTimeOffset.UtcNow, _readOnlySet.Contains(rel)));
            }
            return outList.OrderBy(e => e.Path, StringComparer.Ordinal).ToList();
        }

        public async Task<byte[]> ReadFileBytesAsync(string relativePath, long maxBytes = 10 * 1024 * 1024, CancellationToken ct = default)
        {
            var cpath = ResolveContainerPath(_workdir, relativePath);
            var script = """
                f="$1"; w=$(cd "$2" && pwd -P); maxb="$3"
                [ ! -L "$f" ] || exit 45
                [ -f "$f" ] || exit 44
                rp=$(readlink -f "$f" 2>/dev/null) || exit 45
                case "$rp" in "$w"/*) ;; *) exit 45 ;; esac
                sz=$(wc -c < "$f")
                [ "$sz" -le "$maxb" ] || exit 47
                base64 "$f" | tr -d '\n'
                """;
            var res = await _provider.ExecTextAsync(
                _containerName,
                ["sh", "-c", script, "_", cpath, _workdir.TrimEnd('/'), maxBytes.ToString(CultureInfo.InvariantCulture)],
                timeoutSec: 30, ct: ct).ConfigureAwait(false);
            if (res.ExitCode == 44)
                throw new SandboxException(SandboxErrorCode.NotFound, $"File '{relativePath}' not found.");
            if (res.ExitCode == 45)
                throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Symlink or path-jail escape denied for '{relativePath}'.");
            if (res.ExitCode == 47)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"File '{relativePath}' exceeds max {maxBytes} bytes.");
            if (res.ExitCode != 0)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"read_file failed: {res.Stderr}");
            return Convert.FromBase64String(res.Stdout.Trim());
        }

        public async Task<string> ReadFileTextAsync(string relativePath, long maxBytes = 2 * 1024 * 1024, CancellationToken ct = default)
            => Encoding.UTF8.GetString(await ReadFileBytesAsync(relativePath, maxBytes, ct).ConfigureAwait(false));

        public async Task WriteFileBytesAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            CheckNotReadOnly(relativePath);
            var cpath = ResolveContainerPath(_workdir, relativePath);
            var script = """
                f="$1"; w=$(cd "$2" && pwd -P)
                [ ! -L "$f" ] || exit 45
                anc=$(dirname "$f")
                while [ ! -e "$anc" ] && [ "$anc" != "/" ]; do anc=$(dirname "$anc"); done
                [ ! -L "$anc" ] || exit 45
                rp=$(cd "$anc" 2>/dev/null && pwd -P) || exit 45
                case "$rp" in "$w"|"$w"/*) ;; *) exit 45 ;; esac
                if [ -e "$f" ] && [ ! -w "$f" ]; then exit 46; fi
                mkdir -p "$(dirname "$f")" && cat > "$f"
                """;
            var res = await _provider.ExecTextAsync(
                _containerName,
                ["sh", "-c", script, "_", cpath, _workdir.TrimEnd('/')],
                timeoutSec: 30,
                stdinBytes: bytes.ToArray(),
                ct: ct).ConfigureAwait(false);
            if (res.ExitCode == 45)
                throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Symlink write denied for '{relativePath}'.");
            if (res.ExitCode == 46)
                throw new SandboxException(SandboxErrorCode.ReadOnlyViolation, $"Path '{relativePath}' is read-only.");
            if (res.ExitCode != 0)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"write_file failed: {res.Stderr}");
            await TouchAsync(ct).ConfigureAwait(false);
        }

        public Task WriteFileTextAsync(string relativePath, string content, CancellationToken ct = default)
            => WriteFileBytesAsync(relativePath, Encoding.UTF8.GetBytes(content), ct);

        public async Task<bool> EditFileAsync(string relativePath, string oldText, string newText, CancellationToken ct = default)
        {
            CheckNotReadOnly(relativePath);
            var text = await ReadFileTextAsync(relativePath, ct: ct).ConfigureAwait(false);
            int idx = text.IndexOf(oldText, StringComparison.Ordinal);
            if (idx < 0) return false;
            await WriteFileTextAsync(relativePath, text[..idx] + newText + text[(idx + oldText.Length)..], ct).ConfigureAwait(false);
            return true;
        }

        public async Task<bool> DeleteFileAsync(string relativePath, CancellationToken ct = default)
        {
            CheckNotReadOnly(relativePath, checkDescendants: true);
            var cpath = ResolveContainerPath(_workdir, relativePath);
            if (string.Equals(cpath.TrimEnd('/'), _workdir.TrimEnd('/'), StringComparison.Ordinal))
                throw new SandboxException(SandboxErrorCode.PathJailViolation, "Cannot delete workspace root.");
            var script = """
                f="$1"; w=$(cd "$2" && pwd -P)
                [ -e "$f" ] || [ -L "$f" ] || exit 44
                anc=$(dirname "$f")
                rp=$(cd "$anc" 2>/dev/null && pwd -P) || exit 45
                case "$rp" in "$w"|"$w"/*) ;; *) exit 45 ;; esac
                rm -rf "$f"
                """;
            var res = await _provider.ExecTextAsync(
                _containerName,
                ["sh", "-c", script, "_", cpath, _workdir.TrimEnd('/')],
                timeoutSec: 15, ct: ct).ConfigureAwait(false);
            if (res.ExitCode == 44) return false;
            if (res.ExitCode == 45)
                throw new SandboxException(SandboxErrorCode.PathJailViolation, $"Delete path '{relativePath}' escapes workspace via symlink.");
            if (res.ExitCode != 0)
                throw new SandboxException(SandboxErrorCode.ProviderError, $"delete_file failed: {res.Stderr}");
            await TouchAsync(ct).ConfigureAwait(false);
            return true;
        }

        public Task<byte[]> ExportWorkspaceTarGzAsync(CancellationToken ct = default)
            => _provider.ExportTarGzFromContainerAsync(_containerName, _workdir, _roMountRels, ct);

        public Task ImportWorkspaceTarGzAsync(ReadOnlyMemory<byte> tarGzBytes, CancellationToken ct = default)
            => _provider.ImportTarGzIntoContainerAsync(_containerName, _workdir, tarGzBytes, ct);

        public async Task<SandboxLeaseRef> SnapshotAsync(CancellationToken ct = default)
        {
            string? archiveId = _lease.WorkspaceArchiveFileId;
            string? archiveScope = _lease.WorkspaceArchiveScope;
            if (_ctx.FileStore is not null && string.Equals(_ctx.Binding.WorkspaceArchive, "filestore", StringComparison.OrdinalIgnoreCase))
            {
                var tarGz = await ExportWorkspaceTarGzAsync(ct).ConfigureAwait(false);
                archiveScope = SandboxConventions.ArchiveScope(AgentName, _ctx.OrgScope);
                var stored = await _ctx.FileStore.PutBytesAsync(archiveScope, tarGz, "application/gzip",
                    $"{SandboxConventions.SafeToken(ThreadKey)}.tar.gz", ct).ConfigureAwait(false);
                archiveId = stored.Id;
                await _provider.WriteContainerArchiveGenAsync(_containerName, _workdir, archiveId, ct).ConfigureAwait(false);
            }

            string? snapId = _lease.SnapshotId;
            if (_ctx.Binding.SnapshotOnIdle)
            {
                var tag = $"aorg-sbx-snap:{SandboxId}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
                try
                {
                    var (repo, tagPart) = SplitRepoTag(tag);
                    using var commitCts = LinkedTimeout(ct, 60);
                    await _provider._docker.Images.CommitContainerChangesAsync(new CommitContainerChangesParameters
                    {
                        ContainerID = _containerName,
                        RepositoryName = repo,
                        Tag = tagPart
                    }, commitCts.Token).ConfigureAwait(false);
                    snapId = tag;
                }
                catch { /* best-effort snapshot commit */ }
            }

            _lease = _lease with
            {
                State = "snapshotted",
                SnapshotId = snapId,
                WorkspaceArchiveFileId = archiveId,
                WorkspaceArchiveScope = archiveScope,
                LastActiveUtc = DateTimeOffset.UtcNow
            };
            await _ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
            _provider.RecordAudit("snapshot", AgentName, ThreadKey,
                $"Snapshotted Docker sandbox '{_containerName}' -> image={snapId ?? "none"}, archive={archiveId ?? "none"}.",
                new Dictionary<string, string> { ["snapshotId"] = snapId ?? "", ["archiveFileId"] = archiveId ?? "" });
            return _lease;
        }

        public async Task DestroyAsync(bool purgeWorkspace = false, CancellationToken ct = default)
        {
            RevokeHooks();
            await _provider.RemoveContainerIgnoreNotFoundAsync(_containerName, ct).ConfigureAwait(false);
            if (purgeWorkspace)
            {
                await _provider.RemoveVolumeIgnoreNotFoundAsync(_volumeName, ct).ConfigureAwait(false);
                foreach (var roVol in LoadReadOnlyVolumesFromLease(_lease))
                    await _provider.RemoveVolumeIgnoreNotFoundAsync(roVol, ct).ConfigureAwait(false);
                await _ctx.LeaseStore.DeleteAsync(AgentName, ThreadKey, ct).ConfigureAwait(false);
            }
            else
            {
                _lease = _lease with { State = "terminated", LastActiveUtc = DateTimeOffset.UtcNow };
                await _ctx.LeaseStore.SaveAsync(_lease, ct).ConfigureAwait(false);
            }
            _provider.RecordAudit("lifecycle", AgentName, ThreadKey, $"Destroyed Docker sandbox '{_containerName}' (purge={purgeWorkspace}).");
        }

        public ValueTask DisposeAsync()
        {
            RevokeHooks();
            return ValueTask.CompletedTask;
        }
    }
}
