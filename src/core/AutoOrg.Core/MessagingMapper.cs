using System.Globalization;
using System.Text.Json;

namespace AutoOrg.Core;

public static class MessagingMapper
{
    public static OrgEnvelope? MapInput(OrgSpec spec, MessagingInput input, BrokerMessage message)
    {
        var declaration = MessagingBindings.ValidateInput(spec, input);
        if (string.IsNullOrWhiteSpace(message.Id)) throw new FormatException("Missing stable broker message ID.");
        object? body;
        try
        {
            using var document = JsonDocument.Parse(message.Body);
            body = Decode(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new FormatException("Invalid broker JSON.", ex);
        }
        var metadata = new Dictionary<string, string>(message.Metadata) { ["id"] = message.Id };
        if (message.Key != null) metadata["key"] = message.Key;
        var source = new Dictionary<string, object?>
        {
            ["body"] = body, ["headers"] = message.Headers, ["metadata"] = metadata
        };
        if (!Matches(input.Filter, source)) return null;
        var fields = input.Map?.ToDictionary(p => p.Key, p => Read(p.Value, source))
            ?? body as Dictionary<string, object?> ?? throw new FormatException("Unmapped input must be a JSON object.");
        var correlation = input.CorrelationId == null ? message.Id : ReadText(input.CorrelationId, source);
        if (string.IsNullOrWhiteSpace(correlation)) throw new FormatException("Empty correlation ID.");
        return new(message.Id, correlation, input.Sender, input.Target, input.Message,
            ValidatePayload(spec, declaration, fields));
    }

    /// <summary>Validate JSON field shapes before coercion and return the typed kernel payload.</summary>
    public static Dictionary<string, object?> ValidatePayload(OrgSpec spec, MsgDecl declaration,
        IReadOnlyDictionary<string, object?> fields)
    {
        foreach (var key in fields.Keys)
            if (!declaration.Fields.Any(f => f.Name == key)) throw new FormatException($"Unknown field '{key}'.");
        foreach (var field in declaration.Fields)
            if (!Valid(spec, field.TypeName, fields.GetValueOrDefault(field.Name)))
                throw new FormatException($"Invalid or missing {declaration.Name}.{field.Name} ({field.TypeName}).");
        try { return OrgValueTypes.CoercePayload(fields, declaration); }
        catch (OrgValueTypeException ex) { throw new FormatException($"Invalid payload for '{declaration.Name}'.", ex); }
    }

    public static BrokerMessage? MapOutput(MessagingOutput output, OrgEnvelope envelope)
    {
        if (output.Message != envelope.MsgType || envelope.Target != "External") return null;
        if (string.IsNullOrWhiteSpace(envelope.EnvelopeId)) throw new FormatException("Missing envelope ID.");
        var source = new Dictionary<string, object?>
        {
            ["payload"] = envelope.Payload,
            ["envelope"] = new Dictionary<string, object?>
            {
                ["id"] = envelope.EnvelopeId, ["correlation_id"] = envelope.CorrelationId,
                ["sender"] = envelope.Sender, ["target"] = envelope.Target,
                ["message"] = envelope.MsgType, ["root_envelope_id"] = envelope.RootEnvelopeId
            }
        };
        if (!Matches(output.Filter, source)) return null;
        var body = new Dictionary<string, object?>();
        foreach (var (destination, rule) in output.Body ?? new Dictionary<string, MessageValue>())
        {
            var current = body;
            var parts = destination.Split('.');
            foreach (var part in parts[..^1])
            {
                if (!current.TryGetValue(part, out var child))
                    current[part] = child = new Dictionary<string, object?>();
                current = (Dictionary<string, object?>)child!;
            }
            current.Add(parts[^1], Read(rule, source));
        }
        var headers = output.Headers?.ToDictionary(p => p.Key, p => ReadText(p.Value, source)) ?? new();
        return new(envelope.EnvelopeId, JsonSerializer.SerializeToUtf8Bytes(output.Body == null ? envelope.Payload : body),
            headers, new Dictionary<string, string>(), output.Key == null ? null : ReadText(output.Key, source));
    }

    // Keep oversized integer tokens distinct from floating-point numbers until we know the destination type.
    private static object? Decode(JsonElement json) => json.ValueKind switch
    {
        JsonValueKind.Object => json.EnumerateObject().ToDictionary(p => p.Name, p => Decode(p.Value), StringComparer.Ordinal),
        JsonValueKind.Array => json.EnumerateArray().Select(Decode).ToList(),
        JsonValueKind.Number when !json.TryGetInt64(out _) && json.GetRawText().IndexOfAny(['.', 'e', 'E']) < 0 => json.Clone(),
        _ => OrgValueTypes.FromJson(json)
    };

    private static bool Valid(OrgSpec spec, string typeName, object? value)
    {
        if (value is JsonElement json) value = Decode(json);
        if (value is JsonElement wide)
            return OrgFile.UnwrapOptionalType(typeName) is "Float" or "Double" or "Decimal" && double.IsFinite(wide.GetDouble());
        var type = OrgFile.UnwrapOptionalType(typeName);
        if (value == null) return type != typeName;
        if ((type.StartsWith("List<", StringComparison.Ordinal) || type.StartsWith("Set<", StringComparison.Ordinal)) && type.EndsWith('>'))
            return value is List<object?> items && items.All(x => Valid(spec, type[(type.IndexOf('<') + 1)..^1], x));
        return type switch
        {
            "Int" => OrgValueTypes.Coerce(value, type) is int,
            "Int64" => OrgValueTypes.Coerce(value, type) is int or long,
            "Bool" => value is bool,
            "Float" or "Double" or "Decimal" => value is int or long || value is double d && double.IsFinite(d),
            "Str" or "Id" or "Hash" => value is string,
            "Role" => value is string role && spec.Roles.Any(r => r.Name == role),
            "File" => OrgFile.TryFromObject(value, out _, out _),
            _ => value is string s && spec.Enums.Any(e => e.Name == type && e.Values.Contains(s))
        };
    }

    private static object? Lookup(string path, IReadOnlyDictionary<string, object?> source)
    {
        var parts = path.Split('.');
        if (source[parts[0]] is IReadOnlyDictionary<string, string> flat)
            return flat.GetValueOrDefault(path[(parts[0].Length + 1)..]);
        object? value = source;
        foreach (var part in parts)
        {
            if (value is JsonElement json) value = Decode(json);
            value = value switch
            {
                IReadOnlyDictionary<string, object?> map => map.GetValueOrDefault(part),
                System.Collections.IList list when int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var i)
                    && i < list.Count => list[i],
                _ => null
            };
        }
        return value is JsonElement item ? Decode(item) : value;
    }

    private static bool Matches(MessageFilter? filter, IReadOnlyDictionary<string, object?> source) =>
        filter == null || Equals(Lookup(filter.Path, source), filter.Expected);

    private static string ReadText(MessageValue rule, IReadOnlyDictionary<string, object?> source) =>
        MessagingTables.Text(Read(rule, source) ?? throw new FormatException("Missing scalar value."));

    private static object? Read(MessageValue rule, IReadOnlyDictionary<string, object?> source)
    {
        var value = rule.Path == null ? rule.Literal : Lookup(rule.Path, source) ?? rule.Default;
        if (value == null) throw new FormatException($"Missing mapping source '{rule.Path}'.");
        if (rule.Convert == null) return value;
        var text = MessagingTables.Text(value);
        return rule.Convert switch
        {
            "string" => text,
            "int" when int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i) => i,
            "float" when text.Trim() == text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                && double.IsFinite(d) => d,
            "bool" when text is "true" or "false" => text == "true",
            _ => throw new FormatException($"Cannot convert '{rule.Path}' to {rule.Convert}.")
        };
    }
}
