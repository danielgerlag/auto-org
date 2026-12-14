using System.Collections;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

/// <summary>
/// A model-checker counterexample packaged for replay against a runtime (<c>*.replay.json</c>).
/// <see cref="SpecPath"/> is absolute in memory and stored relative to the scenario file on disk.
/// </summary>
public sealed record CounterexampleScenario(
    string OrgName,
    string VerifyName,
    string ViolatedProperty,
    string FailureKind,
    IReadOnlyList<VerificationStep> Steps,
    string? SpecPath = null,
    string? SpecSha256 = null,
    string? SpecSource = null,
    int? LoopStartIndex = null)
{
    public const string Format = "aorg-counterexample-replay";
    public const int FormatVersion = 1;
    public const string FileSuffix = ".replay.json";

    /// <summary>Steps whose structured <see cref="VerificationStep.Event"/> is missing; such a scenario can't be replayed.</summary>
    public int StepsWithoutEvent => Steps.Count(s => s.Event is null);

    public static CounterexampleScenario FromReport(VerificationReport report, string orgName, string? specPath, string? specSource)
    {
        if (report.Passed || report.CounterexampleTrace is null)
            throw new ArgumentException($"Verify block '{report.VerifyName}' has no counterexample trace.", nameof(report));
        return new CounterexampleScenario(
            orgName,
            report.VerifyName,
            report.ViolatedProperty ?? "",
            report.FailureKind ?? "",
            report.CounterexampleTrace,
            specPath is null ? null : Path.GetFullPath(specPath),
            specSource is null ? null : Sha256(specSource),
            specSource,
            report.LoopStartIndex);
    }

    public static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// Parses the spec at <see cref="SpecPath"/> when it exists (it may have been fixed since the scenario was written),
    /// otherwise the embedded <see cref="SpecSource"/>. The note says which one was used.
    /// </summary>
    public (OrgSpec Spec, string Note) LoadSpec()
    {
        if (SpecPath is not null && File.Exists(SpecPath))
        {
            var current = Sha256(File.ReadAllText(SpecPath));
            var note = SpecSha256 is null || current == SpecSha256
                ? $"spec {SpecPath} (unchanged since the counterexample was recorded)"
                : $"spec {SpecPath} (changed since the counterexample was recorded)";
            return (AorgParser.ParseFile(SpecPath), note);
        }
        if (SpecSource is not null)
            return (AorgParser.Parse(SpecSource, SpecPath is null ? null : Path.GetDirectoryName(SpecPath)),
                SpecPath is null ? "embedded spec source" : $"embedded spec source ({SpecPath} not found)");
        throw new FileNotFoundException($"Counterexample scenario for '{OrgName}/{VerifyName}' has no spec: '{SpecPath}' does not exist and no source is embedded.");
    }

    public static CounterexampleScenario Load(string path)
    {
        var scenario = FromJson(File.ReadAllText(path));
        if (scenario.SpecPath is { } rel && !Path.IsPathRooted(rel))
            scenario = scenario with { SpecPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, rel)) };
        return scenario;
    }

    public void Save(string path)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        var stored = SpecPath is null ? this : this with { SpecPath = Path.GetRelativePath(dir, SpecPath).Replace('\\', '/') };
        File.WriteAllText(full, stored.ToJson());
    }

    public string ToJson()
    {
        var root = new JsonObject
        {
            ["format"] = Format,
            ["version"] = FormatVersion,
            ["org"] = OrgName,
            ["verify"] = VerifyName,
            ["violatedProperty"] = ViolatedProperty,
            ["failureKind"] = FailureKind,
            ["loopStartIndex"] = LoopStartIndex,
            ["spec"] = new JsonObject
            {
                ["path"] = SpecPath,
                ["sha256"] = SpecSha256,
                ["source"] = SpecSource
            },
            ["steps"] = new JsonArray(Steps.Select(s => (JsonNode)new JsonObject
            {
                ["principal"] = s.Principal,
                ["action"] = s.Action,
                ["state"] = s.StateSummary,
                ["event"] = s.Event is null ? null : TraceEventJson.Write(s.Event)
            }).ToArray())
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    public static CounterexampleScenario FromJson(string json)
    {
        var root = JsonNode.Parse(json)?.AsObject() ?? throw new FormatException("Empty counterexample scenario.");
        if (root["format"]?.GetValue<string>() != Format)
            throw new FormatException($"Not an aorg counterexample scenario (expected \"format\": \"{Format}\").");
        var version = root["version"]?.GetValue<int>() ?? 0;
        if (version != FormatVersion)
            throw new FormatException($"Unsupported counterexample scenario version {version} (expected {FormatVersion}).");
        var spec = root["spec"] as JsonObject;
        var steps = (root["steps"] as JsonArray ?? []).Select(n =>
        {
            var o = n!.AsObject();
            return new VerificationStep(Str(o, "principal") ?? "", Str(o, "action") ?? "", Str(o, "state") ?? "")
            {
                Event = o["event"] is JsonObject ev ? TraceEventJson.Read(ev) : null
            };
        }).ToList();
        return new CounterexampleScenario(
            Str(root, "org") ?? "",
            Str(root, "verify") ?? "",
            Str(root, "violatedProperty") ?? "",
            Str(root, "failureKind") ?? "",
            steps,
            spec is null ? null : Str(spec, "path"),
            spec is null ? null : Str(spec, "sha256"),
            spec is null ? null : Str(spec, "source"),
            root["loopStartIndex"]?.GetValue<int>());
    }

    internal static string? Str(JsonObject o, string name) => o[name]?.GetValue<string>();
}

/// <summary>JSON form of <see cref="TraceEvent"/>s: a <c>type</c> discriminator plus the record's fields.</summary>
public static class TraceEventJson
{
    public static JsonObject Write(TraceEvent ev) => ev switch
    {
        WorldInputEvent w => new JsonObject
        {
            ["type"] = "world_input",
            ["externalName"] = w.ExternalName,
            ["message"] = WriteMessage(w.Message)
        },
        ActorTurnEvent t => WriteTurn("actor_turn", t.Actor, t.Key, t.Message, t.Effects, t.Outcome),
        ActorResumeEvent r => WriteTurn("actor_resume", r.Actor, r.Key, r.Message, r.Effects, r.Outcome),
        TickEvent k => new JsonObject
        {
            ["type"] = "tick",
            ["actor"] = k.Actor,
            ["key"] = k.Key,
            ["name"] = k.Name,
            ["isReminder"] = k.IsReminder,
            ["lost"] = k.Lost,
            ["effects"] = WriteEffects(k.Effects),
            ["outcome"] = k.Outcome.ToString()
        },
        AgentEmitEvent e => new JsonObject
        {
            ["type"] = "agent_emit",
            ["agent"] = e.Agent,
            ["inbound"] = WriteMessage(e.Inbound),
            ["emitted"] = WriteMessage(e.Emitted),
            ["turn"] = e.Turn,
            ["toolSpendUsd"] = e.ToolSpendUsd,
            ["activationContinues"] = e.ActivationContinues
        },
        AgentEscalateEvent x => new JsonObject
        {
            ["type"] = "agent_escalate",
            ["agent"] = x.Agent,
            ["inbound"] = WriteMessage(x.Inbound),
            ["turn"] = x.Turn,
            ["role"] = x.Role,
            ["reason"] = x.Reason
        },
        ApprovalEvent a => new JsonObject
        {
            ["type"] = "approval",
            ["role"] = a.Role,
            ["actor"] = a.Actor,
            ["key"] = a.Key,
            ["boundHash"] = a.BoundHash,
            ["decision"] = a.Decision,
            ["escalatedTo"] = a.EscalatedTo
        },
        _ => throw new NotSupportedException($"Unknown trace event {ev.GetType().Name}.")
    };

    public static TraceEvent Read(JsonObject o)
    {
        string S(string name) => CounterexampleScenario.Str(o, name) ?? throw new FormatException($"Trace event is missing '{name}'.");
        var type = S("type");
        return type switch
        {
            "world_input" => new WorldInputEvent(S("externalName"), ReadMessage(o["message"])),
            "actor_turn" => new ActorTurnEvent(S("actor"), S("key"), ReadMessage(o["message"]), ReadEffects(o["effects"]), ReadOutcome(S("outcome"))),
            "actor_resume" => new ActorResumeEvent(S("actor"), S("key"), ReadMessage(o["message"]), ReadEffects(o["effects"]), ReadOutcome(S("outcome"))),
            "tick" => new TickEvent(S("actor"), S("key"), S("name"),
                o["isReminder"]?.GetValue<bool>() ?? false, o["lost"]?.GetValue<bool>() ?? false,
                ReadEffects(o["effects"]), ReadOutcome(S("outcome"))),
            "agent_emit" => new AgentEmitEvent(S("agent"), ReadMessage(o["inbound"]), ReadMessage(o["emitted"]),
                o["turn"]?.GetValue<int>() ?? 0, ReadDouble(o["toolSpendUsd"]), o["activationContinues"]?.GetValue<bool>() ?? false),
            "agent_escalate" => new AgentEscalateEvent(S("agent"), ReadMessage(o["inbound"]), o["turn"]?.GetValue<int>() ?? 0,
                CounterexampleScenario.Str(o, "role"), S("reason")),
            "approval" => new ApprovalEvent(S("role"), S("actor"), S("key"), CounterexampleScenario.Str(o, "boundHash") ?? "",
                S("decision"), CounterexampleScenario.Str(o, "escalatedTo")),
            _ => throw new FormatException($"Unknown trace event type '{type}'.")
        };
    }

    private static JsonObject WriteTurn(string type, string actor, string key, TraceMessage msg, IReadOnlyList<EffectResult> effects, TurnOutcome outcome) => new()
    {
        ["type"] = type,
        ["actor"] = actor,
        ["key"] = key,
        ["message"] = WriteMessage(msg),
        ["effects"] = WriteEffects(effects),
        ["outcome"] = outcome.ToString()
    };

    private static JsonObject WriteMessage(TraceMessage m) => new()
    {
        ["sender"] = m.Sender,
        ["target"] = m.Target,
        ["msgType"] = m.MsgType,
        ["payload"] = ReplayValues.Write(m.Payload)
    };

    private static TraceMessage ReadMessage(JsonNode? n)
    {
        var o = n as JsonObject ?? throw new FormatException("Trace message must be an object.");
        var payload = ReplayValues.Read(o["payload"]) switch
        {
            null => new Dictionary<string, object?>(StringComparer.Ordinal),
            Dictionary<string, object?> d => d,
            var other => throw new FormatException($"Message payload must be an object, got {other.GetType().Name}.")
        };
        return new TraceMessage(
            CounterexampleScenario.Str(o, "sender") ?? "",
            CounterexampleScenario.Str(o, "target") ?? "",
            CounterexampleScenario.Str(o, "msgType") ?? "",
            payload);
    }

    private static JsonArray WriteEffects(IReadOnlyList<EffectResult> effects) => new(effects.Select(e =>
    {
        var o = new JsonObject { ["kind"] = e.Kind, ["name"] = e.Name, ["value"] = ReplayValues.Write(e.Value) };
        if (e.Tunables is not null)
            o["tunables"] = new JsonObject(e.Tunables.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value))));
        return (JsonNode)o;
    }).ToArray());

    private static IReadOnlyList<EffectResult> ReadEffects(JsonNode? n) => (n as JsonArray ?? []).Select(x =>
    {
        var o = x!.AsObject();
        var tunables = o["tunables"] is JsonObject t
            ? t.ToDictionary(kv => kv.Key, kv => ReadDouble(kv.Value), StringComparer.Ordinal)
            : null;
        return new EffectResult(
            CounterexampleScenario.Str(o, "kind") ?? "",
            CounterexampleScenario.Str(o, "name") ?? "",
            ReplayValues.Read(o["value"]),
            tunables);
    }).ToList();

    private static TurnOutcome ReadOutcome(string s) => Enum.TryParse<TurnOutcome>(s, ignoreCase: true, out var o)
        ? o
        : throw new FormatException($"Unknown turn outcome '{s}'.");

    private static double ReadDouble(JsonNode? n) => ReplayValues.Read(n) switch
    {
        null => 0.0,
        var v => Convert.ToDouble(v, CultureInfo.InvariantCulture)
    };
}

