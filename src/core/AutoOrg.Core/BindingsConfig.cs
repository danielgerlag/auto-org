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
    double OutputUsdPer1M = 0.0);
public sealed record DecisionTierEntry(string Deployment, string Mode = "calibrated_logprobs", string Provider = "foundry");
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

/// <summary>
/// Amazon Bedrock runtime settings. Credentials are not stored here: the AWS SDK default chain
/// (environment variables, shared profile, ECS task role, EC2 instance profile) resolves them.
/// <see cref="Region"/> may be empty when <c>AWS_REGION</c>, <c>AWS_DEFAULT_REGION</c>, or <c>BEDROCK_REGION</c> is set.
/// </summary>
public sealed record BedrockBindingEntry(
    string Region,
    string? Profile = null,
    string? EndpointUrl = null)
{
    public string ResolveRegion()
    {
        var region = Clean(Region);
        if (region.Length > 0) return region;
        foreach (var key in new[] { "AWS_REGION", "AWS_DEFAULT_REGION", "BEDROCK_REGION" })
        {
            var env = Clean(Environment.GetEnvironmentVariable(key));
            if (env.Length > 0) return env;
        }
        return "";
    }

    public string? ResolveProfile()
    {
        var profile = Clean(Profile);
        return profile.Length > 0 ? profile : null;
    }

    public string? ResolveEndpointUrl()
    {
        var endpoint = Clean(EndpointUrl);
        if (endpoint.Length > 0) return endpoint;
        var env = Clean(Environment.GetEnvironmentVariable("BEDROCK_ENDPOINT_URL"));
        return env.Length > 0 ? env : null;
    }

    private static string Clean(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0 || text.Contains("${", StringComparison.Ordinal)) return "";
        return text;
    }
}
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
    string? ApprovalMode = null,
    string? ApprovalHmacSecret = null,
    string? ApprovalWebhookUrl = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? ApprovalRolePrincipals = null,
    string? AdminApiKey = null,
    string? OidcAuthority = null,
    string? OidcAudience = null,
    string? JwtHmacSecret = null,
    string? JwtIssuer = null,
    string? JwtAudience = null,
    bool IngressRequireTimestamp = false,
    int IngressMaxSkewSeconds = 300);
public sealed record SkillBindingEntry(string SourcePath);

