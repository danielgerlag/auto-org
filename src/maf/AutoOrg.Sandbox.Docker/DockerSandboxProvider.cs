using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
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
    public static void Register() => Register(RuntimeProviders.Global);

    public static void Register(RuntimeProviders providers)
    {
        providers.RegisterSandbox("docker", ctx => new DockerSandboxProvider(ctx));
        providers.RegisterSandbox("oci", ctx => new DockerSandboxProvider(ctx));
    }
}

/// <summary>
/// Cross-OS portable OCI container sandbox provider powered by the official <c>Docker.DotNet</c> SDK
/// over <c>/var/run/docker.sock</c> (Linux/macOS), Windows named pipe (<c>npipe://./pipe/docker_engine</c>),
/// or <c>DOCKER_HOST</c> / <c>[sandboxes].docker_host</c> — no <c>docker</c> CLI required.
/// </summary>
public sealed class DockerSandboxProvider : SandboxProviderBase
{
    private readonly IDockerClient _docker;
    private readonly bool _ownsClient;
    private readonly bool _isRemoteHost;
    private readonly List<IDisposable> _ownedResources = [];
    private readonly string _endpointDescription;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _profileBuildLocks = new(StringComparer.Ordinal);
    private const string InternalNetworkName = "aorg-sbx-internal";

    public override string BackendName => "docker";
    public override string BackendDescription => $"docker ({_endpointDescription})";

