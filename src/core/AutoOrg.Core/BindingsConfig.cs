using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace AutoOrg.Core;

public sealed record ModelTierEntry(
    string Deployment,
    string Protocol = "chat_completions",
    string Provider = "foundry",
    string? ReasoningEffort = null,
    IReadOnlyList<string>? AllowBuiltinTools = null,
    string? SystemMessageMode = null,
    double InputUsdPer1M = 0.0,
    double OutputUsdPer1M = 0.0,
    double CachedInputUsdPer1M = 0.0,
    string? BackendProvider = null);
public sealed record DecisionTierEntry(
    string Deployment,
    string Mode = "calibrated_logprobs",
    string Provider = "foundry",
    double InputUsdPer1M = 0.0,
    double OutputUsdPer1M = 0.0);
public sealed record MemoryBindingEntry(
    string Backend,
    string? Path = null,
    string? Deployment = null,
    IReadOnlyDictionary<string, string>? Options = null)
{
    /// <summary>Physical store identifier assigned by a multi-tenant host. Never parsed from bindings.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? StoreName { get; init; }
}
public sealed record ThreadStoreBindingEntry(
    string Backend,
    string? Path = null,
    double? TtlHours = null,
    IReadOnlyDictionary<string, string>? Options = null);
public sealed record ActorStoreBindingEntry(
    string Backend,
    string? Path = null,
    IReadOnlyDictionary<string, string>? Options = null);
public sealed record FileStoreBindingEntry(
    string Backend = "in_memory",
    string? Path = null,
    long MaxBytes = 25 * 1024 * 1024,
    long MaxModelBytes = 10 * 1024 * 1024,
    double? TtlHours = null,
    IReadOnlyList<string>? AllowedMediaTypes = null,
    IReadOnlyDictionary<string, string>? Options = null);
public sealed record CheckpointerBindingEntry(
    string Backend,
    string? Path = null,
    string? ConnectionString = null,
    IReadOnlyDictionary<string, string>? Options = null);
public sealed record TelemetryBindingEntry(
    string? OtlpEndpoint = null,
    string? ServiceName = null,
    string? ReplayLogPath = null);
public sealed record ShadowBindingEntry(
    string? BundlePath = null,
    string? TunablesFile = null,
    string? DivergenceLogPath = null,
    double SampleRate = 1.0);
public sealed record CompactionBindingEntry(
    string Strategy = "none",          // "none" | "sliding_window" | "summarize" | "prune_tools"
    int TriggerTokens = 60_000,
    double TriggerRatio = 0.80,
    int KeepLastTurns = 6,
    string? SummarizerTier = null,
    int? MaxToolResultChars = null);
public sealed record CopilotBindingEntry(
    string? WorkingDirectory = null,
    string? GitHubToken = null,
    bool UseLoggedInUser = true,
    string? CliPath = null);

public sealed record ToolBindingEntry(
    string Backend,
    string? Transport = null,
    string? Command = null,
    IReadOnlyList<string>? Args = null,
    string? Url = null,
    string? WorkingDirectory = null,
    int TimeoutSeconds = 120,
    IReadOnlyDictionary<string, string>? OpMap = null,
    IReadOnlyDictionary<string, string>? Subcommands = null,
    IReadOnlyDictionary<string, string>? Env = null,
    double CostUsdPerCall = 0.0,
    IReadOnlyDictionary<string, string>? Headers = null,
    string? SandboxProfile = null,
    string? SandboxScope = null,
    string? SandboxWorkspace = null)
{
    // An explicit TOML zero overrides the declared price. An omitted price inherits it.
    public bool HasExplicitCost { get; init; }

    public bool UsesSandbox =>
        !string.IsNullOrWhiteSpace(SandboxProfile)
        || !string.IsNullOrWhiteSpace(SandboxScope)
        || !string.IsNullOrWhiteSpace(SandboxWorkspace);

    public string? EffectiveSandboxScope =>
        !string.IsNullOrWhiteSpace(SandboxScope)
            ? SandboxScope.Trim().ToLowerInvariant()
            : (!string.IsNullOrWhiteSpace(SandboxWorkspace)
                ? "entity"
                : (!string.IsNullOrWhiteSpace(SandboxProfile) ? "shared" : null));
}
public sealed record ExternBindingEntry(
    string Backend,
    string? Url = null,
    int TimeoutSeconds = 30,
    IReadOnlyDictionary<string, string>? Headers = null,
    string? ModulePath = null,
    string? ExportName = null,
    long FuelLimit = 1_000_000);
public sealed record ServerBindingEntry(
    string? IngressHmacSecret = null,
    string? EgressWebhookUrl = null,
    string? EgressHmacSecret = null,
    string? RoleTaskMode = null,
    string? RoleTaskHmacSecret = null,
    string? RoleTaskWebhookUrl = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? RolePrincipals = null,
    string? AdminApiKey = null,
    string? OidcAuthority = null,
    string? OidcAudience = null,
    string? JwtHmacSecret = null,
    string? JwtIssuer = null,
    string? JwtAudience = null,
    bool IngressRequireTimestamp = false,
    int IngressMaxSkewSeconds = 300,
    string? AdminRole = null,
    double? ClusterForwardTimeoutSeconds = null,
    double? OrleansResponseTimeoutSeconds = null);
/// <summary>
/// `[ingress]`: synchronous-path admission limits (`max_inflight`, `max_waiters_per_key`; 0 means unbounded) and the
/// durable inbox (`inbox = "auto" | "on" | "off"`). The inbox is on by default: `"auto"` puts its store on the `[actors]`
/// backend; `"off"` is the synchronous path. The inbox keys only take effect when <see cref="InboxEnabled"/>.
/// </summary>
public sealed record IngressBindingEntry(
    int MaxInflight = 0,
    int MaxWaitersPerKey = 0,
    string Inbox = "auto",
    string Mode = "sync",
    double SyncWaitSeconds = 0,
    double MaxPreferWaitSeconds = 60,
    string LaneRelease = "handoff",
    int MaxLaneDepth = 1000,
    int MaxDepth = 100_000,
    int DispatchConcurrency = 16,
    int CascadeConcurrency = 64,
    double LeaseSeconds = 30,
    int MaxAttempts = 8,
    double RetryBackoffMinSeconds = 1,
    double RetryBackoffMaxSeconds = 300,
    string OnPoison = "skip",
    double DedupRetentionHours = 24,
    double DeadRetentionHours = 168,
    bool RequireIdempotencyKey = false,
    bool AcceptWhilePaused = false,
    IReadOnlyDictionary<string, IngressTargetEntry>? Targets = null,
    bool ExactDepth = false)
{
    /// <summary>The settings when no `[ingress]` section is present.</summary>
    public static readonly IngressBindingEntry Default = new();

    public bool InboxEnabled => Inbox is "on" or "auto";
}

/// <summary>`[ingress.targets.&lt;Target&gt;]`: per-target dispatch overrides for the durable inbox.</summary>
public sealed record IngressTargetEntry(int MaxConcurrency = 0, int LaneConcurrency = 1);

/// <summary>
/// `[delivery]`: non-blocking, checkpointed flow control for internal outbox delivery.
/// `ReceiverWaitMs` defaults to null (unbounded, zero extra cost when uncontended).
/// The retry backoff defaults to null: each host has its own default. It applies to busy receivers. The `Failure*` settings
/// apply to deliveries that failed.
/// </summary>
public sealed record DeliveryBindingEntry(
    int? ReceiverWaitMs = null,
    int MaxWaitersPerKey = 0,
    int MaxHops = 0,
    int InternalConcurrency = 64,
    int RetryConcurrency = 32,
    double? RetryBackoffMinMs = null,
    double? RetryBackoffMaxMs = null,
    IReadOnlyDictionary<string, DeliveryTargetEntry>? Targets = null,
    double FailureBackoffMinSeconds = 1,
    double FailureBackoffMaxSeconds = 300,
    double FailureWindowHours = 23,
    int FailureMaxAttempts = 8)
{
    public static readonly DeliveryBindingEntry Default = new();

    public int TargetMaxConcurrency(string target) =>
        Targets is not null && Targets.TryGetValue(target, out var t) ? t.MaxConcurrency : 0;
}

/// <summary>`[delivery.targets.&lt;Target&gt;]`: per-target receiver concurrency cap for internal delivery.</summary>
public sealed record DeliveryTargetEntry(int MaxConcurrency = 0);

/// <summary>
/// `[mcp_server]`: opt-in inbound MCP (Streamable HTTP) service that exposes explicitly listed, verified ingress
/// routes as typed MCP tools. Nothing is exposed unless a `[mcp_server.tools.&lt;name&gt;]` section names it.
/// </summary>
public sealed record McpServerBindingEntry(
    bool Enabled = true,
    string? Token = null,
    string? JwtRole = null,
    IReadOnlyList<string>? AllowedOrigins = null,
    double WaitSeconds = 20,
    string? Instructions = null,
    IReadOnlyDictionary<string, McpServerToolEntry>? Tools = null)
{
    public IReadOnlyDictionary<string, McpServerToolEntry> ToolMap =>
        Tools ?? new Dictionary<string, McpServerToolEntry>(StringComparer.Ordinal);
}

/// <summary>`[mcp_server.tools.&lt;name&gt;]`: one MCP tool bound to one verified external route (`sender: message -> target`).</summary>
public sealed record McpServerToolEntry(
    string Target,
    string Message,
    string Sender,
    string? Description = null,
    string? Title = null,
    bool Destructive = true);

public sealed record SkillBindingEntry(string SourcePath);

public sealed record SandboxSeedFileEntry(
    string? SourcePath = null,
    string? FileStoreScope = null,
    string? FileId = null,
    string DestinationPath = "/workspace",
    bool ReadOnly = false);

public sealed record SandboxCredentialRuleEntry(
    string Name,
    IReadOnlyList<string> Hosts,
    string Header = "Authorization",
    string Scheme = "Bearer",
    string? SecretEnv = null,
    string? SecretValue = null);

public sealed record SandboxCloudIdentityEntry(
    string? AwsRoleArn = null,
    string? AwsRegion = null,
    string? AwsStsEndpoint = null,
    string? AzureManagedIdentityClientId = null,
    string? AzureTenantId = null,
    string? AzureTokenEndpoint = null,
    string? GcpServiceAccount = null,
    string? GcpTokenEndpoint = null,
    int TokenTtlSeconds = 600);

public sealed record SandboxProfileEntry(
    string Name,
    string? Image = null,
    string? DevcontainerPath = null,
    string? SetupScript = null,
    string Workdir = "/workspace",
    bool PersistUserToolchains = true,
    double Cpu = 2.0,
    int MemoryMb = 2048,
    int DiskMb = 10240,
    string Egress = "deny_all",
    IReadOnlyList<string>? AllowedHosts = null,
    IReadOnlyDictionary<string, string>? Env = null,
    IReadOnlyList<SandboxSeedFileEntry>? SeedFiles = null,
    IReadOnlyList<SandboxCredentialRuleEntry>? Credentials = null,
    SandboxCloudIdentityEntry? CloudIdentity = null,
    IReadOnlyDictionary<string, string>? Options = null);

public sealed record SandboxBindingEntry(
    string Backend = "local_dir",
    string? RootDir = null,
    double IdleTtlMinutes = 30.0,
    bool SnapshotOnIdle = true,
    string WorkspaceArchive = "none",
    string? ContainerCli = null,
    IReadOnlyDictionary<string, SandboxProfileEntry>? Profiles = null,
    IReadOnlyDictionary<string, string>? Options = null)
{
    public IReadOnlyDictionary<string, SandboxProfileEntry> ProfileMap =>
        Profiles ?? new Dictionary<string, SandboxProfileEntry>(StringComparer.Ordinal);
}

public sealed record AgentSandboxBindingEntry(
    string? SandboxProfile = null,
    string? SandboxWorkspace = null);

/// <summary>
/// `[events.&lt;name&gt;]`: something an organization listens to on another app's MCP server. A tool or resource is read on a
/// timer, and what is new becomes one of the organization's own messages. An `event` is told by the server itself.
/// </summary>
public sealed record EventBindingEntry(
    ToolBindingEntry Source,
    string? Tool,
    string? Resource,
    IReadOnlyDictionary<string, JsonElement> Arguments,
    TimeSpan Every,
    string? Items,
    string? Id,
    string Message,
    string Sender,
    string? Target,
    IReadOnlyDictionary<string, string> Map,
    IReadOnlyDictionary<string, string> Ignore,
    int MaxPerHour,
    bool Backfill)
{
    /// <summary>What a `map.` value can name besides a path: the whole result as text, the one before it, and the whole item.</summary>
    public const string WholeResult = "$result", PreviousResult = "$previous", WholeItem = "$item";
    public const int MaxPerOrganization = 20, MostPerHour = 1000;

    /// <summary>The MCP event to listen to, in place of a tool or resource. Then there is no timer, and nothing to compare.</summary>
    public string? Event { get; init; }

    /// <summary>One message when the result changes, instead of one for each new item in it.</summary>
    public bool ComparesWholeResult => Map.Values.Any(v => v is WholeResult or PreviousResult);
    public string Reads => Event ?? Tool ?? Resource!;
}

public sealed record OrgBindingsConfig(
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Providers,
    IReadOnlyDictionary<string, ModelTierEntry> ModelTiers,
    IReadOnlyDictionary<string, DecisionTierEntry> DecisionTiers,
    IReadOnlyDictionary<string, double> Tunables,
    IReadOnlyDictionary<string, MemoryBindingEntry>? Memories = null,
    ThreadStoreBindingEntry? Threads = null,
    IReadOnlyDictionary<string, ToolBindingEntry>? Tools = null,
    IReadOnlyDictionary<string, SkillBindingEntry>? Skills = null,
    CopilotBindingEntry? Copilot = null,
    CompactionBindingEntry? ThreadCompaction = null,
    IReadOnlyDictionary<string, CompactionBindingEntry>? AgentCompactions = null,
    ActorStoreBindingEntry? Actors = null,
    CheckpointerBindingEntry? Checkpointer = null,
    TelemetryBindingEntry? Telemetry = null,
    ShadowBindingEntry? Shadow = null,
    IReadOnlyDictionary<string, ExternBindingEntry>? Externs = null,
    ServerBindingEntry? Server = null,
    IngressBindingEntry? Ingress = null,
    DeliveryBindingEntry? Delivery = null,
    FileStoreBindingEntry? Files = null,
    SandboxBindingEntry? Sandboxes = null,
    IReadOnlyDictionary<string, AgentSandboxBindingEntry>? AgentSandboxes = null,
    McpServerBindingEntry? McpServer = null)
{
    public string? ProviderValue(string provider, string key)
    {
        if (Providers.TryGetValue(provider, out var section)
            && section.TryGetValue(key, out var value)
            && !string.IsNullOrWhiteSpace(value)
            && !value.Contains("${", StringComparison.Ordinal))
            return value;
        return null;
    }

    public IReadOnlyDictionary<string, MemoryBindingEntry> MemoryBindings =>
        Memories ?? new Dictionary<string, MemoryBindingEntry>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, ToolBindingEntry> ToolBindings =>
        Tools ?? new Dictionary<string, ToolBindingEntry>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, ExternBindingEntry> ExternBindings =>
        Externs ?? new Dictionary<string, ExternBindingEntry>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, SkillBindingEntry> SkillBindings =>
        Skills ?? new Dictionary<string, SkillBindingEntry>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, CompactionBindingEntry> AgentCompactionBindings =>
        AgentCompactions ?? new Dictionary<string, CompactionBindingEntry>(StringComparer.Ordinal);
    /// <summary>Only the desktop and hosted servers listen. Every other host refuses them (<see cref="OrgBindingsLoader.ValidateAgainstSpec"/>).</summary>
    public IReadOnlyDictionary<string, EventBindingEntry> Events { get; init; } = new Dictionary<string, EventBindingEntry>(StringComparer.Ordinal);
    public MessagingBindings Messaging { get; init; } = MessagingBindings.Empty;
    /// <summary>Every outside service named here, to act on or to listen to.</summary>
    public IEnumerable<ToolBindingEntry> Services => ToolBindings.Values.Concat(Events.Values.Select(e => e.Source));
    public IReadOnlyDictionary<string, AgentSandboxBindingEntry> AgentSandboxBindings =>
        AgentSandboxes ?? new Dictionary<string, AgentSandboxBindingEntry>(StringComparer.Ordinal);
}