public sealed record OrgBindingsConfig(
    string Endpoint,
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
    BedrockBindingEntry? Bedrock = null)
{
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
    {
        string endpoint = "";
        string? bedrockRegion = null;
        string? bedrockProfile = null;
        string? bedrockEndpoint = null;
        bool sawBedrock = false;
        var modelTiers = new Dictionary<string, ModelTierEntry>(StringComparer.Ordinal);
        var decisionTiers = new Dictionary<string, DecisionTierEntry>(StringComparer.Ordinal);
        var memoryBindings = new Dictionary<string, MemoryBindingEntry>(StringComparer.Ordinal);
        var toolBindings = new Dictionary<string, ToolBindingEntry>(StringComparer.Ordinal);
        var externBindings = new Dictionary<string, ExternBindingEntry>(StringComparer.Ordinal);
        var skillBindings = new Dictionary<string, SkillBindingEntry>(StringComparer.Ordinal);
        var agentCompactions = new Dictionary<string, CompactionBindingEntry>(StringComparer.Ordinal);
        ThreadStoreBindingEntry? threadBinding = null;
        ActorStoreBindingEntry? actorBinding = null;
        CheckpointerBindingEntry? checkpointerBinding = null;
        TelemetryBindingEntry? telemetryBinding = null;
        ShadowBindingEntry? shadowBinding = null;
        ServerBindingEntry? serverBinding = null;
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
                    ? ParseStringArray(rawAllow, fallbackEnv)
                    : null;
                double inUsd = currentProps.TryGetValue("input_usd_per_1m", out var iu) && double.TryParse(iu, CultureInfo.InvariantCulture, out var iuv) ? iuv : 0.0;
                double outUsd = currentProps.TryGetValue("output_usd_per_1m", out var ou) && double.TryParse(ou, CultureInfo.InvariantCulture, out var ouv) ? ouv : 0.0;
                if (!double.IsFinite(inUsd) || inUsd < 0 || !double.IsFinite(outUsd) || outUsd < 0)
                    throw new OrgBindingsValidationException($"Pricing in [models.tiers.\"{tierName}\"] must be finite and >= 0.");
                var tierProvider = currentProps.GetValueOrDefault("provider", "foundry");
                var bedrockTier = string.Equals(tierProvider, "bedrock", StringComparison.OrdinalIgnoreCase);
                var tierProtocol = currentProps.GetValueOrDefault("protocol", bedrockTier ? "converse" : "chat_completions");
                if (bedrockTier && !string.Equals(tierProtocol, "converse", StringComparison.OrdinalIgnoreCase))
                    throw new OrgBindingsValidationException(
                        $"Model tier '{tierName}' uses provider 'bedrock', which only supports protocol 'converse' (got '{tierProtocol}').");
                if (bedrockTier && string.IsNullOrWhiteSpace(currentProps.GetValueOrDefault("deployment")))
                    throw new OrgBindingsValidationException(
                        $"Model tier '{tierName}' uses provider 'bedrock' and requires deployment set to a Bedrock model id or inference profile id.");
                modelTiers[tierName] = new ModelTierEntry(
                    Deployment: currentProps.GetValueOrDefault("deployment", ""),
                    Protocol: tierProtocol,
                    Provider: tierProvider,
                    ReasoningEffort: currentProps.GetValueOrDefault("reasoning_effort"),
                    AllowBuiltinTools: allowBuiltin,
                    SystemMessageMode: currentProps.GetValueOrDefault("system_message_mode"),
                    InputUsdPer1M: inUsd,
                    OutputUsdPer1M: outUsd);
            }
            else if (section.StartsWith("judges.decision_tiers.", StringComparison.Ordinal))
            {
                var tierName = Unquote(section["judges.decision_tiers.".Length..]);
                var judgeProvider = currentProps.GetValueOrDefault("provider", "foundry");
                var bedrockJudge = string.Equals(judgeProvider, "bedrock", StringComparison.OrdinalIgnoreCase);
                var judgeMode = currentProps.GetValueOrDefault("mode", bedrockJudge ? "constrained_token" : "calibrated_logprobs");
                if (bedrockJudge && !string.Equals(judgeMode, "constrained_token", StringComparison.OrdinalIgnoreCase))
                    throw new OrgBindingsValidationException(
                        $"Decision tier '{tierName}' uses provider 'bedrock', which only supports mode 'constrained_token' (got '{judgeMode}'). " +
                        "Foundry modes 'calibrated_logprobs' and 'native_decisions' are not available on Bedrock.");
                if (bedrockJudge && string.IsNullOrWhiteSpace(currentProps.GetValueOrDefault("deployment")))
                    throw new OrgBindingsValidationException(
                        $"Decision tier '{tierName}' uses provider 'bedrock' and requires deployment set to a Bedrock model id or inference profile id.");
                decisionTiers[tierName] = new DecisionTierEntry(
                    Deployment: currentProps.GetValueOrDefault("deployment", ""),
                    Mode: judgeMode,
                    Provider: judgeProvider);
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
                    ? ParseStringArray(rawArgs, fallbackEnv)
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
                foreach (var (pk, pv) in currentProps)
                {
                    if (pk.StartsWith("approval_role.", StringComparison.Ordinal))
                    {
                        var roleName = pk["approval_role.".Length..];
                        var items = pv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        if (items.Length > 0) rolePrincipals[roleName] = items;
                    }
                }
                bool reqTs = currentProps.TryGetValue("ingress_require_timestamp", out var rts)
                    && string.Equals(rts, "true", StringComparison.OrdinalIgnoreCase);
                int maxSkew = currentProps.TryGetValue("ingress_max_skew_sec", out var msk) && int.TryParse(msk, NumberStyles.Integer, CultureInfo.InvariantCulture, out var msv) && msv > 0
                    ? msv : 300;
                serverBinding = new ServerBindingEntry(
                    IngressHmacSecret: currentProps.GetValueOrDefault("ingress_hmac_secret"),
                    EgressWebhookUrl: currentProps.GetValueOrDefault("egress_webhook_url"),
                    EgressHmacSecret: currentProps.GetValueOrDefault("egress_hmac_secret"),
                    ApprovalMode: currentProps.GetValueOrDefault("approval_mode"),
                    ApprovalHmacSecret: currentProps.GetValueOrDefault("approval_hmac_secret"),
                    ApprovalWebhookUrl: currentProps.GetValueOrDefault("approval_webhook_url"),
                    ApprovalRolePrincipals: rolePrincipals.Count > 0 ? rolePrincipals : null,
                    AdminApiKey: currentProps.GetValueOrDefault("admin_api_key"),
                    OidcAuthority: currentProps.GetValueOrDefault("oidc_authority"),
                    OidcAudience: currentProps.GetValueOrDefault("oidc_audience"),
                    JwtHmacSecret: currentProps.GetValueOrDefault("jwt_hmac_secret"),
                    JwtIssuer: currentProps.GetValueOrDefault("jwt_issuer"),
                    JwtAudience: currentProps.GetValueOrDefault("jwt_audience"),
                    IngressRequireTimestamp: reqTs,
                    IngressMaxSkewSeconds: maxSkew);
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

            if (section == "foundry" && key == "endpoint")
                endpoint = ExpandEnvVars(Unquote(val), fallbackEnv);
            else if (section == "bedrock")
            {
                sawBedrock = true;
                var expanded = ExpandEnvVars(Unquote(val), fallbackEnv);
                switch (key)
                {
                    case "region": bedrockRegion = expanded; break;
                    case "profile": bedrockProfile = expanded; break;
                    case "endpoint_url": bedrockEndpoint = expanded; break;
                }
            }
            else if (section == "tunables")
                tunables[key] = double.Parse(val, CultureInfo.InvariantCulture);
            else
            {
                currentProps[key] = ExpandEnvVars(Unquote(val), fallbackEnv);
                currentRawProps[key] = val;
            }
        }
        FlushSection();

        BedrockBindingEntry? bedrock = sawBedrock
            ? new BedrockBindingEntry(
                bedrockRegion ?? "",
                string.IsNullOrWhiteSpace(bedrockProfile) ? null : bedrockProfile,
                string.IsNullOrWhiteSpace(bedrockEndpoint) ? null : bedrockEndpoint)
            : null;

        return new OrgBindingsConfig(
            endpoint, modelTiers, decisionTiers, tunables, memoryBindings, threadBinding,
            toolBindings, skillBindings, copilotBinding, threadCompaction,
            agentCompactions.Count > 0 ? agentCompactions : null,
            actorBinding, checkpointerBinding, telemetryBinding, shadowBinding,
            externBindings.Count > 0 ? externBindings : null,
            serverBinding,
            bedrock);
    }

    private static string ExpandEnvVars(string value, IReadOnlyDictionary<string, string>? fallbackEnv = null)
    {
        if (!value.Contains("${", StringComparison.Ordinal)) return value;
        return System.Text.RegularExpressions.Regex.Replace(
            value,
            @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}",
            m =>
            {
                var k = m.Groups[1].Value;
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

    private static List<string> ParseStringArray(string raw, IReadOnlyDictionary<string, string>? fallbackEnv = null)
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
                list.Add(ExpandEnvVars(sb.ToString(), fallbackEnv));
            }
            else
            {
                int start = i;
                while (i < s.Length && s[i] != ',' && !char.IsWhiteSpace(s[i])) i++;
                list.Add(ExpandEnvVars(s[start..i], fallbackEnv));
            }
        }
        return list;
    }
}
