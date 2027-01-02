using System.Reflection;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Verify;
using Microsoft.Extensions.Logging;

namespace AutoOrg.Server;

public sealed record AutoOrgServerOptions
{
    internal Func<bool>? ReportingStartupErrors { get; init; }

    public static string ServerVersion
    {
        get
        {
            var asm = typeof(AutoOrgServerOptions).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                var plus = info.IndexOf('+');
                return plus > 0 ? info[..plus] : info;
            }
            return asm.GetName().Version?.ToString(3) ?? "0.0.0-dev";
        }
    }

    public string Mode { get; init; } = Environment.GetEnvironmentVariable("AORG_MODE") ?? "appliance";
    public string? SpecPath { get; init; } = Environment.GetEnvironmentVariable("AORG_SPEC");
    public string? BundlePath { get; init; } = Environment.GetEnvironmentVariable("AORG_BUNDLE");
    public string? BindingsPath { get; init; } = Environment.GetEnvironmentVariable("AORG_BINDINGS");
    public Dictionary<string, InputFailurePolicy> InputFailures { get; } = new(StringComparer.Ordinal);
    /// <summary>Register trusted in-process extensions for this embedded server only.</summary>
    public Action<AutoOrg.Plugin.Abstractions.ServerProviders>? ConfigurePlugins { get; init; }
    internal AutoOrg.Plugin.Abstractions.ServerProviders? Plugins { get; init; }
    public string? PluginDirectory { get; init; } = Environment.GetEnvironmentVariable("AORG_PLUGIN_DIR");
    public ProofPolicy? ProofPolicyOverride { get; init; }

    /// <summary>PEM public keys (files or directories) whose signed proof certificates satisfy StrictFormal.</summary>
    public IReadOnlyList<string> ProofTrustedKeyPaths { get; init; } = ReadTrustedKeyPathsFromEnv();

    /// <summary>Optional minimum SemVer verifier version required under StrictFormal (env AORG_PROOF_MIN_VERIFIER_VERSION).</summary>
    public string? ProofMinVerifierVersion { get; init; } = ReadMinVerifierVersionFromEnv();

    /// <summary>Re-run the exhaustive BFS verifier on load so StrictFormal accepts unsigned bundles that re-prove.</summary>
    public bool ProofReverify { get; init; } = !string.Equals(Environment.GetEnvironmentVariable("AORG_PROOF_REVERIFY"), "false", StringComparison.OrdinalIgnoreCase)
        && Environment.GetEnvironmentVariable("AORG_PROOF_REVERIFY") != "0";

    /// <summary>Verifier soundness advisory file (env AORG_PROOF_ADVISORIES; signed with AORG_PROOF_ADVISORY_KEYS or pinned).</summary>
    public string? ProofAdvisoriesPath { get; init; }

    /// <summary>Transparency-log public keys (env AORG_PROOF_TLOG_KEYS).</summary>
    public IReadOnlyList<string> ProofTransparencyLogKeyPaths { get; init; } = [];

    public bool ProofRequireTransparency { get; init; }
    public bool ProofRequireRuntimeConformance { get; init; }

    /// <summary>Require checked_formal: every fuzz-validated unbounded proof re-derived from the IR and discharged on load.</summary>
    public bool ProofRequireCheckedEvidence { get; init; }

    public ProofTrustOptions BuildProofTrust()
    {
        // Environment settings first; explicit options and flags only ever tighten them.
        var env = ProofTrustOptions.FromEnvironment(includeTrustedKeys: false);
        var trust = env with
        {
            TrustedKeys = ProofTrustOptions.LoadKeys(ProofTrustedKeyPaths),
            MinVerifierVersion = ProofMinVerifierVersion,
            Advisories = ProofAdvisoriesPath is { } path ? ProofAdvisoryList.Load(path,
                Environment.GetEnvironmentVariable(ProofTrustOptions.AdvisoryKeysEnvVar) is { Length: > 0 } raw ? ProofTrustOptions.LoadKeys(ProofTrustOptions.SplitPathList(raw)) : null,
                Environment.GetEnvironmentVariable(ProofTrustOptions.AdvisoriesSha256EnvVar)) : env.Advisories,
            TransparencyLogKeys = ProofTransparencyLogKeyPaths.Count > 0 ? ProofTrustOptions.LoadKeys(ProofTransparencyLogKeyPaths) : env.TransparencyLogKeys,
            RequireTransparency = env.RequireTransparency || ProofRequireTransparency,
            RequireRuntimeConformance = env.RequireRuntimeConformance || ProofRequireRuntimeConformance,
            RequireCheckedEvidence = env.RequireCheckedEvidence || ProofRequireCheckedEvidence
        };
        if (trust.RequireCheckedEvidence) trust = trust.WithEvidenceChecking();
        return ProofReverify ? trust.WithReverification() : trust;
    }

    private static IReadOnlyList<string> ReadTrustedKeyPathsFromEnv()
    {
        var raw = Environment.GetEnvironmentVariable(ProofTrustOptions.TrustedKeysEnvVar);
        return string.IsNullOrWhiteSpace(raw) ? [] : ProofTrustOptions.SplitPathList(raw);
    }

    private static string? ReadMinVerifierVersionFromEnv()
    {
        var raw = Environment.GetEnvironmentVariable(ProofTrustOptions.MinVerifierVersionEnvVar);
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }
    public string ClusterMode { get; init; } = Environment.GetEnvironmentVariable("AORG_CLUSTER") ?? "none"; // "none" | "rendezvous" | "orleans"
    public const string DefaultBindHost = "127.0.0.1";

    public string BindHost { get; init; } = Environment.GetEnvironmentVariable("AORG_HOST") ?? DefaultBindHost;
    public int Port { get; init; } = 8080;
    public int? AdminPort { get; init; }
    public bool EnableUi { get; init; }
    public bool Watch { get; init; }
    public bool MockTools { get; init; }
    public string? RoleTaskModeOverride { get; init; } = Environment.GetEnvironmentVariable("AORG_ROLE_TASKS"); // "interactive" | "auto" | "deferred" | "webhook"
    public string? IngressInboxOverride { get; init; } = Environment.GetEnvironmentVariable("AORG_INGRESS_INBOX"); // "off" | "on" | "auto"
    public string? IngressModeOverride { get; init; } = Environment.GetEnvironmentVariable("AORG_INGRESS_MODE"); // "sync" | "async"
    public string? LogLevel { get; init; } = Environment.GetEnvironmentVariable("AORG_LOG_LEVEL");

    // Clustering / K8s / Azure Container Apps / ECS options (env-var friendly).
    // POD_IP is explicit. When it is unset, Program resolves ECS metadata or a routable NIC address.
    public string PodIp { get; init; } = Environment.GetEnvironmentVariable("POD_IP") is { Length: > 0 } pod
        ? pod.Trim()
        : "127.0.0.1";
    /// <summary>"config", "POD_IP", "ecs-metadata", "interface", or "loopback". Null until startup resolution.</summary>
    public string? PodIpOrigin { get; init; } = Environment.GetEnvironmentVariable("POD_IP") is { Length: > 0 }
        ? AdvertisedAddressResolver.PodIpSource
        : null;
    public bool Healthcheck { get; init; }
    public string? HealthcheckUrl { get; init; } = Environment.GetEnvironmentVariable("AORG_HEALTHCHECK_URL");
    public TimeSpan SseHeartbeatInterval { get; init; } = ParseHeartbeat(
        Environment.GetEnvironmentVariable("AORG_SSE_HEARTBEAT_SEC"), "AORG_SSE_HEARTBEAT_SEC");
    public string PodName { get; init; } = Environment.GetEnvironmentVariable("POD_NAME")
        ?? Environment.GetEnvironmentVariable("CONTAINER_APP_REPLICA_NAME")
        ?? Environment.MachineName;
    public string? HeadlessDnsHost { get; init; } = Environment.GetEnvironmentVariable("CLUSTER_HEADLESS_HOST");
    public string? ClusterSecret { get; init; } = Environment.GetEnvironmentVariable("AORG_CLUSTER_SECRET");
    public int? PeerPortOverride { get; init; }
    public IReadOnlyList<ClusterPeer>? StaticPeers { get; init; }
    public string? OrleansStorageConn { get; init; } = Environment.GetEnvironmentVariable("ORLEANS_STORAGE_CONN");
    public string? OrleansTableUri { get; init; } = Environment.GetEnvironmentVariable("ORLEANS_TABLE_URI");
    public string? OrleansProvider { get; init; } = Environment.GetEnvironmentVariable("ORLEANS_PROVIDER");
    public bool OrleansUseLocalhost { get; init; }
    public int OrleansSiloPort { get; init; } = EnvPort("ORLEANS_SILO_PORT", 11111);
    public int OrleansGatewayPort { get; init; } = EnvPort("ORLEANS_GATEWAY_PORT", 30000);

    public string EffectiveOrleansProvider
    {
        get
        {
            var provider = OrleansProvider?.Trim().ToLowerInvariant();
            var ado = provider?.StartsWith("ado:", StringComparison.Ordinal) == true && provider.Length > 4;
            if (!ado && provider is not (null or "" or "azure" or "postgres" or "redis" or "memory"))
                throw new ArgumentException($"Unknown Orleans provider '{OrleansProvider}'. Expected azure, postgres, ado:<name>, redis, or memory.");
            if (OrleansUseLocalhost && provider is not (null or "" or "memory"))
                throw new ArgumentException("--orleans-localhost cannot be combined with a durable Orleans provider.");
            if (OrleansUseLocalhost) return "memory";
            if (string.IsNullOrEmpty(provider))
                return string.IsNullOrWhiteSpace(OrleansStorageConn) && string.IsNullOrWhiteSpace(OrleansTableUri) ? "memory" : "azure";
            if ((ado || provider is "postgres" or "redis") && string.IsNullOrWhiteSpace(OrleansStorageConn))
                throw new ArgumentException($"ORLEANS_STORAGE_CONN is required for the '{provider}' Orleans provider.");
            if (provider == "azure" && string.IsNullOrWhiteSpace(OrleansStorageConn) && string.IsNullOrWhiteSpace(OrleansTableUri))
                throw new ArgumentException("The Azure Orleans provider requires ORLEANS_STORAGE_CONN or ORLEANS_TABLE_URI.");
            return provider;
        }
    }

    internal string? OrleansStorageProvider => EffectiveOrleansProvider switch
    {
        "azure" or "memory" or "redis" => null,
        var value when value.StartsWith("ado:", StringComparison.Ordinal) => value[4..],
        var value => value
    };

    // Phase 4B Control-Plane (--mode api) registry options
    public string? RegistryDir { get; init; } = Environment.GetEnvironmentVariable("AORG_REGISTRY_DIR");
    public string? RegistryProvider { get; init; } = Environment.GetEnvironmentVariable("AORG_REGISTRY_PROVIDER");
    public string? RegistryConnection { get; init; } = Environment.GetEnvironmentVariable("AORG_REGISTRY_CONNECTION");
    public string? RegistryPostgresConn { get; init; } = Environment.GetEnvironmentVariable("AORG_REGISTRY_POSTGRES");
    public IOrgRegistryStore? RegistryStoreOverride { get; init; }
    /// <summary>The host-level inbox store every mounted org shares, instead of one created from `[actors]` (embedding and tests).</summary>
    public IInboxStore? InboxStoreOverride { get; init; }
    /// <summary>Set by `--profile desktop`: a durable per-user host whose consequential actions need the owner's passkey.</summary>
    public DesktopProfile? Desktop { get; init; }
    public bool ShowHelp { get; init; }
    public bool ShowVersion { get; init; }

    public ProofPolicy EffectiveProofPolicy => ProofPolicyOverride
        ?? (!string.IsNullOrWhiteSpace(BundlePath) ? ProofPolicy.StrictFormal : ProofPolicy.DevBfs);

    public int EffectivePeerPort => PeerPortOverride
        ?? (int.TryParse(Environment.GetEnvironmentVariable("CLUSTER_PORT"), out var envPort) ? envPort : (AdminPort ?? Port));

    public static AutoOrgServerOptions ParseArgs(string[] args)
    {
        var envProof = Environment.GetEnvironmentVariable("AORG_PROOF_POLICY");
        var envPortRaw = Environment.GetEnvironmentVariable("AORG_PORT");
        int defaultPort = 8080;
        if (!string.IsNullOrWhiteSpace(envPortRaw))
            defaultPort = ValidatePort(envPortRaw, "AORG_PORT");
        var envAdminPortRaw = Environment.GetEnvironmentVariable("AORG_ADMIN_PORT");
        int? defaultAdminPort = string.IsNullOrWhiteSpace(envAdminPortRaw) ? null : ValidatePort(envAdminPortRaw, "AORG_ADMIN_PORT");

        var opts = new AutoOrgServerOptions
        {
            Mode = Environment.GetEnvironmentVariable("AORG_MODE") ?? "appliance",
            SpecPath = Environment.GetEnvironmentVariable("AORG_SPEC"),
            BundlePath = Environment.GetEnvironmentVariable("AORG_BUNDLE"),
            BindingsPath = Environment.GetEnvironmentVariable("AORG_BINDINGS"),
            ProofPolicyOverride = string.IsNullOrWhiteSpace(envProof) ? null : ParseProofPolicy(envProof),
            ClusterMode = Environment.GetEnvironmentVariable("AORG_CLUSTER") ?? "none",
            ClusterSecret = Environment.GetEnvironmentVariable("AORG_CLUSTER_SECRET"),
            BindHost = Environment.GetEnvironmentVariable("AORG_HOST") ?? DefaultBindHost,
            Port = defaultPort,
            AdminPort = defaultAdminPort,
            EnableUi = string.Equals(Environment.GetEnvironmentVariable("AORG_UI"), "true", StringComparison.OrdinalIgnoreCase),
            Watch = string.Equals(Environment.GetEnvironmentVariable("AORG_WATCH"), "true", StringComparison.OrdinalIgnoreCase),
            MockTools = string.Equals(Environment.GetEnvironmentVariable("AORG_MOCK_TOOLS"), "true", StringComparison.OrdinalIgnoreCase),
            OrleansUseLocalhost = string.Equals(Environment.GetEnvironmentVariable("AORG_ORLEANS_LOCALHOST"), "true", StringComparison.OrdinalIgnoreCase),
            RoleTaskModeOverride = Environment.GetEnvironmentVariable("AORG_ROLE_TASKS"),
            IngressInboxOverride = ParseIngressChoice(Environment.GetEnvironmentVariable("AORG_INGRESS_INBOX"), "AORG_INGRESS_INBOX", "off", "on", "auto"),
            IngressModeOverride = ParseIngressChoice(Environment.GetEnvironmentVariable("AORG_INGRESS_MODE"), "AORG_INGRESS_MODE", "sync", "async"),
            LogLevel = ParseLogLevelName(Environment.GetEnvironmentVariable("AORG_LOG_LEVEL"), "AORG_LOG_LEVEL"),
            SseHeartbeatInterval = ParseHeartbeat(Environment.GetEnvironmentVariable("AORG_SSE_HEARTBEAT_SEC"), "AORG_SSE_HEARTBEAT_SEC"),
            HealthcheckUrl = Environment.GetEnvironmentVariable("AORG_HEALTHCHECK_URL"),
        };

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string NextVal() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for '{arg}'.");

            switch (arg)
            {
                case "-h":
                case "--help":
                    opts = opts with { ShowHelp = true };
                    break;
                case "-V":
                case "--version":
                    opts = opts with { ShowVersion = true };
                    break;
                case "--mode":
                    opts = opts with { Mode = NextVal().ToLowerInvariant() };
                    break;
                case "--spec":
                    opts = opts with { SpecPath = NextVal() };
                    break;
                case "--bundle":
                    opts = opts with { BundlePath = NextVal() };
                    break;
                case "--bindings":
                    opts = opts with { BindingsPath = NextVal() };
                    break;
                case "--input-failure":
                    var rule = NextVal().Split('=', 2);
                    if (rule.Length != 2 || string.IsNullOrWhiteSpace(rule[0]))
                        throw new ArgumentException("Expected --input-failure <input>=<policy>.");
                    opts.InputFailures.Add(rule[0], rule[1] switch
                    {
                        "fail-fast" => InputFailurePolicy.FailFast,
                        "degraded" => InputFailurePolicy.Degraded,
                        "restart" => InputFailurePolicy.Restart,
                        _ => throw new ArgumentException("Expected fail-fast, degraded or restart.")
                    });
                    break;
                case "--plugin-dir":
                    opts = opts with { PluginDirectory = NextVal() };
                    break;
                case "--proof-policy":
                    opts = opts with { ProofPolicyOverride = ParseProofPolicy(NextVal()) };
                    break;
                case "--trusted-key":
                    opts = opts with { ProofTrustedKeyPaths = [.. opts.ProofTrustedKeyPaths, NextVal()] };
                    break;
                case "--min-verifier-version":
                    opts = opts with { ProofMinVerifierVersion = NextVal().Trim() };
                    break;
                case "--no-proof-reverify":
                    opts = opts with { ProofReverify = false };
                    break;
                case "--proof-advisories":
                    opts = opts with { ProofAdvisoriesPath = NextVal() };
                    break;
                case "--tlog-key":
                    opts = opts with { ProofTransparencyLogKeyPaths = [.. opts.ProofTransparencyLogKeyPaths, NextVal()] };
                    break;
                case "--require-tlog":
                    opts = opts with { ProofRequireTransparency = true };
                    break;
                case "--require-runtime-conformance":
                    opts = opts with { ProofRequireRuntimeConformance = true };
                    break;
                case "--require-checked-evidence":
                    opts = opts with { ProofRequireCheckedEvidence = true };
                    break;
                case "--cluster":
                    opts = opts with { ClusterMode = NextVal().ToLowerInvariant() };
                    break;
                case "--host":
                    opts = opts with { BindHost = NextVal() };
                    break;
                case "--port":
                    opts = opts with { Port = ValidatePort(NextVal(), "--port") };
                    break;
                case "--admin-port":
                    opts = opts with { AdminPort = ValidatePort(NextVal(), "--admin-port") };
                    break;
                case "--cluster-secret":
                    opts = opts with { ClusterSecret = NextVal() };
                    break;
                case "--ui":
                    opts = opts with { EnableUi = true };
                    break;
                case "--watch":
                    opts = opts with { Watch = true };
                    break;
                case "--mock-tools":
                    opts = opts with { MockTools = true };
                    break;
                case "--role-tasks":
                    opts = opts with { RoleTaskModeOverride = NextVal().ToLowerInvariant() };
                    break;
                case "--ingress-inbox":
                    opts = opts with { IngressInboxOverride = ParseIngressChoice(NextVal(), "--ingress-inbox", "off", "on", "auto") };
                    break;
                case "--ingress-mode":
                    opts = opts with { IngressModeOverride = ParseIngressChoice(NextVal(), "--ingress-mode", "sync", "async") };
                    break;
                case "--log-level":
                    opts = opts with { LogLevel = ParseLogLevelName(NextVal(), "--log-level") };
                    break;
                case "--headless-host":
                    opts = opts with { HeadlessDnsHost = NextVal() };
                    break;
                case "--pod-ip":
                    opts = opts with { PodIp = NextVal(), PodIpOrigin = AdvertisedAddressResolver.ConfigSource };
                    break;
                case "--healthcheck":
                    opts = opts with { Healthcheck = true };
                    break;
                case "--sse-heartbeat-sec":
                    opts = opts with { SseHeartbeatInterval = ParseHeartbeat(NextVal(), "--sse-heartbeat-sec") };
                    break;
                case "--orleans-localhost":
                    opts = opts with { OrleansUseLocalhost = true };
                    break;
                case "--orleans-provider":
                    opts = opts with { OrleansProvider = NextVal() };
                    break;
                case "--orleans-silo-port":
                    opts = opts with { OrleansSiloPort = ValidatePort(NextVal(), "--orleans-silo-port") };
                    break;
                case "--orleans-gateway-port":
                    opts = opts with { OrleansGatewayPort = ValidatePort(NextVal(), "--orleans-gateway-port") };
                    break;
                case "--registry-dir":
                    opts = opts with { RegistryDir = NextVal() };
                    break;
                case "--registry-provider":
                    opts = opts with { RegistryProvider = NextVal() };
                    break;
                case "--registry-connection":
                    opts = opts with { RegistryConnection = NextVal() };
                    break;
                case "--registry-postgres":
                    opts = opts with { RegistryPostgresConn = NextVal() };
                    break;
                default:
                    throw new ArgumentException($"Unknown option '{arg}'. Run 'aorg-server --help' for usage.");
            }
        }
        return opts;
    }

    private static TimeSpan ParseHeartbeat(string? raw, string source)
    {
        if (string.IsNullOrWhiteSpace(raw)) return TimeSpan.FromSeconds(15);
        if (!int.TryParse(raw, out var seconds) || seconds < 0)
            throw new ArgumentOutOfRangeException(source, $"Invalid SSE heartbeat '{raw}' for {source}. Expected seconds >= 0 (0 disables).");
        return TimeSpan.FromSeconds(seconds);
    }

    private static int EnvPort(string name, int fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(raw) ? fallback : ValidatePort(raw, name);
    }

    private static int ValidatePort(string raw, string source)
    {
        if (!int.TryParse(raw, out var port) || port < 1 || port > 65535)
            throw new ArgumentOutOfRangeException(source, $"Invalid port '{raw}' for {source}. Expected integer in 1..65535.");
        return port;
    }

    public IngressBindingEntry ApplyIngressOverrides(IngressBindingEntry? binding)
    {
        var effective = binding ?? IngressBindingEntry.Default;
        var inbox = ParseIngressChoice(IngressInboxOverride, "--ingress-inbox / AORG_INGRESS_INBOX", "off", "on", "auto");
        var mode = ParseIngressChoice(IngressModeOverride, "--ingress-mode / AORG_INGRESS_MODE", "sync", "async");
        if (inbox is not null) effective = effective with { Inbox = inbox };
        if (mode is not null) effective = effective with { Mode = mode };
        return effective;
    }

    private static string? ParseIngressChoice(string? raw, string source, params string[] allowed)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var v = raw.Trim().ToLowerInvariant();
        if (!allowed.Contains(v, StringComparer.Ordinal))
            throw new ArgumentException($"Invalid value '{raw}' for {source}. Expected one of: {string.Join(", ", allowed)}.");
        return v;
    }

    internal static string? ParseLogLevelName(string? raw, string source)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return ParseLogLevel(raw, source).ToString();
    }

    internal static LogLevel ParseLogLevel(string raw, string source)
    {
        var trimmed = raw.Trim();
        if (Enum.TryParse<LogLevel>(trimmed, ignoreCase: true, out var level) && !int.TryParse(trimmed, out _))
            return level;
        throw new ArgumentException($"Invalid value '{raw}' for {source}. Expected one of: Trace, Debug, Information, Warning, Error, Critical, None.");
    }

    private static ProofPolicy ParseProofPolicy(string raw) => raw.ToLowerInvariant() switch
    {
        "unsafe" or "unverified" => ProofPolicy.UnsafeUnverified,
        "dev" or "dev_bfs" or "devbfs" => ProofPolicy.DevBfs,
        "prod" or "production" or "strict" or "strict_formal" or "strictformal" => ProofPolicy.StrictFormal,
        _ => throw new ArgumentException($"Invalid --proof-policy '{raw}'. Expected 'dev', 'strict-formal', or 'unsafe'.")
    };

    public static string UsageText => $"""
        aorg-server {ServerVersion} — No-code appliance & control-plane host for auto-org (.aorg / .orgir.json)

        Usage:
          aorg-server --spec <file.aorg> [--bindings <aorg.toml>] [options]
          aorg-server --bundle <file.orgir.json> [--bindings <aorg.toml>] [options]
          aorg-server --mode api [--bindings <server.toml>] [--registry-dir <dir> | --registry-postgres <conn>] [options]
          aorg-server upgrade [--check] [--version <tag>] [--prerelease | --stable]
          aorg-server plugin --help
          aorg-server mcp                  Tools for AI apps on this computer (see `aorg-server mcp --help`)

        Options:
          -V, --version                         Print version and exit
          -h, --help                            Show this help text
          --mode appliance|api                  Server mode: single-org appliance (default) or multi-org control-plane API
          --spec <path.aorg>                    Parse, verify (BFS), and run a .aorg source file (appliance mode)
          --bundle <path.orgir.json>            Load a sealed proof-carrying OrgBundle (appliance mode)
          --bindings <path.toml>                Declarative TOML bindings ([actors], [memories.*], [tools.*], [externs.*], [server])
          --input-failure <input>=<policy>      fail-fast (default), degraded or restart
          --plugin-dir <dir>                    Load trusted provider plugins (env AORG_PLUGIN_DIR)
          --registry-dir <dir>                  File-backed multi-org registry directory (api mode)
          --registry-provider <name>            Shared registry storage plugin (api mode)
          --registry-connection <conn>          Connection for --registry-provider
          --registry-postgres <conn>            PostgreSQL multi-org registry with LISTEN/NOTIFY fan-out (api mode)
          --proof-policy dev|production|strict  Bundle proof policy (default: dev for --spec, production for --bundle)
          --trusted-key <pub.pem|dir>           Trust proof certificates signed by this ECDSA P-256 key (repeatable; env AORG_PROOF_TRUSTED_KEYS)
          --min-verifier-version <semver>       Reject strict_formal certificates from older verifiers (env AORG_PROOF_MIN_VERIFIER_VERSION)
          --no-proof-reverify                   Do not re-run the exhaustive BFS verifier on load under strict policy (env AORG_PROOF_REVERIFY=false)
          --proof-advisories <file>             Reject certificates from verifier builds named in a soundness advisory list (env AORG_PROOF_ADVISORIES)
          --tlog-key <pub.pem>                  Trust this transparency log; logged signatures must verify (repeatable; env AORG_PROOF_TLOG_KEYS)
          --require-tlog                        Accept a signature only with a verified transparency-log entry (env AORG_PROOF_REQUIRE_TLOG)
          --require-runtime-conformance         Require this kernel to reproduce the certificate's golden vectors (env AORG_PROOF_REQUIRE_RUNTIME_CONFORMANCE)
          --require-checked-evidence            Require checked_formal: re-derive and discharge unbounded-proof evidence on load (env AORG_PROOF_REQUIRE_CHECKED)
          --cluster none|rendezvous|orleans     Clustering mode (default: none)
          --host <ip>                           Bind address for the public port and the admin port (default: 127.0.0.1). Use 0.0.0.0 when another machine must connect.
          --port <port>                         Public data-plane HTTP port (default: 8080)
          --admin-port <port>                   Optional separate internal/admin port (/internal/deliver, /v1/state, /v1/memories, /v1/flights, /ring, /ui)
          --cluster-secret <secret>             Shared secret header (X-AutoOrg-Cluster-Secret) for /internal/deliver
          --ui                                  Serve /mission and /ui (Orleans: /ui redirects to /mission)
          --watch                               Watch --spec for edits and hot-swap/migrate live
          --ingress-inbox off|on|auto           Override [ingress].inbox (env AORG_INGRESS_INBOX)
          --ingress-mode sync|async             Override [ingress].mode (env AORG_INGRESS_MODE)
          --log-level <level>                   Override default log level (Trace|Debug|Information|Warning|Error|Critical|None; env AORG_LOG_LEVEL)
          --mock-tools                          Auto-stub unbound tools and extern fn for local dev/offline demos
          --role-tasks interactive|auto|deferred|webhook Role task handling mode
          --headless-host <dns>                 K8s headless service DNS name for Rendezvous discovery
          --pod-ip <addr>                       Advertised cluster address (overrides POD_IP and ECS/NIC discovery)
          --sse-heartbeat-sec <seconds>         SSE comment heartbeat on /api/stream (default 15, 0 disables)
          --healthcheck                         GET local /healthz and exit 0 if it returns 2xx, else 1
          --orleans-localhost                   Use localhost Orleans clustering + in-memory AutoOrgStore (dev/test)
          --orleans-provider azure|postgres|ado:<name>|redis|memory  Backend for Orleans membership, state, and reminders
          --orleans-silo-port <port>            Orleans silo (silo-to-silo) listener port (default: 11111)
          --orleans-gateway-port <port>         Orleans gateway (client) listener port (default: 30000)

        Environment:
          AORG_LOG_LEVEL, Logging__LogLevel__Default, Logging__LogLevel__Microsoft.AspNetCore
          AORG_SSE_HEARTBEAT_SEC, AORG_HEALTHCHECK_URL
          ORLEANS_PROVIDER, ORLEANS_STORAGE_CONN, ORLEANS_TABLE_URI (Azure managed identity)
          ORLEANS_SILO_PORT, ORLEANS_GATEWAY_PORT
          POD_IP, then ECS_CONTAINER_METADATA_URI_V4, then the first routable IPv4
        """;
}
