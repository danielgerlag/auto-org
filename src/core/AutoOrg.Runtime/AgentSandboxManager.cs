using System.Net;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

/// <summary>
/// High-level runtime coordinator that owns the configured <see cref="IAgentSandboxProvider"/>,
/// optional <see cref="SandboxEgressProxy"/>, and optional <see cref="SandboxIdentityBroker"/>.
/// Shared by `OrgFabricEngine`, `CopilotSdkAgentHost`, `AutoOrg.Server`, and `MissionHost`.
/// </summary>
public sealed class AgentSandboxManager : IAsyncDisposable
{
    public SandboxBindingEntry Binding { get; }
    public IAgentSandboxProvider Provider { get; }
    public ISandboxLeaseStore LeaseStore { get; }
    public SandboxEgressProxy? EgressProxy { get; private set; }
    public SandboxIdentityBroker? IdentityBroker { get; private set; }
    public string HostNodeId { get; }

    private readonly object _servicesLock = new();
    private readonly Action<SandboxAuditEvent>? _onAudit;

    private AgentSandboxManager(
        SandboxBindingEntry binding,
        string? baseDirectory,
        ISandboxLeaseStore leaseStore,
        IFileStore? fileStore,
        string hostNodeId,
        Action<SandboxAuditEvent>? onAudit)
    {
        Binding = binding;
        LeaseStore = leaseStore;
        HostNodeId = hostNodeId;
        _onAudit = onAudit;

        var ctx = new SandboxProviderContext(
            Binding: binding,
            BaseDirectory: baseDirectory,
            LeaseStore: leaseStore,
            FileStore: fileStore,
            HostNodeId: hostNodeId,
            OnAuditEvent: onAudit,
            AttachRuntimeHooks: AttachRuntimeHooks);
        Provider = AgentSandboxFactory.Create(ctx);
    }

    public static AgentSandboxManager? TryCreate(
        SandboxBindingEntry? binding,
        string? baseDirectory,
        IAgentThreadStore threads,
        IFileStore? fileStore,
        string? hostNodeId = null,
        Action<SandboxAuditEvent>? onAudit = null)
    {
        if (binding is null) return null;
        var node = string.IsNullOrWhiteSpace(hostNodeId)
            ? (Environment.GetEnvironmentVariable("AORG_NODE_ID") ?? Environment.MachineName)
            : hostNodeId;
        var leaseStore = new ThreadBackedSandboxLeaseStore(threads);
        return new AgentSandboxManager(binding, baseDirectory, leaseStore, fileStore, node, onAudit);
    }

    public SandboxProfileEntry? TryGetProfile(string profileName)
        => Binding.ProfileMap.TryGetValue(profileName, out var p) ? p : null;

    public Task<SandboxAcquireResult> AcquireAsync(string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct = default)
        => Provider.AcquireAsync(agentName, threadKey, profile, ct);

    public Task<SandboxLeaseRef?> SnapshotAsync(string agentName, string threadKey, CancellationToken ct = default)
        => Provider.SnapshotAsync(agentName, threadKey, ct);

    public Task<bool> DestroyAsync(string agentName, string threadKey, bool purgeWorkspace = false, CancellationToken ct = default)
        => Provider.DestroyAsync(agentName, threadKey, purgeWorkspace, ct);

    public Task<int> ReapIdleAsync(CancellationToken ct = default)
        => Provider.ReapIdleAsync(TimeSpan.FromMinutes(Binding.IdleTtlMinutes), Binding.SnapshotOnIdle, ct);

    private SandboxRuntimeHooks? AttachRuntimeHooks(SandboxProfileEntry profile, string agentName, string threadKey)
    {
        bool needsProxy = string.Equals(profile.Egress, "proxy_only", StringComparison.OrdinalIgnoreCase)
                          || (profile.Credentials is { Count: > 0 });
        bool needsIdentity = profile.CloudIdentity is not null
                             && (!string.IsNullOrWhiteSpace(profile.CloudIdentity.AwsRoleArn)
                                 || !string.IsNullOrWhiteSpace(profile.CloudIdentity.AzureManagedIdentityClientId)
                                 || !string.IsNullOrWhiteSpace(profile.CloudIdentity.GcpServiceAccount));
        if (!needsProxy && !needsIdentity) return null;

        bool isContainerBackend = Binding.Backend.Trim().ToLowerInvariant() is "docker" or "oci";
        var bindAddr = isContainerBackend ? IPAddress.Any : IPAddress.Loopback;
        var containerHost = isContainerBackend ? "host.docker.internal" : "127.0.0.1";

        string? proxyToken = null;
        string? identityToken = null;
        var containerEnv = new Dictionary<string, string>(StringComparer.Ordinal);
        var hostEnv = new Dictionary<string, string>(StringComparer.Ordinal);

        if (needsProxy)
        {
            var proxy = EnsureEgressProxy(bindAddr);
            proxyToken = proxy.RegisterLease(agentName, threadKey, profile);
            var cUrl = proxy.BuildProxyUrl(proxyToken, containerHost);
            var hUrl = proxy.BuildProxyUrl(proxyToken, "127.0.0.1");
            containerEnv["HTTP_PROXY"] = cUrl;
            containerEnv["HTTPS_PROXY"] = cUrl;
            containerEnv["http_proxy"] = cUrl;
            containerEnv["https_proxy"] = cUrl;
            hostEnv["HTTP_PROXY"] = hUrl;
            hostEnv["HTTPS_PROXY"] = hUrl;
            hostEnv["http_proxy"] = hUrl;
            hostEnv["https_proxy"] = hUrl;
        }

        if (needsIdentity && profile.CloudIdentity is { } idCfg)
        {
            var broker = EnsureIdentityBroker(bindAddr);
            identityToken = broker.RegisterLease(agentName, threadKey, idCfg);
            foreach (var (k, v) in broker.BuildSandboxEnv(identityToken, idCfg, containerHost))
                containerEnv[k] = v;
            foreach (var (k, v) in broker.BuildSandboxEnv(identityToken, idCfg, "127.0.0.1"))
                hostEnv[k] = v;

            // Ensure cloud SDK calls to the local identity broker bypass HTTP_PROXY / HTTPS_PROXY!
            var existingNoProxy = profile.Env?.GetValueOrDefault("NO_PROXY") ?? profile.Env?.GetValueOrDefault("no_proxy") ?? "";
            var bypass = string.IsNullOrWhiteSpace(existingNoProxy)
                ? "127.0.0.1,localhost,host.docker.internal"
                : $"{existingNoProxy},127.0.0.1,localhost,host.docker.internal";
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
        return new SandboxRuntimeHooks(leaseTok, containerEnv, hostEnv, Revoke);
    }

    private SandboxEgressProxy EnsureEgressProxy(IPAddress bindAddress)
    {
        if (EgressProxy is not null) return EgressProxy;
        lock (_servicesLock)
        {
            EgressProxy ??= new SandboxEgressProxy(bindAddress, 0, _onAudit);
            return EgressProxy;
        }
    }

    private SandboxIdentityBroker EnsureIdentityBroker(IPAddress bindAddress)
    {
        if (IdentityBroker is not null) return IdentityBroker;
        lock (_servicesLock)
        {
            IdentityBroker ??= new SandboxIdentityBroker(bindAddress, 0, onAudit: _onAudit);
            return IdentityBroker;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Provider.DisposeAsync().ConfigureAwait(false);
        if (EgressProxy is not null) await EgressProxy.DisposeAsync().ConfigureAwait(false);
        if (IdentityBroker is not null) await IdentityBroker.DisposeAsync().ConfigureAwait(false);
    }
}
