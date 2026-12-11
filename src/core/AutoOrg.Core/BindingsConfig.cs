using System.Globalization;

namespace AutoOrg.Core;

public sealed record ModelTierEntry(
    string Deployment,
    string Protocol = "chat_completions",
    string Provider = "foundry",
    string? ReasoningEffort = null,
    IReadOnlyList<string>? AllowBuiltinTools = null,
    string? SystemMessageMode = null);
public sealed record DecisionTierEntry(string Deployment, string Mode = "calibrated_logprobs", string Provider = "foundry");
public sealed record MemoryBindingEntry(string Backend, string? Path = null, string? Deployment = null);
public sealed record ThreadStoreBindingEntry(string Backend, string? Path = null);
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
    IReadOnlyDictionary<string, string>? Env = null);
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
    CopilotBindingEntry? Copilot = null)
{
    public IReadOnlyDictionary<string, MemoryBindingEntry> MemoryBindings =>
        Memories ?? new Dictionary<string, MemoryBindingEntry>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, ToolBindingEntry> ToolBindings =>
        Tools ?? new Dictionary<string, ToolBindingEntry>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, SkillBindingEntry> SkillBindings =>
        Skills ?? new Dictionary<string, SkillBindingEntry>(StringComparer.Ordinal);
}

public sealed class OrgBindingsValidationException(string message) : Exception(message);

/// <summary>
/// Clean, zero-dependency parser and validator for declarative `aorg.&lt;env&gt;.toml` binding overlays.
/// Enforces that every `[tunables]` override stays strictly within its `.aorg`-verified `tunable(default, min..max)` range!
/// </summary>
public static class OrgBindingsLoader
{
    public static OrgBindingsConfig LoadFile(string path) => Parse(File.ReadAllText(path));

    public static OrgBindingsConfig Parse(string toml)
    {
        string endpoint = "";
        var modelTiers = new Dictionary<string, ModelTierEntry>(StringComparer.Ordinal);
        var decisionTiers = new Dictionary<string, DecisionTierEntry>(StringComparer.Ordinal);
        var memoryBindings = new Dictionary<string, MemoryBindingEntry>(StringComparer.Ordinal);
        var toolBindings = new Dictionary<string, ToolBindingEntry>(StringComparer.Ordinal);
        var skillBindings = new Dictionary<string, SkillBindingEntry>(StringComparer.Ordinal);
        ThreadStoreBindingEntry? threadBinding = null;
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
                    ? ParseStringArray(rawAllow)
                    : null;
                modelTiers[tierName] = new ModelTierEntry(
                    Deployment: currentProps.GetValueOrDefault("deployment", ""),
                    Protocol: currentProps.GetValueOrDefault("protocol", "chat_completions"),
                    Provider: currentProps.GetValueOrDefault("provider", "foundry"),
                    ReasoningEffort: currentProps.GetValueOrDefault("reasoning_effort"),
                    AllowBuiltinTools: allowBuiltin,
                    SystemMessageMode: currentProps.GetValueOrDefault("system_message_mode"));
            }
            else if (section.StartsWith("judges.decision_tiers.", StringComparison.Ordinal))
            {
                var tierName = Unquote(section["judges.decision_tiers.".Length..]);
                decisionTiers[tierName] = new DecisionTierEntry(
                    Deployment: currentProps.GetValueOrDefault("deployment", ""),
                    Mode: currentProps.GetValueOrDefault("mode", "calibrated_logprobs"),
                    Provider: currentProps.GetValueOrDefault("provider", "foundry"));
            }
            else if (section.StartsWith("memories.", StringComparison.Ordinal))
            {
                var storeKey = Unquote(section["memories.".Length..]);
                memoryBindings[storeKey] = new MemoryBindingEntry(
                    Backend: currentProps.GetValueOrDefault("backend", "in_memory"),
                    Path: currentProps.GetValueOrDefault("path"),
                    Deployment: currentProps.GetValueOrDefault("deployment"));
            }
            else if (section.StartsWith("tools.", StringComparison.Ordinal))
            {
                var toolKey = Unquote(section["tools.".Length..]);
                var opMap = new Dictionary<string, string>(StringComparer.Ordinal);
                var subcommands = new Dictionary<string, string>(StringComparer.Ordinal);
                var env = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (pk, pv) in currentProps)
                {
                    if (pk.StartsWith("map.", StringComparison.Ordinal)) opMap[pk["map.".Length..]] = pv;
                    else if (pk.StartsWith("subcommand.", StringComparison.Ordinal)) subcommands[pk["subcommand.".Length..]] = pv;
                    else if (pk.StartsWith("env.", StringComparison.Ordinal)) env[pk["env.".Length..]] = pv;
                }
                IReadOnlyList<string>? parsedArgs = currentRawProps.TryGetValue("args", out var rawArgs)
                    ? ParseStringArray(rawArgs)
                    : null;
                int timeout = currentProps.TryGetValue("timeout_sec", out var ts) && int.TryParse(ts, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tval)
                    ? tval : 120;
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
                    Env: env.Count > 0 ? env : null);
            }
            else if (section.StartsWith("skills.", StringComparison.Ordinal))
            {
                var skillKey = Unquote(section["skills.".Length..]);
                if (currentProps.TryGetValue("source", out var srcPath))
                    skillBindings[skillKey] = new SkillBindingEntry(srcPath);
            }
            else if (section == "threads")
            {
                threadBinding = new ThreadStoreBindingEntry(
                    Backend: currentProps.GetValueOrDefault("backend", "in_memory"),
                    Path: currentProps.GetValueOrDefault("path"));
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
                endpoint = Unquote(val);
            else if (section == "tunables")
                tunables[key] = double.Parse(val, CultureInfo.InvariantCulture);
            else
            {
                currentProps[key] = Unquote(val);
                currentRawProps[key] = val;
            }
        }
        FlushSection();

        return new OrgBindingsConfig(endpoint, modelTiers, decisionTiers, tunables, memoryBindings, threadBinding, toolBindings, skillBindings, copilotBinding);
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

    private static List<string> ParseStringArray(string raw)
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
                list.Add(sb.ToString());
            }
            else
            {
                int start = i;
                while (i < s.Length && s[i] != ',' && !char.IsWhiteSpace(s[i])) i++;
                list.Add(s[start..i]);
            }
        }
        return list;
    }
}
