using System.Globalization;

namespace AutoOrg.Core;

public sealed record ModelTierEntry(string Deployment, string Protocol = "chat_completions", string Provider = "foundry");
public sealed record DecisionTierEntry(string Deployment, string Mode = "calibrated_logprobs", string Provider = "foundry");
public sealed record MemoryBindingEntry(string Backend, string? Path = null, string? Deployment = null);
public sealed record ThreadStoreBindingEntry(string Backend, string? Path = null);

public sealed record OrgBindingsConfig(
    string Endpoint,
    IReadOnlyDictionary<string, ModelTierEntry> ModelTiers,
    IReadOnlyDictionary<string, DecisionTierEntry> DecisionTiers,
    IReadOnlyDictionary<string, double> Tunables,
    IReadOnlyDictionary<string, MemoryBindingEntry>? Memories = null,
    ThreadStoreBindingEntry? Threads = null)
{
    public IReadOnlyDictionary<string, MemoryBindingEntry> MemoryBindings =>
        Memories ?? new Dictionary<string, MemoryBindingEntry>(StringComparer.Ordinal);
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
        ThreadStoreBindingEntry? threadBinding = null;
        var tunables = new Dictionary<string, double>(StringComparer.Ordinal);

        string section = "";
        var currentProps = new Dictionary<string, string>(StringComparer.Ordinal);

        void FlushSection()
        {
            if (section.StartsWith("models.tiers.", StringComparison.Ordinal))
            {
                var tierName = Unquote(section["models.tiers.".Length..]);
                modelTiers[tierName] = new ModelTierEntry(
                    Deployment: currentProps.GetValueOrDefault("deployment", ""),
                    Protocol: currentProps.GetValueOrDefault("protocol", "chat_completions"),
                    Provider: currentProps.GetValueOrDefault("provider", "foundry"));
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
            else if (section == "threads")
            {
                threadBinding = new ThreadStoreBindingEntry(
                    Backend: currentProps.GetValueOrDefault("backend", "in_memory"),
                    Path: currentProps.GetValueOrDefault("path"));
            }
            currentProps.Clear();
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
                currentProps[key] = Unquote(val);
        }
        FlushSection();

        return new OrgBindingsConfig(endpoint, modelTiers, decisionTiers, tunables, memoryBindings, threadBinding);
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
}
