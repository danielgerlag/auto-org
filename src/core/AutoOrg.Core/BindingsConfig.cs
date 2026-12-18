using System.Globalization;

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
    double CachedInputUsdPer1M = 0.0);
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
    IReadOnlyDictionary<string, string>? Options = null);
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
    string Strategy = "none",          // "none" | "sliding_window" | "summarize"
    int TriggerTokens = 60_000,
    double TriggerRatio = 0.80,
    int KeepLastTurns = 6,
    string? SummarizerTier = null);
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
    IReadOnlyDictionary<string, string>? Headers = null);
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
/// </summary>
public sealed record DeliveryBindingEntry(
    int? ReceiverWaitMs = null,
    int MaxWaitersPerKey = 0,
    int MaxHops = 0,
    int InternalConcurrency = 64,
    int RetryConcurrency = 32,
    double RetryBackoffMinMs = 25,
    double RetryBackoffMaxMs = 2000,
    IReadOnlyDictionary<string, DeliveryTargetEntry>? Targets = null)
{
    public static readonly DeliveryBindingEntry Default = new();

    public int TargetMaxConcurrency(string target) =>
        Targets is not null && Targets.TryGetValue(target, out var t) ? t.MaxConcurrency : 0;
}

/// <summary>`[delivery.targets.&lt;Target&gt;]`: per-target receiver concurrency cap for internal delivery.</summary>
public sealed record DeliveryTargetEntry(int MaxConcurrency = 0);

public sealed record SkillBindingEntry(string SourcePath);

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
    FileStoreBindingEntry? Files = null)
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
}

public sealed class OrgBindingsValidationException(string message) : Exception(message);

/// <summary>
/// Clean, zero-dependency parser and validator for declarative `aorg.&lt;env&gt;.toml` binding overlays.
/// Enforces that every `[tunables]` override stays strictly within its `.aorg`-verified `tunable(default, min..max)` range!
/// </summary>
public static class OrgBindingsLoader
{
    public static OrgBindingsConfig LoadFile(string path)
    {
        var full = Path.GetFullPath(path);
        var dotenv = LoadNearestDotEnv(Path.GetDirectoryName(full));
        return Parse(File.ReadAllText(full), dotenv);
    }

    public static OrgBindingsConfig Parse(string toml, IReadOnlyDictionary<string, string>? fallbackEnv = null)
        => Parse(toml, fallbackEnv, blockedEnvironmentVariables: null, expandEnvironmentVariables: true);

    public static OrgBindingsConfig ParseRaw(string toml)
        => Parse(toml, fallbackEnv: null, blockedEnvironmentVariables: null, expandEnvironmentVariables: false);

    public static OrgBindingsConfig Parse(
        string toml, IReadOnlyDictionary<string, string>? fallbackEnv, IReadOnlySet<string>? blockedEnvironmentVariables,
        bool expandEnvironmentVariables = true)
    {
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
        CompactionBindingEntry? threadCompaction = null;
        CopilotBindingEntry? copilotBinding = null;
        var tunables = new Dictionary<string, double>(StringComparer.Ordinal);

        string section = "";
        var currentProps = new Dictionary<string, string>(StringComparer.Ordinal);
        var currentRawProps = new Dictionary<string, string>(StringComparer.Ordinal);

        void FlushSection()
        {
            if (section.StartsWith("models.tiers.", StringComparison.Ordinal))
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
                    CachedInputUsdPer1M: cachedInUsd);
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
                double toolCost = currentProps.TryGetValue("cost_usd_per_call", out var tcStr) && double.TryParse(tcStr, CultureInfo.InvariantCulture, out var tcv) ? tcv : 0.0;
                if (!double.IsFinite(toolCost) || toolCost < 0)
                    throw new OrgBindingsValidationException($"[tools.\"{toolKey}\"].cost_usd_per_call must be finite and >= 0.");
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
                    Headers: headers.Count > 0 ? headers : null);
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
                    if (pk.StartsWith("role_principal.", StringComparison.Ordinal))
                    {
                        var roleName = pk["role_principal.".Length..];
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
            currentProps.Clear();
            currentRawProps.Clear();
        }

        foreach (var rawLine in toml.Split('\n'))
        {
            var line = StripComment(rawLine).Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                FlushSection();
                section = line[1..^1].Trim();
                continue;
            }

            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = Unquote(line[..eq].Trim());
            var val = line[(eq + 1)..].Trim();