    public DockerSandboxProvider(SandboxProviderContext ctx) : base(ctx)
    {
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
        : base(ctx)
    {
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

    private static string VolumeNameOf(string sandboxId) => $"aorg-ws-{sandboxId["aorg-sbx-".Length..]}";

    private protected override async Task<SandboxAcquireResult> AcquireUnderGateAsync(
        string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct)
    {
        var profileHash = SandboxConventions.ComputeProfileHash(profile, Context.BaseDirectory);
        var existingLease = await Context.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        var sandboxId = existingLease?.SandboxId ?? SandboxConventions.ComputeSandboxId(BackendName, agentName, threadKey, Context.OrgScope);
        var containerName = sandboxId;
        var volumeName = VolumeNameOf(sandboxId);
        var workdir = string.IsNullOrWhiteSpace(profile.Workdir) ? "/workspace" : profile.Workdir;

        bool created = existingLease is null;
        bool hydrated = false;
        int migrationCount = existingLease?.MigrationCount ?? 0;

        var image = await EnsureProfileImageAsync(profile, profileHash, ct).ConfigureAwait(false);
        var (containerExists, containerRunning) = await InspectContainerRunningAsync(containerName, ct).ConfigureAwait(false);
        var (hooks, hooksMinted) = ReuseOrMintHooks(profile, agentName, threadKey, profileHash, sandboxId,
            stillRunning: !created && containerExists && containerRunning);
        bool createdContainer = false, createdVolume = false;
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

            var readOnlySet = CloudSandboxHelpers.LoadReadOnlyPaths(existingLease);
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
                        createdVolume = true;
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
                var roMounts = ResolveReadOnlyBindMounts(profile, workdir, requireSources: true);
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

                var customNetwork = Context.Binding.Options?.GetValueOrDefault("docker_network")?.Trim();
                var externalProxyUrl = Context.Binding.Options?.GetValueOrDefault("external_proxy_url")?.Trim();
                var proxyPublicUrl = Context.Binding.Options?.GetValueOrDefault("proxy_public_url")?.Trim();
                var customProxyHost = Context.Binding.Options?.GetValueOrDefault("proxy_host")?.Trim();
                var hasCustomProxyEndpoint = !string.IsNullOrEmpty(customProxyHost) || !string.IsNullOrEmpty(proxyPublicUrl);
                var egressEnforced = TryParseBoolOption(Context.Binding.Options, "egress_enforced") == true;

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

                if (CloudSandboxHelpers.ResolveEffectiveExternalProxyUrl(Context.Binding, profile, hooks) is { Length: > 0 } effectiveProxyUrl)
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
                createdContainer = true;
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
            if (existingLease is { WorkspaceArchiveFileId: { Length: > 0 } archiveId } && Context.FileStore is not null
                && !string.Equals(await ReadContainerArchiveGenAsync(containerName, workdir, ct).ConfigureAwait(false), archiveId, StringComparison.Ordinal)
                && await LoadArchiveAsync(existingLease, ct).ConfigureAwait(false) is { } tarGz)
            {
                await ClearContainerWorkspaceForHydrationAsync(containerName, workdir, roMountRels, ct).ConfigureAwait(false);
                await ImportTarGzIntoContainerAsync(containerName, workdir, tarGz, ct).ConfigureAwait(false);
                await WriteContainerArchiveGenAsync(containerName, workdir, archiveId, ct).ConfigureAwait(false);
                hydrated = true;
                migrationCount = CountMigrations(existingLease);
                RecordAudit("hydrate", agentName, threadKey,
                    $"Hydrated Docker sandbox '{containerName}' from archive '{archiveId}' (migrations={migrationCount}).",
                    new Dictionary<string, string> { ["archiveFileId"] = archiveId, ["fromNode"] = existingLease.HostNode });
            }

            if (!containerExists && (created || !volumeExisted) && !hydrated && profile.SeedFiles is { Count: > 0 })
                await SeedFilesIntoContainerAsync(containerName, workdir, profile, readOnlySet, ct).ConfigureAwait(false);

            await ProvisionProxyCaAsync(hooks, $"Docker sandbox '{containerName}'",
                req => ExecTextAsync(containerName, ["sh", "-c", req.Command], workingDir: workdir, timeoutSec: req.TimeoutSeconds, ct: ct)).ConfigureAwait(false);

            var meta = new Dictionary<string, string>
            {
                ["container"] = containerName,
                ["volume"] = volumeName,
                ["image"] = image
            };
            CloudSandboxHelpers.StoreReadOnlyPaths(meta, readOnlySet);
            if (roVolumeNames.Count > 0)
                meta["roVolumes"] = JsonSerializer.Serialize(roVolumeNames.OrderBy(x => x, StringComparer.Ordinal));

            var lease = BuildLease(agentName, threadKey, profile, profileHash, sandboxId, existingLease, migrationCount, meta);
            await Context.LeaseStore.SaveAsync(lease, ct).ConfigureAwait(false);
            var sbx = new DockerSandbox(this, profile, containerName, readOnlySet, roMountRels, lease, hooks);
            Activate(sbx);
            RecordAudit("lifecycle", agentName, threadKey,
                created ? $"Created Docker sandbox '{containerName}' (image={image})."
                        : hydrated ? $"Migrated & hydrated Docker sandbox '{containerName}' on node '{Context.HostNodeId}'."
                                   : $"Reattached Docker sandbox '{containerName}'.",
                new Dictionary<string, string> { ["container"] = containerName, ["image"] = image, ["hydrated"] = hydrated.ToString() });
            return new SandboxAcquireResult(sbx, lease, created, hydrated);
        }
        catch
        {
            if (hooksMinted) RevokeQuietly(hooks);
            // Seeding only runs for a new container or volume, so a leftover one would make the next acquire skip it.
            if (createdContainer)
                try { await RemoveContainerIgnoreNotFoundAsync(containerName, CancellationToken.None).ConfigureAwait(false); } catch { }
            if (createdVolume)
                try { await RemoveVolumeIgnoreNotFoundAsync(volumeName, CancellationToken.None).ConfigureAwait(false); } catch { }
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

    private List<(string HostSrc, string ContainerDest, string RelPath)> ResolveReadOnlyBindMounts(
        SandboxProfileEntry profile, string workdir, bool requireSources = false)
    {
        var mounts = new List<(string, string, string)>();
        if (profile.SeedFiles is null) return mounts;
        foreach (var sf in profile.SeedFiles)
        {
            if (!sf.ReadOnly || string.IsNullOrWhiteSpace(sf.SourcePath)) continue;
            var srcFull = SandboxConventions.ResolvePath(sf.SourcePath, Context.BaseDirectory);
            if (!Directory.Exists(srcFull) && !File.Exists(srcFull))
            {
                if (requireSources) throw CloudSandboxHelpers.SeedSourceNotFound(sf);
                continue;
            }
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
                    var scriptPath = SandboxConventions.ResolvePath(profile.SetupScript, Context.BaseDirectory);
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
            var dcPath = SandboxConventions.ResolvePath(profile.DevcontainerPath, Context.BaseDirectory);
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
            var stagingFull = Path.GetFullPath(staging);
            // Host readonly seeds are kernel-enforced via `:ro` mounts (bind mount locally, daemon-side named volume on remote hosts).
            var stagedSeeds = profile.SeedFiles!.Where(sf => !sf.ReadOnly || string.IsNullOrWhiteSpace(sf.SourcePath));
            await SandboxWorkspaceFiles.CopySeedFilesAsync(Context, stagedSeeds, workdir, stagingFull, (file, seed) =>
            {
                anyCopied = true;
                if (seed.ReadOnly) readOnlySet.Add(SandboxWorkspaceFiles.RelativePosixPath(stagingFull, file));
            }, ct).ConfigureAwait(false);

            if (anyCopied)
            {
                var tarGz = await SandboxConventions.CreateTarGzFromDirectoryAsync(staging, ct).ConfigureAwait(false);
                await ImportTarGzIntoContainerAsync(containerName, workdir, tarGz, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            SandboxWorkspaceFiles.DeleteDirectoryForce(staging);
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
            stdinBytes: SandboxArchive.WithoutRootEntry(tarGz).ToArray(),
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

    internal override async Task DestroyBackendAsync(SandboxLeaseRef lease, bool purgeWorkspace, CancellationToken ct)
    {
        await RemoveContainerIgnoreNotFoundAsync(lease.SandboxId, ct).ConfigureAwait(false);
        if (!purgeWorkspace) return;
        await RemoveVolumeIgnoreNotFoundAsync(
            lease.Metadata?.GetValueOrDefault("volume") ?? VolumeNameOf(lease.SandboxId), ct).ConfigureAwait(false);
        foreach (var roVol in LoadReadOnlyVolumesFromLease(lease))
            await RemoveVolumeIgnoreNotFoundAsync(roVol, ct).ConfigureAwait(false);
    }

    public override async Task<int> ReapIdleAsync(TimeSpan idleTtl, bool snapshotOnIdle, CancellationToken ct = default)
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
            var sandboxId = SandboxConventions.ComputeSandboxId(BackendName, agentName, threadKey, Context.OrgScope);
            if (!string.Equals(containerName, sandboxId, StringComparison.Ordinal))
                continue;

            if (IsTurnActive(agentName, threadKey) || IsGateHeld(agentName, threadKey)) continue;
            await using var ownership = await LockOwnershipAsync(agentName, threadKey, ct).ConfigureAwait(false);
            using var gate = TryEnterGate(agentName, threadKey);
            if (gate is null || IsTurnActive(agentName, threadKey)) continue;
            if (await ReapContainerAsync(container, sandboxId, agentName, threadKey, cutoff, snapshotOnIdle, ct).ConfigureAwait(false))
            {
                Deactivate(agentName, threadKey)?.RevokeHooks();
                reaped++;
            }
        }
        return reaped + await ReleaseOrphanedHandlesAsync(ct).ConfigureAwait(false);
    }

    private async Task<bool> ReapContainerAsync(
        ContainerListResponse container, string sandboxId, string agentName, string threadKey,
        DateTimeOffset cutoff, bool snapshotOnIdle, CancellationToken ct)
    {
        var lease = await Context.LeaseStore.LoadAsync(agentName, threadKey, ct).ConfigureAwait(false);
        if (lease is not null && (lease.SandboxId != sandboxId || lease.Backend != BackendName))
            return false;

        var volumeName = VolumeNameOf(sandboxId);
        if (lease is not null && !string.IsNullOrWhiteSpace(lease.HostNode) && lease.HostNode != Context.HostNodeId)
        {
            await RemoveContainerIgnoreNotFoundAsync(container.ID, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(lease.WorkspaceArchiveFileId))
                await RemoveVolumeIgnoreNotFoundAsync(volumeName, ct).ConfigureAwait(false);
            RecordAudit("lifecycle", agentName, threadKey,
                $"Removed migrated Docker sandbox '{container.ID}' from node '{Context.HostNodeId}'.");
            return true;
        }

        var lastActive = lease is null
            ? new DateTimeOffset(DateTime.SpecifyKind(container.Created, DateTimeKind.Utc))
            : lease.LastActiveUtc;
        if (lastActive is null || lastActive >= cutoff || (lease is not null && lease.HostNode != Context.HostNodeId)
            || !(await InspectContainerRunningAsync(container.ID, ct).ConfigureAwait(false)).Running)
            return false;

        if (snapshotOnIdle && lease is not null)
        {
            if (Context.Binding.ProfileMap.TryGetValue(lease.ProfileName, out var profile))
            {
                var workdir = string.IsNullOrWhiteSpace(profile.Workdir) ? "/workspace" : profile.Workdir;
                HashSet<string> readOnlySet = [];
                var roMountRels = CollectReadOnlyMountRels(profile, workdir, readOnlySet);
                var sandbox = new DockerSandbox(this, profile, container.ID, readOnlySet, roMountRels, lease, null);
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

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);
        if (_ownsClient) _docker.Dispose();
        foreach (var res in _ownedResources)
        {
            try { res.Dispose(); } catch { }
        }
        _ownedResources.Clear();
    }

    private sealed class DockerSandbox(
        DockerSandboxProvider owner,
        SandboxProfileEntry profile,
        string containerName,
        HashSet<string> readOnlySet,
        HashSet<string> roMountRels,
        SandboxLeaseRef lease,
        SandboxRuntimeHooks? hooks) : ShellSandbox(owner, profile, readOnlySet, lease, hooks), IInteractiveExecSandbox
    {
        private readonly DockerSandboxProvider _provider = owner;

        protected override Task<SandboxExecResult> RunFileCommandAsync(string command, CancellationToken ct)
            => _provider.ExecTextAsync(containerName, ["sh", "-c", command], timeoutSec: 30, ct: ct);

        // Docker streams the content over stdin, so a write is not limited by the maximum argument length.
        protected override Task<SandboxExecResult> RunWriteCommandAsync(string target, ReadOnlyMemory<byte> bytes, CancellationToken ct)
            => _provider.ExecTextAsync(containerName, ["sh", "-c", CloudSandboxHelpers.BuildJailedWriteCmd(Workdir, target, "cat")],
                timeoutSec: 30, stdinBytes: bytes.ToArray(), ct: ct);

        protected override Task OnWorkspaceChangedAsync(CancellationToken ct) => TouchLeaseAsync(ct);

        /// <summary>
        /// Per-exec variables. The container already carries the profile environment; callers cannot override hook
        /// variables or pass a credential secret through.
        /// </summary>
        private List<string> BuildExecEnv(IReadOnlyDictionary<string, string>? extraEnv)
        {
            var activeHooks = ActiveHooks;
            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in activeHooks?.ContainerEnv ?? new Dictionary<string, string>())
                env[k] = v;
            if (CloudSandboxHelpers.ResolveEffectiveExternalProxyUrl(Context.Binding, Profile, activeHooks) is { Length: > 0 } effectiveProxy)
                foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy" })
                    env[name] = effectiveProxy;
            var hookKeys = new HashSet<string>(env.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in extraEnv ?? new Dictionary<string, string>())
                if (!hookKeys.Contains(k))
                    env[k] = v;
            foreach (var cred in Profile.Credentials ?? [])
                if (!string.IsNullOrWhiteSpace(cred.SecretEnv))
                    env.Remove(cred.SecretEnv);
            return env.Select(kv => $"{kv.Key}={kv.Value}").ToList();
        }

        public override async Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
        {
            var shellCmd = Profile.PersistUserToolchains
                ? $"export PATH=\"${{AORG_TOOLS_PATH_PREFIX}}:$PATH\"; {request.Command}"
                : request.Command;

            var res = await _provider.ExecTextAsync(
                containerName,
                ["sh", "-c", shellCmd],
                workingDir: ResolveExecDirectory(request.WorkingDirectory),
                env: BuildExecEnv(request.ExtraEnv),
                timeoutSec: request.TimeoutSeconds,
                ct: ct).ConfigureAwait(false);
            _provider.RecordAudit("exec", AgentName, ThreadKey,
                $"docker exec exit={res.ExitCode} ({res.DurationMs}ms): {(request.Command.Length <= 120 ? request.Command : request.Command[..120] + "...")}",
                new Dictionary<string, string> { ["exitCode"] = res.ExitCode.ToString(), ["durationMs"] = res.DurationMs.ToString() });
            await TouchLeaseAsync(ct).ConfigureAwait(false);
            return res;
        }

        public async Task<ISandboxProcess> StartProcessAsync(SandboxProcessRequest request, CancellationToken ct = default)
        {
            var envList = BuildExecEnv(request.ExtraEnv);
            var cmd = new List<string>();
            if (Profile.PersistUserToolchains)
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
                var created = await _provider._docker.Exec.ExecCreateContainerAsync(containerName, new ContainerExecCreateParameters
                {
                    AttachStdin = true,
                    AttachStdout = true,
                    AttachStderr = true,
                    Tty = false,
                    WorkingDir = ResolveExecDirectory(request.WorkingDirectory),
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
            await TouchLeaseAsync(ct).ConfigureAwait(false);
            return new DockerSandboxProcess(stream);
        }

        private sealed class DockerSandboxProcess : StreamSandboxProcess
        {
            private readonly MultiplexedStream _stream;

            public DockerSandboxProcess(MultiplexedStream stream) : base("Docker")
            {
                _stream = stream;
                StartPump();
            }

            protected override async Task PumpOutputAsync(Action<string> onLine, CancellationToken stopping)
            {
                var buf = new byte[8192];
                var charBuf = new char[8192];
                var decoder = Encoding.UTF8.GetDecoder();
                var pending = new StringBuilder();
                void EmitPending()
                {
                    if (pending.Length > 0 && pending[^1] == '\r') pending.Length--;
                    onLine(pending.ToString());
                    pending.Clear();
                }

                while (!stopping.IsCancellationRequested)
                {
                    var result = await _stream.ReadOutputAsync(buf, 0, buf.Length, stopping).ConfigureAwait(false);
                    if (result.EOF) break;
                    if (result.Count <= 0) continue;
                    if (result.Target != MultiplexedStream.TargetStream.StandardOut) continue;

                    int chars = decoder.GetChars(buf, 0, result.Count, charBuf, 0, flush: false);
                    for (int i = 0; i < chars; i++)
                    {
                        if (charBuf[i] == '\n') EmitPending();
                        else pending.Append(charBuf[i]);
                    }
                }

                int tail = decoder.GetChars([], 0, 0, charBuf, 0, flush: true);
                if (tail > 0) pending.Append(charBuf, 0, tail);
                if (pending.Length > 0) EmitPending();
            }

            protected override Task SendAsync(byte[] bytes, CancellationToken ct)
                => _stream.WriteAsync(bytes, 0, bytes.Length, ct);

            protected override void Abort()
            {
                try { _stream.CloseWrite(); } catch { }
                try { _stream.Dispose(); } catch { }
            }
        }

        // The mounted read-only seeds and the archive marker stay out of the archive.
        public override Task<byte[]> ExportWorkspaceTarGzAsync(CancellationToken ct = default)
            => _provider.ExportTarGzFromContainerAsync(containerName, Workdir, roMountRels, ct);

        public override Task ImportWorkspaceTarGzAsync(ReadOnlyMemory<byte> tarGzBytes, CancellationToken ct = default)
            => _provider.ImportTarGzIntoContainerAsync(containerName, Workdir, tarGzBytes, ct);

        public override async Task<SandboxLeaseRef> SnapshotAsync(CancellationToken ct = default)
        {
            string? archiveId = CurrentLease.WorkspaceArchiveFileId;
            string? archiveScope = CurrentLease.WorkspaceArchiveScope;
            if (_provider.ArchivesToFileStore)
            {
                var tarGz = await ExportWorkspaceTarGzAsync(ct).ConfigureAwait(false);
                (archiveId, archiveScope) = await _provider.StoreArchiveAsync(AgentName, ThreadKey, tarGz, ct).ConfigureAwait(false);
                await _provider.WriteContainerArchiveGenAsync(containerName, Workdir, archiveId, ct).ConfigureAwait(false);
            }

            string? snapId = CurrentLease.SnapshotId;
            if (Context.Binding.SnapshotOnIdle)
            {
                var tag = $"aorg-sbx-snap:{SandboxId}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
                try
                {
                    var (repo, tagPart) = SplitRepoTag(tag);
                    using var commitCts = LinkedTimeout(ct, 60);
                    await _provider._docker.Images.CommitContainerChangesAsync(new CommitContainerChangesParameters
                    {
                        ContainerID = containerName,
                        RepositoryName = repo,
                        Tag = tagPart
                    }, commitCts.Token).ConfigureAwait(false);
                    snapId = tag;
                }
                catch { /* best-effort snapshot commit */ }
            }

            UpdateLease(CurrentLease with
            {
                State = "snapshotted",
                SnapshotId = snapId,
                WorkspaceArchiveFileId = archiveId,
                WorkspaceArchiveScope = archiveScope,
                LastActiveUtc = DateTimeOffset.UtcNow
            });
            await Context.LeaseStore.SaveAsync(CurrentLease, ct).ConfigureAwait(false);
            _provider.RecordAudit("snapshot", AgentName, ThreadKey,
                $"Snapshotted Docker sandbox '{containerName}' -> image={snapId ?? "none"}, archive={archiveId ?? "none"}.",
                new Dictionary<string, string> { ["snapshotId"] = snapId ?? "", ["archiveFileId"] = archiveId ?? "" });
            return CurrentLease;
        }
    }
}