public sealed class OrgBindingsValidationException(string message) : Exception(message);

/// <summary>
/// TOML parser and validator for declarative `aorg.&lt;env&gt;.toml` binding overlays.
/// Enforces that every `[tunables]` override stays strictly within its `.aorg`-verified `tunable(default, min..max)` range!
/// </summary>
public static class OrgBindingsLoader
{
    public static OrgBindingsConfig LoadFile(string path)
    {
        var full = Path.GetFullPath(path);
        try
        {
            var dotenv = LoadNearestDotEnv(Path.GetDirectoryName(full));
            return Parse(File.ReadAllText(full), dotenv);
        }
        catch (OrgBindingsValidationException ex)
        {
            throw new OrgBindingsValidationException($"Invalid bindings file '{full}': {ex.Message}");
        }
    }

    public static OrgBindingsConfig Parse(string toml, IReadOnlyDictionary<string, string>? fallbackEnv = null)
        => Parse(toml, fallbackEnv, blockedEnvironmentVariables: null, expandEnvironmentVariables: true);

    public static OrgBindingsConfig ParseRaw(string toml)
        => Parse(toml, fallbackEnv: null, blockedEnvironmentVariables: null, expandEnvironmentVariables: false);

    public static OrgBindingsConfig Parse(
        string toml, IReadOnlyDictionary<string, string>? fallbackEnv, IReadOnlySet<string>? blockedEnvironmentVariables,
        bool expandEnvironmentVariables = true)
    {
        var document = ParseToml(toml);
        string Expand(string value) => expandEnvironmentVariables
            ? ExpandEnvVars(value, fallbackEnv, blockedEnvironmentVariables)
            : value;
        var providerSections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var modelTiers = new Dictionary<string, ModelTierEntry>(StringComparer.Ordinal);
        var decisionTiers = new Dictionary<string, DecisionTierEntry>(StringComparer.Ordinal);
        var memoryBindings = new Dictionary<string, MemoryBindingEntry>(StringComparer.Ordinal);
        var toolBindings = new Dictionary<string, ToolBindingEntry>(StringComparer.Ordinal);
        var externBindings = new Dictionary<string, ExternBindingEntry>(StringComparer.Ordinal);
        var skillBindings = new Dictionary<string, SkillBindingEntry>(StringComparer.Ordinal);
        var agentCompactions = new Dictionary<string, CompactionBindingEntry>(StringComparer.Ordinal);
        ThreadStoreBindingEntry? threadBinding = null;
        ActorStoreBindingEntry? actorBinding = null;
        FileStoreBindingEntry? fileBinding = null;
        CheckpointerBindingEntry? checkpointerBinding = null;
        TelemetryBindingEntry? telemetryBinding = null;
        ShadowBindingEntry? shadowBinding = null;
        ServerBindingEntry? serverBinding = null;
        IngressBindingEntry? ingressBinding = null;
        var ingressTargets = new Dictionary<string, IngressTargetEntry>(StringComparer.Ordinal);
        DeliveryBindingEntry? deliveryBinding = null;
        var deliveryTargets = new Dictionary<string, DeliveryTargetEntry>(StringComparer.Ordinal);
        McpServerBindingEntry? mcpServerBinding = null;
        var mcpServerTools = new Dictionary<string, McpServerToolEntry>(StringComparer.Ordinal);
        var events = new Dictionary<string, EventBindingEntry>(StringComparer.Ordinal);
        var messaging = new MessagingTables();
        CompactionBindingEntry? threadCompaction = null;
        CopilotBindingEntry? copilotBinding = null;
        SandboxBindingEntry? sandboxBinding = null;
        var sandboxProfiles = new Dictionary<string, SandboxProfileEntry>(StringComparer.Ordinal);
        var sandboxProfileEnvs = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var sandboxProfileSeeds = new Dictionary<string, List<SandboxSeedFileEntry>>(StringComparer.Ordinal);
        var sandboxProfileCreds = new Dictionary<string, List<SandboxCredentialRuleEntry>>(StringComparer.Ordinal);
        var sandboxProfileIdentities = new Dictionary<string, SandboxCloudIdentityEntry>(StringComparer.Ordinal);
        var agentSandboxes = new Dictionary<string, AgentSandboxBindingEntry>(StringComparer.Ordinal);
        var tunables = new Dictionary<string, double>(StringComparer.Ordinal);

        string section = "";
        bool sectionIsArrayTable = false;
        var currentProps = new Dictionary<string, string>(StringComparer.Ordinal);
        var currentRawProps = new Dictionary<string, string>(StringComparer.Ordinal);

        void FlushSection()
        {
            ValidateSection(section, sectionIsArrayTable, currentRawProps, currentProps);
            if (MessagingTables.Owns(section))
            {
                messaging.Add(section, sectionIsArrayTable, currentRawProps, value => TomlValue(value, Expand));
            }
            else if (section.StartsWith("models.tiers.", StringComparison.Ordinal))
            {
                var tierName = Unquote(section["models.tiers.".Length..]);
                IReadOnlyList<string>? allowBuiltin = currentRawProps.TryGetValue("allow_builtin_tools", out var rawAllow)
                    ? ParseStringArray(rawAllow, Expand)
                    : null;
                double inUsd = currentProps.TryGetValue("input_usd_per_1m", out var iu) && double.TryParse(iu, CultureInfo.InvariantCulture, out var iuv) ? iuv : 0.0;
                double outUsd = currentProps.TryGetValue("output_usd_per_1m", out var ou) && double.TryParse(ou, CultureInfo.InvariantCulture, out var ouv) ? ouv : 0.0;
                double cachedInUsd = currentProps.TryGetValue("cached_input_usd_per_1m", out var ciu) && double.TryParse(ciu, CultureInfo.InvariantCulture, out var ciuv) ? ciuv : 0.0;
                if (!double.IsFinite(inUsd) || inUsd < 0 || !double.IsFinite(outUsd) || outUsd < 0 || !double.IsFinite(cachedInUsd) || cachedInUsd < 0)
                    throw new OrgBindingsValidationException($"Pricing in [models.tiers.\"{tierName}\"] must be finite and >= 0.");
                modelTiers[tierName] = new ModelTierEntry(
                    Deployment: currentProps.GetValueOrDefault("deployment", ""),
                    Protocol: currentProps.GetValueOrDefault("protocol", ""),
                    Provider: currentProps.GetValueOrDefault("provider", "foundry"),
                    ReasoningEffort: currentProps.GetValueOrDefault("reasoning_effort"),
                    AllowBuiltinTools: allowBuiltin,
                    SystemMessageMode: currentProps.GetValueOrDefault("system_message_mode"),
                    InputUsdPer1M: inUsd,
                    OutputUsdPer1M: outUsd,
                    CachedInputUsdPer1M: cachedInUsd,
                    BackendProvider: currentProps.GetValueOrDefault("backend_provider"));
            }
            else if (section.StartsWith("judges.decision_tiers.", StringComparison.Ordinal))
            {
                var tierName = Unquote(section["judges.decision_tiers.".Length..]);
                double jInUsd = currentProps.TryGetValue("input_usd_per_1m", out var jiu) && double.TryParse(jiu, CultureInfo.InvariantCulture, out var jiuv) ? jiuv : 0.0;
                double jOutUsd = currentProps.TryGetValue("output_usd_per_1m", out var jou) && double.TryParse(jou, CultureInfo.InvariantCulture, out var jouv) ? jouv : 0.0;
                if (!double.IsFinite(jInUsd) || jInUsd < 0 || !double.IsFinite(jOutUsd) || jOutUsd < 0)
                    throw new OrgBindingsValidationException($"Pricing in [judges.decision_tiers.\"{tierName}\"] must be finite and >= 0.");
                decisionTiers[tierName] = new DecisionTierEntry(
                    Deployment: currentProps.GetValueOrDefault("deployment", ""),
                    Mode: currentProps.GetValueOrDefault("mode", ""),
                    Provider: currentProps.GetValueOrDefault("provider", "foundry"),
                    InputUsdPer1M: jInUsd,
                    OutputUsdPer1M: jOutUsd);
            }
            else if (section.StartsWith("memories.", StringComparison.Ordinal))
            {
                var storeKey = Unquote(section["memories.".Length..]);
                memoryBindings[storeKey] = new MemoryBindingEntry(
                    Backend: currentProps.GetValueOrDefault("backend", "in_memory"),
                    Path: currentProps.GetValueOrDefault("path"),
                    Deployment: currentProps.GetValueOrDefault("deployment"),
                    Options: new Dictionary<string, string>(currentProps, StringComparer.Ordinal));
            }
            else if (section.StartsWith("tools.", StringComparison.Ordinal))
            {
                var toolKey = Unquote(section["tools.".Length..]);
                var opMap = new Dictionary<string, string>(StringComparer.Ordinal);
                var subcommands = new Dictionary<string, string>(StringComparer.Ordinal);
                var env = new Dictionary<string, string>(StringComparer.Ordinal);
                var headers = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (pk, pv) in currentProps)
                {
                    if (pk.StartsWith("map.", StringComparison.Ordinal)) opMap[pk["map.".Length..]] = pv;
                    else if (pk.StartsWith("subcommand.", StringComparison.Ordinal)) subcommands[pk["subcommand.".Length..]] = pv;
                    else if (pk.StartsWith("env.", StringComparison.Ordinal)) env[pk["env.".Length..]] = pv;
                    else if (pk.StartsWith("header.", StringComparison.Ordinal)) headers[pk["header.".Length..]] = pv;
                }
                IReadOnlyList<string>? parsedArgs = currentRawProps.TryGetValue("args", out var rawArgs)
                    ? ParseStringArray(rawArgs, Expand)
                    : null;
                int timeout = currentProps.TryGetValue("timeout_sec", out var ts) && int.TryParse(ts, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tval)
                    ? tval : 120;
                double toolCost = 0;
                bool hasToolCost = currentProps.TryGetValue("cost_usd_per_call", out var tcStr);
                if (hasToolCost && (!double.TryParse(tcStr, CultureInfo.InvariantCulture, out toolCost)
                    || !double.IsFinite(toolCost) || toolCost < 0))
                    throw new OrgBindingsValidationException($"[tools.\"{toolKey}\"].cost_usd_per_call must be finite and >= 0.");
                string? toolSandboxProfile = null;
                if (currentProps.TryGetValue("sandbox_profile", out var tsp))
                {
                    var trimmed = tsp.Trim();
                    if (string.IsNullOrWhiteSpace(trimmed))
                        throw new OrgBindingsValidationException($"[tools.{toolKey}].sandbox_profile cannot be empty.");
                    toolSandboxProfile = trimmed;
                }
                string? toolSandboxScope = null;
                if (currentProps.TryGetValue("sandbox_scope", out var tss))
                {
                    var trimmed = tss.Trim().ToLowerInvariant();
                    if (trimmed is not ("shared" or "correlation" or "entity" or "caller"))
                        throw new OrgBindingsValidationException(
                            $"[tools.{toolKey}].sandbox_scope must be \"shared\", \"correlation\", \"entity\", or \"caller\" (got '{tss}').");
                    toolSandboxScope = trimmed;
                }
                string? toolSandboxWorkspace = null;
                if (currentProps.TryGetValue("sandbox_workspace", out var tsw))
                {
                    var trimmed = tsw.Trim();
                    if (string.IsNullOrWhiteSpace(trimmed))
                        throw new OrgBindingsValidationException($"[tools.{toolKey}].sandbox_workspace cannot be empty.");
                    toolSandboxWorkspace = trimmed;
                }
                toolBindings[toolKey] = new ToolBindingEntry(
                    Backend: currentProps.GetValueOrDefault("backend", "native"),
                    Transport: currentProps.GetValueOrDefault("transport"),
                    Command: currentProps.GetValueOrDefault("command"),
                    Args: parsedArgs,
                    Url: currentProps.GetValueOrDefault("url"),
                    WorkingDirectory: currentProps.GetValueOrDefault("cwd"),
                    TimeoutSeconds: timeout,
                    OpMap: opMap.Count > 0 ? opMap : null,
                    Subcommands: subcommands.Count > 0 ? subcommands : null,
                    Env: env.Count > 0 ? env : null,
                    CostUsdPerCall: toolCost,
                    Headers: headers.Count > 0 ? headers : null,
                    SandboxProfile: toolSandboxProfile,
                    SandboxScope: toolSandboxScope,
                    SandboxWorkspace: toolSandboxWorkspace) { HasExplicitCost = hasToolCost };
            }
            else if (section.StartsWith("externs.", StringComparison.Ordinal))
            {
                var extKey = Unquote(section["externs.".Length..]);
                var headers = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (pk, pv) in currentProps)
                    if (pk.StartsWith("header.", StringComparison.Ordinal))
                        headers[pk["header.".Length..]] = pv;
                int timeout = currentProps.TryGetValue("timeout_sec", out var ts) && int.TryParse(ts, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tval)
                    ? tval : 30;
                long fuel = currentProps.TryGetValue("fuel", out var fs) && long.TryParse(fs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fval) && fval > 0
                    ? fval : 1_000_000;
                externBindings[extKey] = new ExternBindingEntry(
                    Backend: currentProps.GetValueOrDefault("backend", "http"),
                    Url: currentProps.GetValueOrDefault("url"),
                    TimeoutSeconds: timeout,
                    Headers: headers.Count > 0 ? headers : null,
                    ModulePath: currentProps.GetValueOrDefault("module"),
                    ExportName: currentProps.GetValueOrDefault("export"),
                    FuelLimit: fuel);
            }
            else if (section == "server")
            {
                var rolePrincipals = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                if (serverBinding?.RolePrincipals is { } existingPrincipals)
                    foreach (var (rk, rv) in existingPrincipals) rolePrincipals[rk] = rv;
                foreach (var (pk, pv) in currentProps)
                {
                    var prefix = pk.StartsWith("role_principal.", StringComparison.Ordinal) ? "role_principal."
                        : pk.StartsWith("role_principals.", StringComparison.Ordinal) ? "role_principals." : null;
                    if (prefix is not null)
                    {
                        var roleName = pk[prefix.Length..];
                        var items = pv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        if (items.Length > 0) rolePrincipals[roleName] = items;
                    }
                }
                bool reqTs = currentProps.TryGetValue("ingress_require_timestamp", out var rts)
                    && string.Equals(rts, "true", StringComparison.OrdinalIgnoreCase);
                int maxSkew = currentProps.TryGetValue("ingress_max_skew_sec", out var msk) && int.TryParse(msk, NumberStyles.Integer, CultureInfo.InvariantCulture, out var msv) && msv > 0
                    ? msv : 300;
                double? PositiveSeconds(string key)
                {
                    if (!currentProps.TryGetValue(key, out var raw)) return null;
                    if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v) || v <= 0)
                        throw new OrgBindingsValidationException($"[server].{key} must be a finite number > 0 (got '{raw}').");
                    return v;
                }
                serverBinding = new ServerBindingEntry(
                    IngressHmacSecret: currentProps.GetValueOrDefault("ingress_hmac_secret"),
                    EgressWebhookUrl: currentProps.GetValueOrDefault("egress_webhook_url"),
                    EgressHmacSecret: currentProps.GetValueOrDefault("egress_hmac_secret"),
                    RoleTaskMode: currentProps.GetValueOrDefault("role_task_mode"),
                    RoleTaskHmacSecret: currentProps.GetValueOrDefault("role_task_hmac_secret"),
                    RoleTaskWebhookUrl: currentProps.GetValueOrDefault("role_task_webhook_url"),
                    RolePrincipals: rolePrincipals.Count > 0 ? rolePrincipals : null,
                    AdminApiKey: currentProps.GetValueOrDefault("admin_api_key"),
                    OidcAuthority: currentProps.GetValueOrDefault("oidc_authority"),
                    OidcAudience: currentProps.GetValueOrDefault("oidc_audience"),
                    JwtHmacSecret: currentProps.GetValueOrDefault("jwt_hmac_secret"),
                    JwtIssuer: currentProps.GetValueOrDefault("jwt_issuer"),
                    JwtAudience: currentProps.GetValueOrDefault("jwt_audience"),
                    IngressRequireTimestamp: reqTs,
                    IngressMaxSkewSeconds: maxSkew,
                    AdminRole: currentProps.GetValueOrDefault("admin_role"),
                    ClusterForwardTimeoutSeconds: PositiveSeconds("cluster_forward_timeout_sec"),
                    OrleansResponseTimeoutSeconds: PositiveSeconds("orleans_response_timeout_sec"));
            }
            else if (section == "server.role_principals")
            {
                var merged = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                if (serverBinding?.RolePrincipals is { } existingPrincipals)
                    foreach (var (rk, rv) in existingPrincipals) merged[rk] = rv;
                foreach (var (roleName, pv) in currentProps)
                {
                    var items = pv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (items.Length > 0) merged[roleName] = items;
                }
                serverBinding = (serverBinding ?? new ServerBindingEntry()) with { RolePrincipals = merged.Count > 0 ? merged : null };
            }
            else if (section == "ingress")
            {
                ingressBinding = ParseIngressSection(currentRawProps, currentProps);
            }
            else if (section.StartsWith("ingress.targets.", StringComparison.Ordinal))
            {
                var targetName = Unquote(section["ingress.targets.".Length..]);
                ingressTargets[targetName] = ParseIngressTargetSection(targetName, currentRawProps);
            }
            else if (section == "mcp_server")
            {
                if (mcpServerBinding is not null || sectionIsArrayTable)
                    throw new OrgBindingsValidationException("Only one [mcp_server] section is allowed.");
                mcpServerBinding = ParseMcpServerSection(currentRawProps, currentProps, Expand);
            }
            else if (section.StartsWith("mcp_server.tools.", StringComparison.Ordinal))
            {
                var toolName = Unquote(section["mcp_server.tools.".Length..]);
                if (sectionIsArrayTable || mcpServerTools.ContainsKey(toolName))
                    throw new OrgBindingsValidationException($"[mcp_server.tools.{toolName}] is declared more than once.");
                mcpServerTools[toolName] = ParseMcpServerToolSection(toolName, currentRawProps, currentProps);
            }
            else if (section.StartsWith("mcp_server.", StringComparison.Ordinal) && section != "mcp_server.tools")
                throw new OrgBindingsValidationException($"Unknown section [{section}]. Expected [mcp_server.tools.<name>].");
            else if (section == "events" || section.StartsWith("events.", StringComparison.Ordinal))
            {
                var eventName = section == "events" ? "" : Unquote(section["events.".Length..]);
                // Names become file names, and some disks don't tell New from new.
                if (sectionIsArrayTable || events.Keys.Any(k => k.Equals(eventName, StringComparison.OrdinalIgnoreCase)))
                    throw new OrgBindingsValidationException($"[events.{eventName}] is declared more than once. Names that differ only in capitals count as the same.");
                events[eventName] = ParseEventSection(eventName, currentRawProps, currentProps, Expand);
            }
            else if (section == "delivery")
            {
                deliveryBinding = ParseDeliverySection(currentRawProps);
            }
            else if (section.StartsWith("delivery.targets.", StringComparison.Ordinal))
            {
                var targetName = Unquote(section["delivery.targets.".Length..]);
                deliveryTargets[targetName] = ParseDeliveryTargetSection(targetName, currentRawProps);
            }
            else if (section.StartsWith("skills.", StringComparison.Ordinal))
            {
                var skillKey = Unquote(section["skills.".Length..]);
                if (currentProps.TryGetValue("source", out var srcPath))
                    skillBindings[skillKey] = new SkillBindingEntry(srcPath);
            }
            else if (section == "threads")
            {
                double? ttlHours = currentProps.TryGetValue("ttl_hours", out var ttlStr)
                    ? double.Parse(ttlStr, CultureInfo.InvariantCulture)
                    : null;
                if (ttlHours is <= 0)
                    throw new OrgBindingsValidationException($"[threads].ttl_hours must be > 0 (got {ttlHours}).");
                threadBinding = new ThreadStoreBindingEntry(
                    Backend: currentProps.GetValueOrDefault("backend", "in_memory"),
                    Path: currentProps.GetValueOrDefault("path"),
                    TtlHours: ttlHours,
                    Options: new Dictionary<string, string>(currentProps, StringComparer.Ordinal));
            }
            else if (section == "actors")
            {
                var actorBackend = currentProps.GetValueOrDefault("backend", "in_memory").Trim();
                if (string.IsNullOrWhiteSpace(actorBackend))
                    throw new OrgBindingsValidationException("[actors].backend cannot be empty.");
                actorBinding = new ActorStoreBindingEntry(
                    Backend: actorBackend,
                    Path: currentProps.GetValueOrDefault("path"),
                    Options: new Dictionary<string, string>(currentProps, StringComparer.Ordinal));
            }
            else if (section == "files")
            {
                fileBinding = ParseFilesSection(currentRawProps, currentProps, Expand);
            }
            else if (section == "checkpointer")
            {
                var cpBackend = currentProps.GetValueOrDefault("backend", "memory").Trim().ToLowerInvariant();
                if (cpBackend is not ("memory" or "sqlite" or "postgres"))
                    throw new OrgBindingsValidationException(
                        $"Invalid checkpointer backend '{cpBackend}' in [checkpointer]. Expected 'memory', 'sqlite', or 'postgres'.");
                checkpointerBinding = new CheckpointerBindingEntry(
                    Backend: cpBackend,
                    Path: currentProps.GetValueOrDefault("path"),
                    ConnectionString: currentProps.GetValueOrDefault("connection_string"),
                    Options: new Dictionary<string, string>(currentProps, StringComparer.Ordinal));
            }
            else if (section == "telemetry")
            {
                telemetryBinding = new TelemetryBindingEntry(
                    OtlpEndpoint: currentProps.GetValueOrDefault("otlp_endpoint"),
                    ServiceName: currentProps.GetValueOrDefault("service_name"),
                    ReplayLogPath: currentProps.GetValueOrDefault("replay_log"));
            }
            else if (section == "shadow")
            {
                double rate = currentProps.TryGetValue("sample_rate", out var rs)
                    ? double.Parse(rs, CultureInfo.InvariantCulture)
                    : 1.0;
                if (double.IsNaN(rate) || rate < 0.0 || rate > 1.0)
                    throw new OrgBindingsValidationException($"[shadow].sample_rate must be in [0.0, 1.0] (got {rate}).");
                shadowBinding = new ShadowBindingEntry(
                    BundlePath: currentProps.GetValueOrDefault("bundle"),
                    TunablesFile: currentProps.GetValueOrDefault("tunables_file"),
                    DivergenceLogPath: currentProps.GetValueOrDefault("divergence_log"),
                    SampleRate: rate);
            }
            else if (section == "threads.compaction")
            {
                threadCompaction = ParseCompactionProps(currentProps, section);
            }
            else if (section.StartsWith("agents.", StringComparison.Ordinal) && section.EndsWith(".compaction", StringComparison.Ordinal))
            {
                var agentKey = Unquote(section["agents.".Length..^".compaction".Length]);
                agentCompactions[agentKey] = ParseCompactionProps(currentProps, section);
            }
            else if (section == "copilot")
            {
                bool useLoggedIn = !currentProps.TryGetValue("use_logged_in_user", out var uli)
                                   || !string.Equals(uli, "false", StringComparison.OrdinalIgnoreCase);
                copilotBinding = new CopilotBindingEntry(
                    WorkingDirectory: currentProps.GetValueOrDefault("cwd"),
                    GitHubToken: currentProps.GetValueOrDefault("github_token"),
                    UseLoggedInUser: useLoggedIn,
                    CliPath: currentProps.GetValueOrDefault("cli_path"));
            }
            else if (section == "sandboxes")
            {
                sandboxBinding = ParseSandboxesSection(currentRawProps, currentProps);
            }
            else if (section.StartsWith("sandboxes.profiles.", StringComparison.Ordinal))
            {
                var rest = section["sandboxes.profiles.".Length..];
                if (rest.EndsWith(".env", StringComparison.Ordinal))
                {
                    var profileName = Unquote(rest[..^".env".Length]);
                    if (!sandboxProfileEnvs.TryGetValue(profileName, out var envMap))
                        sandboxProfileEnvs[profileName] = envMap = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var (ek, ev) in currentProps) envMap[ek] = ev;
                }
                else if (rest.EndsWith(".seed_files", StringComparison.Ordinal))
                {
                    if (!sectionIsArrayTable)
                        throw new OrgBindingsValidationException($"[{section}] must be an array of tables (use [[{section}]]).");
                    var profileName = Unquote(rest[..^".seed_files".Length]);
                    if (!sandboxProfileSeeds.TryGetValue(profileName, out var seeds))
                        sandboxProfileSeeds[profileName] = seeds = [];
                    seeds.Add(ParseSandboxSeedFile(profileName, currentRawProps, currentProps));
                }
                else if (rest.EndsWith(".credentials", StringComparison.Ordinal))
                {
                    if (!sectionIsArrayTable)
                        throw new OrgBindingsValidationException($"[{section}] must be an array of tables (use [[{section}]]).");
                    var profileName = Unquote(rest[..^".credentials".Length]);
                    if (!sandboxProfileCreds.TryGetValue(profileName, out var creds))
                        sandboxProfileCreds[profileName] = creds = [];
                    creds.Add(ParseSandboxCredentialRule(profileName, currentRawProps, currentProps, Expand));
                }
                else if (rest.EndsWith(".cloud_identity", StringComparison.Ordinal))
                {
                    var profileName = Unquote(rest[..^".cloud_identity".Length]);
                    sandboxProfileIdentities[profileName] = ParseSandboxCloudIdentity(profileName, currentRawProps, currentProps);
                }
                else
                {
                    var profileName = Unquote(rest);
                    var parsedProfile = ParseSandboxProfileSection(profileName, currentRawProps, currentProps, Expand);
                    sandboxProfiles[profileName] = parsedProfile;
                    if (parsedProfile.Env is { Count: > 0 })
                    {
                        if (!sandboxProfileEnvs.TryGetValue(profileName, out var envMap))
                            sandboxProfileEnvs[profileName] = envMap = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var (ek, ev) in parsedProfile.Env) envMap[ek] = ev;
                    }
                }
            }
            else if (section.StartsWith("agents.", StringComparison.Ordinal) && !section.EndsWith(".compaction", StringComparison.Ordinal))
            {
                var agentKey = Unquote(section["agents.".Length..]);
                string? trimmedProfile = null;
                if (currentProps.TryGetValue("sandbox_profile", out var profileName))
                {
                    trimmedProfile = profileName.Trim();
                    if (string.IsNullOrWhiteSpace(trimmedProfile))
                        throw new OrgBindingsValidationException($"[agents.{agentKey}].sandbox_profile cannot be empty.");
                }
                string? trimmedWorkspace = null;
                if (currentProps.TryGetValue("sandbox_workspace", out var workspaceName))
                {
                    trimmedWorkspace = workspaceName.Trim();
                    if (string.IsNullOrWhiteSpace(trimmedWorkspace))
                        throw new OrgBindingsValidationException($"[agents.{agentKey}].sandbox_workspace cannot be empty.");
                    if (trimmedProfile is null)
                        throw new OrgBindingsValidationException($"[agents.{agentKey}].sandbox_workspace requires sandbox_profile to be set.");
                }
                if (trimmedProfile is not null)
                {
                    agentSandboxes[agentKey] = new AgentSandboxBindingEntry(
                        SandboxProfile: trimmedProfile,
                        SandboxWorkspace: trimmedWorkspace);
                }
            }
            else if (section.Length > 0 && !IsProviderSection(section) && !IsParentSection(section))
                throw new OrgBindingsValidationException($"Unknown section [{section}].");
            currentProps.Clear();
            currentRawProps.Clear();
        }

        void Assign(KeyValueSyntax assignment)
        {
            var keyText = Slice(toml, assignment.Key!).Trim();
            var key = MessagingTables.Owns(section) ? Unquote(keyText) : AssignmentKey(assignment.Key!);
            var val = Slice(toml, assignment.Value!);
            if (assignment.Value is not StringValueSyntax) val = StripValueComments(val);
            var expanded = assignment.Value is StringValueSyntax str && val.StartsWith("\"\"\"", StringComparison.Ordinal)
                ? str.Value ?? "" : Unquote(val);
            if (assignment.Value is StringValueSyntax literal && val.StartsWith("'''", StringComparison.Ordinal))
                expanded = literal.Value ?? "";
            if (section.Length == 0)
                throw new OrgBindingsValidationException($"Unknown key '{key}' at the top level. Expected a bindings section such as [actors] or [server].");

            if (MessagingTables.Owns(section))
            {
                if (key.Contains('.') && key == keyText)
                    throw new OrgBindingsValidationException($"Quote dotted destinations in [{section}].");
                if (!currentRawProps.TryAdd(key, val))
                    throw new OrgBindingsValidationException($"Duplicate key '{key}' in [{section}].");
            }
            else if (!sectionIsArrayTable && IsProviderSection(section))
            {
                if (!providerSections.TryGetValue(section, out var bag))
                {
                    bag = new Dictionary<string, string>(StringComparer.Ordinal);
                    providerSections[section] = bag;
                }
                if (!bag.TryAdd(key, Expand(expanded)))
                    throw new OrgBindingsValidationException($"Duplicate key '{key}' in [{section}].");
            }
            else if (section == "tunables")
            {
                if (!double.TryParse(val, CultureInfo.InvariantCulture, out var tunable))
                    throw new OrgBindingsValidationException($"[tunables].{key} must be a number.");
                if (!tunables.TryAdd(key, tunable))
                    throw new OrgBindingsValidationException($"Duplicate key '{key}' in [{section}].");
            }
            else
            {
                if (currentRawProps.ContainsKey(key))
                    throw new OrgBindingsValidationException($"Duplicate key '{key}' in [{section}].");
                currentProps[key] = Expand(expanded);
                currentRawProps[key] = val;
            }
        }

        foreach (var assignment in document.KeyValues) Assign(assignment);
        foreach (var table in document.Tables)
        {
            FlushSection();
            section = TableName(table.Name!);
            sectionIsArrayTable = table is TableArraySyntax;
            foreach (var assignment in table.Items) Assign(assignment);
        }
        FlushSection();
        if (ingressTargets.Count > 0)
            ingressBinding = (ingressBinding ?? new IngressBindingEntry()) with { Targets = ingressTargets };
        if (deliveryTargets.Count > 0)
            deliveryBinding = (deliveryBinding ?? new DeliveryBindingEntry()) with { Targets = deliveryTargets };
        if (mcpServerTools.Count > 0)
            mcpServerBinding = (mcpServerBinding ?? new McpServerBindingEntry()) with { Tools = mcpServerTools };

        if (sandboxBinding is not null || sandboxProfiles.Count > 0 || sandboxProfileEnvs.Count > 0
            || sandboxProfileSeeds.Count > 0 || sandboxProfileCreds.Count > 0 || sandboxProfileIdentities.Count > 0)
        {
            var allProfileNames = new HashSet<string>(sandboxProfiles.Keys, StringComparer.Ordinal);
            allProfileNames.UnionWith(sandboxProfileEnvs.Keys);
            allProfileNames.UnionWith(sandboxProfileSeeds.Keys);
            allProfileNames.UnionWith(sandboxProfileCreds.Keys);
            allProfileNames.UnionWith(sandboxProfileIdentities.Keys);

            var mergedProfiles = new Dictionary<string, SandboxProfileEntry>(StringComparer.Ordinal);
            foreach (var pname in allProfileNames)
            {
                var baseProfile = sandboxProfiles.TryGetValue(pname, out var p) ? p : new SandboxProfileEntry(pname);
                var mergedEnv = sandboxProfileEnvs.TryGetValue(pname, out var envMap) && envMap.Count > 0
                    ? (IReadOnlyDictionary<string, string>)envMap
                    : baseProfile.Env;
                var mergedSeeds = sandboxProfileSeeds.TryGetValue(pname, out var seeds) && seeds.Count > 0
                    ? (IReadOnlyList<SandboxSeedFileEntry>)seeds
                    : baseProfile.SeedFiles;
                var mergedCreds = sandboxProfileCreds.TryGetValue(pname, out var creds) && creds.Count > 0
                    ? (IReadOnlyList<SandboxCredentialRuleEntry>)creds
                    : baseProfile.Credentials;
                var mergedId = sandboxProfileIdentities.TryGetValue(pname, out var cid) ? cid : baseProfile.CloudIdentity;
                mergedProfiles[pname] = baseProfile with
                {
                    Env = mergedEnv,
                    SeedFiles = mergedSeeds,
                    Credentials = mergedCreds,
                    CloudIdentity = mergedId
                };
            }
            sandboxBinding = (sandboxBinding ?? new SandboxBindingEntry()) with { Profiles = mergedProfiles };
        }

        ValidateSandboxBindings(sandboxBinding, agentSandboxes, toolBindings);

        var providers = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, bag) in providerSections)
            providers[name] = bag;

        return new OrgBindingsConfig(
            providers, modelTiers, decisionTiers, tunables, memoryBindings, threadBinding,
            toolBindings, skillBindings, copilotBinding, threadCompaction,
            agentCompactions.Count > 0 ? agentCompactions : null,
            actorBinding, checkpointerBinding, telemetryBinding, shadowBinding,
            externBindings.Count > 0 ? externBindings : null,
            serverBinding,
            ingressBinding,
            deliveryBinding,
            fileBinding,
            sandboxBinding,
            agentSandboxes.Count > 0 ? agentSandboxes : null,
            mcpServerBinding) { Events = events, Messaging = messaging.Build() };
    }

    private static DocumentSyntax ParseToml(string toml)
    {
        var syntax = CommentCarriageReturns(toml);
        var document = SyntaxParser.Parse(syntax, "bindings.toml", validate: true);
        var problem = document.Diagnostics.FirstOrDefault(d => d.Kind == DiagnosticMessageKind.Error);
        if (problem is not null)
        {
            var line = problem.Span.Start.Line;
            var key = toml.Split('\n').ElementAtOrDefault(line);
            var eventArgument = key is null ? null : Regex.Match(key, @"^\s*(with\.[A-Za-z0-9_-]+)\s*=");
            var hint = eventArgument?.Success == true
                ? $" '{eventArgument.Groups[1].Value}' must be text in quotes, a number, true, false, a list, or an object such as {{ key = \"value\" }}, on one line."
                : "";
            throw new OrgBindingsValidationException($"Invalid TOML at line {line + 1}, column {problem.Span.Start.Column + 1}: {problem.Message}{hint}");
        }
        try
        {
            // Syntax parsing alone does not reject duplicate or conflicting dotted keys/tables.
            _ = TomlSerializer.Deserialize<TomlTable>(syntax);
        }
        catch (TomlException ex)
        {
            throw new OrgBindingsValidationException($"Invalid TOML: {ex.Message}");
        }
        return document;
    }

    private static string CommentCarriageReturns(string toml)
    {
        if (!toml.Contains('\r')) return toml;
        char[]? normalized = null;
        var quote = '\0';
        var multiline = false;
        var comment = false;
        for (var i = 0; i < toml.Length; i++)
        {
            var c = toml[i];
            if (c == '\n') { comment = false; continue; }
            if (comment)
            {
                if (c == '\r' && (i + 1 == toml.Length || toml[i + 1] != '\n'))
                {
                    normalized ??= toml.ToCharArray();
                    normalized[i] = ' ';
                }
                continue;
            }
            if (quote == '\0')
            {
                if (c == '#') comment = true;
                else if (c is '"' or '\'')
                {
                    quote = c;
                    multiline = i + 2 < toml.Length && toml[i + 1] == c && toml[i + 2] == c;
                    if (multiline) i += 2;
                }
            }
            else if (quote == '"' && c == '\\' && i + 1 < toml.Length) i++;
            else if (c == quote)
            {
                if (!multiline) quote = '\0';
                else if (i + 2 < toml.Length && toml[i + 1] == quote && toml[i + 2] == quote)
                {
                    while (i < toml.Length && toml[i] == quote) i++;
                    i--; quote = '\0'; multiline = false;
                }
            }
        }
        return normalized is null ? toml : new string(normalized);
    }

    private static string Slice(string toml, SyntaxNode node) => toml.Substring(node.Span.Offset, node.Span.Length);

    private static string KeyPart(BareKeyOrStringValueSyntax part) =>
        part is StringValueSyntax str ? str.Value ?? "" : ((BareKeySyntax)part).Key!.Text ?? "";

    private static string AssignmentKey(KeySyntax key) =>
        string.Join(".", new[] { KeyPart(key.Key!) }.Concat(key.DotKeys.Select(d => KeyPart(d.Key!))));

    private static string TableName(KeySyntax key)
    {
        static string Part(BareKeyOrStringValueSyntax part)
        {
            var text = KeyPart(part);
            return text.Contains('.') || text.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-') ? $"\"{text}\"" : text;
        }
        return string.Join(".", new[] { Part(key.Key!) }.Concat(key.DotKeys.Select(d => Part(d.Key!))));
    }

    private static readonly string[] StructuralSections =
        ["models", "judges", "memories", "tools", "externs", "skills", "tunables", "threads", "actors", "files",
         "checkpointer", "telemetry", "shadow", "copilot", "server", "ingress", "delivery", "sandboxes", "agents",
         "mcp_server", "events", "messaging", "inputs", "outputs"];

    private static readonly string[] ParentSections =
        ["models", "models.tiers", "judges", "judges.decision_tiers", "memories", "tools", "externs", "skills", "agents",
         "sandboxes.profiles", "ingress.targets", "delivery.targets", "mcp_server.tools", "tunables"];

    private static bool IsParentSection(string section) => ParentSections.Contains(section, StringComparer.Ordinal);

    private static readonly string[] ServerKeys =
        ["ingress_hmac_secret", "egress_webhook_url", "egress_hmac_secret", "role_task_mode", "role_task_hmac_secret",
         "role_task_webhook_url", "admin_api_key", "oidc_authority", "oidc_audience", "jwt_hmac_secret", "jwt_issuer",
         "jwt_audience", "ingress_require_timestamp", "ingress_max_skew_sec", "admin_role", "cluster_forward_timeout_sec",
         "orleans_response_timeout_sec"];
    private static readonly string[] ToolKeys =
        ["backend", "transport", "command", "args", "url", "cwd", "timeout_sec", "cost_usd_per_call", "sandbox_profile",
         "sandbox_scope", "sandbox_workspace"];
    private static readonly string[] ExternKeys = ["backend", "url", "timeout_sec", "module", "export", "fuel"];
    private static readonly string[] CompactionKeys =
        ["strategy", "trigger_tokens", "trigger_ratio", "keep_last_turns", "summarizer_tier", "max_tool_result_chars"];

    private static void ValidateSection(string section, bool array, Dictionary<string, string> raw, Dictionary<string, string> expanded)
    {
        if (section.Length == 0) return;
        if (array && !MessagingTables.Owns(section) && !(section.StartsWith("sandboxes.profiles.", StringComparison.Ordinal)
            && (section.EndsWith(".seed_files", StringComparison.Ordinal) || section.EndsWith(".credentials", StringComparison.Ordinal))))
            throw new OrgBindingsValidationException($"[{section}] cannot be an array of tables.");
        if (section == "models") AllowKeys(section, raw, ["tiers"], ["tiers."]);
        else if (section == "judges") AllowKeys(section, raw, ["decision_tiers"], ["decision_tiers."]);
        if (IsParentSection(section))
        {
            if (raw.Count > 0)
                throw new OrgBindingsValidationException($"Assignments in [{section}] are not supported. Use a named table such as [{section}.<name>].");
            return;
        }

        if (section == "server") AllowKeys(section, raw, ServerKeys, ["role_principal.", "role_principals."]);
        else if (section == "telemetry") AllowKeys(section, raw, ["otlp_endpoint", "service_name", "replay_log"]);
        else if (section == "shadow") AllowKeys(section, raw, ["bundle", "tunables_file", "divergence_log", "sample_rate"]);
        else if (section == "copilot") AllowKeys(section, raw, ["cwd", "github_token", "use_logged_in_user", "cli_path"]);
        else if (section == "threads.compaction" || section.StartsWith("agents.", StringComparison.Ordinal) && section.EndsWith(".compaction", StringComparison.Ordinal))
            AllowKeys(section, raw, CompactionKeys);
        else if (section.StartsWith("agents.", StringComparison.Ordinal))
            AllowKeys(section, raw, ["sandbox_profile", "sandbox_workspace"]);
        else if (section.StartsWith("tools.", StringComparison.Ordinal))
            AllowKeys(section, raw, ToolKeys, ["map.", "subcommand.", "env.", "header."]);
        else if (section.StartsWith("externs.", StringComparison.Ordinal))
            AllowKeys(section, raw, ExternKeys, ["header."]);
        else if (section.StartsWith("skills.", StringComparison.Ordinal))
            AllowKeys(section, raw, ["source"]);
        else if (section == "actors")
        {
            expanded.TryGetValue("backend", out var value);
            string[]? actorKeys = value?.Trim().ToLowerInvariant() switch
            {
                null or "" or "in_memory" or "json_dir" => ["backend", "path"],
                "postgres" => ["backend", "path", "connection_string", "host", "port", "database", "db", "username", "user", "password",
                    "password_file", "password_refresh_sec", "ssl_mode", "trust_server_certificate", "max_pool_size", "pool_timeout_sec", "max_pool_waiters"],
                "azure_table" => ["backend", "path", "connection_string", "table_endpoint", "account_url", "account_name",
                    "managed_identity_client_id", "azure_managed_identity_client_id", "table", "reminders_table", "inbox_table"],
                "cosmos" => ["backend", "path", "connection_string", "endpoint", "managed_identity_client_id", "database", "container",
                    "reminders_container", "inbox_container", "disable_ssl_verify"],
                _ => null // Plugin backends own their option bags.
            };
            if (actorKeys is not null)
                AllowKeys(section, raw, actorKeys, allowUnknown: value?.Trim().ToLowerInvariant() is "postgres" or "azure_table" or "cosmos");
        }
        else if (section == "threads")
        {
            var backend = expanded.TryGetValue("backend", out var value) ? value.Trim().ToLowerInvariant() : "in_memory";
            if (backend is "in_memory" or "json_dir") AllowKeys(section, raw, ["backend", "path", "ttl_hours"]);
        }
        else if (section == "checkpointer")
        {
            var backend = expanded.TryGetValue("backend", out var value) ? value.Trim().ToLowerInvariant() : "memory";
            if (backend is "memory" or "sqlite") AllowKeys(section, raw, ["backend", "path", "connection_string"]);
        }
        else if (section.StartsWith("models.", StringComparison.Ordinal) && !section.StartsWith("models.tiers.", StringComparison.Ordinal)
            || section.StartsWith("judges.", StringComparison.Ordinal) && !section.StartsWith("judges.decision_tiers.", StringComparison.Ordinal)
            || section.StartsWith("threads.", StringComparison.Ordinal) && section != "threads.compaction"
            || section.StartsWith("ingress.", StringComparison.Ordinal) && !section.StartsWith("ingress.targets.", StringComparison.Ordinal)
            || section.StartsWith("delivery.", StringComparison.Ordinal) && !section.StartsWith("delivery.targets.", StringComparison.Ordinal)
            || section.StartsWith("sandboxes.", StringComparison.Ordinal) && !section.StartsWith("sandboxes.profiles.", StringComparison.Ordinal))
            throw new OrgBindingsValidationException($"Unknown section [{section}].");
        else if (section.StartsWith("sandboxes.profiles.", StringComparison.Ordinal))
        {
            var rest = section["sandboxes.profiles.".Length..];
            if (rest.EndsWith(".seed_files", StringComparison.Ordinal))
                AllowKeys(section, raw, ["src", "file_store_scope", "file_id", "dest", "readonly"]);
            else if (rest.EndsWith(".credentials", StringComparison.Ordinal))
                AllowKeys(section, raw, ["name", "hosts", "header", "scheme", "secret_env", "secret_value"]);
            else if (rest.EndsWith(".cloud_identity", StringComparison.Ordinal))
                AllowKeys(section, raw, ["aws_role_arn", "aws_region", "aws_sts_endpoint", "azure_managed_identity_client_id",
                    "azure_tenant_id", "azure_token_endpoint", "gcp_service_account", "gcp_token_endpoint", "token_ttl_sec"]);
        }
    }

    private static void AllowKeys(string section, Dictionary<string, string> raw, string[] keys, string[]? groups = null, bool allowUnknown = false)
    {
        foreach (var key in raw.Keys)
            if (!keys.Contains(key, StringComparer.Ordinal)
                && !(groups?.Any(group => key.StartsWith(group, StringComparison.Ordinal) && key.Length > group.Length) ?? false)
                && (!allowUnknown || keys.Any(known => IsLikelyTypo(key, known))))
                throw new OrgBindingsValidationException($"Unknown key '{key}' in [{section}]. Expected one of: {string.Join(", ", keys.Concat(groups?.Select(g => g + "<name>") ?? []))}.");
    }

    private static bool IsLikelyTypo(string key, string known)
    {
        if (Math.Abs(key.Length - known.Length) > 1) return false;
        if (key.Length == known.Length)
        {
            var different = Enumerable.Range(0, key.Length).Where(i => key[i] != known[i]).ToArray();
            return different.Length == 1 || different.Length == 2 && different[1] == different[0] + 1
                && key[different[0]] == known[different[1]] && key[different[1]] == known[different[0]];
        }
        var (shorter, longer) = key.Length < known.Length ? (key, known) : (known, key);
        var i = 0;
        while (i < shorter.Length && shorter[i] == longer[i]) i++;
        return shorter.AsSpan(i).SequenceEqual(longer.AsSpan(i + 1));
    }

    private static readonly string[] EventKeys =
        ["url", "command", "args", "tool", "resource", "event", "every", "items", "id", "message", "sender", "target", "max_per_hour", "backfill"];
    private static readonly string[] EventKeyGroups = ["header.", "env.", "with.", "map.", "ignore."];

    private static EventBindingEntry ParseEventSection(
        string name, Dictionary<string, string> raw, Dictionary<string, string> expanded, Func<string, string> expand)
    {
        var where = $"[events.{name}]";
        if (name.Length is 0 or > 40 || !char.IsAsciiLetter(name[0]) || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            throw new OrgBindingsValidationException($"{where}: give it a short name, as in [events.new_item]: 1 to 40 letters, digits, - or _, starting with a letter.");
        foreach (var key in raw.Keys)
            if (!EventKeys.Contains(key, StringComparer.Ordinal) && !EventKeyGroups.Any(g => key.StartsWith(g, StringComparison.Ordinal) && key.Length > g.Length))
                throw new OrgBindingsValidationException(
                    $"Unknown key '{key}' in {where}. Expected one of: {string.Join(", ", EventKeys.Concat(EventKeyGroups.Select(g => g + "<name>")))}.");

        // Other sections keep the backslashes of double-quoted text as they are, and changing that would change existing files.
        expanded = raw.ToDictionary(p => p.Key, p => p.Value.StartsWith('"') && !p.Value.StartsWith("\"\"\"", StringComparison.Ordinal)
            ? ParseStringArray(p.Value, expand)[0] : expanded[p.Key], StringComparer.Ordinal);

        Exception No(string what) => new OrgBindingsValidationException($"{where}: {what}");
        string? Text(string key) => expanded.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
        string Required(string key) => Text(key) ?? throw No($"'{key}' is required.");
        Dictionary<string, string> Group(string prefix) => expanded.Where(p => p.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(p => p.Key[prefix.Length..], p => p.Value, StringComparer.Ordinal);

        var (url, command) = (Text("url"), Text("command"));
        if (url is null == command is null) throw No("give either 'url' or 'command'.");
        var (tool, resource, told) = (Text("tool"), Text("resource"), Text("event"));
        if (new[] { tool, resource, told }.Count(s => s is not null) != 1) throw No("give either 'tool', 'resource' or 'event'.");
        if (told is not null && new[] { "every", "items", "id", "backfill" }.FirstOrDefault(raw.ContainsKey) is { } timed)
            throw No($"'{timed}' is for a 'tool' or 'resource' that is read on a timer. The service tells about an 'event' by itself.");
        var (headers, env) = (Group("header."), Group("env."));
        if (url is null && headers.Count > 0) throw No("'header.' belongs to a 'url'.");
        if (command is null && (env.Count > 0 || raw.ContainsKey("args")))
            throw No("'env.' and 'args' belong to a 'command'. Arguments of the tool are 'with.<name>'.");
        var arguments = raw.Where(p => p.Key.StartsWith("with.", StringComparison.Ordinal))
            .ToDictionary(p => p.Key["with.".Length..],
                p => TomlValue(p.Value, expand) ?? throw No($"'{p.Key}' must be text in quotes, a number, true, false, a list, or an object such as {{ key = \"value\" }}, on one line."), StringComparer.Ordinal);
        if (resource is not null && arguments.Count > 0) throw No("a resource takes no 'with.' arguments.");

        var maxPerHour = 120;
        if (raw.TryGetValue("max_per_hour", out var rawMax)
            && (!int.TryParse(rawMax, NumberStyles.None, CultureInfo.InvariantCulture, out maxPerHour) || maxPerHour is < 1 or > EventBindingEntry.MostPerHour))
            throw No("'max_per_hour' must be a whole number from 1 to 1000.");
        if (Interval(Text("every") ?? "5m") is not { } every || every < TimeSpan.FromMinutes(1) || every > TimeSpan.FromDays(7))
            throw No("'every' must be a time from 1m to 7d, such as \"5m\", \"2h\" or \"1d\".");
        var map = Group("map.");
        if (map.Values.Any(string.IsNullOrWhiteSpace)) throw No("every 'map.' needs a value.");

        var source = url is not null
            ? new ToolBindingEntry("mcp", "http", Url: url, TimeoutSeconds: 60, Headers: headers.Count > 0 ? headers : null)
            : new ToolBindingEntry("mcp", "stdio", command, raw.TryGetValue("args", out var rawArgs) ? ParseStringArray(rawArgs, expand) : null,
                TimeoutSeconds: 60, Env: env.Count > 0 ? env : null);
        var entry = new EventBindingEntry(source, tool, resource, arguments, every, Text("items"), Text("id"),
            Required("message"), Required("sender"), Text("target"), map, Group("ignore."), maxPerHour,
            ParseBool(raw, "backfill", $"events.{name}", fallback: false)) { Event = told };
        if (told is not null && entry.ComparesWholeResult)
            throw No($"'{EventBindingEntry.WholeResult}' and '{EventBindingEntry.PreviousResult}' are for a 'tool' or 'resource'. Use a path such as \"data.title\", or '{EventBindingEntry.WholeItem}' for the whole event.");
        if (entry.ComparesWholeResult && (entry.Items is not null || entry.Id is not null || entry.Ignore.Count > 0 || map.ContainsValue(EventBindingEntry.WholeItem)))
            throw No($"'{EventBindingEntry.WholeResult}' sends the whole result when it changes, so it can't be used with 'items', 'id', 'ignore.' or '{EventBindingEntry.WholeItem}'.");
        return entry;
    }

    private static TimeSpan? Interval(string text)
        => text.Length > 1 && int.TryParse(text[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= 10_080
            ? text[^1] switch
            {
                'm' => TimeSpan.FromMinutes(n),
                'h' => TimeSpan.FromHours(n),
                'd' => TimeSpan.FromDays(n),
                _ => null
            }
            : null;

    /// <summary>A TOML value on one line as JSON, with inline tables as objects. Null when it is none of the kinds a tool's argument can have.</summary>
    private static JsonElement? TomlValue(string raw, Func<string, string> expand)
    {
        var at = 0;
        void Skip() { while (at < raw.Length && char.IsWhiteSpace(raw[at])) at++; }
        bool Take(char c)
        {
            Skip();
            if (at >= raw.Length || raw[at] != c) return false;
            at++;
            return true;
        }
        string Text()
        {
            var (quote, start) = (raw[at], at++);
            while (at < raw.Length && raw[at] != quote) at += quote == '"' && raw[at] == '\\' ? 2 : 1;
            if (at >= raw.Length) throw new FormatException();
            at++;
            return quote == '\'' ? raw[(start + 1)..(at - 1)] : JsonSerializer.Deserialize<string>(raw[start..at])!;
        }
        string Bare(string stop)
        {
            var start = at;
            while (at < raw.Length && !char.IsWhiteSpace(raw[at]) && !stop.Contains(raw[at])) at++;
            return raw[start..at];
        }
        JsonNode Value(int depth)
        {
            Skip();
            if (at >= raw.Length || depth > 20) throw new FormatException();
            if (raw[at] is '"' or '\'') return JsonValue.Create(expand(Text()));
            if (Take('['))
            {
                var list = new JsonArray();
                while (!Take(']'))
                {
                    list.Add(Value(depth + 1));
                    if (!Take(',') && !(at < raw.Length && raw[at] == ']')) throw new FormatException();
                }
                return list;
            }
            if (Take('{'))
            {
                var table = new JsonObject();
                while (!Take('}'))
                {
                    Skip();
                    var key = at < raw.Length && raw[at] is '"' or '\'' ? Text() : Bare("=,{}[]:.");
                    if (key.Length == 0 || !Take('=') || !table.TryAdd(key, Value(depth + 1)) || !Take(',') && !(at < raw.Length && raw[at] == '}')) throw new FormatException();
                }
                return table;
            }
            var token = Bare(",]}");
            if (token is "true" or "false") return JsonValue.Create(token == "true");
            if (Regex.IsMatch(token, @"\A0(?:x[0-9a-fA-F](?:_?[0-9a-fA-F])*|o[0-7](?:_?[0-7])*|b[01](?:_?[01])*)\z"))
            {
                var radix = token[1] switch { 'x' => 16, 'o' => 8, _ => 2 };
                var number = Convert.ToUInt64(token[2..].Replace("_", ""), radix);
                return JsonValue.Create(checked((long)number));
            }
            if (!Regex.IsMatch(token, @"\A[+-]?(?:0|[1-9](?:_?[0-9])*)(?:\.[0-9](?:_?[0-9])*)?(?:[eE][+-]?[0-9](?:_?[0-9])*)?\z"))
                throw new FormatException();
            var normalized = token.Replace("_", "").TrimStart('+');
            if (normalized.IndexOfAny(['.', 'e', 'E']) < 0)
                return JsonValue.Create(long.Parse(normalized, CultureInfo.InvariantCulture));
            return JsonNode.Parse(normalized)!;
        }
        try
        {
            var value = Value(0);
            Skip();
            return at == raw.Length ? JsonSerializer.SerializeToElement(value) : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or OverflowException) { return null; }
    }

    private static readonly string[] McpServerKeys = ["enabled", "token", "jwt_role", "allowed_origins", "wait_sec", "instructions"];
    private static readonly string[] McpServerToolKeys = ["target", "message", "sender", "description", "title", "destructive"];

    private static McpServerBindingEntry ParseMcpServerSection(
        Dictionary<string, string> raw, Dictionary<string, string> expanded, Func<string, string> expand)
    {
        foreach (var pk in raw.Keys)
            if (!McpServerKeys.Contains(pk, StringComparer.Ordinal))
                throw new OrgBindingsValidationException($"Unknown key '{pk}' in [mcp_server]. Expected one of: {string.Join(", ", McpServerKeys)}.");

        double wait = 20;
        if (raw.TryGetValue("wait_sec", out var rawWait)
            && (!double.TryParse(rawWait, NumberStyles.Float, CultureInfo.InvariantCulture, out wait) || !double.IsFinite(wait) || wait < 0 || wait > 300))
            throw new OrgBindingsValidationException($"[mcp_server].wait_sec must be a number in [0, 300] (got '{rawWait}').");

        string? Text(string key) => expanded.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
        foreach (var credential in new[] { "token", "jwt_role" })
            if (raw.ContainsKey(credential) && Text(credential) is null)
                throw new OrgBindingsValidationException($"[mcp_server].{credential} is empty. Is its environment variable set?");
        return new McpServerBindingEntry(
            Enabled: ParseBool(raw, "enabled", "mcp_server", fallback: true),
            Token: Text("token"),
            JwtRole: Text("jwt_role"),
            AllowedOrigins: raw.TryGetValue("allowed_origins", out var rawOrigins) ? ParseStringArray(rawOrigins, expand) : null,
            WaitSeconds: wait,
            Instructions: Text("instructions"));
    }

    private static McpServerToolEntry ParseMcpServerToolSection(
        string toolName, Dictionary<string, string> raw, Dictionary<string, string> expanded)
    {
        var where = $"[mcp_server.tools.{toolName}]";
        if (toolName.Length is 0 or > 64 || !toolName.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            throw new OrgBindingsValidationException($"{where}: MCP tool names must be 1-64 characters of A-Z, a-z, 0-9, '_' or '-'.");
        foreach (var pk in raw.Keys)
            if (!McpServerToolKeys.Contains(pk, StringComparer.Ordinal))
                throw new OrgBindingsValidationException($"Unknown key '{pk}' in {where}. Expected one of: {string.Join(", ", McpServerToolKeys)}.");
        string Required(string key) => expanded.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)
            ? v.Trim()
            : throw new OrgBindingsValidationException($"{where}.{key} is required.");
        string? Optional(string key) => expanded.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
        return new McpServerToolEntry(
            Target: Required("target"),
            Message: Required("message"),
            Sender: Required("sender"),
            Description: Optional("description"),
            Title: Optional("title"),
            Destructive: ParseBool(raw, "destructive", where.Trim('[', ']'), fallback: true));
    }

    private static bool ParseBool(Dictionary<string, string> raw, string key, string section, bool fallback)
        => !raw.TryGetValue(key, out var v) ? fallback : v.Trim() switch
        {
            "true" => true,
            "false" => false,
            _ => throw new OrgBindingsValidationException($"[{section}].{key} must be true or false (got '{v}').")
        };

    private static readonly string[] IngressKeys =
    [
        "max_inflight", "max_waiters_per_key", "inbox", "mode", "sync_wait_sec", "max_prefer_wait_sec", "lane_release",
        "max_lane_depth", "max_depth", "dispatch_concurrency", "cascade_concurrency", "lease_sec", "max_attempts",
        "retry_backoff_sec", "on_poison", "dedup_retention_hours", "dead_retention_hours", "require_idempotency_key",
        "accept_while_paused", "exact_depth"
    ];

    private static IngressBindingEntry ParseIngressSection(Dictionary<string, string> raw, Dictionary<string, string> expanded)
    {
        foreach (var pk in raw.Keys)
            if (!IngressKeys.Contains(pk, StringComparer.Ordinal))
                throw new OrgBindingsValidationException($"Unknown key '{pk}' in [ingress]. Expected one of: {string.Join(", ", IngressKeys)}.");

        int Int(string key, int fallback, int min)
        {
            if (!raw.TryGetValue(key, out var v)) return fallback;
            if (!int.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) || n < min)
                throw new OrgBindingsValidationException($"[ingress].{key} must be an integer >= {min} (got '{v}').");
            return n;
        }
        double Seconds(string key, double fallback, bool positive)
        {
            if (!raw.TryGetValue(key, out var v)) return fallback;
            if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n) || n < 0 || (positive && n == 0))
                throw new OrgBindingsValidationException($"[ingress].{key} must be a finite number {(positive ? ">" : ">=")} 0 (got '{v}').");
            return n;
        }
        string Choice(string key, string fallback, params string[] allowed)
        {
            if (!raw.TryGetValue(key, out var v)) return fallback;
            var s = expanded[key].Trim();
            if (!(v.StartsWith('"') || v.StartsWith('\'')) || !allowed.Contains(s, StringComparer.Ordinal))
                throw new OrgBindingsValidationException($"[ingress].{key} must be one of {string.Join(", ", allowed.Select(a => $"\"{a}\""))} (got {v}).");
            return s;
        }
        bool Bool(string key)
        {
            if (!raw.TryGetValue(key, out var v)) return false;
            return v switch
            {
                "true" => true,
                "false" => false,
                _ => throw new OrgBindingsValidationException($"[ingress].{key} must be true or false (got '{v}').")
            };
        }

        double backoffMin = 1, backoffMax = 300;
        if (raw.TryGetValue("retry_backoff_sec", out var rawBackoff))
        {
            var parts = rawBackoff.Trim().TrimStart('[').TrimEnd(']').Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (!rawBackoff.TrimStart().StartsWith('[') || parts.Length != 2
                || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out backoffMin)
                || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out backoffMax)
                || !double.IsFinite(backoffMin) || !double.IsFinite(backoffMax) || backoffMin < 0 || backoffMax < backoffMin)
                throw new OrgBindingsValidationException($"[ingress].retry_backoff_sec must be [min, max] seconds with 0 <= min <= max (got '{rawBackoff}').");
        }

        return new IngressBindingEntry(
            MaxInflight: Int("max_inflight", 0, 0),
            MaxWaitersPerKey: Int("max_waiters_per_key", 0, 0),
            Inbox: Choice("inbox", "auto", "off", "on", "auto"),
            Mode: Choice("mode", "sync", "sync", "async"),
            SyncWaitSeconds: Seconds("sync_wait_sec", 0, positive: false),
            MaxPreferWaitSeconds: Seconds("max_prefer_wait_sec", 60, positive: false),
            LaneRelease: Choice("lane_release", "handoff", "handoff", "completed"),
            MaxLaneDepth: Int("max_lane_depth", 1000, 1),
            MaxDepth: Int("max_depth", 100_000, 1),
            DispatchConcurrency: Int("dispatch_concurrency", 16, 1),
            CascadeConcurrency: Int("cascade_concurrency", 64, 1),
            LeaseSeconds: Seconds("lease_sec", 30, positive: true),
            MaxAttempts: Int("max_attempts", 8, 1),
            RetryBackoffMinSeconds: backoffMin,
            RetryBackoffMaxSeconds: backoffMax,
            OnPoison: Choice("on_poison", "skip", "skip", "block_lane"),
            DedupRetentionHours: Seconds("dedup_retention_hours", 24, positive: true),
            DeadRetentionHours: Seconds("dead_retention_hours", 168, positive: true),
            RequireIdempotencyKey: Bool("require_idempotency_key"),
            AcceptWhilePaused: Bool("accept_while_paused"),
            ExactDepth: Bool("exact_depth"));
    }

    private static IngressTargetEntry ParseIngressTargetSection(string target, Dictionary<string, string> raw)
    {
        foreach (var pk in raw.Keys)
            if (pk is not ("max_concurrency" or "lane_concurrency"))
                throw new OrgBindingsValidationException($"Unknown key '{pk}' in [ingress.targets.{target}]. Expected 'max_concurrency' or 'lane_concurrency'.");
        int Int(string key, int fallback, int min)
        {
            if (!raw.TryGetValue(key, out var v)) return fallback;
            if (!int.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) || n < min)
                throw new OrgBindingsValidationException($"[ingress.targets.{target}].{key} must be an integer >= {min} (got '{v}').");
            return n;
        }
        var laneConcurrency = Int("lane_concurrency", 1, 1);
        return new IngressTargetEntry(MaxConcurrency: Int("max_concurrency", 0, 0), LaneConcurrency: laneConcurrency);
    }

    private static readonly string[] DeliveryKeys =
    [
        "receiver_wait_ms", "max_waiters_per_key", "max_hops",
        "internal_concurrency", "retry_concurrency", "retry_backoff_ms",
        "failure_backoff_sec", "failure_window_hours", "failure_max_attempts"
    ];

    private static DeliveryBindingEntry ParseDeliverySection(Dictionary<string, string> raw)
    {
        foreach (var pk in raw.Keys)
            if (!DeliveryKeys.Contains(pk, StringComparer.Ordinal))
                throw new OrgBindingsValidationException($"Unknown key '{pk}' in [delivery]. Expected one of: {string.Join(", ", DeliveryKeys)}.");

        int Int(string key, int fallback, int min)
        {
            if (!raw.TryGetValue(key, out var v)) return fallback;
            if (!int.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) || n < min)
                throw new OrgBindingsValidationException($"[delivery].{key} must be an integer >= {min} (got '{v}').");
            return n;
        }
        int? OptionalInt(string key, int min)
        {
            if (!raw.TryGetValue(key, out var v)) return null;
            if (!int.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) || n < min)
                throw new OrgBindingsValidationException($"[delivery].{key} must be an integer >= {min} (got '{v}').");
            return n;
        }

        (double Min, double Max)? Range(string key, string unit, double limit)
        {
            if (!raw.TryGetValue(key, out var v)) return null;
            var parts = v.Trim().TrimStart('[').TrimEnd(']').Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (!v.TrimStart().StartsWith('[') || parts.Length != 2
                || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var min)
                || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var max)
                || !double.IsFinite(min) || !double.IsFinite(max) || min < 0 || max < min || max > limit)
                throw new OrgBindingsValidationException(limit < double.MaxValue
                    ? $"[delivery].{key} must be [min, max] {unit} with 0 <= min <= max <= {limit} (got '{v}')."
                    : $"[delivery].{key} must be [min, max] {unit} with 0 <= min <= max (got '{v}').");
            return (min, max);
        }

        var busyBackoff = Range("retry_backoff_ms", "milliseconds", double.MaxValue);
        var failureBackoff = Range("failure_backoff_sec", "seconds", 86_400) ?? (1, 300);
        double window = 23;
        if (raw.TryGetValue("failure_window_hours", out var rawWindow)
            && (!double.TryParse(rawWindow, NumberStyles.Float, CultureInfo.InvariantCulture, out window) || !(window is >= 0 and <= 8760)))
            throw new OrgBindingsValidationException($"[delivery].failure_window_hours must be a number from 0 to 8760 (got '{rawWindow}').");

        return new DeliveryBindingEntry(
            ReceiverWaitMs: OptionalInt("receiver_wait_ms", 0),
            MaxWaitersPerKey: Int("max_waiters_per_key", 0, 0),
            MaxHops: Int("max_hops", 0, 0),
            InternalConcurrency: Int("internal_concurrency", 64, 1),
            RetryConcurrency: Int("retry_concurrency", 32, 1),
            RetryBackoffMinMs: busyBackoff?.Min,
            RetryBackoffMaxMs: busyBackoff?.Max,
            FailureBackoffMinSeconds: failureBackoff.Min,
            FailureBackoffMaxSeconds: failureBackoff.Max,
            FailureWindowHours: window,
            FailureMaxAttempts: Int("failure_max_attempts", 8, 1));
    }

    private static DeliveryTargetEntry ParseDeliveryTargetSection(string target, Dictionary<string, string> raw)
    {
        foreach (var pk in raw.Keys)
            if (pk != "max_concurrency")
                throw new OrgBindingsValidationException($"Unknown key '{pk}' in [delivery.targets.{target}]. Expected 'max_concurrency'.");
        int maxConcurrency = 0;
        if (raw.TryGetValue("max_concurrency", out var v))
        {
            if (!int.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out maxConcurrency) || maxConcurrency < 0)
                throw new OrgBindingsValidationException($"[delivery.targets.{target}].max_concurrency must be an integer >= 0 (got '{v}').");
        }
        return new DeliveryTargetEntry(MaxConcurrency: maxConcurrency);
    }

    private static FileStoreBindingEntry ParseFilesSection(
        Dictionary<string, string> raw,
        Dictionary<string, string> expanded,
        Func<string, string> expand)
    {
        var backend = expanded.GetValueOrDefault("backend", "in_memory").Trim();
        if (string.IsNullOrWhiteSpace(backend))
            throw new OrgBindingsValidationException("[files].backend cannot be empty.");

        long maxBytes = 25 * 1024 * 1024;
        if (raw.TryGetValue("max_bytes", out var rawMax))
        {
            if (!long.TryParse(rawMax, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out maxBytes) || maxBytes <= 0)
                throw new OrgBindingsValidationException($"[files].max_bytes must be an integer > 0 (got '{rawMax}').");
        }

        long maxModelBytes = 10 * 1024 * 1024;
        if (raw.TryGetValue("max_model_bytes", out var rawModelMax))
        {
            if (!long.TryParse(rawModelMax, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out maxModelBytes) || maxModelBytes <= 0)
                throw new OrgBindingsValidationException($"[files].max_model_bytes must be an integer > 0 (got '{rawModelMax}').");
        }

        double? ttlHours = null;
        if (expanded.TryGetValue("ttl_hours", out var ttlStr))
        {
            if (!double.TryParse(ttlStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) || !double.IsFinite(parsed) || parsed <= 0)
                throw new OrgBindingsValidationException($"[files].ttl_hours must be > 0 (got '{ttlStr}').");
            ttlHours = parsed;
        }

        IReadOnlyList<string>? allowedMediaTypes = raw.TryGetValue("allowed_media_types", out var rawAllowed)
            ? ParseStringArray(rawAllowed, expand)
            : null;

        return new FileStoreBindingEntry(
            Backend: backend,
            Path: expanded.GetValueOrDefault("path"),
            MaxBytes: maxBytes,
            MaxModelBytes: maxModelBytes,
            TtlHours: ttlHours,
            AllowedMediaTypes: allowedMediaTypes,
            Options: new Dictionary<string, string>(expanded, StringComparer.Ordinal));
    }

    /// <summary>
    /// A single-segment section that is not a structural binding (`threads`, `server`, …) is a model-provider bag.
    /// The loader stores its keys and does not interpret them.
    /// </summary>
    private static bool IsProviderSection(string section) =>
        section.Length > 0
        && !section.Contains('.', StringComparison.Ordinal)
        && !StructuralSections.Contains(section, StringComparer.Ordinal);

    private static SandboxBindingEntry ParseSandboxesSection(
        Dictionary<string, string> raw,
        Dictionary<string, string> expanded)
    {
        var backend = expanded.GetValueOrDefault("backend", "local_dir").Trim();
        if (string.IsNullOrWhiteSpace(backend))
            throw new OrgBindingsValidationException("[sandboxes].backend cannot be empty.");

        double idleTtl = 30.0;
        if (raw.TryGetValue("idle_ttl_minutes", out var rawIdle))
        {
            var trimmedIdle = rawIdle.Trim();
            if (trimmedIdle.StartsWith('"') || trimmedIdle.StartsWith('\'')
                || !double.TryParse(trimmedIdle, NumberStyles.Float, CultureInfo.InvariantCulture, out idleTtl)
                || !double.IsFinite(idleTtl) || idleTtl <= 0)
                throw new OrgBindingsValidationException($"[sandboxes].idle_ttl_minutes must be a finite number > 0 (got '{rawIdle}').");
        }

        bool snapshotOnIdle = true;
        if (raw.TryGetValue("snapshot_on_idle", out var rawSnap))
        {
            snapshotOnIdle = rawSnap.Trim() switch
            {
                "true" => true,
                "false" => false,
                _ => throw new OrgBindingsValidationException($"[sandboxes].snapshot_on_idle must be true or false (got '{rawSnap}').")
            };
        }

        var archive = expanded.GetValueOrDefault("workspace_archive", "none").Trim().ToLowerInvariant();
        if (archive is not ("none" or "filestore"))
            throw new OrgBindingsValidationException($"[sandboxes].workspace_archive must be \"none\" or \"filestore\" (got '{archive}').");

        return new SandboxBindingEntry(
            Backend: backend,
            RootDir: expanded.GetValueOrDefault("root_dir") ?? expanded.GetValueOrDefault("path"),
            IdleTtlMinutes: idleTtl,
            SnapshotOnIdle: snapshotOnIdle,
            WorkspaceArchive: archive,
            ContainerCli: expanded.GetValueOrDefault("container_cli"),
            Options: new Dictionary<string, string>(expanded, StringComparer.Ordinal));
    }

    private static SandboxProfileEntry ParseSandboxProfileSection(
        string profileName,
        Dictionary<string, string> raw,
        Dictionary<string, string> expanded,
        Func<string, string> expand)
    {
        double cpu = 2.0;
        if (raw.TryGetValue("cpu", out var rawCpu))
        {
            var trimmedCpu = rawCpu.Trim();
            if (trimmedCpu.StartsWith('"') || trimmedCpu.StartsWith('\'')
                || !double.TryParse(trimmedCpu, NumberStyles.Float, CultureInfo.InvariantCulture, out cpu)
                || !double.IsFinite(cpu) || cpu <= 0)
                throw new OrgBindingsValidationException($"[sandboxes.profiles.{profileName}].cpu must be a finite number > 0 (got '{rawCpu}').");
        }

        int memMb = 2048;
        if (raw.TryGetValue("memory_mb", out var rawMem))
        {
            if (!int.TryParse(rawMem, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out memMb) || memMb <= 0)
                throw new OrgBindingsValidationException($"[sandboxes.profiles.{profileName}].memory_mb must be an integer > 0 (got '{rawMem}').");
        }

        int diskMb = 10240;
        if (raw.TryGetValue("disk_mb", out var rawDisk))
        {
            if (!int.TryParse(rawDisk, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out diskMb) || diskMb <= 0)
                throw new OrgBindingsValidationException($"[sandboxes.profiles.{profileName}].disk_mb must be an integer > 0 (got '{rawDisk}').");
        }

        bool persistToolchains = true;
        if (raw.TryGetValue("persist_user_toolchains", out var rawToolchains))
        {
            persistToolchains = rawToolchains.Trim() switch
            {
                "true" => true,
                "false" => false,
                _ => throw new OrgBindingsValidationException($"[sandboxes.profiles.{profileName}].persist_user_toolchains must be true or false (got '{rawToolchains}').")
            };
        }

        var egress = expanded.GetValueOrDefault("egress", "deny_all").Trim().ToLowerInvariant();
        if (egress is not ("deny_all" or "proxy_only" or "allow_all"))
            throw new OrgBindingsValidationException(
                $"[sandboxes.profiles.{profileName}].egress must be \"deny_all\", \"proxy_only\", or \"allow_all\" (got '{egress}').");

        IReadOnlyList<string>? allowedHosts = null;
        if (raw.TryGetValue("allowed_hosts", out var rawHosts))
        {
            var trimmedHosts = rawHosts.Trim();
            if (!trimmedHosts.StartsWith('[') || !trimmedHosts.EndsWith(']'))
                throw new OrgBindingsValidationException($"[sandboxes.profiles.{profileName}].allowed_hosts must be an array of host strings.");
            var parsedHosts = ParseStringArray(trimmedHosts, expand);
            if (parsedHosts.Any(string.IsNullOrWhiteSpace))
                throw new OrgBindingsValidationException($"[sandboxes.profiles.{profileName}].allowed_hosts cannot contain blank host entries.");
            allowedHosts = parsedHosts;
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (raw.TryGetValue("env", out var rawEnvInline) && rawEnvInline.TrimStart().StartsWith('{'))
        {
            foreach (var (ek, ev) in ParseInlineStringTable(rawEnvInline, expand))
                env[ek] = ev;
        }
        foreach (var (pk, pv) in expanded)
        {
            if (pk.StartsWith("env.", StringComparison.Ordinal))
                env[pk["env.".Length..]] = pv;
        }

        var workdir = expanded.GetValueOrDefault("workdir", "/workspace").Trim();
        if (string.IsNullOrWhiteSpace(workdir))
            workdir = "/workspace";

        return new SandboxProfileEntry(
            Name: profileName,
            Image: expanded.GetValueOrDefault("image"),
            DevcontainerPath: expanded.GetValueOrDefault("devcontainer"),
            SetupScript: expanded.GetValueOrDefault("setup_script"),
            Workdir: workdir,
            PersistUserToolchains: persistToolchains,
            Cpu: cpu,
            MemoryMb: memMb,
            DiskMb: diskMb,
            Egress: egress,
            AllowedHosts: allowedHosts,
            Env: env.Count > 0 ? env : null,
            Options: new Dictionary<string, string>(expanded, StringComparer.Ordinal));
    }

    private static SandboxSeedFileEntry ParseSandboxSeedFile(
        string profileName,
        Dictionary<string, string> raw,
        Dictionary<string, string> expanded)
    {
        var src = expanded.GetValueOrDefault("src");
        var scope = expanded.GetValueOrDefault("file_store_scope");
        var fileId = expanded.GetValueOrDefault("file_id");
        if (string.IsNullOrWhiteSpace(src) && string.IsNullOrWhiteSpace(scope))
            throw new OrgBindingsValidationException(
                $"[[sandboxes.profiles.{profileName}.seed_files]] requires either 'src' or 'file_store_scope'.");

        var dest = expanded.GetValueOrDefault("dest", "/workspace").Trim();
        if (string.IsNullOrWhiteSpace(dest))
            throw new OrgBindingsValidationException(
                $"[[sandboxes.profiles.{profileName}.seed_files]].dest cannot be empty.");

        bool readOnly = false;
        if (raw.TryGetValue("readonly", out var rawRo))
        {
            readOnly = rawRo.Trim() switch
            {
                "true" => true,
                "false" => false,
                _ => throw new OrgBindingsValidationException(
                    $"[[sandboxes.profiles.{profileName}.seed_files]].readonly must be true or false (got '{rawRo}').")
            };
        }

        return new SandboxSeedFileEntry(src, scope, fileId, dest, readOnly);
    }

    private static SandboxCredentialRuleEntry ParseSandboxCredentialRule(
        string profileName,
        Dictionary<string, string> raw,
        Dictionary<string, string> expanded,
        Func<string, string> expand)
    {
        var name = expanded.GetValueOrDefault("name", "").Trim();
        if (string.IsNullOrWhiteSpace(name))
            throw new OrgBindingsValidationException(
                $"[[sandboxes.profiles.{profileName}.credentials]].name is required.");

        var hosts = raw.TryGetValue("hosts", out var rawHosts)
            ? ParseStringArray(rawHosts, expand).Where(h => !string.IsNullOrWhiteSpace(h)).ToList()
            : new List<string>();
        if (hosts.Count == 0)
            throw new OrgBindingsValidationException(
                $"[[sandboxes.profiles.{profileName}.credentials]] '{name}' requires at least one entry in 'hosts'.");

        var header = expanded.GetValueOrDefault("header", "Authorization").Trim();
        if (string.IsNullOrWhiteSpace(header))
            throw new OrgBindingsValidationException(
                $"[[sandboxes.profiles.{profileName}.credentials]] '{name}'.header cannot be empty.");

        var scheme = expanded.GetValueOrDefault("scheme", "Bearer").Trim();
        var secretEnv = expanded.GetValueOrDefault("secret_env")?.Trim();
        var secretValue = expanded.GetValueOrDefault("secret_value");
        if (string.IsNullOrWhiteSpace(secretEnv) && string.IsNullOrEmpty(secretValue))
            throw new OrgBindingsValidationException(
                $"[[sandboxes.profiles.{profileName}.credentials]] '{name}' requires 'secret_env' (or 'secret_value').");

        return new SandboxCredentialRuleEntry(name, hosts, header, scheme, secretEnv, secretValue);
    }

    private static SandboxCloudIdentityEntry ParseSandboxCloudIdentity(
        string profileName,
        Dictionary<string, string> raw,
        Dictionary<string, string> expanded)
    {
        int ttl = 600;
        if (raw.TryGetValue("token_ttl_sec", out var rawTtl))
        {
            if (!int.TryParse(rawTtl, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ttl) || ttl < 60 || ttl > 43200)
                throw new OrgBindingsValidationException(
                    $"[sandboxes.profiles.{profileName}.cloud_identity].token_ttl_sec must be in [60, 43200] (got '{rawTtl}').");
        }
        return new SandboxCloudIdentityEntry(
            AwsRoleArn: expanded.GetValueOrDefault("aws_role_arn"),
            AwsRegion: expanded.GetValueOrDefault("aws_region"),
            AwsStsEndpoint: expanded.GetValueOrDefault("aws_sts_endpoint"),
            AzureManagedIdentityClientId: expanded.GetValueOrDefault("azure_managed_identity_client_id"),
            AzureTenantId: expanded.GetValueOrDefault("azure_tenant_id"),
            AzureTokenEndpoint: expanded.GetValueOrDefault("azure_token_endpoint"),
            GcpServiceAccount: expanded.GetValueOrDefault("gcp_service_account"),
            GcpTokenEndpoint: expanded.GetValueOrDefault("gcp_token_endpoint"),
            TokenTtlSeconds: ttl);
    }

    public static string? ResolveEffectiveToolSandboxProfileName(
        ToolBindingEntry tool,
        IReadOnlyDictionary<string, AgentSandboxBindingEntry>? agentSandboxes)
    {
        if (!string.IsNullOrWhiteSpace(tool.SandboxProfile))
            return tool.SandboxProfile.Trim();
        if (string.IsNullOrWhiteSpace(tool.SandboxWorkspace) || agentSandboxes is null)
            return null;
        var ws = tool.SandboxWorkspace.Trim();
        if (agentSandboxes.TryGetValue(ws, out var directAgent)
            && !string.IsNullOrWhiteSpace(directAgent.SandboxProfile)
            && (string.IsNullOrWhiteSpace(directAgent.SandboxWorkspace) || string.Equals(directAgent.SandboxWorkspace, ws, StringComparison.Ordinal)))
        {
            return directAgent.SandboxProfile;
        }
        foreach (var (_, ab) in agentSandboxes)
        {
            if (string.Equals(ab.SandboxWorkspace, ws, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(ab.SandboxProfile))
                return ab.SandboxProfile;
        }
        return null;
    }

    private static void ValidateSandboxBindings(
        SandboxBindingEntry? sandboxes,
        Dictionary<string, AgentSandboxBindingEntry> agentSandboxes,
        Dictionary<string, ToolBindingEntry> toolBindings)
    {
        var profiles = sandboxes?.ProfileMap;
        var workspaceProfiles = new Dictionary<string, (string Profile, string Source)>(StringComparer.Ordinal);

        void RegisterWorkspace(string workspace, string profile, string source)
        {
            if (workspaceProfiles.TryGetValue(workspace, out var existing)
                && !string.Equals(existing.Profile, profile, StringComparison.Ordinal))
            {
                throw new OrgBindingsValidationException(
                    $"Shared sandbox_workspace '{workspace}' has conflicting sandbox_profile bindings: " +
                    $"'{existing.Profile}' ({existing.Source}) vs '{profile}' ({source}).");
            }
            workspaceProfiles[workspace] = (profile, source);
        }

        foreach (var (agentName, binding) in agentSandboxes)
        {
            if (string.IsNullOrWhiteSpace(binding.SandboxProfile)) continue;
            if (profiles is null || !profiles.ContainsKey(binding.SandboxProfile))
                throw new OrgBindingsValidationException(
                    $"[agents.{agentName}].sandbox_profile '{binding.SandboxProfile}' is not defined under [sandboxes.profiles.*].");
            var ws = string.IsNullOrWhiteSpace(binding.SandboxWorkspace) ? agentName : binding.SandboxWorkspace;
            RegisterWorkspace(ws, binding.SandboxProfile, $"[agents.{agentName}]");
        }

        foreach (var (toolName, tool) in toolBindings)
        {
            if (!tool.UsesSandbox) continue;

            var backend = (tool.Backend ?? "native").Trim().ToLowerInvariant();
            var transport = (tool.Transport ?? (string.IsNullOrWhiteSpace(tool.Url) ? "stdio" : "http")).Trim().ToLowerInvariant();
            bool supportsSandbox = backend == "cli" || (backend == "mcp" && transport == "stdio");
            if (!supportsSandbox)
                throw new OrgBindingsValidationException(
                    $"[tools.{toolName}] sandbox options are only supported for backend='cli' or backend='mcp' with transport='stdio' (got backend='{backend}', transport='{transport}').");

            if (sandboxes is null)
                throw new OrgBindingsValidationException(
                    $"[tools.{toolName}] specifies sandbox execution, but no [sandboxes] section is configured.");

            var scope = tool.EffectiveSandboxScope;
            if (scope is not ("shared" or "correlation" or "entity" or "caller"))
                throw new OrgBindingsValidationException(
                    $"[tools.{toolName}].sandbox_scope must be \"shared\", \"correlation\", \"entity\", or \"caller\" (got '{tool.SandboxScope}').");

            if (scope == "caller")
            {
                if (!string.IsNullOrWhiteSpace(tool.SandboxWorkspace))
                    throw new OrgBindingsValidationException(
                        $"[tools.{toolName}] cannot combine sandbox_scope = \"caller\" with sandbox_workspace.");
                if (!string.IsNullOrWhiteSpace(tool.SandboxProfile))
                    throw new OrgBindingsValidationException(
                        $"[tools.{toolName}] cannot combine sandbox_scope = \"caller\" with sandbox_profile (the calling agent's own sandbox profile is always used).");
                continue;
            }

            var resolvedProfile = ResolveEffectiveToolSandboxProfileName(tool, agentSandboxes);
            if (string.IsNullOrWhiteSpace(resolvedProfile))
                throw new OrgBindingsValidationException(
                    $"[tools.{toolName}] requires sandbox_profile (or a sandbox_workspace referencing an agent with sandbox_profile).");
            if (profiles is null || !profiles.ContainsKey(resolvedProfile))
                throw new OrgBindingsValidationException(
                    $"[tools.{toolName}].sandbox_profile '{resolvedProfile}' is not defined under [sandboxes.profiles.*].");

            if (!string.IsNullOrWhiteSpace(tool.SandboxWorkspace))
                RegisterWorkspace(tool.SandboxWorkspace, resolvedProfile, $"[tools.{toolName}]");
        }
    }

    private static Dictionary<string, string> ParseInlineStringTable(string raw, Func<string, string> expand)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var s = raw.Trim();
        if (s.StartsWith('{') && s.EndsWith('}')) s = s[1..^1];
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == ',')) i++;
            if (i >= s.Length) break;
            int kStart = i;
            if (s[i] is '"' or '\'')
            {
                char q = s[i++];
                while (i < s.Length && s[i] != q) { if (q == '"' && s[i] == '\\') i++; i++; }
                if (i < s.Length) i++;
            }
            else
            {
                while (i < s.Length && s[i] != '=' && !char.IsWhiteSpace(s[i])) i++;
            }
            var k = Unquote(s[kStart..i].Trim());
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length || s[i] != '=') break;
            i++;
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            int vStart = i;
            if (i < s.Length && s[i] is '"' or '\'')
            {
                char q = s[i++];
                while (i < s.Length && s[i] != q) { if (q == '"' && s[i] == '\\') i++; i++; }
                if (i < s.Length) i++;
            }
            else
            {
                while (i < s.Length && s[i] != ',' && !char.IsWhiteSpace(s[i])) i++;
            }
            var v = expand(Unquote(s[vStart..i].Trim()));
            if (!string.IsNullOrEmpty(k)) result[k] = v;
        }
        return result;
    }

    private static string ExpandEnvVars(
        string value, IReadOnlyDictionary<string, string>? fallbackEnv, IReadOnlySet<string>? blockedEnvironmentVariables)
    {
        if (!value.Contains("${", StringComparison.Ordinal)) return value;
        return System.Text.RegularExpressions.Regex.Replace(
            value,
            @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}",
            m =>
            {
                var k = m.Groups[1].Value;
                if (blockedEnvironmentVariables?.Contains(k) == true)
                    throw new OrgBindingsValidationException($"Environment variable '{k}' cannot be referenced in these bindings.");
                var env = Environment.GetEnvironmentVariable(k);
                if (!string.IsNullOrEmpty(env)) return env;
                if (fallbackEnv is not null && fallbackEnv.TryGetValue(k, out var fv)) return fv;
                return m.Value;
            });
    }

    private static IReadOnlyDictionary<string, string>? LoadNearestDotEnv(string? startDir)
    {
        var dir = startDir;
        while (!string.IsNullOrEmpty(dir))
        {
            var candidate = Path.Combine(dir, ".env");
            if (File.Exists(candidate))
            {
                var dict = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var raw in File.ReadAllLines(candidate))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith('#')) continue;
                    if (line.StartsWith("export ", StringComparison.Ordinal)) line = line[7..].Trim();
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    var key = line[..eq].Trim();
                    var val = line[(eq + 1)..].Trim();
                    if (val.Length >= 2 && ((val[0] == '"' && val[^1] == '"') || (val[0] == '\'' && val[^1] == '\'')))
                        val = val[1..^1];
                    dict[key] = val;
                }
                return dict;
            }
            if (Directory.Exists(Path.Combine(dir, ".git"))) break;
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    private static CompactionBindingEntry ParseCompactionProps(Dictionary<string, string> props, string section)
    {
        var strategy = props.GetValueOrDefault("strategy", "none").Trim().ToLowerInvariant();
        if (strategy is not ("none" or "sliding_window" or "summarize" or "prune_tools"))
            throw new OrgBindingsValidationException(
                $"Invalid compaction strategy '{strategy}' in [{section}]. Expected 'none', 'sliding_window', 'summarize', or 'prune_tools'.");

        int triggerTokens = props.TryGetValue("trigger_tokens", out var tt)
            ? int.Parse(tt, NumberStyles.Integer, CultureInfo.InvariantCulture)
            : 60_000;
        if (triggerTokens <= 0)
            throw new OrgBindingsValidationException($"[{section}].trigger_tokens must be > 0 (got {triggerTokens}).");

        double triggerRatio = props.TryGetValue("trigger_ratio", out var tr)
            ? double.Parse(tr, CultureInfo.InvariantCulture)
            : 0.80;
        if (double.IsNaN(triggerRatio) || triggerRatio <= 0.0 || triggerRatio > 1.0)
            throw new OrgBindingsValidationException($"[{section}].trigger_ratio must be in (0.0, 1.0] (got {triggerRatio}).");

        int keepLastTurns = props.TryGetValue("keep_last_turns", out var kt)
            ? int.Parse(kt, NumberStyles.Integer, CultureInfo.InvariantCulture)
            : 6;
        if (keepLastTurns < 1)
            throw new OrgBindingsValidationException($"[{section}].keep_last_turns must be >= 1 (got {keepLastTurns}).");

        int? maxToolResultChars = null;
        if (props.TryGetValue("max_tool_result_chars", out var mtr))
        {
            int parsedMax = int.Parse(mtr, NumberStyles.Integer, CultureInfo.InvariantCulture);
            if (parsedMax <= 0)
                throw new OrgBindingsValidationException($"[{section}].max_tool_result_chars must be > 0 (got {parsedMax}).");
            maxToolResultChars = parsedMax;
        }

        return new CompactionBindingEntry(
            Strategy: strategy,
            TriggerTokens: triggerTokens,
            TriggerRatio: triggerRatio,
            KeepLastTurns: keepLastTurns,
            SummarizerTier: props.GetValueOrDefault("summarizer_tier"),
            MaxToolResultChars: maxToolResultChars);
    }

    /// <summary>
    /// Extracts every `tunable(default, min..max)` declared across the org's `decision` blocks,
    /// keyed by `"DecisionName#index"`.
    /// </summary>
    public static IReadOnlyDictionary<string, TunableExpr> ExtractTunableBounds(OrgSpec spec)
    {
        var map = new Dictionary<string, TunableExpr>(StringComparer.Ordinal);
        foreach (var dec in spec.Decisions)
        {
            int idx = 0;
            foreach (var tunable in AorgSyntax.DecisionExpressions(dec).SelectMany(ExprEvaluator.TunablesInEvaluationOrder))
                map[$"{dec.Name}#{idx++}"] = tunable;
        }
        return map;
    }

    public static void ValidateAgainstSpec(OrgBindingsConfig config, OrgSpec spec)
    {
        config.Messaging.Validate(spec);
        if (config.Events.Count > 0)
            throw new OrgBindingsValidationException(
                $"[events.{config.Events.Keys.First()}] works only in organizations created from an AI app (aorg-server --profile desktop or hosted). Nothing listens to it here.");
        ValidateTunables(config.Tunables, spec);
        ValidateIngressTargets(config.Ingress, spec);
        ValidateToolSandboxSpecCompatibility(config, spec);
        ValidateWorkspaceLocks(config.AgentSandboxBindings, config.ToolBindings, spec);
    }

    /// <summary>
    /// Refuses workspace names that could equal another lock, and bindings under which agents of these organization versions could
    /// wait for each other's locks forever. For an upgrade, pass the running version too: its turns can still be in progress, here
    /// or in another replica. The Python runtime has the same rules (<c>_validate_workspace_lock_order</c>).
    /// </summary>
    /// <remarks>
    /// A turn locks its conversation, then its workspace, then the workspace of each tool it calls. A workspace named after an
    /// agent shares the lock of that agent's conversation. Different turns can have equal keys of different kinds, such as one
    /// turn's thread key and another's correlation, so locks with one name count as the same lock here.
    /// </remarks>
    public static void ValidateWorkspaceLocks(
        IReadOnlyDictionary<string, AgentSandboxBindingEntry>? agentSandboxes,
        IReadOnlyDictionary<string, ToolBindingEntry>? toolBindings,
        params OrgSpec[] versions)
    {
        var sandboxes = agentSandboxes ?? new Dictionary<string, AgentSandboxBindingEntry>();
        var tools = toolBindings ?? new Dictionary<string, ToolBindingEntry>();
        foreach (var workspace in sandboxes.Values.Select(a => WorkspaceName(a.SandboxWorkspace))
                     .Concat(tools.Values.Select(t => WorkspaceName(t.SandboxWorkspace))).OfType<string>())
        {
            // The database lock is "<name>:<key>", so a colon in the name could make it equal to another name's lock.
            if (workspace.StartsWith("__", StringComparison.Ordinal) || workspace.Contains(':'))
                throw new OrgBindingsValidationException(
                    $"sandbox_workspace = \"{workspace}\" is not allowed: a name can't contain \":\", and names that start with \"__\" are reserved for the runtime's own locks.");
        }

        const string Thread = "thread", Correlation = "correlation", Envelope = "envelope";
        var takenWhileHeld = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var agent in versions.SelectMany(spec => spec.Agents))
        {
            var threaded = !string.IsNullOrWhiteSpace(agent.ThreadByField);
            var turnKey = threaded ? Thread : Correlation;
            var held = new List<(string Name, string KeyKind)> { (agent.Name, threaded ? Thread : Envelope) };
            if (sandboxes.TryGetValue(agent.Name, out var sandbox))
                held.Add(WorkspaceName(sandbox.SandboxWorkspace) is { } own ? (own, turnKey) : held[0]);

            var called = new List<(string Name, string KeyKind)>();
            foreach (var use in agent.Tools)
            {
                if (!tools.TryGetValue(use.ToolName, out var tool) || WorkspaceName(tool.SandboxWorkspace) is not { } workspace) continue;
                var kind = tool.EffectiveSandboxScope switch { "entity" => turnKey, "correlation" => Correlation, "shared" => "default", _ => null };
                // A turn never waits for a lock it holds.
                if (kind is not null && !held.Contains((workspace, kind))) called.Add((workspace, kind));
            }

            for (int i = 0; i < held.Count; i++)
            {
                var (name, kind) = held[i];
                if (!takenWhileHeld.TryGetValue(name, out var following))
                    takenWhileHeld[name] = following = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var (other, otherKind) in held.Skip(i + 1).Concat(called))
                {
                    // Two turns can hold each other's key of one name only if one of the keys is a correlation: it can equal
                    // another turn's thread key or envelope id. The single key "default" can't form a circle on its own.
                    if (other != name || (kind, otherKind) is (Correlation, Thread or Envelope) or (Thread or Envelope, Correlation))
                        following.Add(other);
                }
            }
        }

        var cleared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var start in takenWhileHeld.Keys)
            if (FindCycle([start]) is { } cycle)
                throw new OrgBindingsValidationException(
                    $"sandbox_workspace bindings can deadlock: agents lock {string.Join(" -> ", cycle)} in a circle. " +
                    "Give the agents and tools that work together the same sandbox_workspace, with a name that is not an agent's, and the tools sandbox_scope = \"entity\".");

        List<string>? FindCycle(List<string> path)
        {
            if (cleared.Contains(path[^1])) return null;
            foreach (var next in takenWhileHeld.GetValueOrDefault(path[^1]) ?? [])
            {
                var index = path.IndexOf(next);
                if (index >= 0) return [.. path.Skip(index), next];
                if (FindCycle([.. path, next]) is { } cycle) return cycle;
            }
            cleared.Add(path[^1]);
            return null;
        }

        static string? WorkspaceName(string? workspace) => string.IsNullOrWhiteSpace(workspace) ? null : workspace.Trim();
    }

    /// <summary>
    /// Requires <paramref name="spec"/> to declare every `[tunables]` override and its value to be in the range the spec was
    /// proven for. Check again when the spec changes: an upgrade can remove a tunable or narrow its range.
    /// </summary>
    public static void ValidateTunables(IReadOnlyDictionary<string, double>? overrides, OrgSpec spec)
    {
        if (overrides is not { Count: > 0 }) return;
        var declared = ExtractTunableBounds(spec);
        foreach (var (key, val) in overrides)
        {
            if (!declared.TryGetValue(key, out var bounds))
                throw new OrgBindingsValidationException(
                    $"Tunable override '{key}' is not declared in OrgSpec '{spec.Name}'. Declared keys: [{string.Join(", ", declared.Keys)}].");

            // Written so that NaN fails too.
            if (!(val >= bounds.MinVal && val <= bounds.MaxVal))
                throw new OrgBindingsValidationException(
                    $"Tunable override '{key}={val}' violates proven bounds [{bounds.MinVal}..{bounds.MaxVal}]! Refusing to violate formal proof envelope.");
        }
    }

    private static void ValidateToolSandboxSpecCompatibility(OrgBindingsConfig config, OrgSpec spec)
    {
        if (config.ToolBindings.Count == 0) return;

        var actorCallers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void ScanStmts(string actorName, IReadOnlyList<ActorStmt> stmts)
        {
            foreach (var stmt in stmts)
            {
                switch (stmt)
                {
                    case LetCallStmt call:
                        if (!actorCallers.TryGetValue(call.ToolName, out var set))
                            actorCallers[call.ToolName] = set = new HashSet<string>(StringComparer.Ordinal);
                        set.Add(actorName);
                        break;
                    case IfStmt ifs:
                        ScanStmts(actorName, ifs.ThenBranch);
                        ScanStmts(actorName, ifs.ElseBranch);
                        break;
                }
            }
        }
        foreach (var actor in spec.Actors)
            foreach (var h in actor.Handlers)
                ScanStmts(actor.Name, h.Body);

        var agentCallers = new Dictionary<string, List<AgentDecl>>(StringComparer.Ordinal);
        foreach (var agent in spec.Agents)
        {
            foreach (var tb in agent.Tools)
            {
                if (!agentCallers.TryGetValue(tb.ToolName, out var list))
                    agentCallers[tb.ToolName] = list = [];
                list.Add(agent);
            }
        }

        foreach (var (toolName, tool) in config.ToolBindings)
        {
            if (!tool.UsesSandbox) continue;
            var scope = tool.EffectiveSandboxScope;
            actorCallers.TryGetValue(toolName, out var callingActors);
            agentCallers.TryGetValue(toolName, out var callingAgents);

            if (scope == "caller")
            {
                if (callingActors is { Count: > 0 })
                    throw new OrgBindingsValidationException(
                        $"[tools.{toolName}] uses sandbox_scope = \"caller\" (agent-only), but actor(s) [{string.Join(", ", callingActors.OrderBy(x => x, StringComparer.Ordinal))}] call it. " +
                        "Use sandbox_workspace + sandbox_scope = \"correlation\" or \"entity\" so actors and agents share the workspace.");

                if (callingAgents is not null)
                {
                    foreach (var ag in callingAgents)
                    {
                        if (!config.AgentSandboxBindings.TryGetValue(ag.Name, out var ab) || string.IsNullOrWhiteSpace(ab.SandboxProfile))
                            throw new OrgBindingsValidationException(
                                $"[tools.{toolName}] uses sandbox_scope = \"caller\", but agent '{ag.Name}' has no [agents.{ag.Name}].sandbox_profile.");
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(tool.SandboxWorkspace))
            {
                var ws = tool.SandboxWorkspace.Trim();
                var targetAgent = spec.Agents.FirstOrDefault(a => string.Equals(a.Name, ws, StringComparison.Ordinal));
                if (targetAgent is not null
                    && config.AgentSandboxBindings.TryGetValue(targetAgent.Name, out var ab)
                    && string.IsNullOrWhiteSpace(ab.SandboxWorkspace)
                    && string.IsNullOrWhiteSpace(targetAgent.ThreadByField))
                {
                    throw new OrgBindingsValidationException(
                        $"[tools.{toolName}] targets agent '{targetAgent.Name}' via sandbox_workspace = \"{ws}\", " +
                        $"but agent '{targetAgent.Name}' has no thread key and no explicit [agents.{targetAgent.Name}].sandbox_workspace (stateless agents key their sandbox by inboundEnvelopeId, which cannot be addressed by workspace name). " +
                        $"Declare agent {targetAgent.Name}[field] or give the tool and [agents.{targetAgent.Name}] one sandbox_workspace that is not an agent's name.");
                }
            }
        }
    }

    public static void ValidateIngressTargets(IngressBindingEntry? ingress, OrgSpec spec)
    {
        if (ingress?.Targets is null) return;
        foreach (var (target, cfg) in ingress.Targets)
        {
            if (cfg.LaneConcurrency <= 1) continue;
            var actor = spec.Actors.FirstOrDefault(a => string.Equals(a.Name, target, StringComparison.Ordinal));
            var reentrant = actor is not null && (actor.IsReentrant || actor.Handlers.Any(h => h.IsReentrant));
            if (!reentrant)
                throw new OrgBindingsValidationException(
                    $"[ingress.targets.{target}].lane_concurrency > 1 is only supported for reentrant actors.");
        }
    }

    private static string StripValueComments(string value)
    {
        var quote = '\0';
        var multiline = false;
        var result = new System.Text.StringBuilder();
        for (int i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (quote == '\0')
            {
                if (c == '#')
                {
                    while (i < value.Length && value[i] != '\n') i++;
                    if (i < value.Length) result.Append('\n');
                    continue;
                }
                if (c is '"' or '\'')
                {
                    quote = c;
                    multiline = i + 2 < value.Length && value[i + 1] == c && value[i + 2] == c;
                    if (multiline) { result.Append(c).Append(c).Append(c); i += 2; continue; }
                }
            }
            else if (quote == '"' && c == '\\' && i + 1 < value.Length)
            {
                result.Append(c).Append(value[++i]);
                continue;
            }
            else if (c == quote)
            {
                if (!multiline) quote = '\0';
                else
                {
                    var end = i;
                    while (end < value.Length && value[end] == quote) end++;
                    if (end - i >= 3)
                    {
                        result.Append(value.AsSpan(i, end - i));
                        i = end - 1; quote = '\0'; multiline = false; continue;
                    }
                }
            }
            result.Append(c);
        }
        return result.ToString();
    }

    private static string Unquote(string s)
        => s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\''))
            ? s[1..^1]
            : s;

    private static List<string> ParseStringArray(string raw, Func<string, string> expand)
    {
        var source = "value = " + raw.Trim();
        var parsed = SyntaxParser.Parse(source, "bindings.toml", validate: true);
        if (parsed.KeyValues.FirstOrDefault()?.Value is ArraySyntax array)
            return [.. array.Items.Select(item => expand(item.Value is StringValueSyntax str
                ? str.Value ?? "" : Slice(source, item.Value!)))];
        if (parsed.KeyValues.FirstOrDefault()?.Value is StringValueSyntax single)
            return [expand(single.Value ?? "")];

        var list = new List<string>();
        var s = raw.Trim();
        if (s.StartsWith('[') && s.EndsWith(']')) s = s[1..^1];
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == ',')) i++;
            if (i >= s.Length) break;
            if (s[i] is '"' or '\'')
            {
                char q = s[i++];
                var sb = new System.Text.StringBuilder();
                while (i < s.Length && s[i] != q)
                {
                    if (q == '"' && s[i] == '\\' && i + 1 < s.Length)
                    {
                        i++;
                        sb.Append(s[i++] switch
                        {
                            'n' => '\n',
                            'r' => '\r',
                            't' => '\t',
                            '\\' => '\\',
                            '"' => '"',
                            var ch => ch
                        });
                    }
                    else sb.Append(s[i++]);
                }
                if (i < s.Length) i++;
                list.Add(expand(sb.ToString()));
            }
            else
            {
                int start = i;
                while (i < s.Length && s[i] != ',' && !char.IsWhiteSpace(s[i])) i++;
                list.Add(expand(s[start..i]));
            }
        }
        return list;
    }
}