/// <summary>
/// Round-trips the values a counterexample carries (strings, ints, doubles, bools, string sets and nested maps)
/// through JSON. Integral doubles are written as <c>{"$double": n}</c> and string sets as <c>{"$set": [...]}</c>
/// so they don't come back as ints or lists.
/// </summary>
public static class ReplayValues
{
    private const string SetTag = "$set";
    private const string DoubleTag = "$double";

    public static JsonNode? Write(object? value) => value switch
    {
        null => null,
        JsonNode n => n.DeepClone(),
        JsonElement je => JsonNode.Parse(je.GetRawText()),
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        int or long or short or byte or sbyte or ushort or uint => JsonValue.Create(Convert.ToInt64(value, CultureInfo.InvariantCulture)),
        double or float or decimal => WriteDouble(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
        ISet<string> set => new JsonObject { [SetTag] = new JsonArray(set.Order(StringComparer.Ordinal).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) },
        IReadOnlyDictionary<string, object?> map => new JsonObject(map.Select(kv => KeyValuePair.Create(kv.Key, Write(kv.Value)))),
        IDictionary<string, object?> map => new JsonObject(map.Select(kv => KeyValuePair.Create(kv.Key, Write(kv.Value)))),
        IEnumerable seq => new JsonArray(seq.Cast<object?>().Select(Write).ToArray()),
        _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture))
    };

    private static JsonNode WriteDouble(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d))
            return new JsonObject { [DoubleTag] = d.ToString("R", CultureInfo.InvariantCulture) };
        return d == Math.Floor(d) ? new JsonObject { [DoubleTag] = d } : JsonValue.Create(d);
    }

    public static object? Read(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonArray arr:
                return arr.Select(Read).ToList();
            case JsonObject obj when obj.Count == 1 && obj[SetTag] is JsonArray items:
                return new HashSet<string>(items.Select(i => i?.GetValue<string>() ?? ""), StringComparer.Ordinal);
            case JsonObject obj when obj.Count == 1 && obj.ContainsKey(DoubleTag):
                var raw = obj[DoubleTag]!.GetValue<JsonElement>();
                return raw.ValueKind == JsonValueKind.String
                    ? double.Parse(raw.GetString()!, CultureInfo.InvariantCulture)
                    : raw.GetDouble();
            case JsonObject obj:
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (k, v) in obj) map[k] = Read(v);
                return map;
            default:
                var el = node.GetValue<JsonElement>();
                return FromElement(el);
        }
    }

    /// <summary>Converts a JSON scalar the way the trace contract types it: integral literals are ints, others doubles.</summary>
    public static object? FromElement(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Number when !el.GetRawText().AsSpan().ContainsAny(".eE") && el.TryGetInt32(out var i) => i,
        JsonValueKind.Number when !el.GetRawText().AsSpan().ContainsAny(".eE") && el.TryGetInt64(out var l) => l,
        JsonValueKind.Number => el.GetDouble(),
        _ => Read(JsonNode.Parse(el.GetRawText()))
    };

    /// <summary>
    /// A comparison key that ignores representation: numbers compare by value, sets and lists as sorted members,
    /// maps by sorted keys. Used to match runtime messages to trace messages.
    /// </summary>
    public static string Canonical(object? value) => value switch
    {
        null => "null",
        string s => "\"" + s + "\"",
        bool b => b ? "true" : "false",
        JsonElement je => Canonical(FromElement(je)),
        int or long or short or byte or double or float or decimal => Convert.ToDouble(value, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture),
        IReadOnlyDictionary<string, object?> map => "{" + string.Join(",", map.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + ":" + Canonical(kv.Value))) + "}",
        IDictionary<string, object?> map => "{" + string.Join(",", map.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + ":" + Canonical(kv.Value))) + "}",
        IEnumerable seq => "[" + string.Join(",", seq.Cast<object?>().Select(Canonical).Order(StringComparer.Ordinal)) + "]",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
    };

    public static string Format(IReadOnlyDictionary<string, object?> payload) =>
        string.Join(", ", payload.Select(kv => $"{kv.Key}={FormatValue(kv.Value)}"));

    public static string FormatValue(object? v) => v switch
    {
        null => "null",
        string s => s,
        bool b => b ? "true" : "false",
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        ISet<string> set => "{" + string.Join(",", set.Order(StringComparer.Ordinal)) + "}",
        IReadOnlyDictionary<string, object?> map => "{" + Format(map) + "}",
        IEnumerable seq and not string => "[" + string.Join(",", seq.Cast<object?>().Select(FormatValue)) + "]",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""
    };
}
