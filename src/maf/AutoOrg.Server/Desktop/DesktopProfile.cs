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
/// With <see cref="Hosted"/> set it is the same host for many people, on a public address and a database.
/// </summary>
public sealed partial class DesktopProfile
{
    public const int PreferredPort = 47822;
    private const string SecretPrefix = "AORG_SECRET_";

    private readonly Func<string, string?>? _resolveSecret;
    private readonly HostOwner? _owner;

    public string DataDirectory { get; }
    /// <summary>What the routes behind <see cref="OwnerGate"/> accept. On a hosted server it never leaves the process.</summary>
    public string AgentToken { get; }
    public int Port { get; }
    public string Origin { get; }
    public OrgBindingsConfig HostBindings { get; }

    private string OrgsDirectory => Path.Combine(DataDirectory, "orgs");
    internal string RegistryDirectory => Path.Combine(DataDirectory, "registry");
    internal string OwnerDirectory => Path.Combine(DataDirectory, "owner");
    internal static string ActorsDirectoryIn(string home) => Path.Combine(home, "actors");

    internal AutoOrg.Plugin.Abstractions.ServerProviders Plugins { get; }
    internal string? PluginDirectory { get; }
    internal HostedServer? Hosted { get; }
    internal OutboundHttp Outbound => Hosted?.Outbound ?? OutboundHttp.ForDesktop;
    /// <summary>The one person a desktop host is for.</summary>
    internal HostOwner Owner => _owner ?? throw new InvalidOperationException("A hosted server has no single owner.");
    internal IOrgRegistryStore Registry { get; set; } = new InMemoryOrgRegistryStore();
    /// <summary>What listens for this host's organizations, once it runs.</summary>
    internal EventListener? Events { get; set; }

    internal HostOwner OwnerOf(string orgId) => _owner ?? Hosted!.OwnerOf(orgId);

    public DesktopProfile(string dataDirectory, int port, Func<string, string?>? resolveSecret = null) : this(dataDirectory, port, resolveSecret, null) { }

    internal DesktopProfile(string dataDirectory, int port, Func<string, string?>? resolveSecret, ISecretStore? store, string? pluginDirectory = null)
    {
        PluginDirectory = pluginDirectory ?? Environment.GetEnvironmentVariable("AORG_PLUGIN_DIR");
        Plugins = ServerPlugins.Load(PluginDirectory);
        DataDirectory = Path.GetFullPath(dataDirectory);
        Port = port;
        Origin = $"http://localhost:{port}";
        foreach (var dir in new[] { DataDirectory, OrgsDirectory, RegistryDirectory, OwnerDirectory, ActorsDirectoryIn(DataDirectory) })
            DesktopFiles.CreatePrivateDirectory(dir);
        _owner = new HostOwner(this, "", new FileHostStore(OwnerDirectory), store ?? SecretStores.ForThisComputer(OwnerDirectory));
        _resolveSecret = resolveSecret;
        AgentToken = LoadOrCreateToken(Path.Combine(DataDirectory, "agent-token"));
        HostBindings = Bindings(
            new ThreadStoreBindingEntry("json_dir"),
            new ActorStoreBindingEntry("json_dir", ActorsDirectoryIn(DataDirectory)),
            new FileStoreBindingEntry("local", Path.Combine(DataDirectory, "files")));
    }

    internal DesktopProfile(HostedServer hosted)
    {
        Hosted = hosted;
        PluginDirectory = hosted.Options.PluginDirectory;
        Plugins = hosted.Options.Plugins;
        // Deliberately doesn't exist: nothing on a hosted server may come from its files.
        DataDirectory = Path.Combine(AppContext.BaseDirectory, "no-files-on-a-hosted-server");
        Port = hosted.Options.Port;
        Origin = hosted.Options.Origin;
        AgentToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        HostBindings = Bindings(new ThreadStoreBindingEntry(hosted.Options.StorageName, Options: hosted.Options.StorageOptions),
            new ActorStoreBindingEntry(hosted.Options.StorageName, Options: hosted.Options.StorageOptions), null);
        hosted.Use(this);
    }

