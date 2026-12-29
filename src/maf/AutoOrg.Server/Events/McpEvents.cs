using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace AutoOrg.Server;

/// <summary>Something a server tells about by itself, as its `events/list` describes it.</summary>
internal sealed record ConnectedEvent(string Name, string? Title, string Description, IReadOnlyList<string> Delivery, JsonElement? InputSchema, JsonElement? PayloadSchema)
{
    public bool Pushes => Delivery.Contains("push");
    public bool Polls => Delivery.Contains("poll");
}

/// <summary>The service ended a subscription, and why.</summary>
internal sealed class EventEndedException(int code, string message) : InvalidOperationException(message)
{
    public int Code => code;
}

/// <summary>The client's side of the MCP Events extension, by polling and by push. Written against its beta of December 2026.</summary>
internal static class McpEvents
{
    public const string Extension = "io.modelcontextprotocol/events";
    public const int NotFound = -32023, ResourceExhausted = -32025, Unsupported = -32026;
    private const int MaxTypes = 200, MaxPages = 10, MaxDescription = 300, MaxSchema = 50_000;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    public static bool AreOffered(McpLink link) => link.Client.ServerCapabilities.Extensions?.ContainsKey(Extension) == true;

    /// <summary>What a server tells about. Empty when it doesn't support events: then it must not be asked.</summary>
    public static async Task<IReadOnlyList<ConnectedEvent>> ListAsync(McpLink link, bool overHttp, CancellationToken ct)
    {
        if (!AreOffered(link)) return [];
        var (found, names) = (new List<ConnectedEvent>(), new HashSet<string>(StringComparer.Ordinal));
        string? cursor = null;
        for (var page = 0; page < MaxPages && names.Count < MaxTypes; page++)
        {
            var result = await link.AskAsync("events/list", cursor is null ? [] : new() { ["cursor"] = cursor }, null, Patience, ct).ConfigureAwait(false);
            foreach (var type in (result["events"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (names.Count == MaxTypes) break;
                if (type.Text("name") is not { Length: > 0 and <= 200 } name || !names.Add(name)) continue;
                var delivery = (type["delivery"] as JsonArray ?? []).Select(EventMapper.Text).OfType<string>().ToList();
                var described = new ConnectedEvent(name, type.Text("title"), Short(type.Text("description") ?? ""), delivery, Element(type["inputSchema"]), Element(type["payloadSchema"]));
                // A client must leave out a type whose header rules it can't follow.
                if (!overHttp || Headers(described, new Dictionary<string, JsonElement>()) is not null) found.Add(described);
            }
            if ((cursor = result.Text("nextCursor")) is null) break;
        }
        return found;
    }

    private static string Short(string text) => text.Length <= MaxDescription ? text : text[..MaxDescription] + "…";
    /// <summary>A schema that is too large to keep says nothing, as one that is missing.</summary>
    private static JsonElement? Element(JsonNode? node) => node is JsonObject && node.ToJsonString() is { Length: <= MaxSchema } json ? JsonSerializer.Deserialize<JsonElement>(json) : null;

    public static JsonObject Subscription(string name, IReadOnlyDictionary<string, JsonElement> arguments, string? cursor)
    {
        var parameters = new JsonObject { ["name"] = name, ["cursor"] = cursor };
        if (arguments.Count > 0) parameters["arguments"] = JsonSerializer.SerializeToNode(arguments);
        return parameters;
    }

    public static Task<JsonObject> PollAsync(McpLink link, JsonObject subscription, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        => link.AskAsync("events/poll", subscription, headers, Patience, ct);

    /// <summary>Why the service ended a subscription or refused it, as an exception.</summary>
    public static Exception Ended(JsonObject about)
    {
        var error = about["error"] as JsonObject;
        return new EventEndedException(error?["code"] is JsonValue v && v.TryGetValue<int>(out var code) ? code : 0, $"the service ended it: {error?.Text("message") ?? "no reason given"}");
    }

    public static int? CodeOf(Exception ex) => ex switch
    {
        EventEndedException ended => ended.Code,
        McpProtocolException refused => (int)refused.ErrorCode,
        _ => null
    };

    // ---------------------------------------------------------------- headers

    /// <summary>
    /// The headers a request about an event needs over HTTP: its name, and the arguments that the server wants repeated there.
    /// Null when the server's rules for that are wrong.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? Headers(ConnectedEvent type, IReadOnlyDictionary<string, JsonElement> arguments)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Mcp-Name"] = Encoded(type.Name) };
        if (type.InputSchema is not { } schema) return headers;
        var (marked, given) = (new HashSet<string>(StringComparer.OrdinalIgnoreCase), JsonSerializer.SerializeToElement(arguments));
        return Walk(schema, given) && marked.Count == CountMarks(schema) ? headers : null;

        bool Walk(JsonElement part, JsonElement? value)
        {
            if (part.ValueKind != JsonValueKind.Object || !part.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object) return true;
            foreach (var property in properties.EnumerateObject())
            {
                JsonElement? at = value is { ValueKind: JsonValueKind.Object } holder && holder.TryGetProperty(property.Name, out var found) ? found : null;
                if (property.Value.ValueKind == JsonValueKind.Object && property.Value.TryGetProperty("x-mcp-header", out var mark))
                {
                    var kind = property.Value.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                    if (mark.ValueKind != JsonValueKind.String || !Regex.IsMatch(mark.GetString()!, @"^[!#$%&'*+.^_`|~0-9A-Za-z-]+\z") || !marked.Add(mark.GetString()!) || kind is not ("string" or "integer" or "boolean")) return false;
                    if (at is { ValueKind: JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } v)
                        headers[$"Mcp-Param-{mark.GetString()}"] = Encoded(v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText());
                }
                if (!Walk(property.Value, at)) return false;
            }
            return true;
        }
    }

    /// <summary>A mark anywhere but on a plain property makes the whole description invalid.</summary>
    private static int CountMarks(JsonElement part) => part.ValueKind switch
    {
        JsonValueKind.Object => part.EnumerateObject().Sum(p => (p.Name == "x-mcp-header" ? 1 : 0) + CountMarks(p.Value)),
        JsonValueKind.Array => part.EnumerateArray().Sum(CountMarks),
        _ => 0
    };

    private static string Encoded(string value)
        => value.All(c => c is >= ' ' and <= '~') && value.Trim() == value && !(value.StartsWith("=?base64?", StringComparison.Ordinal) && value.EndsWith("?=", StringComparison.Ordinal))
            ? value : $"=?base64?{Convert.ToBase64String(Encoding.UTF8.GetBytes(value))}?=";

    // ---------------------------------------------------------------- what an event looks like

    /// <summary>What a path in `map.` starts from. Throws when it has a name twice, which is otherwise found out only when that part is looked at.</summary>
    public static JsonObject Occurrence(JsonObject arrived)
    {
        var occurrence = new JsonObject { ["eventId"] = arrived["eventId"]?.DeepClone(), ["timestamp"] = arrived["timestamp"]?.DeepClone(), ["data"] = arrived["data"]?.DeepClone() };
        LookThrough(occurrence);
        return occurrence;

        static void LookThrough(JsonNode? node)
        {
            if (node is JsonObject o) foreach (var (_, value) in o) LookThrough(value);
            else if (node is JsonArray a) foreach (var value in a) LookThrough(value);
        }
    }

    /// <summary>The names and kinds in an event, from its published schema. Nothing has to happen, or be read, to know them.</summary>
    public static JsonObject Shape(ConnectedEvent type) => new() { ["eventId"] = "text", ["timestamp"] = "text", ["data"] = type.PayloadSchema is { } schema ? ShapeOf(schema, 0) : "object" };

    private static JsonNode ShapeOf(JsonElement schema, int depth)
    {
        if (schema.ValueKind != JsonValueKind.Object || depth > 6) return "anything";
        if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
            return new JsonObject(properties.EnumerateObject().Take(60).Select(p => KeyValuePair.Create(p.Name, (JsonNode?)ShapeOf(p.Value, depth + 1))));
        if (schema.TryGetProperty("items", out var items)) return new JsonArray(ShapeOf(items, depth + 1));
        return (schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null) switch
        {
            "string" => "text", "integer" or "number" => "number", "boolean" => "true or false", "object" => "object", "array" => new JsonArray("anything"), _ => "anything"
        };
    }

    /// <summary>
    /// Why a path isn't in what an event's schema lists, or null. That only proves that it is never there when the schema
    /// allows nothing else, which it has to say with `additionalProperties: false`.
    /// </summary>
    public static (string Problem, bool Never)? Missing(ConnectedEvent type, string path)
    {
        var parts = path.Replace("[", ".", StringComparison.Ordinal).Replace("]", "", StringComparison.Ordinal).Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (path == Core.EventBindingEntry.WholeItem || parts is ["eventId"] or ["timestamp"] or ["data"]) return null;
        if (parts is not ["data", .. var rest]) return ($"has no '{path}'. Paths start with data., or are eventId or timestamp", true);
        var at = type.PayloadSchema;
        foreach (var part in rest)
        {
            if (at is not { ValueKind: JsonValueKind.Object } schema) return null;
            if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _)) at = schema.TryGetProperty("items", out var items) ? items : null;
            else if (!schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object) return null;
            else if (properties.TryGetProperty(part, out var next)) at = next;
            else
            {
                var others = schema.TryGetProperty("additionalProperties", out var more) ? more.ValueKind : JsonValueKind.Undefined;
                if (schema.TryGetProperty("patternProperties", out _) || others is JsonValueKind.True or JsonValueKind.Object) return null;
                if (others != JsonValueKind.False && new[] { "$ref", "allOf", "anyOf", "oneOf" }.Any(k => schema.TryGetProperty(k, out _))) return null;
                return ($"has no '{path}'. It has: {string.Join(", ", properties.EnumerateObject().Select(p => p.Name))}", others == JsonValueKind.False);
            }
        }
        return null;
    }
}
