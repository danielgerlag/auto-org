using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Server;

/// <summary>
/// The per-user host behind `aorg-server mcp`: one durable, loopback-only control plane per user. The agent authenticates
/// with <see cref="AgentToken"/>; consequential actions additionally need the owner (<see cref="OwnerGate"/>).
/// Draft orgs simulate every tool and only take model settings from their bindings.
/// </summary>
public sealed partial class DesktopProfile
{
    public const int PreferredPort = 47822;
    private const string SecretPrefix = "AORG_SECRET_";

    private readonly Func<string, string?> _resolveSecret;

    public string DataDirectory { get; }
    public string AgentToken { get; }
    public int Port { get; }
    public string Origin => $"http://localhost:{Port}";
    public OrgBindingsConfig HostBindings { get; }

    private string OrgsDirectory => Path.Combine(DataDirectory, "orgs");
    internal string RegistryDirectory => Path.Combine(DataDirectory, "registry");
    internal string OwnerDirectory => Path.Combine(DataDirectory, "owner");
    internal static string ActorsDirectoryIn(string home) => Path.Combine(home, "actors");

    internal DesktopConnections Connections { get; }

    public DesktopProfile(string dataDirectory, int port, Func<string, string?>? resolveSecret = null) : this(dataDirectory, port, resolveSecret, null) { }

    internal DesktopProfile(string dataDirectory, int port, Func<string, string?>? resolveSecret, ISecretStore? store)
    {
        DataDirectory = Path.GetFullPath(dataDirectory);
        Port = port;
        foreach (var dir in new[] { DataDirectory, OrgsDirectory, RegistryDirectory, OwnerDirectory, ActorsDirectoryIn(DataDirectory) })
            DesktopFiles.CreatePrivateDirectory(dir);
        Connections = new DesktopConnections(this, store);
        _resolveSecret = resolveSecret ?? Connections.Secrets.Find;
        AgentToken = LoadOrCreateToken(Path.Combine(DataDirectory, "agent-token"));
        HostBindings = new OrgBindingsConfig(
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, ModelTierEntry>(StringComparer.Ordinal),
            new Dictionary<string, DecisionTierEntry>(StringComparer.Ordinal),
            new Dictionary<string, double>(StringComparer.Ordinal),
            Threads: new ThreadStoreBindingEntry("json_dir"),
            Actors: new ActorStoreBindingEntry("json_dir", ActorsDirectoryIn(DataDirectory)),
            Files: new FileStoreBindingEntry("local", Path.Combine(DataDirectory, "files")),
            Server: new ServerBindingEntry(AdminApiKey: AgentToken));
    }

    public AutoOrgServerOptions ToOptions() => new()
    {
        Mode = "api",
        SpecPath = null,
        BundlePath = null,
        BindingsPath = null,
        ProofPolicyOverride = ProofPolicy.DevBfs,
        ClusterMode = "none",
        BindHost = "127.0.0.1",
        Port = Port,
        AdminPort = null,
        EnableUi = true,
        MockTools = false,
        RoleTaskModeOverride = "deferred",
        IngressInboxOverride = "on",
        IngressModeOverride = null,
        PodIp = "127.0.0.1",
        PodIpOrigin = "loopback",
        RegistryDir = RegistryDirectory,
        RegistryPostgresConn = null,
        Desktop = this
    };

    /// <summary>
    /// The scope that names an org's durable state. A deployment has one per incarnation and separate ones for draft and
    /// live, so a simulated payout never becomes live state and a deleted org's state never resurfaces under a reused id.
    /// </summary>
    internal string StateScope(OrgDeploymentRecord rec) => StateScope(rec, rec.ToolMode);

    internal static string StateScope(OrgDeploymentRecord rec, string? toolMode)
        => toolMode == OrgDeploymentRecord.LiveMode ? rec.InboxScope : $"{rec.InboxScope}~draft";