            if (IsProviderSection(section))
            {
                if (!providerSections.TryGetValue(section, out var bag))
                {
                    bag = new Dictionary<string, string>(StringComparer.Ordinal);
                    providerSections[section] = bag;
                }
                bag[key] = Expand(Unquote(val));
            }
            else if (section == "tunables")
                tunables[key] = double.Parse(val, CultureInfo.InvariantCulture);
            else
            {
                currentProps[key] = Expand(Unquote(val));
                currentRawProps[key] = val;
            }
        }
        FlushSection();
        if (ingressTargets.Count > 0)
            ingressBinding = (ingressBinding ?? new IngressBindingEntry()) with { Targets = ingressTargets };
        if (deliveryTargets.Count > 0)
            deliveryBinding = (deliveryBinding ?? new DeliveryBindingEntry()) with { Targets = deliveryTargets };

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
            fileBinding);
    }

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
        "internal_concurrency", "retry_concurrency", "retry_backoff_ms"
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

        double backoffMin = 25, backoffMax = 2000;
        if (raw.TryGetValue("retry_backoff_ms", out var rawBackoff))
        {
            var parts = rawBackoff.Trim().TrimStart('[').TrimEnd(']').Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (!rawBackoff.TrimStart().StartsWith('[') || parts.Length != 2
                || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out backoffMin)
                || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out backoffMax)
                || !double.IsFinite(backoffMin) || !double.IsFinite(backoffMax) || backoffMin < 0 || backoffMax < backoffMin)
                throw new OrgBindingsValidationException($"[delivery].retry_backoff_ms must be [min, max] milliseconds with 0 <= min <= max (got '{rawBackoff}').");
        }

        return new DeliveryBindingEntry(
            ReceiverWaitMs: OptionalInt("receiver_wait_ms", 0),
            MaxWaitersPerKey: Int("max_waiters_per_key", 0, 0),
            MaxHops: Int("max_hops", 0, 0),
            InternalConcurrency: Int("internal_concurrency", 64, 1),
            RetryConcurrency: Int("retry_concurrency", 32, 1),
            RetryBackoffMinMs: backoffMin,
            RetryBackoffMaxMs: backoffMax);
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
        && section is not ("tunables" or "threads" or "actors" or "files" or "checkpointer" or "telemetry" or "shadow" or "copilot" or "server" or "ingress" or "delivery");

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
        if (strategy is not ("none" or "sliding_window" or "summarize"))
            throw new OrgBindingsValidationException(
                $"Invalid compaction strategy '{strategy}' in [{section}]. Expected 'none', 'sliding_window', or 'summarize'.");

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

        return new CompactionBindingEntry(
            Strategy: strategy,
            TriggerTokens: triggerTokens,
            TriggerRatio: triggerRatio,
            KeepLastTurns: keepLastTurns,
            SummarizerTier: props.GetValueOrDefault("summarizer_tier"));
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
            void Scan(Expr e)
            {
                switch (e)
                {
                    case TunableExpr t:
                        map[$"{dec.Name}#{idx++}"] = t;
                        break;
                    case UnaryExpr u: Scan(u.Operand); break;
                    case BinaryExpr b: Scan(b.Left); Scan(b.Right); break;
                    case CallExpr c: foreach (var a in c.Args) Scan(a); break;
                }
            }
            foreach (var r in dec.Rows) { Scan(r.Condition); Scan(r.Result); }
        }
        return map;
    }

    public static void ValidateAgainstSpec(OrgBindingsConfig config, OrgSpec spec)
    {
        var declaredTunables = ExtractTunableBounds(spec);
        foreach (var (key, val) in config.Tunables)
        {
            if (!declaredTunables.TryGetValue(key, out var bounds))
                throw new OrgBindingsValidationException(
                    $"Tunable override '{key}' is not declared in OrgSpec '{spec.Name}'. Declared keys: [{string.Join(", ", declaredTunables.Keys)}].");

            if (val < bounds.MinVal || val > bounds.MaxVal)
                throw new OrgBindingsValidationException(
                    $"Tunable override '{key}={val}' violates proven bounds [{bounds.MinVal}..{bounds.MaxVal}]! Refusing to violate formal proof envelope.");
        }
        ValidateIngressTargets(config.Ingress, spec);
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

    private static string StripComment(string line)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"' && (i == 0 || line[i - 1] != '\\')) inQuotes = !inQuotes;
            else if (line[i] == '#' && !inQuotes) return line[..i];
        }
        return line;
    }

    private static string Unquote(string s)
        => s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\''))
            ? s[1..^1]
            : s;

    private static List<string> ParseStringArray(string raw, Func<string, string> expand)
    {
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
