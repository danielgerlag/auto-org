using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AutoOrg.Verify;

/// <summary>
/// Serializes <see cref="TraceEvent"/>s through <see cref="TraceEventJson"/> wherever System.Text.Json meets one
/// (`--trace-json`, the visualizer's bootstrap), so they carry their type and values rather than an empty object.
/// </summary>
public sealed class TraceEventJsonConverter : JsonConverter<TraceEvent>
{
    public override TraceEvent Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        TraceEventJson.Read(JsonNode.Parse(ref reader) as JsonObject ?? throw new JsonException("A trace event must be a JSON object."));

    public override void Write(Utf8JsonWriter writer, TraceEvent value, JsonSerializerOptions options) =>
        TraceEventJson.Write(value).WriteTo(writer);
}
/// <summary>JSON form of <see cref="TraceEvent"/>s: a <c>type</c> discriminator plus the record's fields.</summary>
public static class TraceEventJson
{
    internal static string? Str(JsonObject o, string name) => o[name]?.GetValue<string>();

    public static JsonObject Write(TraceEvent ev)
    {
        var o = WriteFields(ev);
        if (ev.OtherRequestsSpent) o["otherRequestsSpent"] = true;
        return o;
    }

    private static JsonObject WriteFields(TraceEvent ev) => ev switch
    {
        WorldInputEvent w => new JsonObject
        {
            ["type"] = "world_input",
            ["externalName"] = w.ExternalName,
            ["message"] = WriteMessage(w.Message)
        },
        ActorTurnEvent t => WriteTurn("actor_turn", t.Actor, t.Key, t.Message, t.Effects, t.Outcome),
        ActorResumeEvent r => WriteTurn("actor_resume", r.Actor, r.Key, r.Message, r.Effects, r.Outcome, r.SuspendedIndex),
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
            ["activationContinues"] = e.ActivationContinues,
            ["otherRequestsSpent"] = e.OtherRequestsSpent
        },
        AgentEscalateEvent x => new JsonObject
        {
            ["type"] = "agent_escalate",
            ["agent"] = x.Agent,
            ["inbound"] = WriteMessage(x.Inbound),
            ["turn"] = x.Turn,
            ["role"] = x.Role,
            ["reason"] = x.Reason,
            ["toolSpendUsd"] = x.ToolSpendUsd,
            ["otherRequestsSpent"] = x.OtherRequestsSpent
        },
        RoleTaskEvent rt => new JsonObject
        {
            ["type"] = "role_task",
            ["role"] = rt.Role,
            ["actor"] = rt.Actor,
            ["key"] = rt.Key,
            ["taskName"] = rt.TaskName,
            ["boundHash"] = rt.BoundHash,
            ["decision"] = rt.Decision,
            ["escalatedTo"] = rt.EscalatedTo,
            ["response"] = rt.Response is null ? null : ReplayValues.Write(rt.Response)
        },
        _ => throw new NotSupportedException($"Unknown trace event {ev.GetType().Name}.")
    };

    public static TraceEvent Read(JsonObject o)
    {
        var ev = ReadFields(o);
        return o["otherRequestsSpent"]?.GetValue<bool>() == true ? ev with { OtherRequestsSpent = true } : ev;
    }

    private static TraceEvent ReadFields(JsonObject o)
    {
        string S(string name) => TraceEventJson.Str(o, name) ?? throw new FormatException($"Trace event is missing '{name}'.");
        var type = S("type");
        return type switch
        {
            "world_input" => new WorldInputEvent(S("externalName"), ReadMessage(o["message"])),
            "actor_turn" => new ActorTurnEvent(S("actor"), S("key"), ReadMessage(o["message"]), ReadEffects(o["effects"]), ReadOutcome(S("outcome"))),
            "actor_resume" => new ActorResumeEvent(S("actor"), S("key"), ReadMessage(o["message"]), ReadEffects(o["effects"]), ReadOutcome(S("outcome")))
                { SuspendedIndex = o["suspendedIndex"]?.GetValue<int>() },
            "tick" => new TickEvent(S("actor"), S("key"), S("name"),
                o["isReminder"]?.GetValue<bool>() ?? false, o["lost"]?.GetValue<bool>() ?? false,
                ReadEffects(o["effects"]), ReadOutcome(S("outcome"))),
            "agent_emit" => new AgentEmitEvent(S("agent"), ReadMessage(o["inbound"]), ReadMessage(o["emitted"]),
                o["turn"]?.GetValue<int>() ?? 0, ReadDouble(o["toolSpendUsd"]), o["activationContinues"]?.GetValue<bool>() ?? false),
            "agent_escalate" => new AgentEscalateEvent(S("agent"), ReadMessage(o["inbound"]), o["turn"]?.GetValue<int>() ?? 0,
                TraceEventJson.Str(o, "role"), S("reason"))
                { ToolSpendUsd = ReadDouble(o["toolSpendUsd"]) },
            "role_task" => new RoleTaskEvent(S("role"), S("actor"), S("key"), S("taskName"), TraceEventJson.Str(o, "boundHash") ?? "",
                S("decision"), TraceEventJson.Str(o, "escalatedTo"),
                o["response"] is null ? null : ReplayValues.Read(o["response"]) as Dictionary<string, object?>),
            _ => throw new FormatException($"Unknown trace event type '{type}'.")
        };
    }

    private static JsonObject WriteTurn(string type, string actor, string key, TraceMessage msg, IReadOnlyList<EffectResult> effects, TurnOutcome outcome, int? suspendedIndex = null)
    {
        var turn = new JsonObject
        {
            ["type"] = type,
            ["actor"] = actor,
            ["key"] = key,
            ["message"] = WriteMessage(msg),
            ["effects"] = WriteEffects(effects),
            ["outcome"] = outcome.ToString()
        };
        if (suspendedIndex is not null) turn["suspendedIndex"] = suspendedIndex;
        return turn;
    }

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
            TraceEventJson.Str(o, "sender") ?? "",
            TraceEventJson.Str(o, "target") ?? "",
            TraceEventJson.Str(o, "msgType") ?? "",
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
            TraceEventJson.Str(o, "kind") ?? "",
            TraceEventJson.Str(o, "name") ?? "",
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
/// Round-trips the values a counterexample carries (strings, ints, doubles, bools, sets and nested maps)
/// through JSON. Integral doubles are written as <c>{"$double": n}</c> and string sets as <c>{"$set": [...]}</c>
/// so they don't come back as ints or lists.
/// </summary>
public static class ReplayValues
{
    private const string SetTag = "$set";
    private const string TypedSetTag = "$typedSet";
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
        ISet<object?> set => new JsonObject { [TypedSetTag] = new JsonArray(set.Select(Write).OrderBy(n => n?.ToJsonString(), StringComparer.Ordinal).ToArray()) },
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
                return new HashSet<string?>(items.Select(i => i?.GetValue<string>()), StringComparer.Ordinal);
            case JsonObject obj when obj.Count == 1 && obj[TypedSetTag] is JsonArray members:
                return members.Select(Read).ToHashSet();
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