    internal string ScopeDirectory(OrgDeploymentRecord rec)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(StateScope(rec))))[..12];
        var dir = Path.Combine(OrgsDirectory, $"{rec.OrgId}-{hash}");
        DesktopFiles.CreatePrivateDirectory(dir);
        return dir;
    }

    internal FlightJournal OpenJournal(OrgDeploymentRecord rec, OrgFabricEngine engine)
        => FlightJournal.Open(Path.Combine(ScopeDirectory(rec), "flights.jsonl"), engine, Connections.RedactorFor(rec).Redact);

    [GeneratedRegex(@"\$\{(?!secret:[A-Za-z0-9_-]+\})")]
    private static partial Regex NonSecretReference();

    [GeneratedRegex(@"\$\{secret:([A-Za-z0-9_-]+)\}")]
    private static partial Regex SecretReference();

    internal static IReadOnlyList<string> SecretNames(string? bindingsToml)
        => SecretReference().Matches(bindingsToml ?? "").Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();

    internal static string ResolveSecrets(string text, Func<string, string> secret) => SecretReference().Replace(text, m => secret(m.Groups[1].Value));

    /// <summary>
    /// Parses an org's bindings without expanding the host's environment: an org written by an agent must not be able to
    /// read it. Secrets are referenced as `${secret:name}` and stay unresolved here.
    /// </summary>
    public static OrgBindingsConfig ParseDeployedBindings(string toml) => Parse(toml, name => $"<secret {name}>");

    private static OrgBindingsConfig Parse(string toml, Func<string, string> secret)
    {
        if (NonSecretReference().IsMatch(toml))
            throw new OrgBindingsValidationException(
                "Environment variables are not available to organizations here. Store the value as a secret and reference it as ${secret:name}.");
        var names = SecretNames(toml);
        var values = names.Select((name, i) => (Key: $"{SecretPrefix}{i}", Name: name)).ToList();
        foreach (var (key, name) in values)
            toml = toml.Replace($"${{secret:{name}}}", $"${{{key}}}", StringComparison.Ordinal);
        var parsed = OrgBindingsLoader.Parse(toml, values.ToDictionary(v => v.Key, v => secret(v.Name), StringComparer.Ordinal), blockedEnvironmentVariables: null);

        var hostOwned = new (string Section, bool Present)[]
        {
            ("[server]", parsed.Server is not null), ("[actors]", parsed.Actors is not null), ("[threads]", parsed.Threads is not null),
            ("[ingress]", parsed.Ingress is not null), ("[files]", parsed.Files is not null),
            ("[checkpointer]", parsed.Checkpointer is not null), ("[mcp_server]", parsed.McpServer is not null)
        }.Where(s => s.Present).Select(s => s.Section).ToList();
        if (hostOwned.Count > 0)
            throw new OrgBindingsValidationException($"{string.Join(", ", hostOwned)} is managed by this app and cannot be set for an organization.");
        return parsed;
    }

    /// <summary>
    /// What an org actually runs with: the host's storage, what its mode allows from its own bindings, and the connected
    /// model for tiers those don't define.
    /// </summary>
    internal OrgBindingsConfig EffectiveBindings(OrgDeploymentRecord rec, OrgSpec spec) => Connections.Model.ApplyTo(OwnEffectiveBindings(rec, spec), spec);

    private OrgBindingsConfig OwnEffectiveBindings(OrgDeploymentRecord rec, OrgSpec spec)
    {
        var memories = new Dictionary<string, MemoryBindingEntry>(StringComparer.Ordinal);
        foreach (var (name, kind) in spec.Memories.Select(m => (m.Name, m.Kind))
                     .Concat(spec.Agents.SelectMany(a => a.PrivateMemoryDecls.Select(p => ($"{a.Name}.{p.Name}", p.Kind)))))
            memories[name] = new MemoryBindingEntry(kind switch
            {
                MemoryKind.Log => "jsonl_hash_log",
                MemoryKind.Artifact => "artifact_dir",
                _ => "json_kv"
            });
        var effective = HostBindings with { Memories = memories };
        if (string.IsNullOrWhiteSpace(rec.BindingsToml)) return effective;

        var deployed = rec.IsDraft
            ? ParseDeployedBindings(rec.BindingsToml)
            : Parse(rec.BindingsToml, name => _resolveSecret(name)
                ?? throw new OrgBindingsValidationException($"Secret '{name}' is not stored on this computer."));
        effective = effective with
        {
            ModelTiers = rec.IsDraft ? PlainChatOnly(deployed.ModelTiers) : deployed.ModelTiers,
            DecisionTiers = deployed.DecisionTiers,
            Tunables = deployed.Tunables,
            ThreadCompaction = deployed.ThreadCompaction,
            AgentCompactions = deployed.AgentCompactions
        };
        if (rec.IsDraft) return effective;

        foreach (var (name, binding) in deployed.MemoryBindings) memories[name] = binding;
        return effective with
        {
            Providers = deployed.Providers,
            Memories = memories,
            Tools = deployed.Tools,
            Externs = deployed.Externs,
            Skills = deployed.Skills,
            Copilot = deployed.Copilot,
            Telemetry = deployed.Telemetry,
            Delivery = deployed.Delivery,
            Sandboxes = deployed.Sandboxes,
            AgentSandboxes = deployed.AgentSandboxes
        };
    }

    /// <summary>
    /// Some providers run an agent harness with its own shell and file tools, which a draft must not have. A tier that needs one
    /// is left out, so that agent has no model until the organization goes live.
    /// </summary>
    private static Dictionary<string, ModelTierEntry> PlainChatOnly(IReadOnlyDictionary<string, ModelTierEntry> tiers)
        => tiers.Where(t => PlainChatProviders.Contains(t.Value.Provider)).ToDictionary(t => t.Key, t => t.Value with { AllowBuiltinTools = null }, StringComparer.Ordinal);

    private static readonly HashSet<string> PlainChatProviders = new(StringComparer.OrdinalIgnoreCase) { "foundry", "openrouter", "github_copilot", "bedrock", "vertex" };

    private static string LoadOrCreateToken(string path)
    {
        if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: >= 32 } existing) return existing;
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        DesktopFiles.WritePrivate(path, token);
        return token;
    }

    internal static int ChoosePort()
    {
        foreach (var candidate in new[] { PreferredPort, 0 })
        {
            using var listener = new TcpListener(IPAddress.Loopback, candidate);
            try
            {
                listener.ExclusiveAddressUse = true;
                listener.Start();
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            catch (SocketException) when (candidate != 0) { }
        }
        throw new InvalidOperationException("No free loopback port.");
    }
}