    private OrgBindingsConfig Bindings(ThreadStoreBindingEntry threads, ActorStoreBindingEntry actors, FileStoreBindingEntry? files) => new(
        new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, ModelTierEntry>(StringComparer.Ordinal),
        new Dictionary<string, DecisionTierEntry>(StringComparer.Ordinal),
        new Dictionary<string, double>(StringComparer.Ordinal),
        Threads: threads, Actors: actors, Files: files, Server: new ServerBindingEntry(AdminApiKey: AgentToken));

    public AutoOrgServerOptions ToOptions() => new()
    {
        Mode = "api",
        PluginDirectory = PluginDirectory,
        SpecPath = null,
        BundlePath = null,
        BindingsPath = null,
        ProofPolicyOverride = ProofPolicy.DevBfs,
        ClusterMode = "none",
        BindHost = Hosted?.Options.BindHost ?? "127.0.0.1",
        Port = Port,
        AdminPort = null,
        EnableUi = true,
        MockTools = false,
        RoleTaskModeOverride = "deferred",
        IngressInboxOverride = "on",
        IngressModeOverride = null,
        // Names this replica where work is claimed. Replicas of a hosted server don't call each other.
        PodIp = Hosted is null ? "127.0.0.1" : $"replica-{Hosted.Database.Writer[..12]}",
        PodIpOrigin = "loopback",
        RegistryDir = Hosted is null ? RegistryDirectory : null,
        RegistryPostgresConn = null,
        RegistryProvider = null,
        RegistryConnection = null,
        RegistryStoreOverride = Hosted is null ? null : StorageSelection.RequireShared(Hosted.Database.Registry()),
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
        if (Hosted is not null) return dir;
        DesktopFiles.CreatePrivateDirectory(dir);
        return dir;
    }

    internal IDisposable OpenJournal(OrgDeploymentRecord rec, OrgFabricEngine engine)
    {
        var redactor = OwnerOf(rec.OrgId).Connections.RedactorFor(rec);
        return Hosted is null ? FlightJournal.Open(Path.Combine(ScopeDirectory(rec), "flights.jsonl"), engine, redactor.Redact)
            : Hosted.History.Open(StateScope(rec), rec.OrgId, engine, redactor.Redact);
    }

    [GeneratedRegex(@"\$\{(?!secret:[A-Za-z0-9_-]+\})")]
    private static partial Regex NonSecretReference();

    [GeneratedRegex(@"\$\{secret:([A-Za-z0-9_-]+)\}")]
    private static partial Regex SecretReference();

    internal static IReadOnlyList<string> SecretNames(string? bindingsToml)
        => SecretReference().Matches(bindingsToml ?? "").Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>What stands for a secret wherever its value isn't needed.</summary>
    internal static string UnresolvedSecret(string name) => $"<secret {name}>";

    internal static string ResolveSecrets(string text, Func<string, string> secret) => SecretReference().Replace(text, m => secret(m.Groups[1].Value));

    /// <summary>
    /// Parses an org's bindings without expanding the host's environment: an org written by an agent must not be able to
    /// read it. Secrets are referenced as `${secret:name}` and stay unresolved here.
    /// </summary>
    public OrgBindingsConfig ParseDeployedBindings(string toml) => Parse(toml, UnresolvedSecret);

    /// <summary>
    /// Bindings for an organization with this source, or why they don't fit it. What it listens to is this host's own work, so
    /// the engine never sees it.
    /// </summary>
    public OrgBindingsConfig CheckDeployedBindings(string toml, OrgSpec spec)
    {
        var parsed = ParseDeployedBindings(toml);
        EventSubscriptions.Check(spec, parsed);
        return parsed with { Events = new Dictionary<string, EventBindingEntry>() };
    }

    /// <summary>What a live organization listens to, with its secrets filled in.</summary>
    internal IReadOnlyDictionary<string, EventBindingEntry> LiveEvents(OrgDeploymentRecord rec)
        => Parse(rec.BindingsToml!, name => OwnerOf(rec.OrgId).Connections.Secrets.Find(name) ?? throw new OrgBindingsValidationException($"Secret '{name}' is not stored here.")).Events;

    private OrgBindingsConfig Parse(string toml, Func<string, string> secret)
    {
        var parsed = ParseAnywhere(toml, secret);
        if (Hosted is not null) HostedBindings.Check(parsed, Outbound, Hosted.Options.Policy);
        return parsed;
    }

