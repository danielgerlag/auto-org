using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutoOrg.Core;
using ModelContextProtocol.Protocol;

namespace AutoOrg.Server;

/// <summary>What a tool or resource returned: as data when it is any, and always as text.</summary>
internal sealed record SourceResult(JsonNode? Data, string Text)
{
    public static SourceResult From(CallToolResult result)
    {
        var text = string.Join('\n', result.Content.OfType<TextContentBlock>().Select(b => b.Text));
        if (result.IsError == true) throw new InvalidOperationException(text.Length > 0 ? text : "it reported an error.");
        // Next to data the text can be a summary that never changes, such as "See the data."
        return result.StructuredContent is { } structured && JsonSerializer.SerializeToNode(structured) is { } data ? new(data, data.ToJsonString()) : new(Parse(text), text);
    }

    public static SourceResult From(ReadResourceResult result)
    {
        var text = string.Join('\n', result.Contents.OfType<TextResourceContents>().Select(c => c.Text));
        return new(Parse(text), text);
    }

    /// <summary>The same result with stored secrets masked, in case the service repeats one it was given.</summary>
    public SourceResult Redacted(SecretRedactor redactor)
    {
        JsonNode? Masked(JsonNode? node)
        {
            switch (node)
            {
                case null: return null;
                case JsonArray array: return new JsonArray(array.Select(Masked).ToArray());
                case JsonObject o:
                    var masked = new JsonObject();
                    foreach (var (key, value) in o) masked[redactor.Redact(key)] = Masked(value);
                    return masked;
                default:
                    var text = EventMapper.Text(node)!;
                    return redactor.Redact(text) is var safe && safe != text ? safe : node.DeepClone();
            }
        }
        return new(Data is not null && redactor.Redact(Data.ToJsonString()) != Data.ToJsonString() ? Masked(Data) : Data, redactor.Redact(Text));
    }

    private static JsonNode? Parse(string text)
    {
        // Plain text can be valid JSON by accident, such as a lone number. Only a list or an object is worth taking apart.
        if (text.AsSpan().TrimStart() is not ['{' or '[', ..]) return null;
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }
}

/// <summary>Finds values in a result and fits them into the fields of a message. Paths only: decisions belong in the organization, where they are checked.</summary>
internal static class EventMapper
{
    /// <summary>The value at a path such as `a.b[0].c`. Null when it isn't there.</summary>
    public static JsonNode? At(JsonNode? root, string path)
    {
        foreach (var part in path.Replace("[", ".", StringComparison.Ordinal).Replace("]", "", StringComparison.Ordinal).Split('.', StringSplitOptions.RemoveEmptyEntries))
            root = root switch
            {
                JsonObject o => o[part],
                JsonArray a when int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < a.Count => a[i],
                _ => null
            };
        return root;
    }

    /// <summary>A value as text: what it says, or its JSON when it has parts.</summary>
    public static string? Text(JsonNode? value) => value switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var text) => text,
        _ => value.ToJsonString()
    };

    /// <summary>The list in a result. Without a path that is the result itself, or the only list in it.</summary>
    public static JsonArray List(JsonNode? data, string? path)
    {
        if (data is null)
            throw new InvalidOperationException($"it returned text, not a list. Send the text itself with a value of \"{EventBindingEntry.WholeResult}\".");
        if (path is not null)
            return At(data, path) as JsonArray ?? throw new InvalidOperationException($"the result has no list at '{path}'.");
        if (data is JsonArray whole) return whole;
        var lists = (data as JsonObject)?.Where(p => p.Value is JsonArray).ToList() ?? [];
        return lists.Count == 1 ? (JsonArray)lists[0].Value!
            : throw new InvalidOperationException(lists.Count == 0 ? "the result contains no list."
                : $"the result contains several lists. Choose one with 'items': {string.Join(", ", lists.Select(l => l.Key))}.");
    }

    /// <summary>The message's fields, or why this item doesn't fill them. The types are checked again when the message is sent.</summary>
    public static (JsonObject? Payload, string? Problem) Map(EventBindingEntry entry, JsonObject schema, JsonNode? item, string? result = null, string? previous = null)
    {
        var fields = schema["properties"]!.AsObject();
        var required = (schema["required"] as JsonArray)?.Select(r => r!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];
        var payload = new JsonObject();
        foreach (var (field, path) in entry.Map)
        {
            JsonNode? value = path switch
            {
                EventBindingEntry.WholeResult => result,
                EventBindingEntry.PreviousResult => previous,
                EventBindingEntry.WholeItem => item,
                _ => At(item, path)
            };
            if (value is null)
            {
                if (required.Contains(field)) return (null, $"It has no '{path}', which {entry.Message} needs for {field}.");
                continue;
            }
            // A field of text takes anything: an id is often a number, and an agent can read the JSON of the rest.
            payload[field] = Accepts(fields[field], "string") && !(value is JsonValue v && v.TryGetValue<string>(out _)) ? Text(value) : value.DeepClone();
        }
        return (payload, null);
    }

    private static bool Accepts(JsonNode? schema, string type) => schema?["type"] switch
    {
        JsonArray several => several.Any(t => t?.GetValue<string>() == type),
        JsonValue one => one.GetValue<string>() == type,
        _ => (schema?["anyOf"] ?? schema?["oneOf"]) is JsonArray options && options.Any(o => Accepts(o, type))
    };

    private const int MaxShapeDepth = 6, MaxShapeFields = 40;

    /// <summary>
    /// The names and kinds in a result, without any of its values, so whoever writes a mapping doesn't have to read the
    /// owner's data. An object whose names look like data themselves is shown as one that has any name. That is a guess: a
    /// service can use anything as a name.
    /// </summary>
    public static JsonNode Shape(JsonNode? value, int depth = 0) => value switch
    {
        JsonObject when depth >= MaxShapeDepth => "object",
        JsonArray when depth >= MaxShapeDepth => "list",
        JsonObject o when o.Count > MaxShapeFields || o.Any(p => !IsName(p.Key)) || IsLookup(o) => new JsonObject { ["*"] = o.Count == 0 ? "nothing" : Shape(o.First().Value, depth + 1) },
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)Shape(p.Value, depth + 1)))),
        JsonArray a => new JsonArray(a.Count == 0 ? "nothing" : Shape(Fullest(a), depth + 1)),
        null => "nothing",
        _ => value.GetValueKind() switch { JsonValueKind.String => "text", JsonValueKind.Number => "number", _ => "true or false" }
    };

    private static JsonNode? Fullest(JsonArray items) => items.Take(50).MaxBy(i => (i as JsonObject)?.Count(p => p.Value is not null) ?? 0);

    private static bool IsName(string key) => key.Length is > 0 and <= 60 && (char.IsAsciiLetter(key[0]) || key[0] is '_' or '$') && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '$')
        && !Regex.IsMatch(key, "[0-9]{4}");

    /// <summary>Several objects with the same fields are entries under their own names, such as people by login.</summary>
    private static bool IsLookup(JsonObject o) => o.Count >= 3 && o.All(p => p.Value is JsonObject)
        && o.Select(p => p.Value!.AsObject().Select(f => f.Key).ToHashSet(StringComparer.Ordinal)).ToList() is var fields && fields.All(fields[0].SetEquals);
}