    /// <summary>The rules that hold on every host. A server for several people has more.</summary>
    internal static OrgBindingsConfig ParseAnywhere(string toml, Func<string, string>? secret = null)
    {
        secret ??= UnresolvedSecret;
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
        if (parsed.Events.Count > EventBindingEntry.MaxPerOrganization)
            throw new OrgBindingsValidationException($"An organization can listen to {EventBindingEntry.MaxPerOrganization} things at most.");
        return parsed;
    }

    /// <summary>
    /// What an org actually runs with: the host's storage, what its mode allows from its own bindings, and the connected
    /// model for tiers those don't define.
    /// </summary>
    internal OrgBindingsConfig EffectiveBindings(OrgDeploymentRecord rec, OrgSpec spec)
    {
        var effective = OwnerOf(rec.OrgId).Connections.Model.ApplyTo(OwnEffectiveBindings(rec, spec), spec);
        return Hosted is null ? effective : HostedBindings.WithoutServerKeys(effective);
    }

    private OrgBindingsConfig OwnEffectiveBindings(OrgDeploymentRecord rec, OrgSpec spec)
    {
        var memories = new Dictionary<string, MemoryBindingEntry>(StringComparer.Ordinal);
        foreach (var (name, kind) in spec.Memories.Select(m => (m.Name, m.Kind))
                     .Concat(spec.Agents.SelectMany(a => a.PrivateMemoryDecls.Select(p => ($"{a.Name}.{p.Name}", p.Kind)))))
            memories[name] = Hosted is not null
                ? new MemoryBindingEntry(kind == MemoryKind.Log ? Hosted.Options.Policy.MemoryDefaults.LogMemory : Hosted.Options.Policy.MemoryDefaults.KvMemory,
                    Options: new Dictionary<string, string>(Hosted.Options.StorageOptions) { ["scope"] = StateScope(rec) })
                : new MemoryBindingEntry(kind switch
                {
                    MemoryKind.Log => "jsonl_hash_log",
                    MemoryKind.Artifact => "artifact_dir",
                    _ => "json_kv"
                });
        var effective = HostBindings with { Memories = memories };
        if (string.IsNullOrWhiteSpace(rec.BindingsToml)) return effective;

        var deployed = rec.IsDraft
            ? ParseDeployedBindings(rec.BindingsToml)
            : Parse(rec.BindingsToml, name => (_resolveSecret ?? OwnerOf(rec.OrgId).Connections.Secrets.Find)(name)
                ?? throw new OrgBindingsValidationException($"Secret '{name}' is not stored here."));
        effective = effective with
        {
            ModelTiers = rec.IsDraft ? PlainChatOnly(deployed.ModelTiers) : deployed.ModelTiers,
            DecisionTiers = deployed.DecisionTiers,
            Tunables = deployed.Tunables,
            ThreadCompaction = deployed.ThreadCompaction,
            AgentCompactions = deployed.AgentCompactions
        };
        if (rec.IsDraft) return effective;

        foreach (var (name, binding) in deployed.MemoryBindings)
            memories[name] = Hosted is null ? binding : Hosted.Options.Policy.Scope(binding, StateScope(rec), name, Hosted.Options.StorageOptions);
        return effective with
        {
            Providers = deployed.Providers,
            Messaging = deployed.Messaging,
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
    private Dictionary<string, ModelTierEntry> PlainChatOnly(IReadOnlyDictionary<string, ModelTierEntry> tiers)
        => tiers.Where(t => PlainChatProviders.Contains(t.Value.Provider)
            || Plugins.Models.OfType<IModelKeyConnectionProvider>().Any(p => string.Equals(p.Name, t.Value.Provider, StringComparison.OrdinalIgnoreCase)))
            .ToDictionary(t => t.Key, t => t.Value with { AllowBuiltinTools = null }, StringComparer.Ordinal);

    private static readonly HashSet<string> PlainChatProviders = new(StringComparer.OrdinalIgnoreCase) { "foundry", "openrouter", "github_copilot", "bedrock", "vertex" };

    private static string LoadOrCreateToken(string path)
    {
        if (File.Exists(path) && AtomicFileIO.ReadAllText(path).Trim() is { Length: >= 32 } existing) return existing;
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
